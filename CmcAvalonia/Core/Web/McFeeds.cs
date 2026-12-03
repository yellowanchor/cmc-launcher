using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CmcAvalonia.Core.Web;

/// <summary>一条 MC 新闻（标题 / 链接 / 日期 / 摘要）。</summary>
public sealed record McNewsItem(string Title, string Link, string Date, string Summary);

/// <summary>一条 MC 版本（只保留 id 与发布日期原文）。</summary>
public sealed record McVersionItem(string Id, string ReleaseTime)
{
    /// <summary>发布日期（yyyy-MM-dd），解析失败时回退原文。</summary>
    public string Date => McFeeds.FormatDate(ReleaseTime);
}

/// <summary>MC 新闻的抓取结果。<see cref="Error"/> 非空表示失败（含超时、HTTP 错误、解析不出条目）。</summary>
public sealed class McNewsFeed
{
    public IReadOnlyList<McNewsItem> Items { get; init; } = Array.Empty<McNewsItem>();
    public DateTime FetchedAtUtc { get; init; }
    public string Source { get; init; } = "";
    public string Error { get; init; } = "";
    public bool Ok => Error.Length == 0 && Items.Count > 0;
}

/// <summary>MC 版本清单的抓取结果。</summary>
public sealed class McVersionFeed
{
    public string LatestRelease { get; init; } = "";
    public string LatestSnapshot { get; init; } = "";
    public IReadOnlyList<McVersionItem> Releases { get; init; } = Array.Empty<McVersionItem>();
    public DateTime FetchedAtUtc { get; init; }
    public string Error { get; init; } = "";
    public bool Ok => Error.Length == 0 && (LatestRelease.Length > 0 || Releases.Count > 0);
}

/// <summary>
/// MC 官方新闻 RSS 与 Mojang 版本清单的抓取 + 30 分钟本地缓存。
///
/// 设计要点：
/// - 解析全部是纯函数（<see cref="ParseNewsRss"/> / <see cref="ParseVersionManifest"/>），方便离线自测；
/// - 抓取失败不抛异常，统一塞进结果对象的 <c>Error</c>，由 UI 显示「拉取失败：原因（点击重试）」；
/// - 新闻 feed 实测是 **UTF-16LE 且无 BOM** 的 XML，必须先嗅探编码再解码（见 <see cref="DecodeFeedBytes"/>）；
/// - 缓存落 <c>CMC/cache/mc-news.json</c>、<c>CMC/cache/mc-versions.json</c>，写失败只写日志，不影响结果。
/// </summary>
public static class McFeeds
{
    public const string NewsUrl = "https://www.minecraft.net/en-us/feeds/community-content/rss";
    public const string VersionsUrl = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";

    /// <summary>缓存有效期：30 分钟。</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    public const int NewsCount = 5;
    public const int ReleaseCount = 5;

    private const int TimeoutSeconds = 15;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
        // 注意：UA 里带「+https://github.com/...」这种形式会让 www.minecraft.net（Cloudflare）不返回响应，
        // 一直挂到超时（实测 15/30 秒都超时；换成下面这种普通 UA 立刻 200）。别改回去。
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CMC-Launcher/1.0 (Windows NT 10.0; Win64; x64)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/xml, application/json, */*");
        // 不设置 UseProxy：保持系统代理（本机有代理时才能出网）
        return client;
    }

    // ── 新闻 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 取最新 <paramref name="count"/> 条 MC 新闻。优先用 30 分钟内的缓存；
    /// <paramref name="forceRefresh"/> 为 true 时跳过缓存（「点击重试」/「刷新」）。
    /// </summary>
    public static async Task<McNewsFeed> LoadNewsAsync(string dataDir, bool forceRefresh = false, Action<string>? log = null)
    {
        var cacheFile = Path.Combine(dataDir, "cache", "mc-news.json");

        if (!forceRefresh)
        {
            var cached = TryReadNewsCache(cacheFile, log);
            if (cached is { Ok: true } && IsCacheFresh(cached.FetchedAtUtc, DateTime.UtcNow, CacheTtl))
                return cached;
        }

        try
        {
            var bytes = await Http.GetByteArrayAsync(NewsUrl).ConfigureAwait(false);
            var xml = DecodeFeedBytes(bytes);
            var items = ParseNewsRss(xml, NewsCount);
            if (items.Count == 0)
                return new McNewsFeed { Error = "RSS 里没有解析出条目", FetchedAtUtc = DateTime.UtcNow, Source = NewsUrl };

            var feed = new McNewsFeed { Items = items, FetchedAtUtc = DateTime.UtcNow, Source = NewsUrl };
            WriteNewsCache(cacheFile, feed, log);
            log?.Invoke($"拉取 MC 新闻成功：{items.Count} 条");
            return feed;
        }
        catch (Exception error)
        {
            var reason = Describe(error);
            log?.Invoke($"拉取 MC 新闻失败：{reason}");
            return new McNewsFeed { Error = reason, FetchedAtUtc = DateTime.UtcNow, Source = NewsUrl };
        }
    }

    /// <summary>把 feed 字节解码成字符串：BOM / UTF-16LE(无 BOM) / UTF-16BE / UTF-8 嗅探。纯函数。</summary>
    public static string DecodeFeedBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return "";

        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xEF && bytes[1] == 0xBB) return Encoding.UTF8.GetString(bytes, bytes.Length >= 3 && bytes[2] == 0xBF ? 3 : 0, bytes.Length - (bytes.Length >= 3 && bytes[2] == 0xBF ? 3 : 0));
            // 无 BOM 的 UTF-16：XML 一定以 '<' 开头，所以 "3C 00" 是小端、"00 3C" 是大端
            if (bytes[0] == 0x3C && bytes[1] == 0x00) return Encoding.Unicode.GetString(bytes);
            if (bytes[0] == 0x00 && bytes[1] == 0x3C) return Encoding.BigEndianUnicode.GetString(bytes);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// 从 RSS XML 里解析新闻条目。支持 <c>&lt;item&gt;</c> 内的 title / link / pubDate / description，
    /// 链接既支持 <c>&lt;link&gt;url&lt;/link&gt;</c> 也支持 RSS 扩展的 <c>&lt;a10:link href="…"/&gt;</c>。
    /// 纯函数，不抛异常。
    /// </summary>
    public static List<McNewsItem> ParseNewsRss(string? xml, int max = NewsCount)
    {
        var items = new List<McNewsItem>();
        if (string.IsNullOrWhiteSpace(xml)) return items;

        var limit = Math.Clamp(max, 1, 50);
        var cursor = IndexOf(xml, "<item", 0);
        while (cursor >= 0 && items.Count < limit)
        {
            var close = IndexOf(xml, "</item>", cursor);
            var block = close < 0 ? xml[cursor..] : xml[cursor..(close + "</item>".Length)];

            var title = CleanText(ExtractElement(block, "title"));
            if (title.Length > 0)
            {
                var link = CleanText(ExtractAttribute(block, "a10:link", "href"));
                if (link.Length == 0) link = CleanText(ExtractElement(block, "link"));
                if (link.Length == 0) link = CleanText(ExtractAttribute(block, "link", "href"));
                var date = FormatDate(CleanText(ExtractElement(block, "pubDate")));
                var summary = Shorten(CleanText(ExtractElement(block, "description")), 160);
                items.Add(new McNewsItem(title, link, date, summary));
            }

            cursor = close < 0 ? -1 : IndexOf(xml, "<item", close + 1);
        }

        return items;
    }

    /// <summary>从缓存 JSON 还原新闻结果（字段缺失/损坏时返回 Error 结果，不抛异常）。</summary>
    public static McNewsFeed ParseNewsCache(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new McNewsFeed { Error = "缓存为空" };

        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("不是 JSON 对象");
            var fetched = ParseUtc(root["fetchedAtUtc"]?.ToString());
            var list = new List<McNewsItem>();
            if (root["items"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    if (node is not JsonObject item) continue;
                    var title = item["title"]?.ToString() ?? "";
                    if (title.Length == 0) continue;
                    list.Add(new McNewsItem(
                        title,
                        item["link"]?.ToString() ?? "",
                        item["date"]?.ToString() ?? "",
                        item["summary"]?.ToString() ?? ""));
                }
            }

            return new McNewsFeed
            {
                Items = list,
                FetchedAtUtc = fetched,
                Source = root["source"]?.ToString() ?? NewsUrl,
                Error = list.Count == 0 ? "缓存里没有条目" : "",
            };
        }
        catch (Exception error)
        {
            return new McNewsFeed { Error = "缓存解析失败：" + error.Message };
        }
    }

    // ── 版本清单 ────────────────────────────────────────────────────────────

    /// <summary>取 latest.release / latest.snapshot 与最近 <paramref name="recent"/> 个正式版。</summary>
    public static async Task<McVersionFeed> LoadVersionsAsync(string dataDir, bool forceRefresh = false, Action<string>? log = null)
    {
        var cacheFile = Path.Combine(dataDir, "cache", "mc-versions.json");

        if (!forceRefresh)
        {
            var cached = TryReadVersionCache(cacheFile, log);
            if (cached is { Ok: true } && IsCacheFresh(cached.FetchedAtUtc, DateTime.UtcNow, CacheTtl))
                return cached;
        }

        try
        {
            var json = await Http.GetStringAsync(VersionsUrl).ConfigureAwait(false);
            var parsed = ParseVersionManifest(json, ReleaseCount);
            if (!parsed.Ok)
                return new McVersionFeed { Error = parsed.Error.Length > 0 ? parsed.Error : "版本清单里没有正式版", FetchedAtUtc = DateTime.UtcNow };

            var feed = Stamp(parsed, DateTime.UtcNow);
            WriteVersionCache(cacheFile, feed, log);
            log?.Invoke($"拉取 MC 版本清单成功：{feed.LatestRelease} / {feed.LatestSnapshot}");
            return feed;
        }
        catch (Exception error)
        {
            var reason = Describe(error);
            log?.Invoke($"拉取 MC 版本清单失败：{reason}");
            return new McVersionFeed { Error = reason, FetchedAtUtc = DateTime.UtcNow };
        }
    }

    /// <summary>
    /// 解析 Mojang version_manifest_v2.json：取 latest.release / latest.snapshot，
    /// 再把 type=release 的版本按 releaseTime 倒序取前 <paramref name="recent"/> 个。纯函数，不抛异常。
    /// </summary>
    public static McVersionFeed ParseVersionManifest(string? json, int recent = ReleaseCount)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new McVersionFeed { Error = "版本清单为空" };

        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("不是 JSON 对象");
            var latest = root["latest"] as JsonObject;
            var latestRelease = latest?["release"]?.ToString() ?? "";
            var latestSnapshot = latest?["snapshot"]?.ToString() ?? "";

            var releases = new List<(McVersionItem Item, DateTimeOffset Order)>();
            if (root["versions"] is JsonArray versions)
            {
                foreach (var node in versions)
                {
                    if (node is not JsonObject version) continue;
                    if (!string.Equals(version["type"]?.ToString(), "release", StringComparison.OrdinalIgnoreCase)) continue;

                    var id = version["id"]?.ToString() ?? "";
                    if (id.Length == 0) continue;
                    var releaseTime = version["releaseTime"]?.ToString() ?? "";
                    var order = DateTimeOffset.TryParse(releaseTime, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var when)
                        ? when
                        : DateTimeOffset.MinValue;
                    releases.Add((new McVersionItem(id, releaseTime), order));
                }
            }

            return new McVersionFeed
            {
                LatestRelease = latestRelease,
                LatestSnapshot = latestSnapshot,
                Releases = releases
                    .OrderByDescending(pair => pair.Order)
                    .ThenByDescending(pair => pair.Item.Id, StringComparer.OrdinalIgnoreCase)
                    .Take(Math.Clamp(recent, 1, 20))
                    .Select(pair => pair.Item)
                    .ToList(),
                Error = latestRelease.Length == 0 && releases.Count == 0 ? "版本清单里没有正式版" : "",
            };
        }
        catch (Exception error)
        {
            return new McVersionFeed { Error = "解析失败：" + error.Message };
        }
    }

    /// <summary>判断缓存是否仍在有效期内（容忍 ±1 分钟时钟漂移）。纯函数。</summary>
    public static bool IsCacheFresh(DateTime fetchedAtUtc, DateTime nowUtc, TimeSpan ttl)
    {
        if (fetchedAtUtc == DateTime.MinValue) return false;
        var fetched = fetchedAtUtc.Kind == DateTimeKind.Utc ? fetchedAtUtc : fetchedAtUtc.ToUniversalTime();
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var age = now - fetched;
        return age >= TimeSpan.FromMinutes(-1) && age <= ttl;
    }

    /// <summary>把 RSS 里的日期（RFC 822 等）统一成 yyyy-MM-dd；解析失败回退原文。纯函数。</summary>
    public static string FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim().TrimEnd('Z', 'z').Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return value.Trim();
    }

    // ── 内部工具 ────────────────────────────────────────────────────────────

    private static McVersionFeed Stamp(McVersionFeed feed, DateTime fetchedAtUtc) => new()
    {
        LatestRelease = feed.LatestRelease,
        LatestSnapshot = feed.LatestSnapshot,
        Releases = feed.Releases,
        Error = feed.Error,
        FetchedAtUtc = fetchedAtUtc,
    };

    private static McNewsFeed? TryReadNewsCache(string file, Action<string>? log)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var feed = ParseNewsCache(File.ReadAllText(file, Encoding.UTF8));
            return feed.Ok ? feed : null;
        }
        catch (Exception error)
        {
            log?.Invoke($"读取新闻缓存失败：{error.Message}");
            return null;
        }
    }

    private static McVersionFeed? TryReadVersionCache(string file, Action<string>? log)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var json = File.ReadAllText(file, Encoding.UTF8);
            var parsed = ParseVersionManifest(json, ReleaseCount);
            if (!parsed.Ok) return null;
            var root = JsonNode.Parse(json) as JsonObject;
            return Stamp(parsed, ParseUtc(root?["fetchedAtUtc"]?.ToString()));
        }
        catch (Exception error)
        {
            log?.Invoke($"读取版本缓存失败：{error.Message}");
            return null;
        }
    }

    private static void WriteNewsCache(string file, McNewsFeed feed, Action<string>? log)
    {
        var payload = new JsonObject
        {
            ["fetchedAtUtc"] = feed.FetchedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["source"] = feed.Source,
            ["items"] = new JsonArray(feed.Items.Select(item => (JsonNode)new JsonObject
            {
                ["title"] = item.Title,
                ["link"] = item.Link,
                ["date"] = item.Date,
                ["summary"] = item.Summary,
            }).ToArray()),
        };
        WriteCache(file, payload, log);
    }

    private static void WriteVersionCache(string file, McVersionFeed feed, Action<string>? log)
    {
        var payload = new JsonObject
        {
            ["fetchedAtUtc"] = feed.FetchedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["latest"] = new JsonObject
            {
                ["release"] = feed.LatestRelease,
                ["snapshot"] = feed.LatestSnapshot,
            },
            ["versions"] = new JsonArray(feed.Releases.Select(item => (JsonNode)new JsonObject
            {
                ["id"] = item.Id,
                ["type"] = "release",
                ["releaseTime"] = item.ReleaseTime,
            }).ToArray()),
        };
        WriteCache(file, payload, log);
    }

    private static void WriteCache(string file, JsonObject payload, Action<string>? log)
    {
        try
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 先写临时文件再替换，避免别的实例正好读到半个 JSON
            var temp = file + ".tmp";
            File.WriteAllText(temp, payload.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, file, true);
        }
        catch (Exception error)
        {
            log?.Invoke($"写入缓存失败（{Path.GetFileName(file)}）：{error.Message}");
        }
    }

    private static string ExtractElement(string block, string tag)
    {
        var pattern = $@"<{Regex.Escape(tag)}(?:\s[^>]*)?>(.*?)</{Regex.Escape(tag)}\s*>";
        var match = Regex.Match(block, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string ExtractAttribute(string block, string tag, string attribute)
    {
        var pattern = $@"<{Regex.Escape(tag)}\b[^>]*\b{Regex.Escape(attribute)}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')";
        var match = Regex.Match(block, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? match.Groups["v"].Value : "";
    }

    private static int IndexOf(string text, string needle, int start)
    {
        return text.IndexOf(needle, start, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>去 CDATA、二次 HTML 反转义（feed 里常见 &amp;#39;）、去标签、压缩空白。</summary>
    private static string CleanText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = raw.Trim();
        text = text.Replace("<![CDATA[", "", StringComparison.Ordinal)
                   .Replace("]]>", "", StringComparison.Ordinal);

        for (var i = 0; i < 2; i++)
        {
            var decoded = System.Net.WebUtility.HtmlDecode(text);
            if (string.Equals(decoded, text, StringComparison.Ordinal)) break;
            text = decoded;
        }

        text = Regex.Replace(text, @"<[^>]+>", " ", RegexOptions.None, RegexTimeout);
        text = Regex.Replace(text, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim();
        return text;
    }

    private static string Shorten(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[..Math.Max(0, max - 1)].TrimEnd() + "…";
    }

    private static DateTime ParseUtc(string? value)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTime.MinValue;
    }

    /// <summary>把网络异常翻译成给用户看的一句话。</summary>
    private static string Describe(Exception error) => error switch
    {
        TaskCanceledException or OperationCanceledException => $"请求超时（{TimeoutSeconds} 秒）",
        HttpRequestException http when !string.IsNullOrWhiteSpace(http.Message) => http.Message,
        HttpRequestException => "网络请求失败",
        _ when !string.IsNullOrWhiteSpace(error.Message) => error.Message,
        _ => "未知错误",
    };
}
