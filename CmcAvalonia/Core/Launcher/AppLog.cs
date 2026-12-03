using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>日志类别：决定一行日志落到哪个文件。</summary>
public enum LogCategory
{
    /// <summary>启动器运行日志：UI 操作、实例扫描、设置保存、账号、网关、杂项。</summary>
    Launcher,

    /// <summary>游戏日志：一次启动一个文件，java 的 stdout/stderr 与退出信息。</summary>
    Game,

    /// <summary>下载日志：安装/下载任务的行（任务创建、阶段切换、失败、完成/取消）。</summary>
    Download,
}

/// <summary>
/// 日志分流器：把原先「一锅烩」的日志按类别写到不同文件，同时继续写一份汇总 <c>latest.log</c>（行为与旧版一致）。
///
/// 落盘位置统一在 <c>CMC/logs/</c>：
/// <list type="bullet">
/// <item>启动器运行日志 → <c>CMC/logs/launcher-YYYYMMDD.log</c>（每天一个，8 MB 轮转 → <c>launcher-YYYYMMDD.1.log</c>）</item>
/// <item>游戏日志 → <c>CMC/logs/game/&lt;实例id&gt;-YYYYMMDD-HHmmss.log</c>（每次启动一个，永不覆盖）</item>
/// <item>下载日志 → <c>CMC/logs/download/YYYYMMDD.log</c>（每天一个）</item>
/// <item>汇总 → <c>CMC/logs/latest.log</c>（三类并集，8 MB 轮转 → <c>latest.1.log</c>）</item>
/// </list>
///
/// 写盘全部 try/catch 吞异常：日志失败不能影响主流程。行格式统一为 <c>[HH:mm:ss] 内容</c>（由 <see cref="GameLog"/> 加）。
/// 未调用 <see cref="Init"/> 时（例如 CLI 自测入口）所有写入静默丢弃，不抛异常。
/// </summary>
public static class AppLog
{
    /// <summary>游戏日志文件名：<c>&lt;实例id&gt;-yyyyMMdd-HHmmss[-N].log</c>（-N 是同一秒重复启动的序号）。</summary>
    private static readonly Regex GameLogName = new(
        @"^(?<id>.+)-(?<stamp>\d{8}-\d{6})(?:-(?<seq>\d+))?$",
        RegexOptions.CultureInvariant);

    private static readonly object Gate = new();

    private static CmcPaths? _paths;
    private static GameLog? _latest;
    private static GameLog? _launcher;
    private static GameLog? _download;
    private static GameLog? _game;
    private static string _launcherDay = string.Empty;
    private static string _downloadDay = string.Empty;
    private static string? _gamePath;

    /// <summary>以今天日期命名的启动器日志路径（未 Init 时为 null）。</summary>
    public static string? LauncherLogPath
    {
        get
        {
            lock (Gate)
            {
                return _paths is null ? null : Path.Combine(LogsDir(_paths), "launcher-" + Today() + ".log");
            }
        }
    }

    /// <summary>以今天日期命名的下载日志路径（未 Init 时为 null）。</summary>
    public static string? DownloadLogPath
    {
        get
        {
            lock (Gate)
            {
                return _paths is null ? null : Path.Combine(LogsDir(_paths), "download", Today() + ".log");
            }
        }
    }

    /// <summary>汇总日志路径 <c>CMC/logs/latest.log</c>（未 Init 时为 null）。</summary>
    public static string? LatestLogPath
    {
        get
        {
            lock (Gate)
            {
                return _paths is null ? null : Path.Combine(LogsDir(_paths), "latest.log");
            }
        }
    }

    /// <summary>当前（最近一次）游戏日志文件路径；没有会话时为 null。</summary>
    public static string? CurrentGameLogPath
    {
        get
        {
            lock (Gate)
            {
                return _gamePath;
            }
        }
    }

    /// <summary>初始化（幂等）。MainWindow 构造里调一次即可；重复调用同一数据根不会重复打开文件。</summary>
    public static void Init(CmcPaths paths)
    {
        if (paths is null) return;

        lock (Gate)
        {
            if (_paths is not null &&
                string.Equals(_paths.DataDir, paths.DataDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _latest?.Close();
            _launcher?.Close();
            _download?.Close();
            _game?.Close();
            _latest = null;
            _launcher = null;
            _download = null;
            _game = null;
            _launcherDay = string.Empty;
            _downloadDay = string.Empty;
            _gamePath = null;
            _paths = paths;
        }
    }

    /// <summary>写一行日志：先按类别落盘，再追加到汇总 latest.log。</summary>
    public static void Write(LogCategory category, string line)
    {
        if (string.IsNullOrEmpty(line)) return;

        lock (Gate)
        {
            var paths = _paths;
            if (paths is null) return;

            try
            {
                _latest ??= GameLog.For(paths);
                _latest.Write(line);

                var day = Today();
                switch (category)
                {
                    case LogCategory.Game:
                        // 游戏日志只在会话期间写；会话外（例如退出码补记）也只进 latest.log，避免串到别的文件
                        _game?.Write(line);
                        break;

                    case LogCategory.Download:
                        if (_download is null || !string.Equals(_downloadDay, day, StringComparison.Ordinal))
                        {
                            _download?.Close();
                            _download = GameLog.Open(Path.Combine(LogsDir(paths), "download", day + ".log"));
                            _downloadDay = day;
                        }
                        _download.Write(line);
                        break;

                    default:
                        if (_launcher is null || !string.Equals(_launcherDay, day, StringComparison.Ordinal))
                        {
                            _launcher?.Close();
                            _launcher = GameLog.Open(Path.Combine(LogsDir(paths), "launcher-" + day + ".log"));
                            _launcherDay = day;
                        }
                        _launcher.Write(line);
                        break;
                }
            }
            catch
            {
                // 日志失败（磁盘满 / 权限 / 路径被占）不能影响主流程
            }
        }
    }

    /// <summary>
    /// 开启一次游戏日志会话：在 <c>CMC/logs/game/</c> 下新建
    /// <c>&lt;实例id&gt;-YYYYMMDD-HHmmss.log</c>。上一段会话未结束时先自动结束它。
    /// </summary>
    public static void StartGameSession(string instanceId)
    {
        lock (Gate)
        {
            var paths = _paths;
            if (paths is null) return;

            try
            {
                EndGameSessionCore(null);

                var dir = Path.Combine(LogsDir(paths), "game");
                Directory.CreateDirectory(dir);

                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var stem = SafeFileName(string.IsNullOrWhiteSpace(instanceId) ? "instance" : instanceId.Trim());
                var path = Path.Combine(dir, stem + "-" + stamp + ".log");
                // 同一秒内重复启动也不能覆盖：加 -2、-3 后缀
                for (var i = 2; File.Exists(path); i++)
                {
                    path = Path.Combine(dir, stem + "-" + stamp + "-" + i.ToString(CultureInfo.InvariantCulture) + ".log");
                }

                _game = GameLog.Open(path);
                _gamePath = path;
                Write(LogCategory.Game, "===== 游戏会话开始：" + instanceId + " =====");
            }
            catch
            {
                _game = null;
                _gamePath = null;
            }
        }
    }

    /// <summary>结束当前游戏日志会话：补一行结束说明（可选），然后关闭文件句柄。</summary>
    public static void EndGameSession(string? note = null)
    {
        lock (Gate)
        {
            if (_paths is null) return;
            try
            {
                EndGameSessionCore(note);
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>列出最近的游戏日志文件（新 → 旧），用于日志页的「日志文件」下拉。</summary>
    public static IReadOnlyList<(string Path, string InstanceId, DateTime Modified)> ListGameLogs(int max = 50)
    {
        var result = new List<(string Path, string InstanceId, DateTime Modified)>();
        var paths = _paths;
        if (paths is null) return result;

        try
        {
            var dir = Path.Combine(LogsDir(paths), "game");
            if (!Directory.Exists(dir)) return result;

            foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var instanceId = name;
                var modified = SafeGetLastWriteTime(file);

                // 文件名尾部固定是 -yyyyMMdd-HHmmss（可能再带 -N 序号），前面才是实例 id
                var match = GameLogName.Match(name);
                if (match.Success &&
                    DateTime.TryParseExact(match.Groups["stamp"].Value, "yyyyMMdd-HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
                {
                    instanceId = match.Groups["id"].Value;
                    modified = stamp;
                }

                result.Add((file, instanceId, modified));
            }

            return result
                .OrderByDescending(item => item.Modified)
                .Take(max < 1 ? 1 : max)
                .ToArray();
        }
        catch
        {
            return result;
        }
    }

    private static void EndGameSessionCore(string? note)
    {
        if (_game is null) return;

        try
        {
            if (!string.IsNullOrWhiteSpace(note)) Write(LogCategory.Game, note);
            Write(LogCategory.Game, "===== 游戏会话结束 =====");
        }
        finally
        {
            _game.Close();
            _game = null;
        }
    }

    private static string LogsDir(CmcPaths paths) => Path.Combine(paths.DataDir, "logs");

    private static string Today() => DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>实例 id 可能带路径分隔符 / 空格，落文件名前换成下划线。</summary>
    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '/' || chars[i] == '\\')
            {
                chars[i] = '_';
            }
        }
        return new string(chars);
    }

    private static DateTime SafeGetLastWriteTime(string file)
    {
        try
        {
            return File.GetLastWriteTime(file);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }
}
