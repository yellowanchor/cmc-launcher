using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// 云存档「整合包级」打包：一个 zip = manifest.json + saves/&lt;世界&gt;/ + instance/... + global/settings.json。
/// 规格见 <c>文档/云存档重做-规格.md</c> §2.2。
///
/// 这里只有纯 IO，不碰网络；上传/下载在 <see cref="CloudSaves"/> 里，UI 在 CloudPage / 两个对话框里。
/// </summary>
public static class CloudKeys
{
    public const string Saves = "saves";
    public const string Settings = "settings";
    public const string Options = "options";
    public const string Tasks = "tasks";
    public const string Maps = "maps";
    public const string Screenshots = "screenshots";
    public const string Mods = "mods";

    /// <summary>键的顺序 = UI 里勾选框的顺序 = manifest entries 的顺序。默认值照规格 §2.1。</summary>
    public static readonly (string Key, string Label, bool DefaultOn)[] All =
    {
        (Saves, "存档", true),
        (Settings, "设置", true),
        (Options, "游戏设置", true),
        (Tasks, "任务", true),
        (Maps, "地图", false),
        (Screenshots, "截图", false),
        (Mods, "Mods", false),
    };

    public static string Label(string key)
    {
        foreach (var (candidate, label, _) in All)
        {
            if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase)) return label;
        }
        return key;
    }

    public static bool IsKnown(string key) => All.Any(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>上传勾选结果（UI 与打包器之间唯一的契约）。</summary>
public sealed class UploadSelection
{
    public required InstanceInfo Instance { get; init; }

    /// <summary>包名，不含 .zip；空串时用 <c>yyyyMMdd-HHmmss</c>。</summary>
    public string PackageName { get; set; } = string.Empty;

    public bool Saves { get; set; } = true;
    public bool Settings { get; set; } = true;
    public bool Options { get; set; } = true;
    public bool Tasks { get; set; } = true;
    public bool Maps { get; set; }
    public bool Screenshots { get; set; }
    public bool Mods { get; set; }

    /// <summary>勾了「存档」时要打包的世界目录名；空集合 = 全部世界。</summary>
    public HashSet<string> Worlds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsIncluded(string key) => key.ToLowerInvariant() switch
    {
        CloudKeys.Saves => Saves,
        CloudKeys.Settings => Settings,
        CloudKeys.Options => Options,
        CloudKeys.Tasks => Tasks,
        CloudKeys.Maps => Maps,
        CloudKeys.Screenshots => Screenshots,
        CloudKeys.Mods => Mods,
        _ => false,
    };

    public void SetIncluded(string key, bool value)
    {
        switch (key.ToLowerInvariant())
        {
            case CloudKeys.Saves: Saves = value; break;
            case CloudKeys.Settings: Settings = value; break;
            case CloudKeys.Options: Options = value; break;
            case CloudKeys.Tasks: Tasks = value; break;
            case CloudKeys.Maps: Maps = value; break;
            case CloudKeys.Screenshots: Screenshots = value; break;
            case CloudKeys.Mods: Mods = value; break;
        }
    }

    /// <summary>默认包名：yyyyMMdd-HHmmss（本地时间）。</summary>
    public static string DefaultPackageName() => DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
}

/// <summary>zip 里的一个文件（收集阶段的中间产物）。</summary>
public sealed class PackageFile
{
    public required string Key { get; init; }
    public required string Source { get; init; }
    public required string ZipPath { get; init; }
    public long Bytes { get; init; }
}

/// <summary>单个键的统计（打包前后都用它）。</summary>
public sealed class PackageEntryInfo
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public bool Included { get; set; }
    public int FileCount { get; set; }
    public long Bytes { get; set; }
    public List<string> Worlds { get; init; } = new();
}

/// <summary>打包计划：先收集文件并统计，再决定要不要真的压缩。</summary>
public sealed class PackagePlan
{
    public required InstanceInfo Instance { get; init; }
    public List<PackageFile> Files { get; init; } = new();
    public List<PackageEntryInfo> Entries { get; init; } = new();
    public long TotalBytes => Files.Sum(file => file.Bytes);
    public int TotalFiles => Files.Count;

    public PackageEntryInfo? Entry(string key) =>
        Entries.FirstOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase));

    public int FilesFor(string key) => Files.Count(file => string.Equals(file.Key, key, StringComparison.OrdinalIgnoreCase));

    public long BytesFor(string key) => Files.Where(file => string.Equals(file.Key, key, StringComparison.OrdinalIgnoreCase)).Sum(file => file.Bytes);
}

/// <summary>manifest.json 的强类型视图（下载端据此决定能还原什么）。</summary>
public sealed class PackageManifest
{
    public int Schema { get; set; } = 1;
    public string PackageName { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string InstanceName { get; set; } = string.Empty;
    public string McVersion { get; set; } = string.Empty;
    public string Loader { get; set; } = string.Empty;
    public string LoaderVersion { get; set; } = string.Empty;
    public List<PackageEntryInfo> Entries { get; set; } = new();

    public PackageEntryInfo? Entry(string key) =>
        Entries.FirstOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase));

    public string Summary
    {
        get
        {
            var parts = Entries
                .Where(entry => entry.Included && (entry.FileCount > 0 || entry.Key == CloudKeys.Settings))
                .Select(entry => entry.Key == CloudKeys.Saves && entry.Worlds.Count > 0
                    ? $"{entry.Label} ×{entry.Worlds.Count}"
                    : entry.Label)
                .ToList();
            return parts.Count == 0 ? "空包" : string.Join(" · ", parts);
        }
    }

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["schema"] = Schema,
            ["packageName"] = PackageName,
            ["createdAt"] = CreatedAt,
            ["instance"] = new JsonObject
            {
                ["id"] = InstanceId,
                ["name"] = InstanceName,
                ["mcVersion"] = McVersion,
                ["loader"] = Loader,
                ["loaderVersion"] = LoaderVersion,
            },
        };

        var entries = new JsonArray();
        foreach (var entry in Entries)
        {
            var node = new JsonObject
            {
                ["key"] = entry.Key,
                ["label"] = entry.Label,
                ["included"] = entry.Included,
                ["fileCount"] = entry.FileCount,
                ["bytes"] = entry.Bytes,
            };
            if (entry.Worlds.Count > 0)
            {
                var worlds = new JsonArray();
                foreach (var world in entry.Worlds) worlds.Add(world);
                node["worlds"] = worlds;
            }
            entries.Add(node);
        }
        root["entries"] = entries;

        // .NET 8 起 JsonNode.ToJsonString(options) 要求 options 显式带 TypeInfoResolver，
        // 否则运行期抛 "must specify a TypeInfoResolver"（编译期发现不了）。
        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        });
    }

    /// <summary>宽容解析：字段缺失/类型不对都不抛，最差返回一个只有 schema 的对象。</summary>
    public static PackageManifest? Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return null;
            var instance = root["instance"] as JsonObject;
            var manifest = new PackageManifest
            {
                Schema = Int(root, "schema", 1),
                PackageName = Str(root, "packageName"),
                CreatedAt = Str(root, "createdAt"),
                InstanceId = Str(instance ?? root, "id"),
                InstanceName = Str(instance ?? root, "name"),
                McVersion = Str(instance ?? root, "mcVersion"),
                Loader = Str(instance ?? root, "loader"),
                LoaderVersion = Str(instance ?? root, "loaderVersion"),
            };

            if (root["entries"] is JsonArray entries)
            {
                foreach (var item in entries)
                {
                    if (item is not JsonObject entry) continue;
                    var key = Str(entry, "key");
                    if (key.Length == 0) continue;
                    var info = new PackageEntryInfo
                    {
                        Key = key,
                        Label = Str(entry, "label") is { Length: > 0 } label ? label : CloudKeys.Label(key),
                        Included = Bool(entry, "included", true),
                        FileCount = Int(entry, "fileCount", 0),
                        Bytes = Long(entry, "bytes", 0),
                    };
                    if (entry["worlds"] is JsonArray worlds)
                    {
                        foreach (var world in worlds)
                        {
                            if (world is JsonValue value && value.TryGetValue<string>(out var name) && name.Length > 0)
                            {
                                info.Worlds.Add(name);
                            }
                        }
                    }
                    manifest.Entries.Add(info);
                }
            }

            // 旧包没有 entries 时用固定顺序兜底，UI 仍然能列「含哪些内容（未知）」。
            if (manifest.Entries.Count == 0)
            {
                foreach (var (key, label, _) in CloudKeys.All)
                {
                    manifest.Entries.Add(new PackageEntryInfo { Key = key, Label = label, Included = false });
                }
            }
            return manifest;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonObject? node, string key)
    {
        if (node?[key] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return string.Empty;
    }

    private static int Int(JsonObject? node, string key, int fallback)
    {
        if (node?[key] is JsonValue value && value.TryGetValue<int>(out var parsed)) return parsed;
        return fallback;
    }

    private static long Long(JsonObject? node, string key, long fallback)
    {
        if (node?[key] is JsonValue value && value.TryGetValue<long>(out var parsed)) return parsed;
        return fallback;
    }

    private static bool Bool(JsonObject? node, string key, bool fallback)
    {
        if (node?[key] is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var parsed)) return parsed;
            if (value.TryGetValue<string>(out var text) && bool.TryParse(text, out parsed)) return parsed;
        }
        return fallback;
    }
}

/// <summary>收集文件 + 压缩 + 读 manifest。所有入口都不做「静默覆盖」以外的决定。</summary>
public static class PackageBuilder
{
    public const string ManifestName = "manifest.json";

    private static readonly string[] SkipNames = { "session.lock", ".DS_Store", "Thumbs.db" };

    /// <summary>按勾选把实例里的文件列出来（不压缩）：UI 的实时大小估算也走这里。</summary>
    public static PackagePlan Collect(CmcPaths paths, UploadSelection selection, Action<string>? log = null)
    {
        var instance = selection.Instance;
        var plan = new PackagePlan { Instance = instance };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string key, string source, string zipPath)
        {
            var normalized = zipPath.Replace('\\', '/').TrimStart('/');
            if (!seen.Add(normalized)) return;
            long bytes = 0;
            try { bytes = new FileInfo(source).Length; } catch { /* 读不到就按 0 算，压缩时再记日志 */ }
            plan.Files.Add(new PackageFile { Key = key, Source = source, ZipPath = normalized, Bytes = bytes });
        }

        void AddTree(string key, string dir, string prefix)
        {
            if (!Directory.Exists(dir)) return;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
            catch (Exception ex)
            {
                log?.Invoke($"跳过目录 {prefix}：{ex.Message}");
                return;
            }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (SkipNames.Any(skip => string.Equals(name, skip, StringComparison.OrdinalIgnoreCase))) continue;
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(dir, file).Replace('\\', '/');
                Add(key, file, prefix + "/" + relative);
            }
        }

        // 1) 存档：世界目录名（= 恢复目标目录名）作为 zip 内的一级目录。
        var gameDir = instance.GameDir(paths);
        var savesRoot = Path.Combine(gameDir, "saves");
        var worlds = new List<string>();
        if (selection.Saves && Directory.Exists(savesRoot))
        {
            foreach (var worldDir in Directory.GetDirectories(savesRoot))
            {
                var worldName = Path.GetFileName(worldDir);
                if (!File.Exists(Path.Combine(worldDir, "level.dat"))) continue;
                if (selection.Worlds.Count > 0 && !selection.Worlds.Contains(worldName)) continue;
                worlds.Add(worldName);
                AddTree(CloudKeys.Saves, worldDir, "saves/" + worldName);
            }
        }

        // 2) 设置：实例设置 + 全局设置。
        if (selection.Settings)
        {
            var instanceJson = Path.Combine(instance.Dir, "CMC", "instance.json");
            if (File.Exists(instanceJson)) Add(CloudKeys.Settings, instanceJson, "instance/instance.json");
            var globalSettings = Path.Combine(paths.DataDir, "settings.json");
            if (File.Exists(globalSettings)) Add(CloudKeys.Settings, globalSettings, "global/settings.json");
        }

        // 3) 任务：整合包自带的 quest 数据。先于 options 收集，config/ 下这几块归 tasks。
        if (selection.Tasks)
        {
            AddTree(CloudKeys.Tasks, Path.Combine(gameDir, "config", "ftbquests"), "instance/config/ftbquests");
            AddTree(CloudKeys.Tasks, Path.Combine(gameDir, "config", "betterquesting"), "instance/config/betterquesting");
            AddTree(CloudKeys.Tasks, Path.Combine(gameDir, "kubejs"), "instance/kubejs");
        }

        // 4) 游戏设置：options.txt / servers.dat / config 的其余部分（quest 目录已归 tasks）。
        if (selection.Options)
        {
            var options = Path.Combine(gameDir, "options.txt");
            if (File.Exists(options)) Add(CloudKeys.Options, options, "instance/options.txt");
            var servers = Path.Combine(gameDir, "servers.dat");
            if (File.Exists(servers)) Add(CloudKeys.Options, servers, "instance/servers.dat");
            AddConfigExceptTasks(plan, gameDir, AddTree);
        }

        // 5) 地图 / 截图 / Mods：目录存在才勾。
        if (selection.Maps)
        {
            AddTree(CloudKeys.Maps, Path.Combine(gameDir, "XaeroWorldMap"), "instance/XaeroWorldMap");
            AddTree(CloudKeys.Maps, Path.Combine(gameDir, "journeymap"), "instance/journeymap");
            AddTree(CloudKeys.Maps, Path.Combine(gameDir, "xaero"), "instance/xaero");
        }

        if (selection.Screenshots) AddTree(CloudKeys.Screenshots, Path.Combine(gameDir, "screenshots"), "instance/screenshots");
        if (selection.Mods) AddTree(CloudKeys.Mods, Path.Combine(gameDir, "mods"), "instance/mods");

        // 6) 汇总每个键的统计（included = 勾了且实际有文件；settings 例外——没有 instance.json 也算「勾了」）。
        foreach (var (key, label, _) in CloudKeys.All)
        {
            var included = selection.IsIncluded(key);
            var info = new PackageEntryInfo
            {
                Key = key,
                Label = label,
                Included = included,
                FileCount = plan.FilesFor(key),
                Bytes = plan.BytesFor(key),
            };
            if (key == CloudKeys.Saves) info.Worlds.AddRange(worlds);
            plan.Entries.Add(info);
        }

        log?.Invoke($"已收集 {plan.TotalFiles} 个文件（{Humanize.Bytes(plan.TotalBytes)}）用于打包");
        return plan;
    }

    private static void AddConfigExceptTasks(PackagePlan plan, string gameDir, Action<string, string, string> addTree)
    {
        var config = Path.Combine(gameDir, "config");
        if (!Directory.Exists(config)) return;
        var skipDirs = new[]
        {
            Path.Combine(config, "ftbquests"),
            Path.Combine(config, "betterquesting"),
        };

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(config, "*", SearchOption.AllDirectories); }
        catch { return; }

        foreach (var file in files)
        {
            if (skipDirs.Any(dir => file.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
            var name = Path.GetFileName(file);
            if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            var relative = Path.GetRelativePath(config, file).Replace('\\', '/');
            var zipPath = "instance/config/" + relative;
            if (plan.Files.Any(item => string.Equals(item.ZipPath, zipPath, StringComparison.OrdinalIgnoreCase))) continue;
            long bytes = 0;
            try { bytes = new FileInfo(file).Length; } catch { }
            plan.Files.Add(new PackageFile { Key = CloudKeys.Options, Source = file, ZipPath = zipPath, Bytes = bytes });
        }
    }

    /// <summary>
    /// 按计划写 zip（manifest.json 最后写：先压缩才能知道实际成功写入了多少文件/字节）。
    /// 返回 manifest（调用方可以直接上传或打日志）。
    /// </summary>
    public static PackageManifest Build(PackagePlan plan, string outFile, Action<string>? log = null,
        IProgress<double>? progress = null, string? packageName = null)
    {
        var parent = Path.GetDirectoryName(outFile);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (File.Exists(outFile)) File.Delete(outFile);

        var total = Math.Max(1, plan.TotalBytes);
        long written = 0;
        var success = new Dictionary<string, (int Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;

        using (var zip = ZipFile.Open(outFile, ZipArchiveMode.Create))
        {
            foreach (var file in plan.Files)
            {
                try
                {
                    var entry = zip.CreateEntry(file.ZipPath, CompressionLevel.Optimal);
                    entry.LastWriteTime = SafeEntryTime(File.GetLastWriteTime(file.Source));
                    using var source = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using (var target = entry.Open()) source.CopyTo(target, 81920);
                    written += source.Length;
                    var stat = success.TryGetValue(file.Key, out var current) ? current : (0, 0L);
                    success[file.Key] = (stat.Item1 + 1, stat.Item2 + source.Length);
                    progress?.Report(Math.Clamp((double)written / total, 0d, 1d));
                }
                catch (IOException ex)
                {
                    skipped++;
                    log?.Invoke($"跳过无法读取的文件 {file.ZipPath}：{ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    skipped++;
                    log?.Invoke($"跳过无权限的文件 {file.ZipPath}：{ex.Message}");
                }
            }

            var manifest = new PackageManifest
            {
                Schema = 1,
                PackageName = string.IsNullOrWhiteSpace(packageName)
                    ? Path.GetFileNameWithoutExtension(outFile)
                    : packageName.Trim(),
                CreatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                InstanceId = plan.Instance.Id,
                InstanceName = plan.Instance.Name,
                McVersion = plan.Instance.McVersion,
                Loader = plan.Instance.Loader,
                LoaderVersion = plan.Instance.LoaderVersion,
            };

            foreach (var entry in plan.Entries)
            {
                var stat = success.TryGetValue(entry.Key, out var current) ? current : (0, 0L);
                manifest.Entries.Add(new PackageEntryInfo
                {
                    Key = entry.Key,
                    Label = entry.Label,
                    Included = entry.Included,
                    FileCount = stat.Item1,
                    Bytes = stat.Item2,
                    Worlds = entry.Worlds.ToList(),
                });
            }

            var manifestEntry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false));
            writer.Write(manifest.ToJson());

            log?.Invoke($"已打包 {manifest.Entries.Sum(entry => entry.FileCount)} 个文件（{Humanize.Bytes(manifest.Entries.Sum(entry => entry.Bytes))}）→ {Path.GetFileName(outFile)}"
                        + (skipped > 0 ? $"；跳过 {skipped} 个被占用/无权限的文件" : string.Empty));
            return manifest;
        }
    }

    private static DateTimeOffset SafeEntryTime(DateTime time)
    {
        var offset = new DateTimeOffset(time);
        var min = new DateTimeOffset(1980, 1, 1, 0, 0, 0, offset.Offset);
        var max = new DateTimeOffset(2107, 12, 31, 23, 59, 58, offset.Offset);
        if (offset < min) return min;
        if (offset > max) return max;
        return offset;
    }

    public static string DefaultZipName(string packageName)
    {
        var safe = SafeName(packageName);
        if (safe.Length == 0) safe = UploadSelection.DefaultPackageName();
        return safe + ".zip";
    }

    /// <summary>去掉 Windows 文件名非法字符（包名允许中文，只要不是路径分隔符/控制字符）。</summary>
    public static string SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var builder = new StringBuilder();
        foreach (var ch in name.Trim())
        {
            if (char.IsControl(ch)) continue;
            if (ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*') continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim().TrimEnd('.').Trim();
    }
}

/// <summary>读 zip 里的 manifest / 条目列表。</summary>
public static class PackageReader
{
    public static PackageManifest? ReadManifest(string zipFile)
    {
        if (!File.Exists(zipFile)) return null;
        try
        {
            using var zip = ZipFile.OpenRead(zipFile);
            var entry = zip.GetEntry(PackageBuilder.ManifestName);
            if (entry is null) return null;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            return PackageManifest.Parse(reader.ReadToEnd());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>zip 条目全名（不含大小后缀，断言/比对用）。</summary>
    public static List<string> ListEntryNames(string zipFile)
    {
        var list = new List<string>();
        using var zip = ZipFile.OpenRead(zipFile);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.Length > 0) list.Add(entry.FullName.Replace('\\', '/'));
        }
        return list;
    }

    /// <summary>zip 条目清单（打印到日志/终端用；目录条目也会列出来）。</summary>
    public static List<string> ListEntries(string zipFile)
    {
        var list = new List<string>();
        using var zip = ZipFile.OpenRead(zipFile);
        foreach (var entry in zip.Entries)
        {
            list.Add(entry.Name.Length == 0 ? entry.FullName + " (目录)" : $"{entry.FullName}  ({Humanize.Bytes(entry.Length)})");
        }
        return list;
    }
}

/// <summary>还原结果（给状态行和日志用）。</summary>
public sealed class RestoreResult
{
    public int Worlds { get; set; }
    public int Files { get; set; }
    public int Overwritten { get; set; }
    public List<string> MovedAside { get; } = new();
    public string BackupDir { get; set; } = string.Empty;
    public List<string> RestoredKeys { get; } = new();

    public string Summary => $"已还原 {Worlds} 个存档、{Files} 个文件"
                             + (Overwritten > 0 && BackupDir.Length > 0 ? $"（其中覆盖 {Overwritten} 个原文件，已备份到 {BackupDir}）" : string.Empty);
}

/// <summary>
/// 把云端的整合包 zip 还原到本实例：存档目录冲突先改名，其它文件覆盖前备份到 CMC/tmp/cloud/backup-&lt;时间&gt;/。
/// 语义对齐规格 §3。
/// </summary>
public static class PackageRestorer
{
    /// <summary>zip 内路径 → 内容键。和 <see cref="PackageBuilder.Collect"/> 的分类必须一致。</summary>
    public static string KeyForZipPath(string zipPath)
    {
        var path = zipPath.Replace('\\', '/').TrimStart('/');
        if (path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Saves;
        if (path.StartsWith("global/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("_global/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Settings;
        if (!path.StartsWith("instance/", StringComparison.OrdinalIgnoreCase)) return string.Empty;

        var rest = path["instance/".Length..];
        if (rest.Equals("instance.json", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Settings;
        if (rest.Equals("options.txt", StringComparison.OrdinalIgnoreCase) ||
            rest.Equals("servers.dat", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Options;
        if (rest.StartsWith("config/ftbquests/", StringComparison.OrdinalIgnoreCase) ||
            rest.StartsWith("config/betterquesting/", StringComparison.OrdinalIgnoreCase) ||
            rest.StartsWith("kubejs/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Tasks;
        if (rest.StartsWith("config/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Options;
        if (rest.StartsWith("XaeroWorldMap/", StringComparison.OrdinalIgnoreCase) ||
            rest.StartsWith("journeymap/", StringComparison.OrdinalIgnoreCase) ||
            rest.StartsWith("xaero/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Maps;
        if (rest.StartsWith("screenshots/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Screenshots;
        if (rest.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) return CloudKeys.Mods;
        return string.Empty;
    }

    public static RestoreResult Restore(CmcPaths paths, InstanceInfo instance, string zipFile,
        IReadOnlyCollection<string> keys, IReadOnlyCollection<string>? worlds = null,
        Action<string>? log = null, IProgress<double>? progress = null)
    {
        if (!File.Exists(zipFile)) throw new FileNotFoundException("备份文件不存在：" + zipFile, zipFile);

        var wanted = new HashSet<string>(keys.Select(key => key.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var worldFilter = new HashSet<string>(worlds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var result = new RestoreResult { BackupDir = NewBackupDir(paths) };
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var gameDir = instance.GameDir(paths);
        var savesRoot = Path.Combine(gameDir, "saves");
        var movedSaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var zip = ZipFile.OpenRead(zipFile);
        var entries = zip.Entries.Where(entry => entry.Name.Length > 0).ToList();
        var total = Math.Max(1, entries.Sum(entry => Math.Max(0, entry.Length)));
        long processed = 0;

        foreach (var entry in entries)
        {
            var zipPath = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (zipPath.Equals(PackageBuilder.ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(zipPath);
            if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;

            var key = KeyForZipPath(zipPath);
            if (key.Length == 0 || !wanted.Contains(key)) continue;

            if (key == CloudKeys.Saves)
            {
                var rest = zipPath["saves/".Length..];
                var slash = rest.IndexOf('/');
                if (slash <= 0) continue;
                var world = rest[..slash];
                if (worldFilter.Count > 0 && !worldFilter.Contains(world)) continue;

                var worldDir = Path.Combine(savesRoot, world);
                if (movedSaves.Add(world))
                {
                    if (Directory.Exists(worldDir))
                    {
                        var backup = worldDir.TrimEnd(Path.DirectorySeparatorChar) + ".bak-" + stamp;
                        if (Directory.Exists(backup)) backup += "-" + Guid.NewGuid().ToString("N")[..4];
                        Directory.Move(worldDir, backup);
                        result.MovedAside.Add(backup);
                        log?.Invoke($"本地已有存档 {world}，已改名留档 {Path.GetFileName(backup)}");
                    }
                    result.Worlds++;
                }

                var target = ResolveSafe(worldDir, rest[(slash + 1)..]);
                if (target is null) continue;
                ExtractEntry(entry, target);
                result.Files++;
            }
            else if (key == CloudKeys.Settings && (zipPath.StartsWith("global/", StringComparison.OrdinalIgnoreCase) ||
                                                     zipPath.StartsWith("_global/", StringComparison.OrdinalIgnoreCase)))
            {
                var rest = zipPath[(zipPath.IndexOf('/') + 1)..];
                var target = ResolveSafe(paths.DataDir, rest);
                if (target is null) continue;
                BackupExisting(result, target, zipPath, log);
                ExtractEntry(entry, target);
                result.Files++;
            }
            else
            {
                var rest = zipPath["instance/".Length..];
                var target = ResolveSafe(instance.Dir, rest);
                if (target is null) continue;
                BackupExisting(result, target, "instance/" + rest, log);
                ExtractEntry(entry, target);
                result.Files++;
            }

            processed += Math.Max(0, entry.Length);
            progress?.Report(Math.Clamp((double)processed / total, 0d, 1d));
        }

        result.RestoredKeys.AddRange(wanted.Where(CloudKeys.IsKnown));
        log?.Invoke(result.Summary);
        return result;
    }

    private static void BackupExisting(RestoreResult result, string target, string relative, Action<string>? log)
    {
        if (!File.Exists(target)) return;
        var destination = ResolveSafe(result.BackupDir, relative);
        if (destination is null) return;
        try
        {
            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(target, destination, overwrite: true);
            result.Overwritten++;
        }
        catch (Exception ex)
        {
            log?.Invoke($"备份原文件失败（仍继续覆盖）{relative}：{ex.Message}");
        }
    }

    private static void ExtractEntry(ZipArchiveEntry entry, string target)
    {
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        entry.ExtractToFile(target, overwrite: true);
    }

    /// <summary>Zip Slip 防护：目标必须落在 root 之内。</summary>
    private static string? ResolveSafe(string root, string relative)
    {
        var segments = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or "..")) return null;
        var rootFull = Path.GetFullPath(root);
        var destination = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!destination.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(destination, rootFull, StringComparison.OrdinalIgnoreCase)) return null;
        return destination;
    }

    private static string NewBackupDir(CmcPaths paths)
    {
        var root = CloudSaves.TempDir(paths);
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, "backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        if (Directory.Exists(dir)) dir += "-" + Guid.NewGuid().ToString("N")[..4];
        Directory.CreateDirectory(dir);
        return dir;
    }
}
