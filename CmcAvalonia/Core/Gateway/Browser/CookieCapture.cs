using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>一个可抓 Cookie 的网盘：登录页 + 需要读取 Cookie 的地址/域。</summary>
public sealed class CookieDrive
{
    public CookieDrive(string id, string name, string loginUrl, IReadOnlyList<string> cookieUrls, IReadOnlyList<string> domains, bool useCurrentPage = false)
    {
        Id = id;
        Name = name;
        LoginUrl = loginUrl;
        CookieUrls = cookieUrls;
        Domains = domains;
        UseCurrentPage = useCurrentPage;
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>让用户手动登录的页面。</summary>
    public string LoginUrl { get; }

    /// <summary>用 <c>GetCookiesAsync</c> 查询的 URL（同域不同子域都查一遍）。</summary>
    public IReadOnlyList<string> CookieUrls { get; }

    /// <summary>展示用的域清单。</summary>
    public IReadOnlyList<string> Domains { get; }

    /// <summary>调试用：抓当前页面（自测 <c>GetCookiesAsync</c> 是否工作，不面向普通用户）。</summary>
    public bool UseCurrentPage { get; }
}

/// <summary>一条 Cookie（只保留展示/拼接需要的字段，不写任何文件）。</summary>
public sealed record CookieItem(string Name, string Value, string Domain, string Path);

/// <summary>一次抓取的结果：完整串仅供按钮写入剪贴板，界面只展示脱敏版本。</summary>
public sealed class CookieSnapshot
{
    public CookieSnapshot(CookieDrive drive, IReadOnlyList<CookieItem> items, IReadOnlyList<string> errors)
    {
        Drive = drive;
        Items = items;
        Errors = errors;

        // 同名取后写者（后查询到的覆盖前面的），跳过空值。
        var order = new List<string>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.Name) || string.IsNullOrEmpty(item.Value)) continue;
            if (!map.ContainsKey(item.Name)) order.Add(item.Name);
            map[item.Name] = item.Value;
        }

        var header = new StringBuilder();
        foreach (var name in order)
        {
            if (header.Length > 0) header.Append("; ");
            header.Append(name).Append('=').Append(map[name]);
        }
        Header = header.ToString();
        MaskedHeader = MaskHeader(Header);

        var groups = new List<string>();
        var maskedGroups = new List<string>();
        foreach (var group in items.GroupBy(i => string.IsNullOrWhiteSpace(i.Domain) ? "(未知域)" : i.Domain))
        {
            var valid = group.Where(i => !string.IsNullOrEmpty(i.Name) && !string.IsNullOrEmpty(i.Value)).ToList();
            if (valid.Count == 0) continue;
            groups.Add(group.Key + "（" + valid.Count + " 条）");
            maskedGroups.Add(group.Key + "（" + valid.Count + " 条）");
            foreach (var item in valid)
            {
                groups.Add("  " + item.Name + "=" + item.Value);
                maskedGroups.Add("  " + item.Name + "=" + MaskValue(item.Value));
            }
        }
        GroupedText = string.Join(Environment.NewLine, groups);
        MaskedGroupedText = string.Join(Environment.NewLine, maskedGroups);
        DomainSummary = string.Join("、", items.Select(i => i.Domain).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct());
    }

    public CookieDrive Drive { get; }

    public IReadOnlyList<CookieItem> Items { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>可直接粘到 OpenList <c>cookies</c> 字段的一行串（完整值）。</summary>
    public string Header { get; }

    public string MaskedHeader { get; }

    public string GroupedText { get; }

    public string MaskedGroupedText { get; }

    public string DomainSummary { get; }

    public int Count => Items.Count;

    public bool IsEmpty => Items.Count == 0;

    /// <summary>日志只允许用这个摘要：条数 + 域，不含任何 Cookie 值。</summary>
    public string SafeSummary =>
        "已抓取 " + Items.Count + " 条 cookie（域 " + (string.IsNullOrWhiteSpace(DomainSummary) ? "(未读到域)" : DomainSummary) + "）";

    private static string MaskHeader(string header)
    {
        if (string.IsNullOrEmpty(header)) return "";

        var parts = header.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq < 0) continue;
            parts[i] = parts[i][..(eq + 1)] + MaskValue(parts[i][(eq + 1)..]);
        }
        return string.Join("; ", parts);
    }

    /// <summary>只露前 8 个字符（短值全遮），用于界面/截图，避免整串 Cookie 出现在屏幕上。</summary>
    public static string MaskValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= 8 ? new string('*', value.Length) : value[..8] + "…";
    }
}

/// <summary>
/// Cookie 抓取纯逻辑：域名表、调用 WebView2 的 CookieManager、拼 <c>name=value; ...</c>、脱敏。
/// 不接触磁盘、不写日志（日志由调用方按 <see cref="CookieSnapshot.SafeSummary"/> 记条数/域）。
/// </summary>
public static class CookieCapture
{
    public static readonly IReadOnlyList<CookieDrive> Drives = new[]
    {
        new CookieDrive(
            "quark", "夸克网盘", "https://pan.quark.cn/",
            new[] { "https://pan.quark.cn/", "https://drive.quark.cn/", "https://uop.quark.cn/" },
            new[] { "pan.quark.cn", "drive.quark.cn", "uop.quark.cn" }),
        new CookieDrive(
            "baidu", "百度网盘", "https://pan.baidu.com/",
            new[] { "https://pan.baidu.com/", "https://passport.baidu.com/" },
            new[] { "pan.baidu.com", "passport.baidu.com" }),
        new CookieDrive(
            "xunlei", "迅雷云盘", "https://pan.xunlei.com/",
            new[] { "https://pan.xunlei.com/", "https://open-api-drive.xunlei.com/" },
            new[] { "pan.xunlei.com", "open-api-drive.xunlei.com" }),
    };

    /// <summary>
    /// 自测用驱动：读当前 WebView 页面的 Cookie。只在设置了
    /// <c>CMC_COOKIE_SELFTEST=1</c> 时才会出现在下拉框里，普通用户看不到。
    /// </summary>
    public static CookieDrive CurrentPageDrive { get; } = new CookieDrive(
        "selftest", "当前页面（自测）", "", Array.Empty<string>(), Array.Empty<string>(), useCurrentPage: true);

    public static CookieDrive? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Drives.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
    }

    /// <summary>
    /// 自测/联调用：不读真实 WebView Cookie，直接按 <c>a=b; c=d</c> 构造一个假快照。
    /// 只在 <c>CMC_COOKIE_SELFTEST=1</c> 时由 CloudPage 调用，普通用户拿不到这个入口；
    /// 用于验证「抓取 → 自动建存储 → 更新 Cookie」链路时不把真实凭据写进截图/日志。
    /// </summary>
    public static CookieSnapshot Fake(CookieDrive drive, string header)
    {
        var items = new List<CookieItem>();
        foreach (var part in (header ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = part.IndexOf('=');
            if (index <= 0) continue;
            var name = part[..index].Trim();
            var value = part[(index + 1)..].Trim();
            if (name.Length == 0) continue;
            items.Add(new CookieItem(name, value, "selftest.invalid", "/"));
        }
        return new CookieSnapshot(drive, items, Array.Empty<string>());
    }

    /// <summary>
    /// 读取并汇总 Cookie。<paramref name="currentUrl"/> 只在 <see cref="CookieDrive.UseCurrentPage"/> 时使用。
    /// </summary>
    public static async Task<CookieSnapshot> ReadAsync(CoreWebView2 core, CookieDrive drive, string? currentUrl = null)
    {
        if (core is null) throw new ArgumentNullException(nameof(core));

        var urls = drive.UseCurrentPage
            ? new[] { RootOf(currentUrl) }
            : drive.CookieUrls;

        var items = new List<CookieItem>();
        var errors = new List<string>();
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(url);
                foreach (var cookie in cookies)
                {
                    if (cookie is null) continue;
                    items.Add(new CookieItem(cookie.Name ?? "", cookie.Value ?? "", cookie.Domain ?? "", cookie.Path ?? "/"));
                }
            }
            catch (Exception ex)
            {
                errors.Add(url + "：" + ex.Message);
            }
        }

        return new CookieSnapshot(drive, items, errors);
    }

    private static string RootOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        return uri.Scheme + "://" + uri.Host + "/";
    }
}
