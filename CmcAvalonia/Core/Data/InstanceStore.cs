using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>实例设置的可编辑视图（只映射本页会改的键，其它键原样留在文件里）。</summary>
public sealed class InstanceView
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    /// <summary><c>null</c> = 跟随全局内存设置（旧版语义）。</summary>
    public int? MemoryMb { get; init; }

    /// <summary>空串 = 跟随全局 Java。</summary>
    public string JavaPath { get; init; } = string.Empty;

    public string JvmArgs { get; init; } = string.Empty;
    public string GameArgs { get; init; } = string.Empty;
    public string PreLaunchCommand { get; init; } = string.Empty;
    public bool NoModUpdate { get; init; }
    public bool AutoJoinServer { get; init; }

    /// <summary>旧版的自动进服存的是服务器地址字符串，切开关时要写回去，不能丢掉。</summary>
    public string LegacyAutoJoinServer { get; init; } = string.Empty;

    public bool Isolation { get; init; } = true;

    /// <summary><c>window</c> 键不存在（或为 null）= 跟随全局窗口设置。</summary>
    public bool WindowFollowsGlobal { get; init; } = true;

    public string WindowMode { get; init; } = "default";
    public int WindowWidth { get; init; } = WindowSizing.DefaultWidth;
    public int WindowHeight { get; init; } = WindowSizing.DefaultHeight;

    /// <summary>instance.json 是否已存在（不存在时值全部是默认 / 全局）。</summary>
    public bool HasFile { get; init; }

    /// <summary>
    /// <c>source</c> 键（整合包来源）。旧版 Electron 写的结构，新版只读不猜：
    /// 没有这个键、或 <c>type != "modpack"</c> 的版本不参与整合包更新检查。
    /// </summary>
    public InstanceSource? Source { get; init; }
}

/// <summary>
/// <c>instance.json</c> 里的 <c>source</c> 对象：
/// <c>{ "type": "modpack", "platform": "modrinth", "projectId": "...", "versionId": "...", "versionNumber": "...", "installedAt": "..." }</c>。
/// 字段全部按字符串读（旧版可能只写其中几个），缺失的就是空串。
/// </summary>
public sealed class InstanceSource
{
    public string Type { get; init; } = string.Empty;
    public string Platform { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string VersionId { get; init; } = string.Empty;
    public string VersionNumber { get; init; } = string.Empty;
    public string InstalledAt { get; init; } = string.Empty;

    /// <summary>是否「从 Modrinth 整合包安装」（只有这种参与更新检查）。</summary>
    public bool IsModpack => string.Equals(Type, "modpack", StringComparison.OrdinalIgnoreCase);

    /// <summary>有 projectId 才查得动 Modrinth；本地 mrpack 导入没有，就不查。</summary>
    public bool CanCheckUpdate => IsModpack && !string.IsNullOrWhiteSpace(ProjectId);

    /// <summary>来源描述，给概览卡显示。</summary>
    public string Summary
    {
        get
        {
            if (!IsModpack)
            {
                if (string.Equals(Type, "manual", StringComparison.OrdinalIgnoreCase))
                {
                    return "手工创建";
                }

                if (string.Equals(Type, "local", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(Platform, "mrpack", StringComparison.OrdinalIgnoreCase)) return "本地 .mrpack 导入";
                    if (string.Equals(Platform, "curseforge", StringComparison.OrdinalIgnoreCase)) return "本地 CurseForge 整合包";
                    if (string.Equals(Platform, "zip", StringComparison.OrdinalIgnoreCase)) return "本地 zip 整合包";
                    return "本地导入";
                }

                return string.IsNullOrWhiteSpace(Platform) ? Type : $"本地导入（{Platform}）";
            }

            var version = string.IsNullOrWhiteSpace(VersionNumber) ? VersionId : VersionNumber;
            return string.Join(" · ", new[] { "Modrinth 整合包", version }.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public static InstanceSource? Parse(JsonObject? node)
    {
        if (node is null) return null;
        var source = new InstanceSource
        {
            Type = InstanceStore.ReadString(node, "type"),
            Platform = InstanceStore.ReadString(node, "platform"),
            ProjectId = InstanceStore.ReadString(node, "projectId"),
            VersionId = InstanceStore.ReadString(node, "versionId"),
            VersionNumber = InstanceStore.ReadString(node, "versionNumber"),
            InstalledAt = InstanceStore.ReadString(node, "installedAt")
        };
        return source.Type.Length == 0 && source.Platform.Length == 0 && source.VersionId.Length == 0
            ? null
            : source;
    }
}

/// <summary>
/// <c>versions/&lt;id&gt;/CMC/instance.json</c> 的读写。
///
/// 为什么单独一个 store：旧版 Electron 启动器也读写同一个文件（它还会写
/// <c>createdAt</c> / <c>lastPlayed</c> / <c>source</c> / <c>gameDir</c> 这些新版不认识的键），
/// 所以这里只做「读出整棵树 → 只改自己的几个键 → 原子写回」，未知键一律原样保留。
///
/// 坏文件（半截 JSON、被别的程序写坏）不会静默吞掉：先备份成
/// <c>instance.json.bak-&lt;时间&gt;</c>，再按实例目录重建一份最小配置。
/// </summary>
public static class InstanceStore
{
    public const int MinMemoryMb = 1024;
    public const int MaxMemoryMb = 32768;

    /// <summary>instance.json 的完整路径。</summary>
    public static string FileFor(InstanceInfo instance) => Path.Combine(instance.Dir, "CMC", "instance.json");

    /// <summary>读取实例设置（不存在的键回退到 instance 扫描值 / 全局设置）。</summary>
    public static InstanceView Read(
        InstanceInfo instance,
        CmcSettings settings,
        string globalWindowMode,
        Action<string>? log = null)
    {
        var root = LoadRoot(instance, log);
        return BuildView(instance, settings, globalWindowMode, root);
    }

    /// <summary>
    /// 只更新指定键后原子写回。返回 false 表示写盘失败（已写日志），调用方不要假装成功。
    /// </summary>
    public static bool Update(InstanceInfo instance, Action<JsonObject> mutate, Action<string>? log = null)
    {
        var file = FileFor(instance);
        var original = string.Empty;
        if (File.Exists(file))
        {
            try { original = File.ReadAllText(file); }
            catch (Exception ex)
            {
                log?.Invoke("读取 instance.json 失败：" + ex.Message);
                return false;
            }
        }

        var root = LoadRoot(instance, log);
        try
        {
            mutate(root);
        }
        catch (Exception ex)
        {
            log?.Invoke("构造 instance.json 变更失败：" + ex.Message);
            return false;
        }

        try
        {
            WriteAtomic(file, Serialize(root, original));
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("写入 instance.json 失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 只写 <c>source</c> 键（安装整合包时记来源用）。其余键、未知键、换行风格全部原样保留。
    /// </summary>
    public static bool WriteSource(
        InstanceInfo instance,
        string type,
        string platform,
        string? projectId = null,
        string? versionId = null,
        string? versionNumber = null,
        Action<string>? log = null)
    {
        var payload = new JsonObject
        {
            ["type"] = type,
            ["platform"] = platform
        };
        if (!string.IsNullOrWhiteSpace(projectId)) payload["projectId"] = projectId.Trim();
        if (!string.IsNullOrWhiteSpace(versionId)) payload["versionId"] = versionId.Trim();
        if (!string.IsNullOrWhiteSpace(versionNumber)) payload["versionNumber"] = versionNumber.Trim();

        // installedAt 只对「从整合包平台安装」写，本地导入沿用旧版语义不带时间
        if (string.Equals(type, "modpack", StringComparison.OrdinalIgnoreCase))
        {
            payload["installedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz");
        }

        var written = Update(instance, root => root["source"] = payload, log);
        if (written)
        {
            var detail = string.Join(" · ", new[] { type, platform, projectId, versionNumber ?? versionId }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            log?.Invoke($"已记录整合包来源：{detail}");
        }
        return written;
    }

    // ---------- 读 ----------
    private static InstanceView BuildView(
        InstanceInfo instance, CmcSettings settings, string globalWindowMode, JsonObject root)
    {
        var window = root["window"] as JsonObject;
        var globalMode = string.IsNullOrWhiteSpace(globalWindowMode) ? "default" : globalWindowMode;

        var autoJoin = false;
        var legacyServer = string.Empty;
        if (root["autoJoinServer"] is JsonValue joinValue)
        {
            if (joinValue.TryGetValue<bool>(out var flag)) autoJoin = flag;
            else if (joinValue.TryGetValue<string>(out var server) && !string.IsNullOrWhiteSpace(server))
            {
                autoJoin = true;
                legacyServer = server;
            }
        }

        return new InstanceView
        {
            Name = Text(root, "name") is { Length: > 0 } name ? name : instance.Name,
            Description = Text(root, "description"),
            MemoryMb = IntOrNull(root, "memoryMB"),
            JavaPath = Text(root, "javaPath"),
            JvmArgs = ArgsText(root, "jvmArgs"),
            GameArgs = ArgsText(root, "gameArgs"),
            PreLaunchCommand = Text(root, "preLaunchCommand"),
            NoModUpdate = Flag(root, "noModUpdate", false),
            AutoJoinServer = autoJoin,
            LegacyAutoJoinServer = legacyServer,
            Isolation = Flag(root, "isolation", instance.Isolated),
            WindowFollowsGlobal = window is null,
            WindowMode = window is null
                ? globalMode
                : Text(window, "mode") is { Length: > 0 } mode ? mode : globalMode,
            WindowWidth = window is null ? settings.WindowWidth : IntOrNull(window, "width") ?? settings.WindowWidth,
            WindowHeight = window is null ? settings.WindowHeight : IntOrNull(window, "height") ?? settings.WindowHeight,
            HasFile = File.Exists(FileFor(instance)),
            Source = InstanceSource.Parse(root["source"] as JsonObject)
        };
    }

    private static JsonObject LoadRoot(InstanceInfo instance, Action<string>? log)
    {
        var file = FileFor(instance);
        if (!File.Exists(file)) return Rebuild(instance);

        try
        {
            var text = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("文件为空");
            var parsed = JsonNode.Parse(text);
            if (parsed is not JsonObject root) throw new InvalidDataException("根节点不是 JSON 对象");
            return root;
        }
        catch (Exception ex)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = file + ".bak-" + stamp;
            try
            {
                File.Copy(file, backup, overwrite: true);
                log?.Invoke($"instance.json 无法解析（{ex.Message}），已备份为 {Path.GetFileName(backup)}，将按实例目录重建");
            }
            catch (Exception copyError)
            {
                log?.Invoke($"instance.json 无法解析（{ex.Message}），备份也失败（{copyError.Message}），将按实例目录重建");
            }

            return Rebuild(instance);
        }
    }

    /// <summary>坏文件重建：只写回从目录能确定的最小信息（对齐旧版 ensureInstance）。</summary>
    private static JsonObject Rebuild(InstanceInfo instance)
    {
        var root = new JsonObject
        {
            ["id"] = instance.Id,
            ["name"] = instance.Name,
            ["mcVersion"] = instance.McVersion
        };
        if (!string.IsNullOrWhiteSpace(instance.Loader))
        {
            root["loader"] = new JsonObject
            {
                ["type"] = instance.Loader,
                ["version"] = instance.LoaderVersion
            };
        }
        root["isolation"] = instance.Isolated;
        return root;
    }

    // ---------- 写 ----------

    private static string Serialize(JsonObject root, string original)
    {
        // 跟随原文件的缩进风格：缩进文件写成缩进，紧凑文件写成紧凑，
        // 这样 git diff / 人肉 diff 里只会出现真正改动的键。
        var indented = original.Contains('\n');
        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        // System.Text.Json 在 Windows 上缩进时用 CRLF，而 CMC 写出来的是 LF；
        // 统一改回原文件的换行风格，否则 diff 会变成整篇重写。
        var crlf = original.Contains("\r\n", StringComparison.Ordinal);
        json = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (crlf) json = json.Replace("\n", "\r\n", StringComparison.Ordinal);
        if (original.Length == 0 || original.EndsWith("\n", StringComparison.Ordinal)) json += crlf ? "\r\n" : "\n";
        return json;
    }

    private static void WriteAtomic(string file, string text)
    {
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = file + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            if (File.Exists(file)) File.Replace(tmp, file, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else File.Move(tmp, file);
        }
        catch (Exception)
        {
            // File.Replace 在某些文件系统上会挑刺，退化成「覆盖式移动」也不会留下半截文件
            File.Move(tmp, file, overwrite: true);
        }
    }

    // ---------- 小工具（与 CmcSettings 的内部实现保持一致的宽松解析）----------

    private static string Text(JsonObject? root, string key)
        => root?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    /// <summary>供 <see cref="InstanceSource"/> 解析用（同一个宽松字符串读取）。</summary>
    internal static string ReadString(JsonObject? root, string key) => Text(root, key);

    private static int? IntOrNull(JsonObject? root, string key)
    {
        if (root?[key] is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<double>(out var real)) return (int)Math.Round(real);
        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static int Int(JsonObject? root, string key) => IntOrNull(root, key) ?? 0;

    private static bool Flag(JsonObject? root, string key, bool fallback)
    {
        if (root?[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<bool>(out var flag)) return flag;
        if (value.TryGetValue<int>(out var number)) return number != 0;
        if (value.TryGetValue<string>(out var text))
            return text.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes";
        return fallback;
    }

    /// <summary>参数节点可能是数组，也可能是整串（旧版两种写法都有），统一成「空格连接」。</summary>
    private static string ArgsText(JsonObject? root, string key)
    {
        if (root?[key] is JsonArray array)
        {
            var parts = new List<string>();
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var text) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text.Trim());
                }
            }
            return string.Join(" ", parts);
        }

        return Text(root, key);
    }
}
