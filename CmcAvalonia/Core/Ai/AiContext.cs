using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Mods;

namespace CmcAvalonia.Core.Ai;

/// <summary>上下文里的单条 Mod 信息（最多 300 条）。</summary>
public sealed record ModBrief(string Name, string Version, string FileName, bool Enabled);

/// <summary>
/// 一次崩溃的完整上下文。字段对齐旧版 CMC 的崩溃上下文（ai/context.ts），
/// 但结构做了扁平化，方便 <see cref="AiPrompt.Build"/> 拼提示词。
/// </summary>
public sealed class AiContext
{
    public required CrashDetection Crash { get; init; }
    public required InstanceInfo Instance { get; init; }
    public required LaunchOptions Options { get; init; }
    public required string JavaPath { get; init; }
    public required string JavaVersion { get; init; }
    public required string GameDirPath { get; init; }
    public required string LauncherLogPath { get; init; }
    public required string LatestLogPath { get; init; }
    public required IReadOnlyList<string> LauncherLogLines { get; init; }
    public required IReadOnlyList<string> LatestLogLines { get; init; }
    public required IReadOnlyList<ModBrief> Mods { get; init; }
    public required string LauncherVersion { get; init; }
    public required string CollectedAt { get; init; }

    /// <summary>采集说明（旧版 context.md 的「## 采集说明」）。</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    public JsonObject ToJson()
    {
        var mods = new JsonArray();
        foreach (var mod in Mods)
        {
            mods.Add(new JsonObject
            {
                ["name"] = mod.Name,
                ["version"] = mod.Version,
                ["fileName"] = mod.FileName,
                ["enabled"] = mod.Enabled,
            });
        }

        var logs = new JsonObject
        {
            ["launcherLog"] = new JsonObject
            {
                ["path"] = LauncherLogPath,
                ["lines"] = ToArray(LauncherLogLines),
            },
            ["latestLog"] = new JsonObject
            {
                ["path"] = LatestLogPath,
                ["lines"] = ToArray(LatestLogLines),
            },
            ["gameStdout"] = ToArray(Crash.RecentLines),
        };

        var notes = new JsonArray();
        foreach (var note in Notes) notes.Add(note);

        return new JsonObject
        {
            ["createdAt"] = CollectedAt,
            ["launcherVersion"] = LauncherVersion,
            ["version"] = new JsonObject
            {
                ["id"] = Instance.Id,
                ["name"] = Instance.Name,
                ["mcVersion"] = Instance.McVersion,
                ["loader"] = Instance.Loader,
                ["loaderVersion"] = Instance.LoaderVersion,
                ["gameDir"] = GameDirPath,
                ["isolated"] = Instance.Isolated,
            },
            ["memory"] = new JsonObject
            {
                ["mb"] = Options.MemoryMb,
                ["source"] = Options.MemorySource,
            },
            ["java"] = new JsonObject
            {
                ["path"] = JavaPath,
                ["version"] = JavaVersion,
            },
            ["window"] = new JsonObject
            {
                ["mode"] = Options.Window.Mode.ToString().ToLowerInvariant(),
                ["width"] = Options.Window.Width,
                ["height"] = Options.Window.Height,
            },
            ["jvmArgs"] = ToArray(Options.UserJvmArgs),
            ["exit"] = new JsonObject
            {
                ["code"] = Crash.ExitCode,
                ["seconds"] = Math.Round(Crash.Seconds, 1),
                ["detectedAt"] = Crash.DetectedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                ["type"] = Crash.Kind,
                ["typeLabel"] = Crash.KindLabel,
                ["hint"] = Crash.Hint,
                ["sawStopping"] = Crash.SawStopping,
            },
            ["mods"] = mods,
            ["logs"] = logs,
            ["notes"] = notes,
        };
    }

    /// <summary>渲染 context.md（旧版 renderContextMarkdown 的精简移植）。</summary>
    public string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine("# CMC 崩溃上下文");
        md.AppendLine();
        md.AppendLine($"- 生成时间：{CollectedAt}");
        md.AppendLine($"- 启动器版本：{LauncherVersion}");
        md.AppendLine($"- 实例：{Instance.Name}（{Instance.Id}）");
        md.AppendLine($"- Minecraft：{Instance.McVersion} · 加载器：{DescribeLoader()}");
        md.AppendLine($"- 内存：{Options.MemoryMb} MB（{Options.MemorySource}）");
        md.AppendLine($"- Java：{JavaVersion}（{JavaPath}）");
        md.AppendLine($"- 崩溃类型：{Crash.KindLabel}");
        md.AppendLine($"- 退出码：{Crash.ExitCode}，运行 {Crash.Seconds:0.0} 秒");
        if (!string.IsNullOrWhiteSpace(Crash.Hint)) md.AppendLine($"- 诊断提示：{Crash.Hint}");
        md.AppendLine();

        md.AppendLine("## 启动器日志（尾部）");
        md.AppendLine();
        md.AppendLine("```log");
        foreach (var line in LauncherLogLines) md.AppendLine(line);
        md.AppendLine("```");
        md.AppendLine();

        md.AppendLine("## 游戏日志（logs/latest.log 尾部）");
        md.AppendLine();
        md.AppendLine("```log");
        foreach (var line in LatestLogLines) md.AppendLine(line);
        md.AppendLine("```");
        md.AppendLine();

        md.AppendLine("## 游戏进程输出（stdout / stderr）");
        md.AppendLine();
        md.AppendLine("```log");
        foreach (var line in Crash.RecentLines) md.AppendLine(line);
        md.AppendLine("```");
        md.AppendLine();

        md.AppendLine($"## Mod 清单（{Mods.Count} 条，最多 300 条）");
        md.AppendLine();
        md.AppendLine("| Mod | 版本 | 文件 | 状态 |");
        md.AppendLine("| --- | --- | --- | --- |");
        foreach (var mod in Mods)
        {
            md.AppendLine($"| {Escape(mod.Name)} | {Escape(mod.Version)} | {Escape(mod.FileName)} | {(mod.Enabled ? "启用" : "禁用")} |");
        }

        md.AppendLine();
        md.AppendLine("## 采集说明");
        md.AppendLine();
        foreach (var note in Notes) md.AppendLine("- " + note);
        md.AppendLine("- 启动器日志来自 CMC/logs/latest.log，游戏日志来自实例目录的 logs/latest.log。");
        md.AppendLine("- 日志已做连续重复行去重；日志、路径都在本机生成，不会自动上传。");
        return md.ToString();
    }

    public string DescribeLoader() => Instance.Loader switch
    {
        "vanilla" or "" => "原版",
        "fabric" => $"Fabric {Instance.LoaderVersion}",
        "forge" => $"Forge {Instance.LoaderVersion}",
        "neoforge" => $"NeoForge {Instance.LoaderVersion}",
        "quilt" => $"Quilt {Instance.LoaderVersion}",
        _ => $"{Instance.Loader} {Instance.LoaderVersion}".Trim(),
    };

    private static JsonArray ToArray(IEnumerable<string> lines)
    {
        var array = new JsonArray();
        foreach (var line in lines) array.Add(line);
        return array;
    }

    private static string Escape(string text) => text.Replace("|", "\\|");
}

/// <summary>从磁盘采集崩溃上下文（日志尾部、Mod 列表、Java 版本）。</summary>
public static class AiContextCollector
{
    private const int TailReadBytes = 512 * 1024;
    private const int MaxMods = 300;

    public static AiContext Collect(CmcPaths paths, CrashDetection crash, int logLines)
    {
        var instance = crash.Instance;
        var settings = CmcSettings.Load(paths);
        LaunchOptions options;
        try { options = LaunchOptions.Load(paths, instance); }
        catch { options = LaunchOptions.Load(paths, instance, (0, 0)); }

        var gameDir = instance.GameDir(paths);
        var launcherLog = GameLog.For(paths).FilePath;
        var latestLog = Path.Combine(gameDir, "logs", "latest.log");

        var javaPath = string.Empty;
        var javaVersion = "未知";
        try
        {
            javaPath = new MinecraftLauncher(paths, _ => { }).FindJava(instance, settings) ?? string.Empty;
            javaVersion = ProbeJavaVersion(javaPath);
        }
        catch { /* 探不到 Java 不影响收集 */ }

        var mods = new List<ModBrief>();
        try
        {
            foreach (var mod in ModManager.Scan(instance, paths).Take(MaxMods))
            {
                mods.Add(new ModBrief(mod.Title, mod.Version, mod.FileName, mod.Enabled));
            }
        }
        catch { /* 读 mods 失败也继续 */ }

        return new AiContext
        {
            Crash = crash,
            Instance = instance,
            Options = options,
            JavaPath = javaPath,
            JavaVersion = javaVersion,
            GameDirPath = gameDir,
            LauncherLogPath = launcherLog,
            LatestLogPath = latestLog,
            LauncherLogLines = TailLines(launcherLog, logLines),
            LatestLogLines = TailLines(latestLog, logLines),
            Mods = mods,
            LauncherVersion = typeof(AiContextCollector).Assembly.GetName().Version?.ToString() ?? "0.2",
            CollectedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Notes = new[]
            {
                $"日志各取最近 {logLines} 行（去重连续重复行）",
                $"Mod 清单 {mods.Count} 条，只含名称 / 版本 / 文件名 / 启用状态",
            },
        };
    }

    /// <summary>读文件尾部若干行并去掉连续重复行。</summary>
    public static IReadOnlyList<string> TailLines(string file, int maxLines)
    {
        try
        {
            if (!File.Exists(file)) return Array.Empty<string>();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - TailReadBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var text = reader.ReadToEnd();
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var result = new List<string>(maxLines);
            string? previous = null;
            foreach (var line in lines)
            {
                if (line.Length == 0 && line == previous) continue;
                if (line == previous) continue;
                result.Add(line);
                previous = line;
            }

            if (start > 0 && result.Count > 0) result.RemoveAt(0); // 第一行可能被截断
            if (result.Count > maxLines) result = result.GetRange(result.Count - maxLines, maxLines);
            return result;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>去重连续重复行（给进程输出用）。</summary>
    public static IReadOnlyList<string> Dedupe(IEnumerable<string> lines)
    {
        var result = new List<string>();
        string? previous = null;
        foreach (var line in lines)
        {
            if (string.Equals(line, previous, StringComparison.Ordinal)) continue;
            result.Add(line);
            previous = line;
        }

        return result;
    }

    public static string ProbeJavaVersion(string javaPath)
    {
        if (string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath)) return "无法定位 Java";
        try
        {
            var info = new ProcessStartInfo(javaPath, "-version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null) return "未知";
            var text = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(true); } catch { }
            }

            var first = text.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0);
            return string.IsNullOrWhiteSpace(first) ? "未知" : first;
        }
        catch
        {
            return "未知";
        }
    }
}
