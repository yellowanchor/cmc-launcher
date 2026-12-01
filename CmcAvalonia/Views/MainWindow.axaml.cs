using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CmcAvalonia.Views.Pages;
using Avalonia.Threading;
using CmcAvalonia.Core;

namespace CmcAvalonia.Views;

public partial class MainWindow : Window
{
    private readonly CmcPaths _paths;
    private CmcSettings _settings;
    private InstanceInfo? _selected;
    private readonly MinecraftLauncher _launcher;
    private bool _launching;

    private List<ModEntry> _mods = new();
    private string _modFilter = string.Empty;
    private bool _modsLoading;
    private string _modsVersionId = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        _paths = CmcPaths.Resolve(Environment.GetCommandLineArgs());
        _settings = CmcSettings.Load(_paths);
        _launcher = new MinecraftLauncher(_paths, AppendLog);
        RootText.Text = $"数据目录：{_paths.Root}";
        AppendLog("进程上下文：" + ProcessContext.Describe());
        LoadVersions();
    }

    private void LoadVersions()
    {
        var list = VersionScanner.Scan(_paths);
        VersionList.ItemsSource = list;
        AppendLog($"发现 {list.Count} 个版本（{_paths.VersionsDir}）");
        if (list.Count > 0) VersionList.SelectedIndex = 0;
        else
        {
            VersionName.Text = "没有找到版本";
            StatusText.Text = $"请把整合包放进 {_paths.VersionsDir}，或先用原启动器下载一个版本";
        }
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => LoadVersions();

    private void OnVersionSelected(object? sender, SelectionChangedEventArgs e)
    {
        _selected = VersionList.SelectedItem as InstanceInfo;
        if (_selected is null) return;

        VersionName.Text = _selected.Name;
        VersionMeta.Text = string.IsNullOrWhiteSpace(_selected.Summary) ? _selected.Id : $"{_selected.Summary} · {_selected.Id}";
        GameDirText.Text = _selected.GameDir(_paths);
        var java = _launcher.FindJava(_selected, _settings);
        JavaText.Text = java ?? "未找到（请在版本设置里指定 java.exe）";
        MemoryText.Text = $"{_selected.MemoryMb ?? _settings.MemoryMb} MB";

        var account = Accounts.Current(_paths);
        AccountText.Text = account is null ? "未登录（离线名将用 Player）" : $"{account.Name} · {account.Type}";

        LaunchButton.IsEnabled = true;
        StatusText.Text = java is null ? "缺少 Java，无法启动" : "准备就绪";
        if (java is null) LaunchButton.IsEnabled = false;

        _ = LoadModsAsync(_selected);
    }

    private async void OnLaunch(object? sender, RoutedEventArgs e)
    {
        if (_selected is null || _launching) return;
        _launching = true;
        LaunchButton.IsEnabled = false;
        StatusText.Text = "启动中…";
        var instance = _selected;
        var settings = _settings;
        var account = Accounts.Current(_paths);

        AppendLog($"=== 启动 {instance.Name} ({instance.Id}) ===");
        try
        {
            var result = await Task.Run(() => _launcher.Launch(instance, settings, account));
            StatusText.Text = result.ExitCode == 0 ? "游戏已退出" : $"游戏异常退出（{result.ExitCode}）";
        }
        catch (Exception error)
        {
            AppendLog("启动失败：" + error.Message);
            StatusText.Text = "启动失败";
        }
        finally
        {
            _launching = false;
            LaunchButton.IsEnabled = true;
        }
    }

    private void OnOpenGameDir(object? sender, RoutedEventArgs e) => OpenFolder(_paths.GameDir);

    private void OnOpenInstanceDir(object? sender, RoutedEventArgs e)
    {
        if (_selected is not null) OpenFolder(_selected.Dir);
    }

    private void OnOpenModsDir(object? sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        OpenFolder(ModManager.ModsDir(_selected, _paths));
    }

    private void OpenFolder(string dir)
    {
        if (Shell.OpenFolder(dir, out var via))
        {
            AppendLog("已打开目录：" + dir + "（" + via + "）");
            return;
        }

        AppendLog("打开文件夹失败：" + dir + "（" + via + "）");
    }

    private void OnClearLog(object? sender, RoutedEventArgs e) => LogBox.Text = string.Empty;

    // ---------- 左侧导航 / 页面宿主 ----------

    private string _page = "home";
    private readonly Dictionary<string, Control> _pageCache = new();

    private void OnNavHome(object? sender, RoutedEventArgs e) => ShowPage("home");

    private void OnNavDownload(object? sender, RoutedEventArgs e) => ShowPage("download");

    private void OnNavSettings(object? sender, RoutedEventArgs e) => ShowPage("settings");

    private void OnNavMore(object? sender, RoutedEventArgs e) => ShowPage("more");

    private void ShowPage(string page)
    {
        _page = page;
        var home = page == "home";
        HomeRoot.IsVisible = home;
        PageHost.IsVisible = !home;

        NavHome.Classes.Set("active", home);
        NavDownload.Classes.Set("active", page == "download");
        NavSettings.Classes.Set("active", page == "settings");
        NavMore.Classes.Set("active", page == "more");

        if (home) return;

        var control = GetPage(page);
        PageHost.Content = control;
        if (control is ILauncherPage launcherPage) launcherPage.OnActivated();
    }

    private Control GetPage(string page)
    {
        if (_pageCache.TryGetValue(page, out var cached)) return cached;

        Control created = page switch
        {
            "settings" => new Pages.SettingsPage(_paths, _settings, AppendLog, () => { _settings = CmcSettings.Load(_paths); LoadVersions(); }),
            "download" => new Pages.ComingSoonPage("下载中心", "原版/加载器安装与资源下载正在实现中。"),
            "more" => new Pages.ComingSoonPage("更多", "帮助、关于、文件夹工具正在实现中。"),
            _ => new Pages.ComingSoonPage("页面", "未知页面。")
        };

        _pageCache[page] = created;
        return created;
    }

    // ---------- tabs ----------

    private void OnShowOverview(object? sender, RoutedEventArgs e) => ShowTab(overview: true);

    private void OnShowMods(object? sender, RoutedEventArgs e) => ShowTab(overview: false);

    private void ShowTab(bool overview)
    {
        OverviewPanel.IsVisible = overview;
        ModsPanel.IsVisible = !overview;
        TabOverviewButton.Classes.Set("active", overview);
        TabModsButton.Classes.Set("active", !overview);
    }

    // ---------- mods ----------

    private async Task LoadModsAsync(InstanceInfo instance)
    {
        if (_modsLoading) return;
        _modsLoading = true;
        _modsVersionId = instance.Id;
        ModCountText.Text = "正在读取 mods 目录…";
        try
        {
            var mods = await Task.Run(() => ModManager.Scan(instance, _paths));
            if (_modsVersionId != instance.Id) return;
            _mods = mods.ToList();
            ApplyModFilter();
            AppendLog($"实例「{instance.Name}」共 {_mods.Count} 个 Mod（启用 {_mods.Count(m => m.Enabled)} / 禁用 {_mods.Count(m => !m.Enabled)}）");
        }
        catch (Exception error)
        {
            AppendLog("读取 Mod 列表失败：" + error.Message);
            ModCountText.Text = "读取失败：" + error.Message;
        }
        finally
        {
            _modsLoading = false;
        }
    }

    private void ApplyModFilter()
    {
        var keyword = _modFilter.Trim();
        var items = keyword.Length == 0
            ? _mods
            : _mods.Where(mod =>
                mod.Title.Contains(keyword, StringComparison.CurrentCultureIgnoreCase) ||
                mod.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        ModList.ItemsSource = items;
        ModScroll.Offset = new Vector(0, 0);
        ModEmptyText.IsVisible = items.Count == 0;
        ModEmptyText.Text = _mods.Count == 0
            ? "这个实例的 mods 目录是空的（点右上「从文件安装…」添加）"
            : "没有匹配的 Mod";

        var enabled = _mods.Count(m => m.Enabled);
        ModCountText.Text = _mods.Count == 0
            ? "还没有 Mod"
            : $"共 {_mods.Count} 个 · 已启用 {enabled} · 已禁用 {_mods.Count - enabled}"
              + (keyword.Length > 0 ? $" · 筛选出 {items.Count}" : string.Empty);
    }

    private async void OnRefreshMods(object? sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        await LoadModsAsync(_selected);
    }

    private void OnModSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _modFilter = ModSearch.Text ?? string.Empty;
        ApplyModFilter();
    }

    private void OnToggleMod(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModEntry mod }) return;
        try
        {
            var updated = ModManager.SetEnabled(mod, !mod.Enabled);
            _mods = _mods
                .Select(item => ReferenceEquals(item, mod) ? updated : item)
                .OrderByDescending(item => item.Enabled)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            ApplyModFilter();
            AppendLog($"{(updated.Enabled ? "启用" : "禁用")} Mod：{updated.FileName}");
        }
        catch (Exception error)
        {
            AppendLog("修改 Mod 状态失败：" + error.Message);
        }
    }

    private async void OnDeleteMod(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModEntry mod }) return;
        var confirmed = await ConfirmAsync("删除 Mod", $"确定删除「{mod.Title}」？\n\n{mod.FileName}");
        if (!confirmed) return;
        try
        {
            ModManager.Delete(mod);
            _mods.Remove(mod);
            ApplyModFilter();
            AppendLog($"已删除 Mod：{mod.FileName}");
        }
        catch (Exception error)
        {
            AppendLog("删除 Mod 失败：" + error.Message);
        }
    }

    private async void OnInstallMod(object? sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var storage = GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 Mod 文件（可多选）",
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Mod (.jar)") { Patterns = new[] { "*.jar" } },
                    new FilePickerFileType("所有文件") { Patterns = new[] { "*.*" } }
                }
            });

            var target = _selected;
            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;
                var dest = ModManager.Install(target, _paths, path);
                AppendLog($"已安装 Mod：{Path.GetFileName(dest)}");
            }

            if (files.Count > 0) await LoadModsAsync(target);
        }
        catch (Exception error)
        {
            AppendLog("安装 Mod 失败：" + error.Message);
        }
    }

    // ---------- helpers ----------

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var result = false;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#0B1018")),
            ShowInTaskbar = false
        };

        var confirmButton = new Button { Content = "确定", Classes = { "primary" } };
        var cancelButton = new Button { Content = "取消", Classes = { "ghost" } };
        confirmButton.Click += (_, _) => { result = true; dialog.Close(); };
        cancelButton.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.Parse("#C7D3E2"))
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, confirmButton }
                }
            }
        };

        await dialog.ShowDialog(this);
        return result;
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }

        var stamp = DateTime.Now.ToString("HH:mm:ss");
        LogBox.Text = (LogBox.Text?.Length ?? 0) > 200_000
            ? $"[{stamp}] {line}\n"
            : (LogBox.Text ?? string.Empty) + $"[{stamp}] {line}\n";
        LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
    }
}
