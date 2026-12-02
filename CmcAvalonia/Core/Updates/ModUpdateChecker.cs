using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Mods;

namespace CmcAvalonia.Core.Updates;

/// <summary>一个 Mod 的更新检查结果。</summary>
public sealed class ModUpdateItem
{
    public required string Title { get; init; }
    public required string FileName { get; init; }
    public required string FilePath { get; init; }
    public required string CurrentVersion { get; init; }

    /// <summary>可更新 / 已最新 / 无法定位。</summary>
    public string Status { get; set; } = "无法定位";

    public string LatestVersion { get; set; } = "";
    public string Loader { get; set; } = "";
    public string? ProjectId { get; set; }
    public string? Slug { get; set; }
    public string? VersionId { get; set; }
    public string? DownloadUrl { get; set; }
    public string? NewFileName { get; set; }
    public string Remark { get; set; } = "";

    public bool CanUpdate => Status == "可更新" && !string.IsNullOrWhiteSpace(DownloadUrl);

    public string VersionText
    {
        get
        {
            var current = string.IsNullOrWhiteSpace(CurrentVersion) ? "—" : CurrentVersion;
            return string.IsNullOrWhiteSpace(LatestVersion) ? current : $"{current} → {LatestVersion}";
        }
    }

    public string StatusLabel => Status switch
    {
        "可更新" => "可更新",
        "已最新" => "已最新",
        _ => "无法定位来源",
    };

    /// <summary>状态颜色（结果列表直接绑 Foreground）。</summary>
    public string StatusColor => Status switch
    {
        "可更新" => "#F6C177",
        "已最新" => "#3DD68C",
        _ => "#F87171",
    };

    public string DetailText => string.IsNullOrWhiteSpace(Remark)
        ? $"{FileName} · {Loader}"
        : $"{FileName} · {Loader} · {Remark}";
}

/// <summary>一次「检查更新」的汇总。</summary>
public sealed class ModUpdateReport
{
    public DateTime CheckedAt { get; init; } = DateTime.Now;
    public string McVersion { get; init; } = "";
    public string Loader { get; init; } = "";
    public int Total { get; set; }
    public List<ModUpdateItem> Items { get; } = new();
    public string? Error { get; set; }
    public bool UsedFallback { get; set; }

    public int UpdateCount => Items.Count(x => x.Status == "可更新");
    public int LatestCount => Items.Count(x => x.Status == "已最新");
    public int UnknownCount => Items.Count(x => x.Status == "无法定位");

    public string Summary => Total == 0
        ? "没有可检查的 Mod"
        : $"检查 {Total} 个 Mod：可更新 {UpdateCount} · 已最新 {LatestCount} · 无法定位 {UnknownCount}";
}

/// <summary>「全部更新」的执行结果。</summary>
public sealed class ModApplyResult
{
    public int Updated { get; set; }
    public List<(string File, string Reason)> Failed { get; } = new();
    public string? BackupDir { get; set; }

    public string Summary => Updated == 0 && Failed.Count == 0
        ? "没有需要更新的 Mod"
        : $"已更新 {Updated} 个 Mod" + (Failed.Count == 0 ? "" : $"，失败 {Failed.Count} 个") +
          (BackupDir is null ? "" : $"，旧文件备份在 {BackupDir}");
}

/// <summary>
/// Mod 更新检查（Modrinth）。批量端点是 POST /v2/version_files/update；
/// 该端点历史上会 500，所以失败时回退到逐项目 /v2/project/{id}/version。
/// </summary>
public sealed class ModUpdateChecker
{
    private const string BaseUrl = "https://api.modrinth.com/v2";
    private const string BackupFolder = ".cmc-backup";

    private static readonly HttpClient Http = CreateClient();

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;

    public ModUpdateChecker(CmcPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("cmc-avalonia/0.2 (Minecraft launcher)");
        return client;
    }

    /// <summary>实例的加载器标签（Modrinth 用 fabric / forge / neoforge / quilt）。</summary>
    public static string LoaderTag(InstanceInfo instance)
    {
        var raw = (instance.Loader ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "fabric" => "fabric",
            "quilt" => "quilt",
            "forge" => "forge",
            "neoforge" => "neoforge",
            _ => "fabric",
        };
    }

    public static string LoaderLabel(InstanceInfo instance)
    {
        var tag = LoaderTag(instance);
        return tag switch
        {
            "fabric" => "Fabric",
            "quilt" => "Quilt",
            "forge" => "Forge",
            "neoforge" => "NeoForge",
            _ => tag,
        };
    }

    // ===================== 检查 =====================

    public async Task<ModUpdateReport> CheckAsync(InstanceInfo instance, IProgress<string>? progress, CancellationToken ct)
    {
        var loader = LoaderTag(instance);
        var report = new ModUpdateReport
        {
            McVersion = instance.McVersion ?? string.Empty,
            Loader = LoaderLabel(instance),
        };

        var mods = new List<ModEntry>();
        try
        {
            mods = ModManager.Scan(instance, _paths).Where(m => m.Enabled).ToList();
        }
        catch (Exception error)
        {
            report.Error = "读取 mods 目录失败：" + error.Message;
            return report;
        }

        report.Total = mods.Count;
        if (mods.Count == 0)
        {
            _log("检查更新：这个实例没有已启用的 Mod。");
            return report;
        }

        var journal = LoadJournal(instance);
        var hashes = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        var items = new Dictionary<string, ModUpdateItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            var sha1 = TrySha1(mod.FilePath);
            var (projectId, slug, installedVersionId) = LookupJournal(journal, mod);
            var item = new ModUpdateItem
            {
                Title = mod.Title,
                FileName = mod.FileName,
                FilePath = mod.FilePath,
                CurrentVersion = mod.Version,
                Loader = LoaderLabel(instance),
            };
            item.ProjectId = projectId;
            item.Slug = slug;
            item.VersionId = installedVersionId;
            item.Remark = projectId is null ? "台账里没有这个文件" : "";
            report.Items.Add(item);
            if (sha1 is null) continue;
            hashes[sha1] = mod;
            items[sha1] = item;
        }

        progress?.Report($"正在向 Modrinth 查询 {hashes.Count} 个 Mod 的更新…");
        var batchOk = false;
        if (hashes.Count > 0)
        {
            try
            {
                var body = new JsonObject
                {
                    ["hashes"] = new JsonArray(hashes.Keys.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
                    ["algorithm"] = "sha1",
                };
                if (!string.IsNullOrWhiteSpace(instance.McVersion))
                {
                    body["loaders"] = new JsonArray(JsonValue.Create(loader));
                    body["game_versions"] = new JsonArray(JsonValue.Create(instance.McVersion));
                }

                var json = await PostJsonAsync(BaseUrl + "/version_files/update", body, ct).ConfigureAwait(false);
                var root = JsonNode.Parse(json) as JsonObject;
                if (root is not null)
                {
                    foreach (var pair in root)
                    {
                        if (pair.Value is not JsonObject version) continue;
                        if (!items.TryGetValue(pair.Key, out var item)) continue;
                        ApplyVersion(item, version, loader);
                    }

                    batchOk = true;
                }
            }
            catch (Exception error)
            {
                report.Error = "批量查询失败：" + error.Message;
                _log("检查更新：/version_files/update 失败，回退到逐项目查询 —— " + error.Message);
            }
        }

        // 批量端点没覆盖到 / 整个失败 → 逐项目回退
        var unresolved = report.Items.Where(x => x.Status == "无法定位").ToList();
        if (!batchOk || unresolved.Count > 0)
        {
            report.UsedFallback = true;
            foreach (var item in unresolved)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.ProjectId))
                {
                    item.Status = "无法定位";
                    item.Remark = "没有可用的项目来源（台账里没有 slug / projectId）";
                    continue;
                }

                progress?.Report($"逐个查询：{item.Title}");
                try
                {
                    var query = $"?loaders=[\"{loader}\"]" +
                                (string.IsNullOrWhiteSpace(instance.McVersion)
                                    ? ""
                                    : $"&game_versions=[\"{Uri.EscapeDataString(instance.McVersion)}\"]");
                    var json = await GetAsync(BaseUrl + "/project/" + Uri.EscapeDataString(item.ProjectId) + "/version" + query, ct)
                        .ConfigureAwait(false);
                    if (JsonNode.Parse(json) is not JsonArray versions || versions.Count == 0)
                    {
                        item.Status = "无法定位";
                        item.Remark = "该项目没有匹配当前版本 / 加载器的文件";
                        continue;
                    }

                    var newest = versions.OfType<JsonObject>()
                        .OrderByDescending(v => Timestamp(v))
                        .FirstOrDefault();
                    if (newest is not null) ApplyVersion(item, newest, loader);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    item.Status = "无法定位";
                    item.Remark = "查询失败：" + Short(error.Message);
                }
            }
        }

        progress?.Report(report.Summary);
        _log(report.Summary + (string.IsNullOrWhiteSpace(report.Error) ? "" : "（" + report.Error + "）"));
        return report;
    }

    /// <summary>把 Modrinth 的一个 version 对象套到 item 上并判定状态。</summary>
    private static void ApplyVersion(ModUpdateItem item, JsonObject version, string loader)
    {
        var versionId = version["id"]?.GetValue<string>();
        var versionNumber = version["version_number"]?.GetValue<string>()
                            ?? version["name"]?.GetValue<string>()
                            ?? "";
        item.Loader = loader switch
        {
            "neoforge" => "NeoForge",
            "forge" => "Forge",
            "quilt" => "Quilt",
            _ => "Fabric",
        };

        var installedVersionId = item.VersionId;
        var sameById = !string.IsNullOrWhiteSpace(installedVersionId) &&
                       string.Equals(installedVersionId, versionId, StringComparison.OrdinalIgnoreCase);
        var sameByName = string.Equals(Normalize(item.CurrentVersion), Normalize(versionNumber), StringComparison.OrdinalIgnoreCase);

        if (sameById || sameByName)
        {
            item.Status = "已最新";
            item.LatestVersion = item.CurrentVersion;
            return;
        }

        item.LatestVersion = string.IsNullOrWhiteSpace(versionNumber) ? "新版本" : versionNumber;
        item.Status = "可更新";
        item.VersionId = versionId;
        item.ProjectId = version["project_id"]?.GetValue<string>() ?? item.ProjectId;
        item.Slug = version["project_slug"]?.GetValue<string>() ?? item.Slug;

        var files = version["files"] as JsonArray;
        JsonObject? chosen = null;
        if (files is not null)
        {
            chosen = files.OfType<JsonObject>()
                         .FirstOrDefault(f => f["primary"]?.GetValue<bool>() == true)
                     ?? files.OfType<JsonObject>().FirstOrDefault();
        }

        if (chosen is null)
        {
            item.Status = "无法定位";
            item.Remark = "新版本没有可下载文件";
            return;
        }

        item.DownloadUrl = chosen["url"]?.GetValue<string>();
        item.NewFileName = chosen["filename"]?.GetValue<string>();
    }

    private static DateTime Timestamp(JsonObject version)
    {
        var text = version["date_published"]?.GetValue<string>();
        return DateTime.TryParse(text, out var parsed) ? parsed : DateTime.MinValue;
    }

    // ===================== 全部更新 =====================

    /// <summary>
    /// 逐个下载新 jar → 旧 jar 移到 mods/.cmc-backup/&lt;时间&gt;/ → 新 jar 落位。
    /// 只处理「可更新」的条目；任何一步失败都只记失败，不中断其它 Mod。
    /// </summary>
    public async Task<ModApplyResult> ApplyAsync(
        InstanceInfo instance,
        ModUpdateReport report,
        IProgress<(int Done, int Total, string Message)>? progress,
        CancellationToken ct)
    {
        var result = new ModApplyResult();
        var updates = report.Items.Where(x => x.CanUpdate).ToList();
        if (updates.Count == 0)
        {
            _log("全部更新：没有可更新的 Mod。");
            return result;
        }

        var modsDir = ModManager.ModsDir(instance, _paths);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupDir = Path.Combine(modsDir, BackupFolder, stamp);
        var done = 0;
        foreach (var item in updates)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            progress?.Report((done, updates.Count, $"下载 {item.Title} {item.LatestVersion}"));
            var temp = Path.Combine(modsDir, ".cmc-download-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            try
            {
                await DownloadAsync(item.DownloadUrl!, temp, ct).ConfigureAwait(false);

                if (!File.Exists(item.FilePath))
                {
                    throw new FileNotFoundException("旧 jar 不见了", item.FileName);
                }

                Directory.CreateDirectory(backupDir);
                var backupPath = Path.Combine(backupDir, Path.GetFileName(item.FilePath));
                if (File.Exists(backupPath)) backupPath = backupPath + "." + Guid.NewGuid().ToString("N")[..6];
                File.Move(item.FilePath, backupPath);

                var targetName = string.IsNullOrWhiteSpace(item.NewFileName)
                    ? Path.GetFileName(item.FilePath)
                    : item.NewFileName!;
                var target = Path.Combine(modsDir, targetName);
                if (Path.GetFileName(item.FilePath).EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) &&
                    !target.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                {
                    target += ".disabled";
                }

                File.Move(temp, target, true);
                result.Updated++;
                result.BackupDir ??= backupDir;
                _log($"已更新 Mod：{item.Title} {item.CurrentVersion} → {item.LatestVersion}（新文件 {targetName}）");
            }
            catch (OperationCanceledException)
            {
                TryDelete(temp);
                throw;
            }
            catch (Exception error)
            {
                TryDelete(temp);
                result.Failed.Add((item.FileName, Short(error.Message)));
                _log($"更新 Mod 失败（{item.Title}）：{error.Message}");
            }
        }

        if (result.BackupDir is null && Directory.Exists(backupDir)) TryDeleteDir(backupDir);
        progress?.Report((updates.Count, updates.Count, result.Summary));
        _log(result.Summary);
        return result;
    }

    // ===================== 台账 =====================

    /// <summary>读 versions/&lt;id&gt;/CMC/content-installed.json（安装台账）。</summary>
    private static JsonObject? LoadJournal(InstanceInfo instance)
    {
        try
        {
            var file = Path.Combine(instance.Dir, "CMC", "content-installed.json");
            if (!File.Exists(file)) return null;
            return JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>台账键是 "modrinth:&lt;projectId&gt;:&lt;versionId&gt;"，值是 {path（相对实例目录）, title…}。</summary>
    private (string? ProjectId, string? Slug, string? VersionId) LookupJournal(JsonObject? journal, ModEntry mod)
    {
        if (journal?["files"] is not JsonObject files) return (null, null, null);
        var relative = RelativeTo(mod.FilePath, mod.FilePath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? mod.FilePath
            : mod.FilePath);
        var wanted = "mods/" + mod.FileName;
        foreach (var pair in files)
        {
            if (pair.Value is not JsonObject entry) continue;
            var path = entry["path"]?.GetValue<string>() ?? "";
            if (!string.Equals(path.Replace('\\', '/'), wanted, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = pair.Key.Split(':');
            if (parts.Length < 3) continue;
            return (parts[1], entry["slug"]?.GetValue<string>(), parts[2]);
        }

        return (null, null, null);
    }

    private static string RelativeTo(string filePath, string basePath) =>
        Path.GetRelativePath(basePath, filePath).Replace('\\', '/');

    // ===================== HTTP =====================

    private static async Task<string> PostJsonAsync(string url, JsonNode body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}：{Short(text)}");
        }

        return text;
    }

    private static async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}：{Short(text)}");
        }

        return text;
    }

    private static async Task DownloadAsync(string url, string target, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"下载失败：HTTP {(int)response.StatusCode}");
        }

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    // ===================== 工具 =====================

    private static string? TrySha1(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static string Normalize(string text) =>
        (text ?? string.Empty).Trim().TrimStart('v', 'V').Replace(" ", "").ToLowerInvariant();

    private static string Short(string text) =>
        string.IsNullOrWhiteSpace(text) ? "无内容" : (text.Length > 160 ? text[..160] + "…" : text.Replace("\n", " "));

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
