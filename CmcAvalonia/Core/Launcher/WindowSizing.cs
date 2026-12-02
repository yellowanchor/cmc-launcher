using System;
using System.Collections.Generic;

namespace CmcAvalonia.Core.Launcher;

/// <summary>窗口模式（对齐旧版 core/windowSize.ts 的 WindowMode + PCL 的 5 种）。</summary>
public enum WindowMode
{
    /// <summary>不传窗口参数，让 MC 用默认 854×480。</summary>
    Default,

    /// <summary><c>--fullscreen</c>（同时写进 options.txt 的 fullscreen:true）。</summary>
    Fullscreen,

    /// <summary>最大化：传主屏「工作区」尺寸（旧版行为，不是 --fullscreen）。</summary>
    Maximized,

    /// <summary>自定义宽高。</summary>
    Custom,

    /// <summary>与启动器窗口同尺寸。</summary>
    Launcher,

    /// <summary>记住上次窗口大小（实例 CMC/window.json），没有记录就用默认。</summary>
    Remember,
}

/// <summary>解析后的窗口尺寸：<see cref="Args"/> 直接拼到游戏参数里。</summary>
public sealed record WindowSize(WindowMode Mode, bool FullScreen, int Width, int Height, string Source)
{
    /// <summary>占位符用的宽高（--width/--height 一定会传，默认值 854×480）。</summary>
    public int WidthOr(int fallback) => Width > 0 ? Width : fallback;
    public int HeightOr(int fallback) => Height > 0 ? Height : fallback;
}

/// <summary>
/// 窗口尺寸解析：移植旧版 <c>core/windowSize.ts</c> 的 <c>resolveWindowSize</c> + <c>windowArgs</c>。
///
/// 说明：
/// <list type="bullet">
/// <item>default 不传参数（MC 自己用 854×480 窗口）；</item>
/// <item>fullscreen 传 <c>--fullscreen</c>；</item>
/// <item>maximized 在 1.20.1 没有「最大化」参数，用主屏工作区宽高 + 正常窗口实现（与旧版一致，
/// 全屏只能靠 F11，所以这里不传 --fullscreen）；</item>
/// <item>custom 传 <c>--width W --height H</c>，宽高夹在 100–99999；</item>
/// <item>remember 用实例 CMC/window.json 记下的上次尺寸，没有就回 default。</item>
/// </list>
/// </summary>
public static class WindowSizing
{
    public const int DefaultWidth = 854;
    public const int DefaultHeight = 480;
    public const int MinSize = 100;
    public const int MaxSize = 99999;

    /// <summary>默认尺寸（PCL/MC 默认 854×480，比例 16:9）。</summary>
    public static WindowSize Default { get; } =
        new(WindowMode.Default, false, DefaultWidth, DefaultHeight, "默认 854×480（不传参数）");

    /// <summary>把字符串解析成窗口模式（未知值按 default 处理）。</summary>
    public static WindowMode Parse(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "fullscreen" => WindowMode.Fullscreen,
            "maximized" => WindowMode.Maximized,
            "custom" => WindowMode.Custom,
            "launcher" or "launcher-size" => WindowMode.Launcher,
            "remember" or "last" => WindowMode.Remember,
            _ => WindowMode.Default,
        };
    }

    /// <summary>
    /// 解析最终窗口尺寸。参数里「实例值」已经由调用方合并好。
    /// </summary>
    /// <param name="mode">windowMode / instance.window.mode。</param>
    /// <param name="width">配置里的宽（custom 用）。</param>
    /// <param name="height">配置里的高（custom 用）。</param>
    /// <param name="launcherSize">启动器客户区尺寸（launcher 用）。</param>
    /// <param name="workArea">主屏工作区尺寸（maximized 用，不含任务栏）。</param>
    /// <param name="remembered">上次记住的尺寸（remember 用）。</param>
    public static WindowSize Resolve(
        string? mode,
        int width,
        int height,
        (int Width, int Height)? launcherSize = null,
        (int Width, int Height)? workArea = null,
        (int Width, int Height)? remembered = null)
        => Resolve(Parse(mode), width, height, launcherSize, workArea, remembered);

    public static WindowSize Resolve(
        WindowMode mode,
        int width,
        int height,
        (int Width, int Height)? launcherSize = null,
        (int Width, int Height)? workArea = null,
        (int Width, int Height)? remembered = null)
    {
        switch (mode)
        {
            case WindowMode.Fullscreen:
                return new WindowSize(mode, true, 0, 0, "全屏（--fullscreen）");

            case WindowMode.Custom:
            {
                var w = ClampSize(width);
                var h = ClampSize(height);
                return new WindowSize(mode, false, w, h, $"自定义 {w}×{h}");
            }

            case WindowMode.Launcher:
            {
                var w = launcherSize?.Width ?? 0;
                var h = launcherSize?.Height ?? 0;
                if (w < MinSize || h < MinSize) return Default with { Source = "与启动器相同（尺寸读不到，回退默认）" };
                return new WindowSize(mode, false, ClampSize(w), ClampSize(h), $"与启动器相同 {w}×{h}");
            }

            case WindowMode.Maximized:
            {
                var w = workArea?.Width ?? 0;
                var h = workArea?.Height ?? 0;
                if (w < MinSize || h < MinSize) return Default with { Source = "最大化（工作区读不到，回退默认）" };
                return new WindowSize(mode, false, ClampSize(w), ClampSize(h), $"最大化 {w}×{h}（工作区尺寸）");
            }

            case WindowMode.Remember:
            {
                if (remembered is { Width: >= MinSize, Height: >= MinSize } last)
                {
                    return new WindowSize(mode, false, ClampSize(last.Width), ClampSize(last.Height),
                        $"上次窗口 {last.Width}×{last.Height}");
                }
                // 没有记录时也保留 Remember 模式：写端（GameWindowMemory）要靠 Mode 判断该不该记尺寸，
                // 退回 Default 会让「第一次用记住模式」永远记不上，形成死循环。
                return new WindowSize(WindowMode.Remember, false, DefaultWidth, DefaultHeight,
                    "记住上次（无记录，回退默认 854×480）");
            }

            default:
                return Default;
        }
    }

    /// <summary>
    /// 转成游戏参数：fullscreen → <c>--fullscreen</c>；其余非 default 且宽高有效 → <c>--width W --height H</c>。
    /// </summary>
    public static string[] Args(WindowSize size)
    {
        if (size.Mode == WindowMode.Fullscreen) return new[] { "--fullscreen" };
        if (size.Mode == WindowMode.Default) return Array.Empty<string>();
        if (size.Width < MinSize || size.Height < MinSize) return Array.Empty<string>();
        return new[] { "--width", size.Width.ToString(), "--height", size.Height.ToString() };
    }

    /// <summary>给人看的一句话（日志用）。</summary>
    public static string Describe(WindowSize size) => size.Source;

    private static int ClampSize(int value) => Math.Max(MinSize, Math.Min(MaxSize, value));
}
