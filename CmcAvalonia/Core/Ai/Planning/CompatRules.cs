using System;
using System.Collections.Generic;
using System.Linq;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 同类互斥表与中文排除词别名。
///
/// 为什么必须内置：Modrinth 的 project API 不返回 modId，两个 Mod 是否同类、
/// 是否互斥只能靠人工整理的 slug 表；这些组合装在一起会直接崩客户端或功能互相打架。
/// 表只收「确定互斥」的，宁可漏也不误杀。
/// </summary>
public static class CompatRules
{
    private sealed record Group(string Name, string[] Slugs);

    private static readonly Group[] Groups =
    {
        new("优化核心", new[] { "sodium", "embeddium", "rubidium", "magnesium", "optifine" }),
        new("光影加载", new[] { "iris", "oculus", "optifine" }),
        new("配方查看", new[] { "jei", "rei", "emi" }),
        new("小地图", new[] { "xaeros-minimap", "journeymap" }),
        new("区块加载", new[] { "ftb-chunks", "chunk-loaders" }),
    };

    /// <summary>中文/缩写排除词 → Modrinth 上能匹配的英文 slug。</summary>
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["机械动力"] = new[] { "create" },
        ["create"] = new[] { "create" },
        ["钠"] = new[] { "sodium" },
        ["sodium"] = new[] { "sodium" },
        ["光影"] = new[] { "iris", "optifine" },
        ["iris"] = new[] { "iris" },
        ["optifine"] = new[] { "optifine" },
        ["小地图"] = new[] { "xaeros-minimap", "journeymap" },
        ["jei"] = new[] { "jei" },
        ["rei"] = new[] { "rei" },
        ["emi"] = new[] { "emi" },
        ["ae2"] = new[] { "ae2" },
        ["应用能源"] = new[] { "ae2" },
        ["任务书"] = new[] { "ftb-quests", "better-questing" },
        ["魔法"] = new[] { "botania", "ars-nouveau" },
        ["科技"] = new[] { "mekanism", "thermal-expansion" },
    };

    /// <summary>返回 slug 所属的互斥组名；不在表里返回 null。</summary>
    public static string? GroupOf(string? slug)
    {
        var value = (slug ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0) return null;
        foreach (var group in Groups)
        {
            if (group.Slugs.Any(s => string.Equals(s, value, StringComparison.Ordinal))) return group.Name;
        }

        return null;
    }

    /// <summary>两个 slug 是否属于同一互斥组（不同组可以共存，例如 sodium + iris）。</summary>
    public static bool Conflicts(string? slugA, string? slugB)
    {
        var a = GroupOf(slugA);
        var b = GroupOf(slugB);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.Ordinal);
    }

    /// <summary>展开一个排除词：中文别名查表，英文按逗号/空格切开。</summary>
    public static IReadOnlyList<string> Expand(string? keyword)
    {
        var value = (keyword ?? string.Empty).Trim().TrimStart('-').Trim();
        if (value.Length == 0) return Array.Empty<string>();
        if (Aliases.TryGetValue(value, out var mapped)) return mapped;

        var tokens = value
            .Split(new[] { ',', '，', ' ', '\t', '/', '、' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => t.Length > 0)
            .Distinct()
            .ToList();
        if (tokens.Count > 1) return tokens;

        return new[] { value.ToLowerInvariant() };
    }

    /// <summary>命中了任一排除词（slug 精确/带连字符前后缀，或标题包含）。</summary>
    public static bool IsExcluded(string? slug, string? title, IReadOnlyList<string> excludes)
    {
        if (excludes.Count == 0) return false;

        var normalizedSlug = (slug ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedTitle = (title ?? string.Empty).ToLowerInvariant();

        foreach (var exclude in excludes)
        {
            foreach (var token in Expand(exclude))
            {
                if (token.Length == 0) continue;
                if (normalizedSlug.Length > 0)
                {
                    if (string.Equals(normalizedSlug, token, StringComparison.Ordinal)) return true;
                    if (normalizedSlug.StartsWith(token + "-", StringComparison.Ordinal)) return true;
                    if (normalizedSlug.EndsWith("-" + token, StringComparison.Ordinal)) return true;
                    if (normalizedSlug.Contains("-" + token + "-", StringComparison.Ordinal)) return true;
                }

                if (normalizedTitle.Length > 0 && normalizedTitle.Contains(token, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
