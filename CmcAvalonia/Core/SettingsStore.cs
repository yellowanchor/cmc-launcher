using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CmcAvalonia.Core;

/// <summary>
/// 设置页的读写层：直接操作 <c>CMC/settings.json</c>（与 Electron 旧版共用同一份文件）。
///
/// 设计要点：
/// 1. 读：整棵树用 <see cref="JsonNode"/> 解析，取值全部带默认值与范围兜底，坏值不抛异常；
/// 2. 写：先深拷贝磁盘上的原始树，只改调用方点名的键，其余未知键（旧版还有一堆）原样保留；
/// 3. 落盘：写临时文件后用 <see cref="File.Replace(string,string,string?)"/> / Move 覆盖，
///    中途失败不会把用户真实的 settings.json 写坏；
/// 4. 如果文件本身解析不了，<see cref="LoadError"/> 非空且 <see cref="CanSave"/> 为 false，
///    页面据此禁用保存——宁可这次改不了，也不能把用户的旧配置覆盖掉。
/// </summary>
public sealed class SettingsStore
{
    private JsonObject _root;

    private SettingsStore(string filePath, JsonObject root, string? loadError)
    {
        FilePath = filePath;
        _root = root;
        LoadError = loadError;
    }

    /// <summary>settings.json 的绝对路径。</summary>
    public string FilePath { get; }

    /// <summary>读取失败的原因；null 表示可以正常读写。</summary>
    public string? LoadError { get; }

    /// <summary>配置文件解析失败时为 false，此时禁止保存，避免覆盖原文件。</summary>
    public bool CanSave => LoadError is null;

    /// <summary>打开数据目录下的 settings.json；文件不存在时按空配置处理（首次启动会新建）。</summary>
    public static SettingsStore Open(CmcPaths paths)
    {
        var file = Path.Combine(paths.DataDir, "settings.json");
        if (!File.Exists(file)) return new SettingsStore(file, new JsonObject(), null);

        try
        {
            var text = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(text)) return new SettingsStore(file, new JsonObject(), null);

            if (JsonNode.Parse(text) is not JsonObject root)
            {
                return new SettingsStore(file, new JsonObject(), "settings.json 的顶层不是 JSON 对象");
            }

            return new SettingsStore(file, root, null);
        }
        catch (Exception error)
        {
            return new SettingsStore(file, new JsonObject(), "无法解析 settings.json：" + error.Message);
        }
    }

    // ---------- 读取（带兜底） ----------

    /// <summary>读整数并夹到 [min, max]；缺失或类型不对时返回 fallback。</summary>
    public int Int(string key, int fallback, int min, int max) =>
        Clamp(ReadInt(_root, key, fallback), min, max);

    /// <summary>读小数并夹到 [min, max]；缺失或类型不对时返回 fallback。</summary>
    public double Number(string key, double fallback, double min, double max)
    {
        var value = ReadDouble(_root, key, fallback);
        if (double.IsNaN(value) || double.IsInfinity(value)) value = fallback;
        return Math.Min(max, Math.Max(min, value));
    }

    /// <summary>读字符串；非字符串一律当空串。</summary>
    public string Text(string key, string fallback = "") =>
        ReadString(_root, key) is { Length: > 0 } text ? text : fallback;

    /// <summary>读布尔；只有明确的 true/false 才算数。</summary>
    public bool Flag(string key, bool fallback) => ReadBool(_root, key, fallback);

    /// <summary>取一个子对象（如 download / network / interface / community）用于按节读取。</summary>
    public JsonObject? Section(string name) => _root[name] as JsonObject;

    /// <summary>按节读整数（子对象不存在时返回 fallback）。</summary>
    public int SectionInt(string section, string key, int fallback, int min, int max) =>
        Clamp(ReadInt(Section(section), key, fallback), min, max);

    /// <summary>按节读字符串。</summary>
    public string SectionText(string section, string key, string fallback = "") =>
        ReadString(Section(section), key) is { Length: > 0 } text ? text : fallback;

    /// <summary>按节读布尔。</summary>
    public bool SectionFlag(string section, string key, bool fallback) =>
        ReadBool(Section(section), key, fallback);

    /// <summary>按节读小数。</summary>
    public double SectionNumber(string section, string key, double fallback, double min, double max)
    {
        var value = ReadDouble(Section(section), key, fallback);
        if (double.IsNaN(value) || double.IsInfinity(value)) value = fallback;
        return Math.Min(max, Math.Max(min, value));
    }

    // ---------- 写入 ----------

    /// <summary>
    /// 在磁盘原始树的深拷贝上执行 <paramref name="apply"/>（只改自己负责的键），
    /// 然后原子地写回 settings.json。成功后内部快照同步更新，连续保存不会互相覆盖。
    /// </summary>
    public void Save(Action<JsonObject> apply)
    {
        if (!CanSave)
        {
            throw new InvalidOperationException(LoadError ?? "settings.json 不可写");
        }

        var clone = _root.DeepClone() as JsonObject ?? new JsonObject();
        apply(clone);
        // UnsafeRelaxedJsonEscaping：不把 + / 中文 转义成 \uXXXX，
        // 这样写回的文件与 Electron 旧版逐字符一致，diff 里只看到真正改动的键
        var json = clone.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        // Utf8JsonWriter 在 Windows 上用 CRLF 缩进，旧版 Electron 写的是 LF；
        // 统一成 LF，这样一次保存后的 diff 只会出现真正改动的行，不污染整个文件
        json = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        WriteAtomic(json);
        _root = clone;
    }

    /// <summary>取（必要时创建）一个子对象，用于按节写回，保留节内其它未知键。</summary>
    public static JsonObject Child(JsonObject root, string name)
    {
        if (root[name] is JsonObject existing) return existing;
        var created = new JsonObject();
        root[name] = created;
        return created;
    }

    /// <summary>把 JSON 文本先写临时文件再替换目标文件，避免半截写入。</summary>
    private void WriteAtomic(string json)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = FilePath + ".tmp-" + Environment.ProcessId + "-" + DateTime.Now.Ticks;
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (File.Exists(FilePath))
            {
                try
                {
                    // 同一目录内替换是原子的；不支持 Replace 的文件系统再退回 Move。
                    File.Replace(temp, FilePath, destinationBackupFileName: null);
                    return;
                }
                catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
                {
                    // 继续走覆盖移动
                }
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 临时文件删不掉不影响本次保存结果
            }
        }
    }

    // ---------- Java 扫描 ----------

    /// <summary>
    /// 扫常见安装位置里的 java.exe，供设置页「扫描」按钮列出。
    /// 只返回真实存在的文件，去重且保持顺序；任何目录没权限都只是跳过，不抛异常。
    /// </summary>
    public static List<JavaCandidate> ScanJava(CmcPaths paths, string current)
    {
        var results = new List<JavaCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try
            {
                full = Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch
            {
                return;
            }

            try
            {
                if (!File.Exists(full)) return;
            }
            catch
            {
                return;
            }

            if (!seen.Add(full)) return;
            results.Add(new JavaCandidate(full, source));
        }

        foreach (var item in JavaHomes(paths, current))
        {
            Add(item.Path, item.Source);
        }

        return results;
    }

    private static IEnumerable<(string Path, string Source)> JavaHomes(CmcPaths paths, string current)
    {
        // 1) 当前设置里的路径优先列出，方便用户确认「我现在用的是这个」
        if (!string.IsNullOrWhiteSpace(current))
        {
            yield return (ExpandJavaPath(current), "当前设置");
        }

        // 2) 环境变量 JAVA_HOME
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            yield return (Path.Combine(javaHome, "bin", "java.exe"), "JAVA_HOME");
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        foreach (var home in EnumerateJavaHomes(programFiles, "Java", "Program Files\\Java"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "Program Files\\Java");
        }

        foreach (var home in EnumerateJavaHomes(programFiles, "Eclipse Adoptium", "Eclipse Adoptium"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "Eclipse Adoptium");
        }

        foreach (var home in EnumerateJavaHomes(programFiles, "Eclipse Foundation", "Eclipse Foundation"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "Eclipse Foundation");
        }

        foreach (var home in EnumerateJavaHomes(programFiles, "Microsoft", "Program Files\\Microsoft"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "Microsoft OpenJDK");
        }

        foreach (var home in EnumerateJavaHomes(programFilesX86, "Java", "Program Files (x86)\\Java"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "Program Files (x86)\\Java");
        }

        foreach (var home in EnumerateJavaHomes(Path.Combine(localAppData, "Programs", "Eclipse Adoptium"), "Eclipse Adoptium", "用户目录\\Eclipse Adoptium"))
        {
            yield return (Path.Combine(home, "bin", "java.exe"), "用户目录\\Eclipse Adoptium");
        }

        // 3) 两个可能的 .minecraft\runtime（旧版在 %APPDATA%，便携版在数据根）
        foreach (var gameDir in new[] { Path.Combine(appData, ".minecraft"), paths.GameDir })
        {
            foreach (var home in EnumerateRuntimeHomes(gameDir))
            {
                yield return (Path.Combine(home, "bin", "java.exe"), ".minecraft\\runtime");
            }
        }
    }

    /// <summary>枚举 <paramref name="parent"/> 下的 JDK 目录（如 Java\jdk-17、Eclipse Adoptium\jdk-17.0.9.9-hotspot）。</summary>
    private static IEnumerable<string> EnumerateJavaHomes(string parent, string child, string source)
    {
        var root = Path.Combine(parent, child);
        foreach (var dir in SafeDirectories(root))
        {
            yield return dir;
        }

        // Microsoft 的目录名就是 jdk-17.0.9.5，没有中间那层；上面已经覆盖
        _ = source;
    }

    /// <summary>runtime 下有两层结构：runtime\&lt;组件&gt;\&lt;平台&gt;\bin\java.exe，两种层级都试。</summary>
    private static IEnumerable<string> EnumerateRuntimeHomes(string gameDir)
    {
        var runtime = Path.Combine(gameDir, "runtime");
        foreach (var first in SafeDirectories(runtime))
        {
            if (File.Exists(Path.Combine(first, "bin", "java.exe"))) yield return first;
            foreach (var second in SafeDirectories(first))
            {
                if (File.Exists(Path.Combine(second, "bin", "java.exe"))) yield return second;
            }
        }
    }

    /// <summary>安全地列子目录：无权限 / 不存在都返回空集合，不抛异常。</summary>
    private static IEnumerable<string> SafeDirectories(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Array.Empty<string>();
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>用户可能填的是 JDK 目录而不是 java.exe，这里统一展开成可执行文件路径。</summary>
    public static string ExpandJavaPath(string raw)
    {
        var value = (raw ?? string.Empty).Trim().Trim('"');
        if (value.Length == 0) return string.Empty;
        try
        {
            if (Directory.Exists(value))
            {
                var exe = Path.Combine(value, "bin", "java.exe");
                return exe;
            }
        }
        catch
        {
            return value;
        }
        return value;
    }

    // ---------- 基础取值helper ----------

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));

    private static int ReadInt(JsonObject? node, string key, int fallback)
    {
        if (node?[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<int>(out var parsed)) return parsed;
        if (value.TryGetValue<double>(out var asDouble) && !double.IsNaN(asDouble) && !double.IsInfinity(asDouble))
        {
            return (int)Math.Round(asDouble);
        }
        if (value.TryGetValue<string>(out var text) && int.TryParse(text.Trim(), out var fromText)) return fromText;
        return fallback;
    }

    private static double ReadDouble(JsonObject? node, string key, double fallback)
    {
        if (node?[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<double>(out var parsed)) return parsed;
        if (value.TryGetValue<int>(out var asInt)) return asInt;
        if (value.TryGetValue<string>(out var text) &&
            double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fromText))
        {
            return fromText;
        }
        return fallback;
    }

    private static string? ReadString(JsonObject? node, string key)
    {
        if (node?[key] is not JsonValue value) return null;
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool ReadBool(JsonObject? node, string key, bool fallback)
    {
        if (node?[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<bool>(out var parsed)) return parsed;
        // 旧版本可能存成 0/1
        if (value.TryGetValue<int>(out var asInt)) return asInt != 0;
        if (value.TryGetValue<string>(out var text))
        {
            if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return fallback;
    }
}

/// <summary>扫描到的一个 Java：<paramref name="Path"/> 是 java.exe 全路径，<paramref name="Source"/> 是发现位置。</summary>
public sealed record JavaCandidate(string Path, string Source)
{
    /// <summary>列表里展示的一行文字（绑定用）。</summary>
    public string Display => $"{Path}    · {Source}";
}
