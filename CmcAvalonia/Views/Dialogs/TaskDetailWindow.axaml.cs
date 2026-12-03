using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Tasks;
using TaskStatus = CmcAvalonia.Core.Tasks.TaskStatus;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 「安装详情」窗口：把 <see cref="TaskCenter"/> 里的任务完整列出来（标题 / 状态徽章 / 阶段 /
/// 进度 / 字节·速度·剩余 / 失败原因 / 取消）。
///
/// 刷新策略只选一种：订阅 <see cref="TaskCenter.Changed"/>（内部已 150ms 节流），
/// 不额外挂 DispatcherTimer，避免双份刷新互相打架。
/// 窗口关闭时退订，防止任务中心把已关闭的窗口一直挂在事件链上。
/// </summary>
public partial class TaskDetailWindow : Window
{
    private TaskCenter? _center;
    private int _refreshQueued;

    /// <summary>Avalonia XAML 加载器要求公开无参构造。</summary>
    public TaskDetailWindow()
    {
        InitializeComponent();
        KeyDown += OnKeyDown;
    }

    /// <summary>center 允许为 null（主窗口还没进过下载页时按钮是隐藏的，这里只兜底成空态）。</summary>
    public TaskDetailWindow(TaskCenter? center)
        : this()
    {
        _center = center;
        if (center is not null)
        {
            center.Changed += OnCenterChanged;
            Closed += (_, _) => center.Changed -= OnCenterChanged;
        }

        Opened += (_, _) => Refresh();
    }

    // ==================== 刷新 ====================

    private void OnCenterChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        var snapshot = _center is null
            ? (IReadOnlyList<LauncherTask>)Array.Empty<LauncherTask>()
            : _center.Snapshot();
        var running = snapshot.Count(t => t.Status == TaskStatus.Running);
        var done = snapshot.Count(t => t.Status == TaskStatus.Done);
        var failed = snapshot.Count(t => t.Status == TaskStatus.Failed);

        SummaryText.Text = $"共 {snapshot.Count} 个任务 · 进行中 {running} · 已完成 {done} · 失败 {failed}";
        CancelRunningButton.IsEnabled = _center is not null && running > 0;
        ClearFinishedButton.IsEnabled = _center is not null && snapshot.Any(t => t.IsFinished);

        var empty = snapshot.Count == 0;
        EmptyText.IsVisible = empty;
        TaskScroll.IsVisible = !empty;

        // 重建行时尽量保持滚动位置，避免用户正在看中间某条时被拉回顶部
        var offset = TaskScroll.Offset;
        TaskItems.ItemsSource = empty ? null : snapshot.Select(BuildTaskRow).ToList();
        if (!empty && offset.Y > 0)
        {
            Dispatcher.UIThread.Post(
                () => TaskScroll.Offset = new Vector(0, offset.Y),
                DispatcherPriority.Background);
        }
    }

    /// <summary>一行任务卡片；ItemsControl 直接吃现成的控件，不需要额外 ViewModel。</summary>
    private Control BuildTaskRow(LauncherTask task)
    {
        var badge = new Border
        {
            Classes = { "taskBadge", BadgeClass(task.Status) },
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = StatusText(task.Status) },
        };
        AutomationProperties.SetName(badge, "状态：" + StatusText(task.Status));

        var title = new TextBlock
        {
            Text = task.Title,
            Classes = { "taskTitle" },
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        head.Children.Add(badge);
        Grid.SetColumn(title, 1);
        head.Children.Add(title);

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(task.Stage))
        {
            stack.Children.Add(new TextBlock { Text = task.Stage, Classes = { "taskStage" } });
        }

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = ProgressOf(task),
            Height = 5,
            Classes = { "taskProgress", BarClass(task.Status) },
        };
        AutomationProperties.SetName(bar, "任务进度：" + task.Title);
        stack.Children.Add(bar);

        var detail = BuildDetail(task);
        if (detail.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = detail,
                Classes = { "taskDetail" },
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (task.Status == TaskStatus.Failed && !string.IsNullOrWhiteSpace(task.Error))
        {
            var error = new TextBlock
            {
                Text = task.Error,
                Classes = { "taskError" },
                TextWrapping = TextWrapping.Wrap,
            };
            AutomationProperties.SetName(error, "失败原因：" + task.Title);
            stack.Children.Add(error);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(stack);

        if (task.Status == TaskStatus.Running)
        {
            var cancel = new Button
            {
                Content = "取消",
                Classes = { "ghost", "tiny" },
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            AutomationProperties.SetName(cancel, "取消任务：" + task.Title);
            var id = task.Id;
            cancel.Click += (_, _) => _center?.Cancel(id);
            Grid.SetColumn(cancel, 1);
            grid.Children.Add(cancel);
        }

        return new Border { Classes = { "taskRow" }, Child = grid };
    }

    private static double ProgressOf(LauncherTask task)
    {
        if (task.BytesTotal > 0) return Math.Clamp(task.Fraction, 0, 1);
        if (task.Steps.Count == 0) return task.Status == TaskStatus.Done ? 1 : 0;

        var done = task.Steps.Count(step => step.Status == TaskStatus.Done);
        return Math.Clamp((double)done / task.Steps.Count, 0, 1);
    }

    private static string BuildDetail(LauncherTask task)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(task.Detail) &&
            !string.Equals(task.Detail, task.Stage, StringComparison.Ordinal))
        {
            parts.Add(task.Detail);
        }

        if (task.BytesTotal > 0 || task.BytesDone > 0) parts.Add(task.ByteText);
        if (!string.IsNullOrWhiteSpace(task.SpeedText)) parts.Add(task.SpeedText);
        if (!string.IsNullOrWhiteSpace(task.EtaText)) parts.Add(task.EtaText);
        return string.Join(" · ", parts);
    }

    private static string StatusText(TaskStatus status) => status switch
    {
        TaskStatus.Waiting => "等待中",
        TaskStatus.Running => "进行中",
        TaskStatus.Done => "已完成",
        TaskStatus.Failed => "失败",
        TaskStatus.Canceled => "已取消",
        _ => "未知",
    };

    private static string BadgeClass(TaskStatus status) => status switch
    {
        TaskStatus.Waiting => "waiting",
        TaskStatus.Running => "running",
        TaskStatus.Done => "done",
        TaskStatus.Failed => "failed",
        TaskStatus.Canceled => "canceled",
        _ => "waiting",
    };

    private static string BarClass(TaskStatus status) => status switch
    {
        TaskStatus.Failed => "failed",
        TaskStatus.Canceled => "canceled",
        _ => "normal",
    };

    // ==================== 按钮 / 窗口操作 ====================

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnCancelRunningClicked(object? sender, RoutedEventArgs e)
    {
        if (_center is null) return;
        foreach (var task in _center.Snapshot().Where(t => t.Status == TaskStatus.Running))
        {
            _center.Cancel(task.Id);
        }
    }

    private void OnClearFinishedClicked(object? sender, RoutedEventArgs e) => _center?.ClearFinished();

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && source.GetVisualAncestors().Any(a => a is Button)) return;
        BeginMoveDrag(e);
    }

    private void OnResizeHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control handle || handle.Tag is not string tag) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (!CanResize || WindowState == WindowState.Maximized) return;
        if (!Enum.TryParse<WindowEdge>(tag, ignoreCase: true, out var edge)) return;

        try
        {
            BeginResizeDrag(edge, e);
        }
        catch
        {
            // 极端时序下窗口已销毁，忽略
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
