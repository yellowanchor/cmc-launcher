using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Content;

/// <summary>一次内容安装的结果。</summary>
public sealed class ContentInstallResult
{
    /// <summary>true = 同一个文件版本之前已经装过，本次跳过。</summary>
    public bool Skipped { get; init; }

    public string FilePath { get; init; } = string.Empty;

    /// <summary>相对实例目录的路径，写日志用（<c>mods/xxx.jar</c>）。</summary>
    public string RelativePath { get; init; } = string.Empty;

    public long Bytes { get; init; }

    public string TargetDir { get; init; } = string.Empty;
}

/// <summary>
/// 把 Modrinth / CurseForge 的文件装进一个实例（Mod / 资源包 / 光影 / 数据包）。
/// 整合包走 <see cref="Modpack.ModpackImporter"/>，这里不处理。
/// </summary>
public sealed class ContentInstaller
{
    private const string JournalFile = "content-installed.json";

    private readonly CmcPaths _paths;
    private readonly SettingsStore _settings;
    private readonly Downloader _downloader;
    private readonly Action<string> _log;

    public ContentInstaller(CmcPaths paths, SettingsStore settings, Downloader downloader, Action<string> log)
    {
        _paths = paths;
        _settings = settings;
        _downloader = downloader;
        _log = log;
    }

    /// <summary>按 <c>community.fileNameFormat</c> 求出目标文件名（不含目录）。</summary>
    public string TargetFileName(ContentKindSpec spec, ContentHit hit, ContentVersion version)
    {
        var original = version.FileName;
        if (string.IsNullOrWhiteSpace(original)) original = version.Name;

        original = SafeFileName(original, spec, version);
        var extension = Path.GetExtension(original);
        if (extension.Length == 0)
        {
            extension = spec.Kind switch
            {
                ContentKind.Mod => ".jar",
                _ => ".zip",
            };
            original += extension;
        }

        var format = NormalizeFormat(_settings.SectionText("community", "fileNameFormat", "original"));
        if (format == "original") return original;

        var name = ContentText.Slug(string.IsNullOrWhiteSpace(hit.Title) ? version.Name : hit.Title);
        var number = ContentText.Slug(version.VersionNumber.Length > 0 ? version.VersionNumber : version.VersionId);
        var loader = ContentText.Slug(LoaderOf(version));

        // 设置页给的是旧版那套写法（【名称】文件名 / [名称] 文件名 / 名称-文件名 / 文件名-名称），
        // 所以这里保留「原文件名主干」，只把项目名按用户选的位置拼上去；
        // 另外还认 name / version / name-version[-loader] 这套更细的写法（配置文件手写时有意义）。
        var originalStem = original[..^extension.Length];
        var stem = format switch
        {
            "bracket-full" => $"【{name}】{originalStem}",
            "bracket" => $"[{name}] {originalStem}",
            "name-first" => $"{name}-{originalStem}",
            "name-last" => $"{originalStem}-{name}",
            "name" => name,
            "version" => number,
            "version-loader" => $"{number}-{loader}",
            "name-version" => $"{name}-{number}",
            "name-version-loader" => $"{name}-{number}-{loader}",
            "name-loader" => $"{name}-{loader}",
            _ => name,
        };

        return stem + extension;
    }

    /// <summary>装一个文件到实例对应的子目录。</summary>
    public async Task<ContentInstallResult> InstallAsync(
        InstanceInfo instance,
        ContentHit hit,
        ContentVersion version,
        Action<InstallProgress>? report = null,
        CancellationToken ct = default)
    {
        var spec = ContentKindSpec.Get(hit.Kind);
        if (spec.Kind == ContentKind.Modpack)
        {
            throw new InvalidOperationException("整合包请走整合包导入（ModpackImporter），不能当成普通文件安装。");
        }

        if (string.IsNullOrWhiteSpace(version.DownloadUrl))
        {
            throw new InvalidOperationException("这个版本没有可用的下载地址（可能被作者关闭了第三方下载）。");
        }

        var targetDir = Path.Combine(instance.GameDir(_paths), spec.TargetDir);
        Directory.CreateDirectory(targetDir);

        var fileName = TargetFileName(spec, hit, version);
        var journal = ContentJournal.Load(JournalPath(instance));
        var key = JournalKey(hit, version);

        if (journal.Has(key))
        {
            var existing = journal.PathOf(key);
            if (!string.IsNullOrEmpty(existing) && File.Exists(Path.Combine(instance.Dir, existing)))
            {
                return new ContentInstallResult
                {
                    Skipped = true,
                    FilePath = Path.Combine(instance.Dir, existing),
                    RelativePath = existing,
                    TargetDir = spec.TargetDir,
                };
            }
        }

        var dest = Path.Combine(targetDir, fileName);
        dest = EnsureUniquePath(dest);

        report?.Invoke(new InstallProgress
        {
            Phase = "下载",
            Done = 0,
            Total = 1,
            BytesTotal = version.FileSize > 0 ? version.FileSize : 0,
            Current = fileName,
        });

        var item = new DownloadItem(
            new[] { version.DownloadUrl },
            dest,
            version.Sha1,
            version.FileSize > 0 ? version.FileSize : null,
            fileName);

        bool downloaded;
        try
        {
            downloaded = await _downloader.DownloadAsync(
                item,
                (read, total) => report?.Invoke(new InstallProgress
                {
                    Phase = "下载",
                    Done = 0,
                    Total = 1,
                    BytesDone = read,
                    BytesTotal = total > 0 ? total : (version.FileSize > 0 ? version.FileSize : 0),
                    Current = fileName,
                }),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消后不留半截临时文件；下次重装从零开始（资源文件通常只有几 MB）
            TryDeletePart(dest);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            TryDeletePart(dest);
            throw new IOException(ContentText.ErrorReason(error), error);
        }

        if (!File.Exists(dest))
        {
            throw new IOException("下载完成后没有找到文件，磁盘可能写入失败。");
        }

        var relative = Path.GetRelativePath(instance.Dir, dest).Replace('\\', '/');
        journal.Add(key, relative, hit.Title, version.VersionNumber, hit.Source);
        journal.Save(JournalPath(instance));

        _log($"[资源] {hit.Title} {version.VersionNumber} → {relative}{(downloaded ? string.Empty : "（本地已存在，跳过下载）")}");

        // 资源包 / 光影不写 options.txt：用户自己在游戏里启停，这里只提示
        switch (spec.Kind)
        {
            case ContentKind.Resourcepack:
                _log("[资源] 资源包已放入 resourcepacks/，不会自动启用——请在游戏「选项 → 资源包」里手动启用。");
                break;
            case ContentKind.Shader:
                _log("[资源] 光影已放入 shaderpacks/，不会自动启用——请在「视频设置 → 光影」里手动选择。");
                break;
            case ContentKind.Datapack:
                _log("[资源] 数据包已放入 datapacks/，需要在存档的「数据包」界面启用。");
                break;
            case ContentKind.Mod:
                _log("[资源] Mod 列表已变化，重新打开实例详情即可看到新 Mod。");
                break;
        }

        return new ContentInstallResult
        {
            Skipped = false,
            FilePath = dest,
            RelativePath = relative,
            Bytes = new FileInfo(dest).Length,
            TargetDir = spec.TargetDir,
        };
    }

    // ---------------------------------------------------------------- 内部

    private string JournalPath(InstanceInfo instance) =>
        Path.Combine(instance.Dir, "CMC", JournalFile);

    private static string JournalKey(ContentHit hit, ContentVersion version) =>
        $"{hit.Source}:{version.ProjectId}:{version.VersionId}";

    private string LoaderOf(ContentVersion version)
    {
        if (version.Loaders.Count > 0) return version.Loaders[0];
        return string.Empty;
    }

    private static string NormalizeFormat(string? raw)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        return text switch
        {
            "bracket-full" => "bracket-full",
            "bracket" => "bracket",
            "name-first" => "name-first",
            "name-last" => "name-last",
            "name" => "name",
            "version" => "version",
            "version-loader" => "version-loader",
            "name-version" => "name-version",
            "name-loader" => "name-loader",
            "name-version-loader" => "name-version-loader",
            _ => "original",
        };
    }

    /// <summary>只保留文件名部分，并清掉 Windows 不允许的字符（顺带剥掉 §6 这类 Minecraft 颜色码）。</summary>
    private static string SafeFileName(string raw, ContentKindSpec spec, ContentVersion version)
    {
        var name = Path.GetFileName(raw.Replace('/', '\\'));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = ContentText.Slug(version.Name) + ".jar";
        }

        // 作者的资源包常见 "§7Better§bOres§93D§80.zip" 这类颜色码，直接落盘会变成乱序符号
        var builder = new System.Text.StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i += 1)
        {
            if (name[i] == '\u00A7' || name[i] == '\u00A4')
            {
                i += 1; // 连同后面的颜色字符一起丢掉
                continue;
            }

            builder.Append(name[i]);
        }

        name = builder.ToString();

        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(ch, '-');
        }

        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = "content";
        if (name.Length > 120)
        {
            var extension = Path.GetExtension(name);
            var stem = name[..Math.Min(name.Length, 120 - extension.Length)];
            name = stem + extension;
        }

        return name;
    }

    /// <summary>下载失败/取消时清掉 <c>*.part</c>，避免实例目录里堆半截文件。</summary>
    private static void TryDeletePart(string dest)
    {
        try
        {
            var part = dest + ".part";
            if (File.Exists(part)) File.Delete(part);
        }
        catch (Exception)
        {
            // 文件被占用时只能留着，下次下载会续传覆盖
        }
    }

    /// <summary>同名文件已存在且不是本次下载的（没有台账记录）时加后缀，避免覆盖用户手动放的 Mod。</summary>
    private static string EnsureUniquePath(string dest)
    {
        if (!File.Exists(dest)) return dest;
        var dir = Path.GetDirectoryName(dest) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(dest);
        var extension = Path.GetExtension(dest);
        for (var index = 2; index < 100; index++)
        {
            var candidate = Path.Combine(dir, $"{stem}-{index}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{extension}");
    }
}

/// <summary>实例内的「已安装内容」台账（<c>versions/&lt;id&gt;/CMC/content-installed.json</c>），
/// 用来判断同一个文件版本是否已经装过。</summary>
internal sealed class ContentJournal
{
    private readonly JsonObject _root;

    private ContentJournal(JsonObject root) => _root = root;

    public static ContentJournal Load(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing)
            {
                existing["files"] ??= new JsonObject();
                if (existing["files"] is not JsonObject) existing["files"] = new JsonObject();
                return new ContentJournal(existing);
            }
        }
        catch (Exception)
        {
            // 台账坏了就当空的重建，不影响安装
        }

        return new ContentJournal(new JsonObject { ["files"] = new JsonObject() });
    }

    public bool Has(string key) => _root["files"] is JsonObject files && files.ContainsKey(key);

    public string PathOf(string key)
    {
        if (_root["files"] is not JsonObject files) return string.Empty;
        return JsonRead.Str(files[key], "path");
    }

    public void Add(string key, string relativePath, string title, string version, ContentSource source)
    {
        if (_root["files"] is not JsonObject files)
        {
            files = new JsonObject();
            _root["files"] = files;
        }

        files[key] = new JsonObject
        {
            ["path"] = relativePath,
            ["title"] = title,
            ["version"] = version,
            ["source"] = source == ContentSource.Modrinth ? "modrinth" : "curseforge",
            ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
    }

    public void Save(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        Fs.WriteJson(path, _root);
    }
}
