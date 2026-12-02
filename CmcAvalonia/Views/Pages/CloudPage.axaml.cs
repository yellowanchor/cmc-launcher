using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Gateway.Browser;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Tasks;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Controls;
using CmcAvalonia.Views.Dialogs;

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

    /// <summary>「当前选中实例」的来源（由 MainWindow 注入）；为空时退回 cloud.json 的 lastInstanceId / 第一个实例。</summary>
    private readonly Func<InstanceInfo?>? _instanceProvider;

    /// <summary>远端列表缓存：分组渲染、内容摘要回填、删除都要用，不能每次从控件里反推。</summary>
    private List<RemotePackage> _remotePackages = new();

    /// <summary>zip 内 manifest 的内容摘要（key = 远端路径）。只对 ≤4MB 的包自动读，避免把大存档全下载一遍。</summary>
    private readonly Dictionary<string, string> _contentCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _contentBusy;

    /// <summary>内置网盘网关（OpenList）；页面生命周期内只建一个，退出时由 MainWindow 统一停进程。</summary>
    private GatewayService? _gateway;
    private bool _gatewayBusy;

    /// <summary>内嵌管理页控制台（页面里就地切换的视图，不再开独立浏览器窗口）。</summary>
    private GatewayConsoleModule? _console;
    private bool _consoleOpening;

    /// <summary>Cookie 抓取工具条是否展开（展开时切换网盘会自动导航到登录页）。</summary>
    private bool _cookieCaptureActive;

    /// <summary>从「已挂载网盘 → 更新 Cookie」进入时为 true：抓完走 storage/update，只改 cookie。</summary>
    private bool _updateMode;
    private int? _updateStorageId;

    /// <summary>OpenList 管理 API 客户端 + 自动挂载编排（整页一个，token 由控制台会话提供）。</summary>
    private StorageMounter? _mounter;
    private List<MountedStorage> _mountedItems = new();
    private bool _mountedBusy;
    private bool _mountedLoaded;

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

    public CloudPage(CmcPaths paths, Action<string> log, Func<InstanceInfo?>? instanceProvider = null) : this()
    {
        _paths = paths;
        _log = log;
        _instanceProvider = instanceProvider;
        _tasks = new TaskCenter(2, log);
        _tasks.Changed += (_, _) => Dispatcher.UIThread.Post(RenderTasks);

        ConfigPathText.Text = "配置文件：" + CloudSettings.ConfigFile(paths);
        RenderTasks();

        _gateway = new GatewayService(paths, log);
        _gateway.StateChanged += state => Dispatcher.UIThread.Post(() => RenderGateway(state));
        GwPathText.Text = "安装目录：" + _gateway.GatewayDir + "（数据在 data/，日志：" + _gateway.LogFile + "）";
        RenderGateway(_gateway.State);
        _gateway.RefreshInstalledState();

        _console = new GatewayConsoleModule(_gateway, log);
        _console.StatusChanged += status => Dispatcher.UIThread.Post(() => ConsoleStatusText.Text = status);
        _console.NavigationFinished += (ok, url) => Dispatcher.UIThread.Post(() =>
        {
            if (ok)
            {
                HideConsoleLoading();
                return;
            }
            ConsoleLoadingText.Text = "页面没加载出来";
            ConsoleLoadingHint.Text = (_console?.LastError ?? "原因未知") +
                                      "\n可点「刷新」重试，或右上「在系统浏览器打开」兜底。";
        });
        _mounter = new StorageMounter(_gateway, force => _console!.GetAdminTokenAsync(force));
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
            // 内置网关固定走 OpenList HTTP API（/dav 对 admin 只读，MKCOL/PUT 都是 403）。
            config.Transport = CloudTransportFactory.AutoMode;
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
            var message = string.Empty;
            try
            {
                using var transport = CloudTransportFactory.Create(config, config.Url, config.User, password, _gateway, _log);
                if (transport is OpenListTransport openList) await openList.ResolveMountAsync();
                AdoptResolvedMount(transport);
                message = await transport.TestAsync();
                _log("网关自检：" + message);
                StatusLine.Text = message + "｜" + TransportText();
            }
            catch (Exception testError)
            {
                // 自检失败不该把「一键启用」整个判失败：网关已经起来了，用户还能去网页后台挂网盘。
                _log("网关自检失败：" + testError.Message);
                StatusLine.Text = "网关已启动，但云存档自检失败：" + testError.Message;
            }
            try
            {
                await RefreshRemoteAsync();
            }
            catch (Exception remoteError)
            {
                _log("远端备份列表暂时没刷新出来（不影响网关使用）：" + remoteError.Message);
            }
            _log($"内置网关已就绪：管理页 http://127.0.0.1:{port}/ ，备份走 OpenList HTTP API（WebDAV 仅供外部网盘）");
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
            var opened = await EnsureConsoleAsync();
            if (opened)
            {
                _log("已在内嵌控制台打开网关管理页：" + url + "（自动登录）");
                _ = RefreshMountedAsync();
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

    /// <summary>
    /// 确保内嵌控制台已打开（卡片里的「更新 Cookie」不需要用户先手动点「打开管理页」）。
    /// 已打开时直接复用，不重建 WebView2。
    /// </summary>
    private async Task<bool> EnsureConsoleAsync()
    {
        if (_console is null || _gateway is null) return false;

        // 「← 返回」只是把视图切回卡片列表，控制台仍处于打开态（WebView2 继续跑）。
        // 这里必须先切回控制台视图，再强制重建一次控制器：宿主子窗口在此期间可能已被
        // Avalonia 销毁重建，复用旧控制器就会得到空白页（表现为「返回后再打开进不去」）。
        if (_console.IsOpen)
        {
            ShowConsoleView(true);
            ConsoleUrlText.Text = _gateway.AdminUrl;
            ConsoleStatusText.Text = "正在恢复内嵌浏览器…";
            ShowConsoleLoading("正在恢复内嵌浏览器…");
            var ownerBack = TopLevel.GetTopLevel(this) as Window;
            var restored = await _console.ReopenAsync(ownerBack);
            if (!restored) ConsoleStatusText.Text = _console.Status + "（可点右上「在系统浏览器打开」兜底）";
            return restored;
        }

        ShowConsoleView(true);
        ConsoleUrlText.Text = _gateway.AdminUrl;
        ConsoleStatusText.Text = "正在准备内嵌浏览器…";
        ShowConsoleLoading("正在启动内嵌浏览器…");

        // 每次打开都重新 Bind：控件可能因为切换页面被移出可视树（原生句柄随之重建）。
        _console.Bind(ConsoleWebView, WebViewDataFolder());
        var owner = TopLevel.GetTopLevel(this) as Window;
        var opened = await _console.OpenAsync(owner);
        if (!opened)
        {
            ConsoleStatusText.Text = _console.Status + "（可点右上「在系统浏览器打开」兜底）";
        }
        return opened;
    }

    /// <summary>WebView2 用户数据目录：放在数据根的 tmp 下，随启动器一起可清理。</summary>
    private string WebViewDataFolder() => Path.Combine(DataRoot(), "tmp", "webview2");

    private LoadingSplashWindow? _splash;

    /// <summary>顶层小窗形式的加载提示（原生 WebView2 子窗口盖不住页内覆盖层，只能另开窗口）。</summary>
    private void ShowLoadingSplash(string text, string? hint = null)
    {
        try
        {
            if (_splash is null)
            {
                _splash = new LoadingSplashWindow();
                if (TopLevel.GetTopLevel(this) is Window owner) _splash.Show(owner);
                else _splash.Show();
            }
            _splash.SetText(text, hint);
            _log("加载提示窗：显示「" + text + "」");
        }
        catch (Exception ex)
        {
            _log("加载提示窗显示失败：" + ex.Message);
        }
    }

    private void CloseLoadingSplash()
    {
        var had = _splash is not null;
        try { _splash?.Close(); } catch { /* 已经关掉就算了 */ }
        _splash = null;
        if (had) _log("加载提示窗：已关闭");
    }

    private void ShowConsoleLoading(string text, string? hint = null)
    {
        // 原生子窗口盖在 Avalonia 之上，页内覆盖层盖不住它；加载提示改用独立小窗（见 ShowLoadingSplash）。
        ConsoleLoadingText.Text = text;
        ConsoleLoadingHint.Text = hint ?? "首次进入需要创建 WebView2 会话，通常 1–3 秒；随后会加载 OpenList 管理页。";
        ConsoleLoading.IsVisible = true;
        ShowLoadingSplash(text, hint);
    }

    private void HideConsoleLoading()
    {
        ConsoleLoading.IsVisible = false;
        CloseLoadingSplash();
    }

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
        _ = RefreshMountedAsync();
    }

    private void OnConsoleReload(object? sender, RoutedEventArgs e)
    {
        ShowLoadingSplash("正在重新加载管理页…", "页面没出来会一直停在这里；可再点「刷新」或右上「在系统浏览器打开」。");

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
        ConsoleLoading.IsVisible = false;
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

    /// <summary>工具条里的「抓取 Cookie」：与卡片「更新 Cookie」共用同一套流程（update=false）。</summary>
    private async void OnConsoleCookie(object? sender, RoutedEventArgs e)
    {
        await BeginCookieFlowAsync(SelectedCookieDrive(), update: false);
    }

    /// <summary>
    /// 统一的「警告 → 打开登录页 → 抓取」入口。
    /// <paramref name="update"/> = true 时来自「已挂载网盘 → 更新 Cookie」，
    /// 抓完只对已有存储做 storage/update（只换 addition 里的 cookie）。
    /// </summary>
    private async Task BeginCookieFlowAsync(CookieDrive? drive, bool update)
    {
        if (_console is null || drive is null || _cookieCaptureActive) return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        _updateMode = update;
        var warning = CookieCaptureWindow.ForWarning(update);
        var proceed = await warning.ShowDialog<bool>(owner);
        if (!proceed)
        {
            _updateMode = false;
            _updateStorageId = null;
            _log("已取消 Cookie 抓取（未读取任何 Cookie）");
            ConsoleStatusText.Text = "已取消 Cookie 抓取。";
            return;
        }

        if (!await EnsureConsoleAsync())
        {
            _updateMode = false;
            _log("Cookie 抓取失败：内嵌浏览器没准备好");
            return;
        }

        _cookieCaptureActive = true;
        CookieBar.IsVisible = true;
        CookieGrabButton.IsEnabled = true;
        CookieGrabButton.Content = update ? "抓取并更新" : "抓取";
        SelectCookieDrive(drive);
        _log(update
            ? "已打开 Cookie 抓取（更新 " + drive.Name + " 的已挂载存储；不会自动登录）"
            : "已打开 Cookie 抓取（不会自动登录，需要用户手动扫码/输入账号）");
        await StartCookieLoginAsync(drive);
    }

    /// <summary>把工具条下拉框切到指定网盘（从卡片进入时用）。</summary>
    private void SelectCookieDrive(CookieDrive drive)
    {
        foreach (var item in CookieDriveBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string id && string.Equals(id, drive.Id, StringComparison.Ordinal))
            {
                CookieDriveBox.SelectedItem = item;
                return;
            }
        }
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

        var wasUpdate = _updateMode;
        var updateId = _updateStorageId;
        if (wasUpdate && updateId is int id)
        {
            // 用户可能在工具条里换了网盘：驱动对不上就不许 update，避免把 Cookie 写进别的存储。
            var target = _mountedItems.FirstOrDefault(x => x.Id == id);
            if (target is null || !string.Equals(StorageMounter.DriveIdForDriver(target.Driver), drive.Id, StringComparison.Ordinal))
            {
                wasUpdate = false;
                updateId = null;
            }
        }

        CookieGrabButton.IsEnabled = false;
        CookieHintText.Text = "正在读取 Cookie…";
        try
        {
            var snapshot = await _console.CaptureCookiesAsync(drive);
            snapshot = ApplyTestCookieHook(drive, snapshot);
            CookieHintText.Text = snapshot.IsEmpty
                ? "没有读到 Cookie，可能还没登录或登录在别的域名。"
                : snapshot.SafeSummary;
            ConsoleStatusText.Text = CookieHintText.Text;

            MountOutcome? outcome = null;
            if (!snapshot.IsEmpty && !snapshot.Header.Contains('\n'))
            {
                CookieHintText.Text = "已读到 Cookie，正在自动" + (wasUpdate ? "更新存储" : "建存储") + "…";
                ConsoleStatusText.Text = CookieHintText.Text;
                outcome = await MountCookieAsync(drive, snapshot.Header, null, wasUpdate ? updateId : null);
                CookieHintText.Text = outcome?.Message ?? CookieHintText.Text;
                ConsoleStatusText.Text = CookieHintText.Text;
                await RefreshMountedAsync();
            }

            _updateMode = false;
            _updateStorageId = null;
            CookieGrabButton.Content = "抓取";

            var owner = TopLevel.GetTopLevel(this) as Window;
            var result = CookieCaptureWindow.ForResult(snapshot, drive.Name, outcome, wasUpdate);
            if (outcome is not null)
            {
                var cookie = snapshot.Header;
                result.MountPathRetryRequested += async path =>
                {
                    var retry = await MountCookieAsync(drive, cookie, path, null);
                    result.ApplyMountOutcome(retry ?? new MountOutcome
                    {
                        Attempted = true,
                        Message = "重新挂载失败：没有拿到结果",
                    });
                    await RefreshMountedAsync();
                };
            }

            var back = owner is null || await result.ShowDialog<bool>(owner);
            if (result.ManualFillRequested)
            {
                await OpenManualFillAsync(drive, snapshot);
            }
            else if (back)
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
            _updateMode = false;
            _updateStorageId = null;
            CookieGrabButton.Content = "抓取";
            CookieGrabButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 联调钩子：<c>CMC_COOKIE_SELFTEST=1</c> 时允许用假 Cookie 覆盖抓取结果
    /// （环境变量 <c>CMC_COOKIE_FAKE</c>，或文件 &lt;数据根&gt;/tmp/cookie-fake.txt），
    /// 这样验证「建存储 / 更新 Cookie」时不需要把真实凭据写进截图和日志。
    /// </summary>
    private CookieSnapshot ApplyTestCookieHook(CookieDrive drive, CookieSnapshot snapshot)
    {
        if (Environment.GetEnvironmentVariable("CMC_COOKIE_SELFTEST") != "1") return snapshot;

        var fake = Environment.GetEnvironmentVariable("CMC_COOKIE_FAKE");
        if (string.IsNullOrWhiteSpace(fake))
        {
            try
            {
                var file = Path.Combine(DataRoot(), "tmp", "cookie-fake.txt");
                if (File.Exists(file)) fake = File.ReadAllText(file).Trim();
            }
            catch (Exception ex)
            {
                _log("读取假 Cookie 文件失败：" + ex.Message);
            }
        }
        if (string.IsNullOrWhiteSpace(fake)) return snapshot;

        _log("自测模式：用假 Cookie 覆盖抓取结果（" + fake.Length + " 字符，不记录内容）");
        return CookieCapture.Fake(drive, fake);
    }

    private async Task<MountOutcome?> MountCookieAsync(CookieDrive drive, string cookieHeader, string? mountPath, int? updateId)
    {
        if (_mounter is null) return null;
        try
        {
            var outcome = await _mounter.MountCookieAsync(drive, cookieHeader, mountPath, updateId);
            _log("自动挂载：" + outcome.Message +
                 (string.IsNullOrWhiteSpace(outcome.AdditionMasked) ? "" : "；addition（打码）" + outcome.AdditionMasked));
            if (!string.IsNullOrWhiteSpace(outcome.Raw)) _log("自动挂载响应：" + outcome.Raw);
            return outcome;
        }
        catch (Exception ex)
        {
            _log("自动挂载异常：" + ex);
            return new MountOutcome
            {
                Attempted = true,
                Message = "自动挂载异常：" + ex.Message,
                Raw = ex.Message,
            };
        }
    }

    private void OnCookieCancel(object? sender, RoutedEventArgs e)
    {
        EndCookieCapture(returnToAdmin: true);
    }

    private void EndCookieCapture(bool returnToAdmin)
    {
        _cookieCaptureActive = false;
        _updateMode = false;
        _updateStorageId = null;
        CookieBar.IsVisible = false;
        CookieHintText.Text = "登录完成后点『抓取』";
        CookieGrabButton.Content = "抓取";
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

        // 网关刚跑起来时拉一次挂载列表（RenderGateway 由 StateChanged 驱动，不会重复刷）。
        if (running && !_mountedLoaded && _mounter is not null)
        {
            _mountedLoaded = true;
            _ = RefreshMountedAsync();
        }
        else if (!running)
        {
            _mountedLoaded = false;
            _mountedItems.Clear();
            MountedList.Children.Clear();
            MountedEmptyText.IsVisible = true;
            MountedHintText.Text = "网关未启动：点「一键启用」后会自动列出已挂载的夸克 / 百度 / 迅雷。";
        }
    }

    // ---------- 已挂载网盘（OpenList storage/list） ----------

    private async void OnRefreshMounted(object? sender, RoutedEventArgs e) => await RefreshMountedAsync();

    /// <summary>读 storage/list，过滤出夸克 / 百度 / 迅雷三类驱动并重画列表。</summary>
    private async Task RefreshMountedAsync()
    {
        if (_mounter is null || _gateway is null) return;
        if (_gateway.State.Status != GatewayStatus.Running)
        {
            MountedHintText.Text = "网关未启动：点「一键启用」后会自动列出已挂载的夸克 / 百度 / 迅雷。";
            return;
        }
        if (_mountedBusy) return;

        _mountedBusy = true;
        MountedRefreshButton.IsEnabled = false;
        MountedHintText.Text = "正在读取已挂载存储…";
        try
        {
            var result = await _mounter.ListMountedStoragesAsync();
            if (!result.Ok)
            {
                MountedHintText.Text = "读取挂载列表失败：" + result.Error;
                return;
            }

            _mountedItems = result.Items
                .OrderBy(x => x.MountPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            RenderMounted();
            MountedHintText.Text = _mountedItems.Count == 0
                ? "还没有挂载夸克 / 百度 / 迅雷 三类网盘。"
                : "共 " + _mountedItems.Count + " 个挂载。Cookie 过期时点「更新 Cookie」重新抓一次，只改 cookie，不动挂载路径。";
            _mountedLoaded = true;
        }
        catch (Exception ex)
        {
            MountedHintText.Text = "读取挂载列表异常：" + ex.Message;
        }
        finally
        {
            _mountedBusy = false;
            MountedRefreshButton.IsEnabled = true;
        }
    }

    private void RenderMounted()
    {
        MountedList.Children.Clear();
        MountedEmptyText.IsVisible = _mountedItems.Count == 0;
        foreach (var item in _mountedItems) MountedList.Children.Add(BuildMountedRow(item));
    }

    /// <summary>一行：中文驱动名 / mount_path / 状态 Badge / 更新 Cookie（红色描边）。</summary>
    private Control BuildMountedRow(MountedStorage item)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1.15*,1.35*,Auto,Auto"),
            Margin = new Thickness(0, 2, 0, 2),
        };

        var name = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock
        {
            Text = item.ZhName,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeStore.Brush("TextBrush", "#E6EDF6"),
        });
        name.Children.Add(new TextBlock
        {
            Text = item.Driver + (item.Disabled ? " · 已停用" : ""),
            FontSize = 10.5,
            Foreground = ThemeStore.Brush("MutedBrush", "#8A99AC"),
        });
        row.Children.Add(name);

        var path = new TextBlock
        {
            Text = item.MountPath,
            Margin = new Thickness(0, 0, 10, 0),
        };
        path.Classes.Add("mono");
        Grid.SetColumn(path, 1);
        row.Children.Add(path);

        var badge = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        badge.Classes.Add("badge");
        badge.Classes.Set("ok", item.IsWork && !item.Disabled);
        badge.Classes.Set("mutedBadge", item.Disabled);
        badge.Classes.Set("err", !item.IsWork && !item.Disabled);
        badge.Child = new TextBlock
        {
            Text = item.StateText,
            FontSize = 11,
            Foreground = item.Disabled
                ? ThemeStore.Brush("MutedBrush", "#8A99AC")
                : item.IsWork
                    ? ThemeStore.Brush("AccentBrush", "#3DD68C")
                    : ThemeStore.Brush("DangerBrush", "#F87171"),
        };
        Grid.SetColumn(badge, 2);
        row.Children.Add(badge);

        var button = new Button
        {
            Content = "更新 Cookie",
            Tag = item.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Classes.Add("dangerOutline");
        AutomationProperties.SetAutomationId(button, "st-update-" + item.Id);
        button.Click += OnUpdateMounted;
        Grid.SetColumn(button, 3);
        row.Children.Add(button);

        return row;
    }

    /// <summary>「更新 Cookie」：警告框 → 该网盘登录页 → 抓取 → storage/update（只改 cookie）→ 刷新列表。</summary>
    private async void OnUpdateMounted(object? sender, RoutedEventArgs e)
    {
        if (_mounter is null || _console is null) return;
        if (sender is not Button button || button.Tag is not int id) return;
        if (_gateway?.State.Status != GatewayStatus.Running)
        {
            MountedHintText.Text = "网关没在运行，先点「一键启用」。";
            return;
        }

        var item = _mountedItems.FirstOrDefault(x => x.Id == id);
        if (item is null)
        {
            MountedHintText.Text = "该挂载已不在列表里，请点「刷新挂载列表」。";
            return;
        }

        var driveId = StorageMounter.DriveIdForDriver(item.Driver);
        var drive = driveId is null ? null : CookieCapture.Find(driveId);
        if (drive is null)
        {
            MountedHintText.Text = "找不到 " + item.Driver + " 对应的网盘抓取配置。";
            return;
        }

        _updateMode = true;
        _updateStorageId = item.Id;
        MountedHintText.Text = "正在打开 " + item.ZhName + "（" + item.MountPath + "）的更新流程…";
        await BeginCookieFlowAsync(drive, update: true);
    }

    // ---------- 「在添加页手动填写」（best-effort 注入） ----------

    /// <summary>
    /// 结果面板的兜底：导航到 /@manage/storages，并尽量点开对应驱动、把 Cookie / 挂载路径填进表单。
    /// 任何一步选不到元素都要用文字说明（不静默），并保证 Cookie 已在剪贴板里。
    /// </summary>
    private async Task OpenManualFillAsync(CookieDrive drive, CookieSnapshot snapshot)
    {
        EndCookieCapture(returnToAdmin: false);
        if (_console is null || _mounter is null) return;

        ShowConsoleView(true);
        var copied = await TryCopyAsync(snapshot.Header);
        var copiedText = copied ? "Cookie 已复制到剪贴板。" : "剪贴板不可用，请先重新打开结果窗点「复制整串 Cookie」。";

        if (!await EnsureConsoleAsync())
        {
            ConsoleStatusText.Text = "内嵌页面没打开，无法自动填写。" + copiedText;
            return;
        }

        var driver = await _mounter.ResolveDriverAsync(drive.Id);
        if (string.IsNullOrWhiteSpace(driver))
        {
            ConsoleStatusText.Text = "网关里没找到 " + drive.Name + " 驱动，已停在本页；" + copiedText + "请到添加页手动选择驱动。";
            return;
        }

        var url = _mounter.StorageManageUrl;
        var mountPath = StorageMounter.NormalizeMountPath("/" + drive.Name);
        ConsoleStatusText.Text = "正在打开添加页（" + url + "）…" + copiedText;

        if (!_console.NavigateInPage(url))
        {
            ConsoleStatusText.Text = "内嵌页面没就绪，打不开添加页；" + copiedText;
            return;
        }
        await Task.Delay(2200);

        var open = await RunManualFillPhaseAsync("open", driver, drive.Name, mountPath, snapshot.Header);
        var addClicked = Bool(open, "addClicked");
        ConsoleStatusText.Text = addClicked ? "已点开添加界面，正在选择驱动…" : "没找到「添加」按钮，尝试直接选择驱动…";
        await Task.Delay(addClicked ? 900 : 300);

        var driverResult = await RunManualFillPhaseAsync("driver", driver, drive.Name, mountPath, snapshot.Header);
        var driverClicked = Bool(driverResult, "driverClicked");
        if (!driverClicked)
        {
            await Task.Delay(800);
            driverResult = await RunManualFillPhaseAsync("driver", driver, drive.Name, mountPath, snapshot.Header);
            driverClicked = Bool(driverResult, "driverClicked");
        }
        await Task.Delay(driverClicked ? 1200 : 400);

        JsonObject? fill = null;
        var cookieFilled = false;
        for (var attempt = 0; attempt < 3 && !cookieFilled; attempt++)
        {
            fill = await RunManualFillPhaseAsync("fill", driver, drive.Name, mountPath, snapshot.Header);
            cookieFilled = Bool(fill, "cookieFilled");
            if (!cookieFilled) await Task.Delay(1200);
        }
        var mountFilled = Bool(fill, "mountFilled");

        if (cookieFilled)
        {
            var text = "已在添加页选好「" + drive.Name + "」并填入 Cookie" + (mountFilled ? "与挂载路径 " + mountPath : "") +
                       "，确认驱动参数后点页面里的「保存」即可。" + copiedText;
            ConsoleStatusText.Text = text;
            _log(text);
        }
        else if (driverClicked)
        {
            var text = "已选好「" + drive.Name + "」驱动，但没找到 Cookie 输入框（页面结构可能变了）；" +
                       copiedText + "请手动粘贴到 Cookie 字段。";
            ConsoleStatusText.Text = text;
            _log(text);
        }
        else
        {
            var text = "已打开添加页，但没能自动选中「" + drive.Name + "」驱动（页面结构可能变了）；" +
                       copiedText + "请手动选择驱动并粘贴 Cookie。";
            ConsoleStatusText.Text = text;
            _log(text);
        }
    }

    private async Task<JsonObject?> RunManualFillPhaseAsync(string phase, string driver, string driveName, string mountPath, string cookie)
    {
        if (_console is null) return null;
        var raw = await _console.ExecutePageScriptAsync(StorageMounter.BuildManualFillScript(phase, driver, driveName, mountPath, cookie));
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                node = JsonNode.Parse(value.GetValue<string>());
            }
            return node as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Bool(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetValue<bool>();
        }
        return false;
    }

    // ---------- 配置 ----------

    private void LoadConfig()
    {
        _config = CloudSettings.Load(_paths);
        UrlBox.Text = _config.Url;
        UserBox.Text = _config.User;
        RemoteDirBox.Text = _config.RemoteDir;
        MountBox.Text = _config.OpenListMount;
        ApplyTransportSelection(_config.Transport);
        ApplyEnabledSwitch(_config.Enabled);
        RenderTransportHint();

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
                ? "还没有配置云存档服务器：填服务器地址、用户名、密码，点「保存配置」。"
                : $"已配置：{_config.Url}（远端目录 {_config.RemoteDir}，{(_config.Enabled ? "已启用" : "未启用")}）｜ {TransportText()}";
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
                LastInstanceId = _config.LastInstanceId,
                OpenListMount = OpenListTransport.NormalizeMount(MountBox.Text),
                Transport = SelectedTransport(),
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
            MountBox.Text = config.OpenListMount;
            RenderTransportHint();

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

            StatusLine.Text = $"配置已保存：{config.Url}，远端目录 {config.RemoteDir}，{(config.Enabled ? "已启用" : "未启用")}｜ {TransportText()}";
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
                Warn("还没有填写云存档服务器地址。");
                return;
            }

            using var client = CreateTransport();
            StatusLine.Text = "正在连接 " + client.BaseUrl + " …";
            var message = await Task.Run(() => client.TestAsync());
            if (client is OpenListTransport openList) await Task.Run(() => openList.ResolveMountAsync());
            AdoptResolvedMount(client);
            _log(message);
            StatusLine.Text = message + "｜" + TransportText();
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

    /// <summary>把配置卡里选的传输方式映射成 cloud.json 的 transport 值。</summary>
    private string SelectedTransport() => TransportBox.SelectedIndex switch
    {
        1 => CloudTransportFactory.WebDavMode,
        2 => CloudTransportFactory.OpenListMode,
        _ => CloudTransportFactory.AutoMode,
    };

    private void ApplyTransportSelection(string? transport)
    {
        TransportBox.SelectedIndex = CloudTransportFactory.NormalizeMode(transport) switch
        {
            CloudTransportFactory.WebDavMode => 1,
            CloudTransportFactory.OpenListMode => 2,
            _ => 0,
        };
    }

    /// <summary>
    /// 按当前输入框造一个传输实现：外部网盘走 WebDAV，内置网关（本机 + 网关端口）走 OpenList HTTP API。
    /// 页面上所有云存档操作都必须经过它——直接 new WebDavClient 会被 OpenList 的 /dav 403 打死。
    /// </summary>
    private ICloudTransport CreateTransport()
    {
        _config.Url = (UrlBox.Text ?? string.Empty).Trim();
        _config.User = (UserBox.Text ?? string.Empty).Trim();
        _config.RemoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text);
        _config.OpenListMount = OpenListTransport.NormalizeMount(MountBox.Text);
        _config.Transport = SelectedTransport();
        return CloudTransportFactory.Create(_config, _config.Url, _config.User, EffectivePassword(), _gateway, _log);
    }

    /// <summary>状态行里的「传输方式：…」——上传失败时用户第一眼看的就是它。</summary>
    private string TransportText()
    {
        var kind = CloudTransportFactory.ResolveKind(_config, (UrlBox.Text ?? string.Empty).Trim(), _gateway);
        var text = CloudTransportFactory.Describe(kind);
        if (kind == CloudTransportFactory.OpenListMode)
        {
            var mount = OpenListTransport.NormalizeMount(MountBox.Text);
            text += mount.Length > 0 ? $"（挂载 /{mount}）" : "（挂载自动探测）";
        }
        return "传输方式：" + text;
    }

    private void RenderTransportHint()
    {
        TransportHintText.Text = TransportText() + "  ｜  备份路径 " +
            CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text) + "/<整合包>/<包名>.zip";
    }

    /// <summary>OpenList 第一次操作后会探到真实挂载名：回填输入框并落盘，免得用户每次都要填。</summary>
    private void AdoptResolvedMount(ICloudTransport transport)
    {
        if (transport is not OpenListTransport openList) return;
        var mount = OpenListTransport.NormalizeMount(openList.MountPath);
        if (mount.Length == 0) return;
        var changed = !string.Equals(mount, _config.OpenListMount, StringComparison.Ordinal);
        MountBox.Text = mount;
        _config.OpenListMount = mount;
        try
        {
            if (changed) CloudSettings.Save(_paths, _config);
        }
        catch (Exception ex)
        {
            _log("保存挂载名失败（不影响上传）：" + ex.Message);
        }
        // 挂载名的日志由 OpenListTransport.ResolveMountAsync 统一打，这里不再重复。
        RenderTransportHint();
    }

    // ---------- 当前整合包 ----------

    /// <summary>
    /// 当前选中实例：优先用 MainWindow 注入的来源；否则用 cloud.json 记住的 lastInstanceId；最后退第一个实例。
    /// 页面创建时实例可能还没选，所以每次用都现取，不在字段里缓存。
    /// </summary>
    private InstanceInfo? CurrentInstance()
    {
        var instance = _instanceProvider?.Invoke();
        if (instance is not null) return instance;

        var instances = Instances();
        if (instances.Count == 0) return null;
        if (_config.LastInstanceId.Length > 0)
        {
            var remembered = instances.FirstOrDefault(item =>
                string.Equals(item.Id, _config.LastInstanceId, StringComparison.OrdinalIgnoreCase));
            if (remembered is not null) return remembered;
        }
        return instances[0];
    }

    private IReadOnlyList<InstanceInfo> Instances()
    {
        try
        {
            return VersionScanner.Scan(_paths);
        }
        catch (Exception ex)
        {
            _log("扫描整合包失败：" + ex.Message);
            return Array.Empty<InstanceInfo>();
        }
    }

    /// <summary>记住上次上传用的整合包（规格 §4：cloud.json.lastInstanceId）。</summary>
    private void RememberInstance(string id)
    {
        if (string.Equals(_config.LastInstanceId, id, StringComparison.Ordinal)) return;
        _config.LastInstanceId = id;
        try
        {
            CloudSettings.Save(_paths, _config);
        }
        catch (Exception ex)
        {
            _log("记住上次整合包失败：" + ex.Message);
        }
    }

    // ---------- 本地存档 ----------

    private void RefreshLocal()
    {
        var instance = CurrentInstance();
        var gameDir = instance?.GameDir(_paths) ?? _paths.GameDir;
        LocalTargetText.Text = instance is null
            ? "还没选版本：上传时会让你选整合包；本地列表暂时读全局 .minecraft/saves。"
            : $"当前整合包：{instance.Name}（{instance.Id}）· 存档目录 {Path.Combine(gameDir, "saves")}";

        List<LocalWorld> worlds;
        try
        {
            worlds = CloudSaves.ListLocalWorlds(gameDir);
        }
        catch (Exception ex)
        {
            LocalHintText.Text = "读取本地存档失败：" + ex.Message;
            return;
        }

        LocalList.Children.Clear();
        LocalEmptyText.IsVisible = worlds.Count == 0;
        LocalEmptyText.Text = instance is null
            ? "没找到存档：先选一个版本，或游戏还没创建过世界。"
            : $"「{instance.Name}」下没找到存档（{Path.Combine(gameDir, "saves")} 为空）。";
        foreach (var world in worlds) LocalList.Children.Add(BuildLocalRow(world));

        var total = worlds.Sum(world => world.Size);
        LocalHintText.Text = worlds.Count == 0
            ? "没有找到本地存档（只认含 level.dat 的目录）。"
            : $"{worlds.Count} 个世界，共 {Humanize.Bytes(total)}；点右上「上传存档」可以选存档/设置/任务等一起打包。";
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
            Content = "快速上传（仅此世界）",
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

    // ---------- 上传（勾选页）----------

    /// <summary>规格 §2：主上传入口。先弹勾选页，确认覆盖后再进任务中心。</summary>
    private async void OnUploadPackage(object? sender, RoutedEventArgs e)
    {
        if (!CheckReadyForTransfer()) return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            Warn("窗口还没准备好，稍后再试。");
            return;
        }

        var instances = Instances();
        if (instances.Count == 0)
        {
            Warn("还没有任何整合包：先去「下载」页安装一个版本。");
            return;
        }

        var remoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text);
        var dialog = new UploadOptionsWindow(_paths, instances, CurrentInstance()?.Id, remoteDir);
        if (!await dialog.ShowDialog<bool>(owner) || dialog.Selection is null) return;

        var selection = dialog.Selection;
        RememberInstance(selection.Instance.Id);
        await StartUploadAsync(selection, remoteDir);
    }

    private async Task StartUploadAsync(UploadSelection selection, string remoteDir)
    {
        var fileName = PackageBuilder.DefaultZipName(selection.PackageName);

        // 同名覆盖要先问一声（规格 §2.3）：远端查一次，查不到（目录还没建）就当不存在。
        try
        {
            using var probe = CreateTransport();
            var existing = await CloudSaves.FindRemotePackageAsync(probe, remoteDir, selection.Instance.Id, fileName);
            if (existing is not null)
            {
                var confirmed = await ConfirmAsync("覆盖云端同名备份？",
                    $"远端已经有 {selection.Instance.Id}/{fileName}（{(existing.Size > 0 ? Humanize.Bytes(existing.Size) : "大小未知")}）。\n\n" +
                    "继续会上传同名文件并覆盖它，本地存档不受影响。");
                if (!confirmed) return;
            }
        }
        catch (Exception ex)
        {
            // 探测失败不该阻止上传：真正的上传会给出更准确的错误。
            _log("检查远端同名备份失败（继续上传）：" + ex.Message);
        }

        var packed = 0L;
        ICloudTransport client;
        try
        {
            client = CreateTransport();
        }
        catch (Exception ex)
        {
            Warn("上传失败：" + ex.Message);
            return;
        }

        // 内置网关第一次操作时才会去问挂载名：先问一次并回填界面，后面的路径才稳定。
        try
        {
            if (client is OpenListTransport openList) await openList.ResolveMountAsync();
            AdoptResolvedMount(client);
        }
        catch (Exception ex)
        {
            client.Dispose();
            Warn("上传失败：" + ex.Message);
            return;
        }

        _log($"上传中 {selection.Instance.Id}/{fileName}（勾选：{DescribeSelection(selection)}）");
        StatusLine.Text = $"上传中：{selection.Instance.Id}/{fileName}";

        var task = _tasks.Enqueue($"上传 {fileName}", "cloud-upload",
            new[] { ("zip", "打包"), ("upload", "上传") },
            async (launcherTask, ct) =>
            {
                try
                {
                    _tasks.Report(launcherTask, new InstallProgress { Phase = "zip", Current = fileName });
                    await CloudSaves.UploadPackageAsync(
                        client, _paths, remoteDir, selection, _log,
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
                        BytesTotal = packed,
                        BytesDone = packed,
                    });
                }
                finally
                {
                    client.Dispose();
                }
            });

        _ = FinishUploadAsync(task, fileName, selection.Instance);
    }

    private static string DescribeSelection(UploadSelection selection)
    {
        var parts = new List<string>();
        foreach (var (key, label, _) in CloudKeys.All)
        {
            if (selection.IsIncluded(key)) parts.Add(label);
        }
        return parts.Count == 0 ? "无" : string.Join("、", parts);
    }

    private async Task FinishUploadAsync(LauncherTask task, string fileName, InstanceInfo instance)
    {
        try { await task.Completion; } catch (Exception) { }
        if (task.Status == Core.Tasks.TaskStatus.Done)
        {
            _log($"已完成 {instance.Id}/{fileName}");
            StatusLine.Text = $"上传完成：{instance.Id}/{fileName}（{Humanize.Bytes(task.BytesTotal)}）";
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

    /// <summary>世界级快捷上传：只打包这一个世界（`saves` 单世界包），不动设置/任务。</summary>
    private async void OnUploadClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LocalWorld world }) return;
        if (!CheckReadyForTransfer()) return;

        var instance = CurrentInstance();
        if (instance is null)
        {
            Warn("还没选整合包：先在上传勾选页里选一个目标整合包。");
            return;
        }

        var selection = new UploadSelection
        {
            Instance = instance,
            PackageName = UploadSelection.DefaultPackageName(),
            Saves = true,
            Settings = false,
            Options = false,
            Tasks = false,
            Maps = false,
            Screenshots = false,
            Mods = false,
        };
        selection.Worlds.Add(world.Name);
        RememberInstance(instance.Id);
        await StartUploadAsync(selection, CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text));
    }

    /// <summary>上传/下载前统一的「配置是否可用」检查，失败时给一句人话。</summary>
    private bool CheckReadyForTransfer()
    {
        if (!_enabled)
        {
            Warn("云存档未启用：先打开「启用云存档」并点「保存配置」。");
            return false;
        }
        if (string.IsNullOrWhiteSpace(UrlBox.Text))
        {
            Warn("先填写云存档服务器地址并保存配置。");
            return false;
        }
        return true;
    }

    // ---------- 远端备份（按整合包分组）----------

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
            using var client = CreateTransport();
            if (client is OpenListTransport openList) await openList.ResolveMountAsync();
            AdoptResolvedMount(client);
            var remoteDir = CloudSettings.NormalizeRemoteDir(RemoteDirBox.Text);
            RemoteHintText.Text = $"读取 {remoteDir}/ …";
            var packages = await CloudSaves.ListRemotePackagesAsync(client, remoteDir);
            _remotePackages = packages;
            RenderRemote(packages, remoteDir);

            var groups = packages.Select(package => package.InstanceId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            RemoteHintText.Text = packages.Count == 0
                ? $"远端目录 {remoteDir}/ 里还没有备份（首次上传会自动创建整合包子目录）。"
                : $"远端目录 {remoteDir}/：{groups} 个整合包、{packages.Count} 个备份，共 {Humanize.Bytes(packages.Sum(package => Math.Max(0, package.Size)))}。";

            // 小包自动读一次 manifest，列表里就能显示「含哪些内容」；大包不下载，按钮里再读。
            _ = LoadContentSummariesAsync();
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

    /// <summary>
    /// 为 ≤4MB 的备份读 manifest（下载到 tmp 再读，读完删）。大存档不自动读：
    /// 「含哪些内容」在点「下载并恢复」时一定会显示，没必要为了列表把几百 MB 拖下来。
    /// </summary>
    private async Task LoadContentSummariesAsync()
    {
        if (_contentBusy || _remotePackages.Count == 0) return;
        var url = (UrlBox.Text ?? string.Empty).Trim();
        if (url.Length == 0) return;

        var targets = _remotePackages
            .Where(package => package.Size >= 0 && package.Size <= 4L * 1024 * 1024 && !_contentCache.ContainsKey(package.RemotePath))
            .ToList();
        if (targets.Count == 0) return;

        _contentBusy = true;
        try
        {
            using var client = CreateTransport();
            foreach (var package in targets)
            {
                string? zipPath = null;
                try
                {
                    zipPath = await CloudSaves.DownloadPackageAsync(client, _paths, package);
                    var manifest = PackageReader.ReadManifest(zipPath);
                    _contentCache[package.RemotePath] = manifest is null
                        ? "内容未知（不是新版云存档包）"
                        : manifest.Summary;
                }
                catch (Exception ex)
                {
                    _contentCache[package.RemotePath] = "内容读取失败";
                    _log($"读取 {package.FileName} 的内容清单失败：{ex.Message}");
                }
                finally
                {
                    if (zipPath is not null) CloudSaves.RemoveTemp(zipPath);
                }
            }
        }
        finally
        {
            _contentBusy = false;
        }

        if (!_remoteBusy) RenderRemote(_remotePackages, _remoteDirShown);
    }

    private string _remoteDirShown = CloudSettings.DefaultRemoteDir;

    private void RenderRemote(List<RemotePackage> packages, string remoteDir)
    {
        _remoteDirShown = remoteDir;
        RemoteList.Children.Clear();
        RemoteEmptyText.IsVisible = packages.Count == 0;

        // 列表里已经没有的包（删掉/改名）别在缓存里留旧摘要。
        var alive = packages.Select(package => package.RemotePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _contentCache.Keys.Where(key => !alive.Contains(key)).ToList()) _contentCache.Remove(stale);

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var instance in Instances()) names[instance.Id] = instance.Name;

        var groups = packages
            .GroupBy(package => package.InstanceId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => names.TryGetValue(group.Key, out var name) ? name : group.Key, StringComparer.CurrentCultureIgnoreCase);

        foreach (var group in groups)
        {
            var list = group.ToList();
            var label = names.TryGetValue(group.Key, out var name) ? name : group.Key;
            RemoteList.Children.Add(BuildGroupHeader(group.Key, label, list));
            foreach (var package in list) RemoteList.Children.Add(BuildRemoteRow(package));
        }
    }

    private Control BuildGroupHeader(string instanceId, string instanceName, List<RemotePackage> packages)
    {
        var stack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = $"整合包：{instanceName}",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{instanceId} · {packages.Count} 个备份 · {Humanize.Bytes(packages.Sum(package => Math.Max(0, package.Size)))}",
            FontSize = 11,
            Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(stack);
        var badge = new Border
        {
            Background = ThemeStore.Brush("Ink700Brush", "#1D2937"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "整合包", FontSize = 10 },
        };
        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);

        return new Border
        {
            Background = ThemeStore.Brush("Ink800Brush", "#151E2B"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(0, 6, 0, 0),
            Child = grid,
        };
    }

    private Control BuildRemoteRow(RemotePackage package)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,90,150,Auto") };

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = package.Name,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        info.Children.Add(new TextBlock
        {
            Text = "内容：" + (_contentCache.TryGetValue(package.RemotePath, out var summary) ? summary : "读取中…"),
            FontSize = 11,
            Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        grid.Children.Add(info);

        var size = new TextBlock
        {
            Text = package.Size >= 0 ? Humanize.Bytes(package.Size) : "未知",
            FontSize = 12,
            Opacity = 0.8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);

        var time = new TextBlock
        {
            Text = package.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知",
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(time, 2);
        grid.Children.Add(time);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var download = new Button { Content = "下载并恢复", Classes = { "ghost", "tiny" }, Tag = package };
        AutomationProperties.SetAutomationId(download, "cloud-download-" + package.Name);
        download.Click += OnDownloadClicked;
        actions.Children.Add(download);

        var delete = new Button { Content = "删除", Classes = { "ghost", "tiny" }, Tag = package };
        AutomationProperties.SetAutomationId(delete, "cloud-del-" + package.Name);
        delete.Click += OnDeleteClicked;
        actions.Children.Add(delete);

        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        return RowBorder(grid);
    }

    private void OnRefreshRemote(object? sender, RoutedEventArgs e) => _ = RefreshRemoteAsync();

    // ---------- 下载 / 还原 / 删除 ----------

    private string _lastRestoreSummary = string.Empty;

    /// <summary>
    /// 规格 §3：先下载到 tmp，读 manifest，弹「还原哪些内容」，再解压。
    /// 下载和还原各是一个任务，中间夹着对话框——不能塞进同一个任务里（会卡住进度条等人）。
    /// </summary>
    private async void OnDownloadClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RemotePackage package }) return;
        if (!CheckReadyForTransfer()) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        ICloudTransport downloadClient;
        try
        {
            downloadClient = CreateTransport();
        }
        catch (Exception ex)
        {
            Warn("下载失败：" + ex.Message);
            return;
        }

        string? zipPath = null;
        var downloadTask = _tasks.Enqueue($"下载 {package.FileName}", "cloud-download",
            new[] { ("download", "下载备份") },
            async (launcherTask, ct) =>
            {
                try
                {
                    _tasks.Report(launcherTask, new InstallProgress
                    {
                        Phase = "download",
                        Current = package.FileName,
                        BytesTotal = Math.Max(0, package.Size),
                    });
                    zipPath = await CloudSaves.DownloadPackageAsync(
                        downloadClient, _paths, package, _log,
                        new Progress<double>(fraction => _tasks.Report(launcherTask, new InstallProgress
                        {
                            Phase = "download",
                            Current = package.FileName,
                            BytesTotal = Math.Max(0, package.Size),
                            BytesDone = (long)(Math.Max(0, package.Size) * fraction),
                        })),
                        ct);
                }
                finally
                {
                    downloadClient.Dispose();
                }
            });

        try { await downloadTask.Completion; } catch (Exception) { }
        if (downloadTask.Status != Core.Tasks.TaskStatus.Done || zipPath is null)
        {
            StatusLine.Text = $"下载失败：{downloadTask.Error ?? "未知原因"}";
            return;
        }

        var manifest = PackageReader.ReadManifest(zipPath);
        if (manifest is null)
        {
            CloudSaves.RemoveTemp(zipPath);
            Warn("这个 zip 里没有 manifest.json，不是新版整合包云存档（旧版单世界包无法按勾选还原）。");
            return;
        }

        var dialog = new RestoreOptionsWindow(manifest, package.Name, new FileInfo(zipPath).Length, Instances(), CurrentInstance()?.Id);
        if (!await dialog.ShowDialog<bool>(owner) || dialog.Choice is null)
        {
            CloudSaves.RemoveTemp(zipPath);
            return;
        }

        var choice = dialog.Choice;
        var localZip = zipPath;
        var keyText = string.Join("、", choice.Keys.Select(CloudKeys.Label));
        _log($"准备还原 {package.InstanceId}/{package.FileName} → 「{choice.Instance.Name}」：{keyText}");

        var restoreTask = _tasks.Enqueue($"还原 {package.Name}", "cloud-restore",
            new[] { ("restore", "解压还原") },
            async (launcherTask, ct) =>
            {
                _tasks.Report(launcherTask, new InstallProgress { Phase = "restore", Current = package.Name });
                var result = await Task.Run(() => PackageRestorer.Restore(
                    _paths, choice.Instance, localZip, choice.Keys, choice.Worlds, _log,
                    new Progress<double>(fraction => _tasks.Report(launcherTask, new InstallProgress
                    {
                        Phase = "restore",
                        Current = package.Name,
                        BytesTotal = Math.Max(0, new FileInfo(localZip).Length),
                        BytesDone = (long)(Math.Max(0, new FileInfo(localZip).Length) * fraction),
                    }))), ct);
                _lastRestoreSummary = result.Summary;
            });

        await FinishRestoreAsync(restoreTask, package, localZip);
    }

    private async Task FinishRestoreAsync(LauncherTask task, RemotePackage package, string zipPath)
    {
        try { await task.Completion; } catch (Exception) { }
        CloudSaves.RemoveTemp(zipPath);
        if (task.Status == Core.Tasks.TaskStatus.Done)
        {
            var summary = _lastRestoreSummary.Length == 0 ? "已还原 " + package.Name : _lastRestoreSummary;
            _log($"已完成 恢复 {package.InstanceId}/{package.FileName} —— {summary}");
            StatusLine.Text = $"恢复完成：{package.Name} —— {summary}";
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
        if (sender is not Button { Tag: RemotePackage package }) return;
        var confirmed = await ConfirmAsync("删除云端备份「" + package.Name + "」",
            $"只删除服务器上的 {package.InstanceId}/{package.FileName}，本地存档不受影响。删除后无法恢复。");
        if (!confirmed) return;

        try
        {
            using var client = CreateTransport();
            await Task.Run(() => CloudSaves.DeletePackageAsync(client, package));
            _contentCache.Remove(package.RemotePath);
            _log($"已完成 删除 {package.InstanceId}/{package.FileName}");
            StatusLine.Text = $"已删除云端备份：{package.RemotePath}";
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
