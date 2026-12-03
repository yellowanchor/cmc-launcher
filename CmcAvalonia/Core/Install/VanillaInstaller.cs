using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Install;

/// <summary>一次安装请求。</summary>
public sealed class InstallRequest
{
    /// <summary>目标版本目录名（versions/&lt;VersionId&gt;）。</summary>
    public required string VersionId { get; init; }

    /// <summary>解析用的版本 id（原版 = VersionId；加载器 = 加载器 json 的 id，里面带 inheritsFrom）。</summary>
    public string? SourceVersion { get; init; }

    /// <summary>对应的原版版本号（加载器安装时必填）。</summary>
    public string? McVersion { get; init; }

    /// <summary>instance.json 里的显示名，默认 = VersionId。</summary>
    public string? DisplayName { get; init; }

    /// <summary>是否重写 versions/&lt;id&gt;/&lt;id&gt;.json（原版 true；加载器已由 LoaderInstaller 写好，false）。</summary>
    public bool WriteVersionJson { get; init; } = true;

    /// <summary>是否同时下载资源文件（约 300 MB，默认关闭）。</summary>
    public bool DownloadAssets { get; init; }

    public string LoaderType { get; init; } = string.Empty;
    public string LoaderVersion { get; init; } = string.Empty;
}

public sealed class InstallResult
{
    public string VersionId { get; init; } = string.Empty;
    public string McVersion { get; init; } = string.Empty;
    public int LibraryCount { get; init; }
    public int LibrarySkipped { get; init; }
    public long Bytes { get; init; }
    public bool AssetsDownloaded { get; init; }
}

/// <summary>
/// 原版安装（对应旧版 <c>src/main/core/install.ts:installVanilla</c>）：
/// 版本 json → 客户端 jar → libraries（含 natives）→ logging 配置 → 可选 assets → instance.json。
/// </summary>
public sealed class VanillaInstaller
{
    private readonly CmcPaths _paths;
    private readonly Downloader _downloader;
    private readonly Action<string> _log;

    public VanillaInstaller(CmcPaths paths, Downloader downloader, Action<string> log)
    {
        _paths = paths;
        _downloader = downloader;
        // 日志分流：安装/下载行同时落「下载日志」CMC/logs/download/YYYYMMDD.log，并保留 UI 回调。
        var sink = log ?? (_ => { });
        _log = message =>
        {
            AppLog.Write(LogCategory.Download, message);
            sink(message);
        };
    }

    public async Task<InstallResult> InstallAsync(
        InstallRequest request,
        Action<InstallProgress>? report = null,
        CancellationToken ct = default)
    {
        var progress = report ?? (_ => { });
        var source = request.SourceVersion ?? request.VersionId;
        var mirrorFirst = _downloader.Settings.MirrorFirst;

        // ---------- 1. 版本 json ----------
        progress(new InstallProgress { Phase = "version", Done = 0, Total = 1, Current = $"读取版本 {source}" });
        var manifest = await VersionMeta.LoadManifestAsync(_downloader, _paths, force: false, ct).ConfigureAwait(false);
        var sourceJson = await VersionMeta.GetJsonAsync(_downloader, _paths, source, manifest, ct).ConfigureAwait(false);

        if (request.WriteVersionJson)
        {
            var copy = sourceJson.DeepClone();
            copy["id"] = request.VersionId;
            Fs.WriteJson(VersionMeta.JsonPath(_paths, request.VersionId), copy);
            _log($"写入 versions/{request.VersionId}/{request.VersionId}.json");
        }

        var resolved = await VersionMeta.ResolveAsync(_downloader, _paths, request.VersionId, manifest, ct).ConfigureAwait(false);
        var mcVersion = request.McVersion ?? await GuessBaseVersionAsync(request.VersionId, manifest, ct).ConfigureAwait(false);
        var requiredJava = JavaRuntime.RequiredMajor(resolved);

        // ---------- 2. 客户端 jar ----------
        long totalBytes = 0;
        var client = VersionMeta.ClientJar(resolved);
        if (client is { Url: { Length: > 0 } clientUrl })
        {
            totalBytes += client.Value.Size;
            var dest = Path.Combine(_paths.VersionsDir, request.VersionId, request.VersionId + ".jar");
            progress(new InstallProgress
            {
                Phase = "client", Done = 0, Total = 1, BytesTotal = totalBytes, Current = $"{request.VersionId}.jar",
            });

            var downloaded = await _downloader.DownloadAsync(
                new DownloadItem(
                    DownloadUrls.Candidates(clientUrl, mirrorFirst),
                    dest,
                    client.Value.Sha1,
                    client.Value.Size > 0 ? client.Value.Size : null,
                    $"{request.VersionId}.jar"),
                null,
                ct).ConfigureAwait(false);

            _log(downloaded
                ? $"客户端 jar 已下载：{request.VersionId}.jar（{Humanize.Bytes(client.Value.Size)}）"
                : $"客户端 jar 已存在，跳过：{request.VersionId}.jar");

            progress(new InstallProgress
            {
                Phase = "client", Done = 1, Total = 1, BytesDone = client.Value.Size, BytesTotal = totalBytes,
            });
        }
        else
        {
            _log($"版本 {request.VersionId} 没有 downloads.client（很老的版本），跳过客户端 jar");
            progress(new InstallProgress { Phase = "client", Done = 1, Total = 1 });
        }

        // ---------- 3. libraries ----------
        var libraries = VersionMeta.ResolveLibraries(resolved);
        totalBytes += libraries.Sum(l => l.Size);

        var items = new List<DownloadItem>(libraries.Count);
        foreach (var library in libraries)
        {
            var dest = Path.Combine(_paths.LibrariesDir, library.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var urls = library.Urls.SelectMany(url => DownloadUrls.Candidates(url, mirrorFirst)).Distinct().ToArray();
            items.Add(new DownloadItem(urls, dest, library.Sha1, library.Size > 0 ? library.Size : null, library.Label));
        }

        _log($"版本 {request.VersionId} 需要 {items.Count} 个库文件（其中 {libraries.Count(l => l.Label.EndsWith("(native)", StringComparison.Ordinal))} 个 natives）");

        progress(new InstallProgress
        {
            Phase = "libraries", Done = 0, Total = items.Count, BytesTotal = totalBytes,
            Current = "解析库文件完成",
        });

        var lastReport = DateTime.MinValue;
        var batch = await _downloader.DownloadAllAsync(
            items,
            (done, total) =>
            {
                if (DateTime.Now - lastReport < TimeSpan.FromMilliseconds(200)) return;
                lastReport = DateTime.Now;
                progress(new InstallProgress
                {
                    Phase = "libraries", Done = done, Total = total, BytesTotal = totalBytes,
                });
            },
            (bytesDone, _) => progress(new InstallProgress
            {
                Phase = "libraries", Done = 0, Total = items.Count, BytesDone = bytesDone, BytesTotal = totalBytes,
            }),
            ct).ConfigureAwait(false);

        var librariesBytes = items.Where(i => i.Size is > 0).Sum(i => i.Size!.Value);
        if (batch.Failed.Count > 0)
        {
            var detail = string.Join("；", batch.Failed.Take(3).Select(f => $"{f.Item.Label}: {f.Error.Message}"));
            throw new IOException($"有 {batch.Failed.Count} 个库文件下载失败（{detail}）");
        }

        _log($"库文件完成：{batch.Total} 个（新下载 {batch.Done - batch.Skipped} 个，已存在 {batch.Skipped} 个）");

        // ---------- 4. logging 配置 ----------
        var logging = VersionMeta.LoggingConfig(resolved);
        if (logging is { Url: { Length: > 0 } loggingUrl })
        {
            var dest = Path.Combine(_paths.AssetsDir, "log_configs", logging.Value.Id);
            try
            {
                totalBytes += logging.Value.Size;
                await _downloader.DownloadAsync(
                    new DownloadItem(
                        DownloadUrls.Candidates(loggingUrl, mirrorFirst),
                        dest,
                        logging.Value.Sha1,
                        logging.Value.Size > 0 ? logging.Value.Size : null,
                        "日志配置"),
                    null,
                    ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // 日志配置缺失只影响崩溃日志格式，不该让整个安装失败
                _log($"日志配置下载失败（忽略）：{error.Message}");
            }
        }

        // ---------- 5. assets（默认不下载） ----------
        var assetsDone = false;
        if (request.DownloadAssets && VersionMeta.AssetIndex(resolved) is { } assetIndex)
        {
            assetsDone = await DownloadAssetsAsync(assetIndex, totalBytes, progress, ct).ConfigureAwait(false);
        }
        else if (!request.DownloadAssets)
        {
            _log("资源文件（assets）按设置跳过；缺贴图/声音时可在安装时勾选「同时下载资源文件」");
        }

        progress(new InstallProgress { Phase = "assets", Done = 1, Total = 1, BytesTotal = totalBytes });

        // ---------- 6. instance.json ----------
        InstanceMeta.Ensure(
            _paths,
            request.VersionId,
            string.IsNullOrEmpty(mcVersion) ? request.VersionId : mcVersion,
            request.LoaderType,
            request.LoaderVersion,
            request.DisplayName,
            _log);

        _log($"安装完成：{request.VersionId}（客户端 jar + {batch.Total - batch.Skipped} 个库文件，Java {requiredJava}+）");

        progress(new InstallProgress { Phase = "done", Done = 1, Total = 1, BytesTotal = totalBytes, BytesDone = totalBytes });

        return new InstallResult
        {
            VersionId = request.VersionId,
            McVersion = mcVersion,
            LibraryCount = batch.Total,
            LibrarySkipped = batch.Skipped,
            Bytes = (client?.Size ?? 0) + librariesBytes,
            AssetsDownloaded = assetsDone,
        };
    }

    /// <summary>沿 inheritsFrom 找到最底层的原版版本号。</summary>
    private async Task<string> GuessBaseVersionAsync(string id, VersionManifest manifest, CancellationToken ct)
    {
        var current = id;
        for (var depth = 0; depth < 8; depth++)
        {
            JsonNode? json = VersionMeta.ReadLocal(_paths, current);
            if (json is null)
            {
                try { json = await VersionMeta.GetJsonAsync(_downloader, _paths, current, manifest, ct).ConfigureAwait(false); }
                catch { return current; }
            }

            var parent = RuleMatcher.ReadString(json["inheritsFrom"]);
            if (parent.Length == 0) return current;
            current = parent;
        }
        return current;
    }

    /// <summary>下载 asset index + 全部 objects；返回是否真的下过。</summary>
    private async Task<bool> DownloadAssetsAsync(
        (string Id, string? Url, string? Sha1, long Size) index,
        long knownBytes,
        Action<InstallProgress> progress,
        CancellationToken ct)
    {
        var mirrorFirst = _downloader.Settings.MirrorFirst;
        var indexFile = Path.Combine(_paths.AssetsDir, "indexes", index.Id + ".json");

        if (index.Url is { Length: > 0 } indexUrl)
        {
            try
            {
                await _downloader.DownloadAsync(
                    new DownloadItem(
                        DownloadUrls.Candidates(indexUrl, mirrorFirst),
                        indexFile,
                        index.Sha1,
                        index.Size > 0 ? index.Size : null,
                        $"资源索引 {index.Id}"),
                    null,
                    ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                throw new IOException($"下载资源索引 {index.Id} 失败：{error.Message}", error);
            }
        }

        if (!File.Exists(indexFile))
        {
            _log("没有可用的资源索引，跳过资源文件下载");
            return false;
        }

        var root = Fs.TryReadJson(indexFile);
        if (root?["objects"] is not JsonObject objects)
        {
            _log("资源索引里没有 objects，跳过");
            return false;
        }

        var items = new List<DownloadItem>(objects.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = knownBytes;

        foreach (var pair in objects)
        {
            if (pair.Value is not JsonObject entry) continue;
            var hash = RuleMatcher.ReadString(entry["hash"]);
            if (hash.Length < 2 || !seen.Add(hash)) continue;

            var size = entry["size"] is JsonValue value && value.TryGetValue<long>(out var parsed) ? parsed : 0;
            totalBytes += size;

            var prefix = hash.Substring(0, 2);
            var dest = Path.Combine(_paths.AssetsDir, "objects", prefix, hash);
            var url = $"{DownloadUrls.AssetBase}/{prefix}/{hash}";
            items.Add(new DownloadItem(DownloadUrls.Candidates(url, mirrorFirst), dest, hash, size > 0 ? size : null, Path.GetFileName(pair.Key)));
        }

        _log($"资源文件：{items.Count} 个 object，合计 {Humanize.Bytes(totalBytes - knownBytes)}");

        var batch = await _downloader.DownloadAllAsync(
            items,
            (done, total) => progress(new InstallProgress
            {
                Phase = "assets", Done = done, Total = total, BytesTotal = totalBytes,
            }),
            (bytesDone, _) => progress(new InstallProgress
            {
                Phase = "assets", Done = 0, Total = items.Count, BytesDone = knownBytes + bytesDone, BytesTotal = totalBytes,
            }),
            ct).ConfigureAwait(false);

        if (batch.Failed.Count > 0)
        {
            _log($"有 {batch.Failed.Count} 个资源文件下载失败（首次进游戏可能缺声音/贴图）：{batch.Failed[0].Item.Label} {batch.Failed[0].Error.Message}");
        }
        else
        {
            _log($"资源文件完成：{batch.Total} 个（已存在 {batch.Skipped} 个）");
        }
        return true;
    }
}
