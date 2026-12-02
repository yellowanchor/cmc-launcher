using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CmcAvalonia.Core.Gateway.Browser;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// Cookie 抓取对话框，两种模式：
/// <list type="bullet">
///   <item><b>警告态</b>（默认）：说明 Cookie 的风险，默认焦点在「取消」；</item>
///   <item><b>结果态</b>：显示脱敏后的 Cookie（每个值只露前 8 个字符），
///         完整串只在你点按钮时写剪贴板，不落盘、不上屏。</item>
/// </list>
/// 用 <c>ShowDialog&lt;bool&gt;</c>：警告态返回「是否继续」，结果态返回「是否要返回管理页」。
/// </summary>
public partial class CookieCaptureWindow : Window
{
    public CookieCaptureWindow()
    {
        InitializeComponent();
        BuildWarning();
    }

    /// <summary>警告态点了「我了解风险，继续」。</summary>
    public bool Confirmed { get; private set; }

    /// <summary>结果态点了「返回管理页」。</summary>
    public bool BackToAdmin { get; private set; }

    private CookieSnapshot? _snapshot;

    private void BuildWarning()
    {
        Title = "Cookie 抓取：先看清风险";
        TitleText.Text = "Cookie 抓取：先看清风险";
        WarningPanel.IsVisible = true;
        ResultPanel.IsVisible = false;
        WarningCancelButton.IsVisible = true;
        WarningContinueButton.IsVisible = true;
        ResultCopyHeaderButton.IsVisible = false;
        ResultCopyFieldButton.IsVisible = false;
        ResultBackButton.IsVisible = false;
        ResultCloseButton.IsVisible = false;
    }

    /// <summary>结果态：显示脱敏清单；没有 Cookie 时明确提示可能没登录/登录在别的域名。</summary>
    public static CookieCaptureWindow ForResult(CookieSnapshot snapshot, string driveName)
    {
        var window = new CookieCaptureWindow();
        window.Title = "Cookie 抓取结果 · " + driveName;
        window.TitleText.Text = "Cookie 抓取结果 · " + driveName;
        window.WarningPanel.IsVisible = false;
        window.ResultPanel.IsVisible = true;
        window.WarningCancelButton.IsVisible = false;
        window.WarningContinueButton.IsVisible = false;
        window.ResultCopyHeaderButton.IsVisible = true;
        window.ResultCopyFieldButton.IsVisible = true;
        window.ResultBackButton.IsVisible = true;
        window.ResultCloseButton.IsVisible = true;
        window._snapshot = snapshot;

        var empty = snapshot.IsEmpty;
        window.ResultSummaryText.Text = empty
            ? "没有读到 Cookie，可能还没登录或登录在别的域名（比如只登录了 pass 子域）。请回到登录页确认已经登录成功，再点一次「抓取」。"
            : driveName + "：共 " + snapshot.Count + " 条 Cookie，域 " + snapshot.DomainSummary +
              "。下面只显示脱敏内容（每个值只露前 8 个字符），完整串请点右侧按钮复制。";

        if (snapshot.Errors.Count > 0)
        {
            window.ResultSummaryText.Text += "（有 " + snapshot.Errors.Count + " 个地址读取失败）";
        }

        window.CookieTextBox.Text = empty
            ? "（没有读到 Cookie）"
            : "一行串（脱敏）：" + System.Environment.NewLine + snapshot.MaskedHeader +
              System.Environment.NewLine + System.Environment.NewLine +
              "按域分组（脱敏）：" + System.Environment.NewLine + snapshot.MaskedGroupedText;

        window.ResultCopyHeaderButton.IsEnabled = !empty;
        window.ResultCopyFieldButton.IsEnabled = !empty;
        if (empty)
        {
            window.ResultStatusText.Text = "抓取失败：0 条 Cookie。日志只记录了条数与域，没有记录 Cookie 内容。";
        }
        return window;
    }

    protected override void OnOpened(System.EventArgs e)
    {
        base.OnOpened(e);
        // 默认焦点落在「取消」：避免用户顺手回车就进入抓取流程。
        if (WarningPanel.IsVisible)
        {
            Dispatcher.UIThread.Post(() => WarningCancelButton.Focus());
        }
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

    private async void OnCopyField(object? sender, RoutedEventArgs e)
    {
        // OpenList 的 cookies 字段要的就是 name=value; ... 这一行，内容与整串一致。
        await CopyAsync(_snapshot?.Header, "OpenList cookies 字段值");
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
        catch (System.Exception ex)
        {
            ResultStatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnBackToAdmin(object? sender, RoutedEventArgs e)
    {
        BackToAdmin = true;
        Close(true);
    }
}
