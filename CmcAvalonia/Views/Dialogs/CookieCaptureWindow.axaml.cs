using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core.Gateway.Browser;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// Cookie 抓取对话框，两种模式：
/// <list type="bullet">
///   <item><b>警告态</b>（默认）：红色警示框 + 5 条风险要点，默认焦点在「取消」，ESC = 取消，标题行可拖动；</item>
///   <item><b>结果态</b>：显示脱敏后的 Cookie（每个值只露前 8 个字符）+ 自动挂载结果，
///         完整串只在你点按钮时写剪贴板，不落盘、不上屏。</item>
/// </list>
/// 用 <c>ShowDialog&lt;bool&gt;</c>：警告态返回「是否继续」，结果态返回「是否要回到管理页」。
/// </summary>
public partial class CookieCaptureWindow : Window
{
    public CookieCaptureWindow()
    {
        InitializeComponent();
        BuildWarning();
        FitContent();
    }

    /// <summary>
    /// 按内容算窗口高度。Avalonia 的 SizeToContent 在「透明 + 无装饰」窗口上会按无限宽度测量，
    /// 文本不换行 → 高度偏小、右侧被裁；这里固定宽 640，先用约束宽度量一次内容再设高度。
    /// 结果面板内容变化（重试挂载 / 出现原始响应）后也要重新调用。
    /// </summary>
    private void FitContent()
    {
        if (RiskBorder is null) return;
        const double width = 640;
        RiskBorder.InvalidateMeasure();
        RiskBorder.Measure(new Size(width, double.PositiveInfinity));
        var desired = RiskBorder.DesiredSize;
        if (desired.Height <= 0) return;
        Width = width;
        Height = Math.Ceiling(Math.Min(desired.Height, 900));
    }

    /// <summary>警告态点了「我了解风险，继续」。</summary>
    public bool Confirmed { get; private set; }

    /// <summary>结果态点了「返回管理页」。</summary>
    public bool BackToAdmin { get; private set; }

    /// <summary>结果态点了「在添加页手动填写」：由 CloudPage 负责导航 + 注入脚本。</summary>
    public bool ManualFillRequested { get; private set; }

    /// <summary>结果态点了「按此路径重新挂载」，参数是新挂载路径；处理器返回 Task 以便按钮等它完成。</summary>
    public event Func<string, Task>? MountPathRetryRequested;

    private CookieSnapshot? _snapshot;
    private MountOutcome? _mount;
    private string _driveName = "";

    private void BuildWarning()
    {
        Title = "Cookie 抓取：先看清风险";
        TitleText.Text = "Cookie 抓取：先看清风险";
        WarningPanel.IsVisible = true;
        ResultPanel.IsVisible = false;
        WarningCancelButton.IsVisible = true;
        WarningContinueButton.IsVisible = true;
        ResultCopyHeaderButton.IsVisible = false;
        ResultManualButton.IsVisible = false;
        ResultBackButton.IsVisible = false;
        ResultCloseButton.IsVisible = false;
    }

    /// <summary>警告态（<paramref name="update"/> = 从「已挂载网盘 → 更新 Cookie」进入时的变体文案）。</summary>
    public static CookieCaptureWindow ForWarning(bool update = false)
    {
        var window = new CookieCaptureWindow();
        if (!update) return window;

        window.Title = "更新 Cookie：仍需重新登录一次";
        window.TitleText.Text = "更新 Cookie：仍需重新登录一次";
        window.WarningIntroText.Text =
            "这次抓到的 Cookie 会直接覆盖已有挂载里的 Cookie（挂载路径等其它设置不动）。继续前请确认你理解下面几点：";
        window.FitContent();
        return window;
    }

    /// <summary>结果态：显示脱敏清单 + 自动挂载结果；没有 Cookie 时明确提示可能没登录/登录在别的域名。</summary>
    public static CookieCaptureWindow ForResult(CookieSnapshot snapshot, string driveName, MountOutcome? mount, bool updateMode)
    {
        var window = new CookieCaptureWindow();
        window._driveName = driveName;
        window.Title = (updateMode ? "更新 Cookie · " : "Cookie 抓取结果 · ") + driveName;
        window.TitleText.Text = window.Title;
        window.WarningPanel.IsVisible = false;
        window.ResultPanel.IsVisible = true;
        window.WarningCancelButton.IsVisible = false;
        window.WarningContinueButton.IsVisible = false;
        window.ResultCopyHeaderButton.IsVisible = true;
        window.ResultManualButton.IsVisible = true;
        window.ResultBackButton.IsVisible = true;
        window.ResultCloseButton.IsVisible = true;
        window._snapshot = snapshot;

        var empty = snapshot.IsEmpty;
        window.ResultSummaryText.Text = empty
            ? "没有读到 Cookie，可能还没登录或登录在别的域名（比如只登录了 pass 子域）。请回到登录页确认已经登录成功，再点一次「抓取」。"
            : driveName + "：共 " + snapshot.Count + " 条 Cookie，域 " + snapshot.DomainSummary +
              "。下面只显示脱敏内容（每个值只露前 8 个字符），完整串请点右侧「复制整串 Cookie」。";

        if (snapshot.Errors.Count > 0)
        {
            window.ResultSummaryText.Text += "（有 " + snapshot.Errors.Count + " 个地址读取失败）";
        }

        window.CookieTextBox.Text = empty
            ? "（没有读到 Cookie）"
            : "一行串（脱敏）：" + Environment.NewLine + snapshot.MaskedHeader +
              Environment.NewLine + Environment.NewLine +
              "按域分组（脱敏）：" + Environment.NewLine + snapshot.MaskedGroupedText;

        window.ResultCopyHeaderButton.IsEnabled = !empty;
        if (empty)
        {
            window.ResultStatusText.Text = "抓取失败：0 条 Cookie。日志只记录了条数与域，没有记录 Cookie 内容。";
        }

        if (mount is not null)
        {
            window.ApplyMountOutcome(mount);
        }
        else
        {
            window.MountHeadlineText.Text = "未执行自动挂载（可复制 Cookie 后到添加页手动填写）。";
            window.MountHeadlineText.Foreground = Brush.Parse("#F6C177");
        }

        window.FitContent();
        return window;
    }

    /// <summary>把（可能是重试后的）挂载结果刷到结果面板上。</summary>
    public void ApplyMountOutcome(MountOutcome outcome)
    {
        _mount = outcome;
        var attended = outcome.Attempted;
        var ok = outcome.Attempted && outcome.Success;

        MountHeadlineText.Text = attended
            ? outcome.Message
            : "未执行自动挂载（可复制 Cookie 后到添加页手动填写）。";
        MountHeadlineText.Foreground = ok
            ? (string.Equals(outcome.State, "正常", StringComparison.Ordinal) ? Brush.Parse("#7ADB8F") : Brush.Parse("#F6C177"))
            : outcome.Unsupported
                ? Brush.Parse("#F6C177")
                : Brush.Parse("#FF9B9B");

        var details = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(outcome.Driver)) details.Add("驱动 " + outcome.Driver);
        if (outcome.StorageId > 0) details.Add("存储 id " + outcome.StorageId);
        if (!string.IsNullOrWhiteSpace(outcome.State)) details.Add("状态 " + outcome.State);
        if (outcome.AlreadyExisted) details.Add(outcome.Updated ? "已存在的挂载已更新" : "已存在同名挂载");
        if (!string.IsNullOrWhiteSpace(outcome.AdditionMasked)) details.Add("addition（打码）" + outcome.AdditionMasked);
        MountDetailText.Text = string.Join(" · ", details);
        MountDetailText.IsVisible = details.Count > 0;

        var hasRaw = !string.IsNullOrWhiteSpace(outcome.Raw) && !outcome.Success;
        MountRawText.Text = hasRaw ? outcome.Raw : "";
        MountRawText.IsVisible = hasRaw;

        MountPathRow.IsVisible = attended && !outcome.Unsupported && !string.IsNullOrWhiteSpace(outcome.Driver);
        if (MountPathRow.IsVisible && !string.IsNullOrWhiteSpace(outcome.MountPath)) MountPathBox.Text = outcome.MountPath;
        MountRetryButton.IsEnabled = _snapshot is { IsEmpty: false };

        if (!string.IsNullOrWhiteSpace(outcome.Raw) && !outcome.Success)
        {
            ResultStatusText.Text = "失败响应已原样列在上方（{\"code\":..,\"message\":\"..\"}）；可点「复制整串 Cookie」后到添加页手动填写。";
        }
        else if (ok && outcome.State != "正常")
        {
            ResultStatusText.Text = "存储已创建，但网关初始化失败（状态：" + outcome.State + "）。可用「更新 Cookie」重新抓取，或到添加页修正凭据。";
        }
        else if (ok)
        {
            ResultStatusText.Text = "已在网关里建好存储，回到「已挂载网盘」可看到它；点「刷新挂载列表」可立即刷新。";
        }

        FitContent();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // 窗口真正上屏后再按约束宽度量一次（构造期还未参与窗口布局，测出来可能是不换行的高度）。
        Dispatcher.UIThread.Post(FitContent, DispatcherPriority.Loaded);
        // 默认焦点落在「取消」：避免用户顺手回车就进入抓取流程。
        if (WarningPanel.IsVisible)
        {
            Dispatcher.UIThread.Post(() => WarningCancelButton.Focus());
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // ESC 统一当「取消 / 关闭」：结果态的按钮不是 IsCancel，这里兜住整个窗口。
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(false);
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnTitleRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
    }

    private void OnContinue(object? sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close(true);   // ShowDialog<bool> 的返回值只认 Close(result)，Close() 会得到默认 false
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private async void OnCopyHeader(object? sender, RoutedEventArgs e)
    {
        await CopyAsync(_snapshot?.Header, "整串 Cookie");
    }

    private async Task CopyAsync(string? text, string what)
    {
        if (string.IsNullOrEmpty(text))
        {
            ResultStatusText.Text = "没有可复制的 Cookie。";
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                ResultStatusText.Text = "当前环境拿不到剪贴板，无法复制。";
                return;
            }
            await clipboard.SetTextAsync(text);
            ResultStatusText.Text = "已复制" + what + "（" + _snapshot?.Count + " 条）。剪贴板内容只在本机流转。";
        }
        catch (Exception ex)
        {
            ResultStatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnManualFill(object? sender, RoutedEventArgs e)
    {
        ManualFillRequested = true;
        Close(false);
    }

    private async void OnRetryMount(object? sender, RoutedEventArgs e)
    {
        var path = MountPathBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            ResultStatusText.Text = "挂载路径不能为空（例如 /夸克网盘）。";
            return;
        }
        if (MountPathRetryRequested is null)
        {
            ResultStatusText.Text = "当前窗口没有挂载处理器，无法重试。";
            return;
        }

        ResultStatusText.Text = "正在按新路径重新挂载：" + path + " …";
        MountRetryButton.IsEnabled = false;
        try
        {
            await MountPathRetryRequested.Invoke(path);
        }
        catch (Exception ex)
        {
            ResultStatusText.Text = "重新挂载失败：" + ex.Message;
        }
        finally
        {
            MountRetryButton.IsEnabled = true;
        }
    }

    private void OnBackToAdmin(object? sender, RoutedEventArgs e)
    {
        BackToAdmin = true;
        Close(true);
    }
}
