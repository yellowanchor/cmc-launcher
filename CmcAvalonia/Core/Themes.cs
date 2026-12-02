using System;
using System.Collections.Generic;
using System.Linq;

namespace CmcAvalonia.Core;

/// <summary>
/// 一套主题预设：Id 写进 CMC/theme.json，Name/Description 只用于设置页展示。
/// 11 个颜色与 App.axaml 里的资源键一一对应，切换主题 = 同时改写这 11 个 Color 资源。
/// </summary>
public sealed class ThemePreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }

    // 背景/表面（从最深到最浅）
    public required string Ink950 { get; init; }
    public required string Ink900 { get; init; }
    public required string Ink850 { get; init; }
    public required string Ink800 { get; init; }
    public required string Ink700 { get; init; }

    // 强调色
    public required string Accent { get; init; }
    public required string AccentDim { get; init; }
    public required string AccentOn { get; init; }

    // 文字
    public required string Text { get; init; }
    public required string TextSoft { get; init; }
    public required string Muted { get; init; }

    /// <summary>设置页色卡上的 3 个色块：底色 / 卡片色 / 强调色。</summary>
    public IReadOnlyList<string> Swatches => new[] { Ink950, Ink900, Accent };

    /// <summary>深色预设用深色标题栏/深色 Fluent 控件；light 预设切到浅色变体。</summary>
    public bool IsLight => Id == "light";

    public static ThemePreset? Find(string? id) =>
        ThemePresets.All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>内置 6 套预设。dark 与改造前的启动器配色完全一致，是默认值。</summary>
public static class ThemePresets
{
    public static readonly IReadOnlyList<ThemePreset> All = new[]
    {
        new ThemePreset
        {
            Id = "dark",
            Name = "暗夜绿",
            Description = "改造前的默认配色：近黑底 + 荧光绿强调。",
            Ink950 = "#070B10",
            Ink900 = "#0B1018",
            Ink850 = "#101722",
            Ink800 = "#151E2B",
            Ink700 = "#1D2937",
            Accent = "#3DD68C",
            AccentDim = "#2AAE73",
            AccentOn = "#061018",
            Text = "#E6EDF6",
            TextSoft = "#C7D3E2",
            Muted = "#8A99AC"
        },
        new ThemePreset
        {
            Id = "ocean",
            Name = "深海蓝",
            Description = "冷调海蓝，适合夜间长时间使用。",
            Ink950 = "#040B14",
            Ink900 = "#081524",
            Ink850 = "#0E1F31",
            Ink800 = "#14293E",
            Ink700 = "#1F3D57",
            Accent = "#4CC9F0",
            AccentDim = "#2E9BC4",
            AccentOn = "#04121A",
            Text = "#E8F4FB",
            TextSoft = "#C3D8E7",
            Muted = "#7E99AE"
        },
        new ThemePreset
        {
            Id = "sakura",
            Name = "樱花粉",
            Description = "暗紫底 + 樱花粉，柔和不刺眼。",
            Ink950 = "#170D12",
            Ink900 = "#20131A",
            Ink850 = "#2A1A23",
            Ink800 = "#35212C",
            Ink700 = "#4A2F3D",
            Accent = "#FF7FA6",
            AccentDim = "#E05C86",
            AccentOn = "#2A0A15",
            Text = "#FCEAF1",
            TextSoft = "#EAC8D5",
            Muted = "#B78E9F"
        },
        new ThemePreset
        {
            Id = "forest",
            Name = "森林",
            Description = "墨绿底 + 嫩叶绿，偏自然的暗色方案。",
            Ink950 = "#06110A",
            Ink900 = "#0A1A10",
            Ink850 = "#102518",
            Ink800 = "#173120",
            Ink700 = "#264733",
            Accent = "#7ED957",
            AccentDim = "#58B23A",
            AccentOn = "#08170A",
            Text = "#EBF7E7",
            TextSoft = "#CADFC3",
            Muted = "#88A184"
        },
        new ThemePreset
        {
            Id = "mono",
            Name = "极简灰",
            Description = "无彩度灰阶，强调色也是浅灰，最克制的一套。",
            Ink950 = "#0A0A0A",
            Ink900 = "#121212",
            Ink850 = "#1A1A1A",
            Ink800 = "#232323",
            Ink700 = "#333333",
            Accent = "#D4D4D4",
            AccentDim = "#A3A3A3",
            AccentOn = "#0A0A0A",
            Text = "#F5F5F5",
            TextSoft = "#C9C9C9",
            Muted = "#8C8C8C"
        },
        new ThemePreset
        {
            Id = "light",
            Name = "明亮",
            Description = "浅灰底 + 深色文字，白天/亮光环境下更清楚。",
            Ink950 = "#F3F5F8",
            Ink900 = "#FFFFFF",
            Ink850 = "#EDF1F6",
            Ink800 = "#E1E8F0",
            Ink700 = "#C8D3DF",
            Accent = "#0A8058",
            AccentDim = "#076B49",
            AccentOn = "#FFFFFF",
            Text = "#101828",
            TextSoft = "#344054",
            Muted = "#667085"
        }
    };

    public static ThemePreset Default => All[0];
}
