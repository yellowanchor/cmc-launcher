using System;
using System.IO;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Install;

/// <summary>
/// <c>versions/&lt;id&gt;/CMC/instance.json</c> 的最小创建逻辑。
///
/// 为什么不直接调 <see cref="CmcAvalonia.Core.InstanceStore"/>：那套 API 要求先有一条
/// <see cref="CmcAvalonia.Core.InstanceInfo"/>，而安装完成时实例还没被扫描到。
/// 这里只“缺哪个键补哪个键”，已有键（包括旧版 Electron 写的 createdAt/lastPlayed/source/gameDir）
/// 一律原样保留，装完再让 VersionScanner 扫一遍即可。
/// </summary>
public static class InstanceMeta
{
    public static string FileFor(CmcPaths paths, string versionId) =>
        Path.Combine(paths.VersionsDir, versionId, "CMC", "instance.json");

    /// <summary>
    /// 确保 instance.json 存在且带有 name / mcVersion / loader。
    /// 已存在的键不覆盖（用户手改过的名字、图标不会被装一次游戏冲掉）。
    /// </summary>
    public static void Ensure(
        CmcPaths paths,
        string versionId,
        string mcVersion,
        string loaderType = "",
        string loaderVersion = "",
        string? displayName = null,
        Action<string>? log = null)
    {
        var file = FileFor(paths, versionId);
        var root = Fs.TryReadJson(file) as JsonObject ?? new JsonObject();
        var created = !File.Exists(file);

        if (root["name"] is not JsonValue name || string.IsNullOrWhiteSpace(Read(name)))
        {
            root["name"] = string.IsNullOrWhiteSpace(displayName) ? versionId : displayName;
        }

        if (root["mcVersion"] is not JsonValue existingVersion || string.IsNullOrWhiteSpace(Read(existingVersion)))
        {
            root["mcVersion"] = mcVersion;
        }

        var type = string.IsNullOrWhiteSpace(loaderType) ? "vanilla" : loaderType;
        if (root["loader"] is not JsonObject loader)
        {
            loader = new JsonObject();
            root["loader"] = loader;
        }
        if (loader["type"] is not JsonValue loaderNode || string.IsNullOrWhiteSpace(Read(loaderNode)))
        {
            loader["type"] = type;
        }
        if (loader["version"] is not JsonValue loaderVersionNode || string.IsNullOrWhiteSpace(Read(loaderVersionNode)))
        {
            loader["version"] = loaderVersion ?? string.Empty;
        }

        if (root["createdAt"] is null)
        {
            root["createdAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
        }

        try
        {
            Fs.WriteJson(file, root);
            if (created) log?.Invoke($"已创建实例配置：versions/{versionId}/CMC/instance.json");
        }
        catch (Exception error)
        {
            log?.Invoke($"写入 versions/{versionId}/CMC/instance.json 失败：{error.Message}");
        }
    }

    private static string Read(JsonValue value) =>
        value.TryGetValue<string>(out var text) ? text : string.Empty;
}
