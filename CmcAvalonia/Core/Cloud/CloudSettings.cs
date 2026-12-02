using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Cloud;

/// <summary>cloud.json 的内容。密码不在这里——它单独走 DPAPI 加密的 cloud.secret。</summary>
public sealed class CloudConfig
{
    public bool Enabled { get; set; }

    /// <summary>服务器地址，例如 <c>https://dav.jianguoyun.com/dav/</c>。</summary>
    public string Url { get; set; } = "";

    public string User { get; set; } = "";

    /// <summary>远端目录（相对服务器地址），默认 <c>mcsave</c>。</summary>
    public string RemoteDir { get; set; } = CloudSettings.DefaultRemoteDir;

    /// <summary>上次上传用的整合包 id（规格 §4：cloud.json 记住上次选择）。</summary>
    public string LastInstanceId { get; set; } = "";

    /// <summary>
    /// 内置网关的网盘挂载名（如 <c>夸克网盘</c>），OpenList 传输用。
    /// 留空时自动从 <c>/api/admin/storage/list</c> 取第一个可用挂载。
    /// </summary>
    public string OpenListMount { get; set; } = "";

    /// <summary>传输方式：<c>auto</c>（默认）/ <c>webdav</c> / <c>openlist</c>。</summary>
    public string Transport { get; set; } = CloudTransportFactory.AutoMode;

    public CloudConfig Clone() => new()
    {
        Enabled = Enabled,
        Url = Url,
        User = User,
        RemoteDir = RemoteDir,
        LastInstanceId = LastInstanceId,
        OpenListMount = OpenListMount,
        Transport = Transport,
    };
}

/// <summary>
/// 云存档配置读写。
///
/// 落盘规则（对齐旧版 <c>store/cloud.ts</c>「拒绝明文」的意图）：
/// <list type="bullet">
///   <item><c>CMC/cloud.json</c>：enabled / url / user / remoteDir，原子写，保留未知字段（别的版本/别的功能可能往里加东西）；</item>
///   <item><c>CMC/cloud.secret</c>：DPAPI(CurrentUser) 加密后的 Base64 <b>只有密文</b>；加密失败就抛异常，绝不退回明文；</item>
///   <item>密码留空 = 不修改已保存的密码；显式清除密码会删掉 secret 文件。</item>
/// </list>
/// </summary>
public static class CloudSettings
{
    public const string DefaultRemoteDir = "mcsave";

    private const string KeyEnabled = "enabled";
    private const string KeyUrl = "url";
    private const string KeyUser = "user";
    private const string KeyRemoteDir = "remoteDir";
    private const string KeyLastInstanceId = "lastInstanceId";
    private const string KeyOpenListMount = "openListMount";
    private const string KeyTransport = "transport";

    public static string ConfigFile(CmcPaths paths) => Path.Combine(paths.DataDir, "cloud.json");

    public static string SecretFile(CmcPaths paths) => Path.Combine(paths.DataDir, "cloud.secret");

    public static bool HasPassword(CmcPaths paths)
    {
        var file = SecretFile(paths);
        return File.Exists(file) && new FileInfo(file).Length > 0;
    }

    /// <summary>读配置；文件不存在/坏掉都返回默认值（默认启用、空地址），让界面能正常打开。</summary>
    public static CloudConfig Load(CmcPaths paths)
    {
        var config = new CloudConfig();
        var file = ConfigFile(paths);
        if (!File.Exists(file)) return config;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
            if (root is null) return config;
            config.Enabled = ReadBool(root, KeyEnabled);
            config.Url = ReadString(root, KeyUrl);
            config.User = ReadString(root, KeyUser);
            var remoteDir = ReadString(root, KeyRemoteDir);
            config.RemoteDir = NormalizeRemoteDir(remoteDir);
            config.LastInstanceId = ReadString(root, KeyLastInstanceId);
            config.OpenListMount = ReadString(root, KeyOpenListMount);
            config.Transport = CloudTransportFactory.NormalizeMode(ReadString(root, KeyTransport));
        }
        catch (Exception)
        {
            // 配置坏了不该让整个页面打不开：用默认值，用户点一次「保存配置」就会覆盖成合法 JSON。
        }
        return config;
    }

    /// <summary>写 enabled/url/user/remoteDir/lastInstanceId/openListMount/transport 等键，其他键原样保留；先写临时文件再替换，避免半截 JSON。</summary>
    public static void Save(CmcPaths paths, CloudConfig config)
    {
        Directory.CreateDirectory(paths.DataDir);
        var file = ConfigFile(paths);

        JsonObject root = new();
        if (File.Exists(file))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) is JsonObject existing) root = existing;
            }
            catch (Exception)
            {
                root = new JsonObject();
            }
        }

        root[KeyEnabled] = config.Enabled;
        root[KeyUrl] = (config.Url ?? "").Trim();
        root[KeyUser] = (config.User ?? "").Trim();
        root[KeyRemoteDir] = NormalizeRemoteDir(config.RemoteDir);
        root[KeyLastInstanceId] = (config.LastInstanceId ?? "").Trim();
        root[KeyOpenListMount] = OpenListTransport.NormalizeMount(config.OpenListMount);
        root[KeyTransport] = CloudTransportFactory.NormalizeMode(config.Transport);

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        WriteAtomic(file, json);
    }

    /// <summary>
    /// 保存密码：<paramref name="password"/> 为 null 表示不改，空串表示清除。
    /// 加密失败（DPAPI 不可用）直接抛中文异常，调用方负责提示，绝不写明文。
    /// </summary>
    public static void SavePassword(CmcPaths paths, string? password)
    {
        if (password is null) return;
        var file = SecretFile(paths);
        if (password.Length == 0)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { /* 删不掉也不影响使用，下次会覆盖 */ }
            return;
        }

        var encrypted = Dpapi.Protect(password);
        Directory.CreateDirectory(paths.DataDir);
        WriteAtomic(file, encrypted);
    }

    /// <summary>读密码；返回 (密码, 错误原因)。没有 secret 文件 → (null, null)。解密失败给中文提示。</summary>
    public static (string? Password, string? Error) ReadPassword(CmcPaths paths)
    {
        var file = SecretFile(paths);
        if (!File.Exists(file)) return (null, null);
        string base64;
        try
        {
            base64 = File.ReadAllText(file, Encoding.UTF8);
        }
        catch (IOException ex)
        {
            return (null, $"读取已保存的密码失败：{ex.Message}");
        }

        var plain = Dpapi.Unprotect(base64);
        if (plain is null)
        {
            return (null, "已保存的密码无法解密（可能换过 Windows 用户，或 cloud.secret 被改动），请重新输入密码后点「保存配置」。");
        }
        return (plain, null);
    }

    /// <summary>远端目录统一成「无首尾斜杠」；空值回落到 mcsave。</summary>
    public static string NormalizeRemoteDir(string? remoteDir)
    {
        var value = (remoteDir ?? "").Replace('\\', '/').Trim().Trim('/');
        while (value.Contains("//", StringComparison.Ordinal)) value = value.Replace("//", "/", StringComparison.Ordinal);
        return value.Length == 0 ? DefaultRemoteDir : value;
    }

    private static void WriteAtomic(string file, string content)
    {
        var directory = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = file + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, file, overwrite: true);
    }

    private static bool ReadBool(JsonObject root, string key) =>
        root[key] is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static string ReadString(JsonObject root, string key) =>
        root[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result : "";
}
