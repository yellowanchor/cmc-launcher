using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Install;

/// <summary>支持的加载器类型（原版也放进来，UI 只用一个下拉）。</summary>
public enum LoaderKind
{
    Vanilla,
    Fabric,
    Quilt,
    Forge,
    NeoForge,
}

public static class LoaderKinds
{
    public static readonly LoaderKind[] All =
    {
        LoaderKind.Vanilla, LoaderKind.Fabric, LoaderKind.Quilt, LoaderKind.Forge, LoaderKind.NeoForge,
    };

    public static string Id(LoaderKind kind) => kind switch
    {
        LoaderKind.Vanilla => "vanilla",
        LoaderKind.Fabric => "fabric",
        LoaderKind.Quilt => "quilt",
        LoaderKind.Forge => "forge",
        LoaderKind.NeoForge => "neoforge",
        _ => "vanilla",
    };

    public static string Label(LoaderKind kind) => kind switch
    {
        LoaderKind.Vanilla => "原版",
        LoaderKind.Fabric => "Fabric",
        LoaderKind.Quilt => "Quilt",
        LoaderKind.Forge => "Forge",
        LoaderKind.NeoForge => "NeoForge",
        _ => "原版",
    };

    public static LoaderKind Parse(string? id)
    {
        var text = (id ?? string.Empty).Trim().ToLowerInvariant();
        return text switch
        {
            "fabric" => LoaderKind.Fabric,
            "quilt" => LoaderKind.Quilt,
            "forge" => LoaderKind.Forge,
            "neoforge" => LoaderKind.NeoForge,
            _ => LoaderKind.Vanilla,
        };
    }
}

/// <summary>一个加载器版本。</summary>
public sealed record LoaderVersionInfo(
    string Version,
    bool Stable,
    string ReleasedAt = "",
    bool Recommended = false,
    string? Display = null)
{
    /// <summary>界面上展示的版本号（NeoForge 1.20.1 的 maven 版本写作 1.20.1-47.x，展示只留 47.x）。</summary>
    public string DisplayText => string.IsNullOrEmpty(Display) ? Version : Display!;

    public string Label =>
        DisplayText + (Recommended ? "（推荐）" : Stable ? string.Empty : "（测试版）");
}

/// <summary>
/// 加载器版本列表与安装（对应旧版 <c>src/main/core/loader.ts</c> + <c>install.ts:installLoader</c> + <c>forge.ts</c>）。
/// </summary>
public sealed class LoaderInstaller
{
    private static readonly Regex VersionTag = new(@"<version>([^<]+)</version>", RegexOptions.Compiled);
    private static readonly Regex PromotionsKey = new(@"^(\d+\.\d+(?:\.\d+)?)-(recommended|latest)$", RegexOptions.Compiled);

    private readonly CmcPaths _paths;
    private readonly Downloader _downloader;
    private readonly SettingsStore _settings;
    private readonly Action<string> _log;
    private readonly VanillaInstaller _vanilla;

    public LoaderInstaller(CmcPaths paths, Downloader downloader, SettingsStore settings, Action<string> log)
    {
        _paths = paths;
        _downloader = downloader;
        _settings = settings;
        // 日志分流：加载器安装行落「下载日志」，同时保留 UI 回调。
        var sink = log ?? (_ => { });
        _log = message =>
        {
            AppLog.Write(LogCategory.Download, message);
            sink(message);
        };
        // 传给 VanillaInstaller 的是「未包装」的 sink：它内部也会包一层下载日志，避免同一行写两份。
        _vanilla = new VanillaInstaller(paths, downloader, sink);
    }

    // ===================== 列表 =====================

    /// <summary>取某个原版版本可用的加载器版本（新的排前面）。</summary>
    public async Task<List<LoaderVersionInfo>> ListAsync(LoaderKind kind, string mcVersion, CancellationToken ct = default)
    {
        switch (kind)
        {
            case LoaderKind.Fabric:
            {
                var json = await _downloader.GetJsonAsync($"{DownloadUrls.FabricMeta}/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}", ct)
                    .ConfigureAwait(false);
                var list = new List<LoaderVersionInfo>();
                if (json is JsonArray entries)
                {
                    foreach (var entry in entries)
                    {
                        if (entry?["loader"] is not JsonObject loader) continue;
                        var version = RuleMatcher.ReadString(loader["version"]);
                        if (version.Length == 0) continue;
                        var stable = loader["stable"] is not JsonValue value || !value.TryGetValue<bool>(out var flag) || flag;
                        list.Add(new LoaderVersionInfo(version, stable));
                    }
                }
                return Sort(list);
            }

            case LoaderKind.Quilt:
            {
                var installerOk = await HasQuiltInstallerAsync(ct).ConfigureAwait(false);
                if (!installerOk)
                {
                    throw new IOException("Quilt 官方安装器元数据暂时取不到，暂时无法安装 Quilt");
                }

                var json = await _downloader.GetJsonAsync($"{DownloadUrls.QuiltMeta}/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}", ct)
                    .ConfigureAwait(false);
                var list = new List<LoaderVersionInfo>();
                if (json is JsonArray entries)
                {
                    foreach (var entry in entries)
                    {
                        if (entry?["loader"] is not JsonObject loader) continue;
                        var version = RuleMatcher.ReadString(loader["version"]);
                        if (version.Length == 0) continue;
                        var stable = !Regex.IsMatch(version, "-(beta|pre|rc)", RegexOptions.IgnoreCase);
                        list.Add(new LoaderVersionInfo(version, stable));
                    }
                }
                return Sort(list);
            }

            case LoaderKind.Forge:
            {
                var versions = await MavenVersionsAsync(
                    new[]
                    {
                        $"{DownloadUrls.Bmclapi}/maven/net/minecraftforge/forge/maven-metadata.xml",
                        $"{DownloadUrls.ForgeMaven}/net/minecraftforge/forge/maven-metadata.xml",
                    }, ct).ConfigureAwait(false);

                var recommended = await ForgeRecommendedAsync(mcVersion, ct).ConfigureAwait(false);
                var prefix = mcVersion + "-";
                var list = versions
                    .Where(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(v => v.Substring(prefix.Length))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(v => new LoaderVersionInfo(
                        v,
                        !Regex.IsMatch(v, "(beta|alpha|pre|rc)", RegexOptions.IgnoreCase),
                        Recommended: string.Equals(v, recommended.Recommended, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                // 统一「新版本在前」，推荐版只打标记（默认选中第一个 = 最新版）
                return Sort(list);
            }

            case LoaderKind.NeoForge:
            {
                // NeoForge 从 1.20.2 开始用 net.neoforged:neoforge（版本号 20.2.x 起）；
                // 1.20.1 时期的产物还在 net.neoforged:forge 里，版本号写作 1.20.1-47.1.x。
                var legacy = IsLegacyNeoForge(mcVersion);
                var artifact = legacy ? "forge" : "neoforge";
                var versions = await MavenVersionsAsync(
                    new[]
                    {
                        $"{DownloadUrls.Bmclapi}/maven/net/neoforged/{artifact}/maven-metadata.xml",
                        $"{DownloadUrls.NeoForgeMaven}/net/neoforged/{artifact}/maven-metadata.xml",
                    }, ct).ConfigureAwait(false);

                if (legacy)
                {
                    var legacyPrefix = mcVersion + "-";
                    var legacyList = versions
                        .Where(v => v.StartsWith(legacyPrefix + "47.", StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(v => new LoaderVersionInfo(
                            v,
                            !Regex.IsMatch(v, "(beta|alpha|pre|rc)", RegexOptions.IgnoreCase),
                            Display: v.Substring(legacyPrefix.Length)))
                        .ToList();
                    return Sort(legacyList);
                }

                var prefix = NeoForgePrefix(mcVersion);
                var sorted = versions
                    .Where(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(v => new LoaderVersionInfo(v, !v.Contains("-beta", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                return Sort(sorted);
            }

            default:
                return new List<LoaderVersionInfo>();
        }
    }

    /// <summary>Fabric / Quilt 安装器版本（只用于界面展示，profile/json 不需要它）。</summary>
    public async Task<string> LatestInstallerVersionAsync(LoaderKind kind, CancellationToken ct = default)
    {
        var baseUrl = kind == LoaderKind.Fabric
            ? $"{DownloadUrls.FabricMeta}/v2/versions/installer"
            : $"{DownloadUrls.QuiltMeta}/v3/versions/installer";

        try
        {
            var json = await _downloader.GetJsonAsync(baseUrl, ct).ConfigureAwait(false);
            if (json is JsonArray array)
            {
                foreach (var item in array)
                {
                    var version = RuleMatcher.ReadString(item?["version"]);
                    if (version.Length > 0) return version;
                }
            }
        }
        catch
        {
            // 安装器版本只是装饰信息，拿不到不影响安装
        }
        return string.Empty;
    }

    private async Task<bool> HasQuiltInstallerAsync(CancellationToken ct)
    {
        try
        {
            var json = await _downloader.GetJsonAsync($"{DownloadUrls.QuiltMeta}/v3/versions/installer", ct).ConfigureAwait(false);
            return json is JsonArray array && array.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static List<LoaderVersionInfo> Sort(List<LoaderVersionInfo> list) =>
        list.OrderByDescending(v => v.Stable)
            .ThenByDescending(v => VersionKey(v.Version))
            .ToList();

    /// <summary>把 1.2.10 这类版本号变成可比较的整数序列（10 &gt; 9）。</summary>
    private static long VersionKey(string version)
    {
        long key = 0;
        foreach (var part in version.Split('.', '-', '+'))
        {
            if (!int.TryParse(part, out var number)) continue;
            key = key * 1000 + Math.Min(number, 999);
        }
        return key;
    }

    /// <summary>1.20.1 的 NeoForge 产物在 net.neoforged:forge 下，版本号带 mc 前缀。</summary>
    private static bool IsLegacyNeoForge(string mcVersion) =>
        mcVersion.StartsWith("1.20.1", StringComparison.OrdinalIgnoreCase);

    private static string NeoForgePrefix(string mcVersion)
    {
        // NeoForge 1.20.1 是 Forge 47.x 的直系分支，版本号不跟 mc 走
        if (mcVersion == "1.20.1") return "47.";

        var parts = mcVersion.Split('.');
        if (parts.Length >= 3 && int.TryParse(parts[1], out var minor) && int.TryParse(parts[2], out var patch))
        {
            return $"{minor}.{patch}.";
        }
        return mcVersion;
    }

    // ===================== 安装 =====================

    public async Task<InstallResult> InstallAsync(
        LoaderKind kind,
        string mcVersion,
        string loaderVersion,
        string? versionName,
        bool downloadAssets,
        Action<InstallProgress>? report,
        CancellationToken ct = default)
    {
        switch (kind)
        {
            case LoaderKind.Vanilla:
            {
                var id = Fs.UniqueVersionId(_paths, string.IsNullOrWhiteSpace(versionName) ? mcVersion : versionName!);
                return await _vanilla.InstallAsync(new InstallRequest
                {
                    VersionId = id,
                    SourceVersion = mcVersion,
                    McVersion = mcVersion,
                    DisplayName = versionName,
                    DownloadAssets = downloadAssets,
                }, report, ct).ConfigureAwait(false);
            }

            case LoaderKind.Fabric:
            case LoaderKind.Quilt:
                return await InstallModLoaderProfileAsync(kind, mcVersion, loaderVersion, versionName, downloadAssets, report, ct)
                    .ConfigureAwait(false);

            default:
                return await InstallForgeLikeAsync(kind, mcVersion, loaderVersion, versionName, downloadAssets, report, ct)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>Fabric / Quilt：下载 profile json 直接当版本 json，再补齐客户端与库。</summary>
    private async Task<InstallResult> InstallModLoaderProfileAsync(
        LoaderKind kind,
        string mcVersion,
        string loaderVersion,
        string? versionName,
        bool downloadAssets,
        Action<InstallProgress>? report,
        CancellationToken ct)
    {
        var progress = report ?? (_ => { });
        var loaderId = LoaderKinds.Id(kind);
        // NeoForge 1.20.1 的 maven 版本号自带 mc 前缀（1.20.1-47.x），目录名里没必要重复
        var nameVersion = loaderVersion.StartsWith(mcVersion + "-", StringComparison.OrdinalIgnoreCase)
            ? loaderVersion.Substring(mcVersion.Length + 1)
            : loaderVersion;
        var defaultName = $"{mcVersion}-{loaderId}-{nameVersion}";
        var id = Fs.UniqueVersionId(_paths, string.IsNullOrWhiteSpace(versionName) ? defaultName : versionName!);

        progress(new InstallProgress { Phase = "version", Done = 0, Total = 1, Current = $"获取 {LoaderKinds.Label(kind)} 配置" });

        // 父版本 json 必须先落地：加载器 json 里的 inheritsFrom 要靠它解析
        var manifest = await VersionMeta.LoadManifestAsync(_downloader, _paths, false, ct).ConfigureAwait(false);
        await VersionMeta.GetJsonAsync(_downloader, _paths, mcVersion, manifest, ct).ConfigureAwait(false);

        var profile = await BuildLoaderProfileAsync(kind, mcVersion, loaderVersion, ct).ConfigureAwait(false);
        profile["id"] = id;

        Fs.WriteJson(VersionMeta.JsonPath(_paths, id), profile);
        _log($"写入 versions/{id}/{id}.json（{LoaderKinds.Label(kind)} {loaderVersion}，inheritsFrom={mcVersion}）");

        var result = await _vanilla.InstallAsync(new InstallRequest
        {
            VersionId = id,
            SourceVersion = id,
            McVersion = mcVersion,
            DisplayName = string.IsNullOrWhiteSpace(versionName) ? id : versionName,
            WriteVersionJson = false,
            DownloadAssets = downloadAssets,
            LoaderType = loaderId,
            LoaderVersion = loaderVersion,
        }, progress, ct).ConfigureAwait(false);

        Verify(id, mcVersion, kind);
        return result;
    }

    private async Task<JsonObject> BuildLoaderProfileAsync(LoaderKind kind, string mcVersion, string loaderVersion, CancellationToken ct)
    {
        var mc = Uri.EscapeDataString(mcVersion);
        var version = Uri.EscapeDataString(loaderVersion);

        if (kind == LoaderKind.Fabric)
        {
            var url = $"{DownloadUrls.FabricMeta}/v2/versions/loader/{mc}/{version}/profile/json";
            if (await _downloader.GetJsonAsync(url, ct).ConfigureAwait(false) is JsonObject fabric)
            {
                return fabric;
            }
            throw new IOException("Fabric 返回的 profile/json 不是 JSON 对象");
        }

        // Quilt：优先用官方 profile/json，拿不到就按 loader 元数据自己拼
        try
        {
            var url = $"{DownloadUrls.QuiltMeta}/v3/versions/loader/{mc}/{version}/profile/json";
            if (await _downloader.GetJsonAsync(url, ct).ConfigureAwait(false) is JsonObject quilt) return quilt;
        }
        catch (Exception error)
        {
            _log($"Quilt profile/json 不可用（{error.Message}），改用元数据拼装");
        }

        var meta = await _downloader.GetJsonAsync($"{DownloadUrls.QuiltMeta}/v3/versions/loader/{mc}/{version}", ct).ConfigureAwait(false);
        var libraries = new JsonArray();
        if (meta["libraries"] is JsonArray array)
        {
            foreach (var item in array)
            {
                string name;
                string url;
                if (item is JsonValue single && single.TryGetValue<string>(out var text))
                {
                    name = text;
                    url = string.Empty;
                }
                else if (item is JsonObject libraryObject)
                {
                    name = RuleMatcher.ReadString(libraryObject["name"]);
                    url = RuleMatcher.ReadString(libraryObject["url"]);
                }
                else
                {
                    continue;
                }

                if (name.Length == 0) continue;
                var library = new JsonObject { ["name"] = name };
                if (url.Length > 0) library["url"] = url;
                libraries.Add(library);
            }
        }

        return new JsonObject
        {
            ["id"] = $"{mcVersion}-quilt-{loaderVersion}",
            ["inheritsFrom"] = mcVersion,
            ["mainClass"] = "org.quiltmc.loader.impl.launch.knot.KnotClient",
            ["libraries"] = libraries,
            ["arguments"] = new JsonObject { ["game"] = new JsonArray(), ["jvm"] = new JsonArray() },
        };
    }

    /// <summary>Forge / NeoForge：下载 installer jar，调 java --installClient，再补齐文件。</summary>
    private async Task<InstallResult> InstallForgeLikeAsync(
        LoaderKind kind,
        string mcVersion,
        string loaderVersion,
        string? versionName,
        bool downloadAssets,
        Action<InstallProgress>? report,
        CancellationToken ct)
    {
        var progress = report ?? (_ => { });

        progress(new InstallProgress { Phase = "installer", Done = 0, Total = 1, Current = "准备安装器" });

        var (file, urls) = InstallerSource(kind, mcVersion, loaderVersion);
        var dir = Path.Combine(_paths.DataDir, "tmp", "installers");
        Fs.EnsureDir(dir);
        var installerPath = Path.Combine(dir, file);

        _log($"下载安装器：{file}");
        await _downloader.DownloadAsync(
            new DownloadItem(urls, installerPath, null, null, file),
            null,
            ct).ConfigureAwait(false);
        _log($"安装器已就绪：{installerPath}（{Humanize.Bytes(new FileInfo(installerPath).Length)}）");

        // Forge/NeoForge 安装器用自己的 HttpURLConnection 下载库，不认启动器镜像；
        // 国内直连 maven.neoforged.net 常 connect timeout（安装器退出码 1）。
        // 这里先用带 BMCLAPI 镜像的下载器把库补齐，安装器就会跳过网络请求。
        progress(new InstallProgress { Phase = "installer", Done = 0, Total = 1, Current = "预下载安装器依赖" });
        try
        {
            await InstallerPrelude.PrefetchAsync(_paths, _downloader, installerPath, _log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            _log($"安装器预热失败（不影响继续尝试安装）：{error.Message}");
        }

        var installerSettings = CmcSettings.Load(_paths);
        var requiredJava = JavaRuntime.GuessJavaMajor(mcVersion);
        var java = JavaRuntime.ChooseBest(_paths, installerSettings, requiredJava, null, _log)
                   ?? JavaRuntime.Find(_paths, installerSettings)
                   ?? throw new InvalidOperationException(
                       $"没有找到 Java 运行时，无法运行 {LoaderKinds.Label(kind)} 安装器。请在设置里指定 java.exe 路径。");

        progress(new InstallProgress { Phase = "installer", Done = 0, Total = 1, Current = "运行安装器" });

        EnsureLauncherProfiles();
        var before = ListVersionDirs();

        // 安装器会在 java.io.tmpdir 里建临时目录做反混淆：默认的 %TEMP% 在
        // 低完整性/受限账户下常常不可写（AccessDeniedException），统一改到 CMC/tmp。
        var javaTmp = Path.Combine(_paths.DataDir, "tmp", "installer-java");
        Directory.CreateDirectory(javaTmp);
        _log($"调起安装器：{java.Display} -Djava.io.tmpdir={javaTmp} -jar {file} --installClient {_paths.GameDir}");

        var run = await JavaRuntime.RunAsync(
            java.Path,
            new[]
            {
                $"-Djava.io.tmpdir={javaTmp}",
                // 重定向管道时 Java 默认用系统编码（GBK）输出，这里强制 UTF-8，否则中文路径会乱码。
                // JDK 17 认 file.encoding，JDK 18+ 认 stdout.encoding，两套都带上。
                "-Dfile.encoding=UTF-8",
                "-Dstdout.encoding=UTF-8",
                "-Dstderr.encoding=UTF-8",
                "-Dsun.stdout.encoding=UTF-8",
                "-Dsun.stderr.encoding=UTF-8",
                "-jar",
                installerPath,
                "--installClient",
                _paths.GameDir,
            },
            _paths.GameDir,
            line => _log("[installer] " + line),
            ct,
            TimeSpan.FromMinutes(20)).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        if (run.TimedOut)
        {
            throw new IOException($"{LoaderKinds.Label(kind)} 安装器超时（超过 20 分钟），已终止");
        }

        if (run.ExitCode != 0)
        {
            throw new IOException(ExplainFailure(kind, run));
        }

        var installedId = DetectInstalledVersion(before, mcVersion, kind)
                          ?? throw new IOException(
                              $"{LoaderKinds.Label(kind)} 安装器报告成功，但没有找到新的版本目录。安装器输出：{run.LastLine}");

        var desired = Fs.SanitizeName(string.IsNullOrWhiteSpace(versionName) ? installedId : versionName!);
        if (!string.Equals(desired, installedId, StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(Path.Combine(_paths.VersionsDir, desired)))
        {
            var from = Path.Combine(_paths.VersionsDir, installedId);
            var to = Path.Combine(_paths.VersionsDir, desired);
            try
            {
                Directory.Move(from, to);
                var jsonFrom = Path.Combine(to, installedId + ".json");
                var jsonTo = Path.Combine(to, desired + ".json");
                if (File.Exists(jsonFrom)) File.Move(jsonFrom, jsonTo);
                if (File.Exists(jsonTo))
                {
                    if (Fs.TryReadJson(jsonTo) is JsonObject renamed)
                    {
                        renamed["id"] = desired;
                        Fs.WriteJson(jsonTo, renamed);
                    }
                }
                installedId = desired;
                _log($"版本目录已重命名为 {desired}");
            }
            catch (Exception error)
            {
                _log($"重命名版本目录失败（继续用 {installedId}）：{error.Message}");
            }
        }

        var result = await _vanilla.InstallAsync(new InstallRequest
        {
            VersionId = installedId,
            SourceVersion = installedId,
            McVersion = mcVersion,
            DisplayName = string.IsNullOrWhiteSpace(versionName) ? installedId : versionName,
            WriteVersionJson = false,
            DownloadAssets = downloadAssets,
            LoaderType = LoaderKinds.Id(kind),
            LoaderVersion = loaderVersion,
        }, progress, ct).ConfigureAwait(false);

        Verify(installedId, mcVersion, kind);
        return result;
    }

    private (string File, string[] Urls) InstallerSource(LoaderKind kind, string mcVersion, string loaderVersion)
    {
        if (kind == LoaderKind.Forge)
        {
            var combined = $"{mcVersion}-{loaderVersion}";
            var path = $"net/minecraftforge/forge/{combined}/forge-{combined}-installer.jar";
            return ($"forge-{combined}-installer.jar", new[]
            {
                $"{DownloadUrls.Bmclapi}/maven/{path}",
                $"{DownloadUrls.ForgeMaven}/{path}",
            });
        }

        if (loaderVersion.StartsWith(mcVersion + "-", StringComparison.OrdinalIgnoreCase))
        {
            // 1.20.1 时期的 NeoForge 安装器：net/neoforged/forge/1.20.1-47.x/forge-1.20.1-47.x-installer.jar
            var legacyPath = $"net/neoforged/forge/{loaderVersion}/forge-{loaderVersion}-installer.jar";
            return ($"neoforge-{loaderVersion}-installer.jar", new[]
            {
                $"{DownloadUrls.Bmclapi}/maven/{legacyPath}",
                $"{DownloadUrls.NeoForgeMaven}/{legacyPath}",
            });
        }

        var neoPath = $"net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
        return ($"neoforge-{loaderVersion}-installer.jar", new[]
        {
            $"{DownloadUrls.Bmclapi}/maven/{neoPath}",
            $"{DownloadUrls.NeoForgeMaven}/{neoPath}",
        });
    }

    private void EnsureLauncherProfiles()
    {
        var file = Path.Combine(_paths.GameDir, "launcher_profiles.json");
        if (File.Exists(file)) return;
        Fs.EnsureDir(_paths.GameDir);
        Fs.WriteJson(file, new JsonObject
        {
            ["profiles"] = new JsonObject(),
            ["settings"] = new JsonObject(),
            ["version"] = 3,
        });
        _log("已创建 launcher_profiles.json（安装器必需）");
    }

    private HashSet<string> ListVersionDirs()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_paths.VersionsDir)) return set;
        foreach (var dir in Directory.EnumerateDirectories(_paths.VersionsDir))
        {
            set.Add(Path.GetFileName(dir));
        }
        return set;
    }

    /// <summary>安装器装完后找它新建的版本目录。</summary>
    private string? DetectInstalledVersion(HashSet<string> before, string mcVersion, LoaderKind kind)
    {
        var all = ListVersionDirs().ToList();

        bool Match(string dir) =>
            VersionMeta.ReadLocal(_paths, dir)?["inheritsFrom"] is JsonValue value
            && value.TryGetValue<string>(out var parent)
            && string.Equals(parent, mcVersion, StringComparison.OrdinalIgnoreCase);

        // 1) 首选安装器新建的目录（继承自目标 MC 版本）。
        foreach (var dir in all.Where(d => !before.Contains(d)))
        {
            if (Match(dir))
            {
                _log($"安装器新建版本目录：{dir}");
                return dir;
            }
        }

        // 2) 安装器复用了已存在的目录（重装/升级）：退化成「按加载器名 + 继承版本」匹配。
        //    注意 NeoForge 的目录名形如 neoforge-21.1.228，**不含** MC 版本号（21.1.1≠1.21.1），
        //    所以这里不能再要求目录名包含 mcVersion。
        var label = LoaderKinds.Label(kind).ToLowerInvariant();
        var reused = all
            .Where(d => d.Contains(label, StringComparison.OrdinalIgnoreCase))
            .Where(d => kind != LoaderKind.Forge || !d.Contains("neoforge", StringComparison.OrdinalIgnoreCase))
            .Where(Match)
            .Select(dir => (Dir: dir, Time: SafeWriteTime(Path.Combine(_paths.VersionsDir, dir))))
            .OrderByDescending(item => item.Time)
            .Select(item => item.Dir)
            .FirstOrDefault();

        if (reused is not null)
        {
            _log($"安装器复用了已有版本目录：{reused}");
        }

        return reused;
    }

    private static DateTime SafeWriteTime(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetLastWriteTime(path) : DateTime.MinValue;
        }
        catch (IOException)
        {
            return DateTime.MinValue;
        }
    }

    private static string ExplainFailure(LoaderKind kind, JavaRuntime.RunResult run)
    {
        var text = run.Tail;
        var label = LoaderKinds.Label(kind);

        if (text.Contains("AccessDeniedException", StringComparison.OrdinalIgnoreCase))
            return $"{label} 安装器失败：没有写权限（检查 .minecraft 目录是否被占用或只读）";
        if (text.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase))
            return $"{label} 安装器失败：Java 版本不匹配（Forge 1.18+ 需要 Java 17）";
        if (text.Contains("UnknownHostException", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Connect timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SocketTimeoutException", StringComparison.OrdinalIgnoreCase))
            return $"{label} 安装器失败：连不上下载服务器（可在设置里切换下载源或检查网络）";
        if (text.Contains("There is no Minecraft launcher profile", StringComparison.OrdinalIgnoreCase))
            return $"{label} 安装器失败：缺少 launcher_profiles.json";

        return $"{label} 安装器退出码 {run.ExitCode}：{(run.LastLine.Length > 0 ? run.LastLine : "没有输出")}";
    }

    // ===================== 校验 =====================

    /// <summary>安装后校验：json 存在 + inheritsFrom 指向原版 + VersionScanner 扫得到。</summary>
    public (bool Ok, string Message) Verify(string versionId, string mcVersion, LoaderKind kind)
    {
        var jsonPath = VersionMeta.JsonPath(_paths, versionId);
        if (!File.Exists(jsonPath))
        {
            var message = $"校验失败：versions/{versionId}/{versionId}.json 不存在";
            _log(message);
            return (false, message);
        }

        var json = Fs.TryReadJson(jsonPath);
        if (json is null)
        {
            var message = $"校验失败：versions/{versionId}/{versionId}.json 无法解析";
            _log(message);
            return (false, message);
        }

        var parent = RuleMatcher.ReadString(json["inheritsFrom"]);
        if (kind != LoaderKind.Vanilla && !string.Equals(parent, mcVersion, StringComparison.OrdinalIgnoreCase))
        {
            var message = $"校验失败：inheritsFrom = {(parent.Length == 0 ? "(空)" : parent)}，期望 {mcVersion}";
            _log(message);
            return (false, message);
        }

        var instance = VersionScanner.Scan(_paths).FirstOrDefault(i => string.Equals(i.Id, versionId, StringComparison.OrdinalIgnoreCase));
        if (instance is null)
        {
            var message = "校验失败：版本扫描不到（检查 versions 目录权限）";
            _log(message);
            return (false, message);
        }

        var expectedLoader = LoaderKinds.Id(kind);
        if (kind != LoaderKind.Vanilla
            && !string.Equals(instance.Loader, expectedLoader, StringComparison.OrdinalIgnoreCase))
        {
            var message = $"校验失败：扫描出的加载器是 {instance.Loader}，期望 {expectedLoader}";
            _log(message);
            return (false, message);
        }

        var summary = $"校验通过：{versionId}（loader={instance.Loader}，mcVersion={instance.McVersion}，inheritsFrom={parent}）";
        _log(summary);
        return (true, summary);
    }

    // ===================== maven 元数据 =====================

    private async Task<List<string>> MavenVersionsAsync(string[] urls, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var url in urls)
        {
            try
            {
                var text = await _downloader.GetTextAsync(url, ct).ConfigureAwait(false);
                var versions = VersionTag.Matches(text).Select(m => m.Groups[1].Value.Trim())
                    .Where(v => v.Length > 0)
                    .ToList();
                if (versions.Count > 0) return versions;
            }
            catch (Exception error)
            {
                last = error;
            }
        }

        throw new IOException($"取加载器版本列表失败：{last?.Message ?? "maven 元数据是空的"}");
    }

    private async Task<(string Recommended, string Latest)> ForgeRecommendedAsync(string mcVersion, CancellationToken ct)
    {
        try
        {
            var json = await _downloader.GetJsonAsync(DownloadUrls.ForgePromotions, ct).ConfigureAwait(false);
            if (json?["promos"] is JsonObject promos)
            {
                var recommended = RuleMatcher.ReadString(promos[$"{mcVersion}-recommended"]);
                var latest = RuleMatcher.ReadString(promos[$"{mcVersion}-latest"]);
                if (recommended.Length > 0 || latest.Length > 0) return (recommended, latest);
            }
        }
        catch
        {
            // promotions.json 拿不到就只靠 maven 列表
        }
        return (string.Empty, string.Empty);
    }
}
