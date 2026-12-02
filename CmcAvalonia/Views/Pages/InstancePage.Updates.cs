using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Tasks;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Core.Updates;
using TaskStatus = CmcAvalonia.Core.Tasks.TaskStatus;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 版本页「Mod 管理」的更新检查（P8 B）：
/// 检查更新 → 结果列表（Mod 名 / 当前版本 / 新版本 / 加载器 / 状态）；
/// 全部更新 → 只更新用户点过之后、且能定位来源的 Mod，旧 jar 备份到 mods/.cmc-backup/。
/// 两个动作都走 <see cref="TaskCenter"/>（并发 1，可取消），绝不自动更新。
/// </summary>
public partial class InstancePage
{
    private static IBrush UpdateWarnBrush => ThemeStore.Brush("WarningBrush", "#F6C177");
    private static IBrush UpdateOkBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush UpdateErrorBrush => ThemeStore.Brush("DangerBrush", "#F87171");

    private TaskCenter? _updateTasks;
    private LauncherTask? _activeUpdateTask;
    private ModUpdateReport? _lastUpdateReport;
    private ModApplyResult? _lastApplyResult;
    private bool _updating;

    private TaskCenter UpdateTasks => _updateTasks ??= new TaskCenter(1, _log);

    // ===================== 检查更新 =====================

    private async void OnCheckUpdates(object? sender, RoutedEventArgs e)
    {
        if (_updating) return;

        _updating = true;
        _lastUpdateReport = null;
        CheckUpdatesButton.IsEnabled = false;
        ApplyUpdatesButton.IsEnabled = false;
        UpdateCancelButton.IsVisible = true;
        ModUpdatePanel.IsVisible = true;
        ModUpdateList.ItemsSource = null;
        ModUpdateSummaryText.Foreground = UpdateWarnBrush;
        ModUpdateSummaryText.Text = "正在检查更新…";
        _log($"开始检查实例「{_instance.Name}」的 Mod 更新");

        var task = UpdateTasks.Enqueue(
            "检查 Mod 更新",
            "mod-update",
            new[] { ("scan", "读取 Mod 列表"), ("query", "查询 Modrinth"), ("done", "汇总结果") },
            async (t, ct) =>
            {
                UpdateTasks.Report(t, new InstallProgress { Phase = "scan", Current = "读取 Mod 列表" });
                var progress = new Progress<string>(message =>
                    UpdateTasks.Report(t, new InstallProgress { Phase = "query", Current = message }));
                var checker = new ModUpdateChecker(_paths, _log);
                var report = await checker.CheckAsync(_instance, progress, ct);
                _lastUpdateReport = report;
                UpdateTasks.Report(t, new InstallProgress { Phase = "done" });
            });

        _activeUpdateTask = task;
        try
        {
            await task.Completion;
        }
        finally
        {
            _activeUpdateTask = null;
            _updating = false;
            UpdateCancelButton.IsVisible = false;
            CheckUpdatesButton.IsEnabled = true;
            ShowUpdateReport(task);
        }
    }

    private void ShowUpdateReport(LauncherTask task)
    {
        var report = _lastUpdateReport;
        if (report is null)
        {
            ModUpdateSummaryText.Foreground = UpdateErrorBrush;
            ModUpdateSummaryText.Text = task.Status == TaskStatus.Canceled
                ? "检查更新已取消。"
                : "检查更新失败：" + (task.Error ?? "没有拿到结果");
            ApplyUpdatesButton.IsEnabled = false;
            return;
        }

        ModUpdateList.ItemsSource = report.Items
                .OrderBy(item => item.Status switch { "可更新" => 0, "已最新" => 1, _ => 2 })
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        var summary = report.Summary;
        if (report.Total == 0)
        {
            ModUpdateSummaryText.Foreground = UpdateWarnBrush;
            ModUpdateSummaryText.Text = "没有可检查的 Mod（这个实例的 mods 目录里没有已启用的 .jar）。";
        }
        else
        {
            ModUpdateSummaryText.Foreground = report.UpdateCount > 0 ? UpdateWarnBrush : UpdateOkBrush;
            ModUpdateSummaryText.Text = summary
                                        + (report.UsedFallback ? "（部分 Mod 已回退逐项目查询）" : string.Empty)
                                        + (string.IsNullOrWhiteSpace(report.Error) ? string.Empty : "；" + report.Error);
        }

        ApplyUpdatesButton.IsEnabled = report.UpdateCount > 0;
        _log("更新检查结果：" + summary
             + (string.IsNullOrWhiteSpace(report.Error) ? string.Empty : "；" + report.Error));
    }

    private void OnCloseUpdatePanel(object? sender, RoutedEventArgs e)
    {
        ModUpdatePanel.IsVisible = false;
        ApplyUpdatesButton.IsEnabled = false;
    }

    private void OnCancelUpdates(object? sender, RoutedEventArgs e)
    {
        var task = _activeUpdateTask;
        if (task is null)
        {
            UpdateCancelButton.IsVisible = false;
            return;
        }

        UpdateTasks.Cancel(task.Id);
        UpdateCancelButton.IsVisible = false;
        ModUpdateSummaryText.Foreground = UpdateWarnBrush;
        ModUpdateSummaryText.Text = "正在取消…";
    }

    // ===================== 全部更新 =====================

    private async void OnApplyUpdates(object? sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var report = _lastUpdateReport;
        if (report is null || report.UpdateCount == 0)
        {
            ModUpdateSummaryText.Foreground = UpdateWarnBrush;
            ModUpdateSummaryText.Text = "没有可更新的 Mod：先点「检查更新」。";
            return;
        }

        _updating = true;
        ApplyUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.IsEnabled = false;
        UpdateCancelButton.IsVisible = true;
        ModUpdateSummaryText.Foreground = UpdateWarnBrush;
        ModUpdateSummaryText.Text = $"正在更新 {report.UpdateCount} 个 Mod…（旧 jar 会备份到 mods/.cmc-backup/）";
        _log($"开始更新 {report.UpdateCount} 个 Mod（更新前会备份旧文件）");

        var task = UpdateTasks.Enqueue(
            "更新 Mod",
            "mod-update",
            new[] { ("download", "下载新版本"), ("install", "替换 jar 并备份"), ("done", "刷新列表") },
            async (t, ct) =>
            {
                UpdateTasks.Report(t, new InstallProgress { Phase = "download", Current = "准备下载" });
                var checker = new ModUpdateChecker(_paths, _log);
                var progress = new Progress<(int Done, int Total, string Message)>(p =>
                    UpdateTasks.Report(t, new InstallProgress
                    {
                        Phase = "install",
                        Done = p.Done,
                        Total = p.Total,
                        Current = p.Message,
                    }));
                _lastApplyResult = await checker.ApplyAsync(_instance, report, progress, ct);
                UpdateTasks.Report(t, new InstallProgress { Phase = "done" });
            });

        _activeUpdateTask = task;
        try
        {
            await task.Completion;
        }
        finally
        {
            _activeUpdateTask = null;
            _updating = false;
            UpdateCancelButton.IsVisible = false;
            CheckUpdatesButton.IsEnabled = true;

            if (task.Status == TaskStatus.Done)
            {
                ModUpdateSummaryText.Foreground = UpdateOkBrush;
                ModUpdateSummaryText.Text = "更新完成，正在刷新 Mod 列表…";
                _log("Mod 更新完成，已重新读取 mods 目录");
                await LoadModsAsync();
                CheckUpdatesButton.IsEnabled = true;
                ModUpdateSummaryText.Text = (_lastApplyResult?.Summary ?? "更新完成")
                                            + "。列表已刷新，想确认最新状态可以再点一次「检查更新」。";
                ApplyUpdatesButton.IsEnabled = false;
            }
            else if (task.Status == TaskStatus.Canceled)
            {
                ModUpdateSummaryText.Foreground = UpdateWarnBrush;
                ModUpdateSummaryText.Text = "更新已取消（已下载的文件可能留在 mods 里，可以再点一次检查更新）。";
            }
            else
            {
                ModUpdateSummaryText.Foreground = UpdateErrorBrush;
                ModUpdateSummaryText.Text = "更新失败：" + (task.Error ?? "未知错误");
            }
        }
    }
}
