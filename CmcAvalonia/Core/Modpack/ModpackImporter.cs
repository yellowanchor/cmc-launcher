using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Modpack;

/// <summary>识别出来的整合包格式。</summary>
public enum ModpackFormat
{
    Unknown,
    Mrpack,
    CurseForge,
    PlainZip,
    Folder,
}

public sealed class ModpackImportRequest
{
    /// <summary>整合包文件或懒人包文件夹路径。</summary>
    public string SourcePath { get; init; } = string.Empty;

    /// <summary>新实例名（默认取文件名，可改）。</summary>
    public string InstanceName { get; init; } = string.Empty;

    // ---------- 来源记录（写进 instance.json 的 source 键） ----------

    /// <summary>
    /// 从 Modrinth 资源中心安装时传项目 id / slug；为空说明是本地导入，
    /// 导入器会按格式写 <c>type=local</c> 的来源。
    /// </summary>
    public string SourceProjectId { get; init; } = string.Empty;

    /// <summary>Modrinth 的 version id（本地 .mrpack 导入时读 modrinth.index.json 的 versionId）。</summary>
    public string SourceVersionId { get; init; } = string.Empty;

    /// <summary>Modrinth 的 version_number，例如 <c>1.2.3</c>。</summary>
    public string SourceVersionNumber { get; init; } = string.Empty;
}

public sealed class ModpackImportResult
{
    public bool Ok { get; init; }

    public string VersionId { get; init; } = string.Empty;

    public string InstanceDir { get; init; } = string.Empty;

    public ModpackFormat Format { get; init; }

    public string McVersion { get; init; } = string.Empty;

    public string LoaderType { get; init; } = string.Empty;

    public string LoaderVersion { get; init; } = string.Empty;

    public int ModCount { get; init; }

    /// <summary>overrides / 普通 zip / 懒人包解出来的文件数。</summary>
    public int OverrideFiles { get; init; }

    /// <summary>整合包 manifest 里声明的文件数。</summary>
    public int PackFiles { get; init; }

    /// <summary>没下载下来的 Mod 数（缺 CurseForge Key 或下载失败）。</summary>
    public int ModsMissing { get; init; }

    public TimeSpan Elapsed { get; init; }

    public List<string> Warnings { get; } = new();

    public string Summary =>
        $"{FormatLabel(Format)} · {ModCount} 个 Mod · {(OverrideFiles > 0 ? OverrideFiles + " 个覆盖文件 · " : string.Empty)}耗时 {Humanize.Duration(Elapsed)}";

    public static string FormatLabel(ModpackFormat format) => format switch
    {
        ModpackFormat.Mrpack => "Modrinth (.mrpack)",
        ModpackFormat.CurseForge => "CurseForge 整合包",
        ModpackFormat.PlainZip => "普通 .zip",
        ModpackFormat.Folder => "懒人包文件夹",
        _ => "未知格式",
    };
}

/// <summary>
/// 整合包导入：识别 4 种格式 → 装原版/加载器 → 下载 Mod → 解压覆盖文件 → 写 instance.json。
/// 与导出端 <see cref="ModpackExport"/> 对称。
/// </summary>
public sealed class ModpackImporter
{
    private readonly CmcPaths _paths;
    private readonly SettingsStore _settings;
    private readonly Downloader _downloader;
    private readonly CurseForgeClient? _curse;
    private readonly Action<string> _log;

    public ModpackImporter(
        CmcPaths paths,
        SettingsStore settings,
        Downloader downloader,
        CurseForgeClient? curse,
        Action<string> log)
    {
        _paths = paths;
        _settings = settings;
        _downloader = downloader;
        _curse = curse;
        _log = log;
    }

    // ===================== 识别 =====================

    public static ModpackFormat Detect(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return ModpackFormat.Unknown;

        if (Directory.Exists(path)) return LooksLikeFolder(path) ? ModpackFormat.Folder : ModpackFormat.Unknown;
        if (!File.Exists(path)) return ModpackFormat.Unknown;

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".mrpack") return MrpackReader.LooksLike(path) ? ModpackFormat.Mrpack : ModpackFormat.Unknown;

        if (extension == ".zip")
        {
            if (MrpackReader.LooksLike(path)) return ModpackFormat.Mrpack;
            if (CurseManifest.LooksLike(path)) return ModpackFormat.CurseForge;
            try
            {
                using var archive = ZipFile.OpenRead(path);
                return PlainZipReader.LooksLike(archive) ? ModpackFormat.PlainZip : ModpackFormat.PlainZip;
            }
            catch (Exception)
            {
                return ModpackFormat.Unknown;
            }
        }

        return ModpackFormat.Unknown;
    }

    /// <summary>默认实例名：文件名去掉扩展名后 slug 化。</summary>
    public static string DefaultInstanceName(string path)
    {
        var trimmed = (path ?? string.Empty).Trim().TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? string.Empty);
        }

        if (name.Length == 0) return "整合包";

        var extension = Path.GetExtension(name);
        if (extension.Length > 0 && extension.Length <= 8) name = name[..^extension.Length];
        return ContentText.Slug(name);
    }

    public static (string Id, string Label)[] StepLabels(ModpackFormat format) => format switch
    {
        ModpackFormat.Mrpack => new[]
        {
            ("base", "安装原版与加载器"),
            ("files", "下载整合包文件"),
            ("overrides", "解压覆盖文件"),
        },
        ModpackFormat.CurseForge => new[]
        {
            ("base", "安装原版与加载器"),
            ("files", "下载 Mod"),
            ("overrides", "解压覆盖文件"),
        },
        ModpackFormat.PlainZip => new[] { ("extract", "解压到新实例") },
        ModpackFormat.Folder => new[] { ("copy", "复制懒人包") },
        _ => new[] { ("import", "导入整合包") },
    };

    private static bool LooksLikeFolder(string path)
    {
        if (Directory.Exists(Path.Combine(path, "mods"))) return true;
        if (File.Exists(Path.Combine(path, "options.txt"))) return true;
        if (File.Exists(Path.Combine(path, "manifest.json"))) return true;
        if (File.Exists(Path.Combine(path, "mmc-pack.json"))) return true;
        if (File.Exists(Path.Combine(path, "modrinth.index.json"))) return true;
        if (Directory.Exists(Path.Combine(path, ".minecraft"))) return true;

        // HMCL 懒人包常见结构：<包根>/<版本名>/mods、<包根>/.minecraft/versions
        if (Directory.Exists(Path.Combine(path, "versions"))) return true;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                if (Directory.Exists(Path.Combine(dir, "mods")) || File.Exists(Path.Combine(dir, "options.txt")))
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    /// <summary>懒人包文件夹里真正的 .minecraft 根（可能多一层 .minecraft 或版本目录）。</summary>
    private static string ResolveFolderRoot(string path)
    {
        var dotMc = Path.Combine(path, ".minecraft");
        if (Directory.Exists(dotMc)) return dotMc;

        if (Directory.Exists(Path.Combine(path, "mods"))) return path;

        var children = Directory.GetDirectories(path);
        if (children.Length == 1 &&
            (Directory.Exists(Path.Combine(children[0], "mods")) ||
             File.Exists(Path.Combine(children[0], "options.txt"))))
        {
            return children[0];
        }

        return path;
    }

    // ===================== 导入 =====================

    public async Task<ModpackImportResult> ImportAsync(
        ModpackImportRequest request,
        Action<InstallProgress>? report = null,
        CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var source = (request.SourcePath ?? string.Empty).Trim().Trim('"');
        if (source.Length == 0) throw new InvalidOperationException("没有指定整合包路径。");

        var format = Detect(source);
        if (format == ModpackFormat.Unknown)
        {
            throw new InvalidOperationException(
                "无法识别这个整合包：支持 .mrpack、CurseForge 导出的 .zip、直接打包 .minecraft 的 .zip，以及懒人包文件夹。");
        }

        var desired = Fs.SanitizeName(string.IsNullOrWhiteSpace(request.InstanceName)
            ? DefaultInstanceName(source)
            : request.InstanceName);

        var targetDir = Path.Combine(_paths.VersionsDir, desired);
        if (Directory.Exists(targetDir) || File.Exists(targetDir))
        {
            throw new InvalidOperationException($"实例「{desired}」已经存在，请换一个名字。");
        }

        if (!_settings.Flag("versionIsolation", true))
        {
            _log($"[整合包] 版本隔离已关闭：整合包仍会装到 versions/{desired}，游戏数据目录沿用全局设置。");
        }

        _log($"[整合包] 开始导入：{Path.GetFileName(source)} → {desired}（{ModpackImportResult.FormatLabel(format)}）");

        var warnings = new List<string>();
        var versionId = desired;
        var mcVersion = string.Empty;
        var loaderType = string.Empty;
        var loaderVersion = string.Empty;
        var packFiles = 0;
        var modsMissing = 0;
        var overrideFiles = 0;

        // modrinth.index.json 里的 versionId（整合包版本，不是 MC 版本），本地导入时记进 source
        var packVersionId = string.Empty;

        switch (format)
        {
            case ModpackFormat.Mrpack:
            {
                var index = MrpackReader.Read(source);
                mcVersion = index.McVersion;
                loaderType = index.LoaderType;
                loaderVersion = index.LoaderVersion;
                packVersionId = index.VersionId;
                if (mcVersion.Length == 0)
                {
                    throw new InvalidOperationException("modrinth.index.json 里没有 dependencies.minecraft，无法确定游戏版本。");
                }

                _log($"[整合包] mrpack：MC {mcVersion}" +
                     (loaderType.Length > 0 ? $" + {loaderType} {loaderVersion}" : "（无加载器）") +
                     $"，声明 {index.Files.Count} 个文件");

                versionId = await InstallBaseAsync(desired, mcVersion, loaderType, loaderVersion, report, ct)
                    .ConfigureAwait(false);
                var instDir = Path.Combine(_paths.VersionsDir, versionId);

                var items = new List<DownloadItem>();
                foreach (var file in index.Files)
                {
                    if (file.Downloads.Count == 0)
                    {
                        warnings.Add($"文件没有下载地址，已跳过：{file.Path}");
                        continue;
                    }

                    var dest = ZipExtract.SafeCombine(instDir, file.Path);
                    items.Add(new DownloadItem(
                        file.Downloads.ToArray(),
                        dest,
                        file.Sha1,
                        file.Size > 0 ? file.Size : null,
                        Path.GetFileName(dest)));
                }

                packFiles = items.Count;
                var batch = await DownloadItemsAsync(items, "files", report, ct).ConfigureAwait(false);
                modsMissing = batch.Failed.Count;
                foreach (var failed in batch.Failed.Take(5))
                {
                    _log($"[整合包] 下载失败：{failed.Item.Label}（{ContentText.ErrorReason(failed.Error)}）");
                }

                if (modsMissing > 0)
                {
                    warnings.Add($"{modsMissing} 个整合包文件下载失败，请稍后在实例里重新安装。");
                }

                overrideFiles = MrpackReader.ExtractOverrides(
                    source,
                    instDir,
                    (done, total, name) => Report(report, "overrides", done, total, name),
                    ct);
                break;
            }

            case ModpackFormat.CurseForge:
            {
                var manifest = CurseManifest.Read(source);
                mcVersion = manifest.McVersion;
                loaderType = manifest.LoaderType;
                loaderVersion = manifest.LoaderVersion;
                if (mcVersion.Length == 0)
                {
                    throw new InvalidOperationException("manifest.json 里没有 minecraft.version，无法确定游戏版本。");
                }

                _log($"[整合包] CurseForge 包：{manifest.Name} {manifest.Version}，MC {mcVersion}" +
                     (manifest.LoaderId.Length > 0 ? $" + {manifest.LoaderId}" : string.Empty) +
                     $"，声明 {manifest.Files.Count} 个 Mod");

                versionId = await InstallBaseAsync(desired, mcVersion, loaderType, loaderVersion, report, ct)
                    .ConfigureAwait(false);
                var instDir = Path.Combine(_paths.VersionsDir, versionId);
                var modsDir = Path.Combine(instDir, "mods");

                var items = new List<DownloadItem>();
                if (_curse is { Available: true })
                {
                    foreach (var file in manifest.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        ContentVersion? info = null;
                        try
                        {
                            info = await _curse.GetFileAsync(file.ProjectId, file.FileId, ct).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            _log($"[整合包] 读取 CurseForge 文件失败（{file.ProjectId}/{file.FileId}）：{ContentText.ErrorReason(error)}");
                        }

                        if (info is null)
                        {
                            modsMissing++;
                            continue;
                        }

                        var url = await _curse
                            .ResolveDownloadUrlAsync(file.ProjectId, file.FileId, info.DownloadUrl, ct)
                            .ConfigureAwait(false);
                        if (url.Length == 0)
                        {
                            modsMissing++;
                            continue;
                        }

                        var fileName = string.IsNullOrWhiteSpace(info.FileName)
                            ? $"mod-{file.ProjectId}-{file.FileId}.jar"
                            : info.FileName;
                        items.Add(new DownloadItem(
                            new[] { url },
                            ZipExtract.SafeCombine(modsDir, fileName),
                            info.Sha1,
                            info.FileSize > 0 ? info.FileSize : null,
                            fileName));
                    }
                }
                else
                {
                    modsMissing = manifest.Files.Count;
                    warnings.Add($"缺少 CurseForge API Key，{modsMissing} 个 Mod 未下载；可到 设置 → 社区资源 填入 Key 后重新导入。");
                }

                packFiles = manifest.Files.Count;
                if (items.Count > 0)
                {
                    var batch = await DownloadItemsAsync(items, "files", report, ct).ConfigureAwait(false);
                    modsMissing += batch.Failed.Count;
                    foreach (var failed in batch.Failed.Take(5))
                    {
                        _log($"[整合包] 下载失败：{failed.Item.Label}（{ContentText.ErrorReason(failed.Error)}）");
                    }
                }

                overrideFiles = CurseManifest.ExtractOverrides(
                    source,
                    instDir,
                    (done, total, name) => Report(report, "overrides", done, total, name),
                    ct);
                break;
            }

            case ModpackFormat.PlainZip:
            {
                overrideFiles = PlainZipReader.Extract(
                    source,
                    Path.Combine(_paths.VersionsDir, desired),
                    (done, total, name) => Report(report, "extract", done, total, name),
                    ct);
                warnings.Add("这个 zip 没有版本信息（没有 manifest.json），导入后需要在实例设置里选择游戏版本。");
                break;
            }

            case ModpackFormat.Folder:
            {
                var root = ResolveFolderRoot(source);
                overrideFiles = CopyDirectory(
                    root,
                    Path.Combine(_paths.VersionsDir, desired),
                    (done, total, name) => Report(report, "copy", done, total, name),
                    ct);
                warnings.Add("懒人包没有版本信息，导入后需要在实例设置里选择游戏版本。");
                break;
            }
        }

        var instanceDir = Path.Combine(_paths.VersionsDir, versionId);
        Directory.CreateDirectory(instanceDir);

        // 写 instance.json（name / mcVersion / loader / createdAt），已有键保留
        InstanceMeta.Ensure(_paths, versionId, mcVersion, loaderType, loaderVersion, desired, _log);

        // 再单独补 source（只改这一个键，前面写的与用户手改的键都不动）
        if (!WriteSource(versionId, request, format, packVersionId))
        {
            warnings.Add("来源（source）写入失败，这个实例不会参与整合包更新检查。");
        }

        var modCount = CountMods(instanceDir);
        foreach (var warning in warnings) _log($"[整合包] {warning}");

        clock.Stop();
        _log($"整合包导入完成：{versionId}（{modCount} 个 Mod，{overrideFiles} 个覆盖文件，耗时 {Humanize.Duration(clock.Elapsed)}）");

        var result = new ModpackImportResult
        {
            Ok = true,
            VersionId = versionId,
            InstanceDir = instanceDir,
            Format = format,
            McVersion = mcVersion,
            LoaderType = loaderType,
            LoaderVersion = loaderVersion,
            ModCount = modCount,
            OverrideFiles = overrideFiles,
            PackFiles = packFiles,
            ModsMissing = modsMissing,
            Elapsed = clock.Elapsed,
        };
        result.Warnings.AddRange(warnings);
        return result;
    }

    // ===================== 来源记录 =====================

    /// <summary>
    /// 往 <c>instance.json</c> 写 <c>source</c> 键。只改这一个键，别的一律保留（见 InstanceStore.Update）。
    /// Modrinth 资源中心安装 → <c>type=modpack</c>（可参与更新检查）；
    /// 其它一律 <c>type=local</c>（本地导入，不参与更新检查，只留个来源痕迹）。
    /// </summary>
    private bool WriteSource(string versionId, ModpackImportRequest request, ModpackFormat format, string packVersionId)
    {
        var instance = new InstanceInfo
        {
            Id = versionId,
            Dir = Path.Combine(_paths.VersionsDir, versionId),
            Name = versionId
        };

        if (!string.IsNullOrWhiteSpace(request.SourceProjectId))
        {
            return InstanceStore.WriteSource(
                instance,
                "modpack",
                "modrinth",
                request.SourceProjectId,
                string.IsNullOrWhiteSpace(request.SourceVersionId) ? packVersionId : request.SourceVersionId,
                request.SourceVersionNumber,
                _log);
        }

        if (format == ModpackFormat.Mrpack)
        {
            return InstanceStore.WriteSource(
                instance,
                "local",
                "mrpack",
                versionId: string.IsNullOrWhiteSpace(packVersionId) ? null : packVersionId,
                log: _log);
        }

        var platform = format == ModpackFormat.CurseForge ? "curseforge" : "zip";
        return InstanceStore.WriteSource(instance, "local", platform, log: _log);
    }

    // ===================== 原版 / 加载器 =====================

    private async Task<string> InstallBaseAsync(
        string versionId,
        string mcVersion,
        string loaderType,
        string loaderVersion,
        Action<InstallProgress>? report,
        CancellationToken ct)
    {
        if (loaderType.Length == 0)
        {
            Report(report, "base", 0, 1, $"安装原版 {mcVersion}");
            var vanilla = new VanillaInstaller(_paths, _downloader, _log);
            var result = await vanilla.InstallAsync(new InstallRequest
            {
                VersionId = versionId,
                SourceVersion = mcVersion,
                McVersion = mcVersion,
                DisplayName = versionId,
                DownloadAssets = true,
            }, report, ct).ConfigureAwait(false);
            return result.VersionId;
        }

        var kind = ParseKind(loaderType);
        if (kind is null)
        {
            throw new InvalidOperationException($"不认识的加载器「{loaderType}」（支持 fabric / forge / neoforge / quilt）。");
        }

        if (loaderVersion.Length == 0)
        {
            Report(report, "base", 0, 1, $"查询 {LoaderKinds.Label(kind.Value)} 版本");
            var installer = new LoaderInstaller(_paths, _downloader, _settings, _log);
            var versions = await installer.ListAsync(kind.Value, mcVersion, ct).ConfigureAwait(false);
            var picked = versions.FirstOrDefault(item => item.Stable) ?? versions.FirstOrDefault();
            if (picked is null)
            {
                throw new InvalidOperationException(
                    $"{LoaderKinds.Label(kind.Value)} 没有支持 MC {mcVersion} 的版本，无法导入。");
            }

            loaderVersion = picked.Version;
            _log($"[整合包] {LoaderKinds.Label(kind.Value)} 版本未指定，选用 {loaderVersion}");
        }

        Report(report, "base", 0, 1, $"安装 {LoaderKinds.Label(kind.Value)} {loaderVersion}");
        var baseInstaller = new LoaderInstaller(_paths, _downloader, _settings, _log);
        var installed = await baseInstaller.InstallAsync(
            kind.Value,
            mcVersion,
            loaderVersion,
            versionId,
            true,
            report,
            ct).ConfigureAwait(false);
        return installed.VersionId;
    }

    private static LoaderKind? ParseKind(string loaderType) => loaderType.ToLowerInvariant() switch
    {
        "fabric" => LoaderKind.Fabric,
        "quilt" => LoaderKind.Quilt,
        "forge" => LoaderKind.Forge,
        "neoforge" => LoaderKind.NeoForge,
        _ => null,
    };

    // ===================== 文件 =====================

    private async Task<DownloadBatchResult> DownloadItemsAsync(
        List<DownloadItem> items,
        string phase,
        Action<InstallProgress>? report,
        CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return new DownloadBatchResult { Total = 0 };
        }

        Report(report, phase, 0, items.Count, $"共 {items.Count} 个文件");
        return await _downloader.DownloadAllAsync(
            items,
            (done, total) => Report(report, phase, done, total, string.Empty),
            (bytes, totalBytes) => report?.Invoke(new InstallProgress
            {
                Phase = phase,
                Done = 0,
                Total = items.Count,
                BytesDone = bytes,
                BytesTotal = totalBytes,
            }),
            ct).ConfigureAwait(false);
    }

    private static int CopyDirectory(
        string source,
        string target,
        Action<int, int, string>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var total = files.Length;
        var count = 0;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var dest = ZipExtract.SafeCombine(target, relative);
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(file, dest, overwrite: true);
            count++;
            if (progress is not null && (count % 20 == 0 || count == total))
            {
                progress(count, total, relative);
            }
        }

        progress?.Invoke(count, total, string.Empty);
        return count;
    }

    private static int CountMods(string instanceDir)
    {
        var modsDir = Path.Combine(instanceDir, "mods");
        if (!Directory.Exists(modsDir)) return 0;
        return Directory.GetFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly).Length;
    }

    private static void Report(Action<InstallProgress>? report, string phase, int done, int total, string current)
    {
        report?.Invoke(new InstallProgress
        {
            Phase = phase,
            Done = done,
            Total = total,
            Current = current,
        });
    }
}
