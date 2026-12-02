using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CmcAvalonia.Core.Launcher;

/// <summary>一次 GC 预设解析的结果。</summary>
/// <param name="Mode">规范化后的模式 id（settings.json 里的 gcMode）。</param>
/// <param name="Engine">给人看的引擎名（日志用，如「ZGC（分代）」「G1GC（回退）」）。</param>
/// <param name="Args">要追加到 JVM 参数里的 GC 旗标。</param>
/// <param name="FallbackNote">发生回退时的一句话说明（null 表示没有回退）。</param>
/// <param name="G1Family">是否属于 G1 系（内存优化参数要不要追加 G1 调优项就靠它）。</param>
public sealed record GcPlan(string Mode, string Engine, string[] Args, string? FallbackNote, bool G1Family);

/// <summary>
/// GC 参数预设：移植旧版 <c>core/gc.ts</c> 的 <c>gcArgs</c> + <c>shared/gc.ts</c> 的 <c>pickGcEngine</c>。
///
/// 规则：
/// <list type="bullet">
/// <item>ZGC 在 Windows 上需要 build ≥ 17763（1809），Java 15+ 才有 ZGC；</item>
/// <item>「分代 ZGC」需要 Java 21+（21/22 要显式 <c>-XX:+ZGenerational</c>，23+ 默认就是分代）；</item>
/// <item>Shenandoah 在 Windows 上需要 Java 18+；</item>
/// <item>不支持的组合一律回退到 G1GC，并把回退原因写进日志；</item>
/// <item>Java 24+ 追加 <c>-XX:+UseCompactObjectHeaders</c>（JEP 519）；</item>
/// <item>用户的 jvmArgs 里原有的 GC 旗标会先被剥掉，避免出现两个收集器。</item>
/// </list>
/// </summary>
public static class GcModes
{
    /// <summary>默认预设：调优 G1GC（与 settings.json / PCL 默认一致）。</summary>
    public const string DefaultMode = "tuned-g1gc";

    private const int ZgcMinWindowsBuild = 17763;

    /// <summary>识别「收集器/GC 调优」类旗标，用于从用户自定义 JVM 参数里剥掉。</summary>
    private static readonly Regex GcArgPattern = new(
        @"^-XX:[+-]?(Use\w+GC|ZGenerational|UseCompactObjectHeaders|G1\w+Percent|G1\w+Size|(Max|Min)(GCPauseMillis|HeapFreeRatio))",
        RegexOptions.Compiled);

    /// <summary>把 settings.json 里可能五花八门的取值规范成预设 id（未知值回落到调优 G1）。</summary>
    public static string Normalize(string? raw)
    {
        var mode = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return mode switch
        {
            "default" or "jvm-default" or "jvm" or "none" => "default",
            "g1gc" or "g1" or "standard-g1gc" => "g1gc",
            "tuned-g1gc" or "tuned-g1" or "tuned" => "tuned-g1gc",
            "zgc" or "auto-zgc" => "auto-zgc",
            "generational-zgc" or "zgc-generational" or "gen-zgc" => "generational-zgc",
            "shenandoah" => "shenandoah",
            "serial" or "serialgc" => "serial",
            "parallel" or "parallelgc" => "parallel",
            "custom" => "custom",
            "" => DefaultMode,
            _ => DefaultMode,
        };
    }

    /// <summary>预设的中文标签（日志/提示用）。</summary>
    public static string Label(string? mode) => Normalize(mode) switch
    {
        "default" => "默认（JVM 自带）",
        "g1gc" => "标准 G1GC",
        "tuned-g1gc" => "调优 G1GC",
        "auto-zgc" => "自动 ZGC",
        "generational-zgc" => "分代 ZGC",
        "shenandoah" => "Shenandoah",
        "serial" => "SerialGC",
        "parallel" => "ParallelGC",
        "custom" => "自定义（不追加 GC 参数）",
        _ => "调优 G1GC",
    };

    /// <summary>
    /// 按 Java 大版本 / Windows build 生成 GC 参数。
    /// </summary>
    /// <param name="mode">settings.json 的 gcMode。</param>
    /// <param name="javaMajor">实际要用的 Java 大版本（如 17、21、25）。</param>
    /// <param name="windowsBuild">Windows build 号（非 Windows 传 null）。</param>
    public static GcPlan Build(string? mode, int javaMajor, int? windowsBuild)
    {
        var normalized = Normalize(mode);

        switch (normalized)
        {
            case "custom":
                return new GcPlan(normalized, "自定义（不追加 GC 参数）", Array.Empty<string>(), null, false);

            case "default":
                return new GcPlan(normalized, "JVM 默认", Array.Empty<string>(), null, false);

            case "serial":
                return new GcPlan(normalized, "SerialGC", new[] { "-XX:+UseSerialGC" }, null, false);

            case "parallel":
                return new GcPlan(normalized, "ParallelGC", new[] { "-XX:+UseParallelGC" }, null, false);

            case "shenandoah":
                if (windowsBuild is not null && javaMajor < 18)
                {
                    return FallbackToG1(normalized, javaMajor,
                        $"Shenandoah 在 Windows 上需要 Java 18+，当前是 Java {javaMajor}，已回退为 G1GC");
                }
                return new GcPlan(normalized, "Shenandoah", new[] { "-XX:+UnlockExperimentalVMOptions", "-XX:+UseShenandoahGC" }, null, false);

            case "generational-zgc":
                if (javaMajor < 21)
                {
                    return FallbackToG1(normalized, javaMajor,
                        $"分代 ZGC 需要 Java 21+，当前是 Java {javaMajor}，已回退为 G1GC");
                }
                if (windowsBuild is < ZgcMinWindowsBuild)
                {
                    return FallbackToG1(normalized, javaMajor,
                        $"ZGC 在 Windows 上需要 build {ZgcMinWindowsBuild}+，当前是 {windowsBuild}，已回退为 G1GC");
                }
                return ZgcPlan(normalized, javaMajor, generational: true);

            case "auto-zgc":
                if (javaMajor < 15)
                {
                    return FallbackToG1(normalized, javaMajor,
                        $"ZGC 需要 Java 15+，当前是 Java {javaMajor}，已回退为 G1GC");
                }
                if (windowsBuild is < ZgcMinWindowsBuild)
                {
                    return FallbackToG1(normalized, javaMajor,
                        $"ZGC 在 Windows 上需要 build {ZgcMinWindowsBuild}+，当前是 {windowsBuild}，已回退为 G1GC");
                }
                // Java 21+ 的 ZGC 默认就是分代（旧版 21/22 需要显式开关，这里跟随旧版行为）
                return ZgcPlan(normalized, javaMajor, generational: javaMajor >= 21);

            default:
                return G1Plan(normalized, javaMajor, tuned: normalized != "g1gc");
        }
    }

    /// <summary>从用户自定义 JVM 参数里剥掉所有 GC 旗标（避免和预设冲突）。</summary>
    public static List<string> StripGcArgs(IEnumerable<string> args)
    {
        var kept = new List<string>();
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            if (GcArgPattern.IsMatch(arg.Trim())) continue;
            kept.Add(arg);
        }
        return kept;
    }

    /// <summary>
    /// --add-opens：Java 9+ 给 Forge/Mod 反射用。
    /// 旧版 Electron 没有追加，但 Forge 47 在 Java 17 上会刷一堆 inaccessible 警告，
    /// 这些参数只是消音、不改变行为，随预设一起加更稳。
    /// （保持为空数组，等有需要再打开，避免擅自改变旧版行为。）
    /// </summary>
    public static string[] AddOpens(int javaMajor) => Array.Empty<string>();

    private static GcPlan ZgcPlan(string mode, int javaMajor, bool generational)
    {
        var args = new List<string> { "-XX:+UnlockExperimentalVMOptions" };
        if (javaMajor >= 24) args.Add("-XX:+UseCompactObjectHeaders");
        args.Add("-XX:+UseZGC");
        // JDK 21/22 的分代 ZGC 仍是实验特性，需要显式开启；JDK 23 起默认分代。
        if (generational && javaMajor is 21 or 22) args.Add("-XX:+ZGenerational");

        var engine = javaMajor >= 21 ? "ZGC（分代）" : "ZGC";
        return new GcPlan(mode, engine, args.ToArray(), null, false);
    }

    private static GcPlan G1Plan(string mode, int javaMajor, bool tuned)
    {
        var args = new List<string> { "-XX:+UnlockExperimentalVMOptions" };
        if (javaMajor >= 24) args.Add("-XX:+UseCompactObjectHeaders");

        // 与旧版 core/gc.ts 一致：标准 G1 也带这四项基础调优
        args.Add("-XX:+UseG1GC");
        args.Add("-XX:G1NewSizePercent=20");
        args.Add("-XX:G1ReservePercent=20");
        args.Add("-XX:G1HeapRegionSize=32M");
        args.Add("-XX:MaxGCPauseMillis=50");

        if (tuned)
        {
            args.Add("-XX:+PerfDisableSharedMem");
            if (javaMajor <= 7) args.Add("-XX:MaxPermSize=512m");
            if (javaMajor == 8) args.Add("-XX:+ParallelRefProcEnabled");
            if (javaMajor >= 12)
            {
                args.Add("-XX:MinHeapFreeRatio=25");
                args.Add("-XX:MaxHeapFreeRatio=40");
            }
        }
        else if (javaMajor <= 7)
        {
            args.Add("-XX:MaxPermSize=512m");
        }

        return new GcPlan(mode, tuned ? "G1GC（调优）" : "G1GC", args.ToArray(), null, true);
    }

    private static GcPlan FallbackToG1(string mode, int javaMajor, string note)
    {
        // 回退时仍要带上真实 Java 大版本：Java 8 需要 +ParallelRefProcEnabled，
        // Java <= 7 才需要 -XX:MaxPermSize，传 0 会误判成远古 Java 而多出不认识的参数。
        var g1 = G1Plan(mode, javaMajor, tuned: true);
        return g1 with { Engine = "G1GC（回退）", FallbackNote = note };
    }
}
