using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// `CmcAvalonia.exe --cloud-selftest [url] [user] [password]` 的实跑自测。
///
/// 为什么把它做成启动器里的 CLI 而不是 PowerShell 脚本：云存档的验收点全部在
/// Core/Cloud 里（打包结构、远端目录、还原备份），用同一份代码跑一遍才算数；
/// 从外部调必然要重写一遍 zip/WebDAV 逻辑，那测的就不是产品代码了。
///
/// 只在 <c>zz-*</c> 实例/存档上动，且只删自己建的东西；远端要求是**专用测试服务器**
/// （会清空 remoteDir）。
/// </summary>
internal static class CloudSelfTest
{
    private const string InstanceAId = "zz-云存档A";
    private const string InstanceBId = "zz-云存档B";
    private const string WorldOne = "zz-世界一";
    private const string WorldTwo = "zz-世界二";
    private const string WorldB = "zz-世界B";

    private static int _failures;
    private static int _passes;

    public static async Task<int> RunAsync(CmcPaths paths, string url, string user, string password, string remoteDir,
        string mode = CloudTransportFactory.AutoMode, string mount = "")
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 重定向时可能失败 */ }

        var kind = CloudTransportFactory.NormalizeMode(mode);

        // 自测会删掉整个 remoteDir。内置网关（夸克网盘）上 remoteDir 很可能就是用户真正的备份目录，
        // 所以 openlist 模式自动加 -selftest 后缀，绝不碰 /夸克网盘/mcsave。
        if (kind == CloudTransportFactory.OpenListMode &&
            !remoteDir.Contains("selftest", StringComparison.OrdinalIgnoreCase))
        {
            remoteDir += "-selftest";
        }

        // WinExe 从 bash 管道里跑时控制台编码会被 PowerShell/MSYS 搅成 GBK，
        // 中文证据没法直接抄进报告；所以所有输出同时写一份 UTF-8 报告文件。
        var reportPath = Path.Combine(paths.Root, ".cache", "smoke", $"cloud3-selftest-{kind}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        var report = new StreamWriter(reportPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        var tee = new TeeWriter(Console.Out, report);
        Console.SetOut(tee);
        Console.WriteLine($"报告文件：{reportPath}");

        Console.WriteLine("== 云存档重做 · 实跑自测 ==");
        Console.WriteLine($"root      = {paths.Root}");
        Console.WriteLine($"transport = {CloudTransportFactory.Describe(kind)}（{kind}）");
        Console.WriteLine($"server    = {url}");
        Console.WriteLine($"user      = {user}");
        Console.WriteLine($"remoteDir = {remoteDir}");
        if (kind == CloudTransportFactory.OpenListMode)
        {
            Console.WriteLine($"mount     = {(mount.Length > 0 ? mount : "(自动探测 /api/admin/storage/list)")}");
        }
        Console.WriteLine();

        var gameDir = paths.GameDir;
        var versionsDir = paths.VersionsDir;
        var instanceA = InstanceAId;
        var instanceB = InstanceBId;
        var dirA = Path.Combine(versionsDir, instanceA);
        var dirB = Path.Combine(versionsDir, instanceB);
        var maybeBak = new List<string>();

        using ICloudTransport client = kind == CloudTransportFactory.OpenListMode
            ? new OpenListTransport(url, user, password, mount, Log)
            : new WebDavTransport(url, user, password);

        try
        {
            // ---------- 0. 清场：只清 zz- 的东西 ----------
            Section("0. 清场");
            DeleteDirIfExists(Path.Combine(gameDir, "saves", WorldOne));
            DeleteDirIfExists(Path.Combine(gameDir, "saves", WorldTwo));
            DeleteDirIfExists(dirA);
            DeleteDirIfExists(dirB);
            await DeleteTreeAsync(client, remoteDir);
            CleanTmp(paths);
            Console.WriteLine($"  本地已清：versions/{instanceA}、versions/{instanceB}、saves/{WorldOne}、saves/{WorldTwo}、CMC/tmp/cloud");
            Console.WriteLine($"  远端已清：{remoteDir}/（本机测试服务器，删干净才能验「首次自动创建」）");
            Console.WriteLine();

            // ---------- 1. 造 zz- 测试实例 + 存档 ----------
            Section("1. 准备 zz- 测试实例与存档");
            var a = CreateInstance(paths, instanceA, "云存档测试A");
            var b = CreateInstance(paths, instanceB, "云存档测试B");
            SeedInstance(paths, a, new[] { WorldOne, WorldTwo });
            SeedInstance(paths, b, new[] { WorldB });
            Console.WriteLine($"  {instanceA}: saves/{WorldOne}（含 session.lock）、saves/{WorldTwo}、options.txt、servers.dat、config/ftbquests、kubejs、XaeroWorldMap、screenshots、mods");
            Console.WriteLine($"  {instanceB}: saves/{WorldB}");
            Console.WriteLine();

            // ---------- 2. 打包结构（规格 §2.2） ----------
            Section("2. 打包：manifest.json + saves/ + instance/ + global/");
            var selection = new UploadSelection
            {
                Instance = a,
                PackageName = "selftest-a",
                Saves = true,
                Settings = true,
                Options = true,
                Tasks = true,
                Maps = true,
                Screenshots = true,
                Mods = true,
            };
            var plan = PackageBuilder.Collect(paths, selection, Log);
            var localZip = Path.Combine(CloudSaves.TempDir(paths), "selftest-a.zip");
            Directory.CreateDirectory(CloudSaves.TempDir(paths));
            var manifest = PackageBuilder.Build(plan, localZip, Log, null, "selftest-a");
            var entries = PackageReader.ListEntries(localZip);
            var names = PackageReader.ListEntryNames(localZip);
            Console.WriteLine($"  本地 zip：{localZip}（{Humanize.Bytes(new FileInfo(localZip).Length)}）");
            Console.WriteLine($"  manifest：instance={manifest.InstanceId}/{manifest.InstanceName} mc={manifest.McVersion} entries={manifest.Entries.Count}");
            Console.WriteLine("  zip 条目清单：");
            foreach (var entry in entries) Console.WriteLine("    " + entry);

            Check("② zip 根有 manifest.json", names.Contains("manifest.json", StringComparer.OrdinalIgnoreCase), "manifest.json");
            Check("② 存档在 saves/<世界>/ 下", names.Any(e => e.StartsWith("saves/" + WorldOne + "/", StringComparison.OrdinalIgnoreCase))
                && entries.Any(e => e.StartsWith("saves/" + WorldTwo + "/", StringComparison.OrdinalIgnoreCase)), "saves/zz-世界一|二/");
            Check("② 实例设置在 instance/ 下", names.Contains("instance/instance.json", StringComparer.OrdinalIgnoreCase), "instance/instance.json");
            Check("② 全局设置在 global/ 下", names.Contains("global/settings.json", StringComparer.OrdinalIgnoreCase), "global/settings.json");
            Check("② 任务/地图/截图/Mods 都进包", names.Any(e => e.StartsWith("instance/config/ftbquests/", StringComparison.OrdinalIgnoreCase))
                && names.Any(e => e.StartsWith("instance/XaeroWorldMap/", StringComparison.OrdinalIgnoreCase))
                && names.Any(e => e.StartsWith("instance/screenshots/", StringComparison.OrdinalIgnoreCase))
                && names.Any(e => e.StartsWith("instance/mods/", StringComparison.OrdinalIgnoreCase)), "ftbquests / XaeroWorldMap / screenshots / mods");
            Check("⑤ 运行中上传跳过 session.lock", names.All(e => !e.EndsWith("session.lock", StringComparison.OrdinalIgnoreCase)),
                "zip 内无 session.lock（本地存档里确实放了一个）");
            var manifestText = File.Exists(Path.Combine(paths.DataDir, "settings.json"))
                ? "(已在 global/settings.json)"
                : "(无全局 settings.json 可打包)";
            Console.WriteLine("  " + manifestText);
            Console.WriteLine();

            // ---------- 3. 首次上传：mcsave 自动创建（规格 §1） ----------
            Section("3. 首次上传：mcsave 与 <实例>/ 自动创建");
            var beforeExists = await CollectionExistsAsync(client, remoteDir);
            Check("① 上传前远端没有 mcsave", !beforeExists, $"列表 {remoteDir}/ → {(beforeExists ? "存在（意外）" : "不存在或为空")}");

            var uploadedA = await CloudSaves.UploadPackageAsync(client, paths, remoteDir, selection, Log);
            Console.WriteLine($"  上传完成：{uploadedA.RemotePath}（{Humanize.Bytes(uploadedA.Size)}）");

            var afterExists = await CollectionExistsAsync(client, remoteDir);
            var instanceDirExists = await CollectionExistsAsync(client, CloudSaves.InstanceDir(remoteDir, instanceA));
            Check("① mcsave 自动创建", afterExists, $"列表 {remoteDir}/ → 有内容");
            Check("① 整合包子目录自动创建", instanceDirExists, $"列表 {remoteDir}/{instanceA}/ → 有内容");
            var remoteList = await CloudSaves.ListRemotePackagesAsync(client, remoteDir);
            Check("① zip 到位", remoteList.Count == 1 && remoteList[0].FileName == "selftest-a.zip", string.Join(", ", remoteList.Select(p => p.RemotePath)));
            Console.WriteLine();

            // ---------- 4. 云端包结构回读 ----------
            Section("4. 回读云端 zip：条目与 manifest 一致");
            var downloaded = await CloudSaves.DownloadPackageAsync(client, paths, uploadedA, Log);
            var remoteManifest = PackageReader.ReadManifest(downloaded);
            var remoteEntries = PackageReader.ListEntryNames(downloaded);
            Console.WriteLine($"  远端 zip 条目数 = {remoteEntries.Count}，manifest entries = {remoteManifest?.Entries.Count}");
            Check("② 远端 manifest 可解析且实例正确", remoteManifest is not null && remoteManifest.InstanceId == instanceA,
                remoteManifest is null ? "解析失败" : $"instance={remoteManifest.InstanceId}");
            Check("② 远端条目与本地一致", remoteEntries.Count == entries.Count, $"{remoteEntries.Count} vs {entries.Count}");
            CloudSaves.RemoveTemp(downloaded);
            Console.WriteLine();

            // ---------- 5. 删本地存档 → 下载还原（规格 §3） ----------
            Section("5. 删本地存档 → 下载还原 → .bak- 留档");
            var localWorldOne = Path.Combine(a.GameDir(paths), "saves", WorldOne);
            DeleteDirIfExists(localWorldOne);
            Check("③ 已删除本地测试存档", !Directory.Exists(localWorldOne), localWorldOne);

            var restoreZip = await CloudSaves.DownloadPackageAsync(client, paths, uploadedA, Log);
            var allKeys = CloudKeys.All.Select(item => item.Key).ToArray();
            var first = PackageRestorer.Restore(paths, a, restoreZip, allKeys, null, Log);
            Console.WriteLine("  " + first.Summary);
            Check("③ 存档文件回位", File.Exists(Path.Combine(localWorldOne, "level.dat")), Path.Combine(localWorldOne, "level.dat"));
            Check("③ options.txt 回位", File.Exists(Path.Combine(a.Dir, "options.txt")), Path.Combine(a.Dir, "options.txt"));
            Check("③ 还原统计", first.Worlds == 2 && first.Files > 0, $"Worlds={first.Worlds} Files={first.Files}");

            var second = PackageRestorer.Restore(paths, a, restoreZip, allKeys, null, Log);
            Console.WriteLine("  " + second.Summary);
            maybeBak.AddRange(second.MovedAside);
            var bakDirs = Directory.GetDirectories(Path.Combine(a.GameDir(paths), "saves"), WorldOne + ".bak-*");
            Check("③ 冲突存档改名 .bak-yyyyMMdd-HHmmss", bakDirs.Length > 0, string.Join(", ", bakDirs.Select(Path.GetFileName)));
            Check("③ 覆盖文件有备份目录", second.BackupDir.Length > 0 && Directory.Exists(second.BackupDir), second.BackupDir);
            CloudSaves.RemoveTemp(restoreZip);
            Console.WriteLine();

            // ---------- 6. 两个实例互不覆盖（规格 §1） ----------
            Section("6. 第二个实例上传：远端两个子目录互不覆盖");
            var selectionB = new UploadSelection { Instance = b, PackageName = "selftest-b", Saves = true, Settings = true };
            var uploadedB = await CloudSaves.UploadPackageAsync(client, paths, remoteDir, selectionB, Log);
            Console.WriteLine($"  上传完成：{uploadedB.RemotePath}");
            var both = await CloudSaves.ListRemotePackagesAsync(client, remoteDir);
            var ids = both.Select(p => p.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
            Check("④ 远端两个整合包子目录", ids.Length == 2, string.Join(" + ", ids));
            Check("④ A 的包还在", both.Any(p => p.InstanceId == instanceA && p.FileName == "selftest-a.zip"), "selftest-a.zip");
            Check("④ B 的包独立", both.Any(p => p.InstanceId == instanceB && p.FileName == "selftest-b.zip"), "selftest-b.zip");
            Console.WriteLine();

            // ---------- 7. 清理 ----------
            Section("7. 清理 zz- 测试数据");
            DeleteDirIfExists(dirA);
            DeleteDirIfExists(dirB);
            foreach (var bak in maybeBak) DeleteDirIfExists(bak);
            await DeleteTreeAsync(client, remoteDir);
            CleanTmp(paths);
            var leftovers = await SafeListAsync(client, remoteDir);
            Check("清理：本地 zz- 实例已删", !Directory.Exists(dirA) && !Directory.Exists(dirB), "versions/zz-云存档A、zz-云存档B");
            Check("清理：远端测试目录已删", leftovers is null || leftovers.Count == 0, $"{remoteDir}/ → 不存在或为空");
            Check("清理：tmp 无残留包", !Directory.Exists(CloudSaves.TempDir(paths))
                || Directory.GetFiles(CloudSaves.TempDir(paths)).Length == 0, CloudSaves.TempDir(paths));
        }
        catch (Exception ex)
        {
            _failures += 1;
            Console.WriteLine();
            Console.WriteLine("[FAIL] 自测中断：" + ex);
        }

        Console.WriteLine();
        Console.WriteLine($"== 结果：{_passes} 项通过，{_failures} 项失败 ==");
        return _failures == 0 ? 0 : 1;
    }

    // ---------- 造数据 ----------

    private static InstanceInfo CreateInstance(CmcPaths paths, string id, string name)
    {
        var dir = Path.Combine(paths.VersionsDir, id);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "CMC"));
        File.WriteAllText(Path.Combine(dir, id + ".json"),
            "{\"id\":\"" + id + "\",\"inheritsFrom\":\"1.20.1\"}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "CMC", "instance.json"),
            "{\"name\":\"" + name + "\",\"mcVersion\":\"1.20.1\",\"loader\":{\"type\":\"fabric\",\"version\":\"0.15.0\"},\"isolation\":true}",
            new UTF8Encoding(false));
        return new InstanceInfo
        {
            Id = id,
            Dir = dir,
            Name = name,
            McVersion = "1.20.1",
            Loader = "fabric",
            LoaderVersion = "0.15.0",
            Isolated = true,
        };
    }

    private static void SeedInstance(CmcPaths paths, InstanceInfo instance, string[] worlds)
    {
        var saves = Path.Combine(instance.GameDir(paths), "saves");
        foreach (var world in worlds)
        {
            var dir = Path.Combine(saves, world);
            Directory.CreateDirectory(Path.Combine(dir, "region"));
            File.WriteAllBytes(Path.Combine(dir, "level.dat"), LevelDat(world));
            File.WriteAllBytes(Path.Combine(dir, "region", "r.0.0.mca"), new byte[4096]);
            // 模拟「游戏正在运行」：上传时应被跳过
            File.WriteAllText(Path.Combine(dir, "session.lock"), "locked-by-cloud2-selftest", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "levelname.txt"), world, new UTF8Encoding(false));
        }

        Write(instance.Dir, "options.txt", "fov:0.5\nrenderDistance:12\n");
        Write(instance.Dir, "servers.dat", "dummy servers.dat");
        Write(instance.Dir, "config/ftbquests/quests.id", "{}");
        Write(instance.Dir, "config/mod.toml", "# test config");
        Write(instance.Dir, "kubejs/server_scripts/selftest.js", "ServerEvents.loaded(e => {})");
        Write(instance.Dir, "XaeroWorldMap/" + worlds[0] + "/data.bin", "map-data");
        Write(instance.Dir, "screenshots/2026-12-03_01.00.00.png", "fake-png");
        Write(instance.Dir, "mods/zz-selftest-mod.jar", "fake-jar");
    }

    private static byte[] LevelDat(string levelName)
    {
        var data = new NbtCompound();
        data.Add("LevelName", new NbtString(levelName));
        data.Add("DataVersion", new NbtInt(3465));
        var root = new NbtCompound();
        root.Add("Data", data);
        return NbtIo.Write(root, gzip: true);
    }

    private static void Write(string root, string relative, string text)
    {
        var file = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, new UTF8Encoding(false));
    }

    // ---------- 远端清理 ----------

    private static async Task DeleteTreeAsync(ICloudTransport client, string dir)
    {
        IReadOnlyList<RemoteEntry> entries;
        try { entries = await client.ListAsync(dir); }
        catch (CloudTransportException ex) when (ex.StatusCode == 404) { return; }

        foreach (var entry in entries)
        {
            if (entry.IsDirectory) await DeleteTreeAsync(client, entry.RelativePath);
            else await client.DeleteAsync(entry.RelativePath);
        }

        try { await client.DeleteAsync(dir); }
        catch (CloudTransportException ex) when (ex.StatusCode == 404) { /* 已没了 */ }
    }

    private static async Task<bool> CollectionExistsAsync(ICloudTransport client, string dir)
    {
        try
        {
            await client.ListAsync(dir);
            return true;
        }
        catch (CloudTransportException ex) when (ex.StatusCode == 404)
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<RemoteEntry>?> SafeListAsync(ICloudTransport client, string dir)
    {
        try { return await client.ListAsync(dir); }
        catch (CloudTransportException ex) when (ex.StatusCode == 404) { return null; }
    }

    private static void DeleteDirIfExists(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  (清理 {dir} 失败：{ex.Message}，稍后手动删)");
        }
    }

    private static void CleanTmp(CmcPaths paths)
    {
        var dir = CloudSaves.TempDir(paths);
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.GetFiles(dir)) CloudSaves.RemoveTemp(file);
    }

    // ---------- 输出 ----------

    private static void Log(string message) => Console.WriteLine("  · " + message);

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine("-- " + title + " --");
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) _passes += 1;
        else _failures += 1;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} —— {detail}");
    }

    /// <summary>同一份输出写两处：控制台（可能被管道按 GBK 显示）+ UTF-8 报告文件。</summary>
    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _first;
        private readonly TextWriter _second;

        public TeeWriter(TextWriter first, TextWriter second)
        {
            _first = first;
            _second = second;
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            _first.Write(value);
            _second.Write(value);
        }

        public override void Write(string? value)
        {
            _first.Write(value);
            _second.Write(value);
        }

        public override void WriteLine(string? value)
        {
            _first.WriteLine(value);
            _second.WriteLine(value);
        }

        public override void Flush()
        {
            _first.Flush();
            _second.Flush();
        }
    }
}
