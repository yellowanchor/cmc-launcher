using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;
using Microsoft.Web.WebView2.Core;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>
/// WebView2 的薄封装：一个环境（同一个 user data 目录只建一次）+ 一个控制器。
///
/// 和 WinForms 的 WebView2 控件不同，这里走的是 <b>Core API</b>：
/// <c>CoreWebView2Environment.CreateAsync</c> + <c>CreateCoreWebView2ControllerAsync(IntPtr)</c>，
/// 不依赖 WinForms/WPF，所以主项目不需要 <c>UseWindowsForms</c>。
///
/// 线程约定：本模块只允许在 Avalonia UI 线程上调用（WebView2 的控制器要求在创建它的、
/// 带消息循环的 STA 线程上使用）。所有 await 都不加 ConfigureAwait(false)，保持上下文。
/// </summary>
public sealed class WebViewHost : IDisposable
{
    private static readonly object EnvironmentGate = new();
    private static Task<CoreWebView2Environment>? _environmentTask;
    private static string _environmentFolder = "";

    private readonly IntPtr _parentHwnd;
    private readonly string _userDataFolder;
    private readonly Action<string>? _log;

    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private string? _pendingUri;
    private string? _pendingLoginScript;
    private string? _pendingUiScript;
    private bool _uiScriptAdded;
    private double _scale = 1.0;
    private int _width;
    private int _height;
    private bool _ready;
    private bool _disposed;

    /// <summary>状态文案变化（初始化 / 导航开始 / 导航结束 / 进程异常），UI 订阅后显示在工具条上。</summary>
    public event Action<string>? StatusChanged;

    /// <summary>导航完成：(是否成功, 地址, 失败原因/空串)。</summary>
    public event Action<bool, string, string>? NavigationCompleted;

    public bool IsReady => _ready && !_disposed;

    /// <summary>创建控制器时使用的父窗口句柄。宿主窗口被 Avalonia 重建后，这个句柄会失效。</summary>
    public IntPtr ParentHandle => _parentHwnd;

    public string? LastError { get; private set; }

    /// <summary>最近一次导航到的地址。</summary>
    public string? CurrentUrl { get; private set; }

    private WebViewHost(IntPtr parentHwnd, string userDataFolder, Action<string>? log)
    {
        _parentHwnd = parentHwnd;
        _userDataFolder = userDataFolder;
        _log = log;
    }

    /// <summary>
    /// 在已创建好的子窗口 <paramref name="parentHwnd"/> 上创建 WebView2 控制器并开始异步初始化。
    /// 初始化失败（缺运行时 / 显卡驱动 / 权限）会抛异常，调用方负责降级提示。
    /// </summary>
    public static async Task<WebViewHost> CreateAsync(IntPtr parentHwnd, double scale, string userDataFolder, Action<string>? log = null)
    {
        if (parentHwnd == IntPtr.Zero) throw new ArgumentException("父窗口句柄为空", nameof(parentHwnd));
        var host = new WebViewHost(parentHwnd, userDataFolder, log);
        try
        {
            await host.InitializeAsync(scale);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private async Task InitializeAsync(double scale)
    {
        Directory.CreateDirectory(_userDataFolder);
        StatusChanged?.Invoke("正在初始化 WebView2 环境…");
        _log?.Invoke("WebView2：用户数据目录 " + _userDataFolder);

        var environment = await GetEnvironmentAsync(_userDataFolder).ConfigureAwait(true);
        if (_disposed) return;

        StatusChanged?.Invoke("正在创建 WebView2 控制器…");
        if (!NativeMethods.IsWindow(_parentHwnd))
        {
            throw new InvalidOperationException("承载 WebView2 的子窗口已失效（句柄 0x" + _parentHwnd.ToInt64().ToString("X") + "）");
        }

        _controller = await environment.CreateCoreWebView2ControllerAsync(_parentHwnd).ConfigureAwait(true);
        if (_disposed)
        {
            TryCloseController();
            return;
        }

        _core = _controller.CoreWebView2;
        _controller.RasterizationScale = scale <= 0 ? 1.0 : scale;
        _scale = _controller.RasterizationScale;
        ApplyBounds();

        // 深色底：既避免初始化瞬间闪白，也和启动器主题一致。
        try { _controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x07, 0x0B, 0x10); }
        catch { /* 老版本运行时没有该属性，忽略 */ }

        var settings = _core.Settings;
        settings.IsStatusBarEnabled = false;
        settings.AreDevToolsEnabled = true;
        settings.AreDefaultContextMenusEnabled = true;
        // 管理页里的「在新窗口打开」一律留在同一个 WebView 里，避免弹出无法回收的窗口。
        _core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!string.IsNullOrWhiteSpace(e.Uri)) _core?.Navigate(e.Uri);
        };
        _core.NavigationStarting += (_, e) =>
        {
            CurrentUrl = e.Uri;
            StatusChanged?.Invoke("正在打开 " + e.Uri);
        };
        _core.NavigationCompleted += (_, e) =>
        {
            var uri = _core?.Source ?? CurrentUrl ?? "";
            if (e.IsSuccess)
            {
                StatusChanged?.Invoke("已加载：" + Shorten(uri));
                _log?.Invoke("WebView2：页面加载完成 " + uri);
            }
            else
            {
                StatusChanged?.Invoke("打开失败（" + e.WebErrorStatus + "）：" + Shorten(uri));
                _log?.Invoke("WebView2：页面加载失败 " + e.WebErrorStatus + " " + uri);
            }
            NavigationCompleted?.Invoke(e.IsSuccess, uri, e.IsSuccess ? "" : e.WebErrorStatus.ToString());
        };
        _core.ProcessFailed += (_, e) =>
        {
            LastError = "WebView2 进程异常：" + e.ProcessFailedKind;
            StatusChanged?.Invoke(LastError);
            _log?.Invoke(LastError);
        };
        _core.DocumentTitleChanged += (_, _) => { /* 标题用不上，留着方便以后做标签页 */ };

        _ready = true;
        StatusChanged?.Invoke("WebView2 已就绪");

        // 创建期间攒下的注入脚本 / 导航请求，现在补上。
        if (_pendingLoginScript is not null)
        {
            var script = _pendingLoginScript;
            _pendingLoginScript = null;
            await InjectLoginScriptAsync(script).ConfigureAwait(true);
        }
        if (_pendingUiScript is not null)
        {
            var script = _pendingUiScript;
            _pendingUiScript = null;
            await AddUiScriptCoreAsync(script).ConfigureAwait(true);
        }
        if (!string.IsNullOrWhiteSpace(_pendingUri))
        {
            var uri = _pendingUri;
            _pendingUri = null;
            Navigate(uri);
        }
    }

    private static Task<CoreWebView2Environment> GetEnvironmentAsync(string userDataFolder)
    {
        // 锁里只做「查表 / 建任务」，绝不 await：环境只建一次，多个宿主并发进来共享同一个 Task。
        lock (EnvironmentGate)
        {
            if (_environmentTask is not null &&
                string.Equals(_environmentFolder, userDataFolder, StringComparison.OrdinalIgnoreCase))
            {
                return _environmentTask;
            }

            _environmentFolder = userDataFolder;
            _environmentTask = CreateEnvironmentCoreAsync(userDataFolder);
            return _environmentTask;
        }
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentCoreAsync(string userDataFolder)
    {
        // 默认用 GPU 合成（实测禁 GPU 反而会「控制器正常、页面一片白」）；
        // 只有默认参数确实起不来（无 GPU 的虚拟机/远程桌面）才退一档禁 GPU。
        try
        {
            return await CoreWebView2Environment.CreateAsync(null, userDataFolder).ConfigureAwait(false);
        }
        catch (Exception first)
        {
            try
            {
                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--disable-gpu --disable-features=msWebOOUI,msPdfOOUI",
                };
                return await CoreWebView2Environment.CreateAsync(null, userDataFolder, options).ConfigureAwait(false);
            }
            catch
            {
                lock (EnvironmentGate) _environmentTask = null;
                throw new InvalidOperationException("WebView2 环境初始化失败：" + first.Message, first);
            }
        }
    }

    /// <summary>把 token 作为「文档创建时脚本」注入：在页面自己的 JS 之前写 localStorage。</summary>
    public async Task InjectLoginScriptAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;

        // 用 JSON 序列化生成 JS 字符串字面量：token 里若有引号/反斜杠也不会把脚本拼坏。
        var literal = JsonSerializer.Serialize(token);
        var script =
            "(function () {\n" +
            "  try {\n" +
            // 只对本地网关写 token：同一个 WebView 还会打开夸克/百度等登录页，
            // 不能把管理员 token 塞进第三方页面的 localStorage（可能撞掉对方同名键）。
            "    var h = location.hostname;\n" +
            "    if (h !== '127.0.0.1' && h !== 'localhost' && h !== '::1') return;\n" +
            "    localStorage.setItem('token', " + literal + ");\n" +
            "    window.__CMC_GATEWAY_TOKEN__ = " + literal + ";\n" +
            "  } catch (e) {\n" +
            "    console.error('CMC 自动登录注入 localStorage 失败', e);\n" +
            "  }\n" +
            "})();";

        if (!_ready || _core is null)
        {
            _pendingLoginScript = token;   // 存 token 本身，初始化完成后按正常流程重新拼脚本
            return;
        }

        try
        {
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(script).ConfigureAwait(true);
            _log?.Invoke("WebView2：已注入自动登录脚本（文档创建前执行，仅本地网关域）");
        }
        catch (Exception ex)
        {
            LastError = "注入自动登录脚本失败：" + ex.Message;
            _log?.Invoke(LastError);
        }
    }

    /// <summary>
    /// 注入「界面汉化」脚本：把 OpenList 管理页里的英文驱动名换成中文。
    /// 和自动登录脚本一样用 <c>AddScriptToExecuteOnDocumentCreatedAsync</c>，
    /// 之后每个新文档（SPA 刷新、重新导航）都会自动执行；脚本内部用
    /// MutationObserver + 800ms 轮询兜底动态节点，且只改文本、不动 value/data-*。
    /// </summary>
    public async Task InjectUiLocalizationAsync()
    {
        if (_disposed) return;
        var script = DriverNames.BuildScript();
        if (!_ready || _core is null)
        {
            _pendingUiScript = script;
            return;
        }
        if (_uiScriptAdded) return;
        await AddUiScriptCoreAsync(script).ConfigureAwait(true);
    }

    private async Task AddUiScriptCoreAsync(string script)
    {
        if (_core is null) return;
        try
        {
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(script).ConfigureAwait(true);
            _uiScriptAdded = true;
            _log?.Invoke("WebView2：已注入界面汉化脚本（文档创建前执行，驱动名中文）");
        }
        catch (Exception ex)
        {
            LastError = "注入界面汉化脚本失败：" + ex.Message;
            _log?.Invoke(LastError);
        }
    }

    /// <summary>供 Cookie 抓取读取当前页面的 CoreWebView2（未就绪时为 null）。</summary>
    internal CoreWebView2? Core => _core;

    /// <summary>
    /// 在当前页面执行一段脚本（best-effort，返回 JS 结果的 JSON 文本）。
    /// 用于「在添加页手动填写」：定位驱动的表单并填 Cookie，选不到就让调用方给文字提示。
    /// 页面没就绪/脚本抛错时返回 null，并把原因写进 <see cref="LastError"/>。
    /// </summary>
    public async Task<string?> ExecuteScriptAsync(string script)
    {
        if (_disposed || string.IsNullOrWhiteSpace(script)) return null;
        if (!_ready || _core is null)
        {
            LastError = "内嵌页面还没就绪，无法执行脚本";
            return null;
        }

        try
        {
            return await _core.ExecuteScriptAsync(script).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LastError = "执行页面脚本失败：" + ex.Message;
            _log?.Invoke(LastError);
            return null;
        }
    }

    /// <summary>导航（未就绪时只记下来，初始化完自动补上）。</summary>
    public void Navigate(string url)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url)) return;
        if (!_ready || _core is null)
        {
            _pendingUri = url;
            return;
        }

        CurrentUrl = url;
        _core.Navigate(url);
    }

    /// <summary>同 <see cref="Navigate"/> 的异步版本，方便门面里串起「注入 → 导航」。</summary>
    public Task NavigateAsync(string url)
    {
        Navigate(url);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 显示/隐藏控制器。关闭控制台时只是隐藏（不销毁），再打开时秒开，
    /// 也避免「销毁后在同一 HWND 上重建控制器」这类容易失败的路径。
    /// </summary>
    public void SetVisible(bool visible)
    {
        if (_disposed) return;
        try
        {
            if (_controller is not null) _controller.IsVisible = visible;
        }
        catch (Exception ex)
        {
            _log?.Invoke("WebView2：切换可见性失败 " + ex.Message);
        }
    }

    public void Reload()
    {
        if (_ready && !_disposed && _core is not null) _core.Reload();
    }

    /// <summary>控件尺寸（DIP）或缩放比例变化时同步到控制器；物理像素 = DIP × scale。</summary>
    public void Resize(double widthDip, double heightDip, double scale)
    {
        if (_disposed) return;
        _scale = scale <= 0 ? 1.0 : scale;
        // CoreWebView2Controller.Bounds 的单位是 DIP（不是物理像素），
        // 之前乘了 RenderScaling，控制器尺寸比宿主窗口还大 → 子系统把它裁到 1×1，
        // 表现就是「页面全白」。这里按 DIP 原值设置，DPI 交给 RasterizationScale。
        _width = Math.Max(1, (int)Math.Round(widthDip));
        _height = Math.Max(1, (int)Math.Round(heightDip));
        ApplyBounds();
    }

    /// <summary>
    /// 以「承载窗口的客户区」为准同步控制器尺寸。
    ///
    /// 为什么要这么做：控制器是建在原生子窗口上的，它的 Bounds 只认我们传进去的像素值；
    /// 而 Avalonia 侧第一次 Arrange 可能给出 1×1（视图刚可见、布局还没跑完），
    /// 之后就再没有 Bounds 变化事件 → 控制器永远停在 1×1，页面「白屏」（其实是渲染进 1 像素里）。
    /// 直接问 Win32 要客户区大小，能绕开 Avalonia 的布局时序。
    /// </summary>
    public bool SyncBoundsFromNativeWindow()
    {
        if (_disposed || !_ready || _controller is null) return false;
        try
        {
            if (!NativeMethods.GetClientRect(_parentHwnd, out var rect)) return false;
            if (rect.Right <= 4 || rect.Bottom <= 4) return false;
            // 客户区是物理像素，Bounds 要 DIP。
            var dip = _scale <= 0.1 ? 1.0 : _scale;
            var w = Math.Max(1, (int)Math.Round(rect.Right / dip));
            var h = Math.Max(1, (int)Math.Round(rect.Bottom / dip));
            if (w == _width && h == _height) return false;
            _width = w;
            _height = h;
            ApplyBounds();
            _log?.Invoke($"WebView2：按窗口客户区纠正尺寸 {_width}×{_height}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyBounds()
    {
        if (!_ready || _controller is null) return;
        if (_width <= 0 || _height <= 0) return;
        try
        {
            _controller.RasterizationScale = _scale;
            _controller.Bounds = new System.Drawing.Rectangle(0, 0, _width, _height);
            if (Environment.GetEnvironmentVariable("CMC_WEBVIEW_TRACE") == "1")
                _log?.Invoke($"WebView2[trace]：bounds {_width}x{_height} scale={_scale:0.##} visible={_controller.IsVisible}");
        }
        catch (Exception ex)
        {
            _log?.Invoke("WebView2：调整尺寸失败 " + ex.Message);
        }
    }

    private void TryCloseController()
    {
        try { _controller?.Close(); } catch { /* 已关闭 */ }
        _controller = null;
        _core = null;
        _ready = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TryCloseController();
        StatusChanged = null;
        NavigationCompleted = null;
    }

    private static string Shorten(string uri) => uri.Length <= 90 ? uri : uri[..87] + "…";
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool IsWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal struct NativeRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}
