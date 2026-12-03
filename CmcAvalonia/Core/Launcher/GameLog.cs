using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 一个「追加写 + 8 MB 轮转」的日志文件。启动器把日志按类别写到不同路径，
/// 共用这一份写盘能力（轮转逻辑只在这里实现一次）。
///
/// 规则：
/// 1. 追加写，每行前缀 <c>[HH:mm:ss]</c>，与界面日志区看到的时间一致；
/// 2. 文件超过 8 MB 时轮转成同目录下的 <c>&lt;文件名&gt;.1&lt;扩展名&gt;</c>（覆盖上一份），再重新创建原文件；
///    例如 <c>latest.log → latest.1.log</c>、<c>launcher-20261203.log → launcher-20261203.1.log</c>；
/// 3. 写日志本身永远不抛异常：日志失败不能让启动流程失败。
/// </summary>
public sealed class GameLog
{
    /// <summary>轮转阈值：8 MB。</summary>
    private const long MaxBytes = 8L * 1024 * 1024;

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, GameLog> Cache = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();
    private readonly string _file;
    private readonly string _rotated;
    private StreamWriter? _writer;

    private GameLog(string file)
    {
        _file = file;
        // 同目录、同扩展名：xxx.log -> xxx.1.log
        var name = Path.GetFileNameWithoutExtension(_file);
        var ext = Path.GetExtension(_file);
        _rotated = Path.Combine(Path.GetDirectoryName(_file) ?? ".", name + ".1" + ext);
    }

    /// <summary>取（并缓存）汇总日志文件 <c>CMC/logs/latest.log</c>；兼容旧调用。</summary>
    public static GameLog For(CmcPaths paths) =>
        Open(Path.Combine(paths.DataDir, "logs", "latest.log"));

    /// <summary>取（并缓存）任意路径的日志文件。同一路径返回同一个实例，避免多个句柄抢着写。</summary>
    public static GameLog Open(string filePath)
    {
        var file = Path.GetFullPath(filePath);
        lock (CacheGate)
        {
            if (!Cache.TryGetValue(file, out var log))
            {
                log = new GameLog(file);
                Cache[file] = log;
            }
            return log;
        }
    }

    /// <summary>日志文件绝对路径（调试 / 页面展示用）。</summary>
    public string FilePath => _file;

    /// <summary>轮转后的备份文件绝对路径（调试用）。</summary>
    public string RotatedPath => _rotated;

    /// <summary>写一行（自动加时间前缀并落盘）。</summary>
    public void Write(string line)
    {
        if (string.IsNullOrEmpty(line)) return;

        lock (_gate)
        {
            try
            {
                EnsureWriter();
                RotateIfNeeded();
                if (_writer is null) return;
                _writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");
                // 每行 flush：启动中崩溃时也要能立刻看到最后几行
                _writer.Flush();
            }
            catch
            {
                // 日志失败（磁盘满 / 权限）不影响启动，直接吞掉
            }
        }
    }

    /// <summary>关闭文件句柄（下次 Write 会自动重新打开）。用于切换分类/日期时释放旧文件。</summary>
    public void Close()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Dispose();
            }
            catch
            {
                // 关不掉也无所谓，进程退出时由系统回收
            }
            _writer = null;
        }
    }

    private void EnsureWriter()
    {
        if (_writer is not null) return;
        var dir = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // FileShare.ReadWrite：允许外部（编辑器 / 日志页 / 另一个进程）同时读取
        var stream = new FileStream(_file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    }

    private void RotateIfNeeded()
    {
        if (_writer is null) return;
        if (_writer.BaseStream.Length < MaxBytes) return;

        try
        {
            _writer.Dispose();
        }
        catch
        {
            // 关不掉也继续尝试轮转
        }
        _writer = null;

        try
        {
            File.Move(_file, _rotated, overwrite: true);
        }
        catch
        {
            // 轮转失败时继续追加原文件，最多只是文件大一点
            try { File.Delete(_file); } catch { /* 交给下一次写 */ }
        }

        EnsureWriter();
    }
}
