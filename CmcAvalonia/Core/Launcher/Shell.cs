using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 打开文件夹 / 在资源管理器中定位文件。
///
/// 为什么不用 <c>Process.Start("explorer.exe", path)</c>：
/// 本机实测会弹出 "explorer.exe - Application Error 0xc0000142"（DLL 初始化失败），
/// 直接从我们的进程 spawn 一个新的 explorer.exe 起不来。
///
/// 正确做法是让**已经在运行的**资源管理器（shell）来打开窗口：
///   1. <c>SHOpenFolderAndSelectItems</c>（shell COM，可顺带选中文件）
///   2. <c>ShellExecuteEx</c> + <c>SEE_MASK_INVOKEIDLIST</c>（把 PIDL 交给 shell）
///   3. 最后才退化到 <c>Process.Start(dir)</c> / 直接 spawn explorer.exe
/// 每次失败都把 HRESULT 记进诊断串，方便定位。
/// </summary>
public static class Shell
{
    private const int S_OK = 0;
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHParseDisplayName(
        string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string lpVerb;
        public string lpFile;
        public string lpParameters;
        public string lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    /// <summary>最近一次打开失败的诊断信息（给日志面板用）。</summary>
    public static string LastDiagnostics { get; private set; } = string.Empty;

    /// <summary>打开目录；目录不存在会先创建。返回 true 表示已交给资源管理器。</summary>
    public static bool OpenFolder(string dir, out string diagnostics)
    {
        LastDiagnostics = string.Empty;
        if (string.IsNullOrWhiteSpace(dir))
        {
            diagnostics = "路径为空";
            return false;
        }

        try { Directory.CreateDirectory(dir); } catch { /* 建不出来也照样尝试打开 */ }

        // 低完整性级别（Low IL）进程没有权限让 shell 开窗口：COM 返回 E_ACCESSDENIED，
        // ShellExecute 会弹出「Windows 无法访问指定设备、路径或文件」，显式 spawn
        // explorer.exe 更是直接 0xc0000142。此时直接给出人能看懂的提示，别再试了。
        if (ProcessContext.IsLowIntegrity())
        {
            diagnostics = "当前进程为低完整性级别（Low IL），系统禁止它唤起资源管理器；请从桌面快捷方式正常启动启动器后再试（路径：" + dir + "）";
            LastDiagnostics = diagnostics;
            return false;
        }

        if (OpenViaShell(dir, null, out var shellDiag))
        {
            diagnostics = "SHOpenFolderAndSelectItems; " + shellDiag;
            return true;
        }

        var notes = new System.Text.StringBuilder();
        notes.Append("COM[").Append(shellDiag).Append(']');

        if (ShellExecuteOnPath(dir, out var hr2)) { diagnostics = notes.Append("; ShellExecuteEx 成功").ToString(); return true; }
        notes.Append("; ShellExecuteEx=0x").Append(hr2.ToString("X8"));

        try
        {
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            diagnostics = notes.Append("; Process.Start(dir) 成功").ToString();
            return true;
        }
        catch (Exception error)
        {
            notes.Append("; Process.Start 失败:").Append(error.Message);
        }

        // 注意：**不要**再显式 spawn explorer.exe。受限令牌/沙箱下它会以
        // 0xc0000142（DLL 初始化失败）弹一个系统错误框，比「没反应」更糟。
        diagnostics = notes.ToString();
        LastDiagnostics = diagnostics;
        return false;
    }

    /// <summary>在资源管理器中打开目录并选中某个文件（文件不存在则退化为打开目录）。</summary>
    public static bool RevealInFolder(string filePath, out string diagnostics)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            diagnostics = "路径为空";
            return false;
        }

        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full);
        if (dir is null || !File.Exists(full)) return OpenFolder(dir ?? full, out diagnostics);

        if (OpenViaShell(dir, full, out var shellDiag))
        {
            diagnostics = "SHOpenFolderAndSelectItems(选中); " + shellDiag;
            return true;
        }

        var result = OpenFolder(dir, out var inner);
        diagnostics = "选中失败[" + shellDiag + "] → " + inner;
        return result;
    }

    private static bool ShellExecuteOnPath(string target, out int hresult)
    {
        hresult = 0;
        try
        {
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_INVOKEIDLIST | SEE_MASK_NOCLOSEPROCESS,
                lpVerb = "open",
                lpFile = target,
                nShow = 1
            };
            var ok = ShellExecuteEx(ref info);
            if (info.hProcess != IntPtr.Zero) CloseHandle(info.hProcess);
            hresult = Marshal.GetLastWin32Error();
            return ok;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>用 shell COM 打开目录（可选选中一个子项）。必须在 STA 线程上调用。</summary>
    private static bool OpenViaShell(string folder, string? selectFile, out string diag)
    {
        diag = string.Empty;
        try
        {
            var apartment = Thread.CurrentThread.GetApartmentState();
            if (apartment != ApartmentState.STA)
            {
                var ok = false;
                var inner = string.Empty;
                var worker = new Thread(() => ok = OpenViaShell(folder, selectFile, out inner));
                worker.SetApartmentState(ApartmentState.STA);
                worker.IsBackground = true;
                worker.Start();
                worker.Join(4000);
                diag = "mta→sta; " + inner;
                return ok;
            }

            var parseHr = SHParseDisplayName(folder, IntPtr.Zero, out var folderPidl, 0, out _);
            if (parseHr != S_OK || folderPidl == IntPtr.Zero)
            {
                diag = $"sta; parse=0x{parseHr:X8}";
                return false;
            }

            try
            {
                if (selectFile is null)
                {
                    var openHr = SHOpenFolderAndSelectItems(folderPidl, 0, IntPtr.Zero, 0);
                    diag = $"sta; parse=0x{parseHr:X8}; open=0x{openHr:X8}";
                    return openHr == S_OK;
                }

                var fileHr = SHParseDisplayName(selectFile, IntPtr.Zero, out var filePidl, 0, out _);
                if (fileHr != S_OK || filePidl == IntPtr.Zero)
                {
                    diag = $"sta; parse=0x{parseHr:X8}; fileParse=0x{fileHr:X8}";
                    return false;
                }

                try
                {
                    // cidl = 1 时 apidl 就是「只含一个 PIDL 的数组」= 这个 PIDL 自身
                    var openHr = SHOpenFolderAndSelectItems(folderPidl, 1, filePidl, 0);
                    diag = $"sta; parse=0x{parseHr:X8}; open=0x{openHr:X8}";
                    return openHr == S_OK;
                }
                finally
                {
                    CoTaskMemFree(filePidl);
                }
            }
            finally
            {
                CoTaskMemFree(folderPidl);
            }
        }
        catch (Exception error)
        {
            diag = "exception: " + error.Message;
            Trace.WriteLine("打开文件夹异常：" + error.Message);
            return false;
        }
    }

    private static string Quote(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

    /// <summary>用系统默认程序打开文件/链接（不直接 spawn 具体程序）。</summary>
    public static bool OpenWithShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            return true;
        }
        catch (Exception error)
        {
            Trace.WriteLine("打开失败：" + error.Message);
            return false;
        }
    }
}
