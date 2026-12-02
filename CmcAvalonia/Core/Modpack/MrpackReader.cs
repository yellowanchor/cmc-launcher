using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Modpack;

/// <summary>mrpack 的 <c>modrinth.index.json</c> 里的一条 <c>files[]</c>（<c>path</c> 不含 overrides/ 前缀）。</summary>
public sealed class MrpackFile
{
    public string Path { get; init; } = string.Empty;

    public List<string> Downloads { get; init; } = new();

    public string? Sha1 { get; init; }

    public string? Sha512 { get; init; }

    public long Size { get; init; }

    public bool ClientOnly { get; init; }
}

/// <summary><c>modrinth.index.json</c> 的解析结果。</summary>
public sealed class MrpackIndex
{
    public string Name { get; init; } = string.Empty;

    /// <summary>整合包自己的版本号（<b>不是</b> MC 版本）。</summary>
    public string VersionId { get; init; } = string.Empty;

    public string Summary { get; init; } = string.Empty;

    public string McVersion { get; init; } = string.Empty;

    /// <summary>fabric / forge / neoforge / quilt；空 = 没有加载器。</summary>
    public string LoaderType { get; init; } = string.Empty;

    public string LoaderVersion { get; init; } = string.Empty;

    public List<MrpackFile> Files { get; init; } = new();

    public bool HasOverrides { get; init; }
}

/// <summary>
/// 读 <c>.mrpack</c>（Modrinth 整合包格式，本质是 zip）：
/// 根目录 <c>modrinth.index.json</c> + <c>overrides/</c> 覆盖目录。
/// 与导出端 <see cref="ModpackExport"/> 的结构对称。
/// </summary>
public static class MrpackReader
{
    public const string IndexEntry = "modrinth.index.json";

    /// <summary>dependencies 里的键 → 启动器内部加载器 id。</summary>
    private static readonly Dictionary<string, string> DependencyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fabric-loader"] = "fabric",
        ["quilt-loader"] = "quilt",
        ["forge"] = "forge",
        ["neoforge"] = "neoforge",
    };

    /// <summary>这个 zip 是不是 mrpack（根目录有 modrinth.index.json）。</summary>
    public static bool LooksLike(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry(IndexEntry) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static MrpackIndex Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry(IndexEntry)
                    ?? throw new InvalidOperationException("不是 .mrpack：压缩包里没有 modrinth.index.json。");

        JsonNode root;
        using (var stream = entry.Open())
        {
            root = JsonNode.Parse(stream) ?? throw new InvalidOperationException("modrinth.index.json 是空文件。");
        }

        if (root["formatVersion"] is not null && JsonRead.Num(root, "formatVersion") != 1)
        {
            throw new InvalidOperationException($"不支持的 mrpack 格式版本：{JsonRead.Str(root, "formatVersion")}");
        }

        var mcVersion = string.Empty;
        var loaderType = string.Empty;
        var loaderVersion = string.Empty;
        if (root["dependencies"] is JsonObject dependencies)
        {
            foreach (var pair in dependencies)
            {
                var value = JsonRead.Text(pair.Value);
                if (string.Equals(pair.Key, "minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    mcVersion = value;
                    continue;
                }

                if (DependencyKeys.TryGetValue(pair.Key, out var loaderId) && loaderType.Length == 0)
                {
                    loaderType = loaderId;
                    loaderVersion = value;
                }
            }
        }

        var files = new List<MrpackFile>();
        if (root["files"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var relative = JsonRead.Str(item, "path").Replace('\\', '/').TrimStart('/');
                if (relative.Length == 0) continue;

                var downloads = JsonRead.StrList(item, "downloads");
                var hashes = item?["hashes"] as JsonObject;
                var env = item?["env"] as JsonObject;

                files.Add(new MrpackFile
                {
                    Path = relative,
                    Downloads = downloads,
                    Sha1 = hashes is null ? null : EmptyToNull(JsonRead.Str(hashes, "sha1")),
                    Sha512 = hashes is null ? null : EmptyToNull(JsonRead.Str(hashes, "sha512")),
                    Size = JsonRead.Num(item, "fileSize"),
                    ClientOnly = env is not null &&
                                 string.Equals(JsonRead.Str(env, "client"), "required", StringComparison.OrdinalIgnoreCase),
                });
            }
        }

        var hasOverrides = archive.Entries.Any(item =>
            item.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) ||
            item.FullName.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase));

        return new MrpackIndex
        {
            Name = JsonRead.Str(root, "name"),
            VersionId = JsonRead.Str(root, "versionId"),
            Summary = JsonRead.Str(root, "summary"),
            McVersion = mcVersion,
            LoaderType = loaderType,
            LoaderVersion = loaderVersion,
            Files = files,
            HasOverrides = hasOverrides,
        };
    }

    /// <summary>解压 overrides/ 到实例目录，返回解出的文件数。</summary>
    public static int ExtractOverrides(
        string path,
        string targetDir,
        Action<int, int, string>? progress = null,
        CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(path);

        var overrides = archive.Entries
            .Where(item => !string.IsNullOrEmpty(item.Name) &&
                           item.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var clientOverrides = archive.Entries
            .Where(item => !string.IsNullOrEmpty(item.Name) &&
                           item.FullName.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // client-overrides 后解，能覆盖 overrides 里的同名文件（与 Modrinth 规范一致）
        var count = ZipExtract.Extract(archive, overrides, targetDir, "overrides/", progress, ct);
        count += ZipExtract.Extract(archive, clientOverrides, targetDir, "client-overrides/", progress, ct);
        return count;
    }

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
}
