using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Mods;

/// <summary>资源包 / 光影 / 数据包 目录里的一行。</summary>
public sealed class FolderFile
{
    public required string FilePath { get; init; }

    /// <summary>磁盘上的真实文件名（可能是 <c>xxx.zip.disabled</c>）。</summary>
    public required string FileName { get; init; }

    /// <summary>给人看的名字（去掉扩展名与 <c>.disabled</c>）。</summary>
    public required string Name { get; init; }

    public long Size { get; init; }
    public bool Enabled { get; init; }

    public string SizeText => FormatSize(Size);

    public string BadgeText => Enabled ? "已启用" : "已禁用";

    public string ToggleLabel => Enabled ? "禁用" : "启用";

    public string MetaText => $"{SizeText} · {(Enabled ? "启用" : "禁用")}";

    /// <summary>写进 options.txt 的档案名（<c>file/xxx.zip</c> 的后半截）。</summary>
    public string ArchiveName => Unwrap(FileName);

    private static string Unwrap(string fileName) =>
        fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".disabled".Length]
            : fileName;

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        double value = bytes / 1024.0;
        if (value < 1024) return value.ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        value /= 1024.0;
        if (value < 1024) return value.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (value / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }
}

/// <summary>
/// 版本目录里的「单文件夹」内容管理：<c>resourcepacks/</c>、<c>shaderpacks/</c>、<c>datapacks/</c>。
///
/// 启停方式与旧版 Electron 启动器一致：改文件名（<c>xxx.zip</c> ↔ <c>xxx.zip.disabled</c>），
/// 这也是 Minecraft 自己认的规则，不需要额外配置。
/// </summary>
public static class VersionFolderStore
{
    private static readonly Regex ZipPattern = new(@"\.zip(\.disabled)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>资源包 / 光影 / 数据包 三选一；名字就是磁盘上的目录名。</summary>
    public static bool IsPackFolder(string folder) =>
        folder is "resourcepacks" or "shaderpacks" or "datapacks";

    /// <summary>目录不存在时返回空列表（第一次装包前目录本来就可能没有）。</summary>
    public static IReadOnlyList<FolderFile> Scan(string gameDir, string folder) =>
        ScanDir(Path.Combine(gameDir, folder));

    /// <summary>
    /// 直接扫一个绝对目录。存档级数据包（<c>saves/&lt;存档&gt;/datapacks/</c>）不在
    /// gameDir 下一层，所以单独留这个入口，逻辑与实例级完全一致。
    /// </summary>
    public static IReadOnlyList<FolderFile> ScanDir(string dir)
    {
        if (!Directory.Exists(dir)) return Array.Empty<FolderFile>();

        var files = new List<FolderFile>();
        IEnumerable<string> names;
        try
        {
            names = Directory.EnumerateFiles(dir, "*.zip*");
        }
        catch (Exception)
        {
            return Array.Empty<FolderFile>();
        }

        foreach (var path in names)
        {
            var fileName = Path.GetFileName(path);
            if (!ZipPattern.IsMatch(fileName)) continue;
            long size;
            try { size = new FileInfo(path).Length; }
            catch (Exception) { continue; }

            files.Add(new FolderFile
            {
                FilePath = path,
                FileName = fileName,
                Name = UnwrapName(fileName),
                Size = size,
                Enabled = !fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            });
        }

        // 与游戏加载顺序无关，只是让人先看到「已启用」的
        return files
            .OrderByDescending(file => file.Enabled)
            .ThenBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string UnwrapName(string fileName)
    {
        var name = Unwrap(fileName);
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static string Unwrap(string fileName) =>
        fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".disabled".Length]
            : fileName;

    /// <summary>启用 / 禁用（改名）。目标名已存在时抛异常，由 UI 提示，不覆盖别人的文件。</summary>
    public static FolderFile SetEnabled(FolderFile file, bool enabled)
    {
        var dir = Path.GetDirectoryName(file.FilePath)!;
        var baseName = Unwrap(file.FileName);
        var nextName = enabled ? baseName : baseName + ".disabled";

        if (string.Equals(nextName, file.FileName, StringComparison.Ordinal)) return file;

        var nextPath = Path.Combine(dir, nextName);
        if (File.Exists(nextPath)) throw new IOException($"目标文件已存在：{nextName}");

        File.Move(file.FilePath, nextPath);
        return new FolderFile
        {
            FilePath = nextPath,
            FileName = nextName,
            Name = UnwrapName(nextName),
            Size = file.Size,
            Enabled = enabled
        };
    }

    public static void Delete(FolderFile file)
    {
        if (File.Exists(file.FilePath)) File.Delete(file.FilePath);
    }

    /// <summary>从文件导入：同名文件不覆盖，直接报错。</summary>
    public static string Import(string gameDir, string folder, string sourceFile) =>
        ImportToDir(Path.Combine(gameDir, folder), sourceFile);

    /// <summary>导入到指定的绝对目录（存档级数据包用）。</summary>
    public static string ImportToDir(string dir, string sourceFile)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, Path.GetFileName(sourceFile));
        if (File.Exists(target)) throw new IOException($"同名文件已存在：{Path.GetFileName(sourceFile)}");
        File.Copy(sourceFile, target);
        return target;
    }

    // ===================== 存档级数据包 =====================

    /// <summary>存档根目录：<c>&lt;游戏目录&gt;/saves</c>。</summary>
    public static string SavesDir(string gameDir) => Path.Combine(gameDir, "saves");

    /// <summary>某个存档自己的数据包目录：<c>&lt;游戏目录&gt;/saves/&lt;存档&gt;/datapacks</c>。</summary>
    public static string SaveDatapacksDir(string gameDir, string saveName) =>
        Path.Combine(SavesDir(gameDir), saveName, "datapacks");

    /// <summary>
    /// 列出可用的存档名。判定标准与游戏一致：目录里有 <c>level.dat</c> 才算存档
    /// （<c>saves/</c> 下常见 <c>xxx_old</c>、备份目录等，不能一律当存档）。
    /// 只返回目录名，不带路径。
    /// </summary>
    public static IReadOnlyList<string> ScanSaves(string gameDir)
    {
        var dir = SavesDir(gameDir);
        if (!Directory.Exists(dir)) return Array.Empty<string>();

        var names = new List<string>();
        try
        {
            foreach (var saveDir in Directory.EnumerateDirectories(dir))
            {
                if (!File.Exists(Path.Combine(saveDir, "level.dat"))) continue;
                names.Add(Path.GetFileName(saveDir));
            }
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }

        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        return names;
    }
}
