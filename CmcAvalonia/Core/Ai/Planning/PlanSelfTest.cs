using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Install;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 离线自测：不联网、不调模型，验证规划链路上「纯逻辑」的部分（JSON 抽取、互斥表、预算、
/// 文档往返、求解器冲突/依赖/白名单/排除）。
/// 之所以用 CLI 自测而不是测试工程：仓库里一直没有测试项目，而 --cloud-selftest 已经验证过
/// 「自测入口 + 断言计数」这套做法在真机上够用。
/// </summary>
public static class PlanSelfTest
{
    public static int Run(Action<string> log)
    {
        var passed = 0;
        var failures = new List<string>();

        void Check(string name, bool condition, string? detail = null)
        {
            if (condition)
            {
                passed++;
                log("  ok   " + name);
            }
            else
            {
                failures.Add(name);
                log("  FAIL " + name + (detail is null ? string.Empty : "：" + detail));
            }
        }

        log("[1/6] JSON 抽取");
        try
        {
            var fenced = JsonExtract.ParseObject("""
```json
{"a":1}
```
""");
            Check("容忍代码围栏", fenced["a"]!.GetValue<int>() == 1);
        }
        catch (Exception error)
        {
            Check("容忍代码围栏", false, error.Message);
        }

        try
        {
            var nested = JsonExtract.ParseObject("""好的，结果如下：{"a":{"b":2}} 希望有帮助""");
            Check("容忍前后解释文字", nested["a"]!["b"]!.GetValue<int>() == 2);
        }
        catch (Exception error)
        {
            Check("容忍前后解释文字", false, error.Message);
        }

        try
        {
            var tricky = JsonExtract.ParseObject("""{"a":"}"}""");
            Check("字符串里的右括号不截断", tricky["a"]!.GetValue<string>() == "}");
        }
        catch (Exception error)
        {
            Check("字符串里的右括号不截断", false, error.Message);
        }

        try
        {
            JsonExtract.ParseObject("no json here");
            Check("没有 JSON 时抛 PlanJsonException", false);
        }
        catch (PlanJsonException)
        {
            Check("没有 JSON 时抛 PlanJsonException", true);
        }

        log("[2/6] 互斥表与排除词");
        Check("sodium 与 optifine 互斥", CompatRules.Conflicts("sodium", "optifine"));
        Check("sodium 与 iris 不互斥", !CompatRules.Conflicts("sodium", "iris"));
        Check("iris 属于光影加载组", CompatRules.GroupOf("iris") == "光影加载");
        Check("机械动力展开为 create", CompatRules.Expand("机械动力").Contains("create"));
        Check("排除词命中 slug", CompatRules.IsExcluded("create", "Create", new[] { "机械动力" }));
        Check("排除词不误伤", !CompatRules.IsExcluded("sodium", "Sodium", new[] { "机械动力" }));

        log("[3/6] 预算与加载器");
        Check("轻量预算 40 个文件", PackBudgets.MaxFiles(PackScale.Light) == 40);
        Check("标准预算 80 个文件", PackBudgets.MaxFiles(PackScale.Standard) == 80);
        Check("大型预算 120 个文件", PackBudgets.MaxFiles(PackScale.Large) == 120);
        Check("1.20.1 默认 Forge", PackLoaders.DefaultFor("1.20.1") == LoaderKind.Forge);
        Check("1.21.1 默认 NeoForge", PackLoaders.DefaultFor("1.21.1") == LoaderKind.NeoForge);
        Check("快照回退 Forge", PackLoaders.DefaultFor("24w14a") == LoaderKind.Forge);

        log("[4/6] 计划文档往返");
        var document = new PlanDocument
        {
            CreatedAt = "2026-12-05 00:00:00",
            Engine = new PlanEngineInfo { Mode = "ai", Provider = "openai", Model = "gpt-4o-mini", Calls = 2, TokensIn = 100, TokensOut = 50 },
            Request = new PlanRequestInfo
            {
                Description = "星露谷加科技",
                McVersion = "1.21.1",
                Loader = "neoforge",
                LoaderVersion = "21.1.100",
                Scale = "standard",
                InstanceName = "测试包",
            },
        };
        document.Groups.Core.Add(new PlanItem
        {
            ProjectId = "create",
            Slug = "create",
            Title = "机械动力",
            VersionId = "create-v1",
            FileName = "create.jar",
            DownloadUrl = "https://example.invalid/create.jar",
            FileSize = 1234,
            Sha1 = "abc",
            Group = "core",
            Source = "ai",
            Reason = "科技核心",
        });

        try
        {
            var reloaded = PlanDocument.FromJson(document.ToJson());
            Check("JSON 往返文件数一致", reloaded.FileCount == 1);
            Check("JSON 往返字段一致", reloaded.Groups.Core[0].Title == "机械动力" && reloaded.TotalBytes == 1234);
            Check("JSON 往返引擎信息一致", reloaded.Engine.Calls == 2 && reloaded.Engine.TokensIn == 100);

            var markdown = reloaded.ToMarkdown();
            Check("Markdown 有标题与概览", markdown.StartsWith("# AI 整合包规划") && markdown.Contains("## 概览"));
            Check("Markdown 表格居中对齐", markdown.Contains("|:---:|"));
        }
        catch (Exception error)
        {
            Check("计划文档往返", false, error.Message);
        }

        log("[5/6] 求解器：互斥 / 依赖 / 白名单 / 排除");
        var catalog = new FakeCatalog();
        catalog.Add("sodium", 500);
        catalog.Add("optifine", 700);
        catalog.Add("create", 900, dependencyProjectId: "dep");
        catalog.Add("dep", 100);

        var pool = new Dictionary<string, ContentHit>(StringComparer.Ordinal)
        {
            ["sodium"] = new() { Id = "sodium", Slug = "sodium", Title = "Sodium", Downloads = 100000, Kind = ContentKind.Mod },
            ["optifine"] = new() { Id = "optifine", Slug = "optifine", Title = "OptiFine", Downloads = 200000, Kind = ContentKind.Mod },
            ["create"] = new() { Id = "create", Slug = "create", Title = "Create", Downloads = 300000, Kind = ContentKind.Mod },
            ["dep"] = new() { Id = "dep", Slug = "dep", Title = "Dep Lib", Downloads = 1000, Kind = ContentKind.Mod },
        };

        var request = new NormalizedRequest
        {
            Description = "测试",
            McVersion = "1.21.1",
            LoaderKind = LoaderKind.NeoForge,
            LoaderTag = "neoforge",
            LoaderLabel = "NeoForge",
            LoaderVersion = "21.1.100",
            Scale = PackScale.Standard,
        };

        var picks = new List<PlanPick>
        {
            new() { LineId = "optimization", ProjectId = "sodium", Group = "optimization", Source = "ai" },
            new() { LineId = "optimization", ProjectId = "optifine", Group = "optimization", Source = "ai" },
            new() { LineId = "tech", ProjectId = "create", Group = "core", Source = "ai" },
            new() { LineId = "tech", ProjectId = "ghost", Group = "core", Source = "ai" },
        };

        try
        {
            var solver = new ModpackSolver(catalog);
            var solved = solver.SolveAsync(request, pool, picks, new PlanEngineInfo { Mode = "ai" }).GetAwaiter().GetResult();

            Check("互斥组只保留一个", solved.Groups.Optimization.Count == 1 && solved.Groups.Core.Any(item => item.ProjectId == "create"));
            Check("保留下载量更高的 optifine", solved.Groups.Optimization.Any(item => item.ProjectId == "optifine"));
            Check("sodium 记入 skipped 且原因含互斥", solved.Skipped.Any(item => item.ProjectId == "sodium" && item.Reason.Contains("互斥")));
            Check("白名单外的 ghost 被跳过", solved.Skipped.Any(item => item.ProjectId == "ghost" && item.Reason.Contains("白名单")));
            Check("依赖闭包加入 dep", solved.Groups.Dependencies.Any(item => item.ProjectId == "dep"));
            Check("总文件数 = 3", solved.FileCount == 3, solved.FileCount.ToString());
        }
        catch (Exception error)
        {
            Check("求解器主流程", false, error.ToString());
        }

        try
        {
            var excludedRequest = new NormalizedRequest
            {
                Description = "测试",
                McVersion = "1.21.1",
                LoaderKind = LoaderKind.NeoForge,
                LoaderTag = "neoforge",
                LoaderLabel = "NeoForge",
                LoaderVersion = "21.1.100",
                Scale = PackScale.Standard,
                Excludes = new[] { "optifine" },
            };

            var excluded = new ModpackSolver(catalog)
                .SolveAsync(excludedRequest, pool, new List<PlanPick>
                {
                    new() { LineId = "optimization", ProjectId = "optifine", Group = "optimization", Source = "ai" },
                }, new PlanEngineInfo { Mode = "ai" }).GetAwaiter().GetResult();

            Check("排除词命中时跳过", excluded.FileCount == 0 && excluded.Skipped.Any(item => item.Reason.Contains("排除词")));
        }
        catch (Exception error)
        {
            Check("排除词", false, error.ToString());
        }

        log("[6/6] 规则模式");
        var lines = RulePlanner.Lines(PackScale.Standard);
        Check("规则模式 6 条需求线", lines.Count == 6);

        var rulePool = new Dictionary<string, ContentHit>(StringComparer.Ordinal);
        var ruleCandidates = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var ids = new List<string>();
            for (var index = 0; index < 4; index++)
            {
                var id = line.Id + "-" + index;
                rulePool[id] = new ContentHit { Id = id, Slug = id, Title = id, Downloads = 1000 * (index + 1), Kind = ContentKind.Mod };
                ids.Add(id);
            }

            ruleCandidates[line.Id] = ids;
        }

        var rulePicks = RulePlanner.Picks(ruleCandidates, rulePool, lines);
        Check("规则选择覆盖全部需求线", lines.All(line => rulePicks.Any(pick => pick.LineId == line.Id)));
        Check("规则选择不超过每条线数量", lines.All(line => rulePicks.Count(pick => pick.LineId == line.Id) <= line.Count));
        Check("规则理由含下载量", rulePicks.Count > 0 && rulePicks[0].Reason.Contains("下载量"));
        Check("规则选择 Source=rule", rulePicks.All(pick => pick.Source == "rule"));

        log(string.Empty);
        if (failures.Count == 0)
        {
            log("全部通过：" + passed + " 项");
            return 0;
        }

        log("失败 " + failures.Count + " 项（通过 " + passed + " 项）：" + string.Join("；", failures));
        return 1;
    }

    private sealed class FakeCatalog : IModCatalog
    {
        private readonly Dictionary<string, List<ContentVersion>> _versions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContentVersion> _byVersion = new(StringComparer.Ordinal);

        public void Add(string projectId, long fileSize, string? dependencyProjectId = null)
        {
            var versionId = projectId + "-v1";
            var dependencies = dependencyProjectId is null
                ? Array.Empty<ContentDependency>()
                : new[] { new ContentDependency(dependencyProjectId, string.Empty, string.Empty) };

            var version = new ContentVersion
            {
                ProjectId = projectId,
                VersionId = versionId,
                Name = projectId,
                VersionNumber = "1.0.0",
                DatePublished = "2025-01-01T00:00:00Z",
                GameVersions = new[] { "1.21.1" },
                Loaders = new[] { "neoforge" },
                DownloadUrl = "https://example.invalid/" + projectId + ".jar",
                FileName = projectId + ".jar",
                FileSize = fileSize,
                Sha1 = "0000000000000000000000000000000000000000",
                Primary = true,
                Dependencies = dependencies,
            };

            if (!_versions.TryGetValue(projectId, out var list))
            {
                list = new List<ContentVersion>();
                _versions[projectId] = list;
            }

            list.Add(version);
            _byVersion[versionId] = version;
        }

        public Task<IReadOnlyList<ContentHit>> SearchAsync(
            string text,
            string loader,
            string mcVersion,
            IReadOnlyList<string> categories,
            int limit,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ContentHit>>(Array.Empty<ContentHit>());

        public Task<IReadOnlyList<ContentVersion>> VersionsAsync(
            string projectId,
            string loader,
            string mcVersion,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ContentVersion>>(
                _versions.TryGetValue(projectId, out var list) ? list : Array.Empty<ContentVersion>());

        public Task<ContentVersion?> VersionAsync(string versionId, CancellationToken ct)
            => Task.FromResult(_byVersion.TryGetValue(versionId, out var version) ? version : null);

        public Task<IReadOnlyList<ContentHit>> LookupAsync(IReadOnlyList<string> projectIds, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ContentHit>>(Array.Empty<ContentHit>());
    }
}
