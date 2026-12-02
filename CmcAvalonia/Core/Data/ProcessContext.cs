using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// 诊断用：读当前进程的完整性级别（Low/Medium/High）与是否在 Job 对象里，
/// 用来解释「为什么同一个路径，别的程序能打开文件夹、我们不行」。
/// 完整性级别过低（Low/AppContainer）时，shell 会拒绝打开窗口。
/// </summary>
public static class ProcessContext
{
    private const int TokenIntegrityLevel = 25;
    private const int TokenIsAppContainer = 29;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr buffer, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>当前进程是否处于低完整性级别（Low / Untrusted）——此时系统禁止唤起资源管理器。</summary>
    public static bool IsLowIntegrity()
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008 /*TOKEN_QUERY*/, out var token)) return false;
            try
            {
                var size = 0;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out size);
                if (size <= 0) return false;

                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return false;
                    var sid = Marshal.ReadIntPtr(buffer);
                    var count = Marshal.ReadByte(sid, 1);
                    if (count == 0) return false;
                    var last = Marshal.ReadInt32(sid, 8 + (count - 1) * 4);
                    return last < 0x2000; // 低于 Medium 都算受限
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    public static string Describe()
    {        var parts = new System.Collections.Generic.List<string>();

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            parts.Add("user=" + identity.Name);
        }
        catch { }

        try
        {
            if (OpenProcessToken(GetCurrentProcess(), 0x0008 /*TOKEN_QUERY*/, out var token))
            {
                try
                {
                    var size = 0;
                    GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out size);
                    var buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _))
                        {
                            // TOKEN_MANDATORY_LABEL { SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes } }
                            var sidPtr = Marshal.ReadIntPtr(buffer);
                            parts.Add("integrity=" + IntegrityName(sidPtr));
                        }
                    }
                    finally { Marshal.FreeHGlobal(buffer); }

                    var appContainer = 0;
                    var acBuffer = Marshal.AllocHGlobal(4);
                    try
                    {
                        if (GetTokenInformation(token, TokenIsAppContainer, acBuffer, 4, out _))
                        {
                            appContainer = Marshal.ReadInt32(acBuffer);
                        }
                    }
                    finally { Marshal.FreeHGlobal(acBuffer); }
                    parts.Add("appContainer=" + (appContainer != 0));
                }
                finally { CloseHandle(token); }
            }
        }
        catch { }

        try
        {
            if (IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out var inJob)) parts.Add("inJob=" + inJob);
        }
        catch { }

        return string.Join(" ", parts);
    }

    private static string IntegrityName(IntPtr sid)
    {
        var subAuthorities = Marshal.ReadByte(sid, 1);
        if (subAuthorities == 0) return "?";
        var last = Marshal.ReadInt32(sid, 8 + (subAuthorities - 1) * 4);
        return last switch
        {
            0x0000 => "Untrusted",
            0x1000 => "Low",
            0x2000 => "Medium",
            0x2100 => "MediumPlus",
            0x3000 => "High",
            0x4000 => "System",
            _ => "0x" + last.ToString("X4")
        };
    }
}
