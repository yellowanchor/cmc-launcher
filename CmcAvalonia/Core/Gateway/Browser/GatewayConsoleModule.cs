using System;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>
/// 模块对「内嵌宿主」的最小要求。真正的实现是 <c>Views/Controls/EmbeddedWebView</c>
/// （Avalonia 的 NativeControlHost）。放在 Core 里是为了让 <see cref="GatewayConsoleModule"/>
/// 不反向依赖 UI 类型，同时让两个模块（UI 宿主 / 网关门面）能分别开发、独立编译。
/// </summary>
public interface IGatewayNativeHost
{
    /// <summary>承载 WebView2 的子窗口句柄；未创建或已销毁时为 <see cref="IntPtr.Zero"/>。</summary>
    IntPtr NativeHandle { get; }

    /// <summary>当前 DPI 缩放（例如 1.25）。</summary>
    double RasterizationScale { get; }

    /// <summary>当前内容区尺寸（DIP）。</summary>
    (double Width, double Height) ViewportDip { get; }

    /// <summary>子窗口创建/重建完成（控件进入可视树并拿到父句柄之后）。</summary>
    event Action? NativeHandleCreated;

    /// <summary>子窗口即将销毁（控件移出可视树）。之后 <see cref="NativeHandle"/> 归零。</summary>
    event Action? NativeHandleDestroying;

    /// <summary>尺寸或缩放变化：(宽 DIP, 高 DIP, 缩放)。</summary>
    event Action<double, double, double>? ViewportChanged;
}

/// <summary>
/// 网盘网关控制台门面：把「取 token → 在宿主里建 WebView2 → 注入脚本 → 导航到管理页」串起来。
///
/// 与旧的 <c>GatewayBrowserHost</c> 的区别：不创建任何顶层窗口，页面挂在启动器自己的窗口树里。
/// 生命周期由 <c>CloudPage</c> 控制：
/// <list type="bullet">
///   <item>点「打开管理页」→ <see cref="Bind"/> + <see cref="OpenAsync"/>；</item>
///   <item>「← 返回」只切视图（WebView 继续跑，再进来还是原页）；</item>
///   <item>「关闭控制台」→ <see cref="Close"/>（释放 WebView2，可再打开）；</item>
///   <item>离开云存档页 → EmbeddedWebView 移出可视树，原生句柄销毁 → 本模块自动释放控制器。</item>
/// </list>
/// </summary>
public sealed class GatewayConsoleModule : IDisposable
{
    private readonly GatewayService _gateway;
    private readonly GatewaySession _session;
    private readonly Action<string> _log;

    private IGatewayNativeHost? _nativeHost;
    private WebViewHost? _webView;
    private Task<WebViewHost?>? _initTask;
    private string _userDataFolder = "";
    private string? _navUri;
    private string _lastToken = "";
    private bool _webViewPrepared;
    private bool _open;
    private bool _disposed;

    /// <summary>状态文案（工具条下方的小字）。</summary>
    public event Action<string>? StatusChanged;

    /// <summary>页面加载完成（成功, 地址）。</summary>
    public event Action<bool, string>? NavigationFinished;

    public GatewayConsoleModule(GatewayService gateway, Action<string> log)
    {
        _gateway = gateway;
        _log = log;
        _session = new GatewaySession(gateway, log);
    }

    public bool IsOpen => _open;

    public string Status { get; private set; } = "未打开";

    /// <summary>管理页地址（只读展示用）。</summary>
    public string AdminUrl => _gateway.AdminUrl;

    /// <summary>当前 WebView 是否真正就绪（工具条可据此提示「加载中」）。</summary>
    public bool IsReady => _webView?.IsReady == true;

    /// <summary>最近一次初始化/导航失败原因。</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 绑定内嵌宿主。必须在 <see cref="OpenAsync"/> 之前调用；
    /// 宿主句柄可能还没创建（控件刚变可见），模块会等 <see cref="IGatewayNativeHost.NativeHandleCreated"/>。
    /// </summary>
    public void Bind(IGatewayNativeHost host, string userDataFolder)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GatewayConsoleModule));
        _userDataFolder = userDataFolder;

        if (!ReferenceEquals(_nativeHost, host))
        {
            Unbind();
            _nativeHost = host;
            host.NativeHandleCreated += OnNativeHandleCreated;
            host.NativeHandleDestroying += OnNativeHandleDestroying;
            host.ViewportChanged += OnViewportChanged;
        }
    }

    private void Unbind()
    {
        if (_nativeHost is null) return;
        _nativeHost.NativeHandleCreated -= OnNativeHandleCreated;
        _nativeHost.NativeHandleDestroying -= OnNativeHandleDestroying;
        _nativeHost.ViewportChanged -= OnViewportChanged;
        _nativeHost = null;
    }

    /// <summary>
    /// 打开控制台：取 token（失败也继续，退化成手动登录），在宿主里初始化 WebView2，注入脚本后导航。
    /// <paramref name="ownerHost"/> 只用于日志/将来定位——页面不新建窗口，仍在启动器窗口内。
    /// </summary>
    public async Task<bool> OpenAsync(Window? ownerHost = null)
    {
        if (_disposed) return false;
        if (_nativeHost is null)
        {
            SetStatus("控制台宿主还没准备好");
            return false;
        }
        if (_open && _webView is not null) return true;

        _open = true;
        // 直接落到管理后台（/@manage），而不是公开首页：登录成功后少一次点击，
        // 用户打开就能看到「存储」入口去挂载夸克/百度/迅雷。
        _navUri = AdminUrl.TrimEnd('/') + "/@manage";
        _webViewPrepared = false;
        SetStatus("正在获取自动登录凭据…");

        var token = await _session.GetAdminTokenAsync().ConfigureAwait(true);
        _lastToken = token ?? "";
        if (string.IsNullOrWhiteSpace(token))
        {
            // 不阻断流程：导航到管理页，让用户手动输入 admin 密码（页面上的登录表单可用）。
            var reason = _session.LastError ?? "未知原因";
            LastError = reason;
            SetStatus("自动登录失败，请手动输入 admin 密码：" + reason);
            _log?.Invoke("自动登录失败，进入手动登录模式：" + reason);
        }

        var webView = await EnsureWebViewAsync().ConfigureAwait(true);
        if (webView is null)
        {
            _open = false;
            return false;
        }

        await PreparePageAsync().ConfigureAwait(true);
        _log?.Invoke("网关控制台：已在启动器内嵌 WebView2 中打开 " + _navUri +
                     (string.IsNullOrWhiteSpace(token) ? "（手动登录）" : "（自动登录）"));
        return true;
    }

    /// <summary>注入 token（文档创建前脚本）并把页面导航到管理页。</summary>
    private async Task PreparePageAsync()
    {
        var webView = _webView;
        if (webView is null) return;

        if (!string.IsNullOrWhiteSpace(_lastToken))
        {
            await webView.InjectLoginScriptAsync(_lastToken).ConfigureAwait(true);
            SetStatus("正在打开管理页（自动登录）…");
        }
        else
        {
            SetStatus("自动登录失败，请在页面里手动登录（账号 admin）。");
        }

        webView.Navigate(_navUri ?? AdminUrl);
        _webViewPrepared = true;
    }

    /// <summary>
    /// 确保 WebView2 控制器已创建。宿主句柄可能还没创建（控件刚进入可视树），会等最多 8 秒；
    /// 并发调用共享同一个初始化任务，避免重复创建控制器。
    /// </summary>
    private Task<WebViewHost?> EnsureWebViewAsync()
    {
        if (_disposed) return Task.FromResult<WebViewHost?>(null);
        if (_webView is not null) return Task.FromResult<WebViewHost?>(_webView);
        _initTask ??= CreateWebViewCoreAsync();
        return _initTask;
    }

    private async Task<WebViewHost?> CreateWebViewCoreAsync()
    {
        try
        {
            var host = _nativeHost;
            if (host is null) return null;

            var handle = await WaitForNativeHandleAsync(8000).ConfigureAwait(true);
            if (handle == IntPtr.Zero || _disposed || host.NativeHandle == IntPtr.Zero)
            {
                SetStatus("内嵌浏览器宿主还没就绪（窗口还没显示出来）");
                return null;
            }

            SetStatus("正在初始化内嵌浏览器…");
            var (w, h) = host.ViewportDip;
            var webView = await WebViewHost.CreateAsync(handle, host.RasterizationScale, _userDataFolder, _log)
                .ConfigureAwait(true);
            if (_disposed)
            {
                webView.Dispose();
                return null;
            }

            _webView = webView;
            webView.StatusChanged += OnWebViewStatus;
            webView.NavigationCompleted += OnWebViewNavigated;
            webView.Resize(w, h, host.RasterizationScale);
            return webView;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetStatus("内嵌浏览器初始化失败：" + ex.Message);
            _log?.Invoke("WebView2 初始化失败：" + ex);
            return null;
        }
    }

    private async Task<IntPtr> WaitForNativeHandleAsync(int timeoutMs)
    {
        var host = _nativeHost;
        if (host is null) return IntPtr.Zero;
        if (host.NativeHandle != IntPtr.Zero) return host.NativeHandle;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(40).ConfigureAwait(true);
            if (_disposed || _nativeHost is null) return IntPtr.Zero;
            if (_nativeHost.NativeHandle != IntPtr.Zero) return _nativeHost.NativeHandle;
        }
        return IntPtr.Zero;
    }

    private void OnNativeHandleCreated()
    {
        if (_disposed || !_open) return;
        _ = RestoreAsync();
    }

    private async Task RestoreAsync()
    {
        var webView = await EnsureWebViewAsync().ConfigureAwait(true);
        // 切走页面再回来：控制器已重建，需要重新注入 token 并导航（token 有 8 分钟缓存，一般不用重新登录）。
        if (webView is not null && !_webViewPrepared && _navUri is not null)
        {
            await PreparePageAsync().ConfigureAwait(true);
        }
    }

    private void OnNativeHandleDestroying()
    {
        // 句柄消失后控制器就悬空了，必须主动释放；下次句柄创建时再重建。
        DisposeWebView();
    }

    private void OnViewportChanged(double width, double height, double scale)
    {
        _webView?.Resize(width, height, scale);
    }

    public void Reload()
    {
        if (_webView is null)
        {
            if (!_open) return;
            _ = RestoreAsync();
            return;
        }
        _webView.Reload();
        SetStatus("已刷新");
    }

    /// <summary>关闭控制台并释放 WebView2（宿主保留，可再次 <see cref="OpenAsync"/>）。</summary>
    public void Close()
    {
        _open = false;
        _webViewPrepared = false;
        DisposeWebView();
        SetStatus("已关闭");
    }

    private void DisposeWebView()
    {
        _initTask = null;
        if (_webView is null) return;
        _webView.StatusChanged -= OnWebViewStatus;
        _webView.NavigationCompleted -= OnWebViewNavigated;
        _webView.Dispose();
        _webView = null;
    }

    private void OnWebViewStatus(string status)
    {
        if (!_open) return;
        // WebView2 的详细状态（含地址）对用户太吵，只转发「失败 / 就绪 / 初始化」这类关键节点。
        if (status.Contains("失败", StringComparison.Ordinal) ||
            status.Contains("异常", StringComparison.Ordinal) ||
            status.Contains("初始化", StringComparison.Ordinal) ||
            status.Contains("已就绪", StringComparison.Ordinal))
        {
            SetStatus(status);
        }
    }

    private void OnWebViewNavigated(bool success, string url, string error)
    {
        if (success)
        {
            SetStatus("已进入管理页");
            NavigationFinished?.Invoke(true, url);
        }
        else
        {
            SetStatus("管理页加载失败（" + error + "）");
            NavigationFinished?.Invoke(false, url);
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        Unbind();
        StatusChanged = null;
        NavigationFinished = null;
        _session.Invalidate();
    }
}
