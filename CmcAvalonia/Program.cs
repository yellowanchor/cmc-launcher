using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using CmcAvalonia.Core.Ai.Planning;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;

namespace CmcAvalonia;

internal static class Program
{
    /// <summary>单实例用的命名互斥体（跨会话，所以放 Global 命名空间）。</summary>
    private const string SingleInstanceMutexName = @"Global\CMC-Avalonia";

    /// <summary>Global 命名空间在某些受限账户下创建不了，退回当前会话的 Local。</summary>
    private const string SingleInstanceMutexFallback = @"Local\CMC-Avalonia";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONINFORMATION = 0x00000040;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const uint MB_TOPMOST = 0x00040000;

    /// <summary>
    /// 关掉「系统级」错误弹框：SEM_FAILCRITICALERRORS（0x0001）让 CreateProcess 失败时只返回错误码，
    /// SEM_NOOPENFILEERRORBOX（0x8000）关掉找不到文件的系统框。
    ///
    /// 背景：机器上若存在架构不匹配的 java.exe（x64 机器上的 arm64 JDK），Windows 加载器会自己弹
    /// 「计算机类型不匹配」，.NET 捕获不到，用户表现为「点启动器弹两个错误框」。扫描阶段已经用
    /// <see cref="PeImage"/> 过滤，这里再兜一层，保证任何漏网的子进程启动都只写日志、不弹框。
    /// </summary>
    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint uMode);

    private const uint SEM_FAILCRITICALERRORS = 0x0001;
    private const uint SEM_NOOPENFILEERRORBOX = 0x8000;

    [STAThread]
    public static void Main(string[] args)
    {
        try { SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX); } catch { /* 非 Windows 或受限环境，忽略 */ }

        // ---------- 单实例锁（旧版 index.ts:37 的 requestSingleInstanceLock） ----------
        // 第二个实例**只提示然后退出**：不做跨进程「激活已有窗口」。
        // 原因：要让已有窗口到前台，得先找到它的 HWND（EnumWindows 按标题找并不可靠，
        // 标题会随页面/版本变化），再跨进程 SetForegroundWindow —— 而 Windows 的前台
        // 抢占规则（SetForegroundWindow 只对前台进程/刚收到输入者生效）经常把它吃掉，
        // 结果是「点了图标什么都没发生」。成本高于收益，宁可在第二个窗口里说清楚。
        var paths = CmcPaths.Resolve(args);

        // 调试用：`CmcAvalonia.exe --scan-java` 把扫描到的 Java 打到控制台就退出。
        // 存在的意义是「不打开界面也能核对扫描结果」——Java 扫描的坑（哪些发行商目录没覆盖）
        // 只有拿真机输出比对才看得出来。
        if (Array.Exists(args, a => string.Equals(a, "--scan-java", StringComparison.OrdinalIgnoreCase)))
        {
            var current = string.Empty;
            try { current = CmcSettings.Load(paths).JavaPath ?? string.Empty; } catch { /* 忽略 */ }

            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 重定向时可能失败 */ }

            foreach (var item in JavaScanner.Scan(paths, current))
            {
                Console.WriteLine($"{item.Source}\t{item.Path}");
            }

            return;
        }

        // 调试用：`CmcAvalonia.exe --cloud-selftest [auto|webdav|openlist] [url] [user] [password] [remoteDir] [mount]`
        // 在 zz- 测试实例上真跑一遍「打包 → 上传 → 下载 → 还原 → 清理」，见 Core/Cloud/CloudSelfTest.cs。
        // openlist 模式默认连本机内置网关（15244、admin），remoteDir 会自动加 -selftest 后缀以免删到用户的真备份。
        if (Array.Exists(args, a => string.Equals(a, "--cloud-selftest", StringComparison.OrdinalIgnoreCase)))
        {
            var tail = new List<string>();
            var index = Array.FindIndex(args, a => string.Equals(a, "--cloud-selftest", StringComparison.OrdinalIgnoreCase));
            for (var i = index + 1; i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal); i += 1) tail.Add(args[i]);

            var mode = CloudTransportFactory.AutoMode;
            if (tail.Count > 0)
            {
                var candidate = tail[0].Trim().ToLowerInvariant();
                if (candidate is CloudTransportFactory.AutoMode or CloudTransportFactory.WebDavMode or CloudTransportFactory.OpenListMode)
                {
                    mode = candidate;
                    tail.RemoveAt(0);
                }
            }

            var openlist = mode == CloudTransportFactory.OpenListMode;
            var url = tail.Count > 0 ? tail[0] : openlist ? "http://127.0.0.1:15244" : "http://127.0.0.1:18081/dav";
            var user = tail.Count > 1 ? tail[1] : openlist ? "admin" : "test";
            var password = tail.Count > 2 ? tail[2] : openlist ? "" : "test123";
            var remoteDir = CloudSettings.NormalizeRemoteDir(tail.Count > 3 ? tail[3] : "mcsave");
            var mount = tail.Count > 4 ? tail[4] : "";

            Environment.ExitCode = Core.Cloud.CloudSelfTest
                .RunAsync(paths, url, user, password, remoteDir, mode, mount)
                .GetAwaiter()
                .GetResult();
            return;
        }

        // ---------- AI 辅助整合包规划（实验性，只出计划，不下载、不建实例） ----------
        // 放在单实例锁之前：启动器开着的时候也应该能跑 CLI 规划（规划是只读的、几秒就退出），
        // 更不能被 GUI 的互斥体挡成「第二个实例」。装实例/下载是 M2 的事。
        if (Array.Exists(args, a => string.Equals(a, "--ai-plan-selftest", StringComparison.OrdinalIgnoreCase)))
        {
            var logFile = Path.Combine(paths.DataDir, "logs", "cli-ai-plan.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            File.WriteAllText(logFile, string.Empty);

            void SaySelfTest(string message)
            {
                Console.WriteLine(message);
                try { File.AppendAllText(logFile, message + Environment.NewLine); }
                catch (IOException) { }
            }

            Environment.ExitCode = PlanSelfTest.Run(SaySelfTest);
            return;
        }

        if (Array.Exists(args, a => string.Equals(a, "--ai-plan-replay", StringComparison.OrdinalIgnoreCase)))
        {
            var replayIndex = Array.FindIndex(args, a => string.Equals(a, "--ai-plan-replay", StringComparison.OrdinalIgnoreCase));
            var replayPath = replayIndex + 1 < args.Length && !args[replayIndex + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[replayIndex + 1]
                : null;

            if (string.IsNullOrWhiteSpace(replayPath))
            {
                Console.WriteLine("用法：--ai-plan-replay <plan.json>");
                Environment.ExitCode = 2;
                return;
            }

            try
            {
                var document = PlanDocument.Load(replayPath!);
                Console.WriteLine("计划：" + document.Request.InstanceName + "（MC " + document.Request.McVersion + " / " + document.Request.Loader + " " + document.Request.LoaderVersion + "）");
                Console.WriteLine("模式：" + document.Engine.Mode + "，创建于 " + document.CreatedAt);
                foreach (var item in document.Groups.All())
                {
                    Console.WriteLine("  [" + item.Group + "] " + item.Title + " " + item.VersionNumber + "  " + item.VersionId);
                }

                Console.WriteLine("文件 " + document.FileCount + " 个；跳过 " + document.Skipped.Count + " 项；提醒 " + document.Warnings.Count + " 条");
            }
            catch (Exception error)
            {
                Console.WriteLine("读取计划失败：" + error.Message);
                Environment.ExitCode = 1;
            }

            return;
        }

        if (Array.Exists(args, a => string.Equals(a, "--ai-plan", StringComparison.OrdinalIgnoreCase)))
        {
            var logFile = Path.Combine(paths.DataDir, "logs", "cli-ai-plan.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            File.WriteAllText(logFile, string.Empty);

            void Say(string message)
            {
                Console.WriteLine(message);
                try { File.AppendAllText(logFile, DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine); }
                catch (IOException) { }
            }

            string? Option(string name)
            {
                var position = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
                return position >= 0 && position + 1 < args.Length ? args[position + 1] : null;
            }

            var planIndex = Array.FindIndex(args, a => string.Equals(a, "--ai-plan", StringComparison.OrdinalIgnoreCase));
            var description = planIndex + 1 < args.Length && !args[planIndex + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[planIndex + 1]
                : null;

            if (string.IsNullOrWhiteSpace(description))
            {
                Say("用法：--ai-plan <玩法描述> [--ai-plan-mc 1.21.1] [--ai-plan-loader neoforge] [--ai-plan-loader-version 21.1.100]");
                Say("      [--ai-plan-scale light|standard|large] [--ai-plan-exclude 机械动力,optifine] [--ai-plan-name 包名]");
                Say("      [--ai-plan-rule] [--ai-plan-timeout 300] [--ai-plan-provider deepseek] [--ai-plan-model deepseek-chat] [--ai-plan-base-url https://...]");
                Environment.ExitCode = 2;
                return;
            }

            var request = new PackRequest
            {
                Description = description!.Trim(),
                McVersion = Option("--ai-plan-mc") ?? string.Empty,
                Loader = Option("--ai-plan-loader") ?? string.Empty,
                LoaderVersion = Option("--ai-plan-loader-version") ?? string.Empty,
                InstanceName = Option("--ai-plan-name") ?? string.Empty,
                ForceRule = Array.Exists(args, a => string.Equals(a, "--ai-plan-rule", StringComparison.OrdinalIgnoreCase)),
                Provider = Option("--ai-plan-provider") ?? string.Empty,
                Model = Option("--ai-plan-model") ?? string.Empty,
                BaseUrl = Option("--ai-plan-base-url") ?? string.Empty,
            };

            var scaleText = Option("--ai-plan-scale");
            if (!string.IsNullOrWhiteSpace(scaleText) && PackBudgets.TryParse(scaleText, out var scale)) request.Scale = scale;

            var excludes = new List<string>();
            for (var position = 0; position < args.Length - 1; position += 1)
            {
                if (!string.Equals(args[position], "--ai-plan-exclude", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var part in args[position + 1].Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!string.IsNullOrWhiteSpace(part)) excludes.Add(part.Trim());
                }
            }

            request.Excludes = excludes;

            var timeoutSeconds = Option("--ai-plan-timeout");
            var timeout = TimeSpan.FromSeconds(int.TryParse(timeoutSeconds, out var seconds) && seconds > 0 ? seconds : 300);

            string Size(long bytes)
            {
                string[] units = { "B", "KB", "MB", "GB" };
                double value = bytes;
                var unit = 0;
                while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit += 1; }
                return value.ToString("0.#") + " " + units[unit];
            }

            var store = SettingsStore.Open(paths);
            using var downloader = new Downloader(DownloadSettings.From(store), Say);
            var planner = new ModpackPlanner(paths, store, downloader, Say);

            try
            {
                using var cts = new CancellationTokenSource(timeout);
                Say("开始规划：" + request.Description);
                var document = planner.PlanAsync(request, cts.Token).GetAwaiter().GetResult();
                var saved = PlanDocument.Save(paths, document);

                Say(string.Empty);
                Say("模式：" + document.Engine.Mode + "（模型调用 " + document.Engine.Calls + " 次"
                    + (document.Engine.TokensIn > 0 ? "，token " + document.Engine.TokensIn + " 入 / " + document.Engine.TokensOut + " 出" : string.Empty) + "）");
                Say("整合包名：" + document.Request.InstanceName);
                Say("目标：" + document.Request.McVersion + " / " + document.Request.Loader + " " + document.Request.LoaderVersion + "；规模 " + document.Request.Scale);
                Say("文件 " + document.FileCount + " 个，合计 " + Size(document.TotalBytes) + "；跳过 " + document.Skipped.Count + " 项，提醒 " + document.Warnings.Count + " 条");

                foreach (var item in document.Groups.All())
                {
                    Say("  [" + item.Group + "] " + item.Title + "（" + item.Slug + "）" + (string.IsNullOrEmpty(item.Sha1) ? "  [无 sha1]" : string.Empty));
                }

                foreach (var warning in document.Warnings) Say("  ! " + warning);

                Say("计划文件：" + saved.JsonPath);
                Say("说明文档：" + saved.MdPath);
            }
            catch (OperationCanceledException)
            {
                Say("规划超时（" + timeout.TotalSeconds + " 秒）。可以加 --ai-plan-timeout 放宽，或加 --ai-plan-rule 走规则模式。");
                Environment.ExitCode = 3;
            }
            catch (Exception error)
            {
                Say("规划失败：" + error);
                Environment.ExitCode = 1;
            }

            return;
        }

        Mutex? singleInstance = TryAcquireSingleInstance();
        if (singleInstance is null)
        {
            // 锁创建失败（极端受限账户）：宁可不锁也不要让启动器起不来
            WriteSingleInstanceLog(paths, "创建单实例锁失败，按单实例继续启动（未加锁）");
        }
        else if (!IsFirstInstance(singleInstance))
        {
            ReportSecondInstance(paths, singleInstance);
            return;
        }

        UiOptions.Load(paths);

        // 调试用：`CmcAvalonia.exe --install-loader <mcVersion> <loaderKind> <loaderVersion> [版本名]`
        // 直接跑一遍加载器安装（含安装器预热）。因为是 WinExe 没有控制台，输出写到 CMC/logs/cli-install.log。
        if (Array.Exists(args, a => string.Equals(a, "--install-loader", StringComparison.OrdinalIgnoreCase)))
        {
            var index = Array.FindIndex(args, a => string.Equals(a, "--install-loader", StringComparison.OrdinalIgnoreCase));
            var rest = args.Skip(index + 1).Take(4).ToArray();
            var logFile = Path.Combine(paths.DataDir, "logs", "cli-install.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            File.WriteAllText(logFile, string.Empty);

            void Say(string message)
            {
                Console.WriteLine(message);
                try { File.AppendAllText(logFile, DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine); }
                catch (IOException) { }
            }

            if (rest.Length < 3)
            {
                Say("用法：--install-loader <mcVersion> <loaderKind> <loaderVersion> [版本名]");
                return;
            }

            var kind = LoaderKinds.Parse(rest[1]);
            var name = rest.Length > 3 ? rest[3] : null;
            var store = SettingsStore.Open(paths);
            using var downloader = new Downloader(DownloadSettings.From(store), Say);
            var installer = new LoaderInstaller(paths, downloader, store, Say);
            try
            {
                var result = installer.InstallAsync(kind, rest[0], rest[2], name, downloadAssets: false,
                        report: progress => Say($"  [{progress.Phase}] {progress.Done}/{progress.Total} {progress.Current}"))
                    .GetAwaiter().GetResult();
                Say($"安装完成：{result.VersionId}（MC {result.McVersion}，库 {result.LibraryCount} 个）");
                Say("日志文件：" + logFile);
            }
            catch (Exception error)
            {
                Say("安装失败：" + error);
                Environment.ExitCode = 1;
            }
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        // 让 Mutex 活到应用退出：局部变量被 GC 回收会关掉句柄，等于提前放锁
        GC.KeepAlive(singleInstance);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static Mutex? TryAcquireSingleInstance()
    {
        foreach (var name in new[] { SingleInstanceMutexName, SingleInstanceMutexFallback })
        {
            try
            {
                return new Mutex(initiallyOwned: true, name, out _);
            }
            catch (UnauthorizedAccessException)
            {
                // Global 命名空间需要 SeCreateGlobalPrivilege，没有就试 Local
            }
            catch (Exception)
            {
                // 其它异常（比如名字被占用成另一种对象）也退化
            }
        }

        return null;
    }

    /// <summary>
    /// 判断自己是不是第一个实例：Mutex 用 initiallyOwned:true 创建，
    /// 新建成功则 createdNew 为 true；已存在时构造出的对象不持有所有权，WaitOne(0) 会失败。
    /// </summary>
    private static bool IsFirstInstance(Mutex mutex)
    {
        try
        {
            // 自己创建并持有 → WaitOne 立即成功。已存在且被别的进程持有 → 失败。
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例崩溃留下的遗弃锁：本进程就是新的持锁者
            return true;
        }
    }

    private static void ReportSecondInstance(CmcPaths paths, Mutex mutex)
    {
        const string message =
            "CMC 启动器已经在运行了。\n\n" +
            "请在任务栏里找到已经打开的窗口；如果看不到，可以用任务管理器结束残留的 " +
            "CmcAvalonia 进程后再启动。";

        WriteSingleInstanceLog(paths,
            $"检测到已有实例，第二个实例退出。pid={Environment.ProcessId}，时间={DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        try
        {
            MessageBoxW(IntPtr.Zero, message, "CMC 启动器", MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);
        }
        catch
        {
            // 弹不出提示也要退出（有时候 MessageBox 在非交互会话里会被拒绝）
        }

        mutex.Dispose();
    }

    /// <summary>
    /// 单实例相关的事件单独记一个小日志（不放总日志里，免得每次启动都加一行）：
    /// 自测时用它证明「第二个实例确实被拦下并退出了」。
    /// </summary>
    private static void WriteSingleInstanceLog(CmcPaths paths, string line)
    {
        try
        {
            var dir = Path.Combine(paths.DataDir, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "single-instance.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不了不影响功能
        }
    }
}
