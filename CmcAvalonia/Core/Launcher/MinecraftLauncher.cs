using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Ai;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 启动管线：合并 inheritsFrom → 解析内存/GC/窗口 → 启动前命令 → 组 classpath → 展开参数模板
/// → 设置优先级 → spawn java → 流式读日志 → 退出后做崩溃判定。
/// 覆盖原版 1.13+ 与现代 Forge/NeoForge 的 json（都走 "arguments"）。
/// </summary>
public sealed class MinecraftLauncher
{
    private static readonly Regex Token = new(@"\$\{[^}]+\}", RegexOptions.Compiled);

    /// <summary>Forge/NeoForge 的加载器 banner，例如 "Forge mod loading, version 47.4.29, for MC 1.20.1"。</summary>
    private static readonly Regex ForgeBanner = new(
        @"Forge mod loading,? version (\S+?)(?:,\s*for MC (\S+))?[,\s]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Fabric/Quilt 的加载器 banner，例如 "Loading Minecraft 1.20.1 with Fabric Loader 0.15.0"。</summary>
    private static readonly Regex LoaderBanner = new(
        @"Loading Minecraft (\S+) with (.+?) Loader (\S+)",
        RegexOptions.Compiled);

    /// <summary>Java 大版本探测缓存（java.exe 路径 → 大版本）。</summary>
    private static readonly Dictionary<string, int> JavaMajorCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;

    public MinecraftLauncher(CmcPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    /// <summary>启动结果：退出码 + 崩溃判定 + 实际命令行（诊断用）。</summary>
    public sealed class LaunchResult
    {
        public int ExitCode { get; init; }
        public string Command { get; init; } = string.Empty;
        public bool Crashed { get; init; }
        public string Verdict { get; init; } = string.Empty;
        public double Seconds { get; init; }
        public string Summary => Crashed ? $"游戏异常退出（退出码 {ExitCode}）" : "游戏已退出";
    }

    /// <summary>
    /// 崩溃判定成立后的通知（P8 AI 崩溃分析用）。只做事件通知，不参与判定；
    /// 处理器抛出的异常会被吞掉，绝不影响启动流程的返回值。
    /// </summary>
    public event Action<CrashDetection>? CrashDetected;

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
            // 旧版 Electron 把下载的运行时放在 CMC/jdk
            var jdkRoot = Path.Combine(_paths.DataDir, "jdk");
            if (Directory.Exists(jdkRoot)) candidates.AddRange(FindJavaUnder(jdkRoot));
        }

        candidates.AddRange(FindJavaUnder(@"C:\\Program Files\\Java"));
        candidates.AddRange(FindJavaUnder(@"C:\\Program Files\\Eclipse Adoptium"));
        candidates.AddRange(FindJavaUnder(@"C:\\Program Files\\Microsoft"));
        candidates.AddRange(FindJavaUnder(@"G:\\java"));

        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    /// <summary>
    /// 按实例版本 json 要求的 Java 大版本自动挑一套（1.21 要 21、1.20 要 17……），
    /// 找不到正好的就挑更大的里最小的；都比要求小则返回 null。
    /// </summary>
    public string? FindJavaFor(InstanceInfo instance, CmcSettings settings)
    {
        var merged = LoadMerged(instance);
        var required = merged.JavaMajor ?? 17;
        var chosen = JavaRuntime.ChooseBest(_paths, settings, required, instance.JavaPath, _log);
        return chosen?.Path ?? FindJava(instance, settings);
    }

    private static IEnumerable<string> FindJavaUnder(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "java.exe", SearchOption.AllDirectories).Take(40))
        {
            yield return file;
        }
    }

    /// <summary>兼容旧调用：内部自己读 settings.json / instance.json（不携带账户令牌，按离线 Player 启动）。</summary>
    public LaunchResult Launch(InstanceInfo instance, CmcSettings settings)
        => Launch(instance, settings, LaunchOptions.Load(_paths, instance));

    /// <summary>
    /// 启动游戏（同步阻塞到游戏退出）。必须在后台线程调用。
    /// </summary>
    /// <param name="instance">实例。</param>
    /// <param name="settings">基础设置（只用来找 Java 路径，其余配置在 <paramref name="options"/> 里）。</param>
    /// <param name="options">已解析的启动配置（含本次账户身份）。</param>
    /// <param name="onStarted">进程已 spawn 的回调（主窗口用它做「启动后隐藏/最小化」）。</param>
    public LaunchResult Launch(
        InstanceInfo instance,
        CmcSettings settings,
        LaunchOptions options,
        Action? onStarted = null)
    {
        var meta = LoadMerged(instance);
        // 先按版本要求自动挑 Java（1.21.1 需要 21，不能被 17 顶掉），失败再退回旧的「有就用」逻辑
        var java = JavaRuntime.ChooseBest(_paths, settings, meta.JavaMajor ?? 17, instance.JavaPath, _log)?.Path
                   ?? FindJava(instance, settings)
                   ?? throw new InvalidOperationException(
                       $"没有找到 Java {meta.JavaMajor ?? 17} 运行时。可在设置里指定 java.exe 路径，或先下载对应版本的 Java。");

        var javaMajor = ProbeJavaMajor(java, meta.JavaMajor ?? 17);

        var gameDir = instance.GameDir(_paths);
        Directory.CreateDirectory(gameDir);

        var nativesDir = Path.Combine(instance.Dir, "natives");
        Directory.CreateDirectory(nativesDir);

        _log($"Java: {java}（Java {javaMajor}）");
        _log($"工作目录: {gameDir}");
        _log($"账户: {options.Account.Name} · {AccountTypes.Label(options.Account.Type)}（user_type={options.Account.UserType}）");

        // ---- 窗口 + options.txt ----------------------------------------
        var windowSize = options.Window;
        var windowArgs = WindowSizing.Args(windowSize);
        OptionsTxt.Apply(gameDir, windowSize.FullScreen, out var optionsMessage);
        _log($"窗口: {WindowSizing.Describe(windowSize)}；{optionsMessage}");

        // ---- 内存 ------------------------------------------------------
        _log($"内存: {options.MemoryMb} MB（来源：{options.MemorySource}）");
        if (options.MemoryOptimize)
        {
            _log("内存优化: 已开启（追加 PCL 风格 JVM 调优参数，近似旧版的 EmptyWorkingSet 行为）");
        }

        // ---- GC --------------------------------------------------------
        var gc = GcModes.Build(options.GcMode, javaMajor, Environment.OSVersion.Version.Build);
        if (gc.FallbackNote is { Length: > 0 } note)
        {
            _log($"GC 回退: {note}");
        }
        _log($"GC 预设: {GcModes.Label(options.GcMode)} → {gc.Engine}（Java {javaMajor}）");

        // ---- 启动前命令 ------------------------------------------------
        if (!string.IsNullOrWhiteSpace(options.PreLaunchCommand))
        {
            RunPreLaunch(options.PreLaunchCommand, gameDir);
        }

        // ---- classpath -------------------------------------------------
        var classpath = BuildClasspath(meta, nativesDir);
        var classpathText = string.Join(Path.PathSeparator, classpath);
        _log($"classpath 条目: {classpath.Count}");

        // ---- 参数模板 --------------------------------------------------
        var launchAccount = options.Account;
        var name = string.IsNullOrWhiteSpace(launchAccount.Name) ? "Player" : launchAccount.Name;
        var uuid = string.IsNullOrWhiteSpace(launchAccount.Uuid) ? Accounts.OfflineUuid(name) : launchAccount.Uuid;
        var width = windowSize.WidthOr(WindowSizing.DefaultWidth);
        var height = windowSize.HeightOr(WindowSizing.DefaultHeight);

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = name,
            ["version_name"] = meta.Id,
            ["game_directory"] = gameDir,
            ["assets_root"] = _paths.AssetsDir,
            ["assets_index_name"] = meta.AssetIndexId ?? "legacy",
            ["auth_uuid"] = uuid.Replace("-", string.Empty),
            ["auth_access_token"] = launchAccount.AccessToken,
            ["auth_session"] = launchAccount.AccessToken,
            ["user_type"] = launchAccount.UserType,
            ["version_type"] = string.IsNullOrWhiteSpace(meta.Type) ? "release" : meta.Type,
            ["user_properties"] = launchAccount.UserProperties,
            ["clientid"] = launchAccount.ClientId,
            ["auth_xuid"] = launchAccount.Xuid,
            ["library_directory"] = _paths.LibrariesDir,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["classpath"] = classpathText,
            ["natives_directory"] = nativesDir,
            ["resolution_width"] = width.ToString(),
            ["resolution_height"] = height.ToString(),
            ["launcher_name"] = "CMC.Avalonia",
            ["launcher_version"] = "0.1.0"
        };

        // ---- 组装 JVM 参数 --------------------------------------------
        var argList = new List<string>
        {
            $"-Xmx{options.MemoryMb}M",
            $"-Djava.library.path={nativesDir}",
            "-Dfile.encoding=UTF-8",
            "-Dminecraft.launcher.brand=CMC.Avalonia",
            "-Dminecraft.launcher.version=0.1.0"
        };

        // 皮肤站账户必须挂 authlib-injector，否则游戏连不上皮肤站的会话服务。
        if (!string.IsNullOrWhiteSpace(launchAccount.AuthlibJar) &&
            !string.IsNullOrWhiteSpace(launchAccount.AuthlibServer))
        {
            var authlibServer = launchAccount.AuthlibServer.TrimEnd('/');
            argList.Add($"-javaagent:{launchAccount.AuthlibJar}={authlibServer}");
            _log($"authlib-injector: {launchAccount.AuthlibJar} → {authlibServer}");
        }

        // 用户参数：非自定义 GC 时先剥掉用户写的 GC 旗标，避免和预设打架
        var userJvm = options.UserJvmArgs.ToList();
        if (GcModes.Normalize(options.GcMode) == "custom")
        {
            if (userJvm.Any(arg => arg.Contains("GC", StringComparison.OrdinalIgnoreCase)))
            {
                _log("GC 预设为「自定义」：保留用户 JVM 参数里的收集器设置");
            }
        }
        else
        {
            var before = userJvm.Count;
            userJvm = GcModes.StripGcArgs(userJvm);
            if (userJvm.Count != before)
            {
                _log($"已从用户 JVM 参数中移除 {before - userJvm.Count} 个 GC 旗标（由 GC 预设接管）");
            }
        }
        argList.AddRange(userJvm);

        AppendUnique(argList, gc.Args);
        if (options.MemoryOptimize)
        {
            AppendUnique(argList, MemoryModel.OptimizeArgs(gc.G1Family));
        }

        // Forge 会把 "-cp <超长 classpath>" 写进 arguments.jvm；丢掉这一对，换成我们自己的 classpath，
        // 否则字面路径会被当成主类。
        var expandedJvm = ExpandArguments(meta.JvmArgs, values);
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
            if (string.IsNullOrWhiteSpace(jvmArg)) continue;
            argList.Add(jvmArg);
        }

        if (!argList.Any(arg => arg is "-cp" or "-classpath"))
        {
            argList.Add("-cp");
            argList.Add(classpathText);
        }

        var mainClass = meta.MainClass ?? "net.minecraft.client.main.Main";
        argList.Add(mainClass);

        // ---- 游戏参数 --------------------------------------------------
        var gameArgs = ExpandArguments(meta.GameArgs, values);
        if (gameArgs.Count == 0 && !string.IsNullOrWhiteSpace(meta.MinecraftArguments))
        {
            gameArgs = ExpandTemplate(meta.MinecraftArguments, values).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        // 版本 json 里有些占位符我们没提供取值（例如 Forge json 的 --quickPlayPath ${quickPlayPath}）。
        // 留着 ${...} 原样传给游戏会让 MC 把它当成路径去「快速进入」一个不存在的存档，
        // 所以把「旗标 + 未展开的占位符取值」成对删掉；真正的快速进服由下面的 --server 负责。
        var beforeDrop = gameArgs.Count;
        gameArgs = DropUnresolvedPlaceholders(gameArgs);
        if (gameArgs.Count != beforeDrop)
        {
            _log($"已移除 {beforeDrop - gameArgs.Count} 个未展开的占位符参数（版本 json 里没有对应取值）");
        }

        if (!gameArgs.Contains("--gameDir")) gameArgs.AddRange(new[] { "--gameDir", gameDir });
        if (!gameArgs.Contains("--assetsDir")) gameArgs.AddRange(new[] { "--assetsDir", _paths.AssetsDir });
        if (!gameArgs.Contains("--assetIndex")) gameArgs.AddRange(new[] { "--assetIndex", meta.AssetIndexId ?? "legacy" });

        // 窗口参数：default 不传（交给 MC 用 854×480），其余按模式传 --fullscreen 或 --width/--height
        if (windowArgs.Length > 0 && !gameArgs.Contains(windowArgs[0]))
        {
            gameArgs.AddRange(windowArgs);
        }

        if (options.ExtraGameArgs.Count > 0)
        {
            gameArgs.AddRange(options.ExtraGameArgs);
        }

        // 自动进服：拼 --server host --port port（见 LaunchOptions.AutoJoinArgs 的说明）
        var joinArgs = LaunchOptions.AutoJoinArgs(options.AutoJoinServer);
        if (joinArgs.Length > 0)
        {
            gameArgs.AddRange(joinArgs);
            _log($"自动进服: {options.AutoJoinServer.Trim()}（追加 --server {joinArgs[1]} --port {joinArgs[3]}）");
        }

        argList.AddRange(gameArgs);

        // ---- 打印完整启动命令（classpath 太长，中段省略）----------------
        _log("java 可执行: " + java);
        _log("JVM 参数: " + string.Join(' ', argList.GetRange(0, argList.IndexOf(mainClass))));
        _log("主类: " + mainClass);
        _log("游戏参数: " + string.Join(' ', gameArgs));
        _log("完整启动命令（classpath 中段已省略）: " + DescribeCommand(java, argList));

        // ---- 游戏会话：本次启动单独落一个 CMC/logs/game/<实例id>-YYYYMMDD-HHmmss.log ----
        // 之后 java 的 stdout/stderr 只写这个文件（+ latest.log + 界面），不再进 launcher-*.log。
        AppLog.StartGameSession(instance.Id);
        AppLog.Write(LogCategory.Game, "完整启动命令（classpath 中段已省略）: " + DescribeCommand(java, argList));
        AppLog.Write(LogCategory.Game, "工作目录: " + gameDir);
        AppLog.Write(LogCategory.Game, "主类: " + mainClass);

        // ---- spawn ------------------------------------------------------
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

        var sawStopping = 0;
        var loaderReported = 0;
        var tail = new Queue<string>(64);
        var tailGate = new object();
        var stopwatch = new Stopwatch();

        // 游戏输出行：写「游戏」类日志（+ latest.log）+ 界面内存日志；不进启动器运行日志。
        void GameLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            AppLog.Write(LogCategory.Game, text);
            LogBus.Current.Append(text);
        }

        void HandleLine(string? text)
        {
            if (text is null) return;
            GameLine(text);

            if (Volatile.Read(ref sawStopping) == 0 &&
                (text.Contains("Stopping!", StringComparison.Ordinal) ||
                 text.Contains("Stopping server", StringComparison.Ordinal)))
            {
                Volatile.Write(ref sawStopping, 1);
            }

            lock (tailGate)
            {
                tail.Enqueue(text);
                if (tail.Count > 60) tail.Dequeue();
            }

            if (Volatile.Read(ref loaderReported) == 0)
            {
                var forge = ForgeBanner.Match(text);
                if (forge.Success)
                {
                    Volatile.Write(ref loaderReported, 1);
                    var loader = text.Contains("NeoForge", StringComparison.OrdinalIgnoreCase) ? "NeoForge" : "Forge";
                    GameLine($"已检测到 {loader} 加载器 {forge.Groups[1].Value}，游戏已进入 Mod 加载阶段");
                    return;
                }

                var fabric = LoaderBanner.Match(text);
                if (fabric.Success)
                {
                    Volatile.Write(ref loaderReported, 1);
                    var fabricLoader = fabric.Groups[2].Value;
                    GameLine($"已检测到 {fabricLoader} 加载器 {fabric.Groups[3].Value}，游戏已进入 Mod 加载阶段");
                }
            }
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => HandleLine(e.Data);
        process.ErrorDataReceived += (_, e) => HandleLine(e.Data);

        stopwatch.Start();
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception error)
        {
            // 进程没起来：补一条结束说明并关闭游戏日志，避免留下一个没结尾的会话文件
            AppLog.EndGameSession("启动进程失败：" + error.Message);
            throw;
        }

        // 进程优先级：PCL 映射（high=AboveNormal / low=BelowNormal）
        ProcessPriority.Apply(process, options.ProcessPriority, _log);
        _log($"进程优先级: {ProcessPriority.Label(options.ProcessPriority)}（PID {process.Id}）");

        // 「记住上次窗口大小」的写端：只在 remember 模式下按 PID 找游戏窗口、退出时落盘。
        GameWindowMemory.StartTracking(process, instance, options.Window, _log);

        // 可见性等「启动后动作」由主窗口接管（延迟 900ms 执行）
        onStarted?.Invoke();

        process.WaitForExit();
        stopwatch.Stop();

        var exitCode = process.ExitCode;
        var seconds = stopwatch.Elapsed.TotalSeconds;
        var stopping = Volatile.Read(ref sawStopping) == 1;

        string[] recent;
        lock (tailGate) recent = tail.ToArray();
        var hint = CrashHint(recent);

        GameLine($"进程已退出，退出码 {exitCode}，运行 {seconds:0.0} 秒" +
                 $"（Stopping 标记：{(stopping ? "有" : "无")}）");

        var crashed = exitCode != 0 || (!stopping && seconds < 15);
        string verdict;
        if (exitCode != 0)
        {
            verdict = $"检测到异常退出：退出码 {exitCode}（诊断：{hint ?? "游戏进程崩溃或被强制结束，详见上方日志"}）";
            GameLine(verdict);
        }
        else if (!stopping && seconds < 15)
        {
            verdict = $"检测到异常退出：游戏在 {seconds:0.0} 秒内退出，日志里没有 Stopping 标记" +
                      $"（诊断：{hint ?? "可能启动未完成即被结束，或游戏异常终止"}）";
            GameLine(verdict);
        }
        else
        {
            verdict = "游戏正常退出";
            GameLine(verdict);
        }

        if (crashed)
        {
            try
            {
                CrashDetected?.Invoke(new CrashDetection
                {
                    Instance = instance,
                    ExitCode = exitCode,
                    Seconds = seconds,
                    SawStopping = stopping,
                    Hint = hint,
                    Verdict = verdict,
                    RecentLines = recent,
                });
            }
            catch (Exception error)
            {
                _log("崩溃回调失败：" + error.Message);
            }
        }

        // 结束本次游戏日志会话：补一行「退出码 + 运行时长」，关闭文件句柄
        AppLog.EndGameSession($"退出码 {exitCode}，运行 {seconds:0.0} 秒");

        return new LaunchResult
        {
            ExitCode = exitCode,
            Crashed = crashed,
            Verdict = verdict,
            Seconds = seconds,
            Command = DescribeCommand(java, argList)
        };
    }

    // ---- 启动前命令 ------------------------------------------------------

    /// <summary>
    /// 跑 instance.json 的 preLaunchCommand（cmd.exe /c，工作目录=游戏目录）。
    /// 非 0 退出码或超时直接抛异常 → 中断启动（旧版 launch.ts 的行为）。
    /// </summary>
    private void RunPreLaunch(string command, string gameDir)
    {
        _log("执行启动前命令: " + command);

        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add(command);

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) _log("[启动前] " + e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log("[启动前错误] " + e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(10 * 60 * 1000))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
            throw new InvalidOperationException("启动前命令超时（10 分钟），已中断启动");
        }

        // 让重定向输出读完
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"启动前命令失败（退出码 {process.ExitCode}），已中断启动");
        }

        _log("启动前命令执行成功");
    }

    // ---- 崩溃诊断 --------------------------------------------------------

    /// <summary>从日志尾部提取常见启动失败原因（移植旧版 launch.ts 的 crashHint）。</summary>
    private static string? CrashHint(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return null;
        var text = string.Join('\n', lines);

        var vm = Regex.Match(text, "Unrecognized VM option '([^']*)'");
        if (vm.Success) return $"JVM 不认识参数 {vm.Groups[1].Value}（换一个 Java 版本或检查 GC 预设）";

        if (text.Contains("Improperly specified VM option", StringComparison.Ordinal))
            return "JVM 参数格式错误（可能是内存值或 -XX 参数不合法）";

        if (Regex.IsMatch(text, @"Option \S+ was deprecated|is experimental and must be enabled"))
            return "JVM 参数需要 -XX:+UnlockExperimentalVMOptions 或该 Java 版本已移除该参数";

        if (text.Contains("Could not create the Java Virtual Machine", StringComparison.Ordinal))
            return "JVM 创建失败（常见原因：内存给太大、Java 位数不对、GC 参数冲突）";

        if (text.Contains("UnsupportedClassVersionError", StringComparison.Ordinal))
            return "Java 版本过低：游戏/Forge 需要的 Java 比当前 java.exe 新";

        if (text.Contains("Could not find or load main class", StringComparison.Ordinal) ||
            text.Contains("ClassNotFoundException", StringComparison.Ordinal))
            return "主类找不到：classpath 或版本 json 不完整（可能缺少库文件）";

        if (text.Contains("Address already in use", StringComparison.Ordinal))
            return "端口被占用（可能已有另一个游戏实例在跑）";

        if (text.Contains("java.lang.OutOfMemoryError", StringComparison.Ordinal))
            return "内存不足：调大分配内存，或减少 Mod";

        var missing = Regex.Match(text, "Missing or unsupported mandatory dependencies");
        if (missing.Success) return "Mod 依赖缺失（日志上方会列出缺哪个 Mod）";

        return null;
    }

    // ---- 命令行展示 ------------------------------------------------------

    private static string DescribeCommand(string java, List<string> args)
    {
        var parts = new List<string>();
        for (var i = 0; i < args.Count; i += 1)
        {
            if (args[i] is "-cp" or "-classpath" && i + 1 < args.Count)
            {
                parts.Add(args[i]);
                parts.Add(ElidePathList(args[i + 1]));
                i += 1;
                continue;
            }
            parts.Add(args[i]);
        }
        return java + " " + string.Join(' ', parts);
    }

    private static string ElidePathList(string value)
    {
        var items = value.Split(Path.PathSeparator);
        if (items.Length <= 6) return value;
        return $"{items[0]}{Path.PathSeparator}…{Path.PathSeparator}{items[^1]}（共 {items.Length} 项）";
    }

    /// <summary>只在还没有同名旗标时追加（避免预设与内存优化重复写同一个 -XX）。</summary>
    private static void AppendUnique(List<string> target, IEnumerable<string> args)
    {
        var keys = new HashSet<string>(target.Select(ArgKey), StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            if (keys.Add(ArgKey(arg))) target.Add(arg);
        }
    }

    private static string ArgKey(string arg)
    {
        if (!arg.StartsWith("-XX", StringComparison.Ordinal)) return arg;
        var index = arg.IndexOf('=');
        return index > 0 ? arg[..index] : arg;
    }

    // ---- version json merge ---------------------------------------------

    private sealed class MergedMeta
    {
        public string Id = string.Empty;
        public string? MainClass;
        public string? AssetIndexId;
        public string? Type;
        public string? MinecraftArguments;
        public int? JavaMajor;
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

            if (merged.JavaMajor is null &&
                node["javaVersion"] is JsonObject javaVersion &&
                javaVersion["majorVersion"] is JsonValue majorValue &&
                majorValue.TryGetValue<int>(out var major))
            {
                merged.JavaMajor = major;
            }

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

            current = node["inheritsFrom"]?.GetValue<string>();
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

            // 老版本（1.12 及以前）的 natives 放在 classifiers 里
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

        // 游戏 jar 可能在实例目录，也可能在继承的原版目录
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
            // 坏掉的 native 包不该中断整个启动，java 会说出缺什么
        }
    }

    // 规则判定统一走 Core/Install/Maven.cs 的 RuleMatcher：那条实现会处理 os.arch / os.version 和
    // features（我们从不开启 has_custom_resolution、is_demo_user 这些特性）。
    // 旧实现只看 os.name、无视 features，于是版本 json 里「feature 允许才传」的 --demo 被当成普通参数
    // 传给游戏——这就是「离线启动进去显示试玩版」的根因。
    private static bool Allowed(JsonArray? rules) => RuleMatcher.Allowed(rules);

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

    /// <summary>
    /// 删掉「旗标 + 未展开的 ${占位符}」成对参数（以及单独出现的未展开占位符）。
    /// 这些占位符是版本 json 留给启动器的可选开关，我们没有对应取值时不该把字面量交给游戏。
    /// </summary>
    private static List<string> DropUnresolvedPlaceholders(List<string> args)
    {
        var result = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i += 1)
        {
            var current = args[i];
            var hasPlaceholder = current.Contains("${", StringComparison.Ordinal);
            if (current.StartsWith("--", StringComparison.Ordinal)
                && !hasPlaceholder
                && i + 1 < args.Count
                && args[i + 1].Contains("${", StringComparison.Ordinal))
            {
                // 旗标 + 占位符取值：整对丢弃
                i += 1;
                continue;
            }

            if (hasPlaceholder) continue;

            result.Add(current);
        }
        return result;
    }

    // ---- Java 版本探测 ---------------------------------------------------

    /// <summary>
    /// 跑一次 <c>java -version</c> 取大版本号（缓存）。
    /// 失败时用版本 json 的 javaVersion.majorVersion，再不行按 17 处理（Forge 1.20.1 的要求）。
    /// </summary>
    private static int ProbeJavaMajor(string javaPath, int fallback)
    {
        lock (JavaMajorCache)
        {
            if (JavaMajorCache.TryGetValue(javaPath, out var cached)) return cached;
        }

        var major = fallback;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = javaPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-version");

            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                var text = process.StandardError.ReadToEnd() + "\n" + process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(10000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                }

                var match = Regex.Match(text, "version \"(?:1\\.)?(\\d+)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var parsed) && parsed > 0)
                {
                    major = parsed;
                }
            }
        }
        catch
        {
            // 探测失败就用 fallback，不阻断启动
        }

        lock (JavaMajorCache)
        {
            JavaMajorCache[javaPath] = major;
        }
        return major;
    }
}
