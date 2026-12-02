using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 内存模型：自动估算（移植旧版 <c>core/memory.ts</c> 的 PCL GetRam 四段算法）、
/// 512 MB 对齐、1024–32768 夹紧，以及「启动前内存优化」的 JVM 参数。
/// </summary>
public static class MemoryModel
{
    /// <summary>滑杆/估算的步进：512 MB。</summary>
    public const int StepMb = 512;

    /// <summary>下限：1024 MB（新版要求，旧版 memory.ts 是 512）。</summary>
    public const int MinMb = 1024;

    /// <summary>上限：32768 MB（新版要求，旧版 memory.ts 是 65536）。</summary>
    public const int MaxMb = 32768;

    /// <summary>把任意值夹到 [1024, 32768] 并 512 对齐（四舍五入，与旧版 slider 一致）。</summary>
    public static int Clamp(int raw)
    {
        var stepped = (int)Math.Round(raw / (double)StepMb) * StepMb;
        return Math.Max(MinMb, Math.Min(MaxMb, stepped));
    }

    /// <summary>
    /// 数 mods 目录里真正会加载的 Mod：<c>.jar</c> / <c>.zip</c> / <c>.litemod</c>，
    /// <c>.jar.disabled</c> 视为禁用、不算（与旧版 <c>countModFiles</c> 一致）。
    /// </summary>
    public static int CountMods(string? modsDir)
    {
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir)) return 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(modsDir))
            {
                var lower = Path.GetFileName(file).ToLowerInvariant();
                if (lower.EndsWith(".disabled", StringComparison.Ordinal)) continue;
                if (lower.EndsWith(".jar", StringComparison.Ordinal) ||
                    lower.EndsWith(".zip", StringComparison.Ordinal) ||
                    lower.EndsWith(".litemod", StringComparison.Ordinal))
                {
                    count += 1;
                }
            }
        }
        catch
        {
            // 目录读不了当作 0 个 Mod：自动内存会退化到原版档位，不是致命错误
        }
        return count;
    }

    /// <summary>
    /// PCL 兼容的自动内存（MB）。
    ///
    /// 四段目标（可装 Mod 的版本）：最低 <c>0.5 + mods/150</c>、T1 <c>1.5 + mods/90</c>、
    /// T2 <c>2.7 + mods/50</c>、T3 <c>4.5 + mods/25</c>（单位 GB）：
    /// <list type="number">
    /// <item>先给到 T1：100% 的当前可用内存；</item>
    /// <item>还够就按 70% 的可用增量补到 T2；</item>
    /// <item>再按 40% 补到 T3；</item>
    /// <item>最后富余时按 15% 再加一点。</item>
    /// </list>
    /// 结果还要留出系统余量（可用内存 - 1 GB），并夹到 [1024, 32768] 的 512 对齐值。
    /// </summary>
    public static int AutoMb(int availableMb, int modCount, bool modable)
    {
        var mods = Math.Max(0, modCount);
        var minimum = modable ? 0.5 + mods / 150.0 : 0.5;
        var target1 = modable ? 1.5 + mods / 90.0 : 1.5;
        var target2 = modable ? 2.7 + mods / 50.0 : 2.5;
        var target3 = modable ? 4.5 + mods / 25.0 : 4.0;

        double available = Math.Max(0, availableMb) / 1024.0;
        double give = 0;

        give += Math.Min(available, target1);
        available -= target1;

        if (available >= 0.1)
        {
            var delta = target2 - target1;
            give += Math.Min(available * 0.7, delta);
            available -= delta / 0.7;
        }

        if (available >= 0.1)
        {
            var delta = target3 - target2;
            give += Math.Min(available * 0.4, delta);
            available -= delta / 0.4;
        }

        if (available >= 0.1)
        {
            give += Math.Min(available * 0.15, target3);
        }

        var megabytes = Math.Max(give, minimum) * 1024;

        // 永远别把系统最后 1 GB 吃掉：Windows 自己、启动器和后台程序都要用
        var headroom = Math.Max(MinMb, availableMb - 1024);
        megabytes = Math.Min(megabytes, headroom);
        return Clamp((int)Math.Round(megabytes));
    }

    /// <summary>读取物理内存总量 / 当前可用量（MB）。非 Windows 或调用失败时返回 false。</summary>
    public static bool TryReadSystemMemory(out int totalMb, out int availableMb)
    {
        totalMb = 0;
        availableMb = 0;
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return false;
            totalMb = (int)(status.TotalPhys / 1024 / 1024);
            availableMb = (int)(status.AvailPhys / 1024 / 1024);
            return totalMb > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>`9216` → `9.0 GB`（与旧版 formatGB 一致，一位小数）。</summary>
    public static string FormatGb(int mb) => $"{Math.Max(0, mb) / 1024.0:0.0} GB";

    /// <summary>
    /// 「启动前进行内存优化」追加的 JVM 参数。
    ///
    /// 说明：旧版 Electron 的 <c>memoryOptimize</c> 实际行为是用 PowerShell 调
    /// <c>EmptyWorkingSet</c> 压缩其它进程的工作集（见旧版 <c>util/memoryOptimize.ts</c>），
    /// 并不是 JVM 参数。这里按新版任务要求做成「PCL 风格的内存调优参数」近似实现：
    /// <list type="bullet">
    /// <item>所有收集器都支持的空闲堆比例：<c>MinHeapFreeRatio=15 / MaxHeapFreeRatio=45</c>，
    /// 让 JVM 更早把空闲堆还给系统，减少常驻；</item>
    /// <item>如果当前预设是 G1 系（默认 / 标准 G1 / 调优 G1），再补 PCL 常用的
    /// <c>G1NewSizePercent / G1ReservePercent / G1HeapRegionSize / MaxGCPauseMillis</c>。
    /// 非 G1 预设（ZGC / Shenandoah / Serial / Parallel）绝不加 G1 参数，否则 JVM 会
    /// 因为收集器冲突直接起不来。</item>
    /// </list>
    /// </summary>
    public static string[] OptimizeArgs(bool g1Family)
    {
        var args = new List<string>
        {
            "-XX:MinHeapFreeRatio=15",
            "-XX:MaxHeapFreeRatio=45"
        };

        if (g1Family)
        {
            args.Add("-XX:G1NewSizePercent=20");
            args.Add("-XX:G1ReservePercent=20");
            args.Add("-XX:G1HeapRegionSize=32M");
            args.Add("-XX:MaxGCPauseMillis=50");
        }

        return args.ToArray();
    }

    // ---- kernel32!GlobalMemoryStatusEx --------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
