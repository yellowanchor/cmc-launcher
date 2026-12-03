using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Net;

namespace CmcAvalonia.Core.Install;

/// <summary>
/// 跑 Forge / NeoForge 安装器之前的「预热」：把安装器自己要下载的库文件先用启动器自己的
/// 下载器（带 BMCLAPI 镜像 + 重试）拉到 <c>libraries/</c> 里。
///
/// 为什么需要它：安装器是用 java 直接 new HttpURLConnection 下载的，不认启动器的镜像设置。
/// 国内直连 <c>maven.neoforged.net</c> 经常 connect timeout（2026-12-03 实测 12 秒超时、
/// 安装器直接以退出码 1 结束、报 "These libraries failed to download"）。
/// 我们先把文件放到位，安装器校验到本地文件已存在就会跳过网络请求。
/// </summary>
public static class InstallerPrelude
{
    /// <summary>官方 Maven → BMCLAPI 镜像的地址前缀替换表（镜像站国内可直连）。</summary>
    private static readonly (string From, string To)[] MirrorRewrites =
    {
        ("https://maven.neoforged.net/releases/", "https://bmclapi2.bangbang93.com/maven/"),
        ("https://maven.minecraftforge.net/", "https://bmclapi2.bangbang93.com/maven/"),
        ("https://files.minecraftforge.net/maven/", "https://bmclapi2.bangbang93.com/maven/"),
    };

    /// <summary>
    /// 预拉安装器需要的库。返回 (下载数, 跳过数, 失败列表)；失败不抛异常，交给安装器自己再试一次。
    /// </summary>
    public static async Task<(int Downloaded, int Skipped, List<string> Failed)> PrefetchAsync(
        CmcPaths paths,
        Downloader downloader,
        string installerJar,
        Action<string> log,
        CancellationToken ct)
    {
        var downloaded = 0;
        var skipped = 0;
        var failed = new List<string>();

        var items = ReadArtifacts(installerJar, log);
        if (items.Count == 0)
        {
            log("安装器预热：安装器里没有可预下载的库清单，跳过");
            return (0, 0, failed);
        }

        log($"安装器预热：安装器声明了 {items.Count} 个库文件，先本地补齐（命中镜像，避免安装器直连超时）");

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            var dest = Path.Combine(paths.LibrariesDir, item.Path);
            var urls = BuildUrls(item.Url);

            try
            {
                var fetched = await downloader.DownloadAsync(
                    new DownloadItem(urls, dest, item.Sha1, item.Size, item.Label),
                    null,
                    ct).ConfigureAwait(false);

                if (fetched) downloaded += 1;
                else skipped += 1;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                // 单个库失败不算致命：安装器自己还会再试，这里只记录
                failed.Add(item.Label + " → " + error.Message);
                log($"安装器预热：{item.Label} 下载失败（{error.Message}），交给安装器重试");
            }
        }

        log($"安装器预热：完成 {downloaded} 个、已存在 {skipped} 个、失败 {failed.Count} 个");
        return (downloaded, skipped, failed);
    }

    /// <summary>官方地址 + 镜像地址一起给下载器，镜像优先（列表顺序即优先顺序）。</summary>
    private static string[] BuildUrls(string url)
    {
        var list = new List<string>();

        foreach (var (from, to) in MirrorRewrites)
        {
            if (url.StartsWith(from, StringComparison.OrdinalIgnoreCase) && url.Length > from.Length)
            {
                list.Add(to + url[from.Length..]);
                break;
            }
        }

        if (!list.Contains(url, StringComparer.OrdinalIgnoreCase)) list.Add(url);
        return list.ToArray();
    }

    private sealed record Artifact(string Path, string Url, string? Sha1, long? Size, string Label);

    /// <summary>从安装器 jar 里读 install_profile.json / version.json 的 libraries[].downloads.artifact。</summary>
    private static List<Artifact> ReadArtifacts(string installerJar, Action<string> log)
    {
        var result = new List<Artifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!File.Exists(installerJar)) return result;

            using var zip = ZipFile.OpenRead(installerJar);
            foreach (var entryName in new[] { "install_profile.json", "version.json" })
            {
                var entry = zip.GetEntry(entryName);
                if (entry is null) continue;

                using var stream = entry.Open();
                using var reader = new StreamReader(stream);
                var text = reader.ReadToEnd();
                if (text.Length == 0) continue;

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(text);
                }
                catch (Exception error)
                {
                    log($"安装器预热：{entryName} 解析失败（{error.Message}），跳过");
                    continue;
                }

                if (node?["libraries"] is not JsonArray libraries) continue;

                foreach (var library in libraries.OfType<JsonObject>())
                {
                    var name = library["name"]?.GetValue<string>();
                    var artifact = library["downloads"]?["artifact"] as JsonObject;
                    var path = artifact?["path"]?.GetValue<string>();
                    var url = artifact?["url"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(url)) continue;
                    if (!seen.Add(path)) continue;

                    result.Add(new Artifact(
                        path!,
                        url!,
                        artifact?["sha1"]?.GetValue<string>(),
                        artifact?["size"] is JsonValue sizeValue && sizeValue.TryGetValue<long>(out var size) ? size : null,
                        name ?? Path.GetFileName(path)));
                }
            }
        }
        catch (Exception error)
        {
            log($"安装器预热：读取安装器清单失败（{error.Message}），跳过预热");
        }

        return result;
    }
}
