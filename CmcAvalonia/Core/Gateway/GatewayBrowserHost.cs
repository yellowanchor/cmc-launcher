using System.Diagnostics;

namespace CmcAvalonia.Core.Gateway;

/// <summary>
/// 内置浏览器宿主：把「在启动器里看网盘后台」这件事外包给一个小工具进程
/// <c>CmcGatewayBrowser.exe</c>（WinForms + WebView2）。
///
/// 为什么不直接在 Avalonia 里放 WebView？Avalonia 没有官方 WebView2 控件，
/// 而要引 WinForms 就得把整个启动器项目的 TFM 改成 net8.0-windows 并打开
/// UseWindowsForms —— 那会给所有文件注入 System.Windows.Forms/System.Drawing 的
/// 隐式 using，和 Avalonia 的 Application/Control/Image/Size 全线撞名（实测 40+ 个 CS0104）。
/// 拆成独立进程既躲开了命名冲突，也让 WebView2 崩了不会带走启动器。
/// </summary>
public static class GatewayBrowserHost
{
    private const string HelperName = "CmcGatewayBrowser.exe";

    private static Process? _process;

    /// <summary>内置浏览器宿主可执行文件的完整路径（找不到返回 null）。</summary>
    public static string? HelperPath()
    {
        // 独立子目录（browser/）避免和主程序的 Avalonia DLL 抢文件名；老布局（根目录）也兼容一下。
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "browser", HelperName),
            Path.Combine(AppContext.BaseDirectory, HelperName),
            Path.Combine(AppContext.BaseDirectory, "gateway", HelperName),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>
    /// 启动（或复用）内置浏览器窗口。失败时不抛异常，原因通过 <paramref name="error"/> 返回，
    /// 调用方据此回退到系统浏览器。
    /// </summary>
    public static bool TryOpen(string url, string dataRoot, out string? error)
    {
        error = null;
        try
        {
            if (_process is { HasExited: false })
            {
                // 宿主是单实例的，再次调用只会把已有窗口提到前面，这里只需确认它还活着。
                return true;
            }

            var helper = HelperPath();
            if (helper is null)
            {
                error = "未找到 " + HelperName + "（应与启动器同目录）";
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = helper,
                Arguments = "--url \"" + url.Replace("\"", string.Empty) + "\" --data \"" + Path.Combine(dataRoot, "tmp", "webview2") + "\"",
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = Path.GetDirectoryName(helper) ?? AppContext.BaseDirectory,
            };
            _process = Process.Start(psi);
            return _process is not null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>应用退出时调用，尽量别留下孤儿窗口/进程。</summary>
    public static void Close()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch
        {
            // 宿主已自己退出
        }
    }
}
