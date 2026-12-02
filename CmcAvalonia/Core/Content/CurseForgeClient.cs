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
/// CurseForge v1 API（需要 API Key，请求头 <c>x-api-key</c>）。
/// 没有 Key 时 <see cref="Available"/> 为 false，界面只显示 Modrinth 并在来源下拉里置灰。
/// </summary>
public sealed class CurseForgeClient : IContentSource
{
    public const string BaseUrl = "https://api.curseforge.com/v1";

    private const int GameIdMinecraft = 432;

    private static readonly HashSet<string> LoaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "forge", "fabric", "neoforge", "quilt", "rift", "liteloader",
    };

    private readonly HttpClient _http;
    private readonly string _apiKey;

    public CurseForgeClient(string? apiKey)
    {
        _apiKey = (apiKey ?? string.Empty).Trim();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
    }

    public ContentSource Source => ContentSource.CurseForge;

    public bool Available => _apiKey.Length > 0;

    public string? UnavailableReason =>
        Available ? null : "需要 API Key（设置 → 社区资源）";

    // ---------------------------------------------------------------- 搜索

    public async Task<ContentSearchResult> SearchAsync(ContentQuery query, CancellationToken ct = default)
    {
        if (!Available)
        {
            return new ContentSearchResult
            {
                Notice = "没有配置 CurseForge API Key，只显示 Modrinth 的结果。",
                Offset = query.Offset,
                Limit = query.Limit,
            };
        }

        var spec = ContentKindSpec.Get(query.Kind);
        var url = $"{BaseUrl}/mods/search?gameId={GameIdMinecraft}&classId={spec.CurseClassId}"
                  + $"&index={query.Offset}&pageSize={query.Limit}"
                  + $"&searchFilter={Uri.EscapeDataString(query.Text ?? string.Empty)}"
                  + "&sortOrder=desc";

        if (!string.IsNullOrEmpty(query.McVersion))
        {
            url += "&gameVersion=" + Uri.EscapeDataString(query.McVersion);
        }

        if (!string.IsNullOrEmpty(query.Loader) && LoaderType(query.Loader) is { } loaderType)
        {
            url += "&modLoaderType=" + loaderType;
        }

        if (SortField(query.Sort) is { } sortField)
        {
            url += "&sortField=" + sortField;
        }

        var root = await GetJsonAsync(url, ct);
        var hits = new List<ContentHit>();
        if (root["data"] is JsonArray data)
        {
            foreach (var item in data)
            {
                var id = JsonRead.Str(item, "id");
                if (id.Length == 0) continue;

                var authors = new List<string>();
                if (item["authors"] is JsonArray authorArray)
                {
                    foreach (var author in authorArray)
                    {
                        var name = JsonRead.Str(author, "name");
                        if (name.Length > 0) authors.Add(name);
                    }
                }

                hits.Add(new ContentHit
                {
                    Source = ContentSource.CurseForge,
                    Id = id,
                    Slug = JsonRead.Str(item, "slug"),
                    Title = JsonRead.Str(item, "name"),
                    Description = JsonRead.Str(item, "summary"),
                    IconUrl = JsonRead.Str(item?["logo"], "thumbnailUrl"),
                    Downloads = JsonRead.Num(item, "downloadCount"),
                    Follows = JsonRead.Num(item, "thumbsUpCount"),
                    Author = string.Join(", ", authors),
                    Kind = query.Kind,
                });
            }
        }

        var total = (int)JsonRead.Num(root["pagination"], "totalCount");
        if (total == 0) total = hits.Count;

        return new ContentSearchResult
        {
            Hits = hits,
            Total = total,
            Offset = query.Offset,
            Limit = query.Limit,
        };
    }

    // ---------------------------------------------------------------- 详情

    public async Task<ContentProject> GetProjectAsync(ContentHit hit, CancellationToken ct = default)
    {
        if (!Available) throw new InvalidOperationException(UnavailableReason);

        var root = await GetJsonAsync($"{BaseUrl}/mods/{Uri.EscapeDataString(hit.Id)}", ct);
        var data = root["data"] ?? root;

        var description = await GetTextAsync($"{BaseUrl}/mods/{Uri.EscapeDataString(hit.Id)}/description", ct);
        if (string.IsNullOrWhiteSpace(description)) description = JsonRead.Str(data, "summary");

        var categories = new List<string>();
        if (data["categories"] is JsonArray categoryArray)
        {
            foreach (var category in categoryArray)
            {
                var name = JsonRead.Str(category, "name");
                if (name.Length > 0) categories.Add(name);
            }
        }

        var authors = new List<string>();
        if (data["authors"] is JsonArray authorArray)
        {
            foreach (var author in authorArray)
            {
                var name = JsonRead.Str(author, "name");
                if (name.Length > 0) authors.Add(name);
            }
        }

        return new ContentProject
        {
            Source = ContentSource.CurseForge,
            Id = hit.Id,
            Slug = JsonRead.Str(data, "slug"),
            Title = JsonRead.Str(data, "name"),
            Description = ContentText.FromHtml(description),
            IconUrl = JsonRead.Str(data["logo"], "thumbnailUrl"),
            Downloads = JsonRead.Num(data, "downloadCount"),
            Author = authors.Count > 0 ? string.Join(", ", authors) : hit.Author,
            WebsiteUrl = JsonRead.Str(data["links"], "websiteUrl"),
            Categories = categories,
            Updated = JsonRead.Str(data, "dateModified"),
        };
    }

    // ---------------------------------------------------------------- 版本

    public async Task<List<ContentVersion>> GetVersionsAsync(ContentHit hit, ContentQuery query, CancellationToken ct = default)
    {
        if (!Available) return new List<ContentVersion>();

        var url = $"{BaseUrl}/mods/{Uri.EscapeDataString(hit.Id)}/files?pageSize=50&index=0";
        if (!string.IsNullOrEmpty(query.McVersion))
        {
            url += "&gameVersion=" + Uri.EscapeDataString(query.McVersion);
        }

        if (!string.IsNullOrEmpty(query.Loader) && LoaderType(query.Loader) is { } loaderType)
        {
            url += "&modLoaderType=" + loaderType;
        }

        var root = await GetJsonAsync(url, ct);
        var list = new List<ContentVersion>();
        if (root["data"] is not JsonArray files) return list;

        foreach (var item in files)
        {
            var version = ParseFile(hit.Id, item);
            if (version is not null) list.Add(version);
        }

        return list;
    }

    /// <summary>按 CurseForge 整合包里 manifest.json 的 projectID/fileID 取单个文件信息。</summary>
    public async Task<ContentVersion?> GetFileAsync(string modId, string fileId, CancellationToken ct = default)
    {
        if (!Available) return null;

        var root = await GetJsonAsync(
            $"{BaseUrl}/mods/{Uri.EscapeDataString(modId)}/files/{Uri.EscapeDataString(fileId)}", ct);
        return ParseFile(modId, root["data"] ?? root);
    }

    /// <summary>
    /// CurseForge 对部分作者关闭了第三方下载（downloadUrl 为 null），
    /// 此时要再请求一次 download-url 接口换临时地址。
    /// </summary>
    public async Task<string> ResolveDownloadUrlAsync(string modId, string fileId, string? knownUrl, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(knownUrl)) return knownUrl!;
        if (!Available) return string.Empty;

        var root = await GetJsonAsync(
            $"{BaseUrl}/mods/{Uri.EscapeDataString(modId)}/files/{Uri.EscapeDataString(fileId)}/download-url", ct);
        var node = root["data"];
        var text = node is JsonValue value && value.TryGetValue<string>(out var url) ? url : string.Empty;
        return text ?? string.Empty;
    }

    // ---------------------------------------------------------------- 解析

    private static ContentVersion? ParseFile(string projectId, JsonNode? item)
    {
        if (item is not JsonObject) return null;

        var fileId = JsonRead.Str(item, "id");
        if (fileId.Length == 0) return null;

        var gameVersions = new List<string>();
        var loaders = new List<string>();
        foreach (var raw in JsonRead.StrList(item, "gameVersions"))
        {
            if (LoaderNames.Contains(raw)) loaders.Add(raw.ToLowerInvariant());
            else gameVersions.Add(raw);
        }

        var sha1 = string.Empty;
        if (item["hashes"] is JsonArray hashes)
        {
            foreach (var hash in hashes)
            {
                if (string.Equals(JsonRead.Str(hash, "algo"), "sha1", StringComparison.OrdinalIgnoreCase))
                {
                    sha1 = JsonRead.Str(hash, "value");
                }
            }
        }

        var dependencies = new List<ContentDependency>();
        if (item["dependencies"] is JsonArray deps)
        {
            foreach (var dep in deps)
            {
                var modId = JsonRead.Str(dep, "modId");
                if (modId.Length == 0 || modId == "0") continue;
                // relationType 3 = RequiredDependency
                if (JsonRead.Num(dep, "relationType") != 3) continue;
                dependencies.Add(new ContentDependency(modId, string.Empty, string.Empty));
            }
        }

        return new ContentVersion
        {
            Source = ContentSource.CurseForge,
            ProjectId = projectId,
            VersionId = fileId,
            Name = JsonRead.Str(item, "displayName"),
            VersionNumber = JsonRead.Str(item, "displayName"),
            DatePublished = JsonRead.Str(item, "fileDate"),
            GameVersions = gameVersions,
            Loaders = loaders,
            DownloadUrl = JsonRead.Str(item, "downloadUrl"),
            FileName = JsonRead.Str(item, "fileName"),
            FileSize = JsonRead.Num(item, "fileLength"),
            Sha1 = sha1.Length == 0 ? null : sha1,
            Primary = true,
            Dependencies = dependencies,
        };
    }

    private static int? LoaderType(string loader) => loader.ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => null,
    };

    private static int? SortField(ContentSort sort) => sort switch
    {
        ContentSort.Downloads => 6,   // TotalDownloads
        ContentSort.Newest => 3,      // LastUpdated
        ContentSort.Follows => 2,     // Popularity
        _ => 2,
    };

    // ---------------------------------------------------------------- HTTP

    private async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct)
    {
        var text = await GetTextAsync(url, ct);
        var node = JsonNode.Parse(text);
        return node ?? throw new System.Text.Json.JsonException("CurseForge 返回了空数据");
    }

    private async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            throw new HttpRequestException("CurseForge 拒绝访问：API Key 无效或已过期（设置 → 社区资源）");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"CurseForge 接口返回 HTTP {(int)response.StatusCode}（{url}）");
        }

        return text;
    }

    public void Dispose() => _http.Dispose();
}
