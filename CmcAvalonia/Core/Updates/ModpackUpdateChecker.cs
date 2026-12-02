using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Updates;

/// <summary>Modrinth 整合包的一个版本（只留列表里用得上的字段）。</summary>
public sealed class ModpackLatest
{
    public string VersionId { get; init; } = string.Empty;
    public string VersionNumber { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string DatePublished { get; init; } = string.Empty;
    public string PageUrl { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;

    /// <summary>发布日期的短格式（<c>2024-05-01</c>），列表里直接显示。</summary>
    public string DateText =>
        DatePublished.Length >= 10 && DatePublished[4] == '-' ? DatePublished[..10] : DatePublished;

    public string Summary => string.Join(" · ", new[] { VersionNumber, DateText }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

/// <summary>
/// 整合包更新检查的结果。语义与旧版 <c>modpackUpdates.ts</c> 一致：
/// 没有 <c>source.type == "modpack"</c> 的实例返回 <see cref="HasSource"/> = false，
/// 由 UI 显示「本版本是手工创建或本地导入，不参与整合包更新检查」。
/// </summary>
public sealed class ModpackUpdateResult
{
    public bool HasSource { get; init; }
    public string? CurrentVersionId { get; init; }
    public ModpackLatest? Latest { get; init; }
    public bool HasUpdate { get; init; }

    /// <summary>失败原因（HTTP 状态码 / 异常原文），成功时为 null。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 整合包级更新检查：Modrinth <c>/v2/project/{id}/version</c> 拉版本列表，
/// 按 <c>date_published</c> 取最新，与 <c>instance.json</c> 里记的 <c>source.versionId</c> 比较。
///
/// 纯函数 <see cref="PickNewest"/> 单独拆出来，方便不联网验证排序逻辑。
/// </summary>
public sealed class ModpackUpdateChecker
{
    private const string UserAgent = "CMC-Launcher/1.0-avalonia";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>检查用（20 秒超时，失败要让 UI 尽快拿到错误原文）。</summary>
    private static readonly HttpClient Http = CreateClient(CheckTimeout, allowAutoRedirect: true);

    /// <summary>下载用：整合包动辄上百 MB，不能套 20 秒的检查超时。</summary>
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(30), allowAutoRedirect: true);

    private readonly Action<string>? _log;

    public ModpackUpdateChecker(Action<string>? log = null) => _log = log;

    private static HttpClient CreateClient(TimeSpan timeout, bool allowAutoRedirect)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = allowAutoRedirect };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return client;
    }

    /// <summary>
    /// 取最新版本：<c>date_published</c> 是 ISO8601 字符串，直接按字符串倒序比较即可
    /// （同格式下字典序 == 时间序）。完全没有版本时返回 null。
    /// </summary>
    public static ModpackLatest? PickNewest(IEnumerable<ModpackLatest>? list)
    {
        if (list is null) return null;
        return list
            .Where(item => !string.IsNullOrWhiteSpace(item.VersionId))
            .OrderByDescending(item => item.DatePublished, StringComparer.Ordinal)
            .ThenByDescending(item => item.VersionId, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>把 Modrinth 的版本 JSON 数组解析成列表（纯函数，可离线测）。</summary>
    public static IReadOnlyList<ModpackLatest> ParseVersions(string json, string projectId)
    {
        var list = new List<ModpackLatest>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json); }
        catch (Exception) { return list; }
        if (parsed is not JsonArray array) return list;

        var slug = string.IsNullOrWhiteSpace(projectId) ? string.Empty : projectId.Trim();
        foreach (var node in array)
        {
            if (node is not JsonObject item) continue;

            var versionId = Str(item, "id");
            if (versionId.Length == 0) continue;

            var file = (item["files"] as JsonArray)?
                .OfType<JsonObject>()
                .FirstOrDefault(f => Flag(f, "primary")) ??
                (item["files"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();

            var fileName = file is null ? string.Empty : Str(file, "filename");
            var downloadUrl = file is null ? string.Empty : Str(file, "url");

            list.Add(new ModpackLatest
            {
                VersionId = versionId,
                VersionNumber = Str(item, "version_number"),
                Name = Str(item, "name"),
                DatePublished = Str(item, "date_published"),
                PageUrl = slug.Length == 0 ? string.Empty : $"https://modrinth.com/modpack/{slug}/version/{versionId}",
                DownloadUrl = downloadUrl,
                FileName = fileName
            });
        }

        return list;
    }

    /// <summary>
    /// 检查更新。任何失败（超时 / HTTP 错误 / JSON 坏掉）都写进 <see cref="ModpackUpdateResult.Message"/>，
    /// 不往 UI 线程扔异常。
    /// </summary>
    public async Task<ModpackUpdateResult> CheckAsync(
        string projectId, string? currentVersionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new ModpackUpdateResult
            {
                HasSource = false,
                CurrentVersionId = currentVersionId,
                Message = "没有记录整合包来源（没有 projectId），不参与更新检查"
            };
        }

        var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId.Trim())}/version";
        try
        {
            _log?.Invoke($"整合包更新检查：GET {url}");
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // Modrinth 的 404 往往是空 body，光留一个冒号看不出问题，补一句说明
                var detail = Short(body);
                if (detail.Length == 0)
                {
                    detail = "服务端没有返回内容（项目 ID 或版本不存在？）";
                }

                return new ModpackUpdateResult
                {
                    HasSource = true,
                    CurrentVersionId = currentVersionId,
                    Message = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：{detail}"
                };
            }

            var versions = ParseVersions(body, projectId);
            var latest = PickNewest(versions);
            if (latest is null)
            {
                return new ModpackUpdateResult
                {
                    HasSource = true,
                    CurrentVersionId = currentVersionId,
                    Message = "Modrinth 返回的版本列表为空"
                };
            }

            var hasUpdate = !string.Equals(latest.VersionId, currentVersionId, StringComparison.Ordinal);
            _log?.Invoke($"整合包更新检查：最新 {latest.Summary}（{latest.VersionId}），当前 {currentVersionId ?? "未记录"}，{(hasUpdate ? "有新版本" : "已是最新")}");

            return new ModpackUpdateResult
            {
                HasSource = true,
                CurrentVersionId = currentVersionId,
                Latest = latest,
                HasUpdate = hasUpdate
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ModpackUpdateResult
            {
                HasSource = true,
                CurrentVersionId = currentVersionId,
                Message = "已取消"
            };
        }
        catch (Exception error)
        {
            _log?.Invoke("整合包更新检查失败：" + error.Message);
            return new ModpackUpdateResult
            {
                HasSource = true,
                CurrentVersionId = currentVersionId,
                Message = error is TaskCanceledException
                    ? $"请求超时（{CheckTimeout.TotalSeconds:0} 秒）"
                    : error.Message
            };
        }
    }

    /// <summary>
    /// 下载新版本到指定目录（不替换现有实例）。返回落盘路径；失败抛异常由调用方提示。
    /// </summary>
    public async Task<string> DownloadAsync(
        ModpackLatest latest,
        string targetDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(latest.DownloadUrl))
        {
            throw new InvalidOperationException("这个版本没有可下载的文件");
        }

        Directory.CreateDirectory(targetDir);

        var fileName = string.IsNullOrWhiteSpace(latest.FileName)
            ? latest.VersionId + ".mrpack"
            : Path.GetFileName(latest.FileName);
        var target = Path.Combine(targetDir, fileName);

        log?.Invoke($"下载整合包：{fileName}");
        using var response = await DownloadHttp
            .GetAsync(latest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
        }

        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = File.Create(target))
        {
            await input.CopyToAsync(output, 81920, ct).ConfigureAwait(false);
        }

        log?.Invoke($"整合包已下载：{target}");
        return target;
    }

    private static string Str(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    private static bool Flag(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static string Short(string text)
    {
        text = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        // 服务端偶尔直接返回一整页 HTML（Cloudflare 错误页之类），整段塞进 UI 没意义
        if (text.StartsWith("<", StringComparison.Ordinal))
        {
            return "服务端返回了错误页面（不是 JSON 响应）";
        }

        return text.Length <= 160 ? text : text[..160] + "…";
    }
}
