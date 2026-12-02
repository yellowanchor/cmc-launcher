using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>Reads the existing Electron launcher's settings.json without changing it.</summary>
public sealed class CmcSettings
{
    public int MemoryMb { get; init; } = 8192;
    public string JavaPath { get; init; } = string.Empty;
    public int WindowWidth { get; init; } = 854;
    public int WindowHeight { get; init; } = 480;
    public string JvmArgs { get; init; } = string.Empty;

    public static CmcSettings Load(CmcPaths paths)
    {
        var file = Path.Combine(paths.DataDir, "settings.json");
        if (!File.Exists(file)) return new CmcSettings();
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(file))?.AsObject();
            if (root is null) return new CmcSettings();
            return new CmcSettings
            {
                MemoryMb = Int(root, "memoryMB", 8192),
                JavaPath = Str(root, "javaPath"),
                WindowWidth = Int(root, "windowWidth", 854),
                WindowHeight = Int(root, "windowHeight", 480),
                JvmArgs = Str(root, "jvmArgs")
            };
        }
        catch
        {
            return new CmcSettings();
        }
    }

    internal static int Int(JsonObject? node, string key, int fallback) =>
        node?[key] is JsonValue value && value.TryGetValue<int>(out var parsed) ? parsed : fallback;

    internal static string Str(JsonObject? node, string key)
    {
        if (node?[key] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return string.Empty;
    }
}

public sealed record AccountInfo(string Id, string Name, string Uuid, string Type);

/// <summary>Reads accounts.json (offline / msa / authlib entries).</summary>
public static class Accounts
{
    public static AccountInfo? Current(CmcPaths paths)
    {
        var file = Path.Combine(paths.DataDir, "accounts.json");
        if (!File.Exists(file)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(file))?.AsObject();
            if (root is null) return null;
            var currentId = CmcSettings.Str(root, "current");
            var list = root["accounts"] as JsonArray;
            if (list is null || list.Count == 0) return null;
            JsonObject? pick = null;
            foreach (var item in list)
            {
                if (item is not JsonObject entry) continue;
                if (pick is null) pick = entry;
                if (entry["id"]?.GetValue<string>() == currentId) { pick = entry; break; }
            }
            if (pick is null) return null;
            return new AccountInfo(
                CmcSettings.Str(pick, "id"),
                CmcSettings.Str(pick, "name"),
                CmcSettings.Str(pick, "uuid"),
                CmcSettings.Str(pick, "type") is { Length: > 0 } type ? type : "offline");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Same rule the Electron launcher uses for offline UUIDs (name based).</summary>
    public static string OfflineUuid(string name)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }
}

public sealed class InstanceInfo
{
    public required string Id { get; init; }
    public required string Dir { get; init; }
    public required string Name { get; init; }
    public string McVersion { get; init; } = string.Empty;
    public string Loader { get; init; } = string.Empty;
    public string LoaderVersion { get; init; } = string.Empty;
    public string? IconPath { get; init; }
    public string? JavaPath { get; init; }
    public int? MemoryMb { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string JvmArgs { get; init; } = string.Empty;
    public string GameArgs { get; init; } = string.Empty;
    public bool Isolated { get; init; } = true;

    public string GameDir(CmcPaths paths) => Isolated ? Dir : paths.GameDir;

    public string Summary
    {
        get
        {
            var loader = string.IsNullOrWhiteSpace(Loader)
                ? string.Empty
                : string.IsNullOrWhiteSpace(LoaderVersion) ? Loader : $"{Loader} {LoaderVersion}";
            return string.Join(" · ", new[] { McVersion, loader }.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }
}

public static class VersionScanner
{
    public static IReadOnlyList<InstanceInfo> Scan(CmcPaths paths)
    {
        var list = new List<InstanceInfo>();
        if (!Directory.Exists(paths.VersionsDir)) return list;

        foreach (var dir in Directory.GetDirectories(paths.VersionsDir))
        {
            var id = Path.GetFileName(dir);
            var versionJson = Path.Combine(dir, id + ".json");
            var instanceJson = Path.Combine(dir, "CMC", "instance.json");
            if (!File.Exists(versionJson) && !File.Exists(instanceJson)) continue;

            var meta = TryReadObject(instanceJson);
            var version = TryReadObject(versionJson);
            var icon = CmcSettings.Str(meta, "icon");
            var loaderNode = meta?["loader"] as JsonObject;
            var windowNode = meta?["window"] as JsonObject;
            var loaderType = loaderNode is not null ? CmcSettings.Str(loaderNode, "type") : CmcSettings.Str(meta, "loader");
            var loaderVersion = loaderNode is not null ? CmcSettings.Str(loaderNode, "version") : CmcSettings.Str(meta, "loaderVersion");
            var windowWidth = windowNode?["width"] is JsonValue wv && wv.TryGetValue<int>(out var wnum) ? wnum : (int?)null;
            var windowHeight = windowNode?["height"] is JsonValue hv && hv.TryGetValue<int>(out var hnum) ? hnum : (int?)null;
            list.Add(new InstanceInfo
            {
                Id = id,
                Dir = dir,
                Name = CmcSettings.Str(meta, "name") is { Length: > 0 } name ? name : id,
                McVersion = CmcSettings.Str(meta, "mcVersion") is { Length: > 0 } mc ? mc : CmcSettings.Str(version, "inheritsFrom"),
                Loader = loaderType,
                LoaderVersion = loaderVersion,
                IconPath = string.IsNullOrWhiteSpace(icon) || !File.Exists(icon) ? null : icon,
                JavaPath = CmcSettings.Str(meta, "javaPath") is { Length: > 0 } java ? java : null,
                MemoryMb = meta?["memoryMB"] is JsonValue mem && mem.TryGetValue<int>(out var mb) ? mb : null,
                Width = windowWidth,
                Height = windowHeight,
                JvmArgs = CmcSettings.Str(meta, "jvmArgs"),
                GameArgs = CmcSettings.Str(meta, "gameArgs"),
                Isolated = meta?["isolation"] is not JsonValue iso || !iso.TryGetValue<bool>(out var isolated) || isolated
            });
        }

        return list.OrderByDescending(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static JsonObject? TryReadObject(string file)
    {
        try
        {
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))?.AsObject() : null;
        }
        catch
        {
            return null;
        }
    }
}
