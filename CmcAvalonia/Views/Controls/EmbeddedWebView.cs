using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Gateway.Browser;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Controls;

/// <summary>
/// 把 WebView2 的原生子窗口塞进 Avalonia 控件树里的宿主。
///
/// 原理：Avalonia 的 <see cref="NativeControlHost"/> 允许子类创建一个「原生控件」，
/// 它会被放到 Avalonia 顶层窗口的客户区里。这里创建的不是 WinForms 控件，而是一个裸的
/// Win32 子窗口（<c>CreateWindowEx(WS_CHILD | WS_VISIBLE)</c>，窗口类用系统自带的
/// <c>STATIC</c>，不需要注册自己的 WNDPROC），WebView2 的控制器再挂到这个子窗口上。
///
/// 为什么不用 <c>STATIC</c> 之外的自定义类：WebView2 要求宿主窗口不拦截消息（DefWindowProc
/// 原样转发），STATIC 就是最省事的 DefWindowProc 载体，也避免注册类名带来的进程级全局状态。
///
/// 注意：原生子窗口永远绘制在 Avalonia 合成层之上，所以必须自己做两件事——
/// ① 随控件 bounds 变化同步位置/尺寸（DIP × RenderScaling）；
/// ② 控件不可见时把它藏起来（<c>ShowWindow(SW_HIDE)</c>），否则切走页面后网页还浮在界面上。
/// </summary>
public sealed class EmbeddedWebView : NativeControlHost, IGatewayNativeHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private IntPtr _hwnd;
    private double _lastWidth = -1;
    private double _lastHeight = -1;
    private double _lastScale = -1;
    private bool _syncing;

    public EmbeddedWebView()
    {
        // Bounds / IsVisible 都是直接属性，订阅最省事；两者变化后都要把原生窗口摆回去。
        this.GetObservable(BoundsProperty).Subscribe(new AnonymousObserver<Rect>(_ => SyncNativeHost()));
        this.GetObservable(IsVisibleProperty).Subscribe(new AnonymousObserver<bool>(visible => ApplyVisibility(visible)));
    }

    /// <inheritdoc />
    public IntPtr NativeHandle => _hwnd;

    /// <inheritdoc />
    public double RasterizationScale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    /// <inheritdoc />
    public (double Width, double Height) ViewportDip
    {
        get
        {
            var scale = RasterizationScale;
            var w = Bounds.Width > 0 ? Bounds.Width : _lastWidth / Math.Max(scale, 0.1);
            var h = Bounds.Height > 0 ? Bounds.Height : _lastHeight / Math.Max(scale, 0.1);
            return (Math.Max(0, w), Math.Max(0, h));
        }
    }

    public event Action? NativeHandleCreated;

    public event Action? NativeHandleDestroying;

    public event Action<double, double, double>? ViewportChanged;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var hwnd = CreateWindowExW(
            0,
            "STATIC",
            // 标题留空：STATIC 会把自己的标题画成文字，渲染异常时会露出「CMC.WebView2Host」。
            "",
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 1, 1,
            parent.Handle,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            var code = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"创建 WebView2 宿主子窗口失败（Win32 错误 {code}）");
        }

        _hwnd = hwnd;
        // 先摆好位置再通知外面建 WebView2，避免控制器建在一个 1×1 的窗口上。
        SyncNativeHost();
        ApplyVisibility(IsVisible);
        NativeHandleCreated?.Invoke();
        return new PlatformHandle(hwnd, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle handle)
    {
        // 顺序很重要：先通知模块关掉 WebView2 控制器（它还引用着这个 HWND），再销毁窗口。
        NativeHandleDestroying?.Invoke();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        _lastWidth = _lastHeight = _lastScale = -1;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        // DPI 变化时 Avalonia 会重新布局，这里兜底把新的缩放/尺寸同步给 WebView2。
        SyncNativeHost();
        return size;
    }

    private void ApplyVisibility(bool visible)
    {
        if (_hwnd == IntPtr.Zero) return;
        ShowWindow(_hwnd, visible ? SW_SHOWNOACTIVATE : SW_HIDE);
    }

    /// <summary>
    /// 把控件在 Avalonia 里的位置/尺寸换算成浏览器宿主的父窗口客户区像素，再同步给原生子窗口。
    ///
    /// NativeControlHost 给我们的 parent 不是顶层窗口，而是它自己建的「哑窗口」（DumbWindow，
    /// 盖在控件位置上的一层宿主）。所以不能直接用控件相对顶层的坐标——那会平移两次。
    /// 这里用 MapWindowPoints 把顶层客户区坐标映射到 parent 的客户区坐标，嵌套多少层都对。
    /// </summary>
    private void SyncNativeHost()
    {
        if (_hwnd == IntPtr.Zero || _syncing) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        _syncing = true;
        try
        {
            var scale = top.RenderScaling <= 0 ? 1.0 : top.RenderScaling;
            var origin = this.TranslatePoint(new Point(0, 0), top);
            if (origin is null) return;

            var widthDip = Bounds.Width;
            var heightDip = Bounds.Height;
            if (widthDip <= 0 || heightDip <= 0) return;

            var x = (int)Math.Round(origin.Value.X * scale);
            var y = (int)Math.Round(origin.Value.Y * scale);
            var w = Math.Max(1, (int)Math.Round(widthDip * scale));
            var h = Math.Max(1, (int)Math.Round(heightDip * scale));

            var topHwnd = top.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var parentHwnd = GetParent(_hwnd);
            if (topHwnd != IntPtr.Zero && parentHwnd != IntPtr.Zero && parentHwnd != topHwnd)
            {
                var pt = new POINT { X = x, Y = y };
                if (MapWindowPoints(topHwnd, parentHwnd, ref pt, 1) != 0)
                {
                    x = pt.X;
                    y = pt.Y;
                }
            }

            SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);

            if (Math.Abs(widthDip - _lastWidth) > 0.5 ||
                Math.Abs(heightDip - _lastHeight) > 0.5 ||
                Math.Abs(scale - _lastScale) > 0.001)
            {
                _lastWidth = widthDip;
                _lastHeight = heightDip;
                _lastScale = scale;
                ViewportChanged?.Invoke(widthDip, heightDip, scale);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetParent(IntPtr hwnd);

    /// <summary>把一组点从「从窗口」客户区坐标映射到「到窗口」客户区坐标（这里是顶层窗口 → 哑窗口）。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int MapWindowPoints(IntPtr hwndFrom, IntPtr hwndTo, ref POINT points, int count);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    /// <summary>极简 IObserver，避免为两个订阅各写一个嵌套类。</summary>
    private sealed class AnonymousObserver<T> : IObserver<T>
    {
        private readonly Action<T> _onNext;
        public AnonymousObserver(Action<T> onNext) => _onNext = onNext;
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => _onNext(value);
    }
}
