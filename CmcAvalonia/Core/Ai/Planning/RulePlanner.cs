using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CmcAvalonia.Core.Content;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 规则模式：不问模型，按「固定 6 条需求线 + 下载量」生成计划。
/// 它有两个用途：AI 不可用时保底，以及作为自测里求解器的确定性输入。
/// </summary>
public static class RulePlanner
{
    public static IReadOnlyList<PackLine> Lines(PackScale scale)
    {
        var main = scale switch
        {
            PackScale.Light => 3,
            PackScale.Standard => 4,
            _ => 5,
        };

        return new List<PackLine>
        {
            Line("optimization", "优化", "optimization", main,
                new[] { "optimization", "fps", "performance" }, new[] { "optimization" }),
            Line("utility", "实用工具", "core", main,
                new[] { "utility mods", "quality of life" }, new[] { "utility" }),
            Line("map", "地图与小地图", "core", scale == PackScale.Light ? 1 : 2,
                new[] { "minimap", "world map" }, new[] { "utility", "adventure" }),
            Line("storage", "存储与整理", "core", main,
                new[] { "storage", "item sorting" }, new[] { "storage" }),
            Line("library", "前置库", "dependencies", scale == PackScale.Light ? 2 : 3,
                new[] { "library", "api" }, new[] { "library" }),
            Line("decoration", "装饰与建筑", "core", main,
                new[] { "decoration", "building blocks" }, new[] { "decoration" }),
        };
    }

    private static PackLine Line(string id, string label, string group, int count, string[] queries, string[] categories) => new()
    {
        Id = id,
        Label = label,
        Group = group,
        Count = Math.Max(1, count),
        Queries = queries.ToList(),
        Categories = categories.ToList(),
    };

    /// <summary>按下载量为每条线取 Top N。下载量不是质量证明，但作为「能跑、有人用」的代理指标比随机强。</summary>
    public static List<PlanPick> Picks(
        IReadOnlyDictionary<string, List<string>> candidates,
        IReadOnlyDictionary<string, ContentHit> pool,
        IReadOnlyList<PackLine> lines)
    {
        var picks = new List<PlanPick>();
        foreach (var line in lines)
        {
            if (!candidates.TryGetValue(line.Id, out var ids) || ids.Count == 0) continue;
            picks.AddRange(PicksFor(ids, pool, line));
        }

        return picks;
    }

    public static List<PlanPick> PicksFor(
        IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, ContentHit> pool,
        PackLine line)
    {
        var hits = new List<ContentHit>();
        foreach (var id in ids)
        {
            if (pool.TryGetValue(id, out var hit) && hit is not null) hits.Add(hit);
        }

        return hits
            .OrderByDescending(hit => hit.Downloads)
            .ThenBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, line.Count))
            .Select(hit => new PlanPick
            {
                LineId = line.Id,
                ProjectId = hit.Id,
                Group = line.Group,
                Source = "rule",
                Reason = "热门" + line.Label + "，" + DownloadsText(hit.Downloads),
            })
            .ToList();
    }

    public static string DownloadsText(long downloads)
    {
        if (downloads >= 10000)
        {
            var tenThousands = downloads / 10000.0;
            return "下载量 " + tenThousands.ToString("0.#", CultureInfo.InvariantCulture) + " 万";
        }

        return "下载量 " + downloads.ToString("N0", CultureInfo.InvariantCulture);
    }
}
