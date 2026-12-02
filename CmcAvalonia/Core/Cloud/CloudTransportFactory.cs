using System;
using System.IO;
using System.Text.Json;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Gateway.Browser;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// 决定云存档用哪种传输方式。
///
/// 规则：
/// <list type="bullet">
///   <item><c>transport=openlist</c>：强制走内置网关 HTTP API（用于自测外部 OpenList）；</item>
///   <item><c>transport=webdav</c>：强制走 WebDAV（外部真网盘，如坚果云 / AList）；</item>
///   <item><c>transport=auto</c>（默认）：地址指向本机、且端口等于内置网关端口 → OpenList API，否则 WebDAV。</item>
/// </list>
/// 「本机」= 127.0.0.1 / localhost / ::1；内置网关的 <c>/dav</c> 对 admin 只读，写操作必须走 API。
/// </summary>
public static class CloudTransportFactory
{
    public const string AutoMode = "auto";
    public const string WebDavMode = "webdav";
    public const string OpenListMode = "openlist";

    /// <summary>把用户填的/配置里存的字符串规整成三种模式之一（脏数据回落 auto）。</summary>
    public static string NormalizeMode(string? mode)
    {
        var value = (mode ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            OpenListMode => OpenListMode,
            WebDavMode => WebDavMode,
            _ => AutoMode,
        };
    }

    /// <summary>给界面状态行用的短名称。</summary>
    public static string Describe(string? kind) => NormalizeMode(kind) switch
    {
        OpenListMode => "内置网关 API",
        WebDavMode => "WebDAV",
        _ => "自动",
    };

    /// <summary>是不是本机内置网关的地址（本机 host + 端口等于网关端口）。</summary>
    public static bool IsBuiltinGatewayUrl(string? url, GatewayService? gateway)
    {
        if (!TryParse(url, out var host, out var port)) return false;
        if (!IsLoopback(host)) return false;
        var gatewayPort = ResolveGatewayPort(gateway);
        return gatewayPort > 0 && port == gatewayPort;
    }

    /// <summary>
    /// 网关端口。本进程自己启动过网关时 <see cref="GatewayService.Port"/> 就是答案；
    /// 但网关常常是外部进程（用户直接开 openlist.exe，或上次没关），这时 <c>Port</c> 是 0，
    /// 端口只写在 <c>CMC/gateway/data/config.json</c> 的 <c>scheme.http_port</c> 里，读它才算得出来。
    /// </summary>
    private static int ResolveGatewayPort(GatewayService? gateway)
    {
        if (gateway is null) return 0;
        if (gateway.Port > 0) return gateway.Port;
        try
        {
            var file = gateway.ConfigFile;
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return 0;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("scheme", out var scheme) &&
                scheme.ValueKind == JsonValueKind.Object &&
                scheme.TryGetProperty("http_port", out var portElement) &&
                portElement.TryGetInt32(out var port) && port > 0 && port <= 65535)
            {
                return port;
            }
        }
        catch
        {
            // 配置文件读不出来就当不知道端口：auto 会退回 WebDAV，不会崩。
        }

        return 0;
    }

    /// <summary>
    /// 最终会用哪种传输（auto 也解析成具体的一种）。界面状态行、日志都用它。
    /// 注意：配置地址为空时（还没设置）按 WebDAV 显示，避免误导成「内置网关已就绪」。
    /// </summary>
    public static string ResolveKind(CloudConfig? config, string? url, GatewayService? gateway)
    {
        var mode = NormalizeMode(config?.Transport);
        if (mode == OpenListMode) return OpenListMode;
        if (mode == WebDavMode) return WebDavMode;
        return IsBuiltinGatewayUrl(url, gateway) ? OpenListMode : WebDavMode;
    }

    /// <summary>
    /// 造一个传输实现。<paramref name="gateway"/> 非空且是内置网关时，token 复用
    /// <see cref="GatewaySession"/> 的 8 分钟缓存（和网关控制台共用，不会每次操作都重新登录）。
    /// </summary>
    public static ICloudTransport Create(
        CloudConfig? config,
        string? url,
        string? user,
        string? password,
        GatewayService? gateway,
        Action<string>? log = null)
    {
        var kind = ResolveKind(config, url, gateway);
        if (kind == OpenListMode)
        {
            var baseUrl = OpenListTransport.NormalizeBaseUrl(url);
            var mount = config?.OpenListMount;
            if (gateway is not null && IsBuiltinGatewayUrl(url, gateway))
            {
                // 网关本进程启动时 _port 才非 0；外部进程起的网关 Port 是 0，
                // 这时 GatewayService.AdminUrl 会回落 5244，GatewaySession 会登错端口，
                // 所以改用落盘的 admin 密码直接对 baseUrl 登录。
                if (gateway.Port > 0)
                {
                    var session = new GatewaySession(gateway, log ?? (_ => { }));
                    return new OpenListTransport(baseUrl, session.GetAdminTokenAsync, mount, log);
                }

                var storedPassword = gateway.AdminPassword;
                if (!string.IsNullOrEmpty(storedPassword))
                {
                    return new OpenListTransport(baseUrl, "admin", storedPassword, mount, log);
                }

                var fallbackSession = new GatewaySession(gateway, log ?? (_ => { }));
                return new OpenListTransport(baseUrl, fallbackSession.GetAdminTokenAsync, mount, log);
            }

            // 外部 OpenList（或命令行自测）：自己用 admin 账号换 token。
            return new OpenListTransport(baseUrl, user ?? "admin", password ?? "", mount, log);
        }

        return new WebDavTransport(url ?? "", user ?? "", password ?? "");
    }

    private static bool IsLoopback(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "::1", StringComparison.Ordinal) ||
        string.Equals(host, "[::1]", StringComparison.Ordinal) ||
        string.Equals(host, "0.0.0.0", StringComparison.Ordinal);

    private static bool TryParse(string? url, out string host, out int port)
    {
        host = "";
        port = 0;
        var value = (url ?? "").Trim();
        if (value.Length == 0) return false;
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value.TrimStart('/');
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        host = uri.Host;
        port = uri.IsDefaultPort ? (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80) : uri.Port;
        return host.Length > 0;
    }
}
