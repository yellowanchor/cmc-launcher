using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// <see cref="ICloudTransport"/> 的 OpenList HTTP API 实现（内置网关专用）。
///
/// 背景：内置网关的 <c>/dav</c> 对 admin 是只读的（PROPFIND 200，但 MKCOL / PUT 一律 403），
/// 写操作必须走 HTTP API：
/// <list type="bullet">
///   <item>建目录 <c>POST /api/fs/mkdir</c>（逐级，父目录自动创建）；</item>
///   <item>上传 <c>PUT /api/fs/put</c> + <c>File-Path</c> 头（UTF-8 百分号编码）；</item>
///   <item>列表 <c>POST /api/fs/list</c>；</item>
///   <item>下载 <c>POST /api/fs/get</c> → <c>data.raw_url</c> → GET；</item>
///   <item>删除 <c>POST /api/fs/remove</c>；</item>
///   <item>挂载名 <c>GET /api/admin/storage/list</c>（取第一个 disabled=false 且 status=work 的 mount_path）。</item>
/// </list>
/// 所有路径都相对「挂载名」：上层传 <c>mcsave/实例/包.zip</c>，本类拼成 <c>/夸克网盘/mcsave/实例/包.zip</c>。
/// HTTP 全部走 127.0.0.1，显式关掉系统代理（低权限会话里代理设置经常不可用）。
/// </summary>
public sealed class OpenListTransport : ICloudTransport
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly Func<bool, Task<string?>> _tokenProvider;
    private readonly Action<string>? _log;

    private string _mountPath;
    private string _mountDriver = "";
    private bool _mountChecked;

    /// <summary>
    /// 用现成的 token 提供者（界面里传 <c>GatewaySession.GetAdminTokenAsync</c>，和网关控制台共用 8 分钟缓存）。
    /// <paramref name="mountPath"/> 为空时第一次用到会自己去 <c>/api/admin/storage/list</c> 里找。
    /// </summary>
    public OpenListTransport(string baseUrl, Func<bool, Task<string?>> tokenProvider, string? mountPath = null, Action<string>? log = null)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _tokenProvider = tokenProvider;
        _mountPath = NormalizeMount(mountPath);
        _log = log;
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// 自测 / 命令行用：自己用 admin 账号密码换 token（POST /api/auth/login）。
    /// 界面上不要用这个——那边应该复用 <see cref="Gateway.Browser.GatewaySession"/> 的缓存。
    /// </summary>
    public OpenListTransport(string baseUrl, string user, string password, string? mountPath = null, Action<string>? log = null)
        : this(baseUrl, CreateLoginProvider(baseUrl, user, password, log), mountPath, log)
    {
    }

    public string Kind => CloudTransportFactory.OpenListMode;

    public string DisplayName => CloudTransportFactory.Describe(CloudTransportFactory.OpenListMode);

    public string BaseUrl => _baseUrl;

    /// <summary>当前使用的挂载名（如 <c>/夸克网盘</c>）；还没解析出来时是空串。</summary>
    public string MountPath => _mountPath;

    public string MountDriver => _mountDriver;

    // ---------- 挂载解析 ----------

    /// <summary>
    /// 解析挂载名：配置里有就直接用；没有就 GET <c>/api/admin/storage/list</c>，
    /// 取第一个 <c>disabled=false</c> 且 <c>status="work"</c> 的 <c>mount_path</c>。
    /// </summary>
    public async Task<string> ResolveMountAsync(CancellationToken ct = default)
    {
        if (_mountChecked) return _mountPath;

        var root = await ApiAsync(HttpMethod.Get, "/api/admin/storage/list", null, "读取已挂载网盘", ct).ConfigureAwait(false);
        var items = root?["data"]?["content"] as JsonArray;
        if (items is null)
        {
            throw new CloudTransportException("内置网关没有返回挂载列表（data.content 为空），请先在管理页挂一个网盘。");
        }

        JsonObject? picked = null;
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            if (item["disabled"] is JsonValue disabled && disabled.TryGetValue<bool>(out var isDisabled) && isDisabled) continue;
            if (!string.Equals(Str(item["status"]), "work", StringComparison.OrdinalIgnoreCase)) continue;
            picked = item;
            break;
        }

        if (picked is null)
        {
            throw new CloudTransportException("内置网关里没有可用（status=work）的网盘挂载，请先在管理页挂载网盘。");
        }

        if (_mountPath.Length == 0)
        {
            _mountPath = NormalizeMount(Str(picked["mount_path"]));
        }

        _mountDriver = Str(picked["driver"]);
        _mountChecked = true;
        if (_mountPath.Length == 0)
        {
            throw new CloudTransportException("挂载路径为空，无法写入云端备份。");
        }

        _log?.Invoke($"云存档：使用内置网关挂载 /{_mountPath}（驱动 {(_mountDriver.Length > 0 ? _mountDriver : "未知")}）");
        return _mountPath;
    }

    /// <summary>配置里改了挂载名时调用，让下一次操作重新解析。</summary>
    public void SetMount(string? mountPath)
    {
        _mountPath = NormalizeMount(mountPath);
        _mountChecked = false;
    }

    // ---------- ICloudTransport ----------

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default)
    {
        var full = await FullPathAsync(dir, ct).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["path"] = full,
            ["password"] = "",
            ["page"] = 1,
            ["per_page"] = 0,
            // refresh=true：夸克挂载会把目录列表缓存住，false 时刚上传的文件/刚删空的目录会读到旧结果
            // （实测空目录会返回 code=500 object not found）。列表本来就是低频操作，宁可多问一次网盘。
            ["refresh"] = true,
        };
        var root = await ApiAsync(HttpMethod.Post, "/api/fs/list", body, "读取远端目录", ct).ConfigureAwait(false);
        var content = root?["data"]?["content"] as JsonArray;
        var result = new List<RemoteEntry>();
        if (content is not null)
        {
            foreach (var node in content)
            {
                if (node is not JsonObject item) continue;
                var name = Str(item["name"]);
                if (name.Length == 0) continue;
                long size = -1;
                if (item["size"] is JsonValue sizeValue && sizeValue.TryGetValue<long>(out var parsedSize)) size = parsedSize;
                DateTimeOffset? modified = null;
                var modifiedText = Str(item["modified"]);
                if (modifiedText.Length > 0 &&
                    DateTimeOffset.TryParse(modifiedText, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsedTime))
                {
                    modified = parsedTime;
                }
                result.Add(new RemoteEntry
                {
                    Name = name,
                    RelativePath = CloudSaves.Combine(dir, name),
                    IsDirectory = IsTrue(item["is_dir"]),
                    Size = size,
                    Modified = modified,
                });
            }
        }

        return result
            .OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<bool> EnsureDirAsync(string path, CancellationToken ct = default)
    {
        var full = await FullPathAsync(path, ct).ConfigureAwait(false);
        var body = new JsonObject { ["path"] = full };
        try
        {
            await ApiAsync(HttpMethod.Post, "/api/fs/mkdir", body, "创建远端目录", ct).ConfigureAwait(false);
            return true;
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 409 ||
                                                ex.Message.Contains("exist", StringComparison.OrdinalIgnoreCase) ||
                                                ex.Message.Contains("已存在", StringComparison.Ordinal))
        {
            // 已存在 = 目标达成（OpenList 重复 mkdir 一般也返回 200，这里只是兜底）。
            return true;
        }
    }

    public async Task UploadAsync(string localFile, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(localFile))
        {
            throw new CloudTransportException($"要上传的本地文件不存在：{localFile}");
        }

        var full = await FullPathAsync(remotePath, ct).ConfigureAwait(false);
        var slash = full.LastIndexOf('/');
        if (slash <= 1)
        {
            throw new CloudTransportException("远端文件路径不能直接放在挂载根目录下。");
        }

        // 父目录按 API 能力逐级建（OpenList 的 mkdir 会自动创建父级）。
        var parent = full[..slash];
        await EnsureDirAsync(FromFull(parent), ct).ConfigureAwait(false);

        var length = new FileInfo(localFile).Length;
        await using var stream = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new StreamContent(new ProgressReadStream(stream, progress, length));
        content.Headers.ContentLength = length;
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

        using var request = new HttpRequestMessage(HttpMethod.Put, _baseUrl + "/api/fs/put") { Content = content };
        request.Headers.TryAddWithoutValidation("File-Path", EncodePath(full));
        request.Headers.ExpectContinue = false;
        await SendFileAsync(request, "上传", ct).ConfigureAwait(false);
        progress?.Report(1d);
    }

    public async Task DownloadAsync(string remotePath, string localFile, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var full = await FullPathAsync(remotePath, ct).ConfigureAwait(false);
        var body = new JsonObject { ["path"] = full, ["password"] = "" };
        var root = await ApiAsync(HttpMethod.Post, "/api/fs/get", body, "读取远端文件", ct).ConfigureAwait(false);
        var data = root?["data"] as JsonObject;
        var rawUrl = Str(data?["raw_url"]);
        if (rawUrl.Length == 0)
        {
            throw new CloudTransportException("内置网关没有返回下载地址（raw_url 为空）。");
        }

        if (rawUrl.StartsWith('/'))
        {
            rawUrl = _baseUrl + rawUrl;
        }
        else if (!rawUrl.Contains("://", StringComparison.Ordinal))
        {
            rawUrl = _baseUrl + "/" + rawUrl.TrimStart('/');
        }

        // 有的版本把签名放在 data.sign 里，raw_url 不带 query：补上，否则会 401/403。
        var sign = Str(data?["sign"]);
        if (sign.Length > 0 && !rawUrl.Contains("sign=", StringComparison.Ordinal))
        {
            rawUrl += (rawUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "sign=" + Uri.EscapeDataString(sign);
        }

        var directory = Path.GetDirectoryName(localFile);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var partFile = localFile + ".part";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            await AddTokenAsync(request, force: false).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code != 200)
            {
                throw new CloudTransportException(DescribeDownloadFailure(code), code);
            }

            var total = response.Content.Headers.ContentLength ?? -1;
            await using (var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var target = new FileStream(partFile, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                    done += read;
                    if (total > 0) progress?.Report(Math.Min(1d, (double)done / total));
                }
            }

            File.Move(partFile, localFile, overwrite: true);
            progress?.Report(1d);
        }
        catch (CloudTransportException)
        {
            TryDelete(partFile);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partFile);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(partFile);
            throw new CloudTransportException("下载失败：" + ex.Message, 0, ex);
        }
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        var full = await FullPathAsync(remotePath, ct).ConfigureAwait(false);
        var slash = full.LastIndexOf('/');
        if (slash <= 0)
        {
            throw new CloudTransportException("不能删除挂载根目录。");
        }

        var dir = full[..slash];
        var name = full[(slash + 1)..];
        var body = new JsonObject
        {
            ["dir"] = dir,
            ["names"] = new JsonArray(name),
        };
        try
        {
            await ApiAsync(HttpMethod.Post, "/api/fs/remove", body, "删除远端备份", ct).ConfigureAwait(false);
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            // 目标本来就不在 = 删除成功。
        }
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        var full = await FullPathAsync(path, ct).ConfigureAwait(false);
        var body = new JsonObject { ["path"] = full, ["password"] = "" };
        try
        {
            await ApiAsync(HttpMethod.Post, "/api/fs/get", body, "检查远端路径", ct).ConfigureAwait(false);
            return true;
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            return false;
        }
    }

    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        var mount = await ResolveMountAsync(ct).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["path"] = "/" + mount,
            ["password"] = "",
            ["page"] = 1,
            ["per_page"] = 0,
            ["refresh"] = false,
        };
        var root = await ApiAsync(HttpMethod.Post, "/api/fs/list", body, "读取挂载目录", ct).ConfigureAwait(false);
        var data = root?["data"] as JsonObject;
        var entries = data?["content"] as JsonArray;
        var count = entries?.Count ?? 0;
        var writable = data is not null && IsTrue(data["write"]);
        var driver = _mountDriver.Length > 0 ? "，" + _mountDriver : "";
        var message = $"连接成功：内置网关 API {_baseUrl}（挂载 /{mount}{driver} 可访问，{count} 个条目）" +
                      (writable ? "，将把备份写到 /" + mount + "/mcsave/。" : "；但该存储被标记为只读，上传可能失败。");
        _log?.Invoke("云存档：" + message);
        return message;
    }

    public void Dispose() => _http.Dispose();

    // ---------- 路径 ----------

    /// <summary>把界面填的地址规整成 <c>http://host:port</c>（去掉 /dav、尾斜杠、多余路径）。</summary>
    public static string NormalizeBaseUrl(string? url)
    {
        var value = (url ?? "").Trim();
        if (value.Length == 0) return "http://127.0.0.1:5244";
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value.TrimStart('/');
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            return value.TrimEnd('/');
        }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>挂载名统一成「无首尾斜杠」（如 <c>夸克网盘</c>）。</summary>
    public static string NormalizeMount(string? mountPath)
    {
        var value = (mountPath ?? "").Replace('\\', '/').Trim().Trim('/');
        while (value.Contains("//", StringComparison.Ordinal)) value = value.Replace("//", "/", StringComparison.Ordinal);
        return value;
    }

    /// <summary>相对路径 → 网关绝对路径（<c>/夸克网盘/mcsave/...</c>）。</summary>
    private async Task<string> FullPathAsync(string relative, CancellationToken ct)
    {
        var mount = await ResolveMountAsync(ct).ConfigureAwait(false);
        var tail = (relative ?? "").Replace('\\', '/').Trim().Trim('/');
        while (tail.Contains("//", StringComparison.Ordinal)) tail = tail.Replace("//", "/", StringComparison.Ordinal);
        return tail.Length == 0 ? "/" + mount : "/" + mount + "/" + tail;
    }

    /// <summary>网关绝对路径 → 相对挂载的路径（给 <see cref="EnsureDirAsync"/> 用）。</summary>
    private string FromFull(string full)
    {
        var mount = _mountPath;
        if (mount.Length > 0 && full.StartsWith("/" + mount, StringComparison.Ordinal))
        {
            return full[("/" + mount).Length..].Trim('/');
        }
        return full.Trim('/');
    }

    /// <summary>逐段 UTF-8 百分号编码（中文文件名必须编码，且不能把那几个 / 也编掉）。</summary>
    private static string EncodePath(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i += 1)
        {
            if (segments[i].Length > 0) segments[i] = Uri.EscapeDataString(segments[i]);
        }
        return string.Join("/", segments);
    }

    // ---------- token / HTTP ----------

    private async Task AddTokenAsync(HttpRequestMessage request, bool force)
    {
        string? token;
        try
        {
            token = await _tokenProvider(force).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new CloudTransportException("获取内置网关管理 token 失败：" + ex.Message, 0, ex);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new CloudTransportException("拿不到内置网关的管理 token（网关可能没启动，或 admin 账号未初始化）。");
        }

        // 和 GatewaySession / StorageMounter 一致：Authorization 里直接放 token，不加 Bearer。
        request.Headers.TryAddWithoutValidation("Authorization", token);
    }

    private async Task<JsonObject?> ApiAsync(HttpMethod method, string path, JsonNode? body, string action, CancellationToken ct, bool retryAuth = true)
    {
        for (var attempt = 0; attempt < 2; attempt += 1)
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            await AddTokenAsync(request, force: attempt > 0).ConfigureAwait(false);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            int httpStatus;
            string text;
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                httpStatus = (int)response.StatusCode;
                text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CloudTransportException($"连接内置网关失败（{_baseUrl}）：{ex.Message}", 0, ex);
            }

            var parsed = Parse(text, httpStatus);
            if (httpStatus == 401 && retryAuth && attempt == 0)
            {
                // token 过期：强制刷新一次再试。
                continue;
            }

            if (parsed.Code != 200)
            {
                throw BuildError(action, parsed.Code, parsed.Message, httpStatus);
            }

            return parsed.Root;
        }

        throw new CloudTransportException("内置网关认证失败（401），请检查 admin 密码。", 401);
    }

    /// <summary>PUT 大文件：独立超时（30 分钟），不用 JSON 那条 30 秒的链路。</summary>
    private async Task SendFileAsync(HttpRequestMessage request, string action, CancellationToken ct)
    {
        await AddTokenAsync(request, force: false).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(30));
        int httpStatus;
        string text;
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            httpStatus = (int)response.StatusCode;
            text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CloudTransportException($"{action}失败：连接内置网关出错（{ex.Message}）", 0, ex);
        }

        var parsed = Parse(text, httpStatus);
        if (parsed.Code != 200)
        {
            throw BuildError(action, parsed.Code, parsed.Message, httpStatus);
        }
    }

    private static string DescribeDownloadFailure(int code) => code switch
    {
        401 => "下载失败：内置网关认证失败（401）。",
        403 => "下载失败：没有权限（403）。",
        404 => "下载失败：远端文件不存在（404）。",
        500 => "下载失败：网关下载地址返回 HTTP 500。",
        _ => $"下载失败：网关下载地址返回 HTTP {code}。",
    };

    private (int Code, string Message, JsonObject? Root) Parse(string text, int httpStatus)
    {
        JsonObject? root = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { root = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { /* 不是 JSON（比如 HTML 错误页） */ }
        }

        if (root is null)
        {
            var code = httpStatus == 200 ? 500 : httpStatus;
            return (code, text.Length > 200 ? text[..200] : text, null);
        }

        var parsedCode = httpStatus;
        if (root["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var numeric)) parsedCode = numeric;
        var message = Str(root["message"]);

        // OpenList 对「路径不存在」返回的是 code=500 + message="object not found"，
        // 上层靠 404 判断「首次使用 = 空列表」，这里统一翻译成 404。
        if (message.Contains("object not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("不存在", StringComparison.Ordinal))
        {
            parsedCode = 404;
        }

        return (parsedCode, message, root);
    }

    private static CloudTransportException BuildError(string action, int code, string message, int httpStatus)
    {
        var friendly = code switch
        {
            401 => "内置网关认证失败（401），请确认 admin 密码正确。",
            403 => "没有权限（403）。",
            404 => "路径不存在（404）。",
            409 => "目标已存在（409）。",
            500 => "网关内部错误（500）。",
            _ => $"网关返回 HTTP {(code > 0 ? code : httpStatus)}。",
        };
        var detail = message.Length > 0 && message.Length <= 160 ? "：" + message : "";
        return new CloudTransportException($"{action}失败：{friendly}{detail}", code > 0 ? code : httpStatus);
    }

    private static bool IsTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static string Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result) ? result : "";

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { /* 清不干净也不该盖掉真正的错误 */ }
    }

    /// <summary>自测 / 命令行用的 token 提供者：POST /api/auth/login，缓存 8 分钟（和 GatewaySession 对齐）。</summary>
    private static Func<bool, Task<string?>> CreateLoginProvider(string baseUrl, string user, string password, Action<string>? log)
    {
        var baseHost = NormalizeBaseUrl(baseUrl);
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var token = "";
        var fetchedAt = DateTimeOffset.MinValue;
        var gate = new object();

        return async force =>
        {
            lock (gate)
            {
                if (!force && token.Length > 0 && DateTimeOffset.UtcNow - fetchedAt < TimeSpan.FromMinutes(8)) return token;
            }

            var body = new JsonObject
            {
                ["username"] = user,
                ["password"] = password,
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, baseHost + "/api/auth/login")
            {
                Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json"),
            };
            using var response = await http.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            JsonObject? root = null;
            try { root = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { /* 忽略 */ }
            var fresh = Str(root?["data"]?["token"]);
            if (fresh.Length == 0)
            {
                var message = Str(root?["message"]);
                throw new CloudTransportException("内置网关登录失败：" + (message.Length > 0 ? message : text.Length > 120 ? text[..120] : text));
            }

            lock (gate)
            {
                token = fresh;
                fetchedAt = DateTimeOffset.UtcNow;
            }
            log?.Invoke($"云存档：已用 admin 账号登录内置网关（{baseHost}）");
            return token;
        };
    }

    /// <summary>上传用：把读取进度折算成 0..1 回报给界面（不缓冲整个文件）。</summary>
    private sealed class ProgressReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly IProgress<double>? _progress;
        private readonly long _length;
        private long _read;

        public ProgressReadStream(Stream inner, IProgress<double>? progress, long length)
        {
            _inner = inner;
            _progress = progress;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Report(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            Report(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Report(read);
            return read;
        }

        private void Report(int read)
        {
            if (read <= 0 || _progress is null || _length <= 0) return;
            _read += read;
            _progress.Report(Math.Min(1d, (double)_read / _length));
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
