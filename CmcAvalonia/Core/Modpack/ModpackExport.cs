using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Modpack;

public enum ExportFormat
{
    /// <summary>普通 zip：归档根目录直接铺 mods/、config/、options.txt，解压进 .minecraft 即用。</summary>
    Zip,

    /// <summary>Modrinth 包（.mrpack）：overrides/ + modrinth.index.json。</summary>
    Mrpack
}

/// <summary>导出勾选（对齐旧版 <c>ExportSelection</c>，存 <c>versions/&lt;id&gt;/CMC/export.json</c>）。</summary>
public sealed class ExportSelection
{
    public bool Mods { get; set; } = true;

    public bool ModData { get; set; } = true;

    public bool Config { get; set; } = true;

    public bool Tacz { get; set; } = true;

    public bool Maps { get; set; }

    public bool Jei { get; set; }

    public bool Patchouli { get; set; }

    public bool Options { get; set; } = true;

    public bool Servers { get; set; } = true;

    public bool Resourcepacks { get; set; } = true;

    public bool Shaderpacks { get; set; } = true;

    public bool Screenshots { get; set; }

    public bool Structures { get; set; }

    public bool Saves { get; set; }

    public bool Icon { get; set; } = true;

    public bool BundleAll { get; set; }

    public bool OnlyModrinth { get; set; }

    /// <summary>空的 picks = 全选（旧版语义）；非空时只导出列出的条目。</summary>
    public List<string> ResourcepackPicks { get; set; } = new();

    public List<string> ShaderpackPicks { get; set; } = new();

    public ExportSelection Clone() => new()
    {
        Mods = Mods,
        ModData = ModData,
        Config = Config,
        Tacz = Tacz,
        Maps = Maps,
        Jei = Jei,
        Patchouli = Patchouli,
        Options = Options,
        Servers = Servers,
        Resourcepacks = Resourcepacks,
        Shaderpacks = Shaderpacks,
        Screenshots = Screenshots,
        Structures = Structures,
        Saves = Saves,
        Icon = Icon,
        BundleAll = BundleAll,
        OnlyModrinth = OnlyModrinth,
        ResourcepackPicks = new List<string>(ResourcepackPicks),
        ShaderpackPicks = new List<string>(ShaderpackPicks)
    };
}

/// <summary>export.json 的内容：格式 + 整合包版本 + 勾选。</summary>
public sealed class ExportConfig
{
    public ExportFormat Format { get; set; } = ExportFormat.Zip;

    /// <summary>整合包版本（写进 mrpack 的 versionId；不是 MC 版本）。</summary>
    public string PackVersion { get; set; } = string.Empty;

    public ExportSelection Selection { get; set; } = new();

    public static string FileFor(InstanceInfo instance) => Path.Combine(instance.Dir, "CMC", "export.json");

    public static ExportConfig Load(InstanceInfo instance, Action<string>? log = null)
    {
        var config = new ExportConfig { PackVersion = DefaultPackVersion(instance) };
        var file = FileFor(instance);
        if (!File.Exists(file)) return config;

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            if (node is null) return config;

            var format = (node["format"]?.GetValue<string>() ?? "zip").Trim();
            config.Format = string.Equals(format, "mrpack", StringComparison.OrdinalIgnoreCase) ? ExportFormat.Mrpack : ExportFormat.Zip;
            config.PackVersion = node["version"]?.GetValue<string>() is { Length: > 0 } version ? version : config.PackVersion;

            // 兼容两种写法：selection 嵌套，或勾选直接铺在根上
            var selection = node["selection"] as JsonObject ?? node;
            var target = config.Selection;
            target.Mods = Flag(selection, "mods", target.Mods);
            target.ModData = Flag(selection, "modData", target.ModData);
            target.Config = Flag(selection, "config", target.Config);
            target.Tacz = Flag(selection, "tacz", target.Tacz);
            target.Maps = Flag(selection, "maps", target.Maps);
            target.Jei = Flag(selection, "jei", target.Jei);
            target.Patchouli = Flag(selection, "patchouli", target.Patchouli);
            target.Options = Flag(selection, "options", target.Options);
            target.Servers = Flag(selection, "servers", target.Servers);
            target.Resourcepacks = Flag(selection, "resourcepacks", target.Resourcepacks);
            target.Shaderpacks = Flag(selection, "shaderpacks", target.Shaderpacks);
            target.Screenshots = Flag(selection, "screenshots", target.Screenshots);
            target.Structures = Flag(selection, "structures", target.Structures);
            target.Saves = Flag(selection, "saves", target.Saves);
            target.Icon = Flag(selection, "icon", target.Icon);
            target.BundleAll = Flag(selection, "bundleAll", target.BundleAll);
            target.OnlyModrinth = Flag(selection, "onlyModrinth", target.OnlyModrinth);
            target.ResourcepackPicks = Picks(selection, "resourcepackPicks");
            target.ShaderpackPicks = Picks(selection, "shaderpackPicks");
            return config;
        }
        catch (Exception error)
        {
            log?.Invoke("读取 export.json 失败（改用默认勾选）：" + error.Message);
            return config;
        }
    }

    public void Save(InstanceInfo instance)
    {
        var folder = Path.Combine(instance.Dir, "CMC");
        Directory.CreateDirectory(folder);

        var selection = new JsonObject
        {
            ["mods"] = Selection.Mods,
            ["modData"] = Selection.ModData,
            ["config"] = Selection.Config,
            ["tacz"] = Selection.Tacz,
            ["maps"] = Selection.Maps,
            ["jei"] = Selection.Jei,
            ["patchouli"] = Selection.Patchouli,
            ["options"] = Selection.Options,
            ["servers"] = Selection.Servers,
            ["resourcepacks"] = Selection.Resourcepacks,
            ["shaderpacks"] = Selection.Shaderpacks,
            ["screenshots"] = Selection.Screenshots,
            ["structures"] = Selection.Structures,
            ["saves"] = Selection.Saves,
            ["icon"] = Selection.Icon,
            ["bundleAll"] = Selection.BundleAll,
            ["onlyModrinth"] = Selection.OnlyModrinth,
            ["resourcepackPicks"] = ToArray(Selection.ResourcepackPicks),
            ["shaderpackPicks"] = ToArray(Selection.ShaderpackPicks)
        };

        var root = new JsonObject
        {
            ["version"] = PackVersion,
            ["format"] = Format == ExportFormat.Mrpack ? "mrpack" : "zip",
            ["selection"] = selection
        };

        var text = root.ToJsonString(JsonOptions);
        var file = FileFor(instance);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, text + "\n", new UTF8Encoding(false));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>整合包版本默认值：从实例名 / ID 里抓最后一个 0.3.377.30 这样的版本号。</summary>
    public static string DefaultPackVersion(InstanceInfo instance)
    {
        foreach (var text in new[] { instance.Name, instance.Id })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var matches = System.Text.RegularExpressions.Regex.Matches(text, @"\d+(?:\.\d+)+");
            if (matches.Count > 0) return matches[^1].Value;
        }
        return "1.0.0";
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 显式给 resolver：否则 JsonNode.ToJsonString 第二次用同一个实例时
        // 会抛「must specify a TypeInfoResolver setting before being marked as read-only」
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }

    private static bool Flag(JsonObject node, string key, bool fallback)
    {
        if (node[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<bool>(out var flag)) return flag;
        return fallback;
    }

    private static List<string> Picks(JsonObject node, string key)
    {
        var list = new List<string>();
        if (node[key] is not JsonArray array) return list;
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0) list.Add(text);
        }
        return list;
    }
}

public sealed class ExportResult
{
    public string FilePath { get; init; } = string.Empty;

    public long Bytes { get; init; }

    public int Files { get; init; }

    /// <summary>Modrinth 里查到并写进 files 的 Mod 数量（只有 mrpack 有意义）。</summary>
    public int Linked { get; init; }

    /// <summary>直接打进包里的 Mod 数量。</summary>
    public int Bundled { get; init; }

    public int SkippedDisabled { get; init; }
}

/// <summary>
/// 导出整合包（对齐旧版 <c>src/main/core/modpackExport.ts</c>）。
///
/// 两种格式：
/// <list type="bullet">
///   <item><b>zip</b>：根目录直接是 mods/、config/、options.txt…，解压进 .minecraft 即用；</item>
///   <item><b>mrpack</b>：Modrinth 规范，overrides/ + modrinth.index.json。注意其中的
///     <c>versionId</c> 必须是**整合包版本**，MC 版本写在 <c>dependencies.minecraft</c>——
///     旧版写错这一处，导入端会把整合包显示成 1.20.1。</item>
/// </list>
/// 大文件压缩全部在后台线程跑，UI 只收进度文本。
/// </summary>
public static class ModpackExport
{
    private const string UserAgent = "CMC-Launcher/0.2 (cmc-avalonia modpack export)";
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>后台导出，返回结果；进度用 <paramref name="progress"/> 报到 UI。</summary>
    public static Task<ExportResult> ExportAsync(
        CmcPaths paths,
        InstanceInfo instance,
        ExportFormat format,
        string packVersion,
        ExportSelection selection,
        string targetPath,
        IProgress<string>? progress = null,
        CancellationToken token = default) =>
        Task.Run(() =>
        {
            try
            {
                return Export(paths, instance, format, packVersion, selection, targetPath, progress, token);
            }
            catch
            {
                // 失败时不要留下半个包（可能是几百 MB 的残包）
                try
                {
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                }
                catch { }
                throw;
            }
        }, token);

    private static ExportResult Export(
        CmcPaths paths,
        InstanceInfo instance,
        ExportFormat format,
        string packVersion,
        ExportSelection selection,
        string targetPath,
        IProgress<string>? progress,
        CancellationToken token)
    {
        var gameDir = instance.GameDir(paths);
        var isMrpack = format == ExportFormat.Mrpack;
        var prefix = isMrpack ? "overrides/" : string.Empty;

        progress?.Report("正在收集文件…");
        var sources = new List<SourceItem>();
        var skippedDisabled = 0;

        if (selection.Mods)
        {
            CollectDirectory(Path.Combine(gameDir, "mods"), prefix + "mods/", sources, ref skippedDisabled,
                file => file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
        }

        if (selection.ModData)
        {
            foreach (var folder in new[] { "kubejs", "scripts", "defaultconfigs" })
            {
                CollectDirectory(Path.Combine(gameDir, folder), prefix + folder + "/", sources, ref skippedDisabled);
            }
        }

        if (selection.Config) CollectDirectory(Path.Combine(gameDir, "config"), prefix + "config/", sources, ref skippedDisabled);
        if (selection.Jei) CollectDirectory(Path.Combine(gameDir, "config", "jei"), prefix + "config/jei/", sources, ref skippedDisabled);
        if (selection.Tacz) CollectDirectory(Path.Combine(gameDir, "tacz"), prefix + "tacz/", sources, ref skippedDisabled);
        if (selection.Maps)
        {
            foreach (var folder in new[] { "XaeroWorldMap", "XaeroWaypoints", "journeymap", "xaero" })
            {
                CollectDirectory(Path.Combine(gameDir, folder), prefix + folder + "/", sources, ref skippedDisabled);
            }
        }

        if (selection.Patchouli) AddFile(Path.Combine(gameDir, "patchouli_data.json"), prefix + "patchouli_data.json", sources);
        if (selection.Options) AddFile(Path.Combine(gameDir, "options.txt"), prefix + "options.txt", sources);
        if (selection.Servers) AddFile(Path.Combine(gameDir, "servers.dat"), prefix + "servers.dat", sources);
        if (selection.Icon) AddFile(Path.Combine(gameDir, "icon.png"), prefix + "icon.png", sources);
        if (selection.Screenshots) CollectDirectory(Path.Combine(gameDir, "screenshots"), prefix + "screenshots/", sources, ref skippedDisabled);
        if (selection.Structures) CollectDirectory(Path.Combine(gameDir, "schematics"), prefix + "schematics/", sources, ref skippedDisabled);
        if (selection.Saves) CollectDirectory(Path.Combine(gameDir, "saves"), prefix + "saves/", sources, ref skippedDisabled);

        if (selection.Resourcepacks)
        {
            CollectPicked(Path.Combine(gameDir, "resourcepacks"), prefix + "resourcepacks/", selection.ResourcepackPicks, sources, ref skippedDisabled);
        }
        if (selection.Shaderpacks)
        {
            CollectPicked(Path.Combine(gameDir, "shaderpacks"), prefix + "shaderpacks/", selection.ShaderpackPicks, sources, ref skippedDisabled);
        }

        token.ThrowIfCancellationRequested();
        progress?.Report($"共 {sources.Count} 个文件，开始打包…");

        var modFiles = sources.Where(item => item.ArchivePath.StartsWith(prefix + "mods/", StringComparison.Ordinal)).ToList();
        var linked = 0;
        var bundled = 0;
        var index = new List<(SourceItem Source, ModrinthMatch? Match)>();

        ModrinthLookup lookup = new(new Dictionary<string, ModrinthMatch>(StringComparer.OrdinalIgnoreCase), false);
        if (isMrpack && modFiles.Count > 0 && !selection.BundleAll)
        {
            progress?.Report($"正在向 Modrinth 查询 {modFiles.Count} 个 Mod…");
            lookup = LookupModsAsync(modFiles).GetAwaiter().GetResult();
            if (!lookup.Ok) progress?.Report("Modrinth 查询失败，Mod 将全部打包进 overrides/");
        }

        foreach (var item in sources)
        {
            var isMod = item.ArchivePath.StartsWith(prefix + "mods/", StringComparison.Ordinal);
            ModrinthMatch? match = null;
            if (isMrpack && isMod && !selection.BundleAll && lookup.Matches.TryGetValue(item.ArchivePath, out var found)) match = found;

            if (isMrpack && isMod && !selection.BundleAll)
            {
                if (match is not null)
                {
                    linked += 1;
                    index.Add((item, match));
                    continue;
                }

                if (selection.OnlyModrinth)
                {
                    // 只收 Modrinth 上查得到的：查不到的直接不进包
                    continue;
                }
            }

            if (isMod) bundled += 1;
            index.Add((item, null));
        }

        var files = new List<SourceItem>();
        var modrinthEntries = new List<ModrinthMatch>();
        foreach (var pair in index)
        {
            if (pair.Match is not null)
            {
                modrinthEntries.Add(pair.Match);
            }
            else
            {
                files.Add(pair.Source);
            }
        }

        // 目标目录可能不存在（用户在保存对话框里直接输入的新目录）
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (File.Exists(targetPath)) File.Delete(targetPath);

        var written = 0;
        long bytes = 0;
        using (var stream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var item in files)
            {
                token.ThrowIfCancellationRequested();
                var entry = archive.CreateEntry(item.ArchivePath, CompressionLevel.Optimal);
                using (var output = entry.Open())
                using (var input = File.OpenRead(item.FullPath))
                {
                    input.CopyTo(output);
                }
                bytes += item.Size;
                written += 1;
                if (written % 40 == 0) progress?.Report($"已写入 {written}/{files.Count} 个文件…");
            }

            if (isMrpack)
            {
                var manifest = BuildManifest(instance, packVersion, modrinthEntries);
                var entry = archive.CreateEntry("modrinth.index.json", CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(manifest);
            }
        }

        var finalBytes = new FileInfo(targetPath).Length;
        return new ExportResult
        {
            FilePath = targetPath,
            Bytes = finalBytes,
            Files = written,
            Linked = linked,
            Bundled = bundled,
            SkippedDisabled = skippedDisabled
        };
    }

    private static string StripOverridesPrefix(string path) =>
        path.StartsWith("overrides/", StringComparison.Ordinal) ? path["overrides/".Length..] : path;

    private static string BuildManifest(InstanceInfo instance, string packVersion, IReadOnlyList<ModrinthMatch> mods)
    {
        var files = new JsonArray();
        foreach (var mod in mods)
        {
            var hashes = new JsonObject { ["sha1"] = mod.Sha1 };
            if (!string.IsNullOrEmpty(mod.Sha512)) hashes["sha512"] = mod.Sha512;

            var downloads = new JsonArray();
            if (!string.IsNullOrEmpty(mod.Url)) downloads.Add(mod.Url);

            files.Add(new JsonObject
            {
                // Modrinth 规范里 path 是相对 .minecraft 的目标路径，不能带 overrides/ 前缀
                ["path"] = StripOverridesPrefix(mod.Path),
                ["hashes"] = hashes,
                ["downloads"] = downloads,
                ["fileSize"] = mod.FileSize
            });
        }

        var dependencies = new JsonObject { ["minecraft"] = instance.McVersion };
        var loader = (instance.Loader ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(instance.LoaderVersion) && loader.Length > 0)
        {
            var key = loader switch
            {
                "fabric" => "fabric-loader",
                "quilt" => "quilt-loader",
                "neoforge" => "neoforge",
                "forge" => "forge",
                _ => loader
            };
            dependencies[key] = instance.LoaderVersion;
        }

        var root = new JsonObject
        {
            ["formatVersion"] = 1,
            ["game"] = "minecraft",
            // 铁律：versionId 是整合包版本，不是 MC 版本
            ["versionId"] = string.IsNullOrWhiteSpace(packVersion) ? "1.0.0" : packVersion,
            ["name"] = instance.Name,
            ["summary"] = instance.Name + " · 由 CMC 启动器导出",
            ["files"] = files,
            ["dependencies"] = dependencies
        };

        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        }) + "\n";
    }

    /// <summary>一件要写进包里的东西。</summary>
    private sealed record SourceItem(string FullPath, string ArchivePath, long Size);

    private sealed record ModrinthMatch(string Path, string Sha1, string Sha512, string Url, long FileSize);

    private sealed record ModrinthLookup(Dictionary<string, ModrinthMatch> Matches, bool Ok);

    private static async Task<ModrinthLookup> LookupModsAsync(IReadOnlyList<SourceItem> mods)
    {
        var bySha1 = new Dictionary<string, SourceItem>(StringComparer.OrdinalIgnoreCase);
        var sha512ByPath = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var mod in mods)
        {
            try
            {
                using var sha1 = SHA1.Create();
                using var sha512 = SHA512.Create();
                await using var stream = File.OpenRead(mod.FullPath);
                var hash1 = await sha1.ComputeHashAsync(stream);
                stream.Position = 0;
                var hash2 = await sha512.ComputeHashAsync(stream);
                var key = Convert.ToHexString(hash1).ToLowerInvariant();
                bySha1[key] = mod;
                sha512ByPath[mod.ArchivePath] = Convert.ToHexString(hash2).ToLowerInvariant();
            }
            catch (Exception)
            {
                // 单个文件读失败就跳过（别的 Mod 还能查）
            }
        }

        if (bySha1.Count == 0) return new ModrinthLookup(new Dictionary<string, ModrinthMatch>(), false);

        try
        {
            var payload = new JsonObject
            {
                ["hashes"] = new JsonArray(bySha1.Keys.Select(key => (JsonNode)JsonValue.Create(key)!).ToArray()),
                ["algorithm"] = "sha1"
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.modrinth.com/v2/version_files")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var root = JsonNode.Parse(text) as JsonObject;
            var matches = new Dictionary<string, ModrinthMatch>(StringComparer.OrdinalIgnoreCase);
            if (root is null) return new ModrinthLookup(matches, true);

            foreach (var pair in root)
            {
                if (!bySha1.TryGetValue(pair.Key, out var source)) continue;
                if (pair.Value is not JsonObject version) continue;

                // 一个版本可能有多个文件（比如 sources jar），取 primary 或第一个
                JsonObject? picked = null;
                if (version["files"] is JsonArray fileArray)
                {
                    foreach (var file in fileArray)
                    {
                        if (file is not JsonObject node) continue;
                        if (node["primary"]?.GetValue<bool>() == true) { picked = node; break; }
                        picked ??= node;
                    }
                }
                if (picked is null) continue;

                var url = picked["url"]?.GetValue<string>() ?? string.Empty;
                var size = picked["size"]?.GetValue<long>() ?? source.Size;
                matches[source.ArchivePath] = new ModrinthMatch(
                    source.ArchivePath,
                    pair.Key,
                    sha512ByPath.TryGetValue(source.ArchivePath, out var sha512) ? sha512 : string.Empty,
                    url,
                    size);
            }

            return new ModrinthLookup(matches, true);
        }
        catch (Exception)
        {
            // 离线 / 限流 / 500：按「一个都查不到」处理，全部打进 overrides/
            return new ModrinthLookup(new Dictionary<string, ModrinthMatch>(), false);
        }
    }

    private static void CollectDirectory(
        string directory,
        string archivePrefix,
        List<SourceItem> sources,
        ref int skippedDisabled,
        Func<string, bool>? filter = null)
    {
        if (!Directory.Exists(directory)) return;

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            {
                skippedDisabled += 1;
                continue;
            }
            if (filter is not null && !filter(name)) continue;

            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            AddFile(file, archivePrefix + relative, sources);
        }
    }

    private static void CollectPicked(
        string directory,
        string archivePrefix,
        IReadOnlyList<string> picks,
        List<SourceItem> sources,
        ref int skippedDisabled)
    {
        if (!Directory.Exists(directory)) return;

        // 空 picks = 全选；非空时只收列出的条目（目录里的子项也一并收）
        var all = picks.Count == 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(entry);
            if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) continue;
            if (!all && !picks.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;

            if (Directory.Exists(entry))
            {
                CollectDirectory(entry, archivePrefix + name + "/", sources, ref skippedDisabled);
            }
            else
            {
                AddFile(entry, archivePrefix + name, sources);
            }
        }
    }

    private static void AddFile(string file, string archivePath, List<SourceItem> sources)
    {
        try
        {
            if (!File.Exists(file)) return;
            var info = new FileInfo(file);
            sources.Add(new SourceItem(file, archivePath, info.Length));
        }
        catch (Exception)
        {
            // 单个文件读不到就跳过
        }
    }

    /// <summary>把字节数格式化成「12.3 MB」，日志里用。</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit += 1;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    /// <summary>导出前粗算体积（UI 上显示「约 xx MB」，避免用户导出完才发现 2GB）。</summary>
    public static long EstimateBytes(CmcPaths paths, InstanceInfo instance, ExportSelection selection)
    {
        var gameDir = instance.GameDir(paths);
        long total = 0;

        void Add(string dir, Func<string, bool>? filter = null)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) continue;
                    if (filter is not null && !filter(name)) continue;
                    total += new FileInfo(file).Length;
                }
            }
            catch (Exception)
            {
                // 估不出来就少算，不影响导出
            }
        }

        void AddFile(string file)
        {
            try
            {
                if (File.Exists(file)) total += new FileInfo(file).Length;
            }
            catch (Exception)
            {
                // 忽略
            }
        }

        if (selection.Mods) Add(Path.Combine(gameDir, "mods"), name => name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
        if (selection.ModData)
        {
            foreach (var folder in new[] { "kubejs", "scripts", "defaultconfigs" }) Add(Path.Combine(gameDir, folder));
        }
        if (selection.Config) Add(Path.Combine(gameDir, "config"));
        if (selection.Tacz) Add(Path.Combine(gameDir, "tacz"));
        if (selection.Maps)
        {
            foreach (var folder in new[] { "XaeroWorldMap", "XaeroWaypoints", "journeymap", "xaero" }) Add(Path.Combine(gameDir, folder));
        }
        if (selection.Screenshots) Add(Path.Combine(gameDir, "screenshots"));
        if (selection.Structures) Add(Path.Combine(gameDir, "schematics"));
        if (selection.Saves) Add(Path.Combine(gameDir, "saves"));
        if (selection.Resourcepacks) Add(Path.Combine(gameDir, "resourcepacks"));
        if (selection.Shaderpacks) Add(Path.Combine(gameDir, "shaderpacks"));
        if (selection.Options) AddFile(Path.Combine(gameDir, "options.txt"));
        if (selection.Servers) AddFile(Path.Combine(gameDir, "servers.dat"));
        if (selection.Icon) AddFile(Path.Combine(gameDir, "icon.png"));
        return total;
    }
}
