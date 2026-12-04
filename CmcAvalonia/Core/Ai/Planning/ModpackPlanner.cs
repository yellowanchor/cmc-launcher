using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Net;

namespace CmcAvalonia.Core.Ai.Planning;

public sealed record OutlineResult(string Name, List<PackLine> Lines);

/// <summary>
/// 整合包规划器 = 「模型负责意图与取舍，代码负责事实与硬约束」。
/// 流程固定五步：归一化请求 → 玩法拆解（1 次模型调用）→ 检索候选池 → 分批选择（最多 4 次调用）→ 本地求解。
/// 模型只输出 projectId，绝不下载、绝不执行模型给的 URL/命令；任何一步 AI 失败都回退到规则模式。
/// </summary>
public sealed class ModpackPlanner
{
    private readonly CmcPaths _paths;
    private readonly SettingsStore _settings;
    private readonly Downloader _downloader;
    private readonly Action<string>? _log;
    private readonly IModCatalog _catalog;

    private AiConfig _config = new();
    private string _apiKey = string.Empty;
    private int _calls;
    private int _tokensIn;
    private int _tokensOut;

    public ModpackPlanner(
        CmcPaths paths,
        SettingsStore settings,
        Downloader downloader,
        Action<string>? log = null,
        IModCatalog? catalog = null)
    {
        _paths = paths;
        _settings = settings;
        _downloader = downloader;
        _log = log;
        _catalog = catalog ?? new ModrinthCatalog();
    }

    public async Task<PlanDocument> PlanAsync(PackRequest request, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();

        _config = AiConfig.Load(_paths);
        if (!string.IsNullOrWhiteSpace(request.Model)) _config.Model = request.Model.Trim();
        if (!string.IsNullOrWhiteSpace(request.BaseUrl)) _config.BaseUrl = request.BaseUrl.Trim();
        if (!string.IsNullOrWhiteSpace(request.Provider)) _config.Provider = request.Provider.Trim();
        _apiKey = AiKeys.ReadApiKey(_paths) ?? string.Empty;

        var aiEnabled = !request.ForceRule && _config.Enabled && !_config.IsLocalAgent && _apiKey.Length > 0;
        if (!request.ForceRule && !aiEnabled)
        {
            warnings.Add(_config.Enabled
                ? "没有可用的 AI 密钥，本次使用规则模式（设置 → AI 服务可配置）。"
                : "AI 总开关未开启，本次使用规则模式（设置 → AI 服务）。");
        }

        var mcVersion = await ResolveMcVersionAsync(request.McVersion, ct).ConfigureAwait(false);

        var loaderKind = PackLoaders.TryParse(request.Loader, out var parsed)
            ? parsed
            : PackLoaders.DefaultFor(mcVersion);
        if (!string.IsNullOrWhiteSpace(request.Loader)
            && !string.Equals(request.Loader.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            && !PackLoaders.TryParse(request.Loader, out _))
        {
            warnings.Add("未知加载器「" + request.Loader.Trim() + "」，已按 MC 版本自动选择。");
        }

        if (loaderKind == LoaderKind.Vanilla)
        {
            throw new InvalidOperationException("原版没有 Mod，不能用来规划整合包；请指定 fabric / quilt / forge / neoforge。");
        }

        var loaderLabel = LoaderKinds.Label(loaderKind);
        var loaderVersion = request.LoaderVersion.Trim();
        if (loaderVersion.Length == 0)
        {
            loaderVersion = await ResolveLoaderVersionAsync(loaderKind, mcVersion, loaderLabel, ct).ConfigureAwait(false);
        }

        var normalized = new NormalizedRequest
        {
            Description = (request.Description ?? string.Empty).Trim(),
            McVersion = mcVersion,
            LoaderKind = loaderKind,
            LoaderTag = PackLoaders.Tag(loaderKind),
            LoaderLabel = loaderLabel,
            LoaderVersion = loaderVersion,
            Scale = request.Scale,
            Excludes = (request.Excludes ?? new List<string>())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            InstanceName = (request.InstanceName ?? string.Empty).Trim(),
            AiUsed = aiEnabled,
        };

        _log?.Invoke("规划目标：MC " + mcVersion + " / " + loaderLabel + " " + loaderVersion
                     + " / " + PackBudgets.Label(request.Scale));

        // ---------- 1) 玩法拆解 ----------
        OutlineResult? outline = null;
        if (aiEnabled)
        {
            outline = await TryOutlineAsync(normalized, ct).ConfigureAwait(false);
            if (outline is null)
            {
                aiEnabled = false;
                warnings.Add("AI 玩法拆解失败，已回退到规则模式。");
            }
        }

        var lines = outline?.Lines ?? RulePlanner.Lines(request.Scale);
        _log?.Invoke("需求线 " + lines.Count + " 条：" + string.Join("、", lines.Select(line => line.Label)));

        // ---------- 2) 检索候选池 ----------
        var (pool, candidates) = await SearchAsync(lines, normalized, ct).ConfigureAwait(false);
        if (pool.Count == 0)
        {
            throw new InvalidOperationException("Modrinth 没有返回任何候选 Mod，请检查网络或换一个玩法描述。");
        }

        // ---------- 3) 选择 ----------
        var aiPicks = new Dictionary<string, List<PlanPick>>(StringComparer.Ordinal);
        if (aiEnabled)
        {
            aiPicks = await TrySelectAsync(normalized, lines, candidates, pool, ct).ConfigureAwait(false);
        }

        var rulePicks = RulePlanner.Picks(candidates, pool, lines);
        var picks = new List<PlanPick>();
        var fallbackLines = 0;
        foreach (var line in lines)
        {
            if (aiPicks.TryGetValue(line.Id, out var chosen) && chosen.Count > 0)
            {
                picks.AddRange(chosen);
            }
            else
            {
                var fallback = rulePicks.Where(pick => pick.LineId == line.Id).ToList();
                if (aiEnabled && fallback.Count > 0) fallbackLines++;
                picks.AddRange(fallback);
            }
        }

        if (fallbackLines > 0)
        {
            warnings.Add("其中 " + fallbackLines + " 条需求线的 AI 选择结果不可用，已用规则（下载量）补全。");
        }

        var engine = new PlanEngineInfo
        {
            Mode = aiEnabled ? "ai" : "rule",
            Provider = aiEnabled ? _config.Provider : "rule",
            Model = aiEnabled ? _config.Model : string.Empty,
            Calls = _calls,
            TokensIn = _tokensIn,
            TokensOut = _tokensOut,
        };

        // ---------- 4) 本地求解 ----------
        var solver = new ModpackSolver(_catalog, _log);
        var document = await solver.SolveAsync(normalized, pool, picks, engine, null, ct).ConfigureAwait(false);

        if (document.Request.InstanceName.Length == 0)
        {
            document.Request.InstanceName = MakeInstanceName(outline?.Name, mcVersion);
        }

        foreach (var warning in warnings) document.Warnings.Add(warning);

        engine.ElapsedMs = stopwatch.ElapsedMilliseconds;
        _log?.Invoke("完成：文件 " + document.FileCount + " 个，"
                      + (document.TotalBytes / 1024 / 1024) + " MB，模型调用 " + engine.Calls + " 次");
        return document;
    }

    private async Task<string> ResolveMcVersionAsync(string requested, CancellationToken ct)
    {
        var value = (requested ?? string.Empty).Trim();
        if (value.Length > 0) return value;

        try
        {
            var manifest = await VersionMeta.LoadManifestAsync(_downloader, _paths, false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(manifest.LatestRelease)) return manifest.LatestRelease.Trim();
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("查询最新 Minecraft 版本失败：" + error.Message, error);
        }

        throw new InvalidOperationException("无法确定 Minecraft 版本，请用 --ai-plan-mc 指定，例如 1.21.1。");
    }

    private async Task<string> ResolveLoaderVersionAsync(LoaderKind kind, string mcVersion, string loaderLabel, CancellationToken ct)
    {
        _log?.Invoke("查询 " + loaderLabel + " 在 MC " + mcVersion + " 的最新稳定版……");
        List<LoaderVersionInfo> versions;
        try
        {
            var installer = new LoaderInstaller(_paths, _downloader, _settings, message => _log?.Invoke(message));
            versions = await installer.ListAsync(kind, mcVersion, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException("查询 " + loaderLabel + " 版本失败：" + error.Message, error);
        }

        var pick = versions.FirstOrDefault(item => item.Stable) ?? versions.FirstOrDefault();
        if (pick is null)
        {
            throw new InvalidOperationException("没有找到 " + loaderLabel + " 在 MC " + mcVersion + " 的可用版本。");
        }

        _log?.Invoke("加载器版本：" + pick.Version);
        return pick.Version;
    }

    private async Task<OutlineResult?> TryOutlineAsync(NormalizedRequest request, CancellationToken ct)
    {
        var messages = new List<AiMessage>
        {
            new("system", PlanPrompt.OutlineSystem),
            new("user", PlanPrompt.OutlineUser(request)),
        };

        var result = await AiClient.ChatAsync(_config, _apiKey, messages, ct, 1400).ConfigureAwait(false);
        _calls++;
        if (!result.Ok)
        {
            _log?.Invoke("AI 拆解失败：" + result.Error);
            return null;
        }

        _tokensIn += result.TokensIn;
        _tokensOut += result.TokensOut;

        JsonObject root;
        try
        {
            root = JsonExtract.ParseObject(result.Content);
        }
        catch (PlanJsonException error)
        {
            _log?.Invoke("AI 拆解结果不是 JSON：" + error.Message);
            return null;
        }

        if (root["lines"] is not JsonArray array || array.Count == 0) return null;

        var name = Text(root, "name");
        var lines = new List<PackLine>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in array)
        {
            if (node is not JsonObject obj) continue;
            var id = SanitizeId(Text(obj, "id"));
            if (id.Length == 0) id = "line" + (lines.Count + 1);
            if (!seen.Add(id)) continue;

            var line = new PackLine
            {
                Id = id,
                Label = Text(obj, "label"),
                Group = NormalizeGroup(Text(obj, "group")),
                Count = Math.Clamp(Num(obj, "count", 3), 1, 8),
            };
            if (line.Label.Length == 0) line.Label = id;

            if (obj["queries"] is JsonArray queries)
            {
                foreach (var queryNode in queries)
                {
                    var query = NodeText(queryNode).Trim().ToLowerInvariant();
                    if (query.Length == 0 || !IsEnglish(query)) continue;
                    if (!line.Queries.Contains(query)) line.Queries.Add(query);
                }
            }

            if (line.Queries.Count == 0) line.Queries.Add(id);
            if (line.Queries.Count > 3) line.Queries = line.Queries.Take(3).ToList();

            if (obj["categories"] is JsonArray categories)
            {
                foreach (var categoryNode in categories)
                {
                    var category = NodeText(categoryNode).Trim().ToLowerInvariant();
                    if (category.Length == 0) continue;
                    if (!PlanPrompt.Categories.Contains(category, StringComparer.OrdinalIgnoreCase)) continue;
                    if (!line.Categories.Contains(category)) line.Categories.Add(category);
                }
            }

            lines.Add(line);
        }

        if (lines.Count < 4) return null;
        if (lines.Count > 12) lines = lines.Take(12).ToList();
        FitCounts(lines, PlanPrompt.DirectModTarget(request.Scale));

        _log?.Invoke("AI 拆解出 " + lines.Count + " 条需求线，共 " + lines.Sum(line => line.Count) + " 个目标 Mod");
        return new OutlineResult(name, lines);
    }

    private async Task<Dictionary<string, List<PlanPick>>> TrySelectAsync(
        NormalizedRequest request,
        IReadOnlyList<PackLine> lines,
        IReadOnlyDictionary<string, List<string>> candidates,
        IReadOnlyDictionary<string, ContentHit> pool,
        CancellationToken ct)
    {
        var result = new Dictionary<string, List<PlanPick>>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var pending = lines
            .Where(line => candidates.TryGetValue(line.Id, out var ids) && ids.Count > 0)
            .ToList();

        var batchIndex = 0;
        foreach (var batch in pending.Chunk(3))
        {
            if (batchIndex >= 4)
            {
                _log?.Invoke("AI 选择达到 4 次批量上限，剩余需求线用规则选择。");
                break;
            }

            batchIndex++;
            var block = BuildCandidateBlock(batch, candidates, pool);
            var messages = new List<AiMessage>
            {
                new("system", PlanPrompt.SelectSystem),
                new("user", PlanPrompt.SelectUser(request, block)),
            };

            var response = await AiClient.ChatAsync(_config, _apiKey, messages, ct, 1800).ConfigureAwait(false);
            _calls++;
            if (!response.Ok)
            {
                _log?.Invoke("AI 选择失败（第 " + batchIndex + " 批）：" + response.Error);
                continue;
            }

            _tokensIn += response.TokensIn;
            _tokensOut += response.TokensOut;

            JsonObject root;
            try
            {
                root = JsonExtract.ParseObject(response.Content);
            }
            catch (PlanJsonException error)
            {
                _log?.Invoke("AI 选择结果不是 JSON（第 " + batchIndex + " 批）：" + error.Message);
                continue;
            }

            if (root["picks"] is not JsonArray picksArray) continue;

            var byId = batch.ToDictionary(line => line.Id, StringComparer.Ordinal);
            foreach (var node in picksArray)
            {
                if (node is not JsonObject obj) continue;
                var lineId = Text(obj, "line");
                var projectId = Text(obj, "projectId");
                if (!byId.TryGetValue(lineId, out var line)) continue;
                if (!candidates.TryGetValue(lineId, out var ids) || !ids.Contains(projectId, StringComparer.Ordinal)) continue;
                if (!used.Add(projectId)) continue;
                if (!pool.ContainsKey(projectId)) continue;

                if (!result.TryGetValue(lineId, out var list))
                {
                    list = new List<PlanPick>();
                    result[lineId] = list;
                }

                if (list.Count >= Math.Max(1, line.Count)) continue;
                list.Add(new PlanPick
                {
                    LineId = lineId,
                    ProjectId = projectId,
                    Group = line.Group,
                    Source = "ai",
                    Reason = PlanPrompt.OneLine(Text(obj, "reason"), 60),
                });
            }

            _log?.Invoke("AI 选择第 " + batchIndex + " 批完成：" + result.Values.Sum(list => list.Count) + " 个");
        }

        return result;
    }

    private static string BuildCandidateBlock(
        IReadOnlyList<PackLine> batch,
        IReadOnlyDictionary<string, List<string>> candidates,
        IReadOnlyDictionary<string, ContentHit> pool)
    {
        var builder = new StringBuilder();
        foreach (var line in batch)
        {
            builder.AppendLine("[" + line.Id + "] " + line.Label + "（需要 " + line.Count + " 个，分组 " + line.Group + "）");
            foreach (var id in candidates[line.Id].Take(10))
            {
                if (!pool.TryGetValue(id, out var hit) || hit is null) continue;
                builder.AppendLine("  - " + id + " | " + hit.Slug + " | " + hit.Title + " | "
                                   + RulePlanner.DownloadsText(hit.Downloads) + " | "
                                   + PlanPrompt.OneLine(hit.Description, 90));
            }
        }

        return builder.ToString();
    }

    private async Task<(Dictionary<string, ContentHit> Pool, Dictionary<string, List<string>> Candidates)> SearchAsync(
        IReadOnlyList<PackLine> lines,
        NormalizedRequest request,
        CancellationToken ct)
    {
        var pool = new Dictionary<string, ContentHit>(StringComparer.Ordinal);
        var candidates = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(4);

        var tasks = lines.Select(async line =>
        {
            var found = new List<ContentHit>();
            var queries = line.Queries.Count > 0 ? line.Queries.Take(3).ToList() : new List<string> { line.Id };

            foreach (var query in queries)
            {
                IReadOnlyList<ContentHit> hits = Array.Empty<ContentHit>();
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        hits = await _catalog.SearchAsync(query, request.LoaderTag, request.McVersion,
                            line.Categories, 12, ct).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        _log?.Invoke("检索「" + query + "」失败：" + error.Message);
                        hits = Array.Empty<ContentHit>();
                    }
                    finally
                    {
                        gate.Release();
                    }

                    if (hits.Count > 0) break;
                    if (attempt == 0) await Task.Delay(400, ct).ConfigureAwait(false);
                }

                foreach (var hit in hits)
                {
                    if (string.IsNullOrWhiteSpace(hit.Id)) continue;
                    if (found.All(item => item.Id != hit.Id)) found.Add(hit);
                }
            }

            return (line.Id, Found: found);
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var (lineId, found) in results)
        {
            var ids = new List<string>();
            foreach (var hit in found)
            {
                if (!pool.ContainsKey(hit.Id)) pool[hit.Id] = hit;
                if (!ids.Contains(hit.Id)) ids.Add(hit.Id);
            }

            candidates[lineId] = ids;
            _log?.Invoke("「" + lineId + "」候选 " + ids.Count + " 个");
        }

        return (pool, candidates);
    }

    /// <summary>把各线 count 压到目标总量以内：从数量最大的线开始减，避免只砍第一条线。</summary>
    private static void FitCounts(List<PackLine> lines, int target)
    {
        var total = lines.Sum(line => line.Count);
        while (total > target)
        {
            var largest = lines.OrderByDescending(line => line.Count).First();
            if (largest.Count <= 1) break;
            largest.Count--;
            total--;
        }
    }

    private static string MakeInstanceName(string? suggested, string mcVersion)
    {
        var name = (suggested ?? string.Empty).Trim();
        if (name.Length == 0) name = "规则整合包 " + mcVersion;
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, ' ');
        }

        name = name.Trim();
        if (name.Length > 40) name = name[..40].Trim();
        return name.Length == 0 ? "整合包 " + mcVersion : name;
    }

    private static string NormalizeGroup(string? group)
    {
        var value = (group ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "optimization" or "optimize" or "performance" => "optimization",
            "optional" or "extra" or "decoration" => "optional",
            "dependency" or "dependencies" or "library" => "dependencies",
            _ => "core",
        };
    }

    private static string SanitizeId(string? raw)
    {
        var value = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch < 128 && (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')) builder.Append(ch == '_' ? '-' : ch);
        }

        var text = builder.ToString().Trim('-');
        return text.Length > 24 ? text[..24].Trim('-') : text;
    }

    private static bool IsEnglish(string text)
    {
        var hasLetter = false;
        foreach (var ch in text)
        {
            if (ch >= 128) return false;
            if (char.IsLetter(ch)) hasLetter = true;
        }

        return hasLetter;
    }

    private static string Text(JsonObject obj, string key)
    {
        var node = obj[key];
        if (node is null) return string.Empty;
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return (text ?? string.Empty).Trim();
        return string.Empty;
    }

    private static string NodeText(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return (text ?? string.Empty).Trim();
        return string.Empty;
    }

    private static int Num(JsonObject obj, string key, int fallback)
    {
        var node = obj[key];
        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        if (node is JsonValue textValue && textValue.TryGetValue<double>(out var numberDouble)) return (int)Math.Round(numberDouble);
        return fallback;
    }
}
