using System;
using System.Collections.Generic;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Net;

/// <summary>
/// 下载源与 URL 改写（对应旧版 <c>src/main/net/urls.ts</c>）。
///
/// 设置里的 <c>download.source</c> 有两个取值族：旧版写的是
/// <c>official-first</c> / <c>mirror-first</c>，任务书里简写成 official / mirror。
/// 两种写法这里都认：只要字符串里带 "mirror" 就走镜像优先，其余按官方优先。
/// </summary>
public static class DownloadUrls
{
    /// <summary>BMCLAPI 镜像根（Mojang 系资源的国内镜像）。</summary>
    public const string Bmclapi = "https://bmclapi2.bangbang93.com";

    public const string VersionManifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    public const string AssetBase = "https://resources.download.minecraft.net";
    public const string LibraryBase = "https://libraries.minecraft.net";

    public const string FabricMeta = "https://meta.fabricmc.net";
    public const string QuiltMeta = "https://meta.quiltmc.org";
    public const string ForgeMaven = "https://maven.minecraftforge.net";
    public const string NeoForgeMaven = "https://maven.neoforged.net/releases";
    public const string ForgePromotions = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json";

    /// <summary>官方域名 → 镜像路径的映射（顺序敏感：先长前缀再短前缀）。</summary>
    private static readonly (string From, string To)[] MirrorPrefixes =
    {
        ("https://launchermeta.mojang.com", Bmclapi),
        ("https://piston-meta.mojang.com", Bmclapi),
        ("https://piston-data.mojang.com", Bmclapi),
        ("https://resources.download.minecraft.net", Bmclapi + "/assets"),
        ("https://libraries.minecraft.net", Bmclapi + "/libraries"),
    };

    /// <summary>把官方 URL 改写成镜像 URL；不是 Mojang 域名时原样返回。</summary>
    public static string Mirror(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        if (url.StartsWith(Bmclapi, StringComparison.OrdinalIgnoreCase)) return url;

        foreach (var (from, to) in MirrorPrefixes)
        {
            if (url.StartsWith(from, StringComparison.OrdinalIgnoreCase))
            {
                return to + url.Substring(from.Length);
            }
        }
        return url;
    }

    /// <summary>按设置给出候选 URL（先用的排前面），并去掉重复项。</summary>
    public static string[] Candidates(string url, bool mirrorFirst)
    {
        if (string.IsNullOrEmpty(url)) return Array.Empty<string>();

        var mirror = Mirror(url);
        var official = Unmirror(url);

        var list = new List<string>(2);
        if (mirrorFirst)
        {
            list.Add(mirror);
            if (!string.Equals(mirror, official, StringComparison.OrdinalIgnoreCase)) list.Add(official);
        }
        else
        {
            list.Add(official);
            if (!string.Equals(mirror, official, StringComparison.OrdinalIgnoreCase)) list.Add(mirror);
        }
        return list.ToArray();
    }

    /// <summary>已经是镜像 URL 时，还原成官方 URL 作为备用候选。</summary>
    public static string Unmirror(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        if (!url.StartsWith(Bmclapi, StringComparison.OrdinalIgnoreCase)) return url;

        var rest = url.Substring(Bmclapi.Length);
        if (rest.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
            return AssetBase + rest.Substring("/assets".Length);
        if (rest.StartsWith("/libraries/", StringComparison.OrdinalIgnoreCase))
            return LibraryBase + rest.Substring("/libraries".Length);
        // /mc/... /version/... 这类跨路径的镜像没有一一对应的官方地址，保持原样
        return url;
    }

    /// <summary><c>download.source</c> / <c>download.versionSource</c> → 是否镜像优先。</summary>
    public static bool IsMirrorFirst(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return true; // 默认镜像优先
        var text = source.Trim().ToLowerInvariant();
        if (text.Contains("mirror")) return true;
        if (text.Contains("official")) return false;
        return true;
    }

    public static string SourceLabel(bool mirrorFirst) => mirrorFirst ? "镜像 (BMCLAPI)" : "官方 (Mojang)";
}
