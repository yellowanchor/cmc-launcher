using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 「记住上次窗口大小」的写端。
///
/// <para>
/// 旧版 Electron 靠 BrowserWindow 事件记尺寸；新版直接把 java 进程拉起来，管不到游戏窗口，
/// 所以这里用 Win32 按 <b>进程 ID</b> 找窗口、读客户区尺寸，等到 java 退出时再落盘到
/// <c>versions/&lt;id&gt;/CMC/window.json</c>（读端是 <see cref="LaunchOptions"/> 的 ReadRememberedWindow）。
/// </para>
/// <para>
/// 只在窗口模式为 <see cref="WindowMode.Remember"/> 时工作：其它模式下次启动不会读这个文件，
/// 写进去只会制造「看起来记住了但没用」的错觉。
/// </para>
/// </summary>
public static class GameWindowMemory
{
    /// <summary>轮询间隔：游戏窗口在 JVM/Mod 加载阶段还不存在，每秒探一次够了，开销可忽略。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// 开始跟踪游戏窗口尺寸，进程退出后写 window.json。
    /// </summary>
    /// <param name="process">已启动的 java 进程。</param>
    /// <param name="instance">实例（决定 window.json 落在哪个目录）。</param>
    /// <param name="window">本次解析出的窗口设置（只有 Remember 才记）。</param>
    /// <param name="log">日志回调。</param>
    public static void StartTracking(Process process, InstanceInfo instance, WindowSize window, Action<string> log)
    {
        if (window.Mode != WindowMode.Remember)
        {
            return;
        }

        var pid = process.Id;
        var path = Path.Combine(instance.Dir, "CMC", "window.json");

        _ = Task.Run(async () =>
        {
            (int Width, int Height)? last = null;
            try
            {
                while (!process.HasExited)
                {
                    var found = TryReadWindowSize(pid);
                    if (found is { } size && size.Width >= WindowSizing.MinSize && size.Height >= WindowSizing.MinSize)
                    {
                        last = size;
                    }

                    await Task.Delay(PollInterval).ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException)
            {
                // 进程已退出时 Process.Handle 会抛「No process is associated with this object」，
                // 这是正常收尾而不是故障，不写日志吓用户。
            }
            catch (Exception ex)
            {
                log($"[窗口记忆] 跟踪失败：{ex.Message}");
            }

            if (last is not { } final)
            {
                log("[窗口记忆] 没读到游戏窗口尺寸（可能没进到图形界面），保留上次记录");
                return;
            }

            try
            {
                WriteRemembered(path, final.Width, final.Height);
                log($"[窗口记忆] 已记住游戏窗口大小 {final.Width}×{final.Height}（下次以「记住上次窗口」启动时生效）");
            }
            catch (Exception ex)
            {
                log($"[窗口记忆] 写入 window.json 失败：{ex.Message}");
            }
        });
    }

    /// <summary>
    /// 写 <c>window.json</c>：保留文件里已有的其它键，只更新 width/height/updatedAt。
    /// </summary>
    internal static void WriteRemembered(string path, int width, int height)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        System.Text.Json.Nodes.JsonObject root = new();
        if (File.Exists(path))
        {
            try
            {
                var raw = File.ReadAllText(path, Encoding.UTF8);
                if (!string.IsNullOrWhiteSpace(raw) &&
                    System.Text.Json.Nodes.JsonNode.Parse(raw) is System.Text.Json.Nodes.JsonObject existing)
                {
                    root = existing;
                }
            }
            catch
            {
                // 坏文件直接重建，旧内容另存一份，避免用户配置彻底丢光。
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { /* 忽略 */ }
            }
        }

        root["width"] = width;
        root["height"] = height;
        root["updatedAt"] = DateTimeOffset.Now.ToString("O");

        var temp = path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// 在该进程的顶层窗口里挑一个「像游戏窗口」的：优先 GLFW/LWJGL 类名，其次面积最大的可见窗口。
    /// 客户区尺寸才是 <c>--width/--height</c> 对应的值，所以用 GetClientRect 而不是 GetWindowRect。
    /// </summary>
    private static (int Width, int Height)? TryReadWindowSize(int pid)
    {
        (int Width, int Height)? best = null;
        var bestArea = 0;

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid) return true;
            if (!IsWindowVisible(hwnd)) return true;

            var classBuffer = new StringBuilder(256);
            GetClassName(hwnd, classBuffer, classBuffer.Capacity);
            var cls = classBuffer.ToString();
            var isGameClass = cls.Contains("GLFW", StringComparison.OrdinalIgnoreCase) ||
                              cls.Contains("LWJGL", StringComparison.OrdinalIgnoreCase);

            if (!GetClientRect(hwnd, out var rect)) return true;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < WindowSizing.MinSize || height < WindowSizing.MinSize) return true;

            var area = width * height;
            // 非游戏类名：只有比当前候选更大才顶替（java 进程可能带启动画面/错误框之类的窗口）。
            if (!isGameClass && best is not null && area <= bestArea) return true;

            best = (width, height);
            bestArea = area;
            // 明确命中游戏窗口类名就不用再看别的窗口了。
            return !isGameClass;
        }, IntPtr.Zero);

        return best;
    }

    // ---------------- Win32 ----------------

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
