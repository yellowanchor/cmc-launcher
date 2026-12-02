using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>本地 <c>.minecraft/saves</c> 下的一个世界。</summary>
public sealed class LocalWorld
{
    /// <summary>目录名（zip / 远端文件名都用它）。</summary>
    public string Name { get; init; } = "";

    /// <summary>level.dat 里的 LevelName；读不到时等于 <see cref="Name"/>。</summary>
    public string LevelName { get; init; } = "";

    public string Dir { get; init; } = "";

    public long Size { get; init; }

    public DateTime Modified { get; init; }
}

/// <summary>远端 <c>&lt;remoteDir&gt;/*.zip</c> 里的一个备份。</summary>
public sealed class RemoteBackup
{
    /// <summary>世界名（文件名去掉 .zip）。</summary>
    public string Name { get; init; } = "";

    public string FileName { get; init; } = "";

    /// <summary>相对服务器根的路径，例如 <c>mcsave/World.zip</c>。</summary>
    public string RemotePath { get; init; } = "";

    public long Size { get; init; }

    public DateTimeOffset? Modified { get; init; }
}

/// <summary>
/// 远端 <c>&lt;remoteDir&gt;/&lt;instanceId&gt;/*.zip</c> 里的一个整合包备份（规格 §1 的新布局）。
/// 和 <see cref="RemoteBackup"/> 的区别：多了「属于哪个整合包」，文件名也不再假设等于世界名。
/// </summary>
public sealed class RemotePackage
{
    public string InstanceId { get; init; } = "";

    /// <summary>包名（文件名去掉 .zip）。</summary>
    public string Name { get; init; } = "";

    public string FileName { get; init; } = "";

    /// <summary>相对服务器根的路径，例如 <c>mcsave/我的整合包/20261203-015500.zip</c>。</summary>
    public string RemotePath { get; init; } = "";

    public long Size { get; init; }

    public DateTimeOffset? Modified { get; init; }
}

/// <summary>解压结果；<see cref="MovedAside"/> 非空说明本地旧档已被改名留档。</summary>
public sealed class ExtractResult
{
    public string WorldDir { get; init; } = "";

    public string? MovedAside { get; init; }

    public int Files { get; init; }
}

/// <summary>
/// 云存档的核心逻辑：打包 / 解压 / 列本地世界 / 列远端备份 / 上传 / 恢复。
///
/// 与旧 Electron 版 <c>core/cloudSaves.ts</c> 的差异：
/// <list type="bullet">
///   <item>远端布局简化为 <c>&lt;remoteDir&gt;/&lt;世界名&gt;.zip</c>（旧版多一层 PerVersion 目录，
///         新启动器的存档是全局 <c>.minecraft/saves</c>，不再按版本隔离）；</item>
///   <item>恢复前的留档名沿用旧版语义：<c>&lt;世界目录名&gt;.bak-&lt;yyyyMMdd-HHmmss&gt;</c>；</item>
///   <item>临时 zip 一律落 <c>CMC/tmp/cloud</c>，结束即删，不占玩家存档目录。</item>
/// </list>
/// </summary>
public static class CloudSaves
{
    private const string SessionLock = "session.lock";

    /// <summary>列本地世界：只认含 <c>level.dat</c> 的目录（与启动器「存档」页、旧版 valid 判断一致）。</summary>
    public static List<LocalWorld> ListLocalWorlds(CmcPaths paths) => ListLocalWorlds(paths.GameDir);

    public static List<LocalWorld> ListLocalWorlds(string gameDir)
    {
        var result = new List<LocalWorld>();
        var savesDir = Path.Combine(gameDir, "saves");
        if (!Directory.Exists(savesDir)) return result;

        foreach (var dir in Directory.EnumerateDirectories(savesDir))
        {
            var levelDat = Path.Combine(dir, "level.dat");
            if (!File.Exists(levelDat)) continue;

            var name = Path.GetFileName(dir);
            long size = 0;
            var modified = Directory.GetLastWriteTime(dir);
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(file);
                    size += info.Length;
                    if (info.LastWriteTime > modified) modified = info.LastWriteTime;
                }
            }
            catch (Exception)
            {
                // 被游戏占用/无权限的个别文件不该让整个列表消失。
            }

            result.Add(new LocalWorld
            {
                Name = name,
                LevelName = ReadLevelName(levelDat) ?? name,
                Dir = dir,
                Size = size,
                Modified = modified,
            });
        }

        return result.OrderBy(world => world.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// 从 level.dat 读 LevelName（gzip NBT）；读不到返回 null，调用方回落到目录名。
    /// 只用已有的 <see cref="NbtIo"/>，不额外引 NBT 依赖；坏档/被锁文件都在这里兜底。
    /// </summary>
    public static string? ReadLevelName(string levelDat)
    {
        try
        {
            var root = NbtIo.Read(File.ReadAllBytes(levelDat));
            var data = root["Data"] as NbtCompound ?? root;
            var name = data.String("LevelName");
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 把整个世界目录打成 zip（保留子目录结构，跳过 <c>session.lock</c>——游戏运行时会占用它，
    /// 而且恢复时它本来就会被重建）。返回写入的原始字节数。
    /// </summary>
    public static long ZipWorld(string worldDir, string outFile, Action<string>? log = null)
    {
        if (!Directory.Exists(worldDir)) throw new DirectoryNotFoundException($"存档目录不存在：{worldDir}");
        if (!File.Exists(Path.Combine(worldDir, "level.dat")))
        {
            throw new InvalidOperationException("这不是一个有效的存档目录（里面没有 level.dat）。");
        }

        var parent = Path.GetDirectoryName(outFile);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (File.Exists(outFile)) File.Delete(outFile);

        var files = 0;
        long bytes = 0;
        using (var zip = ZipFile.Open(outFile, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                if (string.Equals(Path.GetFileName(file), SessionLock, StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"跳过 session.lock：{relative}");
                    continue;
                }

                try
                {
                    var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
                    entry.LastWriteTime = SafeEntryTime(File.GetLastWriteTime(file));
                    using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var target = entry.Open();
                    source.CopyTo(target, 81920);
                    files++;
                    bytes += source.Length;
                }
                catch (IOException ex)
                {
                    // 游戏正在跑时 region 文件可能被独占；跳过并如实记一行，不要整体失败。
                    log?.Invoke($"跳过无法读取的文件 {relative}：{ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    log?.Invoke($"跳过无权限的文件 {relative}：{ex.Message}");
                }
            }
        }

        log?.Invoke($"已打包 {files} 个文件（{Humanize.Bytes(bytes)}）→ {Path.GetFileName(outFile)}");
        return bytes;
    }

    /// <summary>
    /// 解压备份到 <paramref name="worldDir"/>。
    /// <b>目标已存在时先整体改名成 <c>&lt;世界目录名&gt;.bak-&lt;yyyyMMdd-HHmmss&gt;</c> 再解压</b>，
    /// 这样「下载云端旧档」永远不会覆盖掉玩家本地的进度（旧档仍然能在 saves 里找回）。
    /// </summary>
    public static ExtractResult ExtractTo(string worldDir, string zipFile, Action<string>? log = null)
    {
        if (!File.Exists(zipFile)) throw new FileNotFoundException($"备份文件不存在：{zipFile}", zipFile);

        using var zip = ZipFile.OpenRead(zipFile);
        var entries = zip.Entries.ToList();
        var prefix = DetectSingleRootPrefix(entries);

        string? movedAside = null;
        if (Directory.Exists(worldDir))
        {
            var trimmed = worldDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var backup = trimmed + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            if (Directory.Exists(backup) || File.Exists(backup))
            {
                backup += "-" + Guid.NewGuid().ToString("N")[..4];
            }
            Directory.Move(trimmed, backup);
            movedAside = backup;
            log?.Invoke($"本地已有同名存档，已备份为 {Path.GetFileName(backup)}");
        }

        Directory.CreateDirectory(worldDir);
        var rootFull = Path.GetFullPath(worldDir);
        var extracted = 0;

        foreach (var entry in entries)
        {
            var relative = entry.FullName.Replace('\\', '/');
            if (prefix is not null)
            {
                if (relative.Equals(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!relative.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) continue;
                relative = relative[(prefix.Length + 1)..];
            }
            relative = relative.Trim('/');
            if (relative.Length == 0) continue;

            var segments = relative.Split('/');
            // Zip Slip：任何一段是空/./.. 都不展开，避免写到世界目录之外。
            if (segments.Any(segment => segment.Length == 0 || segment == "." || segment == "..")) continue;
            var destination = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, segments)));
            if (!destination.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destination, rootFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            entry.ExtractToFile(destination, overwrite: true);
            extracted++;
        }

        log?.Invoke($"已解压 {extracted} 个文件到 saves/{Path.GetFileName(worldDir)}");
        return new ExtractResult { WorldDir = worldDir, MovedAside = movedAside, Files = extracted };
    }

    /// <summary>
    /// 列远端备份：只认 <c>*.zip</c>；远端目录还没建（404）时当成空列表——首次使用就是这个状态，
    /// 不该弹红色错误。
    /// </summary>
    public static async Task<List<RemoteBackup>> ListRemoteBackups(ICloudTransport client, string remoteDir, CancellationToken ct = default)
    {
        IReadOnlyList<RemoteEntry> entries;
        try
        {
            entries = await client.ListAsync(remoteDir, ct).ConfigureAwait(false);
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            return new List<RemoteBackup>();
        }

        var result = new List<RemoteBackup>();
        foreach (var entry in entries)
        {
            if (entry.IsDirectory) continue;
            if (!entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            var name = entry.Name[..^".zip".Length];
            if (name.Length == 0) continue;
            result.Add(new RemoteBackup
            {
                Name = name,
                FileName = entry.Name,
                RemotePath = Combine(remoteDir, entry.Name),
                Size = entry.Size,
                Modified = entry.Modified,
            });
        }

        return result
            .OrderByDescending(backup => backup.Modified ?? DateTimeOffset.MinValue)
            .ThenBy(backup => backup.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // ---------- 按整合包分目录（规格 §1–§3） ----------

    /// <summary>远端某个整合包目录：<c>&lt;remoteDir&gt;/&lt;instanceId&gt;</c>。</summary>
    public static string InstanceDir(string remoteDir, string instanceId) => Combine(remoteDir, instanceId);

    /// <summary>确保 <c>&lt;remoteDir&gt;</c> 存在（规格 §1：启用/测试连接时探测一次，没有就建）。</summary>
    public static Task<bool> EnsureRootAsync(ICloudTransport client, string remoteDir, CancellationToken ct = default) =>
        client.EnsureDirAsync(remoteDir, ct);

    /// <summary>
    /// 列远端所有整合包备份：先列 <c>&lt;remoteDir&gt;</c> 下的子目录（= 整合包 id），再逐个列 zip。
    /// 根目录不存在（首次使用 404）时返回空列表，不报错。
    /// </summary>
    public static async Task<List<RemotePackage>> ListRemotePackagesAsync(ICloudTransport client, string remoteDir, CancellationToken ct = default)
    {
        IReadOnlyList<RemoteEntry> children;
        try
        {
            children = await client.ListAsync(remoteDir, ct).ConfigureAwait(false);
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            return new List<RemotePackage>();
        }

        var result = new List<RemotePackage>();
        foreach (var child in children)
        {
            if (!child.IsDirectory) continue;
            var instanceId = child.Name;
            if (instanceId.Length == 0) continue;

            IReadOnlyList<RemoteEntry> files;
            try
            {
                files = await client.ListAsync(InstanceDir(remoteDir, instanceId), ct).ConfigureAwait(false);
            }
            catch (CloudTransportException ex) when (ex.StatusCode == 404)
            {
                continue;
            }

            foreach (var entry in files)
            {
                if (entry.IsDirectory) continue;
                if (!entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var name = entry.Name[..^".zip".Length];
                if (name.Length == 0) continue;
                result.Add(new RemotePackage
                {
                    InstanceId = instanceId,
                    Name = name,
                    FileName = entry.Name,
                    RemotePath = Combine(InstanceDir(remoteDir, instanceId), entry.Name),
                    Size = entry.Size,
                    Modified = entry.Modified,
                });
            }
        }

        return result
            .OrderBy(package => package.InstanceId, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(package => package.Modified ?? DateTimeOffset.MinValue)
            .ThenBy(package => package.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>查远端是否已有同名包（上传前确认覆盖用）；没有返回 null。</summary>
    public static async Task<RemotePackage?> FindRemotePackageAsync(ICloudTransport client, string remoteDir, string instanceId, string fileName, CancellationToken ct = default)
    {
        try
        {
            var entries = await client.ListAsync(InstanceDir(remoteDir, instanceId), ct).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (entry.IsDirectory) continue;
                if (!string.Equals(entry.Name, fileName, StringComparison.OrdinalIgnoreCase)) continue;
                return new RemotePackage
                {
                    InstanceId = instanceId,
                    Name = entry.Name[..^".zip".Length],
                    FileName = entry.Name,
                    RemotePath = Combine(InstanceDir(remoteDir, instanceId), entry.Name),
                    Size = entry.Size,
                    Modified = entry.Modified,
                };
            }
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            // 目录还没建 = 肯定没有同名包
        }
        return null;
    }

    /// <summary>
    /// 按勾选打包并上传到 <c>&lt;remoteDir&gt;/&lt;instanceId&gt;/&lt;包名&gt;.zip</c>。
    /// 父目录（含首次使用时的 mcsave）由 <see cref="ICloudTransport.EnsureDirAsync"/> 逐级创建。
    /// </summary>
    public static async Task<RemotePackage> UploadPackageAsync(
        ICloudTransport client,
        CmcPaths paths,
        string remoteDir,
        UploadSelection selection,
        Action<string>? log = null,
        IProgress<double>? progress = null,
        Action<long>? onPacked = null,
        CancellationToken ct = default)
    {
        var tempDir = TempDir(paths);
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "pkg-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        var fileName = PackageBuilder.DefaultZipName(selection.PackageName);
        var packageName = fileName[..^".zip".Length];
        try
        {
            var plan = PackageBuilder.Collect(paths, selection, log);
            PackageBuilder.Build(plan, zipPath, log, null, packageName);
            var size = new FileInfo(zipPath).Length;
            onPacked?.Invoke(size);

            var targetDir = InstanceDir(remoteDir, selection.Instance.Id);
            await client.EnsureDirAsync(targetDir, ct).ConfigureAwait(false);
            var remotePath = Combine(targetDir, fileName);
            await client.UploadAsync(zipPath, remotePath, progress, ct).ConfigureAwait(false);

            return new RemotePackage
            {
                InstanceId = selection.Instance.Id,
                Name = packageName,
                FileName = fileName,
                RemotePath = remotePath,
                Size = size,
                Modified = DateTimeOffset.Now,
            };
        }
        finally
        {
            TryDelete(zipPath);
        }
    }

    /// <summary>下载备份 zip 到 CMC/tmp/cloud，返回本地路径（调用方用完要 <see cref="RemoveTemp"/>）。</summary>
    public static async Task<string> DownloadPackageAsync(
        ICloudTransport client,
        CmcPaths paths,
        RemotePackage package,
        Action<string>? log = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = TempDir(paths);
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "dl-" + Guid.NewGuid().ToString("N")[..8] + "-" + package.FileName);
        log?.Invoke($"下载中：{package.InstanceId}/{package.FileName}");
        await client.DownloadAsync(package.RemotePath, zipPath, progress, ct).ConfigureAwait(false);
        log?.Invoke($"下载完成：{package.FileName}（{Humanize.Bytes(new FileInfo(zipPath).Length)}）");
        return zipPath;
    }

    public static void RemoveTemp(string file) => TryDelete(file);

    /// <summary>删除远端某个整合包备份。</summary>
    public static Task DeletePackageAsync(ICloudTransport client, RemotePackage package, CancellationToken ct = default) =>
        client.DeleteAsync(package.RemotePath, ct);

    /// <summary>打包 + 上传一个本地世界，返回远端条目；临时 zip 无论成败都删。</summary>
    /// <param name="onPacked">zip 写好后回调一次（字节数），调用方用它把上传百分比换算成字节。</param>
    public static async Task<RemoteBackup> UploadWorldAsync(
        ICloudTransport client,
        CmcPaths paths,
        LocalWorld world,
        string remoteDir,
        Action<string>? log = null,
        IProgress<double>? progress = null,
        Action<long>? onPacked = null,
        CancellationToken ct = default)
    {
        var tempDir = TempDir(paths);
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, world.Name + "-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        try
        {
            log?.Invoke($"打包存档：{world.Name}");
            ZipWorld(world.Dir, zipPath, log);
            var size = new FileInfo(zipPath).Length;
            onPacked?.Invoke(size);
            var fileName = world.Name + ".zip";
            var remotePath = Combine(remoteDir, fileName);
            await client.EnsureDirAsync(remoteDir, ct).ConfigureAwait(false);
            await client.UploadAsync(zipPath, remotePath, progress, ct).ConfigureAwait(false);
            return new RemoteBackup
            {
                Name = world.Name,
                FileName = fileName,
                RemotePath = remotePath,
                Size = size,
                Modified = DateTimeOffset.Now,
            };
        }
        finally
        {
            TryDelete(zipPath);
        }
    }

    /// <summary>下载远端备份并恢复；本地同名世界会先被改名留档（见 <see cref="ExtractTo"/>）。</summary>
    public static async Task<ExtractResult> RestoreBackupAsync(
        ICloudTransport client,
        CmcPaths paths,
        RemoteBackup backup,
        Action<string>? log = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = TempDir(paths);
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, backup.Name + "-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        try
        {
            log?.Invoke($"下载中：{backup.FileName}");
            await client.DownloadAsync(backup.RemotePath, zipPath, progress, ct).ConfigureAwait(false);
            log?.Invoke($"下载完成：{backup.FileName}（{Humanize.Bytes(new FileInfo(zipPath).Length)}），开始解压");
            var target = Path.Combine(paths.GameDir, "saves", backup.Name);
            return ExtractTo(target, zipPath, log);
        }
        finally
        {
            TryDelete(zipPath);
        }
    }

    /// <summary>临时目录：CMC/tmp/cloud。</summary>
    public static string TempDir(CmcPaths paths) => Path.Combine(paths.DataDir, "tmp", "cloud");

    /// <summary>拼接远端路径：去空段、去重复斜杠。</summary>
    public static string Combine(string remoteDir, string name)
    {
        var left = (remoteDir ?? "").Replace('\\', '/').Trim('/');
        var right = (name ?? "").Replace('\\', '/').Trim('/');
        if (left.Length == 0) return right;
        if (right.Length == 0) return left;
        return left + "/" + right;
    }

    private static string? DetectSingleRootPrefix(IReadOnlyList<ZipArchiveEntry> entries)
    {
        string? prefix = null;
        foreach (var entry in entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var slash = name.IndexOf('/');
            if (slash <= 0) return null; // 有文件直接躺在 zip 根上（或名字非法）→ 不剥前缀
            var first = name[..slash];
            if (prefix is null) prefix = first;
            else if (!string.Equals(prefix, first, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return prefix;
    }

    private static DateTimeOffset SafeEntryTime(DateTime time)
    {
        var offset = new DateTimeOffset(time);
        // Zip 只支持 1980-01-01 ~ 2107-12-31，超范围会让 CreateEntry 抛异常。
        var min = new DateTimeOffset(1980, 1, 1, 0, 0, 0, offset.Offset);
        var max = new DateTimeOffset(2107, 12, 31, 23, 59, 58, offset.Offset);
        if (offset < min) return min;
        if (offset > max) return max;
        return offset;
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception)
        {
            // 临时文件删不掉不影响功能，下次启动还能覆盖。
        }
    }
}
