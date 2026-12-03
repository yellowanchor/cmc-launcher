using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Install;

/// <summary>
/// Java 运行时查找 / 版本探测 / 子进程调用。
/// 查找顺序与旧版启动链一致（实例 → 全局设置 → JAVA_HOME → 数据目录里的 jdk → 常见安装位置），
/// 让下载页顶部那行「Java：…」和实际启动用的是同一个。
/// </summary>
public static class JavaRuntime
{
    private static readonly ConcurrentDictionary<string, int> ForgeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex VersionRegex = new(@"version ""(\d+)(?:\.(\d+))?", RegexOptions.Compiled);

    public sealed record Found(string Path, int Major, string Source)
    {
        public string Display => $"{Path}（Java {Major}）";
    }

    /// <summary>找 java.exe；找不到返回 null。</summary>
    public static Found? Find(CmcPaths paths, CmcSettings settings, params string?[] extra)
    {
        var candidates = new List<(string? Path, string Source)>();

        foreach (var item in extra)
        {
            if (!string.IsNullOrWhiteSpace(item)) candidates.Add((item, "实例设置"));
        }
        candidates.Add((settings.JavaPath, "全局设置"));
        candidates.Add((Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } home
            ? Path.Combine(home, "bin", "java.exe")
            : null, "JAVA_HOME"));
        candidates.Add((OnPath(), "PATH"));

        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path.Path)) continue;
            var expanded = Expand(path.Path!);
            if (File.Exists(expanded))
            {
                return new Found(expanded, MajorOf(expanded), path.Source);
            }
        }

        var jdkRoot = Path.Combine(paths.DataDir, "jdk");
        foreach (var path in FindUnder(jdkRoot)) return new Found(path, MajorOf(path), "启动器内置");

        foreach (var root in new[]
                 {
                     @"C:\Program Files\Java",
                     @"C:\Program Files\Eclipse Adoptium",
                     @"C:\Program Files\Microsoft",
                     @"C:\Program Files\Zulu",
                     @"G:\java",
                 })
        {
            foreach (var path in FindUnder(root)) return new Found(path, MajorOf(path), root);
        }

        return null;
    }

    /// <summary>目录 → 目录\bin\java.exe（与旧版 ExpandJavaPath 一致）。</summary>
    public static string Expand(string raw)
    {
        var path = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
        if (Directory.Exists(path))
        {
            var child = Path.Combine(path, "bin", "java.exe");
            if (File.Exists(child)) return child;
        }
        return path;
    }

    private static string? OnPath()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;

        foreach (var entry in path.Split(Path.PathSeparator))
        {
            if (entry.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(entry.Trim(), "java.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // PATH 里有非法路径就跳过
            }
        }
        return null;
    }

    private static IEnumerable<string> FindUnder(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) yield break;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "java.exe", SearchOption.AllDirectories).Take(40).ToArray();
        }
        catch
        {
            yield break;
        }

        foreach (var file in files) yield return file;
    }

    /// <summary>探测 java 大版本（1.8.0_x → 8，17.0.1 → 17）；失败返回 0。</summary>
    public static int MajorOf(string javaPath)
    {
        if (ForgeCache.TryGetValue(javaPath, out var cached)) return cached;

        // 二次保险：JavaScanner 已经过滤，但用户可能手填了一个 arm64 的路径。
        // 这里再判一次，避免把「计算机类型不匹配」的系统框弹给用户。
        if (!Core.Launcher.PeImage.CanRun(javaPath))
        {
            ForgeCache[javaPath] = 0;
            return 0;
        }

        var major = 0;
        try
        {
            var startInfo = new ProcessStartInfo(javaPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-version");

            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                var text = process.StandardError.ReadToEnd() + "\n" + process.StandardOutput.ReadToEnd();
                process.WaitForExit(10000);
                var match = VersionRegex.Match(text);
                if (match.Success)
                {
                    major = int.Parse(match.Groups[1].Value);
                    if (major == 1 && match.Groups[2].Success) major = int.Parse(match.Groups[2].Value);
                }
            }
        }
        catch
        {
            major = 0;
        }

        ForgeCache[javaPath] = major;
        return major;
    }

    /// <summary>
    /// 按「版本 json 要求的大版本」挑一套最合适的 Java。
    ///
    /// 规则（从高到低）：
    /// 1. 实例/设置里显式指定的 java.exe，只要版本号 ≥ 要求，就用它（尊重用户覆盖）；
    /// 2. 扫描到的候选里挑 major 正好等于要求的（例如 1.21.1 要 21，就别给 17）；
    /// 3. 没有正好的，挑比要求大的里最小的（21 要 17 时给 21 而不是 25）；
    /// 4. 都比要求小，返回 null，让调用方去报「缺 Java」而不是硬跑失败。
    /// </summary>
    public static Found? ChooseBest(
        CmcPaths paths,
        CmcSettings settings,
        int requiredMajor,
        string? instanceJava = null,
        Action<string>? log = null)
    {
        var required = requiredMajor > 0 ? requiredMajor : 17;

        // 显式覆盖优先
        foreach (var explicitPath in new[] { instanceJava, settings.JavaPath })
        {
            if (string.IsNullOrWhiteSpace(explicitPath)) continue;
            var expanded = SettingsStore.ExpandJavaPath(explicitPath);
            if (string.IsNullOrWhiteSpace(expanded) || !File.Exists(expanded)) continue;

            var explicitMajor = MajorOf(expanded);
            if (explicitMajor >= required)
            {
                log?.Invoke($"Java：使用指定的 {expanded}（Java {explicitMajor}，本次要求 Java {required}）");
                return new Found(expanded, explicitMajor, "指定");
            }

            log?.Invoke($"Java：指定的 {expanded} 是 Java {explicitMajor}，低于本次要求的 Java {required}，改为自动挑选");
        }

        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (File.Exists(full) && seen.Add(full)) candidates.Add(full);
            }
            catch
            {
                // 非法路径忽略
            }
        }

        foreach (var candidate in JavaScanner.Scan(paths, settings.JavaPath)) Add(candidate.Path);
        Add(Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } home ? Path.Combine(home, "bin", "java.exe") : null);

        Found? exact = null;
        Found? above = null;
        foreach (var path in candidates)
        {
            var major = MajorOf(path);
            if (major <= 0) continue;
            if (major == required)
            {
                exact ??= new Found(path, major, "自动匹配");
                continue;
            }
            if (major > required && (above is null || major < above.Major))
            {
                above = new Found(path, major, "自动匹配");
            }
        }

        var chosen = exact ?? above;
        if (chosen is not null)
        {
            log?.Invoke($"Java：自动选中 {chosen.Path}（Java {chosen.Major}，本次要求 Java {required}）");
            return chosen;
        }

        log?.Invoke($"Java：没有找到 ≥ Java {required} 的运行时（候选 {candidates.Count} 个）");
        return null;
    }

    /// <summary>按 MC 版本号粗判需要的 Java 大版本（安装器还没拿到版本 json 时用）。</summary>
    public static int GuessJavaMajor(string mcVersion)
    {
        var parts = (mcVersion ?? string.Empty).Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var minor)) return 8;
        if (minor >= 21) return 21;
        if (minor >= 18) return 17;
        if (minor == 17) return 16;
        return 8;
    }

    /// <summary>版本 json 要求的 Java 大版本（默认 8，1.17+ 由 javaVersion.majorVersion 给出）。</summary>
    public static int RequiredMajor(System.Text.Json.Nodes.JsonNode merged)
    {
        if (merged["javaVersion"] is System.Text.Json.Nodes.JsonObject javaVersion
            && javaVersion["majorVersion"] is System.Text.Json.Nodes.JsonValue value
            && value.TryGetValue<int>(out var major)
            && major > 0)
        {
            return major;
        }
        return 8;
    }

    public sealed record RunResult(int ExitCode, bool TimedOut, TimeSpan Elapsed, string Tail)
    {
        public string LastLine => Tail.Split('\n').LastOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
    }

    /// <summary>
    /// 跑一个子进程并逐行回调（安装器、java -version 都用它）。
    /// stdout / stderr 都算输出，回调在后台线程上触发。
    /// </summary>
    public static Task<RunResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDir,
        Action<string> onLine,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(workingDir) ? workingDir : Environment.CurrentDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        return Task.Run(async () =>
        {
            var tail = new Queue<string>(40);
            void Handle(string line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (tail)
                {
                    tail.Enqueue(line);
                    while (tail.Count > 40) tail.Dequeue();
                }
                try { onLine(line); } catch { /* 日志回调异常不能打断安装 */ }
            }

            using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Handle(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Handle(e.Data); };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var clock = Stopwatch.StartNew();
            var timedOut = false;

            using var registration = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch { /* 进程可能刚好自己退出 */ }
            });

            var wait = process.WaitForExitAsync(CancellationToken.None);
            if (timeout is { } limit)
            {
                var completed = await Task.WhenAny(wait, Task.Delay(limit, CancellationToken.None)).ConfigureAwait(false);
                if (completed != wait)
                {
                    timedOut = true;
                    try { process.Kill(entireProcessTree: true); } catch { }
                }
            }

            try { await wait.ConfigureAwait(false); } catch { /* kill 之后的退出异常忽略 */ }

            string text;
            lock (tail) text = string.Join("\n", tail);
            return new RunResult(process.HasExited ? process.ExitCode : -1, timedOut, clock.Elapsed, text);
        }, ct);
    }
}
