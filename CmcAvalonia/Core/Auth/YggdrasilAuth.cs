using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Auth;

public sealed class YggdrasilAuthException : Exception
{
    public YggdrasilAuthException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>服务端原始 error 字段（如 ForbiddenOperationException）。</summary>
    public string Error { get; init; } = "";
}

public sealed record YggdrasilSession(
    string ServerUrl,
    string AccessToken,
    string ClientToken,
    string ProfileId,
    string ProfileName);

/// <summary>皮肤站（Yggdrasil / authlib-injector）登录。只实现 authenticate 与 validate，不做自动 refresh。</summary>
public static class YggdrasilAuth
{
    public const string DefaultServer = "https://littleskin.cn/api/yggdrasil";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    static YggdrasilAuth()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CmcAvalonia/1.0 (authlib-injector client)");
    }

    /// <summary>规范化用户输入的服务器地址：补 https://、去末尾斜杠。</summary>
    public static string NormalizeServer(string? input)
    {
        var value = (input ?? "").Trim();
        if (value.Length == 0) value = DefaultServer;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://" + value;
        }
        value = value.TrimEnd('/');
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new YggdrasilAuthException("服务器地址格式不正确，请填写完整的 http(s) 地址");
        }
        return value;
    }

    public static async Task<YggdrasilSession> AuthenticateAsync(
        string serverInput,
        string username,
        string password,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var server = NormalizeServer(serverInput);
        var email = (username ?? "").Trim();
        if (email.Length == 0) throw new YggdrasilAuthException("请输入邮箱或用户名");
        if (string.IsNullOrEmpty(password)) throw new YggdrasilAuthException("请输入密码");

        var clientToken = Guid.NewGuid().ToString();
        var body = new JsonObject
        {
            ["agent"] = new JsonObject
            {
                ["name"] = "Minecraft",
                ["version"] = 1,
            },
            ["username"] = email,
            ["password"] = password,
            ["clientToken"] = clientToken,
            ["requestUser"] = false,
        };

        var url = server + "/authserver/authenticate";
        log?.Invoke($"皮肤站：正在登录 {server}");
        HttpResponseMessage response;
        string text;
        try
        {
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            response = await Http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new YggdrasilAuthException($"无法连接皮肤站：{error.Message}", error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw ParseError(text, (int)response.StatusCode, log);
            }

            JsonObject? json;
            try
            {
                json = JsonNode.Parse(text) as JsonObject;
            }
            catch (Exception error)
            {
                throw new YggdrasilAuthException($"皮肤站返回了无法解析的数据：{error.Message}", error);
            }

            if (json is null) throw new YggdrasilAuthException("皮肤站返回了空数据");

            var accessToken = Str(json, "accessToken");
            var returnedClientToken = Str(json, "clientToken");
            if (returnedClientToken.Length == 0) returnedClientToken = clientToken;
            var profile = json["selectedProfile"] as JsonObject;
            if (profile is null)
            {
                throw new YggdrasilAuthException("登录成功，但该账户没有可用的 Minecraft 角色（selectedProfile 为空）");
            }
            var profileId = Str(profile, "id").Replace("-", "");
            var profileName = Str(profile, "name");
            if (accessToken.Length == 0 || profileId.Length == 0 || profileName.Length == 0)
            {
                throw new YggdrasilAuthException("皮肤站返回的数据不完整（缺少 accessToken / selectedProfile）");
            }

            log?.Invoke($"皮肤站：登录成功，角色 {profileName} ({profileId})");
            return new YggdrasilSession(server, accessToken, returnedClientToken, profileId, profileName);
        }
    }

    /// <summary>校验令牌是否仍有效；网络错误按“未知”处理，返回 true 避免误拦启动。</summary>
    public static async Task<bool> ValidateAsync(
        string serverInput,
        string accessToken,
        string clientToken,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return false;
        var server = NormalizeServer(serverInput);
        var body = new JsonObject
        {
            ["accessToken"] = accessToken,
            ["clientToken"] = clientToken ?? "",
        };

        try
        {
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(server + "/authserver/validate", content, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;
            if ((int)response.StatusCode is 401 or 403)
            {
                log?.Invoke("皮肤站：令牌已失效，需要重新登录");
                return false;
            }
            log?.Invoke($"皮肤站：校验令牌返回 HTTP {(int)response.StatusCode}，按有效处理");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            log?.Invoke($"皮肤站：校验令牌时网络异常（{error.Message}），按有效处理");
            return true;
        }
    }

    private static YggdrasilAuthException ParseError(string text, int status, Action<string>? log)
    {
        string error = "";
        string message = "";
        try
        {
            if (JsonNode.Parse(text) is JsonObject json)
            {
                error = Str(json, "error");
                message = Str(json, "errorMessage");
            }
        }
        catch
        {
            // 非 JSON 错误页，保留原始片段。
        }

        if (message.Length == 0)
        {
            message = text.Trim();
            if (message.Length > 300) message = message[..300];
        }
        if (message.Length == 0) message = $"皮肤站返回 HTTP {status}";

        log?.Invoke($"皮肤站登录失败（HTTP {status}）：{message}");
        return new YggdrasilAuthException(message)
        {
            Error = error.Length > 0 ? error : $"HTTP {status}",
        };
    }

    private static string Str(JsonObject json, string key)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text ?? "";
        return "";
    }
}
