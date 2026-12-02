using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>
/// OpenList 管理页的登录会话：用本机回环地址调 <c>POST /api/auth/login</c> 换 JWT，
/// 再把 token 交给 <see cref="WebViewHost"/> 在页面脚本执行前塞进 localStorage。
///
/// 为什么不直接把账号密码填进登录表单：OpenList 的前端把 token 存在 localStorage
/// （key = <c>token</c>），只要文档创建时就有这个键，路由守卫会直接放行进后台首页，
/// 不会闪一下登录表单。登录接口本身只在 127.0.0.1 上走，且 UseProxy=false，
/// 避免系统代理把「本机回环」也劫持走（那会让自动登录偶发失败）。
/// </summary>
public sealed class GatewaySession
{
    /// <summary>token 缓存时长：OpenList 默认 token 24h 有效，这里 8 分钟只是「同一次打开会话」内复用，过期就重新换。</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(8);

    private readonly GatewayService _gateway;
    private readonly Action<string> _log;
    private readonly HttpClient _http;
    private readonly object _gate = new();

    private string? _token;
    private string _tokenAdminUrl = "";
    private DateTimeOffset _tokenAt = DateTimeOffset.MinValue;

    /// <summary>上一次失败原因（给 UI 显示；成功时清空）。</summary>
    public string? LastError { get; private set; }

    public GatewaySession(GatewayService gateway, Action<string> log)
    {
        _gateway = gateway;
        _log = log;
        var handler = new HttpClientHandler
        {
            // 管理页可能开在 127.0.0.1 的备用端口，绝不能交给系统代理。
            UseProxy = false,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    /// <summary>
    /// 取管理页 token。命中缓存（8 分钟内、且 AdminUrl 没变）直接返回；
    /// <paramref name="force"/> 为 true 时忽略缓存重新登录。
    /// 失败返回 null，并把中文原因写进 <see cref="LastError"/>，绝不抛异常给 UI 线程。
    /// </summary>
    public async Task<string?> GetAdminTokenAsync(bool force = false)
    {
        var adminUrl = _gateway.AdminUrl;
        var password = _gateway.AdminPassword;

        if (string.IsNullOrEmpty(password))
        {
            LastError = "还没有设置管理密码，请先点「一键启用」生成账号。";
            return null;
        }

        lock (_gate)
        {
            if (!force &&
                _token is not null &&
                _tokenAdminUrl == adminUrl &&
                DateTimeOffset.UtcNow - _tokenAt < TokenLifetime)
            {
                return _token;
            }
        }

        var endpoint = new Uri(new Uri(adminUrl), "api/auth/login");
        try
        {
            var body = JsonSerializer.Serialize(new { username = "admin", password });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(endpoint, content).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                LastError = $"登录接口返回 HTTP {(int)response.StatusCode}（{endpoint}）";
                _log("自动登录失败：" + LastError);
                return null;
            }

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;

            var code = root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number
                ? codeElement.GetInt32()
                : -1;
            string? token = null;
            if (root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("token", out var tokenElement))
            {
                token = tokenElement.GetString();
            }

            if (code != 200 || string.IsNullOrWhiteSpace(token))
            {
                var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
                LastError = $"登录被拒绝（code={code}{(string.IsNullOrWhiteSpace(message) ? "" : "，" + message)}）";
                _log("自动登录失败：" + LastError);
                return null;
            }

            lock (_gate)
            {
                _token = token;
                _tokenAdminUrl = adminUrl;
                _tokenAt = DateTimeOffset.UtcNow;
            }

            LastError = null;
            // token 打码后再写日志：日志会给用户看/可能被贴到 issue，不能带完整凭据。
            _log($"自动登录成功：已从 {endpoint} 取得 token（{Mask(token!)}，缓存 8 分钟）。");
            return token;
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                TaskCanceledException => $"登录接口超时（{endpoint}）",
                HttpRequestException http => $"连不上本地管理页（{endpoint}）：{http.Message}",
                JsonException => "登录接口返回的不是 JSON（管理页可能还没启动完）",
                _ => ex.Message,
            };
            _log("自动登录失败：" + LastError);
            return null;
        }
    }

    /// <summary>网关重启 / 端口变化后强制丢弃缓存。</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _token = null;
            _tokenAt = DateTimeOffset.MinValue;
        }
    }

    private static string Mask(string token) =>
        token.Length <= 10 ? token[..Math.Min(4, token.Length)] + "…" : token[..6] + "…" + token[^4..];
}
