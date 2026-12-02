using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Modpack;

/// <summary>CurseForge 导出包 <c>manifest.json</c> 的 <c>files[]</c> 条目（只记 projectID/fileID）。</summary>
public sealed record CursePackFile(string ProjectId, string FileId, bool Required);

/// <summary>
/// CurseForge 整合包格式：zip 根目录 <c>manifest.json</c> + <c>overrides/</c>。
/// manifest 里只有 projectID/fileID，真正下载需要 CurseForge API Key。
/// </summary>
public sealed class CurseManifest
{
    public const string EntryName = "manifest.json";

    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Author { get; init; } = string.Empty;

    public string McVersion { get; init; } = string.Empty;

    /// <summary>fabric / forge / neoforge / quilt；空 = 原版。</summary>
    public string LoaderType { get; init; } = string.Empty;

    public string LoaderVersion { get; init; } = string.Empty;

    /// <summary>原始的 <c>minecraft.modLoaders[].id</c>（如 <c>forge-47.2.0</c>），日志里展示用。</summary>
    public string LoaderId { get; init; } = string.Empty;

    public List<CursePackFile> Files { get; init; } = new();

    public bool HasOverrides { get; init; }

    public static bool LooksLike(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry(EntryName) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static CurseManifest Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry(EntryName)
                    ?? throw new InvalidOperationException("不是 CurseForge 整合包：压缩包里没有 manifest.json。");

        JsonNode root;
        using (var stream = entry.Open())
        {
            root = JsonNode.Parse(stream) ?? throw new InvalidOperationException("manifest.json 是空文件。");
        }

        var manifestType = JsonRead.Str(root, "manifestType");
        if (manifestType.Length > 0 && !manifestType.Contains("minecraft", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"这个 manifest.json 不是 Minecraft 整合包（manifestType={manifestType}）。");
        }

        var minecraft = root["minecraft"] as JsonObject;
        var mcVersion = minecraft is null ? string.Empty : JsonRead.Str(minecraft, "version");

        var loaderId = string.Empty;
        var loaderType = string.Empty;
        var loaderVersion = string.Empty;
        if (minecraft?["modLoaders"] is JsonArray loaders)
        {
            JsonNode? primary = null;
            foreach (var item in loaders)
            {
                if (JsonRead.Flag(item, "primary"))
                {
                    primary = item;
                    break;
                }
            }

            primary ??= loaders.Count > 0 ? loaders[0] : null;
            loaderId = JsonRead.Str(primary, "id");
            if (loaderId.Length > 0)
            {
                var dash = loaderId.IndexOf('-');
                var name = dash > 0 ? loaderId[..dash] : loaderId;
                loaderVersion = dash > 0 ? loaderId[(dash + 1)..] : string.Empty;
                loaderType = name.ToLowerInvariant() switch
                {
                    "forge" => "forge",
                    "neoforge" => "neoforge",
                    "fabric" => "fabric",
                    "quilt" => "quilt",
                    _ => string.Empty,
                };
            }
        }

        var files = new List<CursePackFile>();
        if (root["files"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var projectId = JsonRead.Id(item, "projectID");
                var fileId = JsonRead.Id(item, "fileID");
                if (projectId.Length == 0 || fileId.Length == 0) continue;
                files.Add(new CursePackFile(projectId, fileId, JsonRead.Flag(item, "required", true)));
            }
        }

        var overridesName = JsonRead.Str(root, "overrides");
        if (overridesName.Length == 0) overridesName = "overrides";

        var hasOverrides = archive.Entries.Any(item =>
            item.FullName.StartsWith(overridesName + "/", StringComparison.OrdinalIgnoreCase));

        return new CurseManifest
        {
            Name = JsonRead.Str(root, "name"),
            Version = JsonRead.Str(root, "version"),
            Author = JsonRead.Str(root, "author"),
            McVersion = mcVersion,
            LoaderType = loaderType,
            LoaderVersion = loaderVersion,
            LoaderId = loaderId,
            Files = files,
            HasOverrides = hasOverrides,
        };
    }

    /// <summary>解压 overrides/ 到实例目录。</summary>
    public static int ExtractOverrides(
        string path,
        string targetDir,
        Action<int, int, string>? progress = null,
        CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(path);
        var entries = archive.Entries
            .Where(item => !string.IsNullOrEmpty(item.Name) &&
                           item.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return ZipExtract.Extract(archive, entries, targetDir, "overrides/", progress, ct);
    }
}
