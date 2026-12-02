using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Install;

/// <summary>安装管线用到的小工具（目录、原子写 JSON、名字清洗、目录大小）。</summary>
internal static class Fs
{
    public static void EnsureDir(string path)
    {
        if (!string.IsNullOrEmpty(path)) Directory.CreateDirectory(path);
    }

    /// <summary>先写临时文件再替换，避免半截 JSON 被启动链读到。</summary>
    public static void WriteJson(string path, JsonNode node)
    {
        var dir = Path.GetDirectoryName(path);
        EnsureDir(dir ?? string.Empty);

        var json = node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        var temp = path + ".tmp-" + Environment.ProcessId;
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        if (File.Exists(path))
        {
            try
            {
                File.Replace(temp, path, destinationBackupFileName: null);
                return;
            }
            catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                // 落到覆盖移动
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    public static JsonNode? TryReadJson(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把版本名里的非法字符换成下划线（旧版 sanitizeVersionName 语义）。</summary>
    public static string SanitizeName(string raw)
    {
        var name = (raw ?? string.Empty).Trim();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || char.IsControl(ch) ? '_' : ch);
        }
        var cleaned = builder.ToString().TrimEnd('.', ' ');
        if (cleaned.Length == 0) cleaned = "version";
        return cleaned.Length > 64 ? cleaned.Substring(0, 64) : cleaned;
    }

    /// <summary>同名版本目录已存在时自动加 “ (2)”“ (3)”。</summary>
    public static string UniqueVersionId(CmcPaths paths, string desired)
    {
        var candidate = SanitizeName(desired);
        var index = 2;
        while (Directory.Exists(Path.Combine(paths.VersionsDir, candidate)))
        {
            candidate = $"{SanitizeName(desired)} ({index++})";
            if (index > 99) break;
        }
        return candidate;
    }

    /// <summary>目录总大小（递归，忽略异常）。</summary>
    public static long DirectorySize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { /* 单个文件读不到不影响整体 */ }
            }
        }
        catch
        {
            // 目录枚举失败就返回已统计的部分
        }
        return total;
    }

    /// <summary>目录里是否有用户数据（除了我们要生成的版本 json / jar / CMC/instance.json）。</summary>
    public static bool HasUserData(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        var ignored = new[] { "CMC", "natives" };
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            var name = Path.GetFileName(entry);
            if (File.Exists(entry) && (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                                       || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (Directory.Exists(entry) && Array.Exists(ignored, i => name.Equals(i, StringComparison.OrdinalIgnoreCase)))
            {
                if (name.Equals("natives", StringComparison.OrdinalIgnoreCase)) continue;
                // CMC 目录：只有 instance.json 也算干净
                var files = Directory.GetFiles(entry);
                if (files.Length == 1 && Path.GetFileName(files[0]).Equals("instance.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            return true;
        }
        return false;
    }
}
