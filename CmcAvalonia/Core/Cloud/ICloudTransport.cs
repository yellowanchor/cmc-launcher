using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CmcAvalonia.Core.Cloud;

/// <summary>
/// 远端目录里的一个条目（文件或目录）。两种传输方式（WebDAV / OpenList HTTP API）共用，
/// 上层 <see cref="CloudSaves"/> 只认这个类型，不再关心底下说的是 PROPFIND 还是 /api/fs/list。
/// </summary>
public sealed class RemoteEntry
{
    /// <summary>条目名（不含路径），例如 <c>我的世界.zip</c>。</summary>
    public string Name { get; init; } = "";

    /// <summary>相对传输根目录的路径（例如 <c>mcsave/实例/包.zip</c>），已解码，不带首尾斜杠。</summary>
    public string RelativePath { get; init; } = "";

    public bool IsDirectory { get; init; }

    /// <summary>字节数；服务器没给时是 -1。</summary>
    public long Size { get; init; } = -1;

    public DateTimeOffset? Modified { get; init; }
}

/// <summary>
/// 传输层错误。Message 是可以直接展示给用户的中文，StatusCode 为 0 表示网络层失败
/// （连不上 / 超时 / 地址不合法）；404 表示「远端还没有这个目录/文件」。
/// </summary>
public sealed class CloudTransportException : Exception
{
    public CloudTransportException(string message, int statusCode = 0, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>
/// 云存档的传输接口：只做 6 个动作。
///
/// 为什么要有这层：内置网关 OpenList 的 <c>/dav</c> 对 admin 是只读的（MKCOL/PUT 一律 403），
/// 只有 HTTP API 能写；而外部真网盘（坚果云 / Nextcloud / AList）走 WebDAV 才是标准做法。
/// 上层 <see cref="CloudSaves"/> 因此只依赖接口，具体用哪条路在 <see cref="CloudTransportFactory"/> 里决定。
/// </summary>
public interface ICloudTransport : IDisposable
{
    /// <summary>机器可读的方式名：<c>webdav</c> / <c>openlist</c>。</summary>
    string Kind { get; }

    /// <summary>给界面显示的中文名字：「WebDAV」/「内置网关 API」。</summary>
    string DisplayName { get; }

    /// <summary>实际使用的根地址（WebDAV 是 /dav 根；OpenList 是 http://127.0.0.1:端口）。</summary>
    string BaseUrl { get; }

    /// <summary>列目录（不含目录自身）。目录不存在时抛 StatusCode=404 的 <see cref="CloudTransportException"/>。</summary>
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default);

    /// <summary>逐级创建目录；已存在也算成功。</summary>
    Task<bool> EnsureDirAsync(string path, CancellationToken ct = default);

    /// <summary>上传本地文件（支持大文件 + 进度 0..1）。父目录不存在时由实现自动创建。</summary>
    Task UploadAsync(string localFile, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>下载到本地文件（先写 .part 再改名），进度 0..1。</summary>
    Task DownloadAsync(string remotePath, string localFile, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>删除文件或目录；目标不存在时视为成功。</summary>
    Task DeleteAsync(string remotePath, CancellationToken ct = default);

    /// <summary>远端路径是否存在（文件或目录）。</summary>
    Task<bool> ExistsAsync(string path, CancellationToken ct = default);

    /// <summary>「测试连接」按钮用：成功返回一句中文说明，失败抛 <see cref="CloudTransportException"/>。</summary>
    Task<string> TestAsync(CancellationToken ct = default);
}
