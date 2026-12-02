using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// <see cref="ICloudTransport"/> 的 WebDAV 实现：全部沿用 <see cref="WebDavClient"/> 的既有逻辑
/// （逐级 MKCOL、PUT、GET、DELETE，中文错误翻译都在那边），这里只做类型转换。
/// 外部真网盘（坚果云 / Nextcloud / 群晖 / Alist）走这条。
/// </summary>
public sealed class WebDavTransport : ICloudTransport
{
    private readonly WebDavClient _client;

    public WebDavTransport(string url, string user, string password, TimeSpan? timeout = null)
    {
        _client = new WebDavClient(url, user, password, timeout);
    }

    /// <summary>包一层现成的客户端（自测/调试用，不转移所有权以外的东西）。</summary>
    public WebDavTransport(WebDavClient client)
    {
        _client = client;
    }

    public string Kind => CloudTransportFactory.WebDavMode;

    public string DisplayName => CloudTransportFactory.Describe(CloudTransportFactory.WebDavMode);

    public string BaseUrl => _client.BaseUrl;

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default)
    {
        try
        {
            var entries = await _client.ListAsync(dir, ct).ConfigureAwait(false);
            return entries.Select(entry => new RemoteEntry
            {
                Name = entry.Name,
                RelativePath = entry.RelativePath,
                IsDirectory = entry.IsDirectory,
                Size = entry.Size,
                Modified = entry.Modified,
            }).ToArray();
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task<bool> EnsureDirAsync(string path, CancellationToken ct = default)
    {
        try
        {
            return await _client.EnsureCollectionAsync(path, ct).ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task UploadAsync(string localFile, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            await _client.UploadAsync(localFile, remotePath, progress, ct).ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task DownloadAsync(string remotePath, string localFile, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            await _client.DownloadAsync(remotePath, localFile, progress, ct).ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        try
        {
            await _client.DeleteAsync(remotePath, ct).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (ex.StatusCode == 404)
        {
            // 目标本来就不在 = 删除成功（和 WebDavClient 的语义保持一致）。
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await _client.ListAsync(path, ct).ConfigureAwait(false);
            return true;
        }
        catch (WebDavException ex) when (ex.StatusCode == 404)
        {
            return false;
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        try
        {
            return await _client.TestAsync().ConfigureAwait(false);
        }
        catch (WebDavException ex)
        {
            throw new CloudTransportException(ex.Message, ex.StatusCode, ex);
        }
    }

    public void Dispose() => _client.Dispose();
}
