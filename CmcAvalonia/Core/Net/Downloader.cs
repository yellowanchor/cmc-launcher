using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Net;

/// <summary>
/// 下载器配置的一次性快照（对应旧版 <c>settings.download</c> + <c>settings.network</c> + <c>verifySsl</c>）。
/// 每次开始安装时重新 <see cref="From"/> 一次，用户改了设置不必重启启动器。
/// </summary>
public sealed class DownloadSettings
{
    /// <summary>镜像优先（true = BMCLAPI 先试，官方兜底）。</summary>
    public bool MirrorFirst { get; init; } = true;

    /// <summary>并发下载数（任务中心与批下载共用）。</summary>
    public int Concurrency { get; init; } = 4;

    /// <summary>单次连接 / 读超时（毫秒）。</summary>
    public int TimeoutMs { get; init; } = 20000;

    /// <summary>限速（KB/s），0 = 不限速。</summary>
    public int SpeedLimitKb { get; init; }

    /// <summary>失败重试次数（不含首次）。</summary>
    public int Retries { get; init; } = 2;

    /// <summary>HTTP 代理（http://host:port），空 = 跟随系统。</summary>
    public string Proxy { get; init; } = string.Empty;

    /// <summary>是否校验 https 证书（对应旧版 verifySsl）。</summary>
    public bool VerifySsl { get; init; } = true;

    public long SpeedLimitBps => SpeedLimitKb <= 0 ? 0 : SpeedLimitKb * 1024L;

    /// <summary>从 settings.json 读出当前配置，全部带旧版默认值兜底。</summary>
    public static DownloadSettings From(SettingsStore store) => new()
    {
        MirrorFirst = DownloadUrls.IsMirrorFirst(store.SectionText("download", "source", "mirror")),
        Concurrency = store.SectionInt("download", "concurrency", 4, 1, 32),
        TimeoutMs = store.SectionInt("download", "timeoutMs", 20000, 1000, 300000),
        SpeedLimitKb = store.SectionInt("download", "speedLimitKb", 0, 0, 1024 * 1024),
        Retries = store.SectionInt("network", "retries", 2, 0, 10),
        Proxy = store.SectionText("network", "proxy", string.Empty),
        VerifySsl = store.Flag("verifySsl", true),
    };

    public string Describe() =>
        $"下载源：{DownloadUrls.SourceLabel(MirrorFirst)} · 并发 {Concurrency} · " +
        $"限速 {(SpeedLimitKb <= 0 ? "无" : SpeedLimitKb + " KB/s")} · " +
        $"重试 {Retries} 次 · HTTPS 校验 {(VerifySsl ? "开启" : "关闭")}" +
        (string.IsNullOrWhiteSpace(Proxy) ? string.Empty : $" · 代理 {Proxy}");
}

/// <summary>单个待下载文件。</summary>
public sealed record DownloadItem(
    string[] Urls,
    string Dest,
    string? Sha1,
    long? Size,
    string Label)
{
    public DownloadItem(string url, string dest, string? sha1, long? size, string label)
        : this(new[] { url }, dest, sha1, size, label) { }
}

/// <summary>批量下载结果。</summary>
public sealed class DownloadBatchResult
{
    public int Total { get; init; }
    public int Done { get; init; }
    public int Skipped { get; init; }
    public List<(DownloadItem Item, Exception Error)> Failed { get; } = new();
}

/// <summary>
/// 限速流：把「已读字节应有的耗时」算出来，读得太快就用 Task.Delay 补齐
/// （与旧版 <c>RateLimiter</c> 同语义：目标耗时 = bytes / bps * 1000，只包 body，不包建连）。
/// </summary>
internal sealed class RateLimitStream : Stream
{
    private readonly Stream _inner;
    private readonly long _bytesPerSecond;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _sent;

    public RateLimitStream(Stream inner, long bytesPerSecond)
    {
        _inner = inner;
        _bytesPerSecond = bytesPerSecond;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        if (read > 0) Throttle(read).GetAwaiter().GetResult();
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0) await Throttle(read).ConfigureAwait(false);
        return read;
    }

    private async Task Throttle(int bytes)
    {
        if (_bytesPerSecond <= 0) return;
        _sent += bytes;
        var targetMs = _sent * 1000.0 / _bytesPerSecond;
        var wait = targetMs - _clock.Elapsed.TotalMilliseconds;
        if (wait > 1) await Task.Delay(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false);
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// 文件下载器（对应旧版 <c>src/main/net/download.ts</c> + <c>util/tls.ts</c> + <c>util/proxy.ts</c>）。
///
/// 语义：
///  <list type="bullet">
///    <item>重试：<c>network.retries</c> 次，间隔 500ms × 2^n（指数退避），每次换下一个候选 URL。</item>
///    <item>超时：<c>download.timeoutMs</c> 同时用于建连和「多久没收到字节」的读超时。</item>
///    <item>限速：<c>download.speedLimitKb</c>，通过 <see cref="RateLimitStream"/> 补齐耗时。</item>
///    <item>断点续传：先写 <c>&lt;dest&gt;.part</c>，已有 part 时带 <c>Range: bytes=N-</c>，服务端回 206 就续写。</item>
///    <item>校验：sha1 不符删掉文件重试；大小不符也当失败。</item>
///    <item>镜像：BMCLAPI 会 302 到真实文件，HttpClient 默认跟随。</item>
///  </list>
/// </summary>
public sealed class Downloader : IDisposable
{
    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly object _logGate = new();
    private DateTime _lastLog = DateTime.MinValue;

    public DownloadSettings Settings { get; }

    public Downloader(DownloadSettings settings, Action<string> log)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        // 日志分流：下载行同时落「下载日志」CMC/logs/download/YYYYMMDD.log（+ latest.log），
        // 并保留原来给 UI 的回调（不改公开签名，调用点无需改动）。
        var sink = log ?? (_ => { });
        _log = message =>
        {
            AppLog.Write(LogCategory.Download, message);
            sink(message);
        };

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None,
            // 旧版 verifySsl=false 时 Electron 直接放行所有证书错误，这里等价实现
            ServerCertificateCustomValidationCallback = settings.VerifySsl
                ? null
                : HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        };

        if (!string.IsNullOrWhiteSpace(settings.Proxy))
        {
            handler.Proxy = new WebProxy(settings.Proxy.Trim());
            handler.UseProxy = true;
        }

        _http = new HttpClient(handler)
        {
            // 超时交给每个请求自己的 CancellationToken（否则大文件会被整体超时打断）
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CmcAvalonia/1.0 (Minecraft launcher)");
    }

    // ===================== 文本 / JSON =====================

    /// <summary>取文本（带重试与候选 URL）。</summary>
    public async Task<string> GetTextAsync(string url, CancellationToken ct = default)
    {
        var urls = DownloadUrls.Candidates(url, Settings.MirrorFirst);
        Exception? last = null;

        for (var attempt = 0; attempt <= Settings.Retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var target = urls[Math.Min(attempt, urls.Length - 1)];
            try
            {
                using var timeout = IdleTimeout(ct);
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                }
                return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                last = error;
                if (attempt < Settings.Retries) await Task.Delay(500 * (1 << attempt), ct).ConfigureAwait(false);
            }
        }

        throw new IOException($"请求失败（{ShortUrl(url)}）：{last?.Message}", last);
    }

    public async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct = default)
    {
        var text = await GetTextAsync(url, ct).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(text) ?? throw new IOException("返回内容是空 JSON");
        }
        catch (Exception error) when (error is not IOException)
        {
            throw new IOException($"解析 JSON 失败（{ShortUrl(url)}）：{error.Message}", error);
        }
    }

    // ===================== 文件 =====================

    /// <summary>
    /// 下载一个文件。返回 true = 已下载，false = 本地已存在且大小匹配所以跳过。
    /// </summary>
    /// <param name="onProgress">(已下载字节, 总字节)，总字节未知时为 0；调用方负责节流。</param>
    public async Task<bool> DownloadAsync(
        DownloadItem item,
        Action<long, long>? onProgress,
        CancellationToken ct = default)
    {
        var dest = item.Dest;
        var dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 已经下载过：大小对得上就跳过（不重算 sha1，几千个库文件全量哈希太慢）
        if (File.Exists(dest))
        {
            var length = new FileInfo(dest).Length;
            if (item.Size is not > 0 || length == item.Size)
            {
                onProgress?.Invoke(length, item.Size ?? length);
                return false;
            }
            TryDelete(dest);
        }

        var part = dest + ".part";
        Exception? last = null;

        for (var attempt = 0; attempt <= Settings.Retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var url = item.Urls[Math.Min(attempt, Math.Max(0, item.Urls.Length - 1))];
            try
            {
                await DownloadOnceAsync(url, part, item, onProgress, ct).ConfigureAwait(false);

                if (!string.IsNullOrEmpty(item.Sha1))
                {
                    var actual = await Sha1FileAsync(part, ct).ConfigureAwait(false);
                    if (!string.Equals(actual, item.Sha1, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(part);
                        throw new IOException($"校验失败（期望 {ShortHash(item.Sha1)}，实际 {ShortHash(actual)}）");
                    }
                }

                if (item.Size is > 0)
                {
                    var length = new FileInfo(part).Length;
                    if (length != item.Size)
                    {
                        TryDelete(part);
                        throw new IOException($"大小不符（期望 {item.Size}，实际 {length}）");
                    }
                }

                TryDelete(dest);
                File.Move(part, dest);
                onProgress?.Invoke(item.Size ?? new FileInfo(dest).Length, item.Size ?? 0);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                last = error;
                if (attempt < Settings.Retries)
                {
                    var delay = 500 * (1 << attempt);
                    LogThrottled($"下载失败（{item.Label}）{error.Message}；{delay}ms 后重试第 {attempt + 1}/{Settings.Retries} 次");
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }

        throw new IOException($"下载 {item.Label} 失败：{last?.Message}", last);
    }

    /// <summary>一次尝试：可能续传、可能从零开始。</summary>
    private async Task DownloadOnceAsync(
        string url,
        string part,
        DownloadItem item,
        Action<long, long>? onProgress,
        CancellationToken ct)
    {
        var offset = File.Exists(part) ? new FileInfo(part).Length : 0;

        using var idle = IdleTimeout(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
            .ConfigureAwait(false);

        var resumed = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (offset > 0 && !resumed)
        {
            // 服务端不支持 Range：丢掉半截文件重新来
            TryDelete(part);
            offset = 0;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        var total = item.Size ?? (response.Content.Headers.ContentLength is { } length ? length + offset : 0);

        await using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        Stream source = Settings.SpeedLimitBps > 0 ? new RateLimitStream(body, Settings.SpeedLimitBps) : body;
        await using var file = new FileStream(
            part,
            resumed ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            useAsync: true);

        var buffer = new byte[64 * 1024];
        var done = offset;
        var clock = Stopwatch.StartNew();

        while (true)
        {
            // 每读一块就续一次读超时：卡住超过 timeoutMs 才中断
            idle.CancelAfter(Settings.TimeoutMs);
            var read = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
            if (read <= 0) break;

            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;

            if (clock.ElapsedMilliseconds >= 200)
            {
                clock.Restart();
                onProgress?.Invoke(done, total);
            }
        }

        await file.FlushAsync(ct).ConfigureAwait(false);
        onProgress?.Invoke(done, total);
    }

    /// <summary>并发下载一批文件，返回失败清单（不抛异常，交给调用方决定）。</summary>
    public async Task<DownloadBatchResult> DownloadAllAsync(
        IReadOnlyList<DownloadItem> items,
        Action<int, int>? onCount,
        Action<long, long>? onBytes,
        CancellationToken ct = default)
    {
        var failures = new List<(DownloadItem, Exception)>();
        var gate = new object();
        var perItem = new long[items.Count];
        var done = 0;
        var skipped = 0;
        var bytesDone = 0L;
        var bytesTotal = items.Where(i => i.Size is > 0).Sum(i => i.Size!.Value);

        var cursor = -1;
        async Task WorkerAsync()
        {
            while (true)
            {
                int index;
                lock (gate) index = ++cursor;
                if (index >= items.Count) return;

                ct.ThrowIfCancellationRequested();
                var item = items[index];
                try
                {
                    var downloaded = await DownloadAsync(
                        item,
                        (read, _) =>
                        {
                            // read 是该文件的累计字节，这里换算成增量再汇总
                            lock (gate)
                            {
                                var delta = Math.Max(0, read - perItem[index]);
                                perItem[index] = Math.Max(perItem[index], read);
                                bytesDone += delta;
                                onBytes?.Invoke(bytesDone, bytesTotal);
                            }
                        },
                        ct).ConfigureAwait(false);

                    lock (gate)
                    {
                        done++;
                        if (!downloaded) skipped++;
                        onCount?.Invoke(done, items.Count);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        done++;
                        failures.Add((item, error));
                        onCount?.Invoke(done, items.Count);
                    }
                }
            }
        }

        var workers = Enumerable.Range(0, Math.Max(1, Math.Min(Settings.Concurrency, Math.Max(1, items.Count))))
            .Select(_ => WorkerAsync())
            .ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);

        var result = new DownloadBatchResult { Total = items.Count, Done = done, Skipped = skipped };
        foreach (var failure in failures) result.Failed.Add(failure);
        return result;
    }

    // ===================== 工具 =====================

    private CancellationTokenSource IdleTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Settings.TimeoutMs);
        return cts;
    }

    private void LogThrottled(string message)
    {
        lock (_logGate)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastLog).TotalSeconds < 2) return;
            _lastLog = now;
        }
        _log(message);
    }

    public static async Task<string> Sha1FileAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var sha1 = SHA1.Create();
        var hash = await sha1.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉最多是重下，不影响正确性
        }
    }

    private static string ShortHash(string hash) => hash.Length > 8 ? hash.Substring(0, 8) : hash;

    private static string ShortUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        var index = url.IndexOf("://", StringComparison.Ordinal);
        return index > 0 ? url.Substring(index + 3) : url;
    }

    public void Dispose() => _http.Dispose();
}
