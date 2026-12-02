using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Auth;

/// <summary>
/// authlib-injector 的下载与缓存。文件固定放在 CMC/authlib/authlib-injector.jar。
/// 下载失败不抛异常，返回 null 并写日志，由调用方决定是否继续启动。
/// </summary>
public static class AuthlibInjector
{
    private static readonly string[] MetadataUrls =
    {
        "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/latest.json",
        "https://raw.githubusercontent.com/yushijinhun/authlib-injector/build/artifact/latest.json",
        "https://authlib-injector.yushi.moe/artifact/latest.json",
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    public static string JarPath(CmcPaths paths) => Path.Combine(paths.DataDir, "authlib", "authlib-injector.jar");

    public static async Task<string?> EnsureJarAsync(CmcPaths paths, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var target = JarPath(paths);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);

        if (File.Exists(target))
        {
            if (LooksLikeJar(target))
            {
                log?.Invoke($"authlib-injector：已存在 {target}");
                return target;
            }
            try
            {
                var bad = target + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(target, bad, overwrite: false);
                log?.Invoke($"authlib-injector：现有文件不是有效 jar，已改名到 {Path.GetFileName(bad)} 并重新下载");
            }
            catch (Exception error)
            {
                log?.Invoke($"authlib-injector：现有文件无效且无法移动（{error.Message}），尝试覆盖下载");
            }
        }

        for (var i = 0; i < MetadataUrls.Length; i++)
        {
            var metadataUrl = MetadataUrls[i];
            try
            {
                log?.Invoke($"authlib-injector：尝试下载源 {i + 1}/{MetadataUrls.Length} {metadataUrl}");
                using var metaResponse = await Http.GetAsync(metadataUrl, cancellationToken).ConfigureAwait(false);
                if (!metaResponse.IsSuccessStatusCode)
                {
                    log?.Invoke($"authlib-injector：源 {i + 1} 返回 HTTP {(int)metaResponse.StatusCode}，换下一个");
                    continue;
                }

                var metaText = await metaResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (JsonNode.Parse(metaText) is not JsonObject meta)
                {
                    log?.Invoke($"authlib-injector：源 {i + 1} 的 latest.json 不是对象，换下一个");
                    continue;
                }

                var downloadUrl = Str(meta, "download_url");
                if (downloadUrl.Length == 0)
                {
                    log?.Invoke($"authlib-injector：源 {i + 1} 缺少 download_url，换下一个");
                    continue;
                }
                downloadUrl = new Uri(new Uri(metadataUrl), downloadUrl).ToString();
                var expectedSha = "";
                if (meta["checksums"] is JsonObject checksums) expectedSha = Str(checksums, "sha256");

                var temp = target + ".tmp";
                log?.Invoke($"authlib-injector：从 {downloadUrl} 下载");
                using (var download = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                           .ConfigureAwait(false))
                {
                    if (!download.IsSuccessStatusCode)
                    {
                        log?.Invoke($"authlib-injector：下载返回 HTTP {(int)download.StatusCode}，换下一个源");
                        continue;
                    }
                    await using (var source = await download.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var file = File.Create(temp))
                    {
                        await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!LooksLikeJar(temp))
                {
                    log?.Invoke("authlib-injector：下载到的文件不是有效 jar，换下一个源");
                    TryDelete(temp);
                    continue;
                }

                if (expectedSha.Length > 0)
                {
                    var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(temp, cancellationToken).ConfigureAwait(false)))
                        .ToLowerInvariant();
                    if (!string.Equals(actual, expectedSha.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                    {
                        log?.Invoke($"authlib-injector：SHA-256 校验失败（期望 {expectedSha}，实际 {actual}），换下一个源");
                        TryDelete(temp);
                        continue;
                    }
                }

                File.Move(temp, target, overwrite: true);
                log?.Invoke($"authlib-injector：下载完成 {target}（来源 {metadataUrl}）");
                return target;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                log?.Invoke($"authlib-injector：源 {i + 1} 失败：{error.Message}");
            }
        }

        log?.Invoke("authlib-injector：所有下载源都失败了。请手动把 authlib-injector.jar 放到 CMC/authlib/ 后重试。");
        return null;
    }

    private static bool LooksLikeJar(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) return false;
            using var stream = File.OpenRead(path);
            var header = new byte[2];
            var read = stream.Read(header, 0, 2);
            return read == 2 && header[0] == 0x50 && header[1] == 0x4B;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略清理失败。
        }
    }

    private static string Str(JsonObject json, string key)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is null) return "";
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text ?? "" : "";
    }
}
