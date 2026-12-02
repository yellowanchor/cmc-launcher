using System;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Install;

/// <summary>Maven 坐标（<c>group:artifact:version[:classifier][@ext]</c>）解析与相对路径拼装。</summary>
internal sealed record MavenName(string Group, string Artifact, string Version, string? Classifier, string Extension)
{
    public string FileName => string.IsNullOrEmpty(Classifier)
        ? $"{Artifact}-{Version}.{Extension}"
        : $"{Artifact}-{Version}-{Classifier}.{Extension}";

    /// <summary>库目录下的相对路径（用 / 分隔，落盘时换成系统分隔符）。</summary>
    public string RelativePath => $"{Group.Replace('.', '/')}/{Artifact}/{Version}/{FileName}";

    /// <summary>去重键（不含扩展名，含 classifier）。</summary>
    public string Key => $"{Group}:{Artifact}:{Version}:{Classifier ?? string.Empty}";

    public static MavenName? TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var text = raw.Trim();
        string? extension = null;

        var at = text.LastIndexOf('@');
        if (at > 0)
        {
            extension = text.Substring(at + 1).Trim();
            text = text.Substring(0, at);
        }

        var parts = text.Split(':');
        if (parts.Length < 3) return null;

        var classifier = parts.Length >= 4 && parts[3].Length > 0 ? parts[3] : null;
        var ext = string.IsNullOrEmpty(extension) ? "jar" : extension;
        return new MavenName(parts[0], parts[1], parts[2], classifier, ext);
    }
}

/// <summary>当前平台的规则判定（对应旧版 <c>core/rules.ts</c>）。</summary>
internal static class RuleContext
{
    public static string OsName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
        : "linux";

    public static string OsArch => Environment.Is64BitProcess ? "x64" : "x86";

    public static string OsVersion => Environment.OSVersion.Version.ToString(3);
}

internal static class RuleMatcher
{
    /// <summary>
    /// 规则判定：无规则 = 允许；否则“最后一条匹配到的规则”决定结果，未匹配 = 拒绝。
    /// features 一律按未启用处理（启动器不传 has_custom_resolution 之类）。
    /// </summary>
    public static bool Allowed(JsonArray? rules)
    {
        if (rules is null || rules.Count == 0) return true;

        var allowed = false;
        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            if (!Matches(rule)) continue;
            allowed = string.Equals(ReadString(rule["action"]), "allow", StringComparison.OrdinalIgnoreCase);
        }
        return allowed;
    }

    private static bool Matches(JsonObject rule)
    {
        if (rule["os"] is JsonObject os)
        {
            var name = ReadString(os["name"]);
            if (name is { Length: > 0 } && !string.Equals(name, RuleContext.OsName, StringComparison.OrdinalIgnoreCase))
                return false;

            var arch = ReadString(os["arch"]);
            if (arch is { Length: > 0 } && !string.Equals(arch, RuleContext.OsArch, StringComparison.OrdinalIgnoreCase))
                return false;

            var version = ReadString(os["version"]);
            if (version is { Length: > 0 })
            {
                try
                {
                    if (!Regex.IsMatch(RuleContext.OsVersion, version)) return false;
                }
                catch
                {
                    // 正则写坏当不匹配，别把整个安装炸掉
                    return false;
                }
            }
        }

        if (rule["features"] is JsonObject features)
        {
            foreach (var pair in features)
            {
                if (pair.Value is JsonValue value && value.TryGetValue<bool>(out var required) && required)
                {
                    // 我们从不开启特性（自定义分辨率、demo 等），所以要求 true 的规则不匹配
                    return false;
                }
            }
        }

        return true;
    }

    public static string ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
}

/// <summary>
/// 原生库（natives）筛选：classifier 里带架构标签的，只留当前架构 + universal。
/// 没有标签的（lwjgl-2.9.4-nightly 这种）一律保留。
/// </summary>
internal static class NativeFilter
{
    private static readonly string[] X64Tags = { "64", "x64", "amd64", "x86_64", "universal" };
    private static readonly string[] Arm64Tags = { "arm64", "aarch64", "universal" };
    private static readonly string[] X86Tags = { "32", "x86", "i386", "universal" };
    private static readonly string[] Arm32Tags = { "arm32", "arm", "universal" };

    public static bool Compatible(string? classifier)
    {
        if (string.IsNullOrEmpty(classifier)) return true;

        var text = classifier.ToLowerInvariant();

        // 只有 classifier 里真的带架构标签时才过滤；"natives-windows" 这种无标签的必须保留
        if (!ArchTagRegex.IsMatch(text)) return true;

        var tags = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => Arm64Tags,
            Architecture.Arm => Arm32Tags,
            Architecture.X86 => X86Tags,
            _ => X64Tags,
        };

        foreach (var tag in tags)
        {
            if (!TagRegex(tag).IsMatch(text)) continue;
            // 32 位清单不能吃 64 位的 classifier（x86_64 / amd64 / x64）
            if (tags == X86Tags && text.Contains("64")) continue;
            return true;
        }
        return false;
    }

    private static readonly Regex ArchTagRegex = new(
        @"(^|[-_])(x64|x86_64|amd64|arm64|aarch64|arm32|arm|x86|i386|universal|32|64)([-_]|$)",
        RegexOptions.Compiled);

    private static Regex TagRegex(string tag) =>
        new($@"(^|[-_]){Regex.Escape(tag)}([-_]|$)", RegexOptions.Compiled);
}
