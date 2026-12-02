using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 同步 <c>options.txt</c> 的 <c>resourcePacks</c> 行。
///
/// 铁律（旧版踩过的坑）：**只能追加 / 移除目标条目，其它条目一个都不能动、顺序也不能变**。
/// Minecraft 是按这个列表从下到上叠资源的，重排会让玩家的材质包 / 汉化包顺序错乱。
///
/// 另一个铁律：写之前留一份 <c>options.txt.bak</c>，玩家手动改回来还有救。
/// </summary>
public static class OptionsTxtPacks
{
    public enum Result
    {
        /// <summary>条目已追加进 resourcePacks。</summary>
        Added,

        /// <summary>条目已从 resourcePacks 移除。</summary>
        Removed,

        /// <summary>列表里本来就是这个状态，文件没动。</summary>
        Unchanged,

        /// <summary>options.txt 不存在，或解析 / 写入失败（message 里有原因）。</summary>
        Missing
    }

    private const string Key = "resourcePacks:";

    /// <summary>
    /// 让 <paramref name="fileName"/> 这个资源包在 options.txt 里启用或禁用。
    /// <paramref name="fileName"/> 可以是 <c>xxx.zip</c> 或 <c>xxx.zip.disabled</c>。
    /// </summary>
    public static Result SetEnabled(string gameDir, string fileName, bool enabled, out string message)
    {
        var name = fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".disabled".Length]
            : fileName;
        var entry = "file/" + name;
        var file = Path.Combine(gameDir, "options.txt");

        if (!File.Exists(file))
        {
            message = $"options.txt 不存在（游戏首次启动后生成），{name} 已在文件夹里改名；进游戏后在「资源包」界面手动{(enabled ? "启用" : "禁用")}";
            return Result.Missing;
        }

        try
        {
            var text = File.ReadAllText(file);
            var crlf = text.Contains("\r\n", StringComparison.Ordinal);
            var normalized = text.Replace("\r\n", "\n");
            var trailing = normalized.EndsWith("\n", StringComparison.Ordinal);
            var body = trailing ? normalized[..^1] : normalized;
            var lines = body.Length == 0 ? Array.Empty<string>() : body.Split('\n');

            var index = -1;
            for (var i = 0; i < lines.Length; i += 1)
            {
                if (lines[i].StartsWith(Key, StringComparison.Ordinal)) { index = i; break; }
            }

            var packs = new List<string>();
            if (index >= 0)
            {
                var raw = lines[index][Key.Length..];
                try
                {
                    packs = Deserialize(raw) ?? new List<string>();
                }
                catch (Exception)
                {
                    message = "options.txt 的 resourcePacks 不是合法 JSON 数组，未改动（文件保持原样）";
                    return Result.Unchanged;
                }
            }

            var contains = packs.Contains(entry, StringComparer.Ordinal);
            if (enabled && contains)
            {
                message = $"{name} 已在 options.txt 的 resourcePacks 里，无需改动";
                return Result.Unchanged;
            }
            if (!enabled && !contains)
            {
                message = $"{name} 本来就不在 options.txt 的 resourcePacks 里，无需改动";
                return Result.Unchanged;
            }

            if (enabled) packs.Add(entry);
            else packs.RemoveAll(item => string.Equals(item, entry, StringComparison.Ordinal));

            var nextLine = Key + Serialize(packs);
            var output = new List<string>(lines);
            if (index >= 0) output[index] = nextLine;
            else output.Add(nextLine);

            var result = string.Join("\n", output);
            if (trailing || index < 0) result += "\n";
            if (crlf) result = result.Replace("\n", "\r\n");

            // 先备份再写：玩家手动恢复只需要把 options.txt.bak 复制回去
            try { File.Copy(file, file + ".bak", overwrite: true); }
            catch (Exception backupError) { message = "备份 options.txt 失败：" + backupError.Message; return Result.Missing; }

            File.WriteAllText(file, result, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            message = enabled
                ? $"options.txt：已追加 {entry}（其余条目顺序保持不变）"
                : $"options.txt：已移除 {entry}（其余条目顺序保持不变）";
            return enabled ? Result.Added : Result.Removed;
        }
        catch (Exception error)
        {
            message = "同步 options.txt 失败：" + error.Message;
            return Result.Missing;
        }
    }

    /// <summary>读出当前的 resourcePacks 列表（诊断 / 测试用）。</summary>
    public static IReadOnlyList<string> Read(string gameDir)
    {
        var file = Path.Combine(gameDir, "options.txt");
        if (!File.Exists(file)) return Array.Empty<string>();
        try
        {
            foreach (var line in File.ReadAllLines(file))
            {
                if (!line.StartsWith(Key, StringComparison.Ordinal)) continue;
                var list = Deserialize(line[Key.Length..]);
                return list ?? (IReadOnlyList<string>)Array.Empty<string>();
            }
        }
        catch (Exception)
        {
            // 读不出来就当空列表
        }
        return Array.Empty<string>();
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        // 资源包文件名里有中文（实例里就有「指南针汉化」这种），不能被转义成 \uXXXX
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static List<string>? Deserialize(string raw) =>
        JsonSerializer.Deserialize<List<string>>(raw.Trim(), Options);

    private static string Serialize(List<string> packs) => JsonSerializer.Serialize(packs, Options);
}
