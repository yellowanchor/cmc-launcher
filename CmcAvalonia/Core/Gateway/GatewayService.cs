using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Core.Gateway;

/// <summary>网关运行状态。<see cref="Error"/> 时 <see cref="GatewayState.LastError"/> 一定有中文原因。</summary>
public enum GatewayStatus
{
    Stopped,
    Installing,
    Starting,
    Running,
    Error,
}

/// <summary>一次状态快照（record：后台线程整体替换再通知 UI，用 with 只改关心的一两个字段）。</summary>
public sealed record GatewayState
{
    public GatewayStatus Status { get; init; } = GatewayStatus.Stopped;

    /// <summary>实际监听端口；没启动过/没分配端口时为 0。</summary>
    public int Port { get; init; }

    public string? LastError { get; init; }

    /// <summary>安装进度百分比（0-100），-1 表示当前阶段没有可报告的进度。</summary>
    public int ProgressPercent { get; init; } = -1;

    /// <summary>给人看的阶段说明，例如「下载 38%」「解压 openlist.exe」。</summary>
    public string Stage { get; init; } = "";

    /// <summary>openlist.exe 是否已就位（决定徽章显示「未安装」还是「已停止」）。</summary>
    public bool Installed { get; init; }
}

/// <summary>
/// 打开 / 关闭网关开关时持久化的账号信息，落盘在 <c>CMC/gateway/account.json</c>。
///
/// 密码只存 DPAPI 密文（和 cloud.secret 同一套 <see cref="Dpapi"/>），这个文件被拷走也解不开。
/// </summary>
public sealed class GatewaySettings
{
    /// <summary>OpenList 管理账号，固定 admin。</summary>
    public string User { get; set; } = "admin";

    /// <summary>DPAPI(CurrentUser) 加密后的 Base64 密码。</summary>
    public string PasswordProtected { get; set; } = "";

    /// <summary>首次创建时间（ISO 8601），仅作诊断用。</summary>
    public string CreatedAt { get; set; } = "";
}

/// <summary>
/// 内置网盘网关（OpenList）。
///
/// 做的事：下载 openlist-windows-amd64.zip → 解出 openlist.exe → 写只监听 127.0.0.1 的
/// config.json → 起子进程 → 轮询 /ping 等它活过来 → 首次启动时用 <c>openlist admin set</c>
/// 设一个随机管理密码。之后用户在 OpenList 管理页里挂自己的网盘，云存档页就能通过
/// <c>http://127.0.0.1:&lt;port&gt;/dav</c> 存取（OpenList 把各家网盘统一暴露成 WebDAV）。
///
/// 全部数据都在 <c>&lt;dataRoot&gt;/CMC/gateway/</c>：exe、data/（OpenList 的 config.json 与
/// sqlite 库）、account.json。日志额外写一份 <c>CMC/logs/gateway.log</c>，方便出错时排查。
/// </summary>
public sealed class GatewayService
{
    /// <summary>OpenList 版本：写死是为了「同一个启动器版本下载到同一个二进制」，避免上游突发更新把功能搞坏。</summary>
    public const string ReleaseTag = "v4.2.10";

    private const string ReleaseAsset =
        "https://github.com/OpenListTeam/OpenList/releases/download/" + ReleaseTag + "/openlist-windows-amd64.zip";

    /// <summary>默认端口（OpenList 官方默认值）。</summary>
    public const int DefaultPort = 5244;

    /// <summary>默认端口被占用时的候选起点（规格要求 15244 起向上找）。</summary>
    private const int FallbackPortStart = 15244;

    private const int FallbackPortEnd = 15344;

    private const int PingTimeoutSeconds = 30;

    private static readonly object InstancesLock = new();
    private static readonly List<GatewayService> Instances = new();

    /// <summary>
    /// 进程退出兜底：即使界面没来得及调 <see cref="StopAsync"/>（崩溃、Alt+F4、任务管理器关窗），
    /// 也在 ProcessExit 里把子进程杀掉，避免 openlist.exe 残留占端口。
    /// </summary>
    static GatewayService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownAll();
    }

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    private Process? _process;
    private StreamWriter? _logWriter;
    private int _port;
    private bool _stoppedByUser = true;

    public GatewayService(CmcPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
        lock (InstancesLock) Instances.Add(this);
    }

    /// <summary>状态变化通知；可能在后台线程触发，订阅方自己切 UI 线程。</summary>
    public event Action<GatewayState>? StateChanged;

    public GatewayState State { get; private set; } = new();

    public int Port => _port;

    /// <summary>喂给云存档 WebDAV 客户端的地址（末尾不带斜杠，WebDavClient 会自己处理）。</summary>
    public string WebDavUrl => _port > 0 ? $"http://127.0.0.1:{_port}/dav" : "http://127.0.0.1:" + DefaultPort + "/dav";

    /// <summary>OpenList 管理页地址。</summary>
    public string AdminUrl => $"http://127.0.0.1:{(_port > 0 ? _port : DefaultPort)}/";

    public string GatewayDir => Path.Combine(_paths.DataDir, "gateway");

    public string DataDir => Path.Combine(GatewayDir, "data");

    public string BinaryPath => Path.Combine(GatewayDir, "openlist.exe");

    public string ConfigFile => Path.Combine(DataDir, "config.json");

    public string AccountFile => Path.Combine(GatewayDir, "account.json");

    public string LogFile => Path.Combine(_paths.DataDir, "logs", "gateway.log");

    /// <summary>exe 存在且像个正常二进制（Downloader 的 .part 残留不算）。</summary>
    public bool IsInstalled
    {
        get
        {
            try
            {
                var file = new FileInfo(BinaryPath);
                return file.Exists && file.Length > 8 * 1024 * 1024;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 按磁盘现状同步「已安装」标记。进程刚起来时 State 是默认值（Installed=false），
    /// 不调一次的话卡片会错误显示「未安装」，即使 gateway/openlist.exe 明明在。
    /// </summary>
    public void RefreshInstalledState()
    {
        if (State.Status is GatewayStatus.Running or GatewayStatus.Installing or GatewayStatus.Starting)
        {
            return;
        }

        var installed = IsInstalled;
        if (State.Installed == installed)
        {
            return;
        }

        Update(State with { Installed = installed, Stage = installed ? "已安装（未启动）" : "未安装" });
    }

    // ---------- 安装 ----------

    /// <summary>
    /// 确保 openlist.exe 就位：已存在直接跳过；否则按「镜像 → 直连 GitHub」顺序下载，
    /// 失败自动换源；先写 .part 再改名，最后解压 zip 取根目录里的 openlist.exe。
    /// </summary>
    public async Task EnsureBinaryAsync(IProgress<string>? log = null, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(GatewayDir);
        if (IsInstalled)
        {
            log?.Report($"openlist.exe 已存在（{Humanize(new FileInfo(BinaryPath).Length)}），跳过下载。");
            Update(State with { Installed = true, Stage = "已安装" });
            return;
        }

        // 之前中断留下的半截文件先清掉，否则解压会撞到坏 zip。
        var zip = Path.Combine(GatewayDir, "openlist.zip");
        var part = zip + ".part";
        TryDelete(part);
        TryDelete(zip);

        Update(new GatewayState
        {
            Status = GatewayStatus.Installing,
            Installed = false,
            ProgressPercent = 0,
            Stage = "准备下载 OpenList " + ReleaseTag,
        });

        var sources = DownloadSources().ToList();
        Exception? lastError = null;
        foreach (var url in sources)
        {
            ct.ThrowIfCancellationRequested();
            log?.Report("下载 OpenList " + ReleaseTag + "：" + url);
            Update(State with { Stage = "下载 " + ReleaseTag + "（0%）", ProgressPercent = 0 });
            try
            {
                await DownloadToFileAsync(url, part, progress, log, ct);
                if (!LooksLikeZip(part))
                {
                    // 镜像偶尔会用 200 返回一个 HTML 错误页，不能当成功。
                    throw new InvalidOperationException("下载到的不是 zip（可能是镜像返回了错误页）。");
                }
                File.Move(part, zip, overwrite: true);
                lastError = null;
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                log?.Report($"下载失败（{ex.Message}），换下一个源。");
                TryDelete(part);
            }
        }

        if (lastError is not null)
        {
            var message = "OpenList 下载失败：所有下载源都不可用。" + Environment.NewLine + "最后错误：" + lastError.Message;
            Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "下载失败" });
            throw new InvalidOperationException(message, lastError);
        }

        log?.Report("下载完成，解压 openlist.exe …");
        Update(State with { Stage = "解压 openlist.exe", ProgressPercent = 100 });
        try
        {
            ExtractExecutable(zip);
            TryDelete(zip);
        }
        catch (Exception ex)
        {
            Update(State with { Status = GatewayStatus.Error, LastError = "解压失败：" + ex.Message, Stage = "解压失败" });
            throw new InvalidOperationException("解压 OpenList 失败：" + ex.Message, ex);
        }

        if (!IsInstalled)
        {
            var message = "解压后没有找到 openlist.exe（压缩包结构可能变了）。";
            Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "安装失败" });
            throw new InvalidOperationException(message);
        }

        var size = Humanize(new FileInfo(BinaryPath).Length);
        log?.Report($"OpenList 已安装：{BinaryPath}（{size}）");
        Update(new GatewayState { Status = GatewayStatus.Stopped, Installed = true, Stage = "已安装 " + size });
    }

    /// <summary>候选下载源：gh-proxy 镜像优先（规格指定），其次其它 GitHub 反代，最后直连 GitHub。</summary>
    private static IEnumerable<string> DownloadSources()
    {
        // 本机实测：gh-proxy.com 能连通但只有 ~20 KB/s（57 MB 要下近一小时），
        // ghproxy.imciel.com 能跑满带宽；ghfast.top / ghproxy.net 在本机不通，留作兜底。
        yield return "https://gh-proxy.com/" + ReleaseAsset;
        yield return "https://ghproxy.imciel.com/" + ReleaseAsset;
        yield return "https://ghfast.top/" + ReleaseAsset;
        yield return "https://ghproxy.net/" + ReleaseAsset;
        yield return ReleaseAsset;
    }

    /// <summary>下载中途的平均速度低于这个值就判定「源失效」，换下一个（15 秒后才判定，避免误杀刚开始的连接）。</summary>
    private const long TooSlowBytesPerSecond = 60 * 1024;

    private async Task DownloadToFileAsync(string url, string destination, IProgress<double>? progress, IProgress<string>? log, CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long done = 0;
        var lastPercent = -1;
        var lastReport = DateTime.UtcNow;
        var started = DateTime.UtcNow;
        var speedChecked = false;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;

            // 15 秒时用平均速度判断这个源是不是「能连但基本不动」；否则 57 MB 会卡上一小时。
            if (!speedChecked && (DateTime.UtcNow - started) > TimeSpan.FromSeconds(15))
            {
                speedChecked = true;
                var speed = done / Math.Max(1, (DateTime.UtcNow - started).TotalSeconds);
                if (speed < TooSlowBytesPerSecond)
                {
                    throw new IOException($"镜像速度过慢（约 {speed / 1024:0} KB/s），换下一个源。");
                }
            }

            if (total > 0)
            {
                var percent = (int)Math.Clamp(done * 100 / total, 0, 100);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(percent / 100d);
                    Update(State with
                    {
                        Status = GatewayStatus.Installing,
                        ProgressPercent = percent,
                        Stage = $"下载中 {percent}%（{Humanize(done)} / {Humanize(total)}）",
                    });
                }
            }

            // 每 3 秒往日志里写一行，避免 60 MB 下载过程 UI 日志毫无反馈。
            if (DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(3))
            {
                lastReport = DateTime.UtcNow;
                log?.Report(total > 0
                    ? $"下载中 {Humanize(done)} / {Humanize(total)}"
                    : $"下载中 {Humanize(done)}");
            }
        }

        await target.FlushAsync(ct);
        if (total > 0 && done != total)
        {
            throw new IOException($"下载不完整（{done} / {total} 字节）。");
        }
    }

    private static bool LooksLikeZip(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>zip 内是根目录平铺的 openlist.exe（旁边还有 LICENSE、README），按文件名取。</summary>
    private void ExtractExecutable(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        var entry = archive.Entries.FirstOrDefault(candidate =>
            string.Equals(Path.GetFileName(candidate.FullName), "openlist.exe", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            throw new InvalidOperationException("压缩包里没有 openlist.exe。");
        }
        entry.ExtractToFile(BinaryPath, overwrite: true);
    }

    // ---------- 配置 ----------

    /// <summary>
    /// 写 OpenList 的 config.json：只监听 127.0.0.1（安全，不对局域网暴露），
    /// sqlite 库、临时目录、bleve 索引、日志全部落在 data/ 下。
    /// 已存在且端口没变就不动（保留用户/上游写进去的其它字段）。
    /// </summary>
    public bool EnsureConfig(int port)
    {
        Directory.CreateDirectory(DataDir);
        var existing = TryReadObject(ConfigFile);
        var existingPort = ReadInt(existing, "scheme", "http_port");
        var existingAddress = ReadString(existing, "scheme", "address");
        var existingJwt = ReadString(existing, null, "jwt_secret");
        var existingDbFile = ReadString(existing, "database", "db_file");
        var desiredDbFile = Slash(Path.Combine(DataDir, "data.db"));
        if (existing is not null && existingPort == port && existingAddress == "127.0.0.1" &&
            existingJwt.Length > 0 && string.Equals(existingDbFile, desiredDbFile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var jwt = existingJwt.Length > 0 ? existingJwt : RandomHex(32);
        var root = existing ?? new JsonObject();
        root["force"] = false;
        root["site_url"] = "";
        root["cdn"] = "";
        root["jwt_secret"] = jwt;
        root["token_expires_in"] = 48;

        var database = root["database"] as JsonObject ?? new JsonObject();
        database["type"] = "sqlite3";
        database["host"] = "";
        database["port"] = 0;
        database["user"] = "";
        database["password"] = "";
        database["name"] = "data.db";
        database["db_file"] = desiredDbFile;
        database["table_prefix"] = "x_";
        database["ssl_mode"] = "";
        database["dsn"] = "";
        root["database"] = database;

        var scheme = root["scheme"] as JsonObject ?? new JsonObject();
        scheme["address"] = "127.0.0.1";
        scheme["http_port"] = port;
        scheme["https_port"] = -1;
        scheme["force_https"] = false;
        scheme["cert_file"] = "";
        scheme["key_file"] = "";
        scheme["unix_file"] = "";
        scheme["unix_file_perm"] = "";
        scheme["enable_h2c"] = false;
        scheme["h2c_port"] = 0;
        root["scheme"] = scheme;

        root["temp_dir"] = Slash(Path.Combine(DataDir, "temp"));
        root["bleve_dir"] = Slash(Path.Combine(DataDir, "bleve"));
        var log = root["log"] as JsonObject ?? new JsonObject();
        log["enable"] = true;
        log["name"] = Slash(Path.Combine(DataDir, "log", "data.log"));
        log["max_size"] = 50;
        log["max_backups"] = 30;
        log["max_age"] = 28;
        log["compress"] = false;
        root["log"] = log;

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(DataDir);
        var temp = ConfigFile + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, ConfigFile, overwrite: true);
        return true;
    }

    // ---------- 启动 / 停止 ----------

    /// <summary>
    /// 起 openlist 子进程并等 /ping 返回 pong。端口默认 5244，被占用就从 15244 往上找。
    /// 超时 30 秒，失败时把 gateway.log 的最后 20 行拼进异常里，便于直接定位。
    /// </summary>
    public async Task<int> StartAsync(IProgress<string>? log = null)
    {
        if (_process is { HasExited: false } && _port > 0 && State.Status == GatewayStatus.Running)
        {
            log?.Report($"网关已在运行：{WebDavUrl}");
            return _port;
        }
        if (!IsInstalled)
        {
            throw new InvalidOperationException("还没有安装 openlist.exe：先点「一键启用」（会自动下载）。");
        }

        var port = FindFreePort();
        if (EnsureConfig(port))
        {
            log?.Report($"已写入网关配置：{ConfigFile}（仅监听 127.0.0.1:{port}）");
        }

        _port = port;
        _stoppedByUser = false;
        Update(new GatewayState
        {
            Status = GatewayStatus.Starting,
            Port = port,
            Installed = true,
            Stage = $"启动 openlist（127.0.0.1:{port}）",
        });

        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        _logWriter = new StreamWriter(
            new FileStream(LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        { AutoFlush = true };
        WriteLog($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} 启动网关（OpenList {ReleaseTag}） ====");
        WriteLog($"命令：\"{BinaryPath}\" server --data \"{DataDir}\"（工作目录 {GatewayDir}）");

        var psi = new ProcessStartInfo
        {
            FileName = BinaryPath,
            WorkingDirectory = GatewayDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("server");
        psi.ArgumentList.Add("--data");
        psi.ArgumentList.Add(DataDir);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => OnProcessLine(args.Data);
        process.ErrorDataReceived += (_, args) => OnProcessLine(args.Data);
        process.Exited += (_, _) => OnProcessExited(process);
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Process.Start 返回 false。");
            }
        }
        catch (Exception ex)
        {
            var message = "启动 openlist.exe 失败：" + ex.Message +
                          (ex is System.ComponentModel.Win32Exception
                              ? "\n（如果启动器以低权限运行，子进程可能被系统拒绝；可改用「手动启动 openlist」的方式连接。）"
                              : "");
            WriteLog("启动失败：" + ex.Message);
            Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "启动失败" });
            throw new InvalidOperationException(message, ex);
        }

        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        WriteLog($"已拉起进程 PID={process.Id}，等待 http://127.0.0.1:{port}/ping …");
        log?.Report($"openlist 已启动（PID {process.Id}），等待 http://127.0.0.1:{port}/ping …");

        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(PingTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                var message = $"openlist 启动后立刻退出了（退出码 {process.ExitCode}）。{Environment.NewLine}{TailLog(20)}";
                WriteLog(message);
                _stoppedByUser = false;
                Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "启动失败" });
                throw new InvalidOperationException(message);
            }

            try
            {
                var text = await http.GetStringAsync($"http://127.0.0.1:{port}/ping");
                if (text.Trim().Equals("pong", StringComparison.OrdinalIgnoreCase))
                {
                    WriteLog($"ping 成功：pong（PID {process.Id}，端口 {port}）");
                    log?.Report($"网关已就绪：{WebDavUrl}");
                    Update(new GatewayState
                    {
                        Status = GatewayStatus.Running,
                        Port = port,
                        Installed = true,
                        Stage = $"已启动 :{port}",
                    });
                    return port;
                }
            }
            catch (Exception)
            {
                // 还没起来，继续等。
            }

            await Task.Delay(500);
        }

        var timeoutMessage = $"启动超时（{PingTimeoutSeconds} 秒）：openlist 没有在 127.0.0.1:{port} 响应 /ping。" +
                             Environment.NewLine + TailLog(20);
        WriteLog(timeoutMessage);
        await StopAsync();
        Update(State with { Status = GatewayStatus.Error, LastError = timeoutMessage, Stage = "启动超时" });
        throw new InvalidOperationException(timeoutMessage);
    }

    /// <summary>停掉子进程（连同它的子进程）。幂等。</summary>
    public async Task StopAsync()
    {
        _stoppedByUser = true;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    WriteLog($"停止网关（PID {process.Id}）");
                    process.Kill(entireProcessTree: true);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await process.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception ex)
            {
                WriteLog("停止进程时出错：" + ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        CloseLogWriter();
        _port = 0;
        Update(new GatewayState
        {
            Status = GatewayStatus.Stopped,
            Port = 0,
            Installed = IsInstalled,
            Stage = "已停止",
        });
    }

    /// <summary>进程自己退出（崩溃/被杀）时把状态切到 Error，并把原因写进日志。</summary>
    private void OnProcessExited(Process process)
    {
        if (_stoppedByUser) return;
        var code = -1;
        try { code = process.ExitCode; } catch (InvalidOperationException) { }
        WriteLog($"openlist 进程已退出（退出码 {code}）");
        if (State.Status is GatewayStatus.Running or GatewayStatus.Starting)
        {
            Update(new GatewayState
            {
                Status = GatewayStatus.Error,
                Port = _port,
                Installed = IsInstalled,
                LastError = $"openlist 进程意外退出（退出码 {code}），详见 CMC/logs/gateway.log。",
                Stage = "进程已退出",
            });
        }
    }

    /// <summary>应用退出时的兜底：同步杀进程，不等待异步清理。</summary>
    public void KillForShutdown()
    {
        try
        {
            _stoppedByUser = true;
            var process = _process;
            _process = null;
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
            CloseLogWriter();
        }
        catch (Exception)
        {
            // 退出路径上不抛异常。
        }
    }

    /// <summary>杀掉本进程创建过的所有网关子进程（MainWindow.Closing / ProcessExit 调用）。</summary>
    public static void ShutdownAll()
    {
        GatewayService[] all;
        lock (InstancesLock) all = Instances.ToArray();
        foreach (var service in all) service.KillForShutdown();
    }

    // ---------- 管理账号 ----------

    /// <summary>
    /// 确保网关上有可用的 admin 账号，并把密码加密存进 account.json。
    /// OpenList v4 不再在首次启动时自动建 admin（数据库里只有 guest），
    /// 而是由前端首次访问的「初始化向导」调用 <c>POST /api/public/init/setup</c> 创建管理员；
    /// 已经初始化过（比如用户自己开过管理页、或上次启用过）则用 <c>openlist admin set</c> 重置成新随机密码。
    /// 已有 account.json 且能在网关上认证通过就直接复用，不覆盖用户自己改过的密码。
    /// </summary>
    public async Task<GatewaySettings> EnsureAdminAsync(IProgress<string>? log = null)
    {
        var existing = LoadAccount();
        if (existing is not null && !string.IsNullOrEmpty(AdminPassword) && await VerifyAdminAsync(AdminPassword, log))
        {
            log?.Report("管理账号已就绪（admin，密码已用 DPAPI 加密保存）。");
            if (State.LastError is not null) Update(State with { LastError = null });
            return existing;
        }

        var password = RandomPassword(16);
        var initialized = await IsInitializedAsync();

        if (!initialized)
        {
            log?.Report("首次启用：创建 OpenList 管理账号 …");
            if (!await PostInitSetupAsync("admin", password))
            {
                var message = "创建管理账号失败：POST /api/public/init/setup 没有返回成功。" +
                              Environment.NewLine + TailLog(20);
                WriteLog(message);
                Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "创建账号失败" });
                throw new InvalidOperationException(message);
            }
            WriteLog("管理账号已创建：admin / ********（初始化向导接口 init/setup）");
        }
        else
        {
            log?.Report("网关已初始化：用 openlist admin set 重置管理密码 …");
            var (exitCode, output) = await Task.Run(
                () => RunCli(new[] { "admin", "set", password, "--data", DataDir }, 60_000));
            if (exitCode != 0 || !output.Contains("admin", StringComparison.OrdinalIgnoreCase))
            {
                var message = $"设置管理密码失败（openlist admin set 退出码 {exitCode}）。{Environment.NewLine}{output}";
                WriteLog(message);
                Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "设置密码失败" });
                throw new InvalidOperationException(message);
            }
            WriteLog("管理密码已重置：admin / ********（已加密保存）");
        }

        if (!await VerifyAdminAsync(password, log))
        {
            var message = "管理账号验证失败：WebDAV PROPFIND 用 admin 认证没通过。" +
                          Environment.NewLine + TailLog(20);
            WriteLog(message);
            Update(State with { Status = GatewayStatus.Error, LastError = message, Stage = "账号验证失败" });
            throw new InvalidOperationException(message);
        }

        log?.Report("管理账号已就绪：admin（密码用 DPAPI 加密保存在 CMC/gateway/account.json）");
        var settings = new GatewaySettings
        {
            User = "admin",
            PasswordProtected = Dpapi.Protect(password),
            CreatedAt = DateTime.Now.ToString("o"),
        };
        SaveAccount(settings);
        _adminPassword = password;
        return settings;
    }

    /// <summary>
    /// 网关自检：用启动器自己的 HttpClient（<c>UseProxy = false</c>）对 <c>/dav</c> 发 PROPFIND，
    /// 再 MKCOL 一下远端目录，确保「云存档」页马上就能列目录/上传。
    /// 不走 Core/Cloud/WebDavClient 是因为它用系统默认代理设置，在部分机器上连本机地址会卡住。
    /// </summary>
    public async Task<string> SelfCheckAsync(string remoteDir, string password, IProgress<string>? log = null)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("还没有网关管理密码，无法验证 WebDAV。请重新点一次「一键启用」。");
        }

        var root = WebDavUrl;
        var user = "admin";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));

        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

        async Task<int> SendAsync(HttpMethod method, string url, bool withBody)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("Authorization", "Basic " + token);
            if (withBody) request.Headers.TryAddWithoutValidation("Depth", "0");
            if (withBody)
            {
                request.Content = new StringContent(
                    "<?xml version=\"1.0\"?><D:propfind xmlns:D=\"DAV:\"><D:prop><D:displayname/></D:prop></D:propfind>",
                    Encoding.UTF8,
                    "application/xml");
            }
            using var response = await http.SendAsync(request);
            return (int)response.StatusCode;
        }

        var rootCode = await SendAsync(new HttpMethod("PROPFIND"), root, withBody: true);
        WriteLog($"自检：PROPFIND {root} → HTTP {rootCode}");
        if (rootCode is 401 or 403)
        {
            throw new InvalidOperationException($"WebDAV 认证失败（HTTP {rootCode}）：网关上的 admin 密码和启动器保存的不一致。");
        }
        if (rootCode is not (200 or 207))
        {
            throw new InvalidOperationException($"WebDAV 自检失败：PROPFIND {root} 返回 HTTP {rootCode}。");
        }

        var dir = (remoteDir ?? "").Trim().Trim('/');
        var message = $"连接成功：{root}（WebDAV 可用，认证通过）";
        if (dir.Length > 0)
        {
            var dirUrl = root.TrimEnd('/') + "/" + Uri.EscapeDataString(dir) + "/";
            var mkcolCode = await SendAsync(new HttpMethod("MKCOL"), dirUrl, withBody: false);
            WriteLog($"自检：MKCOL {dirUrl} → HTTP {mkcolCode}");
            // 201 新建成功；405 已存在（RFC 4918 允许）；200/204/301 也算目录可用。
            if (mkcolCode is 200 or 201 or 204 or 301 or 405)
            {
                message = $"连接成功：{root}（WebDAV 可用，认证通过，远端目录 {dir}/ 已就绪）";
            }
            else if (mkcolCode is 401 or 403 or 404 or 409 or 507)
            {
                // 全新网关还没挂载任何网盘时，DAV 根目录没有可写位置，MKCOL 会 403「storage not found」。
                // 这是正常的「等你去挂网盘」状态，不该把一键启用判失败。
                message = $"连接成功：{root}（WebDAV 可用，认证通过）。远端目录 {dir}/ 还没建出来：" +
                          "先在管理页挂载一个网盘，再回来点「测试连接」即可。";
                WriteLog($"自检：远端目录 {dir}/ 暂不可写（HTTP {mkcolCode}），等待挂载网盘。");
            }
            else
            {
                throw new InvalidOperationException($"创建远端目录失败：MKCOL {dirUrl} 返回 HTTP {mkcolCode}。");
            }
        }

        log?.Report(message);
        return message;
    }

    /// <summary>GET /api/public/init_status，判断网关是否已完成初始化（是否已有管理员）。</summary>
    private async Task<bool> IsInitializedAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            var text = await http.GetStringAsync($"http://127.0.0.1:{_port}/api/public/init_status");
            var root = JsonNode.Parse(text) as JsonObject;
            return root?["data"]?["initialized"]?.GetValue<bool>() == true;
        }
        catch (Exception ex)
        {
            WriteLog("读取 init_status 失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>POST /api/public/init/setup 创建管理员（OpenList v4 首次初始化的正式入口）。</summary>
    private async Task<bool> PostInitSetupAsync(string user, string password)
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var body = new JsonObject
            {
                ["username"] = user,
                ["password"] = password,
                ["site_title"] = "CMC 云存档网关",
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"http://127.0.0.1:{_port}/api/public/init/setup", content);
            var text = await response.Content.ReadAsStringAsync();
            WriteLog($"init/setup 返回 HTTP {(int)response.StatusCode}：{Trim(text, 300)}");
            return response.IsSuccessStatusCode &&
                   (JsonNode.Parse(text) as JsonObject)?["code"]?.GetValue<int>() == 200;
        }
        catch (Exception ex)
        {
            WriteLog("init/setup 调用失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>用 admin 账号对 /dav 发 PROPFIND（Depth: 0），200/207 视为认证通过。</summary>
    private async Task<bool> VerifyAdminAsync(string? password, IProgress<string>? log = null)
    {
        if (string.IsNullOrEmpty(password) || _port <= 0) return false;
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), WebDavUrl);
            request.Headers.Add("Depth", "0");
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + password));
            request.Headers.Add("Authorization", "Basic " + token);
            using var response = await http.SendAsync(request);
            var code = (int)response.StatusCode;
            WriteLog($"账号验证：PROPFIND {WebDavUrl} → HTTP {code}");
            return code is 200 or 207;
        }
        catch (Exception ex)
        {
            WriteLog("账号验证请求失败：" + ex.Message);
            return false;
        }
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "…";

    /// <summary>保存的账号；没有 account.json 返回 null。</summary>
    public GatewaySettings? LoadAccount()
    {
        if (!File.Exists(AccountFile)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(AccountFile, Encoding.UTF8)) as JsonObject;
            if (root is null) return null;
            return new GatewaySettings
            {
                User = root["user"]?.GetValue<string>() ?? "admin",
                PasswordProtected = root["password"]?.GetValue<string>() ?? "",
                CreatedAt = root["createdAt"]?.GetValue<string>() ?? "",
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SaveAccount(GatewaySettings settings)
    {
        Directory.CreateDirectory(GatewayDir);
        var root = new JsonObject
        {
            ["user"] = settings.User,
            ["password"] = settings.PasswordProtected,
            ["protectedBy"] = "dpapi",
            ["createdAt"] = settings.CreatedAt,
            ["note"] = "password 是 DPAPI(CurrentUser) 加密后的 Base64，不是明文",
        };
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var temp = AccountFile + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, AccountFile, overwrite: true);
    }

    private string? _adminPassword;

    /// <summary>解密后的管理密码；account.json 缺失/解不开返回 null。</summary>
    public string? AdminPassword
    {
        get
        {
            if (!string.IsNullOrEmpty(_adminPassword)) return _adminPassword;
            var settings = LoadAccount();
            if (settings is null) return null;
            _adminPassword = Dpapi.Unprotect(settings.PasswordProtected);
            return _adminPassword;
        }
    }

    // ---------- 内部小工具 ----------

    private (int ExitCode, string Output) RunCli(IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = BinaryPath,
            WorkingDirectory = GatewayDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 openlist.exe。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException($"openlist 命令超时（{timeoutMs / 1000} 秒）：{string.Join(" ", args)}");
        }
        process.WaitForExit();
        var output = (SafeResult(stdout) + Environment.NewLine + SafeResult(stderr)).Trim();
        return (process.ExitCode, output);
    }

    private static string SafeResult(Task<string> task)
    {
        try { return task.Wait(2000) ? task.Result : ""; } catch (Exception) { return ""; }
    }

    private int FindFreePort()
    {
        if (IsPortFree(DefaultPort)) return DefaultPort;
        for (var port = FallbackPortStart; port <= FallbackPortEnd; port++)
        {
            if (IsPortFree(port)) return port;
        }
        throw new InvalidOperationException($"端口 {DefaultPort} 被占用，{FallbackPortStart}-{FallbackPortEnd} 里也没有空闲端口。");
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private void Update(GatewayState state)
    {
        lock (_gate)
        {
            State = state;
        }
        try { StateChanged?.Invoke(state); } catch (Exception) { }
    }

    private void OnProcessLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        WriteLog(line);
        // 只把关键行转发到启动器日志，避免 OpenList 的每条 HTTP 访问日志刷屏。
        var important = line.Contains("error", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("fail", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("panic", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("listen", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("start server", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("admin", StringComparison.OrdinalIgnoreCase);
        if (important) _log("[gateway] " + line.Trim());
    }

    private void WriteLog(string line)
    {
        try
        {
            _logWriter?.WriteLine(line);
        }
        catch (Exception)
        {
            // 日志写不进去不能影响主流程。
        }
    }

    private void CloseLogWriter()
    {
        try { _logWriter?.Dispose(); } catch (Exception) { }
        _logWriter = null;
    }

    /// <summary>读 gateway.log 最后 N 行（启动失败时要靠它说明原因）。</summary>
    public string TailLog(int lines)
    {
        try
        {
            if (!File.Exists(LogFile)) return "（还没有 gateway.log）";
            using var stream = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var all = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                all.Add(line);
                if (all.Count > lines * 4) all.RemoveRange(0, all.Count - lines * 2);
            }
            var tail = all.Skip(Math.Max(0, all.Count - lines));
            return "gateway.log 最后 " + lines + " 行：" + Environment.NewLine + string.Join(Environment.NewLine, tail);
        }
        catch (Exception ex)
        {
            return "（读取 gateway.log 失败：" + ex.Message + "）";
        }
    }

    private static JsonObject? TryReadObject(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            return JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int ReadInt(JsonObject? root, string section, string key)
    {
        var value = (root?[section] as JsonObject)?[key];
        return value is JsonValue json && json.TryGetValue<int>(out var result) ? result : -1;
    }

    private static string ReadString(JsonObject? root, string? section, string key)
    {
        var value = section is null ? root?[key] : (root?[section] as JsonObject)?[key];
        return value is JsonValue json && json.TryGetValue<string>(out var result) ? result : "";
    }

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static string RandomPassword(int length)
    {
        // 去掉容易混淆的 0/O/1/l/I，方便用户需要时手输。
        const string alphabet = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var builder = new StringBuilder(length);
        foreach (var value in bytes) builder.Append(alphabet[value % alphabet.Length]);
        return builder.ToString();
    }

    private static string Slash(string path) => path.Replace('\\', '/');

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Humanize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024) return (bytes / 1024d).ToString("0.0") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024d / 1024).ToString("0.0") + " MB";
        return (bytes / 1024d / 1024 / 1024).ToString("0.00") + " GB";
    }
}
