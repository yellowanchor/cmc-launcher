using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Mods;

/// <summary>
/// One jar inside &lt;instance&gt;/mods. Enabled mods end with ".jar",
/// disabled ones with ".jar.disabled" (the same convention the Electron launcher / PCL use).
/// </summary>
public sealed class ModEntry
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public required string Title { get; init; }
    public string Version { get; init; } = string.Empty;
    public string ModId { get; init; } = string.Empty;
    public string Loader { get; init; } = string.Empty;
    public long Size { get; init; }
    public bool Enabled { get; init; }

    public string SizeText => Size >= 1024 * 1024
        ? $"{Size / 1024d / 1024d:0.##} MB"
        : $"{Math.Max(1, Size / 1024)} KB";

    public string EnabledText => Enabled ? "已启用" : "已禁用";

    public string ToggleLabel => Enabled ? "禁用" : "启用";

    /// <summary>e.g. "Forge · 2.4 MB · 1.2.3".</summary>
    public string MetaText => string.Join(" · ", new[]
    {
        string.IsNullOrWhiteSpace(Loader) ? "未知加载器" : Loader,
        SizeText,
        Version
    }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

public static class ModManager
{
    private static readonly Regex TomlDisplayName = new(
        @"^\s*displayName\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex TomlVersion = new(
        @"^\s*version\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex TomlModId = new(
        @"^\s*modId\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static string ModsDir(InstanceInfo instance, CmcPaths paths) =>
        Path.Combine(instance.GameDir(paths), "mods");

    /// <summary>Reads every mod jar in the instance's mods folder (never throws).</summary>
    public static IReadOnlyList<ModEntry> Scan(InstanceInfo instance, CmcPaths paths)
    {
        var dir = ModsDir(instance, paths);
        var list = new List<ModEntry>();
        if (!Directory.Exists(dir)) return list;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.jar*", SearchOption.TopDirectoryOnly).ToList();
        }
        catch
        {
            return list;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var enabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
            if (!enabled && !name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;

            long size;
            try { size = new FileInfo(file).Length; }
            catch { size = 0; }

            var (title, version, modId, loader) = ReadMeta(file);
            if (string.IsNullOrWhiteSpace(title)) title = FallbackTitle(name);

            list.Add(new ModEntry
            {
                FilePath = file,
                FileName = name,
                Title = title,
                Version = version,
                ModId = modId,
                Loader = loader,
                Size = size,
                Enabled = enabled
            });
        }

        return list
            .OrderByDescending(mod => mod.Enabled)
            .ThenBy(mod => mod.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Renames the jar between "x.jar" and "x.jar.disabled". Returns the new entry.</summary>
    public static ModEntry SetEnabled(ModEntry mod, bool enabled)
    {
        if (mod.Enabled == enabled) return mod;

        var target = enabled
            ? mod.FilePath[..^".disabled".Length]
            : mod.FilePath + ".disabled";

        if (File.Exists(target) && !string.Equals(target, mod.FilePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("目标文件已存在：" + Path.GetFileName(target));

        File.Move(mod.FilePath, target);

        var info = new FileInfo(target);
        return new ModEntry
        {
            FilePath = target,
            FileName = info.Name,
            Title = mod.Title,
            Version = mod.Version,
            ModId = mod.ModId,
            Loader = mod.Loader,
            Size = mod.Size,
            Enabled = enabled
        };
    }

    public static void Delete(ModEntry mod)
    {
        if (File.Exists(mod.FilePath)) File.Delete(mod.FilePath);
    }

    /// <summary>Copies a jar (or a .jar.disabled) into the instance's mods folder.</summary>
    public static string Install(InstanceInfo instance, CmcPaths paths, string sourceFile)
    {
        var dir = ModsDir(instance, paths);
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, Path.GetFileName(sourceFile));
        if (File.Exists(dest)) dest = Path.Combine(dir, Path.GetFileNameWithoutExtension(sourceFile) + "-1.jar");
        File.Copy(sourceFile, dest, false);
        return dest;
    }

    private static (string Title, string Version, string ModId, string Loader) ReadMeta(string jarFile)
    {
        try
        {
            using var archive = ZipFile.OpenRead(jarFile);

            var fabric = archive.GetEntry("fabric.mod.json");
            if (fabric is not null)
            {
                using var stream = fabric.Open();
                using var document = JsonDocument.Parse(stream);
                var root = document.RootElement;
                return (
                    Clean(Str(root, "name")),
                    Clean(Str(root, "version")),
                    Clean(Str(root, "id")),
                    "Fabric");
            }

            foreach (var candidate in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
            {
                var entry = archive.GetEntry(candidate);
                if (entry is null) continue;
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var text = reader.ReadToEnd();
                var loader = candidate.Contains("neoforge") ? "NeoForge" : "Forge";
                return (
                    FirstMatch(TomlDisplayName, text),
                    FirstMatch(TomlVersion, text),
                    FirstMatch(TomlModId, text),
                    loader);
            }

            var legacy = archive.GetEntry("mcmod.info");
            if (legacy is not null)
            {
                using var stream = legacy.Open();
                using var document = JsonDocument.Parse(stream);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
                if (root.ValueKind == JsonValueKind.Object)
                {
                    return (
                        Str(root, "name"),
                        Str(root, "version"),
                        Str(root, "modid"),
                        "Forge");
                }
            }
        }
        catch
        {
            // Corrupt / not a zip: fall back to the file name.
        }

        return (string.Empty, string.Empty, string.Empty, string.Empty);
    }

    private static string FirstMatch(Regex regex, string text)
    {
        var match = regex.Match(text);
        return match.Success ? Clean(match.Groups["v"].Value) : string.Empty;
    }

    /// <summary>Forge leaves ${file.jarVersion} style placeholders in some packs; show nothing instead.</summary>
    private static string Clean(string value)
    {
        var text = value.Trim();
        return text.Contains("${") ? string.Empty : text;
    }

    private static string Str(JsonElement root, string key)
    {
        if (root.ValueKind != JsonValueKind.Object) return string.Empty;
        if (!root.TryGetProperty(key, out var value)) return string.Empty;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : value.ValueKind == JsonValueKind.Number ? value.ToString() : string.Empty;
    }

    /// <summary>"Xaeros_Minimap.1.20.1-24.1.0.jar" -> "Xaeros Minimap.1 20.1-24.1.0".</summary>
    private static string FallbackTitle(string fileName)
    {
        var name = fileName;
        foreach (var suffix in new[] { ".jar.disabled", ".jar" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        return name.Replace('_', ' ');
    }
}
