using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Ai;

/// <summary>
/// CMC/ai/keys.json 的读写。密钥永远只以 DPAPI（CurrentUser）密文的 Base64 形式落盘，
/// 与旧版 safeStorage 语义一致；AI 分析关闭时直接拒绝保存，杜绝明文。
/// </summary>
public static class AiKeys
{
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    /// <summary>用 DPAPI（CurrentUser 范围）加密一段文本，返回 Base64。</summary>
    public static string Protect(string text)
    {
        var input = Encoding.UTF8.GetBytes(text);
        var blobIn = new DataBlob { Size = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var blobOut = default(DataBlob);
        try
        {
            Marshal.Copy(input, 0, blobIn.Data, input.Length);
            if (!CryptProtectData(ref blobIn, "CMC AI API key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out blobOut))
            {
                throw new InvalidOperationException("DPAPI 加密失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            var encrypted = new byte[blobOut.Size];
            Marshal.Copy(blobOut.Data, encrypted, 0, blobOut.Size);
            return Convert.ToBase64String(encrypted);
        }
        finally
        {
            if (blobIn.Data != IntPtr.Zero) Marshal.FreeHGlobal(blobIn.Data);
            if (blobOut.Data != IntPtr.Zero) LocalFree(blobOut.Data);
        }
    }

    /// <summary>解密 Base64 的 DPAPI 密文；失败返回 null（可能换过 Windows 账户）。</summary>
    public static string? Unprotect(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return null;
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(protectedBase64.Trim()); }
        catch { return null; }

        var blobIn = new DataBlob { Size = encrypted.Length, Data = Marshal.AllocHGlobal(encrypted.Length) };
        var blobOut = default(DataBlob);
        try
        {
            Marshal.Copy(encrypted, 0, blobIn.Data, encrypted.Length);
            if (!CryptUnprotectData(ref blobIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out blobOut))
            {
                return null;
            }

            var plain = new byte[blobOut.Size];
            Marshal.Copy(blobOut.Data, plain, 0, blobOut.Size);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            if (blobIn.Data != IntPtr.Zero) Marshal.FreeHGlobal(blobIn.Data);
            if (blobOut.Data != IntPtr.Zero) LocalFree(blobOut.Data);
        }
    }

    /// <summary>清除已保存的密钥（文件保留空对象，语义与旧版一致）。</summary>
    public static void Clear(CmcPaths paths)
    {
        try
        {
            AiConfig.WriteJson(AiPaths.KeysFile(paths), new JsonObject());
        }
        catch
        {
            // 清不掉也不该让界面崩
        }
    }

    public static bool HasKey(CmcPaths paths)
    {
        var raw = ReadProtected(paths);
        return !string.IsNullOrWhiteSpace(raw);
    }

    /// <summary>已保存的密文（只给界面显示前 12 个字符用，绝不返回明文）。</summary>
    public static string ReadProtected(CmcPaths paths)
    {
        try
        {
            var file = AiPaths.KeysFile(paths);
            if (!File.Exists(file)) return string.Empty;
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject root) return string.Empty;
            return root["apiKeyProtected"] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
                ? text
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>读取可用密钥；没有或解不开返回 null。</summary>
    public static string? ReadApiKey(CmcPaths paths) => Unprotect(ReadProtected(paths));

    /// <summary>
    /// 保存密钥。关闭 AI 分析时拒绝（旧版语义：不允许明文落盘，也不该偷偷存）。
    /// </summary>
    public static void Save(CmcPaths paths, AiConfig config, string apiKey)
    {
        if (!config.Enabled)
        {
            throw new InvalidOperationException("AI 分析已关闭：请先打开开关，再保存密钥（关闭状态下不允许写入密钥）。");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("密钥不能为空。");
        }

        var protectedText = Protect(apiKey.Trim());
        AiConfig.WriteJson(AiPaths.KeysFile(paths), new JsonObject
        {
            ["apiKeyProtected"] = protectedText,
        });
    }
}
