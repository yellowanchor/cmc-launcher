using System;
using System.Collections.Generic;
using System.Linq;
using CmcAvalonia.Core.Install;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>整合包规模档位。数量按「安装文件数」算（含依赖库与资源包），不是 Mod 数。</summary>
public enum PackScale
{
    Light,
    Standard,
    Large,
}

/// <summary>
/// 规模预算。取整的依据：一个 1.21 客户端整合包，直接 Mod + 依赖库 + 资源包在 80 个文件左右很常见；
/// 超过 120 个文件时首次启动分配内存、加载时间都会明显变差，所以设硬上限而不是软提醒。
/// </summary>
public static class PackBudgets
{
    public const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;

    public static int MaxFiles(PackScale scale) => scale switch
    {
        PackScale.Light => 40,
        PackScale.Standard => 80,
        _ => 120,
    };

    /// <summary>依赖库单独设上限：依赖是被计划里的 Mod 拖进来的，不能反过来挤掉用户要的玩法 Mod。</summary>
    public static int MaxDependencyFiles(PackScale scale) => scale switch
    {
        PackScale.Light => 12,
        PackScale.Standard => 28,
        _ => 45,
    };

    public static string Id(PackScale scale) => scale switch
    {
        PackScale.Light => "light",
        PackScale.Standard => "standard",
        _ => "large",
    };

    public static string Label(PackScale scale) => scale switch
    {
        PackScale.Light => "轻量（≤40 个文件，≤8 GB）",
        PackScale.Standard => "标准（≤80 个文件，≤8 GB）",
        _ => "大型（≤120 个文件，≤8 GB）",
    };

    public static bool TryParse(string? text, out PackScale scale)
    {
        var value = (text ?? string.Empty).Trim().ToLowerInvariant();
        switch (value)
        {
            case "light":
            case "lite":
            case "small":
            case "轻量":
            case "小":
                scale = PackScale.Light;
                return true;
            case "standard":
            case "normal":
            case "medium":
            case "标准":
            case "中":
                scale = PackScale.Standard;
                return true;
            case "large":
            case "big":
            case "大型":
            case "大":
                scale = PackScale.Large;
                return true;
            default:
                scale = PackScale.Standard;
                return false;
        }
    }
}

/// <summary>调用方（CLI 或 M2 的窗口）填的原始请求，允许留空由规划器补默认值。</summary>
public sealed class PackRequest
{
    /// <summary>用中文写玩法描述，例如「类似机械动力+枪械的科技整合包，带任务书」。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>空 = 最新正式版。</summary>
    public string McVersion { get; set; } = string.Empty;

    /// <summary>auto/fabric/quilt/forge/neoforge，空 = auto。</summary>
    public string Loader { get; set; } = string.Empty;

    /// <summary>空 = 该 MC 版本最新稳定版。</summary>
    public string LoaderVersion { get; set; } = string.Empty;

    public PackScale Scale { get; set; } = PackScale.Standard;

    /// <summary>不要的 Mod / 玩法关键词（中文别名会在 CompatRules 里展开）。</summary>
    public List<string> Excludes { get; set; } = new();

    /// <summary>M2 安装时的实例名；空 = 规划器按描述自动起名。</summary>
    public string InstanceName { get; set; } = string.Empty;

    /// <summary>只做规则规划，不问模型。</summary>
    public bool ForceRule { get; set; }

    /// <summary>可选覆盖：服务商 / 模型 / 地址；留空用设置页的 AI 配置。</summary>
    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public PackRequest Clone() => new()
    {
        Description = Description,
        McVersion = McVersion,
        Loader = Loader,
        LoaderVersion = LoaderVersion,
        Scale = Scale,
        Excludes = new List<string>(Excludes),
        InstanceName = InstanceName,
        ForceRule = ForceRule,
        Provider = Provider,
        Model = Model,
        BaseUrl = BaseUrl,
    };
}

/// <summary>补完默认值后的请求。求解器只依赖这个类型，方便脱离网络自测。</summary>
public sealed class NormalizedRequest
{
    public string Description { get; init; } = string.Empty;

    public string McVersion { get; init; } = string.Empty;

    public LoaderKind LoaderKind { get; init; } = LoaderKind.NeoForge;

    public string LoaderTag { get; init; } = "neoforge";

    public string LoaderLabel { get; init; } = "NeoForge";

    public string LoaderVersion { get; init; } = string.Empty;

    public PackScale Scale { get; init; } = PackScale.Standard;

    public IReadOnlyList<string> Excludes { get; init; } = Array.Empty<string>();

    public string InstanceName { get; init; } = string.Empty;

    public bool AiUsed { get; init; }

    public int MaxFiles => PackBudgets.MaxFiles(Scale);

    public int MaxDependencyFiles => PackBudgets.MaxDependencyFiles(Scale);
}

/// <summary>加载器相关的纯函数，放这里是为了让规划器与自测共用同一套规则。</summary>
public static class PackLoaders
{
    public static string Tag(LoaderKind kind) => kind switch
    {
        LoaderKind.Fabric => "fabric",
        LoaderKind.Quilt => "quilt",
        LoaderKind.Forge => "forge",
        LoaderKind.NeoForge => "neoforge",
        _ => string.Empty,
    };

    public static bool TryParse(string? text, out LoaderKind kind)
    {
        var value = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0 || value == "auto")
        {
            kind = LoaderKind.NeoForge;
            return false;
        }

        foreach (var candidate in LoaderKinds.All)
        {
            if (value == LoaderKinds.Id(candidate))
            {
                kind = candidate;
                return true;
            }
        }

        kind = LoaderKind.NeoForge;
        return false;
    }

    /// <summary>
    /// MC 1.20.2 起 NeoForge 才支持（1.20.1 是 Forge 分支），所以「自动」按这个分界选。
    /// 快照版本号（24w14a）解析不出数字，一律回退 Forge（NeoForge 没有快照版）。
    /// </summary>
    public static LoaderKind DefaultFor(string mcVersion)
    {
        var version = ParseMc(mcVersion);
        return version is not null && version >= new Version(1, 20, 2) ? LoaderKind.NeoForge : LoaderKind.Forge;
    }

    public static Version? ParseMc(string mcVersion)
    {
        var text = (mcVersion ?? string.Empty).Trim();
        var cut = text.IndexOf('-');
        if (cut > 0) text = text[..cut];
        return Version.TryParse(text, out var version) ? version : null;
    }
}

/// <summary>规划中的一条需求线：模型把玩法拆成的中间产物，检索与选择都以它为单位。</summary>
public sealed class PackLine
{
    public string Id { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    /// <summary>core / optimization / optional / dependencies。</summary>
    public string Group { get; set; } = "core";

    public List<string> Queries { get; set; } = new();

    public List<string> Categories { get; set; } = new();

    public int Count { get; set; } = 4;
}
