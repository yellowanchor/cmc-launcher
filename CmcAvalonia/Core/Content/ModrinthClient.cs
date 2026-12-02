using System;
using System.Collections.Generic;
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
            Updated = JsonRead.Str(root, "updated"),
        };
    }

    public async Task<List<ContentVersion>> GetVersionsAsync(ContentHit hit, ContentQuery query, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/project/{Uri.EscapeDataString(hit.Id)}/version?limit=50";
        if (!string.IsNullOrEmpty(query.McVersion))
        {
            url += "&game_versions=" + Uri.EscapeDataString($"[\"{query.McVersion}\"]");
        }

        if (!string.IsNullOrEmpty(query.Loader))
        {
            url += "&loaders=" + Uri.EscapeDataString($"[\"{query.Loader}\"]");
        }

        var root = await GetJsonAsync(url, ct);
        var list = new List<ContentVersion>();
        if (root is not JsonArray versions) return list;

        foreach (var item in versions)
        {
            if (item is not JsonObject) continue;

            var versionId = JsonRead.Str(item, "id");
            if (versionId.Length == 0) continue;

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
                    var projectId = JsonRead.Str(dep, "project_id");
                    if (projectId.Length == 0) continue;
                    if (!string.Equals(JsonRead.Str(dep, "dependency_type"), "required", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    dependencies.Add(new ContentDependency(
                        projectId,
                        JsonRead.Str(dep, "version_id"),
                        string.Empty));
                }
            }

            list.Add(new ContentVersion
            {
                Source = ContentSource.Modrinth,
                ProjectId = hit.Id,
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
            });
        }

        return list;
    }

    /// <summary>Modrinth 的搜索接口没有高亮字段，简介直接用 <c>description</c>。</summary>
    private static string QueryHighlight(JsonNode? item)
    {
        var text = JsonRead.Str(item, "description");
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
