using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Content;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>选择阶段的产物：某条需求线要装哪个 projectId，以及一句解释。</summary>
public sealed class PlanPick
{
    public string LineId { get; set; } = string.Empty;

    public string ProjectId { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    /// <summary>core / optimization / optional / dependencies。</summary>
    public string Group { get; set; } = "core";

    /// <summary>ai / rule。</summary>
    public string Source { get; set; } = "ai";

    public bool IsDependency { get; set; }
}

public sealed class SolverOptions
{
    /// <summary>重放时计划里的项目可能已不在本轮搜索结果中；为 true 时用最小信息继续解析版本。</summary>
    public bool AllowUnknownProjects { get; init; }
}

/// <summary>
/// 把「选哪些项目」变成「装哪些文件的哪个版本」：
/// 解析兼容版本 → 去重 → 同类互斥 → 依赖闭包（最多 2 轮）→ 预算裁剪。
///
/// 为什么不用模型直接给版本号：模型记不住 Modrinth 的版本 ID，也会凭印象编文件名；
/// 这里所有版本都来自 API，模型只负责「选哪个项目」和「为什么」，错了也能在提示里看出是取舍错了。
/// </summary>
public sealed class ModpackSolver
{
    private readonly IModCatalog _catalog;

    private readonly Action<string>? _log;

    public ModpackSolver(IModCatalog catalog, Action<string>? log = null)
    {
        _catalog = catalog;
        _log = log;
    }

    public async Task<PlanDocument> SolveAsync(
        NormalizedRequest request,
        IReadOnlyDictionary<string, ContentHit> pool,
        IReadOnlyList<PlanPick> picks,
        PlanEngineInfo engine,
        SolverOptions? options = null,
        CancellationToken ct = default)
    {
        var document = new PlanDocument
        {
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Engine = engine,
            Request = new PlanRequestInfo
            {
                Description = request.Description,
                McVersion = request.McVersion,
                Loader = PackLoaders.Tag(request.LoaderKind),
                LoaderVersion = request.LoaderVersion,
                Scale = PackBudgets.Id(request.Scale),
                Excludes = request.Excludes.ToList(),
                InstanceName = request.InstanceName,
            },
        };

        var states = new List<State>();
        var byProject = new Dictionary<string, State>(StringComparer.Ordinal);

        foreach (var pick in picks)
        {
            var projectId = (pick.ProjectId ?? string.Empty).Trim();
            if (projectId.Length == 0) continue;
            if (byProject.ContainsKey(projectId))
            {
                document.Warnings.Add("重复选择已忽略：" + projectId);
                continue;
            }

            ContentHit hit;
            if (!pool.TryGetValue(projectId, out var known) || known is null)
            {
                if (options?.AllowUnknownProjects != true)
                {
                    document.Skipped.Add(Skip(projectId, projectId, pick.LineId, "不在本轮检索结果里（白名单外）"));
                    continue;
                }

                hit = new ContentHit { Id = projectId, Slug = projectId, Title = projectId, Kind = ContentKind.Mod };
            }
            else
            {
                hit = known;
            }

            if (CompatRules.IsExcluded(hit.Slug, hit.Title, request.Excludes))
            {
                document.Skipped.Add(Skip(projectId, hit.Title, pick.LineId, "命中排除词"));
                continue;
            }

            var version = await BestVersionAsync(projectId, request, ct).ConfigureAwait(false);
            if (version is null)
            {
                document.Skipped.Add(Skip(
                    projectId,
                    hit.Title,
                    pick.LineId,
                    "没有找到兼容 " + request.McVersion + " / " + request.LoaderLabel + " 的版本"));
                continue;
            }

            var item = new PlanItem
            {
                ProjectId = projectId,
                Slug = hit.Slug,
                Title = hit.Title.Length > 0 ? hit.Title : projectId,
                VersionId = version.VersionId,
                VersionNumber = version.VersionNumber,
                FileName = version.FileName,
                DownloadUrl = version.DownloadUrl,
                Kind = "mod",
                Group = NormalizeGroup(pick.Group),
                FileSize = version.FileSize,
                Sha1 = string.IsNullOrWhiteSpace(version.Sha1) ? null : version.Sha1,
                Reason = string.IsNullOrWhiteSpace(pick.Reason) ? DefaultReason(engine.Mode) : pick.Reason.Trim(),
                Source = string.IsNullOrWhiteSpace(pick.Source) ? (engine.Mode == "ai" ? "ai" : "rule") : pick.Source,
                AddedBy = new List<string> { pick.LineId },
            };

            var state = new State(item, version, hit, true);
            states.Add(state);
            byProject[projectId] = state;
        }

        ResolveConflicts(document, states, byProject);
        await AddDependenciesAsync(document, request, states, byProject, ct).ConfigureAwait(false);
        TrimBudget(document, request, states, byProject);
        await EnrichDependencyTitlesAsync(states, ct).ConfigureAwait(false);

        foreach (var state in states)
        {
            switch (state.Item.Group)
            {
                case "dependencies":
                    document.Groups.Dependencies.Add(state.Item);
                    break;
                case "optimization":
                    document.Groups.Optimization.Add(state.Item);
                    break;
                case "optional":
                    document.Groups.Optional.Add(state.Item);
                    break;
                default:
                    state.Item.Group = "core";
                    document.Groups.Core.Add(state.Item);
                    break;
            }
        }

        return document;
    }

    /// <summary>同一互斥组只留一个：先看分组重要度，再看下载量（下载量作为「更主流/更稳」的代理指标）。</summary>
    private static void ResolveConflicts(PlanDocument document, List<State> states, Dictionary<string, State> byProject)
    {
        var groups = states
            .Where(s => s.Direct)
            .GroupBy(s => CompatRules.GroupOf(s.Hit!.Slug))
            .Where(g => g.Key is not null && g.Count() > 1);

        foreach (var group in groups)
        {
            var keeper = group
                .OrderBy(s => Rank(s.Item.Group))
                .ThenByDescending(s => s.Hit!.Downloads)
                .ThenBy(s => s.Item.Title, StringComparer.OrdinalIgnoreCase)
                .First();

            foreach (var loser in group.Where(s => !ReferenceEquals(s, keeper)).ToList())
            {
                Remove(document, states, byProject, loser, "与「" + keeper.Item.Title + "」互斥（" + group.Key + "）");
            }
        }
    }

    /// <summary>
    /// 依赖闭包：只跟 required 依赖，最多 2 轮（依赖的依赖）。
    /// 依赖库一律进 dependencies 组，不占「直接选择」的名额；数量受独立上限约束。
    /// </summary>
    private async Task AddDependenciesAsync(
        PlanDocument document,
        NormalizedRequest request,
        List<State> states,
        Dictionary<string, State> byProject,
        CancellationToken ct)
    {
        var queue = new Queue<(State State, int Depth)>(states.Select(s => (s, 0)));
        var dependencyCount = states.Count(s => s.Item.Group == "dependencies");
        var limitHit = false;

        while (queue.Count > 0)
        {
            var (state, depth) = queue.Dequeue();
            if (depth >= 2) continue;

            foreach (var dependency in state.Version.Dependencies)
            {
                var projectId = (dependency.ProjectId ?? string.Empty).Trim();
                if (projectId.Length == 0 || byProject.ContainsKey(projectId)) continue;

                if (dependencyCount >= request.MaxDependencyFiles)
                {
                    limitHit = true;
                    continue;
                }

                if (CompatRules.IsExcluded(projectId, projectId, request.Excludes)) continue;

                var version = await ResolveDependencyVersionAsync(dependency, request, ct).ConfigureAwait(false);
                if (version is null)
                {
                    document.Warnings.Add("依赖「" + projectId + "」没有兼容版本，已跳过（安装后可能缺库）。");
                    continue;
                }

                var item = new PlanItem
                {
                    ProjectId = projectId,
                    Slug = projectId,
                    // Modrinth 的版本对象不带项目标题，依赖库只能先显示 projectId；
                    // M2 安装前可以批量补标题，M1 不为它多发请求。
                    Title = projectId,
                    VersionId = version.VersionId,
                    VersionNumber = version.VersionNumber,
                    FileName = version.FileName,
                    DownloadUrl = version.DownloadUrl,
                    Kind = "mod",
                    Group = "dependencies",
                    FileSize = version.FileSize,
                    Sha1 = string.IsNullOrWhiteSpace(version.Sha1) ? null : version.Sha1,
                    Reason = "依赖库（被「" + state.Item.Title + "」需要）",
                    Source = "dependency",
                    AddedBy = new List<string> { state.Item.Title },
                };

                var added = new State(item, version, null, false);
                states.Add(added);
                byProject[projectId] = added;
                dependencyCount++;
                queue.Enqueue((added, depth + 1));
            }
        }

        if (limitHit)
        {
            document.Warnings.Add("依赖库数量达到上限 " + request.MaxDependencyFiles + "，后续依赖未加入（安装后可能缺库）。");
        }
    }

    /// <summary>预算裁剪顺序：可选 → 优化 → 依赖 → 核心（核心至少保 2 个，否则整包失去主题）。</summary>
    private static void TrimBudget(PlanDocument document, NormalizedRequest request, List<State> states, Dictionary<string, State> byProject)
    {
        var trimmed = 0;

        while (states.Count > request.MaxFiles)
        {
            var victim = PickVictim(states, bySize: false);
            if (victim is null) break;
            Remove(document, states, byProject, victim, "超出文件数预算（≤" + request.MaxFiles + "）");
            trimmed++;
        }

        while (states.Sum(s => s.Item.FileSize) > PackBudgets.MaxTotalBytes)
        {
            var victim = PickVictim(states, bySize: true);
            if (victim is null) break;
            Remove(document, states, byProject, victim, "超出体积预算（≤8 GB）");
            trimmed++;
        }

        if (trimmed > 0)
        {
            document.Warnings.Add("规模预算裁剪了 " + trimmed + " 个文件，可换更小的规模档或减少玩法线。");
        }
    }

    private static State? PickVictim(List<State> states, bool bySize)
    {
        foreach (var group in new[] { "optional", "optimization", "dependencies", "core" })
        {
            var candidates = states.Where(s => s.Item.Group == group).ToList();
            if (candidates.Count == 0) continue;
            if (group == "core" && candidates.Count <= 2) continue;

            return bySize
                ? candidates.OrderByDescending(s => s.Item.FileSize).ThenBy(s => s.Hit?.Downloads ?? 0).First()
                : candidates.OrderBy(s => s.Hit?.Downloads ?? 0).ThenByDescending(s => s.Item.FileSize).First();
        }

        return null;
    }

    private static void Remove(
        PlanDocument document,
        List<State> states,
        Dictionary<string, State> byProject,
        State state,
        string reason)
    {
        states.Remove(state);
        byProject.Remove(state.Item.ProjectId);
        document.Skipped.Add(Skip(
            state.Item.ProjectId,
            state.Item.Title,
            state.Item.AddedBy.FirstOrDefault() ?? string.Empty,
            reason));
    }

    /// <summary>
    /// 依赖库补全：Modrinth 的版本对象只带 projectId，直接当标题会出现一排 MBAkmtvl。
    /// 批量查一次 /projects 补标题/类型/Slug；失败不影响计划（继续用 id 当标题）。
    /// </summary>
    private async Task EnrichDependencyTitlesAsync(List<State> states, CancellationToken ct)
    {
        var ids = states
            .Where(state => state.Item.Source == "dependency")
            .Select(state => state.Item.ProjectId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (ids.Count == 0) return;

        try
        {
            var hits = await _catalog.LookupAsync(ids, ct).ConfigureAwait(false);
            var byId = hits.ToDictionary(hit => hit.Id, StringComparer.Ordinal);
            foreach (var state in states)
            {
                if (state.Item.Source != "dependency") continue;
                if (!byId.TryGetValue(state.Item.ProjectId, out var hit)) continue;
                if (!string.IsNullOrWhiteSpace(hit.Title)) state.Item.Title = hit.Title;
                if (!string.IsNullOrWhiteSpace(hit.Slug)) state.Item.Slug = hit.Slug;
                state.Item.Kind = ContentKindSpec.Get(hit.Kind).Id;
            }
        }
        catch (Exception error)
        {
            _log?.Invoke("补全依赖信息失败（计划仍可用，依赖标题显示为 projectId）：" + error.Message);
        }
    }

    private async Task<ContentVersion?> ResolveDependencyVersionAsync(ContentDependency dependency, NormalizedRequest request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(dependency.VersionId))
        {
            var pinned = await _catalog.VersionAsync(dependency.VersionId, ct).ConfigureAwait(false);
            // 依赖里写的 versionId 是「父 Mod 那个版本要求的确切版本」，它本身就是兼容性事实：
            // 不再用本包的 loader/MC 过滤（曾把 P7dR8mSH 这类库误判成「没有兼容版本」）。
            if (pinned is not null && !string.IsNullOrWhiteSpace(pinned.DownloadUrl)) return pinned;
        }

        return await BestVersionAsync(dependency.ProjectId, request, ct).ConfigureAwait(false);
    }

    private async Task<ContentVersion?> BestVersionAsync(string projectId, NormalizedRequest request, CancellationToken ct)
    {
        try
        {
            var versions = await _catalog.VersionsAsync(projectId, request.LoaderTag, request.McVersion, ct).ConfigureAwait(false);
            return ChooseVersion(versions, request);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke("取版本失败 " + projectId + "：" + ex.Message);
            return null;
        }
    }

    /// <summary>版本选择：加载器/MC 兼容 → 正式版优先 → 发布时间最新。</summary>
    public static ContentVersion? ChooseVersion(IEnumerable<ContentVersion> versions, NormalizedRequest request)
    {
        return versions
            .Where(v => IsCompatible(v, request))
            .Where(v => !string.IsNullOrWhiteSpace(v.DownloadUrl) && !string.IsNullOrWhiteSpace(v.FileName))
            .OrderBy(v => IsPreview(v.VersionNumber) ? 1 : 0)
            .ThenByDescending(v => v.DatePublished, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static bool IsCompatible(ContentVersion version, NormalizedRequest request)
    {
        if (version.Loaders.Count > 0
            && !version.Loaders.Any(l => string.Equals(l, request.LoaderTag, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (version.GameVersions.Count > 0
            && !version.GameVersions.Any(g => string.Equals(g, request.McVersion, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static bool IsPreview(string? versionNumber)
    {
        var text = (versionNumber ?? string.Empty).ToLowerInvariant();
        return text.Contains("alpha") || text.Contains("beta") || text.Contains("rc") || text.Contains("pre");
    }

    private static string NormalizeGroup(string? group)
    {
        var value = (group ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "optimization" => "optimization",
            "optional" => "optional",
            "dependencies" => "dependencies",
            _ => "core",
        };
    }

    private static int Rank(string group) => group switch
    {
        "core" => 0,
        "optimization" => 1,
        "optional" => 2,
        _ => 3,
    };

    private static string DefaultReason(string mode) => mode == "ai" ? "AI 选择" : "规则选择";

    private static PlanSkipped Skip(string projectId, string title, string line, string reason) => new()
    {
        ProjectId = projectId,
        Title = title,
        Line = line,
        Reason = reason,
    };

    private sealed class State
    {
        public State(PlanItem item, ContentVersion version, ContentHit? hit, bool direct)
        {
            Item = item;
            Version = version;
            Hit = hit;
            Direct = direct;
        }

        public PlanItem Item { get; }

        public ContentVersion Version { get; }

        public ContentHit? Hit { get; }

        public bool Direct { get; }
    }
}
