using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace CmcAvalonia.Core.Modpack;

/// <summary>拖入窗口的文件被判定成哪一类。</summary>
public enum DropKind
{
    /// <summary>不认识：只提示，不动磁盘。</summary>
    Unsupported,

    /// <summary>Modrinth 整合包（modrinth.index.json）。</summary>
    Mrpack,

    /// <summary>CurseForge 整合包（zip 根目录 manifest.json）。</summary>
    CurseForge,

    /// <summary>直接打包 .minecraft 的普通整合包 zip（mods/、config/、options.txt 等）。</summary>
    PlainZipPack,

    /// <summary>懒人包文件夹（整合包目录）。</summary>
    Folder,

    /// <summary>单个模组 .jar。</summary>
    ModJar,

    /// <summary>普通 zip，当作模组压缩包复制进实例的 mods/。</summary>
    ModZip,
}

/// <summary>
/// 拖放的格式探测结果。<see cref="DropProbe.TryProbe(string)"/> 是纯函数式的：
/// 只读文件头 / 目录结构，不写磁盘、不抛异常，判定不出来就给 <see cref="DropKind.Unsupported"/> + 原因。
/// </summary>
public sealed class DropProbeResult
{
    public DropKind Kind { get; init; } = DropKind.Unsupported;

    /// <summary>拖入的原始路径。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>文件名（目录则是目录名）。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>包里声明的整合包名（用来预填实例名）；普通文件为空。</summary>
    public string PackName { get; init; } = string.Empty;

    public string McVersion { get; init; } = string.Empty;

    /// <summary>fabric / quilt / forge / neoforge；空 = 原版。</summary>
    public string LoaderType { get; init; } = string.Empty;

    public string LoaderVersion { get; init; } = string.Empty;

    /// <summary>压缩包里的条目数（zip / jar），目录为 0。</summary>
    public int EntryCount { get; init; }

    /// <summary>zip 里 .jar 的数量，用来提示「这个 zip 里没有可加载的 Mod」。</summary>
    public int JarCount { get; init; }

    /// <summary>给人看的一句话（判定成功是补充说明，失败是原因）。</summary>
    public string Message { get; init; } = string.Empty;

    public bool IsPack => Kind is DropKind.Mrpack or DropKind.CurseForge or DropKind.PlainZipPack or DropKind.Folder;

    public bool IsMod => Kind is DropKind.ModJar or DropKind.ModZip;

    /// <summary>格式名，界面和日志共用。</summary>
    public string KindLabel => Kind switch
    {
        DropKind.Mrpack => "Modrinth 整合包 .mrpack",
        DropKind.CurseForge => "CurseForge 整合包 zip",
        DropKind.PlainZipPack => "整合包 zip（.minecraft 结构）",
        DropKind.Folder => "整合包文件夹",
        DropKind.ModJar => "模组 jar",
        DropKind.ModZip => "模组压缩包 zip",
        _ => "不支持的文件",
    };

    /// <summary>加载器展示名。</summary>
    public string LoaderLabel => LoaderType.Length == 0
        ? "原版"
        : LoaderVersion.Length == 0
            ? LoaderType
            : $"{LoaderType} {LoaderVersion}";
}

/// <summary>
/// 拖放格式探测：按「文件后缀 → 压缩包内容」两层判断，先后顺序固定为
/// .mrpack 索引 → CurseForge manifest.json → .minecraft 结构的普通 zip → 模组 jar / 模组 zip。
/// 所有异常都收敛成一句人话，绝不向 UI 抛。
/// </summary>
public static class DropProbe
{
    /// <summary>一次拖放最多接受几个文件（防止误拖整个目录）。</summary>
    public const int MaxFiles = 20;

    /// <summary>
    /// 探测一个路径。不会抛异常；不认识时 <see cref="DropProbeResult.Kind"/> = Unsupported，
    /// <see cref="DropProbeResult.Message"/> 是「为什么不认识」。
    /// </summary>
    public static DropProbeResult TryProbe(string? path)
    {
        var raw = (path ?? string.Empty).Trim().Trim('"');
        if (raw.Length == 0)
        {
            return Unsupported(string.Empty, "没有拿到文件路径。");
        }

        try
        {
            if (Directory.Exists(raw))
            {
                return ProbeDirectory(raw);
            }

            if (!File.Exists(raw))
            {
                return Unsupported(raw, "文件不存在（可能已经被移走或删除）。");
            }

            var fileName = Path.GetFileName(raw);
            var extension = Path.GetExtension(raw).ToLowerInvariant();

            // 1. .mrpack：唯一的判据是压缩包里有 modrinth.index.json
            if (extension == ".mrpack")
            {
                if (!MrpackReader.LooksLike(raw))
                {
                    return Unsupported(raw, "这个 .mrpack 里没有 modrinth.index.json，不是有效的 Modrinth 整合包。");
                }

                return ProbeMrpack(raw, fileName);
            }

            // 2. zip：先看 CurseForge manifest.json，再看是不是 .minecraft 结构，最后才当模组包
            if (extension == ".zip")
            {
                if (MrpackReader.LooksLike(raw))
                {
                    return ProbeMrpack(raw, fileName);
                }

                if (CurseManifest.LooksLike(raw))
                {
                    return ProbeCurseForge(raw, fileName);
                }

                return ProbePlainZip(raw, fileName);
            }

            // 3. 单个模组 jar
            if (extension == ".jar")
            {
                return ProbeJar(raw, fileName);
            }

            return Unsupported(raw, $"不支持的文件类型：{extension}。支持 .mrpack、整合包 zip、模组 jar。");
        }
        catch (Exception error)
        {
            return Unsupported(raw, "读取失败：" + error.Message);
        }
    }

    /// <summary>批量探测（过滤掉不存在的项，单个失败不影响其它）。</summary>
    public static List<DropProbeResult> TryProbeAll(IEnumerable<string>? paths)
    {
        var list = new List<DropProbeResult>();
        if (paths is null) return list;
        foreach (var path in paths)
        {
            if (list.Count >= MaxFiles) break;
            if (string.IsNullOrWhiteSpace(path)) continue;
            list.Add(TryProbe(path));
        }

        return list;
    }

    private static DropProbeResult ProbeMrpack(string path, string fileName)
    {
        var index = MrpackReader.Read(path);
        return new DropProbeResult
        {
            Kind = DropKind.Mrpack,
            Path = path,
            FileName = fileName,
            PackName = index.Name,
            McVersion = index.McVersion,
            LoaderType = NormalizeLoader(index.LoaderType),
            LoaderVersion = index.LoaderVersion,
            EntryCount = CountEntries(path),
            Message = index.McVersion.Length == 0
                ? "包内没有声明 dependencies.minecraft，导入会失败。"
                : $"{index.Files.Count} 个 Mod 条目" + (index.HasOverrides ? " + overrides/" : string.Empty),
        };
    }

    private static DropProbeResult ProbeCurseForge(string path, string fileName)
    {
        var manifest = CurseManifest.Read(path);
        return new DropProbeResult
        {
            Kind = DropKind.CurseForge,
            Path = path,
            FileName = fileName,
            PackName = manifest.Name,
            McVersion = manifest.McVersion,
            LoaderType = NormalizeLoader(manifest.LoaderType),
            LoaderVersion = manifest.LoaderVersion,
            EntryCount = CountEntries(path),
            Message = manifest.McVersion.Length == 0
                ? "manifest.json 里没有 minecraft.version，导入会失败。"
                : $"{manifest.Files.Count} 个 Mod 条目" + (manifest.HasOverrides ? " + overrides/" : string.Empty),
        };
    }

    private static DropProbeResult ProbePlainZip(string path, string fileName)
    {
        using var archive = ZipFile.OpenRead(path);
        var root = PlainZipReader.DetectRoot(archive);
        var fileCount = archive.Entries.Count(item => !string.IsNullOrEmpty(item.Name));
        var jarCount = archive.Entries.Count(item =>
            item.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));

        if (root is not null)
        {
            return new DropProbeResult
            {
                Kind = DropKind.PlainZipPack,
                Path = path,
                FileName = fileName,
                McVersion = string.Empty,
                EntryCount = fileCount,
                JarCount = jarCount,
                Message = $"解压出 {fileCount} 个文件，但包里没有声明 MC 版本 / 加载器，导入时要手动选。",
            };
        }

        return new DropProbeResult
        {
            Kind = DropKind.ModZip,
            Path = path,
            FileName = fileName,
            EntryCount = fileCount,
            JarCount = jarCount,
            Message = jarCount == 0
                ? "这个 zip 里没有 .jar，放进 mods/ 不会被游戏加载。"
                : $"zip 里有 {jarCount} 个 .jar。",
        };
    }

    private static DropProbeResult ProbeJar(string path, string fileName)
    {
        using var archive = ZipFile.OpenRead(path);
        var fileCount = archive.Entries.Count(item => !string.IsNullOrEmpty(item.Name));
        return new DropProbeResult
        {
            Kind = DropKind.ModJar,
            Path = path,
            FileName = fileName,
            EntryCount = fileCount,
        };
    }

    private static DropProbeResult ProbeDirectory(string path)
    {
        var format = ModpackImporter.Detect(path);
        if (format != ModpackFormat.Folder)
        {
            return Unsupported(path, "这个文件夹不像整合包（需要有 mods/、config/、options.txt 等）。");
        }

        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new DropProbeResult
        {
            Kind = DropKind.Folder,
            Path = path,
            FileName = name,
            PackName = name,
            Message = "文件夹会被当作懒人包导入。",
        };
    }

    private static int CountEntries(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.Entries.Count(item => !string.IsNullOrEmpty(item.Name));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string NormalizeLoader(string? loader)
    {
        var value = (loader ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "fabric" => "Fabric",
            "quilt" => "Quilt",
            "forge" => "Forge",
            "neoforge" => "NeoForge",
            _ => string.Empty,
        };
    }

    private static DropProbeResult Unsupported(string path, string message) => new()
    {
        Kind = DropKind.Unsupported,
        Path = path,
        FileName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
        Message = message,
    };
}
