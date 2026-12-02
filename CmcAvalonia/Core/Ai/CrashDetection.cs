using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Ai;

/// <summary>
/// 一次崩溃判定结果（由 <see cref="MinecraftLauncher"/> 在原有判定之后回调出来，
/// 判定逻辑本身不变）。AI 崩溃分析只吃这个对象，不重新判断一次。
/// </summary>
public sealed class CrashDetection
{
    public required InstanceInfo Instance { get; init; }
    public required int ExitCode { get; init; }
    public required double Seconds { get; init; }
    public required bool SawStopping { get; init; }
    public string? Hint { get; init; }
    public required string Verdict { get; init; }

    /// <summary>进程退出前最后 60 行输出（MinecraftLauncher 里的 tail）。</summary>
    public IReadOnlyList<string> RecentLines { get; init; } = Array.Empty<string>();

    public DateTime DetectedAt { get; } = DateTime.Now;

    /// <summary>崩溃类型：非 0 退出码 / 0 退出但没看到 Stopping! 且时间很短。</summary>
    public string Kind => ExitCode != 0 ? "exit-nonzero" : "short-exit";

    public string KindLabel => ExitCode != 0
        ? $"非 0 退出码（{ExitCode}）"
        : "快速退出（退出码 0，但没有 Stopping 标记）";
}
