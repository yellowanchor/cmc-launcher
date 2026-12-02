using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Content;

/// <summary>
/// 某个实例「已安装内容」的快照，用来在搜索结果里打「已安装」徽章。
///
/// 判定只看文件名，不解析依赖、不联网：
/// 1. 目标目录（mods / resourcepacks / shaderpacks / datapacks）里的文件名完全一致；
/// 2. 去掉文件名开头的 <c>[中文名]</c> / <c>【中文名】</c> 前缀后再比较——
///    启动器自己的「文件名格式」会加这种前缀，Modrinth 原始文件名会贴在后面；
/// 3. 兜底：项目 slug / 标题里的每个词都能在该文件名里按「词」找到
///    （<c>jei</c> 命中 <c>[JEI物品管理器] jei-1.20.1-forge-15.62.0.219.jar</c>）。
/// 4. 另外读实例内的安装台账 <c>CMC/content-installed.json</c>，装过一次的项目直接算已安装。
/// </summary>
public sealed class InstalledIndex
{
    private const string JournalFile = "content-installed.json";

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _strippedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _journalProjects = new(StringComparer.OrdinalIgnoreCase);

    private InstalledIndex(string directory)
    {
        Directory = directory;
    }

    /// <summary>没有选中实例时的空索引（永远不会命中）。</summary>
    public static InstalledIndex Empty { get; } = new(string.Empty);

    /// <summary>实际扫描的目录（绝对路径，日志/提示用）。</summary>
    public string Directory { get; }

    /// <summary>目录里的文件数（不含子目录）。</summary>
    public int FileCount => _names.Count;

    public static InstalledIndex Load(CmcPaths paths, InstanceInfo? instance, ContentKind kind)
    {
        if (instance is null) return Empty;

        var spec = ContentKindSpec.Get(kind);
        var directory = Path.Combine(instance.GameDir(paths), spec.TargetDir);
        var index = new InstalledIndex(directory);

        try
        {
            if (System.IO.Directory.Exists(directory))
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(directory))
                {
                    index.AddFileName(Path.GetFileName(file));
                }
            }
        }
        catch (Exception)
        {
            // 目录被占用 / 没权限时按「没装」处理，不影响搜索
        }

        index.LoadJournal(Path.Combine(instance.Dir, "CMC", JournalFile));
        return index;
    }

    /// <summary>是否装了某个文件名（含去掉中文前缀后的名字）。</summary>
    public bool HasFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = Path.GetFileName(fileName);
        return _names.Contains(name) || _strippedNames.Contains(name) || _names.Contains(name + ".disabled");
    }

    /// <summary>搜索结果里的这一项是否已经装在目标实例（文件名 / 台账 / 关键词）。</summary>
    public bool Matches(ContentHit hit)
    {
        if (_journalProjects.Contains(SourceKey(hit.Source, hit.Id))) return true;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(hit.Slug)) candidates.Add(hit.Slug);
        if (!string.IsNullOrWhiteSpace(hit.Title)) candidates.Add(hit.Title);

        foreach (var candidate in candidates)
        {
            var tokens = Tokenize(candidate);
            if (tokens.Count == 0) continue;
            if (tokens.All(token => _tokens.Contains(token))) return true;
        }

        return false;
    }

    private void AddFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;

        _names.Add(fileName);
        // 启停 Mod 时文件会被改名成 xxx.jar.disabled，仍然算已安装
        if (fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
        {
            _names.Add(fileName[..^".disabled".Length]);
        }

        foreach (var variant in StripPrefixes(fileName))
        {
            _strippedNames.Add(variant);
            foreach (var token in Tokenize(variant)) _tokens.Add(token);
        }
    }

    /// <summary>剥掉开头的 [..] / 【..】 / (..) 前缀，返回原文件名与剥掉一到多层的版本。</summary>
    private static IEnumerable<string> StripPrefixes(string fileName)
    {
        yield return fileName;

        var current = fileName;
        for (var round = 0; round < 4; round += 1)
        {
            var trimmed = current.TrimStart();
            if (trimmed.Length == 0) yield break;

            var close = trimmed[0] switch
            {
                '[' => ']',
                '【' => '】',
                '(' => ')',
                '（' => '）',
                _ => '\0',
            };
            if (close == '\0') yield break;

            var end = trimmed.IndexOf(close);
            if (end <= 0) yield break;

            current = trimmed[(end + 1)..].TrimStart();
            if (current.Length == 0) yield break;
            yield return current;
        }
    }

    /// <summary>把名字拆成小写词（按非字母数字切），丢掉扩展名、纯数字和过短的词。</summary>
    private static List<string> Tokenize(string raw)
    {
        var name = raw.Trim();
        foreach (var extension in new[] { ".disabled", ".jar", ".zip" })
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^extension.Length];
            }
        }

        var tokens = new List<string>();
        var builder = new StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                continue;
            }

            Flush(builder, tokens);
        }

        Flush(builder, tokens);
        return tokens;
    }

    private static void Flush(StringBuilder builder, List<string> tokens)
    {
        if (builder.Length == 0) return;
        var token = builder.ToString();
        builder.Clear();
        if (token.Length < 3) return;
        if (token.All(char.IsDigit)) return;

        if (!tokens.Contains(token, StringComparer.OrdinalIgnoreCase)) tokens.Add(token);
    }

    private void LoadJournal(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return;
            if (root["files"] is not JsonObject files) return;

            foreach (var pair in files)
            {
                // key 形如 "Modrinth:projectId:versionId"，projectId 本身不含冒号
                var parts = pair.Key.Split(':');
                if (parts.Length < 2) continue;
                _journalProjects.Add(parts[0] + ":" + parts[1]);
            }
        }
        catch (Exception)
        {
            // 台账坏了就当没装过，安装时 ContentJournal 会重建
        }
    }

    private static string SourceKey(ContentSource source, string projectId) =>
        (source == ContentSource.Modrinth ? "Modrinth" : "CurseForge") + ":" + projectId;
}
