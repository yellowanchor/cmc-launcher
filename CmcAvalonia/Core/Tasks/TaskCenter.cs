using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Tasks;

/// <summary>任务状态（对应旧版 tasks.ts 的 StepStatus + TaskStatus）。</summary>
public enum TaskStatus
{
    Waiting,
    Running,
    Done,
    Failed,
    Canceled,
}

/// <summary>任务里的一步（解析版本 → 下载客户端 → 下载库文件 → 资源文件）。</summary>
public sealed class TaskStep
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public TaskStatus Status { get; set; } = TaskStatus.Waiting;
}

/// <summary>
/// 安装流水线报给任务中心的进度（对应旧版 <c>Progress</c>）。
/// 阶段 id 与 <see cref="LauncherTask.Steps"/> 里的 id 一一对应。
/// </summary>
public sealed class InstallProgress
{
    public string Phase { get; init; } = string.Empty;
    public int Done { get; init; }
    public int Total { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public string Current { get; init; } = string.Empty;
}

/// <summary>
/// 一个可见任务：标题、步骤、累计字节、速度、剩余时间、状态。
/// 线程安全由 <see cref="TaskCenter"/> 的锁保证，UI 只读快照。
/// </summary>
public sealed class LauncherTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Kind { get; init; }
    public required List<TaskStep> Steps { get; init; }

    public TaskStatus Status { get; internal set; } = TaskStatus.Waiting;

    /// <summary>累计已完成字节（单调递增）。</summary>
    public long BytesDone { get; internal set; }

    /// <summary>总字节（0 = 还不知道）。</summary>
    public long BytesTotal { get; internal set; }

    /// <summary>最近 4 秒的平均速度（字节/秒）。</summary>
    public double SpeedBps { get; internal set; }

    /// <summary>预计剩余时间；不知道总字节时为 null。</summary>
    public TimeSpan? Eta { get; internal set; }

    /// <summary>当前阶段文字（“下载库文件 12/45”）。</summary>
    public string Stage { get; internal set; } = "等待中";

    /// <summary>当前文件名 / 简短说明。</summary>
    public string Detail { get; internal set; } = string.Empty;

    public string? Error { get; internal set; }

    public DateTime CreatedAt { get; } = DateTime.Now;
    public DateTime StartedAt { get; internal set; }
    public DateTime UpdatedAt { get; internal set; } = DateTime.Now;

    internal CancellationTokenSource Cancellation { get; } = new();

    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>任务结束（完成 / 失败 / 取消）时完成；UI 可以直接 await 拿最终状态，不用轮询。</summary>
    public Task Completion => _completion.Task;

    internal void MarkCompleted() => _completion.TrySetResult();

    public bool IsFinished => Status is TaskStatus.Done or TaskStatus.Failed or TaskStatus.Canceled;

    public bool CanCancel => !IsFinished && Status != TaskStatus.Canceled;

    /// <summary>0..1；总字节未知时返回 0（UI 用不确定进度条）。</summary>
    public double Fraction => BytesTotal <= 0 ? 0 : Math.Min(1.0, (double)BytesDone / BytesTotal);

    public string StatusLabel => Status switch
    {
        TaskStatus.Waiting => "等待",
        TaskStatus.Running => "运行",
        TaskStatus.Done => "完成",
        TaskStatus.Failed => "失败",
        TaskStatus.Canceled => "取消",
        _ => "未知",
    };

    /// <summary>“1.2 MB / 45.6 MB”。</summary>
    public string ByteText => BytesTotal > 0
        ? $"{Humanize.Bytes(BytesDone)} / {Humanize.Bytes(BytesTotal)}"
        : Humanize.Bytes(BytesDone);

    public string SpeedText => SpeedBps > 1 ? Humanize.Speed(SpeedBps) : string.Empty;

    public string EtaText => Eta is { } eta && eta.TotalSeconds >= 1 ? "剩余 " + Humanize.Duration(eta) : string.Empty;
}

/// <summary>
/// 任务中心（对应旧版 <c>src/main/store/tasks.ts</c>）：
/// 并发队列 + 每任务字节/速度/ETA + 取消 + 清空已完成 + 变更事件。
///
/// 并发数取 <c>settings.download.concurrency</c>（默认 4）。超过并发的新任务排队，
/// 前面的任务完成 / 失败 / 取消后自动出队，不需要调用方再唤醒。
/// </summary>
public sealed class TaskCenter
{
    private const double SpeedWindowSeconds = 4;
    private const int RaiseIntervalMs = 150;

    private readonly object _gate = new();
    private readonly List<LauncherTask> _tasks = new();
    private readonly Dictionary<string, List<(DateTime At, long Bytes)>> _samples = new();

    private readonly int _concurrency;
    private readonly Action<string> _log;
    private int _running;

    private DateTime _lastRaise = DateTime.MinValue;
    private bool _raisePending;

    public TaskCenter(int concurrency, Action<string> log)
    {
        _concurrency = Math.Max(1, Math.Min(32, concurrency));
        // 日志分流：任务行（创建 / 阶段切换 / 失败 / 完成 / 取消）落「下载日志」，同时保留 UI 回调。
        var sink = log ?? (_ => { });
        _log = message =>
        {
            AppLog.Write(LogCategory.Download, message);
            sink(message);
        };
    }

    public int Concurrency => _concurrency;

    /// <summary>任务集合有变化（新增 / 进度 / 状态）。可能在后台线程触发，UI 需自行 Dispatcher.Post。</summary>
    public event EventHandler? Changed;

    /// <summary>当前任务快照（顺序 = 创建顺序）。</summary>
    public IReadOnlyList<LauncherTask> Snapshot()
    {
        lock (_gate) return _tasks.ToArray();
    }

    /// <summary>所有未结束任务的字节合计，用于顶部总进度条。</summary>
    public (long Done, long Total, bool Any) Totals()
    {
        lock (_gate)
        {
            // 已结束的任务也计入：全部装完后总进度条应该停在 100%，而不是突然变回「暂无任务」
            if (_tasks.Count == 0) return (0, 0, false);
            return (_tasks.Sum(t => t.BytesDone), _tasks.Sum(t => t.BytesTotal), true);
        }
    }

    /// <summary>所有未结束任务里最快的速度，作为总速度。</summary>
    public double TotalSpeed()
    {
        lock (_gate) return _tasks.Where(t => !t.IsFinished).Sum(t => t.SpeedBps);
    }

    /// <summary>
    /// 登记并（在有并发额度时立即）启动一个任务。
    /// <paramref name="body"/> 在后台线程执行，抛出的异常会变成任务失败原因。
    /// </summary>
    public LauncherTask Enqueue(
        string title,
        string kind,
        IEnumerable<(string Id, string Label)> steps,
        Func<LauncherTask, CancellationToken, Task> body)
    {
        var task = new LauncherTask
        {
            Id = Guid.NewGuid().ToString("n").Substring(0, 8),
            Title = title,
            Kind = kind,
            Steps = steps.Select(s => new TaskStep { Id = s.Id, Label = s.Label }).ToList(),
            Stage = "排队中",
        };

        lock (_gate)
        {
            _tasks.Add(task);
            Bodies[task.Id] = body;
            _samples[task.Id] = new List<(DateTime, long)>();
            _log($"任务排队：{title}（{task.Id}）");
        }

        Raise(force: true);
        Pump();
        return task;
    }

    /// <summary>安装流水线回报进度：更新阶段、字节、速度与 ETA。</summary>
    public void Report(LauncherTask task, InstallProgress progress)
    {
        var now = DateTime.Now;
        lock (_gate)
        {
            if (task.IsFinished) return;

            // 阶段推进：当前阶段之前的都算完成
            var index = task.Steps.FindIndex(s => s.Id == progress.Phase);
            if (progress.Phase == "done")
            {
                foreach (var step in task.Steps) step.Status = TaskStatus.Done;
            }
            else if (index >= 0)
            {
                for (var i = 0; i < task.Steps.Count; i++)
                {
                    if (i < index) task.Steps[i].Status = TaskStatus.Done;
                    else if (i == index) task.Steps[i].Status = TaskStatus.Running;
                }
            }

            var current = index >= 0 ? task.Steps[index] : task.Steps.LastOrDefault(s => s.Status == TaskStatus.Running);
            if (current is not null)
            {
                task.Stage = progress.Total > 1
                    ? $"{current.Label} {progress.Done}/{progress.Total}"
                    : current.Label;
            }
            if (!string.IsNullOrWhiteSpace(progress.Current)) task.Detail = progress.Current;

            if (progress.BytesTotal > 0) task.BytesTotal = Math.Max(task.BytesTotal, progress.BytesTotal);
            if (progress.BytesDone > 0) task.BytesDone = Math.Max(task.BytesDone, progress.BytesDone);

            UpdateSpeed(task, now);
            task.UpdatedAt = now;
        }

        Raise();
    }

    /// <summary>把任务标记为完成 / 失败 / 取消，并释放并发额度。</summary>
    public void Finish(LauncherTask task, TaskStatus status, string? message = null)
    {
        lock (_gate)
        {
            if (task.IsFinished) return;

            task.Status = status;
            task.UpdatedAt = DateTime.Now;
            task.SpeedBps = 0;
            task.Eta = null;

            if (status == TaskStatus.Done)
            {
                foreach (var step in task.Steps) step.Status = TaskStatus.Done;
                task.Stage = "完成";
            }
            else
            {
                foreach (var step in task.Steps.Where(s => s.Status == TaskStatus.Running)) step.Status = status;
                task.Stage = status == TaskStatus.Canceled ? "已取消" : "失败";
                task.Error = message;
            }

            _samples.Remove(task.Id);
            Bodies.Remove(task.Id);
            var finished = status == TaskStatus.Done
                ? $"任务完成：{task.Title}"
                : $"任务{(status == TaskStatus.Canceled ? "取消" : "失败")}：{task.Title}{(string.IsNullOrWhiteSpace(message) ? string.Empty : "（" + message + "）")}";
            _log(finished);
        }

        task.MarkCompleted();
        Raise(force: true);
        Pump();
    }

    /// <summary>取消排队中或运行中的任务。</summary>
    public void Cancel(string taskId)
    {
        LauncherTask? task;
        lock (_gate) task = _tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null) return;

        if (task.Status == TaskStatus.Waiting)
        {
            Finish(task, TaskStatus.Canceled, "排队时取消");
            return;
        }

        if (task.IsFinished) return;

        try
        {
            _log($"正在取消任务：{task.Title}");
            task.Cancellation.Cancel();
        }
        catch
        {
            // 已经释放的 CTS 不该打断 UI 操作
        }
    }

    /// <summary>清空已完成 / 失败 / 取消的任务。</summary>
    public void ClearFinished()
    {
        lock (_gate)
        {
            var removed = _tasks.RemoveAll(t => t.IsFinished);
            if (removed > 0) _log($"清空已结束任务 {removed} 个");
        }
        Raise(force: true);
    }

    // ===================== 调度 =====================

    private void Pump()
    {
        while (true)
        {
            LauncherTask? next;
            lock (_gate)
            {
                if (_running >= _concurrency) return;
                next = _tasks.FirstOrDefault(t => t.Status == TaskStatus.Waiting);
                if (next is null) return;
                next.Status = TaskStatus.Running;
                next.StartedAt = DateTime.Now;
                next.UpdatedAt = next.StartedAt;
                next.Stage = next.Steps.Count > 0 ? next.Steps[0].Label : "运行中";
                _running++;
                _log($"开始任务：{next.Title}（并发 {_running}/{_concurrency}）");
            }

            Raise(force: true);
            _ = Task.Run(() => RunAsync(next));
        }
    }

    private async Task RunAsync(LauncherTask task)
    {
        try
        {
            // 每个任务的执行体由 Enqueue 的闭包提供
            var body = Bodies[task.Id];
            await body(task, task.Cancellation.Token).ConfigureAwait(false);
            Finish(task, TaskStatus.Done);
        }
        catch (OperationCanceledException)
        {
            Finish(task, TaskStatus.Canceled, "已取消");
        }
        catch (Exception error)
        {
            var message = error is AggregateException aggregate && aggregate.InnerException is { } inner
                ? inner.Message
                : error.Message;
            _log($"任务异常：{task.Title} → {message}");
            if (Environment.GetEnvironmentVariable("CMC_TASK_TRACE") == "1")
            {
                foreach (var frame in (error.StackTrace ?? string.Empty).Split('\n'))
                {
                    _log("  trace " + frame.Trim());
                }
            }
            Finish(task, TaskStatus.Failed, message);
        }
        finally
        {
            lock (_gate) _running = Math.Max(0, _running - 1);
            Pump();
        }
    }

    /// <summary>执行体表：Enqueue 时登记，RunAsync 取出（用 id 关联，避免把委托塞进公开模型）。</summary>
    private readonly Dictionary<string, Func<LauncherTask, CancellationToken, Task>> Bodies = new();

    // ===================== 内部 =====================

    private void UpdateSpeed(LauncherTask task, DateTime now)
    {
        if (!_samples.TryGetValue(task.Id, out var samples)) return;

        samples.Add((now, task.BytesDone));
        samples.RemoveAll(s => (now - s.At).TotalSeconds > SpeedWindowSeconds * 2);

        var window = samples.Where(s => (now - s.At).TotalSeconds <= SpeedWindowSeconds).ToArray();
        if (window.Length < 2)
        {
            task.SpeedBps = 0;
            task.Eta = null;
            return;
        }

        var first = window[0];
        var seconds = (now - first.At).TotalSeconds;
        if (seconds <= 0.2) return;

        task.SpeedBps = Math.Max(0, (task.BytesDone - first.Bytes) / seconds);
        task.Eta = task.BytesTotal > task.BytesDone && task.SpeedBps > 1
            ? TimeSpan.FromSeconds((task.BytesTotal - task.BytesDone) / task.SpeedBps)
            : null;
    }

    private void Raise(bool force = false)
    {
        DateTime now;
        lock (_gate)
        {
            now = DateTime.Now;
            if (!force && (now - _lastRaise).TotalMilliseconds < RaiseIntervalMs)
            {
                if (_raisePending) return;
                _raisePending = true;
            }
            else
            {
                _lastRaise = now;
            }
        }

        if (!force && _raisePending)
        {
            // 尾随一次，保证最后一次进度也能画出来
            _ = Task.Delay(RaiseIntervalMs).ContinueWith(_ =>
            {
                lock (_gate)
                {
                    _raisePending = false;
                    _lastRaise = DateTime.Now;
                }
                Changed?.Invoke(this, EventArgs.Empty);
            }, TaskScheduler.Default);
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>字节 / 速度 / 时长的中文格式化，任务卡与状态行共用。</summary>
public static class Humanize
{
    public static string Bytes(long value)
    {
        if (value <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = value;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value} B" : $"{size:0.#} {units[unit]}";
    }

    public static string Speed(double bytesPerSecond) => Bytes((long)Math.Round(bytesPerSecond)) + "/s";

    public static string Duration(TimeSpan span)
    {
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes} 分 {span.Seconds} 秒";
        return $"{Math.Max(0, (int)span.TotalSeconds)} 秒";
    }
}
