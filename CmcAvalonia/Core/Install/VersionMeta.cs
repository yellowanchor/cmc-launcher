using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;

namespace CmcAvalonia.Core.Install;

/// <summary>version_manifest_v2.json 里的一条版本记录。</summary>
public sealed record VersionEntry(string Id, string Type, string Url, string Sha1, string ReleaseTime)
{
    public DateTime ReleaseAt => DateTime.TryParse(ReleaseTime, out var value) ? value : DateTime.MinValue;

    /// <summary>中文类型名（正式版 / 快照 / 远古版本 / 其它）。</summary>
    public string TypeLabel => Type switch
    {
        "release" => "正式版",
        "snapshot" => "快照",
        "old_beta" => "远古 Beta",
        "old_alpha" => "远古 Alpha",
        _ => Type,
    };
}

public sealed class VersionManifest
{
    public string LatestRelease { get; init; } = string.Empty;
    public string LatestSnapshot { get; init; } = string.Empty;
    public IReadOnlyList<VersionEntry> Versions { get; init; } = Array.Empty<VersionEntry>();
    public DateTime FetchedAt { get; init; } = DateTime.Now;

    public VersionEntry? Find(string id) =>
        Versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>一个要落到 libraries/ 下的文件。</summary>
public sealed record LibraryRef(string RelativePath, string[] Urls, string? Sha1, long Size, string Label);

/// <summary>
/// 版本 JSON 的读取 / 合并 / 库文件解析（对应旧版 <c>core/version.ts</c> + <c>core/maven.ts</c>）。
/// </summary>
public static class VersionMeta
{
    private static readonly TimeSpan ManifestTtl = TimeSpan.FromMinutes(5);

    public static string JsonPath(CmcPaths paths, string id) =>
        Path.Combine(paths.VersionsDir, id, id + ".json");

    public static string ManifestPath(CmcPaths paths) =>
        Path.Combine(paths.VersionsDir, "version_manifest_v2.json");

    /// <summary>读版本列表：磁盘缓存 5 分钟内直接用，否则重新下载并写回缓存。</summary>
    public static async Task<VersionManifest> LoadManifestAsync(
        Downloader downloader,
        CmcPaths paths,
        bool force = false,
        CancellationToken ct = default)
    {
        var file = ManifestPath(paths);
        if (!force && File.Exists(file))
        {
            var age = DateTime.Now - File.GetLastWriteTime(file);
            if (age < ManifestTtl && ParseManifest(Fs.TryReadJson(file)) is { Versions.Count: > 0 } cached)
            {
                return cached;
            }
        }

        var json = await downloader.GetJsonAsync(DownloadUrls.VersionManifest, ct).ConfigureAwait(false);
        var manifest = ParseManifest(json) ?? throw new IOException("version_manifest_v2.json 解析失败（latest 字段缺失）");

        try
        {
            Fs.WriteJson(file, json);
        }
        catch
        {
            // 缓存写不进去不影响本次安装
        }

        return manifest;
    }

    private static VersionManifest? ParseManifest(JsonNode? node)
    {
        if (node is not JsonObject root) return null;
        if (root["latest"] is not JsonObject latest || root["versions"] is not JsonArray versions) return null;

        var list = new List<VersionEntry>(versions.Count);
        foreach (var item in versions)
        {
            if (item is not JsonObject entry) continue;
            var id = RuleMatcher.ReadString(entry["id"]);
            if (id.Length == 0) continue;
            list.Add(new VersionEntry(
                id,
                RuleMatcher.ReadString(entry["type"]),
                RuleMatcher.ReadString(entry["url"]),
                RuleMatcher.ReadString(entry["sha1"]),
                RuleMatcher.ReadString(entry["releaseTime"])));
        }

        return new VersionManifest
        {
            LatestRelease = RuleMatcher.ReadString(latest["release"]),
            LatestSnapshot = RuleMatcher.ReadString(latest["snapshot"]),
            Versions = list,
            FetchedAt = DateTime.Now,
        };
    }

    /// <summary>本地 versions/&lt;id&gt;/&lt;id&gt;.json（不存在返回 null）。</summary>
    public static JsonNode? ReadLocal(CmcPaths paths, string id) => Fs.TryReadJson(JsonPath(paths, id));

    /// <summary>本地优先；没有就从 manifest 里找到 URL 下载并写回本地。</summary>
    public static async Task<JsonNode> GetJsonAsync(
        Downloader downloader,
        CmcPaths paths,
        string id,
        VersionManifest manifest,
        CancellationToken ct = default)
    {
        if (ReadLocal(paths, id) is JsonNode local) return local;

        var entry = manifest.Find(id) ?? throw new IOException($"版本列表里没有 {id}");
        if (string.IsNullOrEmpty(entry.Url)) throw new IOException($"版本 {id} 的 json 地址为空");

        var json = await downloader.GetJsonAsync(entry.Url, ct).ConfigureAwait(false);
        try
        {
            Fs.WriteJson(JsonPath(paths, id), json);
        }
        catch (Exception error)
        {
            throw new IOException($"写入 versions/{id}/{id}.json 失败：{error.Message}", error);
        }
        return json;
    }

    /// <summary>按 inheritsFrom 逐层合并（最多 8 层），返回可直接用来安装的完整 json。</summary>
    public static async Task<JsonNode> ResolveAsync(
        Downloader downloader,
        CmcPaths paths,
        string id,
        VersionManifest manifest,
        CancellationToken ct = default)
    {
        var merged = await GetJsonAsync(downloader, paths, id, manifest, ct).ConfigureAwait(false);

        for (var depth = 0; depth < 8; depth++)
        {
            var parentId = RuleMatcher.ReadString(merged["inheritsFrom"]);
            if (parentId.Length == 0) break;

            var parent = await GetJsonAsync(downloader, paths, parentId, manifest, ct).ConfigureAwait(false);
            merged = Merge(merged, parent);
        }

        return merged;
    }

    /// <summary>
    /// 子版本覆盖父版本：标量覆盖、libraries 子在前父在后按坐标去重、
    /// arguments 父在前子在后拼接、downloads 逐键合并。
    /// </summary>
    public static JsonNode Merge(JsonNode child, JsonNode parent)
    {
        if (child is not JsonObject childObject || parent is not JsonObject parentObject) return child;

        var result = (JsonObject)parentObject.DeepClone();

        foreach (var pair in childObject)
        {
            switch (pair.Key)
            {
                case "libraries":
                    var libraries = new JsonArray();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var source in new[] { childObject, parentObject })
                    {
                        if (source["libraries"] is not JsonArray array) continue;
                        foreach (var item in array)
                        {
                            var key = item is JsonObject library ? RuleMatcher.ReadString(library["name"]) : string.Empty;
                            if (key.Length > 0 && !seen.Add(key)) continue;
                            libraries.Add(item?.DeepClone());
                        }
                    }
                    result["libraries"] = libraries;
                    break;

                case "arguments":
                    var arguments = new JsonObject();
                    foreach (var group in new[] { "game", "jvm" })
                    {
                        var array = new JsonArray();
                        foreach (var source in new[] { parentObject, childObject })
                        {
                            if (source["arguments"] is JsonObject args && args[group] is JsonArray items)
                            {
                                foreach (var item in items) array.Add(item?.DeepClone());
                            }
                        }
                        arguments[group] = array;
                    }
                    result["arguments"] = arguments;
                    break;

                case "downloads":
                    var downloads = parentObject["downloads"] is JsonObject parentDownloads
                        ? (JsonObject)parentDownloads.DeepClone()
                        : new JsonObject();
                    if (childObject["downloads"] is JsonObject childDownloads)
                    {
                        foreach (var pair2 in childDownloads) downloads[pair2.Key] = pair2.Value?.DeepClone();
                    }
                    result["downloads"] = downloads;
                    break;

                case "inheritsFrom":
                    result.Remove("inheritsFrom");
                    break;

                default:
                    result[pair.Key] = pair.Value?.DeepClone();
                    break;
            }
        }

        result.Remove("inheritsFrom");
        return result;
    }

    /// <summary>客户端 jar 的下载信息（合并后的 json 里 downloads.client）。</summary>
    public static (string? Url, string? Sha1, long Size)? ClientJar(JsonNode merged)
    {
        if (merged["downloads"] is not JsonObject downloads) return null;
        if (downloads["client"] is not JsonObject client) return null;

        var url = RuleMatcher.ReadString(client["url"]);
        if (url.Length == 0) return null;

        var size = client["size"] is JsonValue value && value.TryGetValue<long>(out var parsed) ? parsed : 0;
        return (url, RuleMatcher.ReadString(client["sha1"]), size);
    }

    /// <summary>logging.client.file（1.7 之前的版本没有）。</summary>
    public static (string Id, string? Url, string? Sha1, long Size)? LoggingConfig(JsonNode merged)
    {
        if (merged["logging"] is not JsonObject logging) return null;
        if (logging["client"] is not JsonObject client) return null;
        if (client["file"] is not JsonObject file) return null;

        var id = RuleMatcher.ReadString(file["id"]);
        var url = RuleMatcher.ReadString(file["url"]);
        if (id.Length == 0 || url.Length == 0) return null;

        var size = file["size"] is JsonValue value && value.TryGetValue<long>(out var parsed) ? parsed : 0;
        return (id, url, RuleMatcher.ReadString(file["sha1"]), size);
    }

    /// <summary>assetIndex 信息（1.6 以前只有 assets 字段，没有 url）。</summary>
    public static (string Id, string? Url, string? Sha1, long Size)? AssetIndex(JsonNode merged)
    {
        var id = merged["assetIndex"] is JsonObject index
            ? RuleMatcher.ReadString(index["id"])
            : RuleMatcher.ReadString(merged["assets"]);

        if (id.Length == 0) return null;
        if (merged["assetIndex"] is not JsonObject indexObject) return (id, null, null, 0);

        var url = RuleMatcher.ReadString(indexObject["url"]);
        var size = indexObject["size"] is JsonValue value && value.TryGetValue<long>(out var parsed) ? parsed : 0;
        return (id, url.Length == 0 ? null : url, RuleMatcher.ReadString(indexObject["sha1"]), size);
    }

    /// <summary>
    /// 按当前平台把 libraries 解析成待下载文件（只保留规则允许 + 架构兼容的）。
    /// natives 的 classifier jar 也在里面——启动链要从这些 jar 里解压 dll/so。
    /// </summary>
    public static List<LibraryRef> ResolveLibraries(JsonNode merged)
    {
        var result = new List<LibraryRef>();
        if (merged["libraries"] is not JsonArray libraries) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in libraries)
        {
            if (node is not JsonObject library) continue;
            if (!RuleMatcher.Allowed(library["rules"] as JsonArray)) continue;

            var name = MavenName.TryParse(RuleMatcher.ReadString(library["name"]));
            if (name is null) continue;

            var downloads = library["downloads"] as JsonObject;

            if (library["natives"] is JsonObject natives)
            {
                var template = RuleMatcher.ReadString(natives[RuleContext.OsName]);
                if (template.Length == 0) continue;

                var classifier = template.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32", StringComparison.Ordinal);
                if (!NativeFilter.Compatible(classifier)) continue;

                if (downloads?["classifiers"] is JsonObject classifiers && classifiers[classifier] is JsonObject native)
                {
                    var path = RuleMatcher.ReadString(native["path"]);
                    if (path.Length == 0) path = new MavenName(name.Group, name.Artifact, name.Version, classifier, "jar").RelativePath;
                    if (!seen.Add(path)) continue;
                    result.Add(new LibraryRef(
                        path,
                        UrlsOf(RuleMatcher.ReadString(native["url"]), path),
                        NullIfEmpty(RuleMatcher.ReadString(native["sha1"])),
                        SizeOf(native),
                        name.Artifact + " (native)"));
                    continue;
                }

                // 老版本没有 downloads.classifiers，退回按 maven 坐标拼
                var legacy = new MavenName(name.Group, name.Artifact, name.Version, classifier, "jar");
                if (!seen.Add(legacy.RelativePath)) continue;
                result.Add(new LibraryRef(legacy.RelativePath, UrlsOf(null, legacy.RelativePath), null, 0, name.Artifact + " (native)"));
                continue;
            }

            if (!string.IsNullOrEmpty(name.Classifier) && !NativeFilter.Compatible(name.Classifier)) continue;

            if (downloads?["artifact"] is JsonObject artifact)
            {
                var path = RuleMatcher.ReadString(artifact["path"]);
                if (path.Length == 0) path = name.RelativePath;
                if (!seen.Add(path)) continue;
                result.Add(new LibraryRef(
                    path,
                    UrlsOf(RuleMatcher.ReadString(artifact["url"]), path),
                    NullIfEmpty(RuleMatcher.ReadString(artifact["sha1"])),
                    SizeOf(artifact),
                    name.Artifact));
                continue;
            }

            if (!seen.Add(name.RelativePath)) continue;
            var baseUrl = RuleMatcher.ReadString(library["url"]);
            result.Add(new LibraryRef(
                name.RelativePath,
                UrlsOf(baseUrl.Length == 0 ? null : baseUrl + "/" + name.RelativePath, name.RelativePath),
                null,
                0,
                name.Artifact));
        }

        return result;
    }

    private static long SizeOf(JsonObject node) =>
        node["size"] is JsonValue value && value.TryGetValue<long>(out var size) ? size : 0;

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    /// <summary>库文件 URL：downloads 里给了就用它，否则按 libraries.minecraft.net 拼。</summary>
    private static string[] UrlsOf(string? url, string relativePath)
    {
        var target = string.IsNullOrEmpty(url) ? DownloadUrls.LibraryBase + "/" + relativePath : url;
        // 具体文件不做镜像改写：Downloader 会在需要时按设置改写域名前缀
        return new[] { target };
    }
}
