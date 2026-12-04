using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Content;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 规划器看到的「事实源」。抽象成接口有两个目的：求解器可以脱离网络自测；
/// M2 想换 CurseForge 或加缓存时只换实现。
/// </summary>
public interface IModCatalog
{
    Task<IReadOnlyList<ContentHit>> SearchAsync(
        string text,
        string loader,
        string mcVersion,
        IReadOnlyList<string> categories,
        int limit,
        CancellationToken ct);

    Task<IReadOnlyList<ContentVersion>> VersionsAsync(
        string projectId,
        string loader,
        string mcVersion,
        CancellationToken ct);

    Task<ContentVersion?> VersionAsync(string versionId, CancellationToken ct);

    /// <summary>批量把 projectId 解析成项目摘要（依赖库只有 id，缺标题）。</summary>
    Task<IReadOnlyList<ContentHit>> LookupAsync(IReadOnlyList<string> projectIds, CancellationToken ct);
}

/// <summary>Modrinth 实现。始终只搜 Mod，排序用相关度（下载量作为选择时的兜底权重）。</summary>
public sealed class ModrinthCatalog : IModCatalog
{
    private readonly ModrinthClient _client = new();

    public async Task<IReadOnlyList<ContentHit>> SearchAsync(
        string text,
        string loader,
        string mcVersion,
        IReadOnlyList<string> categories,
        int limit,
        CancellationToken ct)
    {
        var query = new ContentQuery
        {
            Text = text,
            Kind = ContentKind.Mod,
            Loader = loader,
            McVersion = mcVersion,
            Categories = categories,
            Sort = ContentSort.Relevance,
            Limit = Math.Clamp(limit, 1, 20),
            Offset = 0,
        };

        var result = await _client.SearchAsync(query, ct).ConfigureAwait(false);
        return result.Hits.Where(hit => hit.Kind == ContentKind.Mod).ToList();
    }

    public async Task<IReadOnlyList<ContentVersion>> VersionsAsync(
        string projectId,
        string loader,
        string mcVersion,
        CancellationToken ct)
    {
        var query = new ContentQuery
        {
            Kind = ContentKind.Mod,
            Loader = loader,
            McVersion = mcVersion,
        };

        var versions = await _client.GetVersionsByProjectAsync(projectId, query, ct).ConfigureAwait(false);
        return versions;
    }

    public Task<ContentVersion?> VersionAsync(string versionId, CancellationToken ct)
        => _client.GetVersionAsync(versionId, ct);

    public async Task<IReadOnlyList<ContentHit>> LookupAsync(IReadOnlyList<string> projectIds, CancellationToken ct)
        => await _client.GetHitsAsync(projectIds, ct).ConfigureAwait(false);
}
