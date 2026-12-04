using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Content;

/// <summary>
/// Modrinth v2 API。
/// 注意：这里自带 HttpClient，<b>不要</b>复用 <see cref="Net.Downloader"/> 的 GetJsonAsync——
/// 那个会先试 bmclapi 等国内镜像改 URL，对 api.modrinth.com 不适用。
/// </summary>
public sealed class ModrinthClient : IContentSource
{
    public const string BaseUrl = "https://api.modrinth.com/v2";

    private static readonly HttpClient Http = CreateHttp();

    public ContentSource Source => ContentSource.Modrinth;

    public bool Available => true;

    public string? UnavailableReason => null;

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "cmc-avalonia/0.2 (Minecraft launcher)");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return client;
    }

    public async Task<ContentSearchResult> SearchAsync(ContentQuery query, CancellationToken ct = default)
    {
        var spec = ContentKindSpec.Get(query.Kind);

        var facets = new JsonArray
        {
            new JsonArray($"project_type:{spec.ModrinthProjectType}"),
        };
        if (!string.IsNullOrEmpty(query.Loader))
        {
            facets.Add(new JsonArray($"categories:{query.Loader}"));
        }

        foreach (var category in query.Categories)
        {
            if (string.IsNullOrWhiteSpace(category)) continue;
            facets.Add(new JsonArray($"categories:{category.Trim()}"));
        }

        // 客户端整合包只该装客户端能跑的 Mod。Modrinth 的 facets 外层数组是 AND、内层是 OR，
        // 所以一个内层数组 = client_side:required 或 optional 都接受，unsupported 被排除。
        if (query.Kind == ContentKind.Mod)
        {
            facets.Add(new JsonArray("client_side:required", "client_side:optional"));
        }

        if (!string.IsNullOrEmpty(query.McVersion))
        {
            facets.Add(new JsonArray($"versions:{query.McVersion}"));
        }

        var url = $"{BaseUrl}/search?query={Uri.EscapeDataString(query.Text ?? string.Empty)}"
                  + $"&limit={query.Limit}&offset={query.Offset}"
                  + $"&index={IndexOf(query.Sort)}"
                  + $"&facets={Uri.EscapeDataString(facets.ToJsonString())}";

        var root = await GetJsonAsync(url, ct);

        var hits = new List<ContentHit>();
        if (root["hits"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var id = JsonRead.Str(item, "project_id");
                if (id.Length == 0) continue;

                hits.Add(new ContentHit
                {
                    Source = ContentSource.Modrinth,
                    Id = id,
                    Slug = JsonRead.Str(item, "slug"),
                    Title = JsonRead.Str(item, "title"),
                    Description = QueryHighlight(item),
                    IconUrl = JsonRead.Str(item, "icon_url"),
                    Downloads = JsonRead.Num(item, "downloads"),
                    Follows = JsonRead.Num(item, "follows"),
                    Author = JsonRead.Str(item, "author"),
                    Kind = query.Kind,
                });
            }
        }

        return new ContentSearchResult
        {
            Hits = hits,
            Total = (int)JsonRead.Num(root, "total_hits"),
            Offset = query.Offset,
            Limit = query.Limit,
        };
    }

    public async Task<ContentProject> GetProjectAsync(ContentHit hit, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"{BaseUrl}/project/{Uri.EscapeDataString(hit.Id)}", ct);

        var description = JsonRead.Str(root, "body");
        if (description.Length == 0) description = JsonRead.Str(root, "description");
        // body 是 Markdown、description 常夹 HTML，落进计划文件前统一洗成纯文本。
        description = ContentText.FromMarkdown(description);

        var type = JsonRead.Str(root, "project_type");
        if (type.Length == 0) type = ContentKindSpec.Get(hit.Kind).ModrinthProjectType;
        var slug = JsonRead.Str(root, "slug");
        if (slug.Length == 0) slug = hit.Slug;

        return new ContentProject
        {
            Source = ContentSource.Modrinth,
            Id = hit.Id,
            Slug = slug,
            Title = Empty(JsonRead.Str(root, "title"), hit.Title),
            Description = description,
            IconUrl = Empty(JsonRead.Str(root, "icon_url"), hit.IconUrl),
            Downloads = JsonRead.Num(root, "downloads"),
            Author = hit.Author,
            WebsiteUrl = slug.Length == 0 ? string.Empty : $"https://modrinth.com/{type}/{slug}",
            Categories = JsonRead.StrList(root, "categories"),
            ClientSide = JsonRead.Str(root, "client_side"),
            ServerSide = JsonRead.Str(root, "server_side"),
            Updated = JsonRead.Str(root, "updated"),
        };
    }

    public Task<List<ContentVersion>> GetVersionsAsync(ContentHit hit, ContentQuery query, CancellationToken ct = default)
        => GetVersionsByProjectAsync(hit.Id, query, ct);

    /// <summary>
    /// 按 projectId 直接取版本列表。规划器/重放手里只有 projectId，没有搜索结果里的 ContentHit，
    /// 所以单独开一个入口，避免为了取版本去造一个假的 ContentHit。
    /// </summary>
    public async Task<List<ContentVersion>> GetVersionsByProjectAsync(string projectId, ContentQuery query, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/project/{Uri.EscapeDataString(projectId)}/version?limit=50";
        if (!string.IsNullOrEmpty(query.McVersion))
        {
            url += "&game_versions=" + Uri.EscapeDataString($"[\"{query.McVersion}\"]");
        }

        if (!string.IsNullOrEmpty(query.Loader))
        {
            url += "&loaders=" + Uri.EscapeDataString($"[\"{query.Loader}\"]");
        }

        var root = await GetJsonAsync(url, ct);
        return ReadVersions(root, projectId);
    }

    /// <summary>按 versionId 取单个版本：计划文件锁了 versionId，重放时要能回查它是否还在。</summary>
    public async Task<ContentVersion?> GetVersionAsync(string versionId, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"{BaseUrl}/version/{Uri.EscapeDataString(versionId)}", ct);
        return ReadVersion(root, string.Empty);
    }

    /// <summary>批量按 projectId 取项目摘要：依赖库在版本对象里只有 id，没有标题/图标，靠这个接口补全。</summary>
    public async Task<List<ContentHit>> GetHitsAsync(IReadOnlyList<string> projectIds, CancellationToken ct = default)
    {
        var hits = new List<ContentHit>();
        if (projectIds.Count == 0) return hits;

        var ids = new JsonArray();
        foreach (var id in projectIds.Distinct(StringComparer.Ordinal)) ids.Add(id);

        var root = await GetJsonAsync($"{BaseUrl}/projects?ids={Uri.EscapeDataString(ids.ToJsonString())}", ct);
        if (root is not JsonArray projects) return hits;

        foreach (var node in projects)
        {
            if (node is not JsonObject item) continue;
            hits.Add(new ContentHit
            {
                Source = ContentSource.Modrinth,
                Id = JsonRead.Str(item, "id"),
                Slug = JsonRead.Str(item, "slug"),
                Title = JsonRead.Str(item, "title"),
                Description = ContentText.FromMarkdown(JsonRead.Str(item, "description")),
                IconUrl = JsonRead.Str(item, "icon_url"),
                Downloads = JsonRead.Num(item, "downloads"),
                Kind = KindFromProjectType(JsonRead.Str(item, "project_type")),
            });
        }

        return hits;
    }

    private static ContentKind KindFromProjectType(string type)
    {
        foreach (var spec in ContentKindSpec.All)
        {
            if (string.Equals(spec.ModrinthProjectType, type, StringComparison.OrdinalIgnoreCase)) return spec.Kind;
        }

        return ContentKind.Mod;
    }

    private static List<ContentVersion> ReadVersions(JsonNode root, string projectId)
    {
        var list = new List<ContentVersion>();
        if (root is not JsonArray versions) return list;

        foreach (var item in versions)
        {
            var version = ReadVersion(item, projectId);
            if (version is not null) list.Add(version);
        }

        return list;
    }

    private static ContentVersion? ReadVersion(JsonNode? item, string projectId)
    {
        if (item is not JsonObject) return null;

        var versionId = JsonRead.Str(item, "id");
        if (versionId.Length == 0) return null;
        if (projectId.Length == 0) projectId = JsonRead.Str(item, "project_id");

        JsonObject? best = null;
        if (item["files"] is JsonArray files)
        {
            foreach (var file in files)
            {
                if (file is not JsonObject fileObj) continue;
                if (best is null) best = fileObj;
                if (JsonRead.Flag(fileObj, "primary"))
                {
                    best = fileObj;
                    break;
                }
            }
        }

        var hashes = best?["hashes"] as JsonObject;
        var dependencies = new List<ContentDependency>();
        if (item["dependencies"] is JsonArray deps)
        {
            foreach (var dep in deps)
            {
                var dependencyProjectId = JsonRead.Str(dep, "project_id");
                if (dependencyProjectId.Length == 0) continue;
                if (!string.Equals(JsonRead.Str(dep, "dependency_type"), "required", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                dependencies.Add(new ContentDependency(
                    dependencyProjectId,
                    JsonRead.Str(dep, "version_id"),
                    string.Empty));
            }
        }

        return new ContentVersion
        {
            Source = ContentSource.Modrinth,
            ProjectId = projectId,
            VersionId = versionId,
            Name = JsonRead.Str(item, "name"),
            VersionNumber = JsonRead.Str(item, "version_number"),
            DatePublished = JsonRead.Str(item, "date_published"),
            GameVersions = JsonRead.StrList(item, "game_versions"),
            Loaders = JsonRead.StrList(item, "loaders"),
            DownloadUrl = best is null ? string.Empty : JsonRead.Str(best, "url"),
            FileName = best is null ? string.Empty : JsonRead.Str(best, "filename"),
            FileSize = best is null ? 0 : JsonRead.Num(best, "size"),
            Sha1 = hashes is null ? null : JsonRead.Str(hashes, "sha1"),
            Sha512 = hashes is null ? null : JsonRead.Str(hashes, "sha512"),
            Primary = true,
            Dependencies = dependencies,
        };
    }

    /// <summary>Modrinth 的搜索接口没有高亮字段，简介直接用 <c>description</c>。</summary>
    private static string QueryHighlight(JsonNode? item)
    {
        var text = ContentText.FromMarkdown(JsonRead.Str(item, "description"));
        return text.Length == 0 ? string.Empty : text;
    }

    private static string IndexOf(ContentSort sort) => sort switch
    {
        ContentSort.Downloads => "downloads",
        ContentSort.Newest => "newest",
        ContentSort.Follows => "follows",
        _ => "relevance",
    };

    private static string Empty(string value, string fallback) => value.Length == 0 ? fallback : value;

    private static async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Modrinth 接口返回 HTTP {(int)response.StatusCode}（{url}）");
        }

        var node = JsonNode.Parse(text);
        return node ?? throw new System.Text.Json.JsonException("Modrinth 返回了空数据");
    }
}
