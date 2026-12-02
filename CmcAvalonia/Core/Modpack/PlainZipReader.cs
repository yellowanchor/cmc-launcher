using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Modpack;

/// <summary>
/// 普通 .zip 打包（旧版「直接打包 .minecraft 目录」的整合包）：
/// 根目录或者单层目录里直接有 mods/、config/、options.txt 之类。
/// </summary>
public static class PlainZipReader
{
    /// <summary>判断 zip 是不是「直接铺开的 .minecraft 目录」。</summary>
    public static bool LooksLike(ZipArchive archive) => DetectRoot(archive) is not null;

    /// <summary>
    /// 找包里的 .minecraft 根：整包根目录 = <c>""</c>，单层目录 = <c>"子目录/"</c>；识别不出来返回 null。
    /// </summary>
    public static string? DetectRoot(ZipArchive archive)
    {
        var names = archive.Entries
            .Where(item => !string.IsNullOrEmpty(item.Name))
            .Select(item => item.FullName.Replace('\\', '/').TrimStart('/'))
            .Where(name => name.Length > 0 && !IsJunk(name))
            .ToList();

        if (names.Count == 0) return null;

        if (names.Any(name => IsMarkerAtRoot(name))) return string.Empty;

        // 单层目录：所有文件都在同一个一级目录下，并且那个目录里有 mods/ 或 options.txt
        var tops = names.Select(name => name.Split('/').First()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var top in tops)
        {
            var prefix = top + "/";
            var inside = names.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(name => name[prefix.Length..])
                .ToList();
            if (inside.Count > 0 && inside.Any(IsMarkerAtRoot)) return prefix;
        }

        return null;
    }

    /// <summary>解压整个包（自动剥掉单层目录前缀），返回解出的文件数。</summary>
    public static int Extract(
        string zipPath,
        string targetDir,
        Action<int, int, string>? progress = null,
        CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var prefix = DetectRoot(archive);
        var entries = archive.Entries
            .Where(item => !string.IsNullOrEmpty(item.Name))
            .ToList();

        return ZipExtract.Extract(archive, entries, targetDir, prefix, progress, ct);
    }

    private static readonly string[] Markers =
    {
        "mods", "config", "options.txt", "resourcepacks", "shaderpacks", "datapacks", "saves", "servers.dat",
    };

    private static bool IsMarkerAtRoot(string relativeName)
    {
        var head = relativeName.Split('/').First();
        return Markers.Contains(head, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsJunk(string relativeName) =>
        relativeName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
        relativeName.EndsWith(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
        relativeName.EndsWith("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        relativeName.StartsWith(".git/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>解压小工具：剥前缀 + 防 zip-slip（路径穿越）+ 进度回调。</summary>
internal static class ZipExtract
{
    /// <summary>把一个 zip 里的条目解到 targetDir，返回写出的文件数。</summary>
    public static int Extract(
        ZipArchive archive,
        IReadOnlyList<ZipArchiveEntry> entries,
        string targetDir,
        string? stripPrefix = null,
        Action<int, int, string>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetDir);
        var total = entries.Count;
        var count = 0;

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            var name = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (stripPrefix is { Length: > 0 })
            {
                if (!name.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                name = name[stripPrefix.Length..];
            }

            if (name.Length == 0 || entry.Name.Length == 0) continue;   // 目录
            if (PlainZipReader.IsJunk(name)) continue;

            var dest = SafeCombine(targetDir, name);
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            entry.ExtractToFile(dest, overwrite: true);
            count++;

            if (progress is not null && (count % 20 == 0 || count == total))
            {
                progress(count, total, name);
            }
        }

        progress?.Invoke(count, total, string.Empty);
        return count;
    }

    /// <summary>把相对路径拼到根目录下，并保证结果仍在根目录内（防 zip-slip）。</summary>
    public static string SafeCombine(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar)) rootFull += Path.DirectorySeparatorChar;

        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"压缩包里有非法路径（会写到实例目录之外）：{relative}");
        }

        return full;
    }
}
