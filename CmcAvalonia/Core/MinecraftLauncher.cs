using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CmcAvalonia.Core;

/// <summary>
/// Minimal Minecraft launch pipeline: merge inheritsFrom, build classpath,
/// extract natives, expand argument templates and spawn java.
/// Covers vanilla 1.13+ and modern Forge/NeoForge jsons (both use "arguments").
/// </summary>
public sealed class MinecraftLauncher
{
    private static readonly Regex Token = new(@"\$\{[^}]+\}", RegexOptions.Compiled);

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;

    public MinecraftLauncher(CmcPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    public sealed class LaunchResult
    {
        public int ExitCode { get; init; }
        public string Command { get; init; } = string.Empty;
    }

    public string? FindJava(InstanceInfo instance, CmcSettings settings)
    {
        var candidates = new List<string?>
        {
            instance.JavaPath,
            settings.JavaPath,
            Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } home ? Path.Combine(home, "bin", "java.exe") : null
        };

        if (instance.McVersion is { Length: > 0 })
        {
            // the Electron launcher keeps downloaded runtimes under CMC/jdk
            var jdkRoot = Path.Combine(_paths.DataDir, "jdk");
            if (Directory.Exists(jdkRoot)) candidates.AddRange(FindJavaUnder(jdkRoot));
        }

        candidates.AddRange(FindJavaUnder(@"C:\Program Files\Java"));
        candidates.AddRange(FindJavaUnder(@"C:\Program Files\Eclipse Adoptium"));
        candidates.AddRange(FindJavaUnder(@"C:\Program Files\Microsoft"));
        candidates.AddRange(FindJavaUnder(@"G:\java"));

        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    private static IEnumerable<string> FindJavaUnder(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "java.exe", SearchOption.AllDirectories).Take(40))
        {
            yield return file;
        }
    }

    public LaunchResult Launch(InstanceInfo instance, CmcSettings settings, AccountInfo? account)
    {
        var meta = LoadMerged(instance);
        var java = FindJava(instance, settings) ?? throw new InvalidOperationException("没有找到 Java 运行时。可在版本设置里指定 java.exe 路径。");
        _log($"Java: {java}");

        var nativesDir = Path.Combine(instance.Dir, "natives");
        Directory.CreateDirectory(nativesDir);

        var classpath = BuildClasspath(meta, nativesDir);
        _log($"classpath 条目: {classpath.Count}");

        var gameDir = instance.GameDir(_paths);
        Directory.CreateDirectory(gameDir);

        var memoryMb = instance.MemoryMb ?? settings.MemoryMb;
        var width = instance.Width ?? settings.WindowWidth;
        var height = instance.Height ?? settings.WindowHeight;

        var name = string.IsNullOrWhiteSpace(account?.Name) ? "Player" : account!.Name;
        var uuid = string.IsNullOrWhiteSpace(account?.Uuid) ? Accounts.OfflineUuid(name) : account!.Uuid;
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = name,
            ["version_name"] = meta.Id,
            ["game_directory"] = gameDir,
            ["assets_root"] = _paths.AssetsDir,
            ["assets_index_name"] = meta.AssetIndexId ?? "legacy",
            ["auth_uuid"] = uuid.Replace("-", string.Empty),
            ["auth_access_token"] = "0",
            ["auth_session"] = "0",
            ["user_type"] = "legacy",
            ["version_type"] = string.IsNullOrWhiteSpace(meta.Type) ? "release" : meta.Type,
            ["user_properties"] = "{}",
            ["clientid"] = "0",
            ["auth_xuid"] = "0",
            ["library_directory"] = _paths.LibrariesDir,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["classpath"] = string.Join(Path.PathSeparator, classpath),
            ["natives_directory"] = nativesDir,
            ["resolution_width"] = width.ToString(),
            ["resolution_height"] = height.ToString(),
            ["launcher_name"] = "CMC.Avalonia",
            ["launcher_version"] = "0.1.0"
        };

        var argList = new List<string>
        {
            $"-Xmx{memoryMb}M",
            $"-Djava.library.path={nativesDir}",
            "-Dfile.encoding=UTF-8",
            "-Dminecraft.launcher.brand=CMC.Avalonia",
            "-Dminecraft.launcher.version=0.1.0"
        };

        if (!string.IsNullOrWhiteSpace(settings.JvmArgs)) argList.AddRange(SplitArgs(settings.JvmArgs));
        if (!string.IsNullOrWhiteSpace(instance.JvmArgs)) argList.AddRange(SplitArgs(instance.JvmArgs));

        // Forge already puts "-cp <huge classpath>" into arguments.jvm; drop that pair and
        // add our own classpath, otherwise the literal path string is parsed as the main class.
        var expandedJvm = ExpandArguments(meta.JvmArgs, values);
        var classpathText = string.Join(Path.PathSeparator, classpath);
        for (var i = 0; i < expandedJvm.Count; i += 1)
        {
            var jvmArg = expandedJvm[i];
            if (jvmArg is "-cp" or "-classpath")
            {
                i += 1;
                continue;
            }
            if (jvmArg.StartsWith("-Djava.class.path=", StringComparison.Ordinal)) continue;
            if (string.Equals(jvmArg, classpathText, StringComparison.Ordinal)) continue;
            if (jvmArg is "-classpath" or "") continue;
            argList.Add(jvmArg);
        }

        if (!argList.Any(arg => arg.StartsWith("-cp", StringComparison.Ordinal) || arg.StartsWith("-classpath", StringComparison.Ordinal)))
        {
            argList.Add("-cp");
            argList.Add(string.Join(Path.PathSeparator, classpath));
        }

        argList.Add(meta.MainClass ?? "net.minecraft.client.main.Main");

        var gameArgs = ExpandArguments(meta.GameArgs, values);
        if (gameArgs.Count == 0 && !string.IsNullOrWhiteSpace(meta.MinecraftArguments))
        {
            gameArgs = ExpandTemplate(meta.MinecraftArguments, values).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        if (!gameArgs.Contains("--gameDir")) gameArgs.AddRange(new[] { "--gameDir", gameDir });
        if (!gameArgs.Contains("--assetsDir")) gameArgs.AddRange(new[] { "--assetsDir", _paths.AssetsDir });
        if (!gameArgs.Contains("--assetIndex")) gameArgs.AddRange(new[] { "--assetIndex", meta.AssetIndexId ?? "legacy" });
        if (!gameArgs.Contains("--width") && width > 0) gameArgs.AddRange(new[] { "--width", width.ToString() });
        if (!gameArgs.Contains("--height") && height > 0) gameArgs.AddRange(new[] { "--height", height.ToString() });
        if (!string.IsNullOrWhiteSpace(instance.GameArgs)) gameArgs.AddRange(SplitArgs(instance.GameArgs));

        argList.AddRange(gameArgs);

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in argList) startInfo.ArgumentList.Add(arg);

        _log($"工作目录: {gameDir}");
        _log("正在启动: " + Path.GetFileName(java) + " " + string.Join(' ', argList.Take(6)) + " …");

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) _log(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();

        _log($"进程已退出，退出码 {process.ExitCode}");
        return new LaunchResult { ExitCode = process.ExitCode, Command = startInfo.FileName };
    }

    // ---- version json merge -------------------------------------------------

    private sealed class MergedMeta
    {
        public string Id = string.Empty;
        public string? MainClass;
        public string? AssetIndexId;
        public string? Type;
        public string? MinecraftArguments;
        public List<JsonObject> Libraries = new();
        public List<JsonNode> GameArgs = new();
        public List<JsonNode> JvmArgs = new();
        public List<string> ChainIds = new();
    }

    private MergedMeta LoadMerged(InstanceInfo instance)
    {
        var merged = new MergedMeta { Id = instance.Id };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = instance.Id;

        for (var depth = 0; depth < 6 && !string.IsNullOrWhiteSpace(current); depth += 1)
        {
            var file = Path.Combine(_paths.VersionsDir, current, current + ".json");
            if (!File.Exists(file)) break;
            var node = JsonNode.Parse(File.ReadAllText(file))?.AsObject();
            if (node is null) break;
            merged.ChainIds.Add(current);

            merged.MainClass ??= node["mainClass"]?.GetValue<string>();
            merged.Type ??= node["type"]?.GetValue<string>();
            merged.MinecraftArguments ??= node["minecraftArguments"]?.GetValue<string>();
            merged.AssetIndexId ??= (node["assetIndex"] as JsonObject)?["id"]?.GetValue<string>();

            if (node["libraries"] is JsonArray libs)
            {
                foreach (var lib in libs.OfType<JsonObject>())
                {
                    var name = lib["name"]?.GetValue<string>() ?? string.Empty;
                    if (name.Length == 0 || !seen.Add(name)) continue;
                    merged.Libraries.Add(lib);
                }
            }

            if (node["arguments"] is JsonObject args)
            {
                if (args["game"] is JsonArray game) merged.GameArgs.AddRange(game.Select(item => item!.DeepClone()));
                if (args["jvm"] is JsonArray jvm) merged.JvmArgs.AddRange(jvm.Select(item => item!.DeepClone()));
            }

            current = string.IsNullOrWhiteSpace(current) ? string.Empty : node["inheritsFrom"]?.GetValue<string>();
            if (current is null) break;
        }

        return merged;
    }

    private List<string> BuildClasspath(MergedMeta meta, string nativesDir)
    {
        var entries = new List<string>();
        foreach (var lib in meta.Libraries)
        {
            if (!Allowed(lib["rules"] as JsonArray)) continue;
            var name = lib["name"]?.GetValue<string>() ?? string.Empty;
            var path = (lib["downloads"] as JsonObject)?["artifact"] is JsonObject artifact
                ? artifact["path"]?.GetValue<string>()
                : MavenPath(name);

            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.Combine(_paths.LibrariesDir, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) continue;

            if (name.Contains(":natives-", StringComparison.OrdinalIgnoreCase))
            {
                ExtractNatives(full, nativesDir);
                continue;
            }

            // legacy natives (1.12 and older) live in classifiers
            if (lib["downloads"] is JsonObject downloads && downloads["classifiers"] is JsonObject classifiers)
            {
                var key = OS == "windows" ? "natives-windows" : "natives-linux";
                if (classifiers[key] is JsonObject classifier && classifier["path"]?.GetValue<string>() is { Length: > 0 } classifierPath)
                {
                    var nativeFile = Path.Combine(_paths.LibrariesDir, classifierPath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(nativeFile)) ExtractNatives(nativeFile, nativesDir);
                }
                continue;
            }

            entries.Add(full);
        }

        // The game jar may live in the instance folder or in the inherited vanilla folder.
        var jar = new[] { meta.Id }
            .Concat(meta.ChainIds)
            .Select(id => Path.Combine(_paths.VersionsDir, id, id + ".jar"))
            .FirstOrDefault(File.Exists);
        if (jar is not null) entries.Add(jar);
        return entries;
    }

    private static void ExtractNatives(string jarFile, string nativesDir)
    {
        try
        {
            Directory.CreateDirectory(nativesDir);
            using var archive = ZipFile.OpenRead(jarFile);
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(nativesDir, Path.GetFileName(entry.FullName));
                if (File.Exists(target)) continue;
                entry.ExtractToFile(target, overwrite: true);
            }
        }
        catch
        {
            // a broken native jar should not abort the whole launch; java will say what is missing
        }
    }

    private static bool Allowed(JsonArray? rules)
    {
        if (rules is null || rules.Count == 0) return true;
        var allowed = false;
        foreach (var rule in rules.OfType<JsonObject>())
        {
            var action = rule["action"]?.GetValue<string>() ?? "allow";
            var os = rule["os"] as JsonObject;
            if (os is null)
            {
                allowed = action == "allow";
                continue;
            }

            var osName = os["name"]?.GetValue<string>();
            var matches = osName switch
            {
                null => true,
                "osx" => false,
                _ => string.Equals(osName, OS, StringComparison.OrdinalIgnoreCase)
            };

            if (matches) allowed = action == "allow";
        }
        return allowed;
    }

    private static string OS =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";

    private static string? MavenPath(string name)
    {
        var parts = name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : string.Empty;
        var ext = parts.Length > 4 ? parts[4] : "jar";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.{ext}";
    }

    private static List<string> ExpandArguments(List<JsonNode> nodes, Dictionary<string, string> values)
    {
        var result = new List<string>();
        foreach (var node in nodes)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                result.Add(ExpandTemplate(text, values));
                continue;
            }

            if (node is not JsonObject obj) continue;
            if (!Allowed(obj["rules"] as JsonArray)) continue;

            if (obj["value"] is JsonValue single && single.TryGetValue<string>(out var one))
            {
                result.Add(ExpandTemplate(one, values));
            }
            else if (obj["value"] is JsonArray many)
            {
                foreach (var item in many.OfType<JsonValue>())
                {
                    if (item.TryGetValue<string>(out var piece)) result.Add(ExpandTemplate(piece, values));
                }
            }
        }
        return result;
    }

    private static string ExpandTemplate(string text, Dictionary<string, string> values) =>
        Token.Replace(text, match => values.TryGetValue(match.Value[2..^1], out var replacement) ? replacement : match.Value);

    private static IEnumerable<string> SplitArgs(string raw)
    {
        foreach (Match match in Regex.Matches(raw, "\"([^\"]*)\"|(\\S+)"))
        {
            yield return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        }
    }
}
