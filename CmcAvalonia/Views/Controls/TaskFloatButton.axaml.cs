using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CmcAvalonia.Core.Tasks;
using TaskStatus = CmcAvalonia.Core.Tasks.TaskStatus;

namespace CmcAvalonia.Views.Controls;

/// <summary>
/// 右下角悬浮任务按钮：订阅 <see cref="TaskCenter.Changed"/>，把「进行中 / 失败 / 完成」压缩成一句话。
///
/// 任务中心目前是「下载页持有」的实例（不是全局单例），所以这里做了两件事：
/// 1. <see cref="Tasks"/> 可以显式绑定任意 TaskCenter；
/// 2. <see cref="Publish"/> 让下载页在创建时把自己的中心登记进来，主窗口的 XAML 不用写绑定代码。
///    按钮只在下载页存在之后才可能收到任务，因此「没登记 = 没任务 = 隐藏」是安全的。
///
/// 线程模型：TaskCenter.Changed 可能在后台线程触发，统一 Dispatcher.Post 且同帧只刷一次。
/// 生命周期：AttachedToVisualTree 订阅、DetachedFromVisualTree 退订，避免静态事件把控件钉住。
/// </summary>
public partial class TaskFloatButton : UserControl
{
    private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(3);

    /// <summary>下载页登记进来的任务中心（进程内只保留最近一个）。</summary>
    private static TaskCenter? _shared;

    private TaskCenter? _center;
    private TaskCenter? _subscribed;
    private DispatcherTimer? _hideTimer;
    private bool _attached;
    private int _refreshQueued;

    /// <summary>用户点击胶囊：由主窗口打开「安装详情」窗口。</summary>
    public event EventHandler? OpenRequested;

    public TaskFloatButton()
    {
        InitializeComponent();

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    /// <summary>当前观察的任务中心。显式赋值优先于 <see cref="Publish"/> 登记的那个。</summary>
    public TaskCenter? Tasks
    {
        get => _center ?? _shared;
        set
        {
            if (ReferenceEquals(_center, value)) return;
            _center = value;
            Subscribe();
            Refresh();
        }
    }

    /// <summary>下载页创建自己的 TaskCenter 后调用一次，主窗口的悬浮按钮就会自动跟上。</summary>
    public static void Publish(TaskCenter? center)
    {
        if (ReferenceEquals(_shared, center)) return;
        _shared = center;
        SharedChanged?.Invoke(null, EventArgs.Empty);
    }

    private static event EventHandler? SharedChanged;

    // ==================== 生命周期 ====================

    private void OnAttached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        SharedChanged -= OnSharedChanged;
        SharedChanged += OnSharedChanged;
        Subscribe();
        Refresh();
    }

    private void OnDetached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        SharedChanged -= OnSharedChanged;
        Unsubscribe();
        StopHideTimer();
    }

    private void OnSharedChanged(object? sender, EventArgs e)
    {
        if (!_attached) return;
        Subscribe();
        Refresh();
    }

    private void Subscribe()
    {
        var center = Tasks;
        if (ReferenceEquals(_subscribed, center)) return;

        if (_subscribed is not null) _subscribed.Changed -= OnCenterChanged;
        _subscribed = center;
        if (_subscribed is not null) _subscribed.Changed += OnCenterChanged;
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.Changed -= OnCenterChanged;
        _subscribed = null;
    }

    private void OnCenterChanged(object? sender, EventArgs e)
    {
        if (!_attached) return;
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            Refresh();
        });
    }

    // ==================== 刷新 ====================

    private void Refresh()
    {
        if (!_attached) return;

        var center = Tasks;
        if (center is null)
        {
            IsVisible = false;
            return;
        }

        var snapshot = center.Snapshot();
        if (snapshot.Count == 0)
        {
            StopHideTimer();
            IsVisible = false;
            return;
        }

        var total = snapshot.Count;
        var running = snapshot.Count(t => t.Status == TaskStatus.Running);
        var done = snapshot.Count(t => t.Status == TaskStatus.Done);
        var failed = snapshot.Count(t => t.Status == TaskStatus.Failed);
        var finished = snapshot.Count(t => t.IsFinished);
        var allFinished = finished >= total;

        var (bytesDone, bytesTotal, _) = center.Totals();
        var hasBytes = bytesTotal > 0;
        var percent = hasBytes ? Math.Clamp((double)bytesDone / bytesTotal, 0, 1) : 0;

        // 文本：进行中 x/y（+ 进度百分比）；失败优先加 ⚠；全部结束显示已完成
        string text;
        if (failed > 0)
        {
            text = running > 0
                ? $"⚠ {failed} 个失败 · 进行中 {running}/{total}"
                : $"⚠ {failed} 个失败 · 已完成 {done}/{total}";
            if (hasBytes && running > 0) text += $" · {percent * 100:0}%";
        }
        else if (allFinished)
        {
            text = $"已完成 {done}/{total}";
        }
        else
        {
            text = $"进行中 {running}/{total}";
            if (hasBytes) text += $" · {percent * 100:0}%";
        }

        StatusText.Text = text;
        RootButton.Classes.Set("warn", failed > 0);
        MiniFill.Classes.Set("warn", failed > 0);

        // 有字节就按字节，没字节就按步骤完成比例（两者都没有时 bar 保持空）
        var fraction = hasBytes ? percent : StepFraction(snapshot);
        MiniFill.Width = Math.Round(46 * Math.Clamp(fraction, 0, 1), 1);

        var speed = center.TotalSpeed();
        var speedText = !allFinished && hasBytes && speed > 1 ? Humanize.Speed(speed) : string.Empty;
        SpeedText.Text = speedText;
        SpeedText.IsVisible = speedText.Length > 0;

        IsVisible = true;

        // 全部结束且没有失败：再停留 3 秒让用户看到「已完成」；有失败则保持可见，等用户清空
        if (allFinished && failed == 0) StartHideTimer();
        else StopHideTimer();
    }

    private static double StepFraction(IReadOnlyList<LauncherTask> tasks)
    {
        if (tasks.Count == 0) return 0;

        double sum = 0;
        foreach (var task in tasks)
        {
            if (task.Steps.Count == 0)
            {
                sum += task.IsFinished ? 1 : 0;
                continue;
            }
            var done = task.Steps.Count(step => step.Status == TaskStatus.Done);
            sum += Math.Clamp((double)done / task.Steps.Count, 0, 1);
        }
        return sum / tasks.Count;
    }

    // ==================== 隐藏计时 ====================

    private void StartHideTimer()
    {
        if (_hideTimer is null)
        {
            _hideTimer = new DispatcherTimer { Interval = HideDelay };
            _hideTimer.Tick += (_, _) =>
            {
                StopHideTimer();
                IsVisible = false;
            };
        }

        // 已经在计时就不要重开，否则每 150ms 一次的进度事件会把它无限推迟
        if (!_hideTimer.IsEnabled) _hideTimer.Start();
    }

    private void StopHideTimer()
    {
        if (_hideTimer is { IsEnabled: true }) _hideTimer.Stop();
    }

    // ==================== 事件 ====================

    private void OnRootClick(object? sender, RoutedEventArgs e) => OpenRequested?.Invoke(this, EventArgs.Empty);
}
