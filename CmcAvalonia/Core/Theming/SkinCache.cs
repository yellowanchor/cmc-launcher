using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CmcAvalonia.Core.Auth;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Theming;

/// <summary>
/// 账号头像的统一入口：所有界面（概览账户卡 / 账户切换面板 / 账户页）都从这里拿位图，
/// 保证「同一份皮肤文件 → 同一套缓存 → 切换账号立刻生效」。
///
/// 两个职责：
/// 1. <see cref="Head"/>：读 <c>CMC/skins/&lt;accountId&gt;.png</c>，把 (8,8,8,8) 那张脸裁出来放大到
///    size×size（最近邻，保留像素风）；没有皮肤文件就退回内置 Steve/Alex。
/// 2. <see cref="EnsureRemoteSkinAsync"/>：正版 / 皮肤站账号真去会话服务器拉皮肤，落盘并缓存 24 小时
///    （<c>CMC/skins/.meta.json</c> 记时间与来源 url）。失败只记一行日志并回退内置头像，
///    绝不抛异常、绝不阻塞 UI（HttpClient 8 秒超时 + 调用方 async 等待）。
/// </summary>
public static class SkinCache
{
    /// <summary>默认头像边长（账户切换面板 / 概览卡 / 账户页列表）。</summary>
    public const int DefaultHeadSize = 32;

    /// <summary>头像缓存有效期：24 小时。过期后下次进页面会重新拉一次。</summary>
    public const long TtlMs = 24L * 60 * 60 * 1000;

    private static readonly HttpClient Http = CreateHttp();

    /// <summary>头像位图缓存：key = 账号 id | 边长 | 皮肤文件 mtime（文件一变 key 就变，立刻换新图）。</summary>
    private static readonly Dictionary<string, Bitmap?> Heads = new(StringComparer.Ordinal);

    /// <summary>正在拉取的账号：同一边号被多个页面同时请求时只发一次请求。</summary>
    private static readonly Dictionary<string, Task<bool>> InFlight = new(StringComparer.Ordinal);

    /// <summary>已经记过失败日志的账号：避免每次刷新都往日志里刷同一行。</summary>
    private static readonly HashSet<string> FailedLogged = new(StringComparer.Ordinal);

    private static readonly object Gate = new();

    private static HttpClient CreateHttp()
    {
        // 需求：超时 8 秒、不要卡 UI。HttpClient.Timeout 之外 FetchCoreAsync 里还会挂一个 8 秒的 CTS，
        // 保证「解析 + 下载 PNG」整条链路也不会超时。
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CMC-Avalonia/1.0 (skin cache)");
        }
        catch (Exception)
        {
            // 个别平台不允许改默认头，忽略即可（不影响请求）
        }

        return client;
    }

    /// <summary>皮肤缓存元数据文件：<c>CMC/skins/.meta.json</c>。</summary>
    public static string MetaFile(CmcPaths paths) => Path.Combine(Skins.Folder(paths), ".meta.json");

    /// <summary>
    /// 取账号头像。皮肤文件存在（且 mtime 未变）时走缓存，否则重新解码；
    /// 没有皮肤文件时返回内置 Steve（离线 / 正版）或 Alex（皮肤站）。
    /// </summary>
    public static Bitmap? Head(CmcPaths paths, AccountEntry entry, int size = DefaultHeadSize)
    {
        if (entry is null) return null;

        var file = Skins.FileFor(paths, entry.Id);
        var stamp = 0L;
        try
        {
            if (File.Exists(file)) stamp = File.GetLastWriteTimeUtc(file).Ticks;
        }
        catch (IOException)
        {
            // 拿不到 mtime 就当没变，最多多显示一会儿旧头像
        }

        var key = entry.Id + "|" + size + "|" + stamp;
        lock (Gate)
        {
            if (Heads.TryGetValue(key, out var cached)) return cached;
        }

        Bitmap? head = null;
        try
        {
            var state = Skins.Read(paths, entry.Id, entry.DisplayName);
            var bytes = state.Bytes ?? BuiltinSkins.Bytes(
                AccountTypes.Normalize(entry.Type) == AccountTypes.Authlib ? BuiltinSkins.Alex : BuiltinSkins.Steve);
            head = BuildHead(bytes, size);
        }
        catch (Exception)
        {
            head = null;
        }

        lock (Gate) Heads[key] = head;
        return head;
    }

    /// <summary>把 64×64（或 64×32）皮肤图里 (8,8,8,8) 的头画到 size×size 位图上，最近邻采样。</summary>
    public static Bitmap? BuildHead(byte[]? png, int size = DefaultHeadSize)
    {
        if (png is null || png.Length == 0 || size <= 0) return null;

        try
        {
            using var stream = new MemoryStream(png, writable: false);
            using var source = new Bitmap(stream);
            var target = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
            using (var context = target.CreateDrawingContext())
            using (context.PushRenderOptions(new RenderOptions
                   {
                       BitmapInterpolationMode = BitmapInterpolationMode.None,
                   }))
            {
                context.DrawImage(source, new Rect(8, 8, 8, 8), new Rect(0, 0, size, size));
            }

            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 确保某个账号的皮肤已从远端拉过（24 小时内不重复拉）。
    /// 返回值 = 这次是否真的下到了新皮肤（true 时调用方应刷新界面）。
    /// 离线账号直接返回 false，不发任何请求。
    /// </summary>
    public static Task<bool> EnsureRemoteSkinAsync(CmcPaths paths, AccountEntry entry, Action<string>? log = null)
    {
        if (entry is null) return Task.FromResult(false);

        var type = AccountTypes.Normalize(entry.Type);
        if (type == AccountTypes.Offline) return Task.FromResult(false);
        if (ProfileUrl(entry) is null) return Task.FromResult(false);

        if (IsFresh(paths, entry.Id)) return Task.FromResult(false);

        lock (Gate)
        {
            if (InFlight.TryGetValue(entry.Id, out var running)) return running;

            // 用 Task.Run 保证「赋值进 InFlight」一定发生在 FetchCoreAsync 的 finally 清理之前
            // （否则请求若同步失败，字典里会残留一个已完成的 Task，之后永远拿到 false）。
            var task = Task.Run(() => FetchCoreAsync(paths, entry, log));
            InFlight[entry.Id] = task;
            return task;
        }
    }

    /// <summary>批量预热（账户页 / 概览页共用）。返回本次真正下到皮肤的账号数。</summary>
    public static async Task<int> WarmAsync(CmcPaths paths, IEnumerable<AccountEntry> entries, Action<string>? log = null)
    {
        var fetched = 0;
        foreach (var entry in entries)
        {
            if (await EnsureRemoteSkinAsync(paths, entry, log).ConfigureAwait(false)) fetched += 1;
        }

        return fetched;
    }

    // ---------- 以下为内部实现 ----------

    private static async Task<bool> FetchCoreAsync(CmcPaths paths, AccountEntry entry, Action<string>? log)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            var profileUrl = ProfileUrl(entry);
            if (profileUrl is null) return false;

            var profile = await Http.GetStringAsync(profileUrl, cts.Token).ConfigureAwait(false);
            var skinUrl = ParseSkinUrl(profile);
            if (skinUrl is null)
            {
                Fail(entry, log, "会话服务器没有返回 SKIN 纹理");
                return false;
            }

            var bytes = await Http.GetByteArrayAsync(skinUrl, cts.Token).ConfigureAwait(false);
            if (!Skins.IsSkin(bytes, out var error))
            {
                Fail(entry, log, "下载到的不是合法皮肤（" + error + "）");
                return false;
            }

            Skins.Save(paths, entry.Id, bytes);
            WriteMeta(paths, entry.Id, skinUrl);
            log?.Invoke(
                $"[皮肤] 已拉取 {entry.DisplayName}（{AccountTypes.Label(entry.Type)}）的头像：{skinUrl} → {Skins.FileFor(paths, entry.Id)}");
            return true;
        }
        catch (OperationCanceledException)
        {
            Fail(entry, log, "请求超时（8 秒）");
            return false;
        }
        catch (Exception error)
        {
            Fail(entry, log, error.Message);
            return false;
        }
        finally
        {
            lock (Gate) InFlight.Remove(entry.Id);
        }
    }

    /// <summary>
    /// 会话服务器 profile 地址：正版走 Mojang；皮肤站走 &lt;serverUrl&gt;/sessionserver/…。
    /// **uuid 必须去掉横线**——littleskin 等皮肤站带横线会直接 404（实测）。
    /// </summary>
    private static string? ProfileUrl(AccountEntry entry)
    {
        var raw = string.IsNullOrWhiteSpace(entry.Uuid) ? entry.ProfileId : entry.Uuid;
        var id = (raw ?? string.Empty).Replace("-", string.Empty).Trim();
        if (id.Length != 32) return null;

        if (AccountTypes.Normalize(entry.Type) == AccountTypes.Msa)
        {
            return "https://sessionserver.mojang.com/session/minecraft/profile/" + id;
        }

        var server = YggdrasilAuth.NormalizeServer(entry.ServerUrl);
        return server + "/sessionserver/session/minecraft/profile/" + id;
    }

    /// <summary>从 profile JSON 里挖出 <c>properties[name=textures].value</c> → base64 → textures.SKIN.url。</summary>
    private static string? ParseSkinUrl(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var root = JsonNode.Parse(json) as JsonObject;
        if (root?["properties"] is not JsonArray properties) return null;

        foreach (var node in properties)
        {
            if (node is not JsonObject property) continue;
            if (!string.Equals((string?)property["name"], "textures", StringComparison.OrdinalIgnoreCase)) continue;

            var value = (string?)property["value"];
            if (string.IsNullOrWhiteSpace(value)) continue;

            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value));
                var decodedNode = JsonNode.Parse(decoded);
                if (decodedNode?["textures"]?["SKIN"]?["url"] is JsonValue urlNode &&
                    urlNode.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url))
                {
                    return url;
                }
            }
            catch (FormatException)
            {
                // value 不是合法 base64：跳过这个属性，继续找下一个
            }
        }

        return null;
    }

    /// <summary>缓存是否还新鲜（24 小时内 + 皮肤文件真的在）。</summary>
    private static bool IsFresh(CmcPaths paths, string accountId)
    {
        if (!File.Exists(Skins.FileFor(paths, accountId))) return false;

        try
        {
            var meta = ReadMeta(paths);
            if (meta[accountId] is not JsonObject node) return false;
            if (node["time"] is not JsonValue timeNode || !timeNode.TryGetValue<long>(out var time)) return false;
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - time < TtlMs;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static JsonObject ReadMeta(CmcPaths paths)
    {
        try
        {
            var file = MetaFile(paths);
            if (!File.Exists(file)) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new JsonObject();
        }
        catch (Exception)
        {
            return new JsonObject();
        }
    }

    private static void WriteMeta(CmcPaths paths, string accountId, string skinUrl)
    {
        try
        {
            var folder = Skins.Folder(paths);
            Directory.CreateDirectory(folder);
            var meta = ReadMeta(paths);
            meta[accountId] = new JsonObject
            {
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["url"] = skinUrl,
            };

            var file = MetaFile(paths);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, meta.ToJsonString());
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception)
        {
            // 元数据只是缓存用的，写不进去最多下次多拉一次，不影响头像
        }
    }

    private static void Fail(AccountEntry entry, Action<string>? log, string reason)
    {
        if (log is null) return;

        bool first;
        lock (Gate) first = FailedLogged.Add(entry.Id + "|" + reason);
        if (!first) return;

        log("皮肤：拉取 " + entry.DisplayName + "（" + AccountTypes.Label(entry.Type) + "）失败：" + reason +
            "；已回退内置头像，可在账户页「重新登录」后再试。");
    }
}
