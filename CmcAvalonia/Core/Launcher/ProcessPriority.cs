using System;
using System.Diagnostics;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 游戏进程优先级：移植旧版 <c>util/processPriority.ts</c> 的 PCL 映射：
/// <c>high → AboveNormal</c>、<c>normal → Normal</c>、<c>low → BelowNormal</c>。
/// （注意：PCL 的「高」是 AboveNormal 而不是 High，避免把游戏提到实时级拖死系统。）
/// </summary>
public static class ProcessPriority
{
    /// <summary>规范化：只认 high/normal/low，其它一律 normal。</summary>
    public static string Normalize(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "high" => "high",
            "low" => "low",
            _ => "normal",
        };
    }

    /// <summary>映射成 Windows 的 PriorityClass。</summary>
    public static ProcessPriorityClass ToClass(string? priority) => Normalize(priority) switch
    {
        "high" => ProcessPriorityClass.AboveNormal,
        "low" => ProcessPriorityClass.BelowNormal,
        _ => ProcessPriorityClass.Normal,
    };

    /// <summary>
    /// 给已经 spawn 的进程设置优先级。失败（权限/进程已退出）只记日志，不中断启动。
    /// </summary>
    public static bool Apply(Process process, string? priority, Action<string> log)
    {
        var normalized = Normalize(priority);
        try
        {
            process.PriorityClass = ToClass(normalized);
            return true;
        }
        catch (Exception ex)
        {
            log($"设置进程优先级失败（{normalized}）：{ex.Message}（游戏仍会继续启动）");
            return false;
        }
    }

    /// <summary>给人看的标签。</summary>
    public static string Label(string? priority) => Normalize(priority) switch
    {
        "high" => "高（AboveNormal）",
        "low" => "低（BelowNormal）",
        _ => "正常（Normal）",
    };
}
