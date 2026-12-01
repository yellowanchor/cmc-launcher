using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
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

    public MainWindow()
    {
        InitializeComponent();
        _paths = CmcPaths.Resolve(Environment.GetCommandLineArgs());
        _settings = CmcSettings.Load(_paths);
        _launcher = new MinecraftLauncher(_paths, AppendLog);
        RootText.Text = $"数据目录：{_paths.Root}";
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
        OpenFolder(Path.Combine(_selected.GameDir(_paths), "mods"));
    }

    private void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
        }
        catch (Exception error)
        {
            AppendLog("打开文件夹失败：" + error.Message);
        }
    }

    private void OnClearLog(object? sender, RoutedEventArgs e) => LogBox.Text = string.Empty;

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
