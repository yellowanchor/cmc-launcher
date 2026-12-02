using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Gateway.Browser;
using CmcAvalonia.Core.Tasks;
using CmcAvalonia.Views.Controls;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 「云存档」页：WebDAV 配置 + 本地存档上传 + 远端备份下载/删除。
///
/// 交互约定（和旧 Electron 版一致，也和本启动器其它页一致）：
/// <list type="bullet">
///   <item>配置改动必须点「保存配置」才落盘（避免边输入边写文件）；</item>
///   <item>密码留空 = 不修改已保存的密码，密码永远只以 DPAPI 密文存在 CMC/cloud.secret；</item>
///   <item>上传/下载走 <see cref="TaskCenter"/>，本页底部有一块独立的进度区（不挤占全局任务中心）；</item>
///   <item>恢复前弹自绘确认窗，强调「本地旧档会先改名留档」。</item>
/// </list>
/// </summary>
public partial class CloudPage : UserControl, ILauncherPage
{
    private CmcPaths _paths;
    private Action<string> _log;
    private TaskCenter _tasks;

    private readonly Dictionary<string, TaskRow> _taskRows = new();

    private CloudConfig _config = new();
    private string? _savedPassword;
    private string? _passwordError;
    private bool _enabled;
    private bool _loaded;
    private bool _remoteBusy;

    /// <summary>内置网盘网关（OpenList）；页面生命周期内只建一个，退出时由 MainWindow 统一停进程。</summary>
    private GatewayService? _gateway;
    private bool _gatewayBusy;

    /// <summary>内嵌管理页控制台（页面里就地切换的视图，不再开独立浏览器窗口）。</summary>
    private GatewayConsoleModule? _console;
    private bool _consoleOpening;

    /// <summary>Cookie 抓取工具条是否展开（展开时切换网盘会自动导航到登录页）。</summary>
    private bool _cookieCaptureActive;

    /// <summary>Avalonia XAML 加载器要求根类型有公开无参构造（与其它页面一致），真实使用时走下面那个。</summary>
    public CloudPage()
    {
        InitializeComponent();
        _paths = null!;
        _log = _ => { };
        _tasks = new TaskCenter(1, _ => { });
        InitCookieDrives();
        RenderTasks();
    }

    public CloudPage(CmcPaths paths, Action<string> log) : this()
    {
        _paths = paths;
        _log = log;
        _tasks = new TaskCenter(2, log);
        _tasks.Changed += (_, _) => Dispatcher.UIThread.Post(RenderTasks);

        ConfigPathText.Text = "配置文件：" + CloudSettings.ConfigFile(paths);
        RenderTasks();

        _gateway = new GatewayService(paths, log);
        _gateway.StateChanged += state => Dispatcher.UIThread.Post(() => RenderGateway(state));
        GwPathText.Text = "安装目录：" + _gateway.GatewayDir + "（数据在 data/，日志：" + _gateway.LogFile + "）";
        RenderGateway(_gateway.State);

        _console = new GatewayConsoleModule(_gateway, log);
        _console.StatusChanged += status => Dispatcher.UIThread.Post(() => ConsoleStatusText.Text = status);
    }

    public void OnActivated()
    {
        if (!_loaded)
        {
            _loaded = true;
            LoadConfig();
        }
        // 本地存档可能被游戏或别的启动器改动过，每次进页面都重读（只读目录，成本很低）。
        RefreshLocal();
        if (!string.IsNullOrWhiteSpace(UrlBox.Text)) _ = RefreshRemoteAsync();
    }

    // ---------- 内置网盘网关（OpenList） ----------

    /// <summary>
    /// 一键启用：下载 openlist.exe → 写配置 → 启动 → 建 admin → 把 WebDAV 地址/账号/密码写进现有 cloud.json → 测一次连接。
    /// 每一步都在 UI 日志与卡片状态里可见；出错时把原因留在卡片上并给「查看日志」。
    /// </summary>
    private async void OnGatewayEnable(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null || _gatewayBusy) return;
        _gatewayBusy = true;
        GwEnableButton.IsEnabled = false;
        GwEnableButton.Content = "启用中…";

        IProgress<string> progress = new Progress<string>(line =>
        {
            _log(line);
            GwDetailText.Text = line;
            GwDetailText.IsVisible = true;
        });
        IProgress<double> percent = new Progress<double>(p =>
        {
            GwProgress.IsVisible = true;
            GwProgress.Value = p <= 1d ? p * 100d : p;
        });

        try
        {
            StatusLine.Text = "正在准备内置网盘网关（OpenList）…";
            await _gateway.EnsureBinaryAsync(progress, percent, CancellationToken.None);
            var port = await _gateway.StartAsync(progress);
            var account = await _gateway.EnsureAdminAsync(progress);
            var password = _gateway.AdminPassword ?? string.Empty;

            // 复用现有 cloud.json：字段和手动配置完全一致，用户在下面那张卡里也能继续改。
            var config = CloudSettings.Load(_paths);
            config.Enabled = true;
            config.Url = _gateway.WebDavUrl;
            config.User = account.User;
            config.RemoteDir = CloudSettings.NormalizeRemoteDir(config.RemoteDir);
            CloudSettings.Save(_paths, config);
            CloudSettings.SavePassword(_paths, password);

            _config = config;
            _savedPassword = password;
            _passwordError = null;
            UrlBox.Text = config.Url;
            UserBox.Text = config.User;
            RemoteDirBox.Text = config.RemoteDir;
            PasswordBox.Text = string.Empty;
            PasswordBox.Watermark = "已保存（留空 = 不修改）";
            ApplyEnabledSwitch(true);

            progress.Report($"已写入 cloud.json：{config.Url}（账号 {config.User}，远端目录 {config.RemoteDir}/）");
            StatusLine.Text = "正在测试网关连接 …";
            var message = await _gateway.SelfCheckAsync(config.RemoteDir, password, progress);
            _log("网关自检：" + message);
            StatusLine.Text = message;
            try
            {
                await RefreshRemoteAsync();
            }
            catch (Exception remoteError)
            {
                _log("远端备份列表暂时没刷新出来（不影响网关使用）：" + remoteError.Message);
            }
            _log($"内置网关已就绪：管理页 http://127.0.0.1:{port}/ ，WebDAV {_gateway.WebDavUrl}");
            StatusLine.Text = $"网关已启动。管理页 {_gateway.AdminUrl}（账号 admin，密码见上方卡片，可点「显示密码」）。";
            var opened = ArchiveUrl(_gateway.AdminUrl);
            _log(opened == "failed"
                ? "没能自动打开管理页，请手动访问：" + _gateway.AdminUrl
                : "已尝试打开管理页：" + _gateway.AdminUrl);
        }
        catch (Exception ex)
        {
            var reason = ex.Message;
            _log("启用内置网关失败：" + reason);
            StatusLine.Text = "启用内置网关失败：" + reason;
            GwDetailText.Text = reason;
            GwDetailText.IsVisible = true;
        }
        finally
        {
            _gatewayBusy = false;
            GwEnableButton.Content = "一键启用";
            RenderGateway(_gateway.State);
            GwEnableButton.IsEnabled = true;
        }
    }

    private async void OnGatewayStop(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null) return;
        GwStopButton.IsEnabled = false;
        try
        {
            await _gateway.StopAsync();
            _log("内置网关已停止（cloud.json 里的地址仍指向本地网关，下次启用会复用同一个端口）。");
            StatusLine.Text = "内置网关已停止。";
        }
        catch (Exception ex)
        {
            _log("停止内置网关失败：" + ex.Message);
            StatusLine.Text = "停止内置网关失败：" + ex.Message;
        }
        finally
        {
            RenderGateway(_gateway.State);
        }
    }

    private bool _pwdVisible;

    /// <summary>
    /// 打开管理页：不再起 CmcGatewayBrowser.exe，也不弹独立窗口——
    /// 把本页就地切成「网关控制台」视图，在 EmbeddedWebView 里加载 OpenList 后台，
    /// 并在页面脚本执行前注入 token 完成自动登录。
    /// </summary>
    private async void OnGatewayOpen(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null || _console is null || _consoleOpening) return;

        var url = _gateway.AdminUrl;
        _consoleOpening = true;
        GwOpenButton.IsEnabled = false;
        try
        {
            ShowConsoleView(true);
            ConsoleUrlText.Text = url;
            ConsoleStatusText.Text = "正在准备内嵌浏览器…";

            // 每次打开都重新 Bind：控件可能因为切换页面被移出可视树（原生句柄随之重建）。
            _console.Bind(ConsoleWebView, WebViewDataFolder());

            var owner = TopLevel.GetTopLevel(this) as Window;
            var opened = await _console.OpenAsync(owner);
            if (opened)
            {
                _log("已在内嵌控制台打开网关管理页：" + url + "（自动登录）");
            }
            else
            {
                var reason = _console.Status;
                _log("内嵌管理页打不开：" + reason);
                ConsoleStatusText.Text = reason + "（可点右上「在系统浏览器打开」兜底）";
            }
        }
        catch (Exception ex)
        {
            _log("内嵌管理页异常：" + ex);
            ConsoleStatusText.Text = "内嵌浏览器异常：" + ex.Message + "（可点「在系统浏览器打开」兜底）";
        }
        finally
        {
            _consoleOpening = false;
            GwOpenButton.IsEnabled = _gateway?.State.Status == GatewayStatus.Running;
        }
    }

    /// <summary>WebView2 用户数据目录：放在数据根的 tmp 下，随启动器一起可清理。</summary>
    private string WebViewDataFolder() => Path.Combine(DataRoot(), "tmp", "webview2");

    private void ShowConsoleView(bool console)
    {
        CardsView.IsVisible = !console;
        ConsoleView.IsVisible = console;
        // 控制台是全高视图；卡片列表自己有滚动区，两者切换时把顶部状态行藏起来省空间。
        StatusLine.IsVisible = !console;
    }

    /// <summary>← 返回：只把视图切回卡片列表，控制台（WebView2）保持运行，再进来还是原页面。</summary>
    private void OnConsoleBack(object? sender, RoutedEventArgs e)
    {
        ShowConsoleView(false);
        StatusLine.Text = "网关控制台已最小化到后台，点「打开管理页」可回到刚才的页面。";
    }

    private void OnConsoleReload(object? sender, RoutedEventArgs e)
    {
        if (_console is null) return;
        _console.Reload();
        ConsoleStatusText.Text = "已请求刷新…";
    }

    private async void OnConsoleSystemBrowser(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null) return;
        var url = _gateway.AdminUrl;
        var how = ArchiveUrl(url);
        var copied = await TryCopyAsync(url);
        var text = how switch
        {
            "shell" => "已请求用默认浏览器打开管理页",
            "rundll32" => "已用 rundll32 打开管理页",
            _ => "浏览器没能打开（当前会话可能没有 shell 权限）",
        };
        text += "：" + url + (copied ? "（地址已复制）" : string.Empty);
        _log(text);
        ConsoleStatusText.Text = text;
    }

    /// <summary>关闭控制台：释放 WebView2（子进程随之退出）并回到卡片列表；之后可以再打开。</summary>
    private void OnConsoleClose(object? sender, RoutedEventArgs e)
    {
        EndCookieCapture(returnToAdmin: false);
        _console?.Close();
        ShowConsoleView(false);
        StatusLine.Text = "网关控制台已关闭。";
    }

    // ---------- Cookie 抓取（夸克 / 百度 / 迅雷） ----------

    private void InitCookieDrives()
    {
        CookieDriveBox.Items.Clear();
        foreach (var drive in CookieCapture.Drives)
        {
            CookieDriveBox.Items.Add(new ComboBoxItem { Content = drive.Name, Tag = drive.Id });
        }

        // 自测入口默认隐藏：验证 GetCookiesAsync 能读到当前页（127.0.0.1）的 Cookie。
        if (Environment.GetEnvironmentVariable("CMC_COOKIE_SELFTEST") == "1")
        {
            CookieDriveBox.Items.Add(new ComboBoxItem
            {
                Content = CookieCapture.CurrentPageDrive.Name,
                Tag = CookieCapture.CurrentPageDrive.Id,
            });
        }
        CookieDriveBox.SelectedIndex = 0;
    }

    private CookieDrive? SelectedCookieDrive()
    {
        if (CookieDriveBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return null;
        if (string.Equals(id, CookieCapture.CurrentPageDrive.Id, StringComparison.Ordinal))
        {
            return CookieCapture.CurrentPageDrive;
        }
        return CookieCapture.Find(id);
    }

    /// <summary>点「抓取 Cookie」：先弹风险警告（默认焦点在取消），确认后才进入登录/抓取流程。</summary>
    private async void OnConsoleCookie(object? sender, RoutedEventArgs e)
    {
        if (_console is null || _cookieCaptureActive) return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var warning = new CookieCaptureWindow();
        var proceed = await warning.ShowDialog<bool>(owner);
        if (!proceed)
        {
            _log("已取消 Cookie 抓取（未读取任何 Cookie）");
            ConsoleStatusText.Text = "已取消 Cookie 抓取。";
            return;
        }

        _cookieCaptureActive = true;
        CookieBar.IsVisible = true;
        CookieGrabButton.IsEnabled = true;
        _log("已打开 Cookie 抓取（不会自动登录，需要用户手动扫码/输入账号）");
        await StartCookieLoginAsync(SelectedCookieDrive());
    }

    private async void OnCookieDriveChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_cookieCaptureActive) return;
        await StartCookieLoginAsync(SelectedCookieDrive());
    }

    private async Task StartCookieLoginAsync(CookieDrive? drive)
    {
        if (drive is null || _console is null) return;

        if (drive.UseCurrentPage)
        {
            // 自测项只用于验证读取链路：先回到本机管理页，避免停在刚打开的网盘登录页。
            _console.ReturnToAdmin();
            CookieHintText.Text = "自测模式：直接抓当前页面（" + (_console.CurrentUrl ?? "未知地址") + "）的 Cookie，点『抓取』。";
            return;
        }

        CookieHintText.Text = "正在打开 " + drive.Name + " 登录页…";
        var ok = await _console.OpenCapturePageAsync(drive.LoginUrl);
        CookieHintText.Text = ok
            ? "登录完成后点『抓取』（不会自动登录，也不会模拟点击）"
            : "打开登录页失败：" + (_console.LastError ?? "未知原因");
        if (ok)
        {
            _log("Cookie 抓取：已在内嵌浏览器打开 " + drive.Name + " 登录页 " + drive.LoginUrl);
        }
    }

    private async void OnCookieGrab(object? sender, RoutedEventArgs e)
    {
        if (_console is null) return;
        var drive = SelectedCookieDrive();
        if (drive is null) return;

        CookieGrabButton.IsEnabled = false;
        CookieHintText.Text = "正在读取 Cookie…";
        try
        {
            var snapshot = await _console.CaptureCookiesAsync(drive);
            CookieHintText.Text = snapshot.IsEmpty
                ? "没有读到 Cookie，可能还没登录或登录在别的域名。"
                : snapshot.SafeSummary;
            ConsoleStatusText.Text = snapshot.IsEmpty
                ? "没有读到 Cookie，可能还没登录或登录在别的域名。"
                : snapshot.SafeSummary;

            var owner = TopLevel.GetTopLevel(this) as Window;
            var result = CookieCaptureWindow.ForResult(snapshot, drive.Name);
            var back = owner is null || await result.ShowDialog<bool>(owner);
            if (back)
            {
                EndCookieCapture(returnToAdmin: true);
            }
        }
        catch (Exception ex)
        {
            CookieHintText.Text = "读取 Cookie 失败：" + ex.Message;
            _log("读取 Cookie 失败：" + ex.Message);
        }
        finally
        {
            CookieGrabButton.IsEnabled = true;
        }
    }

    private void OnCookieCancel(object? sender, RoutedEventArgs e)
    {
        EndCookieCapture(returnToAdmin: true);
    }

    private void EndCookieCapture(bool returnToAdmin)
    {
        _cookieCaptureActive = false;
        CookieBar.IsVisible = false;
        CookieHintText.Text = "登录完成后点『抓取』";
        CookieGrabButton.IsEnabled = true;
        if (returnToAdmin) _console?.ReturnToAdmin();
    }

    /// <summary>
    /// 兜底打开网址：ShellExecute（默认浏览器）→ rundll32 url.dll。
    /// 低权限/无浏览器关联时前两级会「返回成功但不弹窗」，所以返回值只用于措辞，真正的兜底是复制链接。
    /// </summary>
    private static string ArchiveUrl(string url)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
            return "shell";
        }
        catch
        {
            // 继续尝试下一级
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "rundll32.exe",
                Arguments = "url.dll,FileProtocolHandler " + url,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return "rundll32";
        }
        catch
        {
            return "failed";
        }
    }

    /// <summary>启动器数据根（CMC 的上一级，例如 G:\mc启动器\CMC）：WebView2 用户数据放它的 tmp 下。</summary>
    private string DataRoot()
    {
        try
        {
            var dir = new DirectoryInfo(_gateway!.GatewayDir);   // <root>/CMC/gateway
            return dir.Parent?.Parent?.FullName ?? AppContext.BaseDirectory;
        }
        catch
        {
            return AppContext.BaseDirectory;
        }
    }

    private void OnGatewayTogglePassword(object? sender, RoutedEventArgs e)
    {
        _pwdVisible = !_pwdVisible;
        if (sender is Button button) button.Content = _pwdVisible ? "隐藏密码" : "显示密码";
        if (_gateway is not null) RenderGateway(_gateway.State);
    }

    private async void OnGatewayCopyCredentials(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null) return;
        var pwd = _gateway.AdminPassword;
        if (string.IsNullOrEmpty(pwd))
        {
            StatusLine.Text = "还没有管理密码，请先点「一键启用」。";
            return;
        }

        var text = "管理页 " + _gateway.AdminUrl + "\n账号 admin\n密码 " + pwd;
        if (await TryCopyAsync(text))
        {
            _log("已复制网关管理页地址与账号密码（账号 admin）。");
            StatusLine.Text = "已复制：管理页地址 + 账号 admin + 密码。";
        }
    }

    private async void OnGatewayCopy(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null) return;
        var url = _gateway.WebDavUrl;
        if (await TryCopyAsync(url))
        {
            _log("已复制 WebDAV 地址：" + url);
            StatusLine.Text = "已复制 WebDAV 地址：" + url;
        }
        else
        {
            _log("复制失败，WebDAV 地址是：" + url);
            StatusLine.Text = "WebDAV 地址：" + url;
        }
    }

    private async void OnGatewayLog(object? sender, RoutedEventArgs e)
    {
        if (_gateway is null) return;
        var file = _gateway.LogFile;
        if (!File.Exists(file))
        {
            Warn("还没有网关日志：" + file);
            return;
        }

        var opened = Shell.OpenWithShell(file);
        if (!opened)
        {
            opened = Shell.RevealInFolder(file, out _);
        }

        // 低权限会话里关联程序可能拉不起来，所以路径总是复制一份，保证用户找得到。
        var copied = await TryCopyAsync(file);
        _log((opened ? "已请求打开网关日志：" : "打不开网关日志文件，路径已") +
             (copied ? "（路径同时复制到剪贴板）" : string.Empty) + "：" + file);
        StatusLine.Text = opened
            ? "已请求打开网关日志：" + file
            : "网关日志路径：" + file;
    }

    private async Task<bool> TryCopyAsync(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把网关状态刷到卡片上（徽章 / 进度 / 按钮可用性 / 出错原因）。</summary>
    private void RenderGateway(GatewayState state)
    {
        if (_gateway is null) return;

        var running = state.Status == GatewayStatus.Running;
        var busy = state.Status is GatewayStatus.Installing or GatewayStatus.Starting;
        var error = state.Status == GatewayStatus.Error;

        GwBadge.Classes.Set("ok", running);
        GwBadge.Classes.Set("busy", busy);
        GwBadge.Classes.Set("err", error);
        GwBadge.Classes.Set("mutedBadge", !running && !busy && !error);

        GwBadgeText.Foreground = error
            ? ThemeStore.Brush("DangerBrush", "#F87171")
            : busy
                ? ThemeStore.Brush("WarningBrush", "#F6C177")
                : running
                    ? ThemeStore.Brush("AccentBrush", "#3DD68C")
                    : ThemeStore.Brush("MutedBrush", "#8A99AC");

        GwBadgeText.Text = state.Status switch
        {
            GatewayStatus.Installing => state.ProgressPercent >= 0 ? $"安装中 {state.ProgressPercent}%" : "安装中…",
            GatewayStatus.Starting => "启动中…",
            GatewayStatus.Running => $"已启动 :{state.Port}",
            GatewayStatus.Error => "出错",
            _ => state.Installed ? "已安装（未启动）" : "未安装",
        };

        GwProgress.IsVisible = state.Status == GatewayStatus.Installing;
        if (state.ProgressPercent >= 0) GwProgress.Value = state.ProgressPercent;

        var detail = error
            ? state.LastError
            : string.IsNullOrWhiteSpace(state.Stage) ? null : state.Stage;
        GwDetailText.Text = detail ?? string.Empty;
        GwDetailText.IsVisible = !string.IsNullOrWhiteSpace(detail);
        GwDetailText.Foreground = error
            ? ThemeStore.Brush("DangerBrush", "#F87171")
            : ThemeStore.Brush("MutedBrush", "#8A99AC");

        // 管理页入口与登录凭据：OpenList 开箱没有默认密码，用户不看到这行就登不进去后台。
        GwCredPanel.IsVisible = running;
        GwAdminUrlText.Text = _gateway.AdminUrl;
        GwUserText.Text = "admin";
        var password = _gateway.AdminPassword;
        GwPasswordText.Text = string.IsNullOrEmpty(password)
            ? "（未生成，请重新点一键启用）"
            : _pwdVisible ? password : new string('•', 8);

        GwStopButton.IsEnabled = running || state.Status == GatewayStatus.Starting;
        GwOpenButton.IsEnabled = running;
        GwEnableButton.IsEnabled = !_gatewayBusy && !busy;
        GwLogButton.IsVisible = error || File.Exists(_gateway.LogFile);
    }

    // ---------- 配置 ----------

    private void LoadConfig()
    {
        _config = CloudSettings.Load(_paths);
        UrlBox.Text = _config.Url;
        UserBox.Text = _config.User;
        RemoteDirBox.Text = _config.RemoteDir;
        ApplyEnabledSwitch(_config.Enabled);

        PasswordBox.Text = string.Empty;
        var (password, error) = CloudSettings.ReadPassword(_paths);
        _savedPassword = password;
        _passwordError = error;
        PasswordBox.Watermark = password is not null ? "已保存（留空 = 不修改）" : "没有保存密码";
        if (error is not null)
        {
            _log(error);
            StatusLine.Text = error;
        }
        else
        {
            StatusLine.Text = _config.Url.Length == 0
                ? "还没有配置 WebDAV：填服务器地址、用户名、密码，点「保存配置」。"
                : $"已配置：{_config.Url}（远端目录 {_config.RemoteDir}，{(_config.Enabled ? "已启用" : "未启用")}）";
        }

        RemoteHintText.Text = _config.Url.Length == 0
            ? "先保存配置并测试连接。"
            : $"读取远端目录 {_config.RemoteDir}/ …";
    }

    private void ApplyEnabledSwitch(bool enabled)
    {
        _enabled = enabled;
        EnabledSwitch.Content = enabled ? "已启用" : "已关闭";
        EnabledSwitch.Classes.Set("on", enabled);
    }

    private void OnToggleEnabled(object? sender, RoutedEventArgs e)
    {
        ApplyEnabledSwitch(!_enabled);
        var message = _enabled
            ? "云存档已启用（点「保存配置」写入 cloud.json）"
            : "云存档已关闭（点「保存配置」生效）";
        _log(message);
        StatusLine.Text = message;
    }

    private async void OnSaveConfig(object? sender, RoutedEventArgs e)
    {
        try
        {
            var config = new CloudConfig
            {
                Enabled = _enabled,
                Url = (UrlBox.Text ?? string.Empty).Trim(),
                User = (UserBox.Text ?? string.Empty).Trim(),
                RemoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text),
            };

            if (config.Enabled && config.Url.Length == 0)
            {
                Warn("启用云存档前，先填写服务器地址。");
                return;
            }
            if (config.Url.Length > 0 && !config.Url.Contains("://", StringComparison.Ordinal))
            {
                // 和 WebDavClient 的宽容处理保持一致：自动补 https:// 再显示出来，别让用户以为没保存。
                config.Url = "https://" + config.Url.TrimStart('/');
            }

            // 先加密密码：DPAPI 失败时直接抛异常，配置也不会落盘（绝不会退回明文）。
            var typedPassword = PasswordBox.Text ?? string.Empty;
            if (typedPassword.Length > 0)
            {
                CloudSettings.SavePassword(_paths, typedPassword);
            }

            CloudSettings.Save(_paths, config);
            _config = config;
            UrlBox.Text = config.Url;
            RemoteDirBox.Text = config.RemoteDir;

            if (typedPassword.Length > 0)
            {
                _savedPassword = typedPassword;
                _passwordError = null;
                PasswordBox.Text = string.Empty;
                PasswordBox.Watermark = "已保存（留空 = 不修改）";
                _log("云存档：密码已用 DPAPI 加密保存到 CMC/cloud.secret（磁盘上没有明文）");
            }
            else if (_passwordError is not null)
            {
                Warn(_passwordError);
                return;
            }

            StatusLine.Text = $"配置已保存：{config.Url}，远端目录 {config.RemoteDir}，{(config.Enabled ? "已启用" : "未启用")}";
            _log("云存档配置已保存：CMC/cloud.json");
            if (config.Url.Length > 0) await RefreshRemoteAsync();
        }
        catch (Exception ex)
        {
            _log("保存云存档配置失败：" + ex.Message);
            StatusLine.Text = "保存失败：" + ex.Message;
        }
    }

    private async void OnTest(object? sender, RoutedEventArgs e)
    {
        var original = TestButton.Content;
        TestButton.IsEnabled = false;
        TestButton.Content = "测试中…";
        try
        {
            var url = (UrlBox.Text ?? string.Empty).Trim();
            if (url.Length == 0)
            {
                Warn("还没有填写 WebDAV 服务器地址。");
                return;
            }

            using var client = new WebDavClient(url, (UserBox.Text ?? string.Empty).Trim(), EffectivePassword());
            StatusLine.Text = "正在连接 " + client.BaseUrl + " …";
            var message = await Task.Run(() => client.TestAsync());
            _log(message);
            StatusLine.Text = message;
            await RefreshRemoteAsync();
        }
        catch (Exception ex)
        {
            _log("测试连接失败：" + ex.Message);
            StatusLine.Text = "测试连接失败：" + ex.Message;
        }
        finally
        {
            TestButton.IsEnabled = true;
            TestButton.Content = original;
        }
    }

    /// <summary>输入框里有新密码就用新的，否则用内存里解密出来的旧密码。</summary>
    private string EffectivePassword()
    {
        var typed = PasswordBox.Text ?? string.Empty;
        return typed.Length > 0 ? typed : _savedPassword ?? string.Empty;
    }

    // ---------- 本地存档 ----------

    private void RefreshLocal()
    {
        var worlds = CloudSaves.ListLocalWorlds(_paths);
        LocalList.Children.Clear();
        LocalEmptyText.IsVisible = worlds.Count == 0;
        foreach (var world in worlds) LocalList.Children.Add(BuildLocalRow(world));

        var total = worlds.Sum(world => world.Size);
        LocalHintText.Text = worlds.Count == 0
            ? "没有找到本地存档（只认含 level.dat 的目录）。"
            : $"{worlds.Count} 个世界，共 {Humanize.Bytes(total)}；上传会把整个世界目录打成 zip。";
    }

    private Control BuildLocalRow(LocalWorld world)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,90,150,Auto") };

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = world.LevelName,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        info.Children.Add(new TextBlock
        {
            Text = "目录 " + world.Name,
            FontSize = 11,
            Opacity = 0.55,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        grid.Children.Add(info);

        var size = new TextBlock
        {
            Text = Humanize.Bytes(world.Size),
            FontSize = 12,
            Opacity = 0.8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);

        var time = new TextBlock
        {
            Text = world.Modified.ToString("yyyy-MM-dd HH:mm"),
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(time, 2);
        grid.Children.Add(time);

        var upload = new Button
        {
            Content = "上传到云端",
            Classes = { "ghost", "tiny" },
            VerticalAlignment = VerticalAlignment.Center,
            Tag = world,
        };
        AutomationProperties.SetAutomationId(upload, "cloud-upload-" + world.Name);
        upload.Click += OnUploadClicked;
        Grid.SetColumn(upload, 3);
        grid.Children.Add(upload);

        return RowBorder(grid);
    }

    private void OnRefreshLocal(object? sender, RoutedEventArgs e) => RefreshLocal();

    // ---------- 远端备份 ----------

    private async Task RefreshRemoteAsync()
    {
        if (_remoteBusy) return;
        var url = (UrlBox.Text ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            RemoteList.Children.Clear();
            RemoteEmptyText.IsVisible = true;
            RemoteHintText.Text = "还没有配置服务器地址。";
            return;
        }

        _remoteBusy = true;
        RemoteRefreshButton.IsEnabled = false;
        try
        {
            using var client = new WebDavClient(url, (UserBox.Text ?? string.Empty).Trim(), EffectivePassword());
            var remoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text);
            RemoteHintText.Text = $"读取 {remoteDir}/ …";
            var backups = await CloudSaves.ListRemoteBackups(client, remoteDir);
            RenderRemote(backups, remoteDir);
            RemoteHintText.Text = backups.Count == 0
                ? $"远端目录 {remoteDir}/ 里还没有备份（上传后会出现在这里）。"
                : $"远端目录 {remoteDir}/：{backups.Count} 个备份，共 {Humanize.Bytes(backups.Sum(backup => Math.Max(0, backup.Size)))}。";
        }
        catch (Exception ex)
        {
            RemoteList.Children.Clear();
            RemoteEmptyText.IsVisible = true;
            RemoteHintText.Text = "读取云端列表失败：" + ex.Message;
            _log("读取云端备份列表失败：" + ex.Message);
        }
        finally
        {
            _remoteBusy = false;
            RemoteRefreshButton.IsEnabled = true;
        }
    }

    private void RenderRemote(List<RemoteBackup> backups, string remoteDir)
    {
        RemoteList.Children.Clear();
        RemoteEmptyText.IsVisible = backups.Count == 0;
        foreach (var backup in backups) RemoteList.Children.Add(BuildRemoteRow(backup));
    }

    private Control BuildRemoteRow(RemoteBackup backup)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,90,150,Auto") };

        var name = new TextBlock
        {
            Text = backup.FileName,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(name);

        var size = new TextBlock
        {
            Text = backup.Size >= 0 ? Humanize.Bytes(backup.Size) : "未知",
            FontSize = 12,
            Opacity = 0.8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);

        var time = new TextBlock
        {
            Text = backup.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知",
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(time, 2);
        grid.Children.Add(time);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var download = new Button { Content = "下载并恢复", Classes = { "ghost", "tiny" }, Tag = backup };
        AutomationProperties.SetAutomationId(download, "cloud-download-" + backup.Name);
        download.Click += OnDownloadClicked;
        actions.Children.Add(download);

        var delete = new Button { Content = "删除", Classes = { "ghost", "tiny" }, Tag = backup };
        AutomationProperties.SetAutomationId(delete, "cloud-del-" + backup.Name);
        delete.Click += OnDeleteClicked;
        actions.Children.Add(delete);

        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        return RowBorder(grid);
    }

    private void OnRefreshRemote(object? sender, RoutedEventArgs e) => _ = RefreshRemoteAsync();

    // ---------- 上传 / 下载 / 删除 ----------

    private void OnUploadClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LocalWorld world }) return;
        if (!_enabled)
        {
            Warn("云存档未启用：先打开「启用云存档」并点「保存配置」。");
            return;
        }

        WebDavClient client;
        try
        {
            client = new WebDavClient((UrlBox.Text ?? string.Empty).Trim(),
                (UserBox.Text ?? string.Empty).Trim(), EffectivePassword());
        }
        catch (Exception ex)
        {
            Warn("上传失败：" + ex.Message);
            return;
        }

        var fileName = world.Name + ".zip";
        // 界面控件的值必须在 UI 线程取好再进后台任务，否则后台线程读 TextBox.Text 会抛
        // "Call from invalid thread"（第一版就是这么挂的）。
        var remoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text);
        var packed = 0L;
        _log($"上传中 {fileName}");
        StatusLine.Text = $"上传中：{fileName}";

        var task = _tasks.Enqueue($"上传 {fileName}", "cloud-upload",
            new[] { ("zip", "打包存档"), ("upload", "上传") },
            async (launcherTask, ct) =>
            {
                try
                {
                    _tasks.Report(launcherTask, new InstallProgress { Phase = "zip", Current = world.Name });
                    var backup = await CloudSaves.UploadWorldAsync(
                        client, _paths, world, remoteDir, _log,
                        new Progress<double>(fraction => _tasks.Report(launcherTask, new InstallProgress
                        {
                            Phase = "upload",
                            Current = fileName,
                            BytesTotal = packed,
                            BytesDone = (long)(packed * fraction),
                        })),
                        size => packed = size,
                        ct);
                    _tasks.Report(launcherTask, new InstallProgress
                    {
                        Phase = "upload",
                        Current = fileName,
                        BytesTotal = backup.Size,
                        BytesDone = backup.Size,
                    });
                }
                finally
                {
                    client.Dispose();
                }
            });

        _ = FinishUploadAsync(task, fileName);
    }

    private async Task FinishUploadAsync(LauncherTask task, string fileName)
    {
        try { await task.Completion; } catch (Exception) { }
        if (task.Status == Core.Tasks.TaskStatus.Done)
        {
            _log($"已完成 {fileName}");
            StatusLine.Text = $"上传完成：{fileName}（{Humanize.Bytes(task.BytesTotal)}）";
            RefreshLocal();
            await RefreshRemoteAsync();
            // 上传完成后把「云端备份」滚进视野：否则新备份在可视区下方，用户会以为没传上去。
            RemoteCard.BringIntoView();
        }
        else
        {
            StatusLine.Text = $"上传失败：{task.Error ?? "未知原因"}";
        }
    }

    private async void OnDownloadClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RemoteBackup backup }) return;

        var confirmed = await ConfirmAsync(
            "下载并恢复「" + backup.Name + "」",
            "会把云端备份下载到 .minecraft/saves/" + backup.Name + "。\n\n" +
            "如果本地已经有同名存档，会先把它改名成 " + backup.Name + ".bak-<时间戳> 留档，不会覆盖丢档。");
        if (!confirmed) return;

        WebDavClient client;
        try
        {
            client = new WebDavClient((UrlBox.Text ?? string.Empty).Trim(),
                (UserBox.Text ?? string.Empty).Trim(), EffectivePassword());
        }
        catch (Exception ex)
        {
            Warn("下载失败：" + ex.Message);
            return;
        }

        _log($"下载中 {backup.FileName}");
        StatusLine.Text = $"下载中：{backup.FileName}";

        var task = _tasks.Enqueue($"恢复 {backup.Name}", "cloud-download",
            new[] { ("download", "下载备份"), ("extract", "解压恢复") },
            async (launcherTask, ct) =>
            {
                try
                {
                    _tasks.Report(launcherTask, new InstallProgress
                    {
                        Phase = "download",
                        Current = backup.FileName,
                        BytesTotal = Math.Max(0, backup.Size),
                    });
                    var result = await CloudSaves.RestoreBackupAsync(
                        client, _paths, backup, _log,
                        new Progress<double>(fraction => _tasks.Report(launcherTask, new InstallProgress
                        {
                            Phase = "download",
                            Current = backup.FileName,
                            BytesTotal = Math.Max(0, backup.Size),
                            BytesDone = (long)(Math.Max(0, backup.Size) * fraction),
                        })),
                        ct);
                    _tasks.Report(launcherTask, new InstallProgress { Phase = "extract", Current = backup.Name });
                    if (result.MovedAside is not null)
                    {
                        _log($"已完成 恢复 {backup.Name}（原存档已备份为 {Path.GetFileName(result.MovedAside)}）");
                    }
                    else
                    {
                        _log($"已完成 恢复 {backup.Name}");
                    }
                }
                finally
                {
                    client.Dispose();
                }
            });

        _ = FinishDownloadAsync(task, backup);
    }

    private async Task FinishDownloadAsync(LauncherTask task, RemoteBackup backup)
    {
        try { await task.Completion; } catch (Exception) { }
        if (task.Status == Core.Tasks.TaskStatus.Done)
        {
            StatusLine.Text = $"恢复完成：{backup.Name}";
            RefreshLocal();
            await RefreshRemoteAsync();
            RemoteCard.BringIntoView();
        }
        else
        {
            StatusLine.Text = $"恢复失败：{task.Error ?? "未知原因"}";
        }
    }

    private async void OnDeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RemoteBackup backup }) return;
        var confirmed = await ConfirmAsync("删除云端备份「" + backup.Name + "」",
            "只删除服务器上的 " + backup.FileName + "，本地存档不受影响。删除后无法恢复。");
        if (!confirmed) return;

        try
        {
            using var client = new WebDavClient((UrlBox.Text ?? string.Empty).Trim(),
                (UserBox.Text ?? string.Empty).Trim(), EffectivePassword());
            var remotePath = CloudSaves.Combine(CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text), backup.FileName);
            await Task.Run(() => client.DeleteAsync(remotePath));
            _log($"已完成 删除 {backup.FileName}");
            StatusLine.Text = $"已删除云端备份：{backup.FileName}";
            await RefreshRemoteAsync();
        }
        catch (Exception ex)
        {
            _log("删除云端备份失败：" + ex.Message);
            StatusLine.Text = "删除失败：" + ex.Message;
        }
    }

    // ---------- 任务进度区 ----------

    private void OnClearTasks(object? sender, RoutedEventArgs e)
    {
        _tasks.ClearFinished();
        RenderTasks();
    }

    private void RenderTasks()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RenderTasks);
            return;
        }

        var snapshot = _tasks.Snapshot();
        var alive = snapshot.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _taskRows.Keys.ToList())
        {
            if (alive.Contains(id)) continue;
            TaskList.Children.Remove(_taskRows[id].Root);
            _taskRows.Remove(id);
        }

        foreach (var task in snapshot)
        {
            if (!_taskRows.TryGetValue(task.Id, out var row))
            {
                row = CreateTaskRow(task);
                _taskRows[task.Id] = row;
                TaskList.Children.Add(row.Root);
            }
            UpdateTaskRow(task, row);
        }

        var (done, total, any) = _tasks.Totals();
        TotalBar.Value = any && total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : 0d;
        TaskSummaryText.Text = !any
            ? "暂无任务"
            : total > 0
                ? $"{Humanize.Bytes(done)} / {Humanize.Bytes(total)} · {Humanize.Speed(_tasks.TotalSpeed())}"
                : "准备中…";
    }

    private TaskRow CreateTaskRow(LauncherTask task)
    {
        var stage = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var detail = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var bar = new ProgressBar { Height = 4, Minimum = 0, Maximum = 1 };
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(stage);
        stack.Children.Add(detail);
        stack.Children.Add(bar);
        var root = new Border
        {
            Background = ThemeStore.Brush("Ink850Brush", "#0E1620"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = stack,
        };
        return new TaskRow { Root = root, Bar = bar, Stage = stage, Detail = detail };
    }

    private static void UpdateTaskRow(LauncherTask task, TaskRow row)
    {
        row.Stage.Text = task.IsFinished ? task.Title + " · " + task.StatusLabel : task.Title + " · " + task.Stage;
        row.Bar.Value = Math.Clamp(task.Fraction, 0d, 1d);
        if (task.IsFinished)
        {
            row.Detail.Text = string.IsNullOrEmpty(task.Error) ? task.StatusLabel : task.StatusLabel + "：" + task.Error;
        }
        else
        {
            var parts = new[] { task.ByteText, task.SpeedText, task.EtaText }
                .Where(part => !string.IsNullOrEmpty(part));
            row.Detail.Text = string.Join(" · ", parts);
        }
    }

    // ---------- 小工具 ----------

    private static Border RowBorder(Control child) => new()
    {
        Background = ThemeStore.Brush("Ink850Brush", "#0E1620"),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(10),
        Child = child,
    };

    private void Warn(string message)
    {
        _log(message);
        StatusLine.Text = message;
    }

    /// <summary>自绘确认窗（深色 #0B1018），风格对齐 InstancePage.ConfirmAsync。</summary>
    private async Task<bool> ConfirmAsync(string title, string message)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
            ShowInTaskbar = false,
        };

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var body = new TextBlock
        {
            Text = message,
            Classes = { "muted" },
            TextWrapping = TextWrapping.Wrap,
        };
        var ok = new Button { Content = "确定", Classes = { "primary" } };
        var cancel = new Button { Content = "取消", Classes = { "ghost" } };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        ok.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(owner);
    }

    private sealed class TaskRow
    {
        public required Border Root { get; init; }
        public required ProgressBar Bar { get; init; }
        public required TextBlock Stage { get; init; }
        public required TextBlock Detail { get; init; }
    }
}
