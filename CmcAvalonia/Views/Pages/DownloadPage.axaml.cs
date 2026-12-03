using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Core.Mods;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Tasks;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Dialogs;
using TaskStatus = CmcAvalonia.Core.Tasks.TaskStatus;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 下载页（原版/资源两个 tab）：
/// 原版 tab = 版本清单 + 统一的安装卡（加载器下拉里「原版 / Fabric / Quilt / Forge / NeoForge」）；
/// 资源 tab = 内嵌现有 <see cref="ResourcePage"/>（懒创建一次，之后保留状态）；任务中心常驻底部。
/// </summary>
public partial class DownloadPage : UserControl, ILauncherPage
{
    private static IBrush RowBrush => ThemeStore.Brush("Ink850Brush", "#0E1620");
    private static IBrush RowBorder => ThemeStore.Brush("Ink700Brush", "#1D2937");
    private static IBrush TextBrush => ThemeStore.Brush("TextBrush", "#E6EDF6");
    private static IBrush DimBrush => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush AccentBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush FailBrush => ThemeStore.Brush("DangerBrush", "#F87171");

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

    /// <summary>资源 tab 内嵌的资源中心：首次切过去才创建，之后复用（保留搜索 / 筛选 / 安装目标）。</summary>
    private ResourcePage? _resourcePage;
    private bool _resourceTab;

    /// <summary>XAML 加载器要求公共无参构造；运行时实际走带参构造。</summary>
    public DownloadPage()
        : this(
            CmcPaths.Resolve(Array.Empty<string>()),
            CmcSettings.Load(CmcPaths.Resolve(Array.Empty<string>())),
            _ => { },
            null)
    {
    }

    public DownloadPage(CmcPaths paths, CmcSettings settings, Action<string> log, Action? onVersionsChanged)
    {
        _paths = paths;
        _settings = settings;
        _log = log ?? (_ => { });
        _onVersionsChanged = onVersionsChanged;

        InitializeComponent();
        EnableDropTarget();

        _store = SettingsStore.Open(paths);
        _downloadSettings = DownloadSettings.From(_store);
        _downloader = new Downloader(_downloadSettings, _log);
        _vanilla = new VanillaInstaller(paths, _downloader, _log);
        _loaders = new LoaderInstaller(paths, _downloader, _store, _log);

        _tasks = new TaskCenter(Math.Max(1, _downloadSettings.Concurrency), _log);
        _tasks.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshTasks);

        // 登记给主窗口右下角的「悬浮任务按钮」（TaskCenter 是页面各自持有，不是全局单例）
        CmcAvalonia.Views.Controls.TaskFloatButton.Publish(_tasks);

        LoaderKindBox.ItemsSource = LoaderKinds.All.Select(LoaderKinds.Label).ToList();
        LoaderKindBox.SelectedIndex = 0;
        LoaderVersionBox.ItemsSource = Array.Empty<string>();

        NameBox.TextChanged += (_, _) => UpdatePath();

        _ready = true;
        RefreshTasks();
        UpdatePath();
        UpdateInstallButtonState();
    }

    // ==================== 原版 / 资源 tab ====================

    private void OnPageTabVanillaClicked(object? sender, RoutedEventArgs e) => ShowTab(false);

    private void OnPageTabResourceClicked(object? sender, RoutedEventArgs e) => ShowTab(true);

    /// <summary>切换下载页内的「原版 / 资源」tab；资源中心懒创建一次。</summary>
    private void ShowTab(bool resource)
    {
        _resourceTab = resource;
        PageTabVanilla.Classes.Set("active", !resource);
        PageTabResource.Classes.Set("active", resource);
        VanillaPane.IsVisible = !resource;
        ResourceHost.IsVisible = resource;

        if (!resource) return;

        EnsureResourcePage();
        _resourcePage!.OnActivated();
    }

    private void EnsureResourcePage()
    {
        if (_resourcePage is not null) return;

        // 复用现有资源中心控件本身，不复制它的搜索 / 安装 / 导入逻辑
        _resourcePage = new ResourcePage(_paths, _log, _onVersionsChanged);
        ResourceHost.Content = _resourcePage;
    }

    /// <summary>版本设置页的「下载新 Mod/资源包/光影/数据包」：切到资源 tab 并按版本预填。</summary>
    public void OpenResourceTab(string kind, string mcVersion, string loader)
    {
        ShowTab(true);
        _resourcePage!.Prefill(mcVersion, loader, kind);
    }


    // ==================== 生命周期 ====================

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

        // 停在资源 tab 时回来也要刷新实例列表（可能刚装完新版本）
        if (_resourceTab) _resourcePage?.OnActivated();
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

        // 尽量保持原来的选中项；首次进入默认选最新版本，安装卡直接可用（加载器默认「原版」）
        var index = keepId is null ? -1 : _visible.FindIndex(v => v.Id == keepId);
        if (index >= 0)
        {
            VersionList.SelectedIndex = index;
        }
        else if (_selected is null && _visible.Count > 0)
        {
            VersionList.SelectedIndex = 0;
        }
        else if (_visible.Count == 0)
        {
            _selected = null;
            InstallCard.IsVisible = false;
        }
    }

    private void OnVersionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;

        var index = VersionList.SelectedIndex;
        if (index < 0 || index >= _visible.Count)
        {
            _selected = null;
            InstallCard.IsVisible = false;
            return;
        }

        _selected = _visible[index];
        InstallCard.IsVisible = true;
        PickText.Text = $"{_selected.Id} · {_selected.TypeLabel} · {_selected.ReleaseAt:yyyy-MM-dd}";
        NameBox.Text = _selected.Id;
        InstallHint.Text = string.Empty;
        UpdatePath();

        _ = ReloadLoaderVersionsAsync();
        UpdateInstallButtonState();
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

    // ==================== 安装（原版 / 加载器共用一张卡） ====================

    /// <summary>没手填版本名时的建议名：原版用版本号，加载器用 版本号-加载器-id。</summary>
    private string SuggestedName()
    {
        if (_selected is null) return string.Empty;

        var kind = CurrentKind;
        if (kind == LoaderKind.Vanilla) return _selected.Id;

        var version = CurrentLoaderVersion?.DisplayText;
        if (string.IsNullOrWhiteSpace(version)) return string.Empty;

        return $"{_selected.Id}-{LoaderKinds.Id(kind)}-{version}";
    }

    private void UpdatePath()
    {
        if (!_ready) return;

        var raw = NameBox.Text?.Trim() ?? string.Empty;
        var desired = raw.Length > 0 ? raw : SuggestedName();
        if (desired.Length == 0)
        {
            PathText.Text = "将写入 versions/<版本名>";
            return;
        }

        var safe = Fs.SanitizeName(desired);
        var exists = System.IO.Directory.Exists(System.IO.Path.Combine(_paths.VersionsDir, safe));
        PathText.Text = $"将写入 versions/{safe}" + (exists ? "（已存在，将复用并补齐文件）" : string.Empty);
    }

    /// <summary>按钮文案与可用性随「原版 / 加载器」切换：原版=安装原版，加载器=安装 Fabric…</summary>
    private void UpdateInstallButtonState()
    {
        if (!_ready) return;

        var kind = CurrentKind;
        var ready = _selected is not null
                    && !_busy
                    && (kind == LoaderKind.Vanilla || CurrentLoaderVersion is not null);

        InstallButton.IsEnabled = ready;
        InstallButton.Content = kind == LoaderKind.Vanilla ? "安装原版" : $"安装 {LoaderKinds.Label(kind)}";
    }

    private async void OnInstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy) return;

        var kind = CurrentKind;
        var loaderVersion = CurrentLoaderVersion;
        if (kind != LoaderKind.Vanilla && loaderVersion is null) return;

        var entry = _selected;
        var mc = entry.Id;
        var raw = NameBox.Text?.Trim();
        var desired = string.IsNullOrWhiteSpace(raw) ? SuggestedName() : raw!;
        if (desired.Length == 0) desired = mc;

        var id = Fs.UniqueVersionId(_paths, desired);
        var label = LoaderKinds.Label(kind);
        var assets = AssetsCheck.IsChecked == true;

        _busy = true;
        InstallButton.IsEnabled = false;
        InstallHint.Text = "安装中…";

        LauncherTask task;
        if (kind == LoaderKind.Vanilla)
        {
            var request = new InstallRequest
            {
                VersionId = id,
                SourceVersion = mc,
                McVersion = mc,
                DisplayName = desired,
                DownloadAssets = assets,
            };

            _log($"开始安装 Minecraft {mc} → versions/{id}"
                 + (assets ? "（含资源文件）" : "（不下载资源文件）"));

            task = _tasks.Enqueue(
                $"Minecraft {mc}",
                "install",
                VanillaSteps,
                (t, ct) => _vanilla.InstallAsync(request, progress => _tasks.Report(t, progress), ct));
        }
        else
        {
            var version = loaderVersion!.Version;
            var display = loaderVersion.DisplayText;

            _log($"开始安装 {label} {display}（Minecraft {mc}）→ versions/{id}");

            task = _tasks.Enqueue(
                $"{label} {display}",
                "loader",
                LoaderSteps,
                (t, ct) => _loaders.InstallAsync(
                    kind, mc, version!, desired, assets,
                    progress => _tasks.Report(t, progress),
                    ct));
        }

        try
        {
            await task.Completion.ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
        }

        if (task.Status == TaskStatus.Done)
        {
            InstallHint.Text = kind == LoaderKind.Vanilla ? "安装完成" : $"{label} 安装完成";
            _onVersionsChanged?.Invoke();
        }
        else
        {
            InstallHint.Text = task.Status == TaskStatus.Canceled
                ? "已取消"
                : $"安装失败：{task.Error}";
        }

        UpdateInstallButtonState();
    }

    // ==================== 加载器选项 ====================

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

        // 版本名默认等于原版版本号，只对「原版」有意义；切到加载器时清掉，让建议名生效
        if (CurrentKind != LoaderKind.Vanilla && NameBox.Text == _selected?.Id)
        {
            NameBox.Text = string.Empty;
        }

        UpdatePath();
        await ReloadLoaderVersionsAsync().ConfigureAwait(true);
    }

    private void OnLoaderVersionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        UpdatePath();
        UpdateInstallButtonState();
    }

    private async Task ReloadLoaderVersionsAsync()
    {
        if (!_ready) return;

        var kind = CurrentKind;
        _loaderVersions.Clear();
        LoaderVersionBox.ItemsSource = Array.Empty<string>();
        LoaderVersionBox.SelectedIndex = -1;
        LoaderVersionBox.IsEnabled = false;

        if (kind == LoaderKind.Vanilla)
        {
            LoaderStatusText.Text = "原版：不需要加载器版本。";
            UpdatePath();
            UpdateInstallButtonState();
            return;
        }

        if (_selected is null)
        {
            LoaderStatusText.Text = "先在上方选一个原版版本。";
            UpdatePath();
            UpdateInstallButtonState();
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
            UpdatePath();
            UpdateInstallButtonState();
        }
    }

    // ==================== 任务卡 ====================

    private void OnClearFinishedClicked(object? sender, RoutedEventArgs e) => _tasks.ClearFinished();

    /// <summary>「查看全部」：打开「安装详情」窗口（共享同一个 TaskCenter 实例）。</summary>
    private void OnOpenTaskDetailClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var window = new TaskDetailWindow(_tasks);
        _ = window.ShowDialog(owner);
    }

    private void RefreshTasks()
    {
        if (!_ready) return;

        var snapshot = _tasks.Snapshot();
        var running = snapshot.Count(t => t.Status == TaskStatus.Running);
        var failed = snapshot.Count(t => t.Status == TaskStatus.Failed);
        var doneCount = snapshot.Count(t => t.Status == TaskStatus.Done);
        var finished = snapshot.Count(t => t.IsFinished);

        // 底部卡片只显示最近 3 个任务（最新的在上），完整列表去「查看全部」
        TaskList.Children.Clear();
        foreach (var task in snapshot.Reverse().Take(3))
        {
            TaskList.Children.Add(BuildCompactTaskRow(task));
        }

        var (done, total, any) = _tasks.Totals();
        var speed = _tasks.TotalSpeed();

        if (!any)
        {
            TotalBar.Value = 0;
            TotalBar.Maximum = 1;
            TotalPercentText.Text = string.Empty;
            TaskBadgeText.Text = string.Empty;
            TotalText.Text = "暂无任务。在右侧安装卡里装一个原版或整合包试试。";
            TotalSpeedText.Text = string.Empty;
            return;
        }

        TaskBadgeText.Text = failed > 0
            ? $"共 {snapshot.Count} 个 · 进行中 {running} · 失败 {failed}"
            : $"共 {snapshot.Count} 个 · 进行中 {running} · 已完成 {doneCount}";

        double percent;
        if (total > 0)
        {
            TotalBar.Maximum = Math.Max(1, total);
            TotalBar.Value = Math.Min(done, total);
            percent = (double)done / total;
        }
        else
        {
            // 加载器安装这类任务没有字节数，按「已完成 / 总数」算进度
            TotalBar.Maximum = Math.Max(1, snapshot.Count);
            TotalBar.Value = finished;
            percent = snapshot.Count > 0 ? (double)finished / snapshot.Count : 0;
        }

        TotalPercentText.Text = $"{Math.Clamp(percent, 0, 1) * 100:0}%";

        var text = total > 0
            ? $"{Humanize.Bytes(done)} / {Humanize.Bytes(total)}"
            : Humanize.Bytes(done);
        TotalText.Text = running > 0
            ? $"{text} · {finished}/{snapshot.Count} 个任务已完成（{running} 个进行中）"
            : $"{text} · {finished}/{snapshot.Count} 个任务（已结束）";

        var parts = new List<string>();
        if (speed > 1) parts.Add(Humanize.Speed(speed));
        var eta = snapshot.Where(t => t.Status == TaskStatus.Running && t.Eta is not null)
            .Select(t => t.Eta!.Value)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();
        if (eta.TotalSeconds >= 1) parts.Add("剩余 " + Humanize.Duration(eta));

        TotalSpeedText.Text = string.Join(" · ", parts);
    }

    /// <summary>最近任务的一行紧凑视图：标题 + 状态/进度/速度；失败原因去「查看全部」里看。</summary>
    private Control BuildCompactTaskRow(LauncherTask task)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

        grid.Children.Add(new TextBlock
        {
            Text = task.Title,
            FontSize = 12,
            Foreground = TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var info = $"{task.StatusLabel} · {TaskFraction(task) * 100:0}%";
        if (task.Status == TaskStatus.Running && task.SpeedText.Length > 0) info += " · " + task.SpeedText;

        var infoText = new TextBlock
        {
            Text = info,
            FontSize = 11.5,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = task.Status switch
            {
                TaskStatus.Failed => FailBrush,
                TaskStatus.Done => AccentBrush,
                _ => DimBrush,
            },
        };
        Grid.SetColumn(infoText, 1);
        grid.Children.Add(infoText);

        if (task.CanCancel)
        {
            var cancel = new Button { Content = "取消", Classes = { "ghost", "tiny" }, Tag = task.Id };
            cancel.Click += OnCancelTaskClicked;
            Grid.SetColumn(cancel, 2);
            grid.Children.Add(cancel);
        }

        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(grid);
        row.Children.Add(new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = TaskFraction(task),
            Height = 3,
            Background = RowBorder,
            Foreground = task.Status switch
            {
                TaskStatus.Failed => FailBrush,
                TaskStatus.Canceled => DimBrush,
                _ => AccentBrush,
            },
        });

        return row;
    }

    /// <summary>任务进度比例：有字节数用字节，否则用步骤完成比例（加载器安装这类任务没有 BytesTotal）。</summary>
    private static double TaskFraction(LauncherTask task)
    {
        if (task.BytesTotal > 0) return Math.Clamp(task.Fraction, 0, 1);
        if (task.Steps.Count == 0) return task.Status == TaskStatus.Done ? 1 : 0;

        var done = task.Steps.Count(step => step.Status == TaskStatus.Done);
        return Math.Clamp((double)done / task.Steps.Count, 0, 1);
    }

    private void OnCancelTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            _tasks.Cancel(id);
        }
    }

    // ==================== 拖入文件安装 ====================

    /// <summary>挂上拖放事件（构造函数里调用一次）。</summary>
    private void EnableDropTarget()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDropDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDropDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDropDragLeave);
        AddHandler(DragDrop.DropEvent, OnDropFiles);
    }

    private void OnDropDragEnter(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        SetDropOverlay(ReadDroppedPaths(e.Data).Count > 0);
    }

    private void OnDropDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (ReadDroppedPaths(e.Data).Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            SetDropOverlay(false);
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        SetDropOverlay(true);
    }

    private void OnDropDragLeave(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        // 事件从子控件冒上来时指针还在页面里，只有真离开边界才收起高亮
        var point = e.GetPosition(this);
        if (point.X < 0 || point.Y < 0 || point.X > Bounds.Width || point.Y > Bounds.Height)
        {
            SetDropOverlay(false);
        }
    }

    private async void OnDropFiles(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        SetDropOverlay(false);
        try
        {
            await HandleDroppedAsync(ReadDroppedPaths(e.Data));
        }
        catch (Exception error)
        {
            ShowDropNotice("拖放处理失败：" + error.Message, isError: true);
            _log("拖放：处理失败 " + error.Message);
        }
    }

    private void SetDropOverlay(bool visible) => DropOverlay.IsVisible = visible;

    private void ShowDropNotice(string text, bool isError)
    {
        DropNotice.Text = text;
        DropNotice.Foreground = isError ? FailBrush : AccentBrush;
        DropNotice.IsVisible = text.Length > 0;
    }

    /// <summary>从 DataObject 里拿本地文件路径（拿不到就返回空列表）。</summary>
    private static List<string> ReadDroppedPaths(IDataObject? data)
    {
        var paths = new List<string>();
        if (data is null) return paths;
        if (!data.Contains(DataFormats.Files)) return paths;
#pragma warning disable CS8602 // Avalonia DataObjectExtensions 的可空注解与实际返回不一致
        foreach (var item in data.GetFiles())
        {
            var path = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && paths.Count < DropProbe.MaxFiles) paths.Add(path);
        }
#pragma warning restore CS8602

        return paths;
    }

    private async Task HandleDroppedAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            ShowDropNotice("没有读到本地文件路径（网页里的内容或远程文件拖不进来）。", isError: true);
            _log("拖放：没有拿到本地文件路径");
            return;
        }

        var probes = DropProbe.TryProbeAll(paths);
        var supported = probes.Where(item => item.Kind != DropKind.Unsupported).ToList();
        if (supported.Count == 0)
        {
            var reason = probes.Count > 0 ? probes[0].Message : "未知原因。";
            ShowDropNotice("不支持这个文件：" + reason, isError: true);
            _log($"拖放：不支持 {probes.FirstOrDefault()?.FileName ?? paths[0]}（{reason}）");
            return;
        }

        if (supported[0].IsPack)
        {
            await ImportDroppedPackAsync(supported[0], supported.Count > 1);
            return;
        }

        await InstallDroppedModsAsync(supported);
    }

    private async Task ImportDroppedPackAsync(DropProbeResult probe, bool extraIgnored)
    {
        var isolation = _store.Flag("versionIsolation", true);
        var dialog = DropImportWindow.ForModpack(probe, _paths, isolation);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        if (!await dialog.ShowAsync(owner) || !dialog.Confirmed) return;

        EnsureResourcePage();
        ShowDropNotice($"正在导入「{probe.FileName}」→ 实例 {dialog.InstanceName} …", isError: false);

        ModpackImportResult? result;
        try
        {
            result = await _resourcePage!.ImportDroppedPackAsync(probe.Path, dialog.InstanceName);
        }
        catch (Exception error)
        {
            ShowDropNotice("导入失败：" + error.Message, isError: true);
            _log($"拖放：整合包「{probe.FileName}」导入失败（{error.Message}）");
            return;
        }

        if (result is null)
        {
            var reason = _resourcePage!.LastImportError;
            if (reason.Length == 0) reason = "已取消";
            ShowDropNotice("导入失败：" + reason, isError: true);
            _log($"拖放：整合包「{probe.FileName}」导入失败（{reason}）");
            return;
        }

        var ignored = extraIgnored ? "（一次只处理一个整合包，其余已忽略）" : string.Empty;
        ShowDropNotice($"导入完成：实例「{result.VersionId}」· {result.Summary}{ignored}", isError: false);
        _log($"拖放：整合包「{probe.FileName}」→ 实例「{result.VersionId}」，{result.ModCount} 个 Mod、{result.OverrideFiles} 个覆盖文件。");
    }

    private async Task InstallDroppedModsAsync(IReadOnlyList<DropProbeResult> probes)
    {
        var instances = VersionScanner.Scan(_paths);
        var dialog = DropImportWindow.ForMod(probes[0], _paths, instances);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        if (!await dialog.ShowAsync(owner) || !dialog.Confirmed) return;

        var instance = instances.FirstOrDefault(item => item.Id == dialog.TargetInstanceId);
        if (instance is null)
        {
            ShowDropNotice("目标实例不存在（可能刚被删除）。", isError: true);
            return;
        }

        var copied = new List<string>();
        var failed = new List<string>();
        foreach (var probe in probes)
        {
            try
            {
                copied.Add(ModManager.Install(instance, _paths, probe.Path));
            }
            catch (Exception error)
            {
                failed.Add($"{probe.FileName}：{error.Message}");
            }
        }

        if (copied.Count == 0)
        {
            ShowDropNotice("复制失败：" + string.Join("；", failed), isError: true);
            _log($"拖放：{probes.Count} 个文件复制到「{instance.Id}」全部失败");
            return;
        }

        var name = instance.Name.Length > 0 ? instance.Name : instance.Id;
        var message = $"已放入实例「{name}」的 mods/：{copied.Count} 个文件";
        if (failed.Count > 0) message += "（失败 " + failed.Count + " 个：" + string.Join("；", failed) + "）";
        ShowDropNotice(message, isError: failed.Count > 0);
        _log($"拖放：{string.Join("、", copied.Select(Path.GetFileName))} → 实例「{instance.Id}」/mods");
    }
}
