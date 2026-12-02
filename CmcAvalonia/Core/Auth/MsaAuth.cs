using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Auth;

public sealed class MsaAuthException : Exception
{
    public MsaAuthException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>OAuth / XSTS 错误码，便于 UI 或日志区分。</summary>
    public string Code { get; init; } = "";
}

public sealed record DeviceCodeInfo(
    string UserCode,
    string VerificationUri,
    string DeviceCode,
    int ExpiresIn,
    int Interval);

public sealed record OAuthToken(string AccessToken, string RefreshToken, long ExpiresAt);

public sealed record MsaSession(
    string ProfileId,
    string Uuid,
    string Name,
    string Xuid,
    string MinecraftAccessToken,
    long ExpiresAt,
    OAuthToken Token);

/// <summary>
/// 微软账户设备码登录：device code → OAuth token → Xbox Live → XSTS → Minecraft services。
/// 需要用户在 Azure 注册「个人 Microsoft 账户 + 移动和桌面应用」的 client id。
/// </summary>
public static class MsaAuth
{
    private const string DeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XblUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string MinecraftProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string Scope = "XboxLive.signin offline_access";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    static MsaAuth()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CmcAvalonia/1.0");
    }

    public static async Task<DeviceCodeInfo> RequestDeviceCodeAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new MsaAuthException(
                "还没有填写微软客户端 ID。请先到 Azure 门户申请一个「个人 Microsoft 账户 + 移动和桌面应用」的客户端 ID，填到上方并保存。");
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["scope"] = Scope,
        });
        using var response = await Http.PostAsync(DeviceCodeUrl, form, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw ParseOAuthError(text, (int)response.StatusCode);

        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("微软返回了无法解析的设备码响应");
        var userCode = Str(json, "user_code");
        var verificationUri = Str(json, "verification_uri");
        var deviceCode = Str(json, "device_code");
        var expiresIn = Int(json, "expires_in", 900);
        var interval = Math.Max(1, Int(json, "interval", 5));
        if (userCode.Length == 0 || deviceCode.Length == 0 || verificationUri.Length == 0)
        {
            throw new MsaAuthException("微软返回的设备码响应不完整");
        }
        return new DeviceCodeInfo(userCode, verificationUri, deviceCode, expiresIn, interval);
    }

    public static async Task<OAuthToken> PollForTokenAsync(
        string clientId,
        DeviceCodeInfo info,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, info.ExpiresIn));
        var interval = Math.Max(1, info.Interval);
        var pending = true;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            var (token, error) = await RequestTokenOnceAsync(clientId, info.DeviceCode, cancellationToken).ConfigureAwait(false);
            if (token is not null)
            {
                log?.Invoke("微软：设备码授权成功");
                return token;
            }

            switch (error.Code)
            {
                case "authorization_pending":
                    pending = true;
                    continue;
                case "slow_down":
                    interval += 5;
                    pending = true;
                    log?.Invoke("微软：轮询过快，已自动放慢");
                    continue;
                case "expired_token":
                    throw new MsaAuthException("设备码已过期，请重新点击「开始登录」", error);
                case "authorization_declined":
                    throw new MsaAuthException("你已拒绝本次微软登录", error);
                case "bad_verification_code":
                    throw new MsaAuthException("设备码无效，请重新点击「开始登录」", error);
                default:
                    throw error;
            }
        }

        if (pending) throw new MsaAuthException("等待微软授权超时，请重新点击「开始登录」");
        throw new MsaAuthException("微软登录失败");
    }

    private static async Task<(OAuthToken? Token, MsaAuthException Error)> RequestTokenOnceAsync(
        string clientId,
        string deviceCode,
        CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["client_id"] = clientId.Trim(),
            ["device_code"] = deviceCode,
        });
        using var response = await Http.PostAsync(TokenUrl, form, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = ParseOAuthError(text, (int)response.StatusCode);
            return (null, error);
        }

        var token = ParseToken(text);
        return (token, new MsaAuthException(""));
    }

    public static async Task<OAuthToken> RefreshAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) throw new MsaAuthException("没有可用的刷新令牌，请重新登录");

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId.Trim(),
            ["refresh_token"] = refreshToken,
            ["scope"] = Scope,
        });
        using var response = await Http.PostAsync(TokenUrl, form, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = ParseOAuthError(text, (int)response.StatusCode);
            if (error.Code is "invalid_grant" or "interaction_required" or "consent_required")
            {
                throw new MsaAuthException("微软登录已失效，请到账户页重新登录", error) { Code = error.Code };
            }
            throw error;
        }
        return ParseToken(text);
    }

    /// <summary>设备码全流程；onCode 在拿到 user_code 后立即回调，供 UI 显示。</summary>
    public static async Task<MsaSession> LoginInteractiveAsync(
        string clientId,
        Action<DeviceCodeInfo> onCode,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var info = await RequestDeviceCodeAsync(clientId, cancellationToken).ConfigureAwait(false);
        onCode(info);
        log?.Invoke($"微软：请在 {info.VerificationUri} 输入代码 {info.UserCode}");
        var token = await PollForTokenAsync(clientId, info, log, cancellationToken).ConfigureAwait(false);
        return await CompleteLoginAsync(token, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>用 refresh_token 静默续期，并重新换取 Minecraft 令牌。失败时抛 MsaAuthException。</summary>
    public static async Task EnsureSessionAsync(
        AccountEntry account,
        string clientId,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (account.AccessToken.Length > 0 && account.ExpiresAt > now + 5 * 60 * 1000 &&
            account.Uuid.Length > 0 && account.Name.Length > 0)
        {
            log?.Invoke("微软：现有 Minecraft 令牌仍然有效");
            return;
        }
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new MsaAuthException(
                "还没有填写微软客户端 ID，无法自动续期。请到「账户 → 正版」页填写客户端 ID，或重新登录。");
        }
        if (account.RefreshToken.Length == 0)
        {
            throw new MsaAuthException("该微软账户没有刷新令牌，请到「账户 → 正版」页重新登录");
        }

        log?.Invoke("微软：正在静默续期…");
        var token = await RefreshAsync(clientId, account.RefreshToken, cancellationToken).ConfigureAwait(false);
        var session = await CompleteLoginAsync(token, log, cancellationToken).ConfigureAwait(false);
        Apply(account, session);
    }

    public static void Apply(AccountEntry account, MsaSession session)
    {
        account.Name = session.Name;
        account.Uuid = session.Uuid;
        account.AccessToken = session.MinecraftAccessToken;
        account.ExpiresAt = session.ExpiresAt;
        account.RefreshToken = session.Token.RefreshToken.Length > 0 ? session.Token.RefreshToken : account.RefreshToken;
        account.Xuid = session.Xuid;
        account.LastUsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static async Task<MsaSession> CompleteLoginAsync(OAuthToken token, Action<string>? log, CancellationToken cancellationToken)
    {
        log?.Invoke("微软：正在登录 Xbox Live…");
        var (xblToken, uhs) = await XboxAuthenticateAsync(token.AccessToken, cancellationToken).ConfigureAwait(false);
        log?.Invoke("微软：正在获取 XSTS 授权…");
        var xsts = await XstsAuthorizeAsync(xblToken, cancellationToken).ConfigureAwait(false);
        log?.Invoke("微软：正在换取 Minecraft 令牌…");
        var (mcToken, mcExpiresIn) = await MinecraftLoginAsync(uhs, xsts, cancellationToken).ConfigureAwait(false);
        log?.Invoke("微软：正在读取 Minecraft 档案…");
        var profile = await MinecraftProfileAsync(mcToken, cancellationToken).ConfigureAwait(false);
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(mcExpiresIn).ToUnixTimeMilliseconds();
        log?.Invoke($"微软：登录成功，角色 {profile.Name} ({profile.Id})");
        return new MsaSession(
            profile.Id,
            AccountTypes.FormatUuid(profile.Id),
            profile.Name,
            uhs,
            mcToken,
            expiresAt,
            token);
    }

    private static async Task<(string Token, string Uhs)> XboxAuthenticateAsync(string accessToken, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["AuthMethod"] = "RPS",
                ["SiteName"] = "user.auth.xboxlive.com",
                ["RpsTicket"] = "d=" + accessToken,
            },
            ["RelyingParty"] = "http://auth.xboxlive.com",
            ["TokenType"] = "JWT",
        };
        var (status, text) = await PostJsonAsync(XblUrl, body, null, cancellationToken).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            throw ParseXboxError(text, status, "Xbox Live 登录失败");
        }
        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("Xbox Live 返回了无法解析的数据");
        var token = Str(json, "Token");
        var uhs = DisplayClaim(json, "uhs");
        if (token.Length == 0 || uhs.Length == 0) throw new MsaAuthException("Xbox Live 返回的令牌不完整");
        return (token, uhs);
    }

    private static async Task<string> XstsAuthorizeAsync(string xblToken, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["SandboxId"] = "RETAIL",
                ["UserTokens"] = new JsonArray(xblToken),
            },
            ["RelyingParty"] = "rp://api.minecraftservices.com/",
            ["TokenType"] = "JWT",
        };
        var (status, text) = await PostJsonAsync(XstsUrl, body, null, cancellationToken).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            var xerr = JsonInt(text, "XErr");
            throw new MsaAuthException(ExplainXstsError(xerr, text)) { Code = xerr > 0 ? xerr.ToString() : "" };
        }
        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("XSTS 返回了无法解析的数据");
        var token = Str(json, "Token");
        if (token.Length == 0) throw new MsaAuthException("XSTS 返回的令牌为空");
        return token;
    }

    private static async Task<(string Token, int ExpiresIn)> MinecraftLoginAsync(
        string uhs,
        string xstsToken,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["identityToken"] = $"XBL3.0 x={uhs};{xstsToken}",
        };
        var (status, text) = await PostJsonAsync(MinecraftLoginUrl, body, null, cancellationToken).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            throw ParseMinecraftError(text, status, "Minecraft 登录失败");
        }
        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("Minecraft 登录返回了无法解析的数据");
        var token = Str(json, "access_token");
        var expiresIn = Int(json, "expires_in", 86400);
        if (token.Length == 0) throw new MsaAuthException("Minecraft 登录没有返回 access_token");
        return (token, expiresIn);
    }

    private static async Task<MinecraftProfile> MinecraftProfileAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileUrl);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound)
        {
            throw new MsaAuthException("该微软账户还没有 Minecraft 档案：可能没有购买游戏，或档案尚未创建。");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw ParseMinecraftError(text, (int)response.StatusCode, "读取 Minecraft 档案失败");
        }
        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("Minecraft 档案数据无法解析");
        var id = Str(json, "id");
        var name = Str(json, "name");
        if (id.Length == 0 || name.Length == 0) throw new MsaAuthException("Minecraft 档案缺少 id 或 name");
        return new MinecraftProfile(id, name);
    }

    private static async Task<(int Status, string Text)> PostJsonAsync(
        string url,
        JsonNode body,
        string? bearer,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ((int)response.StatusCode, text);
    }

    private static OAuthToken ParseToken(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json) throw new MsaAuthException("微软令牌响应无法解析");
        var accessToken = Str(json, "access_token");
        var refreshToken = Str(json, "refresh_token");
        var expiresIn = Int(json, "expires_in", 3600);
        if (accessToken.Length == 0) throw new MsaAuthException("微软没有返回 access_token");
        return new OAuthToken(accessToken, refreshToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeMilliseconds());
    }

    private static MsaAuthException ParseOAuthError(string text, int status)
    {
        var code = "";
        var description = "";
        try
        {
            if (JsonNode.Parse(text) is JsonObject json)
            {
                code = Str(json, "error");
                description = Str(json, "error_description");
                if (description.Length == 0) description = Str(json, "message");
            }
        }
        catch
        {
            // 非 JSON 错误页。
        }

        if (description.Length == 0) description = text.Trim();
        if (description.Length > 500) description = description[..500];
        if (description.Length == 0) description = $"微软返回 HTTP {status}";

        var friendly = code switch
        {
            "authorization_pending" => "等待你在微软页面完成授权…",
            "slow_down" => "轮询太快了，正在放慢…",
            "expired_token" => "设备码已过期，请重新开始登录",
            "authorization_declined" => "你已拒绝本次微软登录",
            "invalid_grant" => "微软登录已失效，请重新登录",
            "invalid_client" => "微软客户端 ID 无效，请检查 Azure 应用配置",
            _ => description,
        };

        if (code == "invalid_client" || description.Contains("AADSTS700038", StringComparison.OrdinalIgnoreCase))
        {
            friendly = "微软客户端 ID 无效。请确认它是「个人 Microsoft 账户 + 移动和桌面应用」类型的应用 ID，并允许公共客户端设备码流。";
        }

        return new MsaAuthException(friendly) { Code = code };
    }

    private static MsaAuthException ParseXboxError(string text, int status, string fallback)
    {
        var xerr = JsonInt(text, "XErr");
        if (xerr > 0) return new MsaAuthException(ExplainXstsError(xerr, text)) { Code = xerr.ToString() };
        var message = JsonString(text, "Message");
        if (message.Length == 0) message = JsonString(text, "error_description");
        if (message.Length == 0) message = $"HTTP {status}";
        return new MsaAuthException($"{fallback}：{message}");
    }

    private static MsaAuthException ParseMinecraftError(string text, int status, string fallback)
    {
        var message = JsonString(text, "errorMessage");
        if (message.Length == 0) message = JsonString(text, "error");
        if (message.Length == 0)
        {
            message = text.Trim();
            if (message.Length > 300) message = message[..300];
        }
        if (message.Length == 0) message = $"HTTP {status}";
        return new MsaAuthException($"{fallback}：{message}");
    }

    private static string ExplainXstsError(long xerr, string raw)
    {
        return xerr switch
        {
            2148916233 => "该微软账户还没有 Xbox 档案，请先到 https://www.xbox.com 登录一次创建档案，再回来重试。",
            2148916235 => "该账户所在的国家/地区不支持 Xbox Live。",
            2148916236 => "该账户需要先完成年龄验证。",
            2148916237 => "该账户的 Xbox Live 地区设置不可用，请到 Xbox 官网检查。",
            2148916238 => "该账户是未成年人账户，需要由家庭组里的成年人批准后才能登录。",
            2148916227 => "该微软账户已被 Xbox Live 封禁。",
            2148916229 => "该微软账户已被 Xbox Live 限制。",
            _ => xerr > 0
                ? $"Xbox 登录失败（错误码 {xerr}）。请检查账户是否已创建 Xbox 档案、是否在支持地区。"
                : $"Xbox 登录失败：{Limit(raw, 300)}",
        };
    }

    private static string DisplayClaim(JsonObject json, string key)
    {
        if (json["DisplayClaims"] is not JsonObject claims) return "";
        if (claims["xui"] is not JsonArray xui || xui.Count == 0) return "";
        return xui[0] is JsonObject first ? Str(first, key) : "";
    }

    private static string Limit(string value, int max)
    {
        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }

    private static string JsonString(string text, string key)
    {
        try
        {
            return JsonNode.Parse(text) is JsonObject json ? Str(json, key) : "";
        }
        catch
        {
            return "";
        }
    }

    private static long JsonInt(string text, string key)
    {
        try
        {
            return JsonNode.Parse(text) is JsonObject json ? Int64(json, key) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string Str(JsonObject json, string key)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text ?? "";
        return "";
    }

    private static int Int(JsonObject json, string key, int fallback)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var number)) return number;
            if (value.TryGetValue<long>(out var lng)) return (int)lng;
            if (value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return parsed;
        }
        return fallback;
    }

    private static long Int64(JsonObject json, string key)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is null) return 0;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<int>(out var integer)) return integer;
            if (value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed)) return parsed;
        }
        return 0;
    }
}

/// <summary>Minecraft 档案（只在本文件内部使用，避免与 CmcData 的 AccountInfo 混淆）。</summary>
internal sealed record MinecraftProfile(string Id, string Name);
