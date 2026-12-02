using System;
using System.Runtime.InteropServices;
using System.Text;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// Windows DPAPI（CurrentUser 作用域）加解密，只用来保护 WebDAV 密码。
///
/// 为什么不用 <c>System.Security.Cryptography.ProtectedData</c>：net8.0 里它是一个
/// 独立 NuGet 包（Windows 专用），而本工程一向「能只用 BCL 就不加包」，
/// <c>Core/Ai/AiKeys.cs</c> 已经用 crypt32 P/Invoke 解决过同样的问题，这里沿用同一套写法。
/// 密文语义与 ProtectedData（DataProtectionScope.CurrentUser、可选 UIForbidden）完全一致：
/// 只有当前 Windows 用户能解开，别的用户/别的机器拿到文件也解不开。
/// </summary>
internal static class Dpapi
{
    /// <summary>CRYPTPROTECT_UI_FORBIDDEN：后台进程里不弹任何提示框。</summary>
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>加密成 Base64；DPAPI 不可用时抛 <see cref="InvalidOperationException"/>（中文原因）。</summary>
    public static string Protect(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var input = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Marshal.Copy(bytes, 0, input.Data, bytes.Length);
        try
        {
            if (!CryptProtectData(ref input, "CMC 云存档密码", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
            {
                var code = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"系统拒绝加密（DPAPI 错误码 {code}），已阻止把密码明文写到磁盘。");
            }
            try
            {
                return Convert.ToBase64String(CopyOut(output));
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }

    /// <summary>解密 Base64；密文损坏、换了 Windows 用户或不是本机加密的，一律返回 null。</summary>
    public static string? Unprotect(string base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            return null;
        }
        if (bytes.Length == 0) return null;

        var input = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Marshal.Copy(bytes, 0, input.Data, bytes.Length);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
            {
                return null;
            }
            try
            {
                return Encoding.UTF8.GetString(CopyOut(output));
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }

    private static byte[] CopyOut(DataBlob blob)
    {
        var result = new byte[blob.Size];
        if (blob.Size > 0) Marshal.Copy(blob.Data, result, 0, blob.Size);
        return result;
    }
}
