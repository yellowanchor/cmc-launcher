using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Content;

/// <summary>
/// 资源分类。注意光影的 id 是 <c>shader</c>，不是 <c>shaderpack</c>——
/// 旧版 Electron 在这里写错过一次，导致 <c>CATEGORY_OPTIONS[kind]</c> 取到 undefined 直接把整棵
/// React 树卸载成白屏。新版统一只认这里的 id。
/// </summary>
public enum ContentKind
{
    Mod,
    Modpack,
    Resourcepack,
    Shader,
    Datapack,
}

/// <summary>资源来源。</summary>
public enum ContentSource
{
    Modrinth,
    CurseForge,
}

/// <summary>排序方式。</summary>
public enum ContentSort
{
    Relevance,
    Downloads,
    Newest,
    Follows,
}

/// <summary>
/// 一个分类的元数据：界面 id / 中文名 / Modrinth 的 project_type / CurseForge 的 classId /
/// 装到实例里的目标子目录。
/// </summary>
public sealed record ContentKindSpec(
    ContentKind Kind,
    string Id,
    string Label,
    string ModrinthProjectType,
    int CurseClassId,
    string TargetDir)
{
    public static readonly ContentKindSpec Mod = new(ContentKind.Mod, "mod", "Mod", "mod", 6, "mods");

    public static readonly ContentKindSpec Modpack = new(ContentKind.Modpack, "modpack", "整合包", "modpack", 4471, "modpacks");

    public static readonly ContentKindSpec Resourcepack = new(ContentKind.Resourcepack, "resourcepack", "资源包", "resourcepack", 12, "resourcepacks");

    public static readonly ContentKindSpec Shader = new(ContentKind.Shader, "shader", "光影", "shader", 6552, "shaderpacks");

    public static readonly ContentKindSpec Datapack = new(ContentKind.Datapack, "datapack", "数据包", "datapack", 6945, "datapacks");

    public static readonly ContentKindSpec[] All = { Mod, Modpack, Resourcepack, Shader, Datapack };

    public static ContentKindSpec Get(ContentKind kind) => Array.Find(All, spec => spec.Kind == kind) ?? Mod;

    public static ContentKind Parse(string? id)
    {
        var text = (id ?? string.Empty).Trim().ToLowerInvariant();
        return text switch
        {
            "mod" => ContentKind.Mod,
            "modpack" or "modpacks" => ContentKind.Modpack,
            "resourcepack" or "resourcepacks" => ContentKind.Resourcepack,
            // 旧版把光影写成 shaderpack，这里两种都接住，但只输出 shader
            "shader" or "shaderpack" or "shaderpacks" => ContentKind.Shader,
            "datapack" or "datapacks" => ContentKind.Datapack,
            _ => ContentKind.Mod,
        };
    }
}

/// <summary>下拉框用的固定选项。</summary>
public static class ContentCatalog
{
    public static readonly (string Id, string Label)[] Loaders =
    {
        (string.Empty, "全部加载器"),
        ("fabric", "Fabric"),
        ("forge", "Forge"),
        ("neoforge", "NeoForge"),
        ("quilt", "Quilt"),
    };

    public static readonly (ContentSort Sort, string Label)[] Sorts =
    {
        (ContentSort.Relevance, "相关度"),
        (ContentSort.Downloads, "下载量"),
        (ContentSort.Newest, "最新"),
        (ContentSort.Follows, "收藏"),
    };

    /// <summary>光影的「加载器」在 Modrinth 里其实是 categories（iris / optifine），
    /// 资源包和数据包没有加载器概念，所以按分类给出不同的下拉项。</summary>
    public static IReadOnlyList<(string Id, string Label)> LoadersFor(ContentKind kind) => kind switch
    {
        ContentKind.Mod or ContentKind.Modpack => Loaders,
        ContentKind.Shader => ShaderLoaders,
        _ => NoLoaders,
    };

    private static readonly (string Id, string Label)[] ShaderLoaders =
    {
        (string.Empty, "全部加载器"),
        ("iris", "Iris"),
        ("optifine", "OptiFine"),
    };

    private static readonly (string Id, string Label)[] NoLoaders =
    {
        (string.Empty, "全部加载器"),
    };

    public static string LoaderLabel(string loader) =>
        Loaders
            .Concat(ShaderLoaders)
            .FirstOrDefault(item => string.Equals(item.Id, loader, StringComparison.OrdinalIgnoreCase)).Label ?? loader;

    public static string SortLabel(ContentSort sort) =>
        Sorts.FirstOrDefault(item => item.Sort == sort).Label ?? "相关度";
}

/// <summary>一次搜索的条件。</summary>
public sealed class ContentQuery
{
    public string Text { get; set; } = string.Empty;

    public ContentKind Kind { get; set; } = ContentKind.Mod;

    /// <summary>空 = 全部版本。</summary>
    public string McVersion { get; set; } = string.Empty;

    /// <summary>空 = 全部加载器。</summary>
    public string Loader { get; set; } = string.Empty;

    /// <summary>分类过滤（Modrinth 的 categories，多个之间是 AND）。空 = 不限。</summary>
    public IReadOnlyList<string> Categories { get; set; } = Array.Empty<string>();

    public ContentSort Sort { get; set; } = ContentSort.Relevance;

    public int Offset { get; set; }

    public int Limit { get; set; } = 20;

    public ContentQuery Clone() => new()
    {
        Text = Text,
        Kind = Kind,
        McVersion = McVersion,
        Loader = Loader,
        Categories = Categories,
        Sort = Sort,
        Offset = Offset,
        Limit = Limit,
    };
}

/// <summary>列表里的一条结果（两个来源归一化后）。</summary>
public sealed class ContentHit
{
    public ContentSource Source { get; init; }

    /// <summary>Modrinth = project_id；CurseForge = mod id。</summary>
    public string Id { get; init; } = string.Empty;

    public string Slug { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string IconUrl { get; init; } = string.Empty;

    public long Downloads { get; init; }

    public long Follows { get; init; }

    public string Author { get; init; } = string.Empty;

    public ContentKind Kind { get; init; }

    public string SourceLabel => Source == ContentSource.Modrinth ? "Modrinth" : "CurseForge";

    /// <summary>没有图标时列表上显示的占位首字母。</summary>
    public string Initial =>
        string.IsNullOrWhiteSpace(Title) ? "?" : Title.Trim()[..1].ToUpperInvariant();
}

/// <summary>搜索返回的一页。</summary>
public sealed class ContentSearchResult
{
    public List<ContentHit> Hits { get; init; } = new();

    public int Total { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = 20;

    /// <summary>需要额外提示用户的话（例如缺 CurseForge Key）。</summary>
    public string? Notice { get; init; }
}

/// <summary>详情页的工程信息。</summary>
public sealed class ContentProject
{
    public ContentSource Source { get; init; }

    public string Id { get; init; } = string.Empty;

    public string Slug { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    /// <summary>Markdown（Modrinth 的 body）或纯文本（CurseForge 的 summary）。</summary>
    public string Description { get; init; } = string.Empty;

    public string IconUrl { get; init; } = string.Empty;

    public long Downloads { get; init; }

    public string Author { get; init; } = string.Empty;

    public string WebsiteUrl { get; init; } = string.Empty;

    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    /// <summary>客户端支持情况：required / optional / unsupported。</summary>
    public string ClientSide { get; init; } = string.Empty;

    /// <summary>服务端支持情况：required / optional / unsupported。</summary>
    public string ServerSide { get; init; } = string.Empty;

    public string Updated { get; init; } = string.Empty;
}

/// <summary>一个可安装的文件版本。</summary>
public sealed class ContentVersion
{
    public ContentSource Source { get; init; }

    public string ProjectId { get; init; } = string.Empty;

    public string VersionId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string VersionNumber { get; init; } = string.Empty;

    public string DatePublished { get; init; } = string.Empty;

    public IReadOnlyList<string> GameVersions { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Loaders { get; init; } = Array.Empty<string>();

    public string DownloadUrl { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public long FileSize { get; init; }

    public string? Sha1 { get; init; }

    public string? Sha512 { get; init; }

    public bool Primary { get; init; } = true;

    public IReadOnlyList<ContentDependency> Dependencies { get; init; } = Array.Empty<ContentDependency>();

    public string GameVersionText =>
        GameVersions.Count == 0
            ? "—"
            : string.Join(", ", GameVersions.Take(3)) + (GameVersions.Count > 3 ? "…" : string.Empty);

    public string LoaderText => Loaders.Count == 0 ? "—" : string.Join(", ", Loaders);

    public string DateText => DatePublished.Length >= 10 ? DatePublished[..10] : DatePublished;
}

public sealed record ContentDependency(string ProjectId, string VersionId, string Name);

/// <summary>两个来源共用的接口，页面只认这一个。</summary>
public interface IContentSource
{
    ContentSource Source { get; }

    /// <summary>CurseForge 没有 API Key 时是 false。</summary>
    bool Available { get; }

    /// <summary>不可用时给用户看的原因。</summary>
    string? UnavailableReason { get; }

    Task<ContentSearchResult> SearchAsync(ContentQuery query, CancellationToken ct = default);

    Task<ContentProject> GetProjectAsync(ContentHit hit, CancellationToken ct = default);

    Task<List<ContentVersion>> GetVersionsAsync(ContentHit hit, ContentQuery query, CancellationToken ct = default);
}

/// <summary>JSON 取值小工具（json 里的数字可能是 int / long / double，统一成 double 再转）。</summary>
internal static class JsonRead
{
    public static string Str(JsonNode? node, string key)
    {
        if (node is not JsonObject obj) return string.Empty;
        return Text(obj[key]);
    }

    public static string Text(JsonNode? node)
    {
        if (node is not JsonValue value) return string.Empty;
        if (value.TryGetValue<string>(out var text)) return text ?? string.Empty;
        return string.Empty;
    }

    /// <summary>项目 id / 文件 id：CurseForge 的 manifest 里是数字，Modrinth 里是字符串，两种都认。</summary>
    public static string Id(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue value) return string.Empty;
        if (value.TryGetValue<string>(out var text)) return text ?? string.Empty;
        if (value.TryGetValue<long>(out var asLong)) return asLong.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value.TryGetValue<double>(out var asDouble))
        {
            return ((long)asDouble).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    public static long Num(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var asLong)) return asLong;
        if (value.TryGetValue<int>(out var asInt)) return asInt;
        if (value.TryGetValue<double>(out var asDouble)) return (long)asDouble;
        return 0;
    }

    public static bool Flag(JsonNode? node, string key, bool fallback = false)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue value) return fallback;
        return value.TryGetValue<bool>(out var flag) ? flag : fallback;
    }

    public static JsonArray? Arr(JsonNode? node, string key) =>
        node is JsonObject obj ? obj[key] as JsonArray : null;

    public static JsonObject? Obj(JsonNode? node, string key) =>
        node is JsonObject obj ? obj[key] as JsonObject : null;

    public static List<string> StrList(JsonNode? node, string key)
    {
        var list = new List<string>();
        if (Arr(node, key) is not { } array) return list;
        foreach (var item in array)
        {
            var text = Text(item);
            if (text.Length > 0) list.Add(text);
        }
        return list;
    }
}

/// <summary>描述文本处理（Markdown / HTML → 纯文本）与数字展示。</summary>
public static class ContentText
{
    private static readonly Regex CodeFence = new("```[\\s\\S]*?```", RegexOptions.Compiled);
    private static readonly Regex Image = new(@"!\[[^\]]*\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Bold = new(@"[*_]{1,3}([^*_]+)[*_]{1,3}", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"(?m)^\s{0,3}#{1,6}\s*", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"(?m)^\s{0,3}[-*+]\s+", RegexOptions.Compiled);
    private static readonly Regex Blank = new(@"\n{3,}", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"[ \t]{2,}", RegexOptions.Compiled);

    /// <summary>Markdown 粗略转纯文本：去掉代码块 / 图片 / 链接语法 / 粗体 / 标题井号，保留段落。</summary>
    public static string FromMarkdown(string? markdown)
    {
        var text = markdown ?? string.Empty;
        if (text.Length == 0) return string.Empty;

        text = CodeFence.Replace(text, string.Empty);
        text = Image.Replace(text, string.Empty);
        text = Link.Replace(text, "$1");
        text = Tag.Replace(text, string.Empty);
        text = Heading.Replace(text, string.Empty);
        text = Bullet.Replace(text, "· ");
        text = Bold.Replace(text, "$1");
        text = text.Replace("\r\n", "\n").Replace('`', ' ');
        text = Blank.Replace(text, "\n\n");
        text = Spaces.Replace(text, " ");
        return text.Trim();
    }

    /// <summary>HTML 转纯文本（CurseForge 的描述接口返回的是 HTML 片段）。</summary>
    public static string FromHtml(string? html)
    {
        var text = html ?? string.Empty;
        if (text.Length == 0) return string.Empty;

        text = Regex.Replace(text, "(?i)<br\\s*/?>", "\n", RegexOptions.Compiled);
        text = Regex.Replace(text, "(?i)</p>", "\n", RegexOptions.Compiled);
        text = Tag.Replace(text, string.Empty);
        text = text
            .Replace("&nbsp;", " ")
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Replace("&#39;", "'");
        text = text.Replace("\r\n", "\n");
        text = Blank.Replace(text, "\n\n");
        return text.Trim();
    }

    /// <summary>下载量展示：1234 → 1,234；1234567 → 1.2M。</summary>
    public static string Count(long value)
    {
        if (value >= 100_000_000) return (value / 100_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "亿";
        if (value >= 10_000) return (value / 10_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "万";
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    /// <summary>文件名 slug 化：空格 → '-'，去掉 Windows 非法字符与控制字符，连续 '-' 合并。</summary>
    public static string Slug(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return "unnamed";

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || char.IsControl(ch))
            {
                builder.Append('-');
            }
            else if (char.IsWhiteSpace(ch))
            {
                builder.Append('-');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var slug = Regex.Replace(builder.ToString(), "-{2,}", "-").Trim('-', '.', ' ');
        if (slug.Length == 0) slug = "unnamed";
        return slug.Length > 80 ? slug[..80].Trim('-', '.', ' ') : slug;
    }

    /// <summary>网络异常 → 中文原因（网络 / 校验 / 磁盘）。</summary>
    public static string ErrorReason(Exception error)
    {
        var text = error.Message;
        if (error is IOException io && io.InnerException is not null) text = io.InnerException.Message;
        if (text.Contains("校验失败", StringComparison.Ordinal)) return "文件校验失败，请重试或换下载源（" + text + "）";
        if (error is UnauthorizedAccessException) return "磁盘拒绝写入（" + text + "）";
        if (error is System.Net.Http.HttpRequestException || error is System.Net.Sockets.SocketException)
        {
            return "网络请求失败（" + text + "）";
        }
        if (error is OperationCanceledException) return "已取消";
        if (error is System.Text.Json.JsonException) return "接口返回的数据无法解析（" + text + "）";
        return text;
    }
}
