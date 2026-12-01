using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;
using TaskStatus = CmcAvalonia.Core.Tasks.TaskStatus;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 下载页（旧版 P5 任务中心 + P6 下载流程）：
/// 原版安装卡（版本清单 + 快捷卡 + 安装选项）、加载器卡（Fabric/Quilt/Forge/NeoForge）、任务卡（总进度 + 逐任务进度）。
/// </summary>
public partial class DownloadPage : UserControl, ILauncherPage
{
    private static readonly IBrush RowBrush = new SolidColorBrush(Color.Parse("#0E1620"));
    private static readonly IBrush RowBorder = new SolidColorBrush(Color.Parse("#1D2937"));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#E6EDF6"));
    private static readonly IBrush DimBrush = new SolidColorBrush(Color.Parse("#8A99AC"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#3DD68C"));
    private static readonly IBrush FailBrush = new SolidColorBrush(Color.Parse("#F87171"));

    private static readonly (string Id, string Label)[] VanillaSteps =
    {
        ("version", "读取版本信息"),
        ("client", "下载客户端"),
        ("libraries", "下载库文件"),
        ("logging", "下载日志配置"),
        ("assets", "下载资源文件"),
        ("done", "完成"),
    };

    private static readonly (string Id, string Label)[] LoaderSteps =
    {
        ("installer", "安装器"),
        ("version", "读取加载器配置"),
        ("client", "下载客户端"),
        ("libraries", "下载库文件"),
        ("logging", "下载日志配置"),
        ("assets", "下载资源文件"),
        ("done", "完成"),
    };

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly Action? _onVersionsChanged;
    private readonly Action? _onOpenResource;
    private readonly Action? _onImportPack;

    private CmcSettings _settings;
    private SettingsStore _store;
    private DownloadSettings _downloadSettings;
    private Downloader _downloader;
    private readonly TaskCenter _tasks;
    private VanillaInstaller _vanilla;
    private LoaderInstaller _loaders;

    private VersionManifest? _manifest;
    private List<VersionEntry> _visible = new();
    private VersionEntry? _selected;
    private string _typeFilter = "release";
    private bool _loadingManifest;
    private bool _busy;
    private bool _ready;

    private readonly List<LoaderVersionInfo> _loaderVersions = new();
    private bool _loadingLoaders;

    /// <summary>XAML 加载器要求公共无参构造；运行时实际走带参构造。</summary>
    public DownloadPage()
        : this(
            CmcPaths.Resolve(Array.Empty<string>()),
            CmcSettings.Load(CmcPaths.Resolve(Array.Empty<string>())),
            _ => { },
            null,
            null,
            null)
    {
    }

    public DownloadPage(CmcPaths paths, CmcSettings settings, Action<string> log, Action? onVersionsChanged,
        Action? onOpenResource = null, Action? onImportPack = null)
    {
        _paths = paths;
        _settings = settings;
        _log = log ?? (_ => { });
        _onVersionsChanged = onVersionsChanged;
        _onOpenResource = onOpenResource;
        _onImportPack = onImportPack;

        InitializeComponent();

        _store = SettingsStore.Open(paths);
        _downloadSettings = DownloadSettings.From(_store);
        _downloader = new Downloader(_downloadSettings, _log);
        _vanilla = new VanillaInstaller(paths, _downloader, _log);
        _loaders = new LoaderInstaller(paths, _downloader, _store, _log);

        _tasks = new TaskCenter(Math.Max(1, _downloadSettings.Concurrency), _log);
        _tasks.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshTasks);

        LoaderKindBox.ItemsSource = LoaderKinds.All.Select(LoaderKinds.Label).ToList();
        LoaderKindBox.SelectedIndex = 0;
        LoaderVersionBox.ItemsSource = Array.Empty<string>();

        VanillaNameBox.TextChanged += (_, _) => UpdateVanillaPath();
        LoaderNameBox.TextChanged += (_, _) => UpdateLoaderPath();

        _ready = true;
        RefreshTasks();
        UpdateVanillaPath();
        UpdateLoaderPath();
    }

    // ==================== 生命周期 ====================

    /// <summary>社区资源卡的「打开资源中心」：交给 MainWindow 切页。</summary>
    private void OnOpenResourceClicked(object? sender, RoutedEventArgs e)
    {
        if (_onOpenResource is null)
        {
            AppendHint("资源中心入口没有接线（OnOpenResource 为空）。");
            return;
        }

        _onOpenResource();
    }

    /// <summary>社区资源卡的「导入整合包」：切到资源页并弹导入对话框。</summary>
    private void OnImportPackClicked(object? sender, RoutedEventArgs e)
    {
        if (_onImportPack is null)
        {
            AppendHint("整合包导入入口没有接线（OnImportPack 为空）。");
            return;
        }

        _onImportPack();
    }

    private void AppendHint(string text) => _log("下载页：" + text);

    public void OnActivated()
    {
        // 设置页可能刚改过下载源 / 并发 / 限速，这里重新读一遍
        _settings = CmcSettings.Load(_paths);
        _store = SettingsStore.Open(_paths);

        var fresh = DownloadSettings.From(_store);
        if (fresh.MirrorFirst != _downloadSettings.MirrorFirst
            || Math.Abs(fresh.SpeedLimitKb - _downloadSettings.SpeedLimitKb) > 0.01
            || !string.Equals(fresh.Proxy, _downloadSettings.Proxy, StringComparison.Ordinal)
            || fresh.VerifySsl != _downloadSettings.VerifySsl
            || fresh.Retries != _downloadSettings.Retries)
        {
            _downloader.Dispose();
            _downloadSettings = fresh;
            _downloader = new Downloader(_downloadSettings, _log);
            _vanilla = new VanillaInstaller(_paths, _downloader, _log);
            _loaders = new LoaderInstaller(_paths, _downloader, _store, _log);
        }

        _ = RefreshStatusAsync();

        if (_manifest is null)
        {
            _ = LoadManifestAsync(false);
        }
        else
        {
            ApplyQuickCards();
        }
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            var java = await Task.Run(() => JavaRuntime.Find(_paths, _settings)).ConfigureAwait(true);

            var limitText = _downloadSettings.SpeedLimitKb <= 0
                ? "无"
                : $"{_downloadSettings.SpeedLimitKb:0} KB/s";
            var javaText = java is null ? "未找到（请在设置里指定）" : java.Display;

            StatusLine.Text = $"Java：{javaText} · 下载源：{DownloadUrls.SourceLabel(_downloadSettings.MirrorFirst)}"
                              + $" · 并发 {Math.Max(1, _downloadSettings.Concurrency)} · 限速 {limitText}";
        }
        catch (Exception error)
        {
            _log($"检查 Java 失败：{error.Message}");
        }
    }

    // ==================== 版本清单 ====================

    private async Task LoadManifestAsync(bool force)
    {
        if (_loadingManifest) return;
        _loadingManifest = true;
        ManifestInfo.Text = "正在读取版本清单…";

        try
        {
            _manifest = await VersionMeta.LoadManifestAsync(_downloader, _paths, force, CancellationToken.None)
                .ConfigureAwait(true);
            ApplyQuickCards();
            RebuildVersionList();
            ManifestInfo.Text = $"共 {_manifest.Versions.Count} 个版本 · {_manifest.FetchedAt:HH:mm} 更新";
        }
        catch (Exception error)
        {
            ManifestInfo.Text = "版本清单读取失败（检查网络或下载源）";
            _log($"读取版本清单失败：{error.Message}");
        }
        finally
        {
            _loadingManifest = false;
        }
    }

    private void ApplyQuickCards()
    {
        if (_manifest is null) return;

        var release = _manifest.Find(_manifest.LatestRelease);
        var snapshot = _manifest.Find(_manifest.LatestSnapshot);

        QuickReleaseVersion.Text = release?.Id ?? _manifest.LatestRelease;
        QuickReleaseDate.Text = release is null ? string.Empty : $"{release.TypeLabel} · {release.ReleaseAt:yyyy-MM-dd}";
        QuickSnapshotVersion.Text = snapshot?.Id ?? _manifest.LatestSnapshot;
        QuickSnapshotDate.Text = snapshot is null ? string.Empty : $"{snapshot.TypeLabel} · {snapshot.ReleaseAt:yyyy-MM-dd}";
    }

    private void OnTypeReleaseClicked(object? sender, RoutedEventArgs e) => SetType("release");
    private void OnTypeSnapshotClicked(object? sender, RoutedEventArgs e) => SetType("snapshot");
    private void OnTypeOldClicked(object? sender, RoutedEventArgs e) => SetType("old");
    private void OnTypeAllClicked(object? sender, RoutedEventArgs e) => SetType("all");

    private void SetType(string type)
    {
        _typeFilter = type;
        TabRelease.Classes.Set("active", type == "release");
        TabSnapshot.Classes.Set("active", type == "snapshot");
        TabOld.Classes.Set("active", type == "old");
        TabAll.Classes.Set("active", type == "all");
        RebuildVersionList();
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_ready) RebuildVersionList();
    }

    private void RebuildVersionList()
    {
        var keyword = SearchBox.Text?.Trim() ?? string.Empty;
        var entries = _manifest?.Versions ?? (IReadOnlyList<VersionEntry>)Array.Empty<VersionEntry>();

        IEnumerable<VersionEntry> filtered = _typeFilter switch
        {
            "release" => entries.Where(v => v.Type == "release"),
            "snapshot" => entries.Where(v => v.Type == "snapshot"),
            "old" => entries.Where(v => v.Type is "old_beta" or "old_alpha"),
            _ => entries,
        };

        if (keyword.Length > 0)
        {
            filtered = filtered.Where(v => v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        _visible = filtered.ToList();

        var keepId = _selected?.Id;
        VersionList.Items.Clear();

        foreach (var entry in _visible)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock
            {
                Text = entry.Id,
                FontSize = 12.5,
                Foreground = TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var meta = new TextBlock
            {
                Text = $"{entry.TypeLabel} · {entry.ReleaseAt:yyyy-MM-dd}",
                FontSize = 11.5,
                Foreground = DimBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);

            var item = new ListBoxItem { Content = row };
            Avalonia.Automation.AutomationProperties.SetName(item, entry.Id);
            VersionList.Items.Add(item);
        }

        // 尽量保持原来的选中项
        var index = keepId is null ? -1 : _visible.FindIndex(v => v.Id == keepId);
        if (index >= 0)
        {
            VersionList.SelectedIndex = index;
        }
        else if (_visible.Count == 0)
        {
            _selected = null;
            VanillaInstallCard.IsVisible = false;
        }
    }

    private void OnVersionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;

        var index = VersionList.SelectedIndex;
        if (index < 0 || index >= _visible.Count)
        {
            _selected = null;
            VanillaInstallCard.IsVisible = false;
            return;
        }

        _selected = _visible[index];
        VanillaInstallCard.IsVisible = true;
        VanillaPickText.Text = $"{_selected.Id} · {_selected.TypeLabel} · {_selected.ReleaseAt:yyyy-MM-dd}";
        VanillaNameBox.Text = _selected.Id;
        VanillaHint.Text = string.Empty;
        UpdateVanillaPath();

        LoaderBaseText.Text = $"基于 {_selected.Id} 安装加载器（需要原版已装或本次一并安装）。";
        UpdateLoaderPath();
        _ = ReloadLoaderVersionsAsync();
    }

    private void OnQuickReleaseClicked(object? sender, RoutedEventArgs e) => SelectVersion(_manifest?.LatestRelease);
    private void OnQuickSnapshotClicked(object? sender, RoutedEventArgs e) => SelectVersion(_manifest?.LatestSnapshot);

    private void SelectVersion(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || _manifest is null) return;

        // 快捷卡可能指向当前分桶之外的版本，先切到「全部」保证可见
        if (_visible.All(v => v.Id != id))
        {
            SetType("all");
        }

        var index = _visible.FindIndex(v => v.Id == id);
        if (index < 0) return;

        VersionList.SelectedIndex = index;
        VersionList.ScrollIntoView(index);
    }

    // ==================== 原版安装 ====================

    private void UpdateVanillaPath()
    {
        var raw = VanillaNameBox.Text;
        var desired = string.IsNullOrWhiteSpace(raw) ? _selected?.Id ?? string.Empty : raw.Trim();
        if (desired.Length == 0)
        {
            VanillaPathText.Text = "将写入 versions/<版本名>";
            return;
        }

        var safe = Fs.SanitizeName(desired);
        var exists = System.IO.Directory.Exists(System.IO.Path.Combine(_paths.VersionsDir, safe));
        VanillaPathText.Text = $"将写入 versions/{safe}" + (exists ? "（已存在，将复用并补齐文件）" : string.Empty);
    }

    private async void OnVanillaInstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy) return;

        var entry = _selected;
        var raw = VanillaNameBox.Text?.Trim();
        var desired = string.IsNullOrWhiteSpace(raw) ? entry.Id : raw!;
        var id = Fs.UniqueVersionId(_paths, desired);

        var request = new InstallRequest
        {
            VersionId = id,
            SourceVersion = entry.Id,
            McVersion = entry.Id,
            DisplayName = desired,
            DownloadAssets = VanillaAssetsCheck.IsChecked == true,
        };

        _busy = true;
        VanillaInstallButton.IsEnabled = false;
        VanillaHint.Text = "安装中…";

        _log($"开始安装 Minecraft {entry.Id} → versions/{id}"
             + (request.DownloadAssets ? "（含资源文件）" : "（不下载资源文件）"));

        var task = _tasks.Enqueue(
            $"Minecraft {entry.Id}",
            "install",
            VanillaSteps,
            (t, ct) => _vanilla.InstallAsync(request, progress => _tasks.Report(t, progress), ct));

        try
        {
            await task.Completion.ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
            VanillaInstallButton.IsEnabled = true;
        }

        if (task.Status == TaskStatus.Done)
        {
            VanillaHint.Text = "安装完成";
            _onVersionsChanged?.Invoke();
        }
        else
        {
            VanillaHint.Text = task.Status == TaskStatus.Canceled ? "已取消" : "失败：" + task.Error;
        }
    }

    // ==================== 加载器 ====================

    private LoaderKind CurrentKind =>
        LoaderKindBox.SelectedIndex >= 0 && LoaderKindBox.SelectedIndex < LoaderKinds.All.Length
            ? LoaderKinds.All[LoaderKindBox.SelectedIndex]
            : LoaderKind.Vanilla;

    private LoaderVersionInfo? CurrentLoaderVersion =>
        LoaderVersionBox.SelectedIndex >= 0 && LoaderVersionBox.SelectedIndex < _loaderVersions.Count
            ? _loaderVersions[LoaderVersionBox.SelectedIndex]
            : null;

    private async void OnLoaderKindChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        await ReloadLoaderVersionsAsync().ConfigureAwait(true);
    }

    private void OnLoaderVersionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        UpdateLoaderPath();
    }

    private async Task ReloadLoaderVersionsAsync()
    {
        if (!_ready) return;

        var kind = CurrentKind;
        _loaderVersions.Clear();
        LoaderVersionBox.ItemsSource = Array.Empty<string>();
        LoaderVersionBox.IsEnabled = false;
        LoaderInstallButton.IsEnabled = false;

        if (kind == LoaderKind.Vanilla)
        {
            LoaderStatusText.Text = "原版不需要加载器版本，直接用上方的原版安装卡。";
            UpdateLoaderPath();
            return;
        }

        if (_selected is null)
        {
            LoaderStatusText.Text = "先在上方选一个原版版本。";
            UpdateLoaderPath();
            return;
        }

        if (_loadingLoaders) return;
        _loadingLoaders = true;
        LoaderStatusText.Text = $"正在获取 {LoaderKinds.Label(kind)} 版本列表…";

        try
        {
            var list = await _loaders.ListAsync(kind, _selected.Id, CancellationToken.None).ConfigureAwait(true);
            _loaderVersions.AddRange(list);

            LoaderVersionBox.ItemsSource = _loaderVersions.Select(v => v.Label).ToList();
            if (_loaderVersions.Count > 0)
            {
                LoaderVersionBox.SelectedIndex = 0;
                LoaderVersionBox.IsEnabled = true;
                LoaderInstallButton.IsEnabled = true;
                LoaderStatusText.Text = $"{LoaderKinds.Label(kind)} 共 {_loaderVersions.Count} 个版本（{_selected.Id}）";
            }
            else
            {
                LoaderStatusText.Text = $"{_selected.Id} 没有可用的 {LoaderKinds.Label(kind)} 版本";
            }

            if (kind is LoaderKind.Fabric or LoaderKind.Quilt)
            {
                var installer = await _loaders.LatestInstallerVersionAsync(kind, CancellationToken.None).ConfigureAwait(true);
                if (installer.Length > 0)
                {
                    _log($"{LoaderKinds.Label(kind)} 安装器版本：{installer}（profile 安装不依赖它）");
                }
            }
        }
        catch (Exception error)
        {
            LoaderStatusText.Text = $"读取失败：{error.Message}";
            _log($"读取 {LoaderKinds.Label(kind)} 版本列表失败：{error.Message}");
        }
        finally
        {
            _loadingLoaders = false;
            UpdateLoaderPath();
        }
    }

    private void UpdateLoaderPath()
    {
        var kind = CurrentKind;
        if (kind == LoaderKind.Vanilla)
        {
            LoaderPathText.Text = string.Empty;
            return;
        }

        var raw = LoaderNameBox.Text?.Trim() ?? string.Empty;
        if (raw.Length > 0)
        {
            LoaderPathText.Text = $"将写入 versions/{Fs.SanitizeName(raw)}";
            return;
        }

        if (_selected is null)
        {
            LoaderPathText.Text = "将写入 versions/<版本名>";
            return;
        }

        var version = CurrentLoaderVersion?.DisplayText;
        if (string.IsNullOrWhiteSpace(version))
        {
            LoaderPathText.Text = "将写入 versions/<版本名>";
            return;
        }

        var suggested = $"{_selected.Id}-{LoaderKinds.Id(kind)}-{version}";

        LoaderPathText.Text = $"将写入 versions/{Fs.SanitizeName(suggested)}";
    }

    private async void OnLoaderInstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var kind = CurrentKind;
        if (kind == LoaderKind.Vanilla)
        {
            LoaderStatusText.Text = "原版请用上方的原版安装卡。";
            return;
        }

        if (_selected is null)
        {
            LoaderStatusText.Text = "先在上方选一个原版版本。";
            return;
        }

        var loaderVersion = CurrentLoaderVersion?.Version;
        if (string.IsNullOrWhiteSpace(loaderVersion))
        {
            LoaderStatusText.Text = "先选一个加载器版本。";
            return;
        }

        // 展示用版本号（NeoForge 1.20.1 的 maven 版本带 mc 前缀，展示时要去掉）
        var displayVersion = CurrentLoaderVersion!.DisplayText;

        var mc = _selected.Id;
        var label = LoaderKinds.Label(kind);
        var raw = LoaderNameBox.Text?.Trim();
        var name = string.IsNullOrWhiteSpace(raw) ? null : raw;

        _busy = true;
        LoaderInstallButton.IsEnabled = false;
        LoaderStatusText.Text = $"安装 {label} {displayVersion}…";

        _log($"开始安装 {label} {displayVersion}（Minecraft {mc}）");

        // 注意：任务体在线程池线程执行，任何控件属性都必须在 UI 线程先取好（否则 Avalonia 抛
        // “Call from invalid thread”）。
        var loaderAssets = LoaderAssetsCheck.IsChecked == true;

        var task = _tasks.Enqueue(
            $"{label} {displayVersion}",
            "loader",
            LoaderSteps,
            (t, ct) => _loaders.InstallAsync(
                kind, mc, loaderVersion!, name,
                loaderAssets,
                progress => _tasks.Report(t, progress),
                ct));

        try
        {
            await task.Completion.ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
            LoaderInstallButton.IsEnabled = true;
        }

        if (task.Status == TaskStatus.Done)
        {
            LoaderStatusText.Text = $"{label} 安装完成";
            _onVersionsChanged?.Invoke();
        }
        else
        {
            LoaderStatusText.Text = task.Status == TaskStatus.Canceled
                ? "已取消"
                : $"安装失败：{task.Error}";
        }
    }

    // ==================== 任务卡 ====================

    private void OnClearFinishedClicked(object? sender, RoutedEventArgs e) => _tasks.ClearFinished();

    private void RefreshTasks()
    {
        if (!_ready) return;

        var snapshot = _tasks.Snapshot();
        TaskList.Children.Clear();

        foreach (var task in snapshot)
        {
            TaskList.Children.Add(BuildTaskRow(task));
        }

        var (done, total, any) = _tasks.Totals();
        var speed = _tasks.TotalSpeed();

        if (!any)
        {
            TotalBar.Value = 0;
            TotalBar.Maximum = 1;
            TotalText.Text = "暂无任务";
            TotalSpeedText.Text = string.Empty;
            return;
        }

        TotalBar.Maximum = Math.Max(1, total);
        TotalBar.Value = Math.Min(done, total);

        var text = total > 0
            ? $"{Humanize.Bytes(done)} / {Humanize.Bytes(total)}"
            : Humanize.Bytes(done);
        var running = snapshot.Count(t => t.Status == TaskStatus.Running);
        TotalText.Text = running > 0
            ? $"{text} · 共 {snapshot.Count} 个任务（{running} 个进行中）"
            : $"{text} · 共 {snapshot.Count} 个任务（已结束）";

        var parts = new List<string>();
        if (speed > 1) parts.Add(Humanize.Speed(speed));
        var eta = snapshot.Where(t => t.Status == TaskStatus.Running && t.Eta is not null)
            .Select(t => t.Eta!.Value)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();
        if (eta.TotalSeconds >= 1) parts.Add("剩余 " + Humanize.Duration(eta));

        TotalSpeedText.Text = string.Join(" · ", parts);
    }

    private Control BuildTaskRow(LauncherTask task)
    {
        var stack = new StackPanel { Spacing = 5 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Text = task.Title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var status = new TextBlock
        {
            Text = task.StatusLabel,
            FontSize = 11.5,
            Foreground = task.Status switch
            {
                TaskStatus.Failed => FailBrush,
                TaskStatus.Done => AccentBrush,
                TaskStatus.Canceled => DimBrush,
                _ => DimBrush,
            },
        };
        Grid.SetColumn(status, 1);
        head.Children.Add(status);
        stack.Children.Add(head);

        stack.Children.Add(new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = task.Fraction <= 0 && task.Status == TaskStatus.Running ? 0 : task.Fraction,
            Height = 4,
            Background = RowBorder,
            Foreground = task.Status == TaskStatus.Failed ? FailBrush : AccentBrush,
        });

        var detail = task.Stage;
        if (task.Detail.Length > 0 && task.Status == TaskStatus.Running
            && !string.Equals(task.Detail, task.Stage, StringComparison.Ordinal))
        {
            detail += " · " + task.Detail;
        }

        var info = string.Join(" · ", new[]
        {
            detail,
            task.ByteText,
            task.SpeedText,
            task.EtaText,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        foot.Children.Add(new TextBlock
        {
            Text = info,
            FontSize = 11.5,
            Foreground = DimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (task.CanCancel)
        {
            var cancel = new Button { Content = "取消", Classes = { "ghost", "tiny" }, Tag = task.Id };
            cancel.Click += OnCancelTaskClicked;
            Grid.SetColumn(cancel, 1);
            foot.Children.Add(cancel);
        }

        stack.Children.Add(foot);

        if (task.Status is TaskStatus.Failed && !string.IsNullOrWhiteSpace(task.Error))
        {
            stack.Children.Add(new TextBlock
            {
                Text = task.Error,
                FontSize = 11.5,
                Foreground = FailBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return new Border
        {
            Background = RowBrush,
            BorderBrush = RowBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = stack,
        };
    }

    private void OnCancelTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            _tasks.Cancel(id);
        }
    }
}
