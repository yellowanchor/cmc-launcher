using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Cloud;

/// <summary>PROPFIND 返回的一个条目（文件或目录）。</summary>
public sealed class WebDavEntry
{
    /// <summary>显示名：优先 <c>displayname</c>，为空时取 href 最后一段（已 URL 解码）。</summary>
    public string Name { get; init; } = "";

    /// <summary>服务器原样返回的 href（可能是绝对 URL，也可能是 /dav/xxx 这种绝对路径）。</summary>
    public string Href { get; init; } = "";

    /// <summary>相对服务器根路径的路径（例如 <c>mcsave/World.zip</c>），已解码。</summary>
    public string RelativePath { get; init; } = "";

    public bool IsDirectory { get; init; }

    /// <summary>getcontentlength；服务器没给时是 -1。</summary>
    public long Size { get; init; } = -1;

    public DateTimeOffset? Modified { get; init; }
}

/// <summary>带 HTTP 状态码的 WebDAV 错误，Message 是可以直接展示给用户的中文。</summary>
public sealed class WebDavException : Exception
{
    public WebDavException(string message, int statusCode = 0, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    /// <summary>0 表示网络层失败（连不上 / 超时 / 地址不合法）。</summary>
    public int StatusCode { get; }
}

/// <summary>
/// 极简 WebDAV 客户端：只做启动器云存档需要的 5 个动作（列目录 / 建目录 / 上传 / 下载 / 删除）。
///
/// 行为对齐旧 Electron 版 <c>CMC/src/main/core/webdav.ts</c>：
/// 路径逐段 percent-encode（中文存档名不能直接拼进 URL）、MKCOL 逐级创建、405/409 当成
/// 「已存在」、401/403/404/507 都翻译成可读中文。这里不做 WebDAV 锁、不支持 digest 认证，
/// 只发 Basic（坚果云 / Nextcloud / 群晖 / Alist 都支持）。
/// </summary>
public sealed class WebDavClient : IDisposable
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly HttpMethod Propfind = new("PROPFIND");
    private static readonly HttpMethod Mkcol = new("MKCOL");

    private const string PropfindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
        "<d:displayname/><d:resourcetype/><d:getcontentlength/><d:getlastmodified/>" +
        "</d:prop></d:propfind>";

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _basePath;
    private readonly TimeSpan _timeout;

    /// <param name="url">服务器地址，例如 <c>https://dav.jianguoyun.com/dav/</c>（可以不带尾斜杠）。</param>
    /// <param name="user">用户名（空 = 不带认证头）。</param>
    /// <param name="password">密码 / 应用密码。</param>
    /// <param name="timeout">元数据请求的超时，默认 30 秒；上传下载另外放宽到 10 分钟。</param>
    public WebDavClient(string url, string user, string password, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);

        var raw = (url ?? "").Trim();
        if (raw.Length == 0)
        {
            throw new WebDavException("还没有填写 WebDAV 服务器地址（例如 https://dav.jianguoyun.com/dav/）。");
        }
        if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new WebDavException($"服务器地址格式不正确：{url}（需要以 http:// 或 https:// 开头）。");
        }

        _basePath = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        if (!_basePath.EndsWith('/')) _basePath += "/";
        _baseUri = uri;

        var handler = new HttpClientHandler
        {
            // 有些 WebDAV 网关会对未压缩请求返回 gzip；自动解压省得自己处理。
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
        };
        _http = new HttpClient(handler)
        {
            // 超时全部由每次请求自己的 CancellationToken 控制，避免 HttpClient 抛出没有上下文的取消异常。
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CmcAvalonia/1.0 (WebDAV cloud saves)");
        _http.DefaultRequestHeaders.Accept.Clear();
        if (!string.IsNullOrEmpty(user))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (password ?? "")));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
    }

    /// <summary>规范化后的服务器地址（含尾斜杠），日志/错误里用。</summary>
    public string BaseUrl => _baseUri.GetLeftPart(UriPartial.Authority) + _basePath;

    /// <summary>
    /// PROPFIND Depth:1 列出 <paramref name="remoteDir"/> 下的条目（不含目录自身）。
    /// 目录不存在抛 404，交给调用方决定当空列表还是报错。
    /// </summary>
    public async Task<WebDavEntry[]> ListAsync(string remoteDir, CancellationToken ct = default)
    {
        var uri = BuildUri(remoteDir, trailingSlash: true);
        using var request = new HttpRequestMessage(Propfind, uri) { Content = XmlContent() };
        request.Headers.TryAddWithoutValidation("Depth", "1");

        using var response = await SendAsync(request, _timeout, ct).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (code != 200 && code != 207)
        {
            throw new WebDavException(Describe(code, "读取远端目录"), code);
        }

        var text = await ReadXmlAsync(response).ConfigureAwait(false);
        XDocument document;
        try
        {
            document = XDocument.Parse(text);
        }
        catch (Exception ex)
        {
            throw new WebDavException("服务器返回的不是有效的 WebDAV 响应（XML 解析失败）。", code, ex);
        }

        var self = NormalizeRel(remoteDir);
        var entries = new List<WebDavEntry>();
        foreach (var element in document.Descendants(Dav + "response"))
        {
            var href = (element.Element(Dav + "href")?.Value ?? "").Trim();
            var prop = FindProp(element);
            if (prop is null) continue;

            var relative = RelativeFromHref(href);
            if (relative.Length == 0) continue;
            if (self.Length > 0 && string.Equals(relative, self, StringComparison.OrdinalIgnoreCase)) continue;

            var isDirectory = prop.Element(Dav + "resourcetype")?.Element(Dav + "collection") is not null;
            var displayName = (prop.Element(Dav + "displayname")?.Value ?? "").Trim();
            var name = displayName.Length > 0 ? displayName : relative.Split('/').Last();
            long size = -1;
            var sizeText = (prop.Element(Dav + "getcontentlength")?.Value ?? "").Trim();
            if (sizeText.Length > 0 && long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                size = parsed;
            }

            DateTimeOffset? modified = null;
            var modifiedText = (prop.Element(Dav + "getlastmodified")?.Value ?? "").Trim();
            if (modifiedText.Length > 0 &&
                DateTimeOffset.TryParse(modifiedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsedTime))
            {
                modified = parsedTime;
            }

            entries.Add(new WebDavEntry
            {
                Name = name,
                Href = href,
                RelativePath = relative,
                IsDirectory = isDirectory,
                Size = size,
                Modified = modified,
            });
        }

        return entries
            .OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// MKCOL 逐级创建目录。201/204 = 新建成功；405（已存在）/ 409（父目录已存在或并发创建）视为成功，
    /// 与旧版 <c>makeDirs()</c> 一致。空路径直接返回 true。
    /// </summary>
    public async Task<bool> EnsureDirectoryAsync(string path, CancellationToken ct = default)
    {
        var relative = NormalizeRel(path);
        if (relative.Length == 0) return true;

        var walked = new List<string>();
        foreach (var segment in relative.Split('/'))
        {
            walked.Add(segment);
            var uri = BuildUri(string.Join("/", walked), trailingSlash: true);
            using var request = new HttpRequestMessage(Mkcol, uri);
            using var response = await SendAsync(request, _timeout, ct).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is 200 or 201 or 204 or 405 or 409) continue;
            throw new WebDavException(Describe(code, "创建远端目录"), code);
        }
        return true;
    }

    /// <summary>
    /// 规格 §4 里的命名：逐级 MKCOL 创建集合（= <see cref="EnsureDirectoryAsync"/>，405/409 视为成功）。
    /// 单独留一个语义化的入口，上传包里读代码时不用猜「EnsureDirectory 到底建不建父级」。
    /// </summary>
    public Task<bool> EnsureCollectionAsync(string path, CancellationToken ct = default) =>
        EnsureDirectoryAsync(path, ct);

    /// <summary>PUT 上传；父目录不存在会自动逐级创建。</summary>
    public async Task UploadAsync(string localFile, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(localFile))
        {
            throw new FileNotFoundException($"要上传的本地文件不存在：{localFile}", localFile);
        }

        var relative = NormalizeRel(remotePath);
        if (relative.Length == 0) throw new WebDavException("远端文件路径不能为空。");
        var slash = relative.LastIndexOf('/');
        if (slash > 0)
        {
            await EnsureDirectoryAsync(relative[..slash], ct).ConfigureAwait(false);
        }

        var length = new FileInfo(localFile).Length;
        await using var stream = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new StreamContent(new ProgressReadStream(stream, progress, length));
        content.Headers.ContentLength = length;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var request = new HttpRequestMessage(HttpMethod.Put, BuildUri(relative)) { Content = content };
        request.Headers.ExpectContinue = false;
        using var response = await SendAsync(request, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (code is not (200 or 201 or 204))
        {
            throw new WebDavException(Describe(code, "上传"), code);
        }
        progress?.Report(1d);
    }

    /// <summary>GET 下载到本地；先写 <c>.part</c> 再改名，中断不会留下半个文件冒充完整备份。</summary>
    public async Task DownloadAsync(string remotePath, string localFile, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var relative = NormalizeRel(remotePath);
        if (relative.Length == 0) throw new WebDavException("远端文件路径不能为空。");

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(relative));
        using var response = await SendAsync(request, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (code != 200)
        {
            throw new WebDavException(Describe(code, "下载"), code);
        }

        var total = response.Content.Headers.ContentLength ?? -1;
        var directory = Path.GetDirectoryName(localFile);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var partFile = localFile + ".part";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(partFile, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (total > 0) progress?.Report(Math.Min(1d, (double)done / total));
                }
            }
            File.Move(partFile, localFile, overwrite: true);
            progress?.Report(1d);
        }
        catch
        {
            try { if (File.Exists(partFile)) File.Delete(partFile); } catch { /* 清不干净也不该盖掉真正的错误 */ }
            throw;
        }
    }

    /// <summary>DELETE；404 当成功（目标本来就不在）。</summary>
    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        var relative = NormalizeRel(remotePath);
        if (relative.Length == 0) throw new WebDavException("要删除的远端路径不能为空。");
        using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUri(relative));
        using var response = await SendAsync(request, _timeout, ct).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (code is 200 or 202 or 204 or 404) return;
        throw new WebDavException(Describe(code, "删除远端备份"), code);
    }

    /// <summary>PROPFIND Depth:0 探测服务器是否可用；成功返回中文说明，失败抛带中文原因的异常。</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(Propfind, BuildUri("", trailingSlash: true)) { Content = XmlContent() };
        request.Headers.TryAddWithoutValidation("Depth", "0");
        using var response = await SendAsync(request, _timeout, ct).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (code is 200 or 207 or 204)
        {
            return $"连接成功：{BaseUrl}（WebDAV 可用，认证通过）";
        }
        throw new WebDavException(Describe(code, "连接测试"), code);
    }

    public void Dispose() => _http.Dispose();

    // ---------- 内部实现 ----------

    private static StringContent XmlContent() => new(PropfindBody, Encoding.UTF8, "application/xml");

    /// <summary>把相对路径逐段 percent-encode 后拼到服务器基础地址上。</summary>
    private Uri BuildUri(string relativePath, bool trailingSlash = false)
    {
        var relative = NormalizeRel(relativePath);
        var builder = new StringBuilder();
        builder.Append(_baseUri.GetLeftPart(UriPartial.Authority));
        builder.Append(_basePath);
        if (relative.Length > 0)
        {
            foreach (var segment in relative.Split('/'))
            {
                builder.Append(Uri.EscapeDataString(segment));
                builder.Append('/');
            }
        }
        var text = builder.ToString();
        if (!trailingSlash) text = text.TrimEnd('/');
        return new Uri(text);
    }

    /// <summary>统一成「无首尾斜杠、反斜杠转正斜杠」的相对路径。</summary>
    private static string NormalizeRel(string? path)
    {
        var value = (path ?? "").Replace('\\', '/').Trim();
        value = value.Trim('/');
        while (value.Contains("//", StringComparison.Ordinal)) value = value.Replace("//", "/", StringComparison.Ordinal);
        return value;
    }

    /// <summary>href → 相对服务器根路径；同时兼容绝对 URL、绝对路径和相对路径三种写法。</summary>
    private string RelativeFromHref(string href)
    {
        if (href.Length == 0) return "";
        Uri? absolute = null;
        if (!Uri.TryCreate(href, UriKind.Absolute, out absolute))
        {
            Uri.TryCreate(_baseUri, href, out absolute);
        }
        if (absolute is null) return NormalizeRel(href);

        var path = Uri.UnescapeDataString(absolute.AbsolutePath);
        var basePath = Uri.UnescapeDataString(_basePath);
        if (string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase)) return "";
        if (path.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeRel(path[basePath.Length..]);
        }
        // 少数服务器把 href 给成从站点根开始的路径、但基础地址带子目录：退化成「取子目录之后的部分」。
        var index = path.IndexOf(basePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        if (index >= 0) return NormalizeRel(path[(index + basePath.Length)..]);
        return NormalizeRel(path);
    }

    private static XElement? FindProp(XElement response)
    {
        foreach (var propstat in response.Elements(Dav + "propstat"))
        {
            var prop = propstat.Element(Dav + "prop");
            if (prop is not null) return prop;
        }
        return null;
    }

    /// <summary>按响应头/XML 声明解码；HTTP 头缺 charset 时 XML 默认 UTF-8。</summary>
    private static async Task<string> ReadXmlAsync(HttpResponseMessage response)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256));
        var marker = head.IndexOf("encoding=\"", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            var start = marker + "encoding=\"".Length;
            var end = head.IndexOf('"', start);
            if (end > start)
            {
                var name = head[start..end].Trim();
                try
                {
                    return Encoding.GetEncoding(name).GetString(bytes);
                }
                catch (ArgumentException)
                {
                    // 未知编码：继续按 UTF-8 处理，总比抛异常强。
                }
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer);
        linked.CancelAfter(timeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested)
        {
            throw new WebDavException($"请求超时（{timeout.TotalSeconds:0} 秒）：{request.RequestUri}", 0);
        }
        catch (HttpRequestException ex)
        {
            var hint = ex.InnerException is System.Net.Sockets.SocketException socket ?
                socket.SocketErrorCode switch
                {
                    System.Net.Sockets.SocketError.ConnectionRefused => "连接被拒绝：确认地址/端口正确，且 WebDAV 服务已启动。",
                    System.Net.Sockets.SocketError.HostNotFound => "找不到这个域名：检查地址拼写与网络。",
                    System.Net.Sockets.SocketError.TimedOut => "网络连接超时：检查代理/防火墙。",
                    _ => "网络不可用：检查地址、网络与证书。",
                } :
                "网络不可用：检查地址、网络与证书。";
            throw new WebDavException($"无法连接 WebDAV 服务器（{request.RequestUri?.Host}）：{hint}（{ex.Message}）", 0, ex);
        }
    }

    /// <summary>HTTP 状态码 → 启动器用户看得懂的中文原因。</summary>
    private static string Describe(int code, string action) => action + "失败：" + code switch
    {
        400 => "服务器拒绝了请求（400），检查服务器地址是否指向 WebDAV 端点。",
        401 => "认证失败（401），用户名或密码不对。坚果云要用「应用密码」，不是登录密码。",
        403 => "没有权限（403），该账号不能访问这个目录，检查远端目录是否存在/可写。",
        404 => "远端路径不存在（404），检查服务器地址与远端目录。",
        405 => "服务器不接受这个操作（405），该地址可能不是 WebDAV 端点。",
        409 => "远端目录冲突（409），稍后重试。",
        412 => "远端文件已变化（412），刷新后重试。",
        423 => "远端文件被锁定（423），稍后重试。",
        507 => "云端空间不足（507），先在网页端清理旧备份。",
        >= 500 => $"服务器内部错误（HTTP {code}），稍后重试或检查 WebDAV 服务状态。",
        _ => $"服务器返回 HTTP {code}。",
    };

    /// <summary>
    /// 边读边报进度的只读流。HttpClient 的 StreamContent 会走 ReadAsync(Memory)，所以两个重载都要覆盖。
    /// </summary>
    private sealed class ProgressReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly IProgress<double>? _progress;
        private readonly long _total;
        private long _read;

        public ProgressReadStream(Stream inner, IProgress<double>? progress, long total)
        {
            _inner = inner;
            _progress = progress;
            _total = total;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Advance(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            Advance(read);
            return read;
        }

        private void Advance(int count)
        {
            if (count <= 0) return;
            _read += count;
            if (_total > 0) _progress?.Report(Math.Min(1d, (double)_read / _total));
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
