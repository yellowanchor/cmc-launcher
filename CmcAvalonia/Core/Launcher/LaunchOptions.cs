using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>启动器对自身窗口做的一个动作（旧版 <c>util/visibility.ts</c> 语义的移植）。</summary>
public enum WindowAction
{
    None,
    Hide,
    Minimize,
    Show,
    Close,
}

/// <summary>可见性计划：游戏进程启动后做什么、退出后做什么。</summary>
public sealed record VisibilityPlan(WindowAction AfterStart, WindowAction AfterExit, string Description);

/// <summary>
/// 本次启动的鉴权身份。type 与 accounts.json 一致：offline / msa / authlib。
/// authlib 额外携带 injector jar 与服务器地址（启动参数里拼 -javaagent）。
/// </summary>
public sealed record LaunchAccount(
    string Name,
    string Uuid,
    string Type,
    string AccessToken,
    string UserType,
    string Xuid,
    string ClientId,
    string UserProperties,
    string? AuthlibServer,
    string? AuthlibJar)
{
    public static LaunchAccount Guest { get; } = new(
        "Player", Accounts.OfflineUuid("Player"), AccountTypes.Offline, "0", "legacy", "", "0", "{}", null, null);

    public static LaunchAccount From(AccountEntry? account, string? authlibJar)
    {
        if (account is null) return Guest;

        var name = account.Name.Length > 0 ? account.Name : "Player";
        var uuid = account.Uuid.Length > 0 ? account.Uuid : Accounts.OfflineUuid(name);
        return account.Type switch
        {
            AccountTypes.Authlib => new LaunchAccount(
                name, uuid, AccountTypes.Authlib, account.AccessToken, "mojang", "", "0", "{}",
                account.ServerUrl, authlibJar),
            AccountTypes.Msa => new LaunchAccount(
                name, uuid, AccountTypes.Msa, account.AccessToken, "msa", account.Xuid, "0", "{}",
                null, null),
            _ => new LaunchAccount(
                name, Accounts.OfflineUuid(name), AccountTypes.Offline, "0", "legacy", "", "0", "{}",
                null, null),
        };
    }
}

/// <summary>
/// 启动配置汇总：本次启动要用到的所有 settings.json / instance.json 字段，
/// 一次性解析成强类型对象，启动器（MinecraftLauncher）不再到处翻 JsonNode。
///
/// 优先级（与旧版 ipc.ts 一致）：
/// <list type="number">
/// <item>内存：实例 memoryMB &gt; 自动估算（只有 memoryMode=auto 时）&gt; 全局 memoryMB；</item>
/// <item>窗口：实例 window{mode,width,height} &gt; 全局 windowMode/windowWidth/windowHeight；</item>
/// <item>JVM 参数：全局 jvmArgs（数组或字符串）+ 实例 jvmArgs，后者在最后（可覆盖前者）；</item>
/// <item>游戏参数：实例 gameArgs（数组或字符串）+ 自动进服参数。</item>
/// </list>
/// </summary>
public sealed class LaunchOptions
{
    // ---- 内存 ------------------------------------------------------------
    public int MemoryMb { get; init; } = 8192;
    /// <summary>内存来源说明：自动 / 实例覆盖 / 全局设置（写日志用）。</summary>
    public string MemorySource { get; init; } = "全局设置";
    public bool MemoryOptimize { get; init; }
    public int ModCount { get; init; }

    // ---- GC --------------------------------------------------------------
    public string GcMode { get; init; } = GcModes.DefaultMode;
    /// <summary>用户自定义 JVM 参数（已去掉空项，未剥 GC 旗标——那一步由 launcher 做）。</summary>
    public IReadOnlyList<string> UserJvmArgs { get; init; } = Array.Empty<string>();

    // ---- 窗口 ------------------------------------------------------------
    public WindowSize Window { get; init; } = WindowSizing.Default;

    // ---- 启动器行为 ------------------------------------------------------
    public string LauncherVisibility { get; init; } = "keep";
    public string ProcessPriority { get; init; } = "normal";

    // ---- 实例高级设置 ----------------------------------------------------
    public string PreLaunchCommand { get; init; } = string.Empty;
    public string AutoJoinServer { get; init; } = string.Empty;
    public IReadOnlyList<string> ExtraGameArgs { get; init; } = Array.Empty<string>();

    /// <summary>本次启动使用的账户身份（离线 / 微软 / 皮肤站）。</summary>
    public LaunchAccount Account { get; init; } = LaunchAccount.Guest;

    /// <summary>用户是否配了 JVM 参数（决定日志里要不要打出来）。</summary>
    public bool HasUserJvmArgs => UserJvmArgs.Count > 0;

    /// <summary>解析可见性计划。</summary>
    public VisibilityPlan Visibility => PlanVisibility(LauncherVisibility);

    /// <summary>
    /// 读取 settings.json + instance.json，合并成启动配置。
    /// </summary>
    /// <param name="paths">数据根。</param>
    /// <param name="instance">目标实例。</param>
    /// <param name="launcherSize">启动器客户区尺寸（窗口模式 launcher 用）。</param>
    /// <param name="workArea">主屏工作区尺寸（窗口模式 maximized 用）。</param>
    public static LaunchOptions Load(
        CmcPaths paths,
        InstanceInfo instance,
        (int Width, int Height)? launcherSize = null,
        (int Width, int Height)? workArea = null,
        AccountEntry? account = null,
        string? authlibJar = null)
    {
        var settings = ReadObject(Path.Combine(paths.DataDir, "settings.json"));
        var inst = ReadObject(Path.Combine(instance.Dir, "CMC", "instance.json"));

        // ---- 内存 --------------------------------------------------------
        var modsDir = Path.Combine(instance.GameDir(paths), "mods");
        var modable = !string.IsNullOrWhiteSpace(instance.Loader) &&
                      !instance.Loader.Equals("vanilla", StringComparison.OrdinalIgnoreCase);
        var modCount = MemoryModel.CountMods(modsDir);

        var memoryMode = Str(settings, "memoryMode", "custom").Trim().ToLowerInvariant();
        var globalMb = Int(settings, "memoryMB", 8192);
        var instanceMb = IntOrNull(inst, "memoryMB") ?? instance.MemoryMb;

        int memoryMb;
        string memorySource;
        if (instanceMb is > 0)
        {
            memoryMb = MemoryModel.Clamp(instanceMb.Value);
            memorySource = $"实例覆盖 {instanceMb.Value} MB";
        }
        else if (memoryMode == "auto")
        {
            if (MemoryModel.TryReadSystemMemory(out _, out var availableMb))
            {
                memoryMb = MemoryModel.AutoMb(availableMb, modCount, modable);
                memorySource = $"自动估算（可用 {MemoryModel.FormatGb(availableMb)}，{modCount} 个 Mod）";
            }
            else
            {
                memoryMb = MemoryModel.Clamp(globalMb);
                memorySource = "自动估算失败（读不到物理内存），回退全局设置";
            }
        }
        else
        {
            memoryMb = MemoryModel.Clamp(globalMb);
            memorySource = "全局设置";
        }

        // ---- 窗口 --------------------------------------------------------
        var instWindow = inst?["window"] as JsonObject;
        var windowMode = instWindow is not null
            ? Str(instWindow, "mode", Str(settings, "windowMode", "default"))
            : Str(settings, "windowMode", "default");
        var windowWidth = instWindow is not null
            ? Int(instWindow, "width", Int(settings, "windowWidth", WindowSizing.DefaultWidth))
            : Int(settings, "windowWidth", WindowSizing.DefaultWidth);
        var windowHeight = instWindow is not null
            ? Int(instWindow, "height", Int(settings, "windowHeight", WindowSizing.DefaultHeight))
            : Int(settings, "windowHeight", WindowSizing.DefaultHeight);

        var window = WindowSizing.Resolve(
            windowMode, windowWidth, windowHeight, launcherSize, workArea, ReadRememberedWindow(instance));

        // ---- 参数 --------------------------------------------------------
        var userJvmArgs = new List<string>();
        userJvmArgs.AddRange(ArgsOf(settings?["jvmArgs"]));
        userJvmArgs.AddRange(ArgsOf(inst?["jvmArgs"]));
        userJvmArgs.AddRange(SplitArgs(instance.JvmArgs));

        var extraGameArgs = new List<string>();
        extraGameArgs.AddRange(ArgsOf(inst?["gameArgs"]));
        extraGameArgs.AddRange(SplitArgs(instance.GameArgs));

        return new LaunchOptions
        {
            MemoryMb = memoryMb,
            MemorySource = memorySource,
            MemoryOptimize = Flag(settings, "memoryOptimize"),
            ModCount = modCount,
            GcMode = Str(settings, "gcMode", GcModes.DefaultMode),
            UserJvmArgs = userJvmArgs.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray(),
            Window = window,
            LauncherVisibility = Str(settings, "launcherVisibility", "keep"),
            ProcessPriority = Str(settings, "processPriority", "normal"),
            PreLaunchCommand = Str(inst, "preLaunchCommand"),
            AutoJoinServer = Str(inst, "autoJoinServer"),
            ExtraGameArgs = extraGameArgs.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray(),
            Account = LaunchAccount.From(account, authlibJar),
        };
    }

    /// <summary>
    /// 可见性模式 → 动作计划。至少支持 hide / keep / minimize，另含旧版全部取值：
    /// <list type="bullet">
    /// <item><c>hide</c> / <c>hide-exit-reopen</c>：启动后隐藏，退出后恢复；</item>
    /// <item><c>minimize</c>：启动后最小化，退出后不处理（用户自己还原）；</item>
    /// <item><c>keep</c>：什么都不做；</item>
    /// <item><c>close</c> / <c>hide-exit-close</c>：启动后隐藏，退出后关闭启动器；</item>
    /// </list>
    /// </summary>
    public static VisibilityPlan PlanVisibility(string? mode)
    {
        return (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "close" => new VisibilityPlan(WindowAction.Hide, WindowAction.Close, "启动后隐藏，游戏退出后关闭启动器"),
            "hide-exit-close" => new VisibilityPlan(WindowAction.Hide, WindowAction.Close, "启动后隐藏，游戏退出后关闭启动器"),
            "hide" or "hide-exit-reopen" or "hide-exit-show" or "hide-reopen" => new VisibilityPlan(WindowAction.Hide, WindowAction.Show, "启动后隐藏，游戏退出后恢复显示"),
            "minimize" => new VisibilityPlan(WindowAction.Minimize, WindowAction.None, "启动后最小化"),
            "keep" or "show" or "none" or "" => new VisibilityPlan(WindowAction.None, WindowAction.None, "保持显示"),
            _ => new VisibilityPlan(WindowAction.None, WindowAction.None, "保持显示（未知取值按 keep 处理）"),
        };
    }

    /// <summary>可见性计划的一句话说明（日志用）。</summary>
    public static string DescribeVisibility(string? mode) => PlanVisibility(mode).Description;

    /// <summary>
    /// 自动进服参数。目标版本 1.20.1 支持 <c>--server host --port port</c>
    /// （1.20 起也有 <c>--quickPlayMultiplayer host:port</c>，但 --server/--port 兼容所有版本
    /// 和 Forge 的启动器包装，旧版 CMC 一直用这两个，故沿用）。
    /// 地址支持 <c>host</c> / <c>host:port</c> / <c>[::1]:25565</c>。
    /// </summary>
    public static string[] AutoJoinArgs(string? raw)
    {
        var address = (raw ?? string.Empty).Trim();
        if (address.Length == 0) return Array.Empty<string>();

        var match = Regex.Match(address, @"^\[?([^\]]+?)\]?(?::(\d{1,5}))?$");
        if (!match.Success) return Array.Empty<string>();

        var host = match.Groups[1].Value.Trim();
        if (host.Length == 0) return Array.Empty<string>();

        var port = 25565;
        if (match.Groups[2].Success)
        {
            if (!int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
                port is < 1 or > 65535)
            {
                port = 25565;
            }
        }

        return new[] { "--server", host, "--port", port.ToString(CultureInfo.InvariantCulture) };
    }

    /// <summary>按空白切参数，支持双引号包裹（与旧版 splitExtraArgs 一致）。</summary>
    public static List<string> SplitArgs(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        foreach (Match match in Regex.Matches(raw, "\"([^\"]*)\"|(\\S+)"))
        {
            var value = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(value)) list.Add(value.Trim());
        }
        return list;
    }

    // ---- JSON 读取（settings.json / instance.json 缺字段、类型不对都不能炸） ----

    private static JsonObject? ReadObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static JsonNode? Node(JsonObject? root, string key)
        => root is not null && root.TryGetPropertyValue(key, out var value) ? value : null;

    private static string Str(JsonObject? root, string key, string fallback = "")
    {
        var node = Node(root, key);
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text ?? fallback;
        return fallback;
    }

    private static bool Flag(JsonObject? root, string key)
    {
        var node = Node(root, key);
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag)) return flag;
            if (value.TryGetValue<int>(out var number)) return number != 0;
            if (value.TryGetValue<string>(out var text))
                return text.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes";
        }
        return false;
    }

    private static int Int(JsonObject? root, string key, int fallback)
        => IntOrNull(root, key) ?? fallback;

    private static int? IntOrNull(JsonObject? root, string key)
    {
        var node = Node(root, key);
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<double>(out var real)) return (int)Math.Round(real);
        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    /// <summary>参数节点可能是数组，也可能是空格分隔的字符串（旧版两种写法都有）。</summary>
    private static IEnumerable<string> ArgsOf(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var text) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
            yield break;
        }

        if (node is JsonValue single && single.TryGetValue<string>(out var raw) &&
            !string.IsNullOrWhiteSpace(raw))
        {
            foreach (var arg in SplitArgs(raw)) yield return arg;
        }
    }

    /// <summary>实例 <c>CMC/window.json</c> 的 {width,height}（记住上次窗口大小）。</summary>
    private static (int Width, int Height)? ReadRememberedWindow(InstanceInfo instance)
    {
        var obj = ReadObject(Path.Combine(instance.Dir, "CMC", "window.json"));
        var width = IntOrNull(obj, "width");
        var height = IntOrNull(obj, "height");
        if (width is >= WindowSizing.MinSize && height is >= WindowSizing.MinSize)
        {
            return (width.Value, height.Value);
        }
        return null;
    }
}
