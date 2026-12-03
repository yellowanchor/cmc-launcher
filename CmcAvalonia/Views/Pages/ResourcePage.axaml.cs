using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Content;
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
/// 资源中心（对应旧版 <c>components/ResourceBrowser.tsx</c>）：
/// 顶部分类 + 筛选 → 左侧结果列表 / 右侧详情与版本表格 → 一键装到指定实例。
/// 整合包走 <see cref="ModpackImporter"/> 装成新实例。
/// </summary>
public partial class ResourcePage : UserControl, ILauncherPage
{
    private static IBrush TextColor => ThemeStore.Brush("TextBrush", "#E6EDF6");
    private static IBrush DimColor => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush AccentColor => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush FailColor => ThemeStore.Brush("DangerBrush", "#F87171");
    private static IBrush WarnColor => ThemeStore.Brush("WarningBrush", "#FBBF24");
    private static IBrush RowBg => ThemeStore.Brush("Ink850Brush", "#0E1620");
    private static IBrush RowLine => ThemeStore.Brush("Ink700Brush", "#1D2937");
    private static IBrush SelectedBg => ThemeStore.Brush("Ink800Brush", "#16202C");
    private static IBrush InstalledBg => ThemeStore.Brush("AccentSoftBrush", "#10261C");
    private static IBrush InstalledLine => ThemeStore.Brush("AccentSoftBorderBrush", "#1E4A32");

    /// <summary>没装实例时也给几个常见的版本可选。</summary>
    private static readonly string[] CommonMcVersions =
    {
        "1.21.4", "1.21.1", "1.21", "1.20.6", "1.20.4", "1.20.1", "1.19.4", "1.19.2", "1.18.2", "1.16.5", "1.12.2", "1.8.9",
    };

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly Action? _onChanged;

    private readonly Dictionary<string, Bitmap?> _icons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Bitmap?>> _iconLoads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _hitRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _installedMemo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VersionRowUi> _versionRows = new(StringComparer.Ordinal);
    private readonly List<ContentVersion> _versions = new();

    private SettingsStore? _store;
    private Downloader? _downloader;
    private TaskCenter? _tasks;
    private ModrinthClient? _modrinth;
    private CurseForgeClient? _curse;
    private ContentInstaller? _installer;
    private ModpackImporter? _importer;

    private string _curseKey = string.Empty;
    private ContentKind _kind = ContentKind.Mod;
    private ContentHit? _selectedHit;
    private ContentSearchResult? _result;
    private InstalledIndex _installed = InstalledIndex.Empty;
    private List<InstanceInfo> _instances = new();

    private bool _ready;
    private bool _activated;
    private bool _searching;
    private bool _narrow;
    private int _optionDepth;

    private int _detailSeq;
    private int _searchSeq;
    private int? _pendingOffset;
    private string? _installingVersionId;

    /// <summary>版本表格里一行对应的按钮与行内进度文字，用来更新安装进度。</summary>
    private sealed class VersionRowUi
    {
        public required Button Button { get; init; }
        public required TextBlock Status { get; init; }
    }

    /// <summary>XAML 设计器用，不连数据。</summary>
    public ResourcePage()
    {
        _paths = null!;
        _log = _ => { };
        InitializeComponent();
    }

    public ResourcePage(CmcPaths paths, Action<string> log, Action? onChanged)
    {
        _paths = paths;
        _log = log ?? (_ => { });
        _onChanged = onChanged;
        InitializeComponent();
        EnableDropTarget();

        SearchBox.KeyDown += OnSearchKeyDown;
        // 切筛选立刻重搜（下拉重建时用 _loadingOptions 挡掉程序化选中）
        VersionBox.SelectionChanged += (_, _) => OnFilterChanged();
        LoaderBox.SelectionChanged += (_, _) => OnFilterChanged();
        SortBox.SelectionChanged += (_, _) => OnFilterChanged();
        SourceBox.SelectionChanged += (_, _) => OnFilterChanged();
        TargetBox.SelectionChanged += (_, _) => OnTargetChanged();
        SizeChanged += (_, args) => ApplyLayout(args.NewSize.Width);
        ApplyLayout(double.NaN);
    }

    private void OnFilterChanged()
    {
        if (!_ready || _optionDepth > 0) return;
        _ = SearchAsync(0);
    }

    private void OnTargetChanged()
    {
        if (!_ready || _optionDepth > 0) return;
        ReloadInstalledIndex();
        if (_result is not null && !_searching) RenderHits(_result);
        UpdateQuickInstallButton();
    }

    // ===================== 生命周期 =====================

    public void OnActivated()
    {
        EnsureReady();

        var key = ReadCurseKey();
        if (!string.Equals(key, _curseKey, StringComparison.Ordinal))
        {
            _curseKey = key;
            _curse = new CurseForgeClient(key);
            _installer = new ContentInstaller(_paths, _store, _downloader!, _log);
            _importer = new ModpackImporter(_paths, _store, _downloader!, _curse, _log);
            BuildFixedOptions();
        }

        ReloadInstances();

        if (!_activated)
        {
            _activated = true;
            _ = SearchAsync(0);
        }
    }

    /// <summary>版本设置页的「下载新 Mod/资源包/光影/数据包」入口：预填版本 + 加载器。</summary>
    public void Prefill(string mcVersion, string loader = "", string kind = "mod")
    {
        EnsureReady();
        if (!string.IsNullOrWhiteSpace(kind)) SetKind(ContentKindSpec.Parse(kind));
        if (!string.IsNullOrWhiteSpace(mcVersion)) SelectVersionTag(mcVersion);
        if (!string.IsNullOrWhiteSpace(loader)) SelectTag(LoaderBox, loader);
        _activated = true;
        _ = SearchAsync(0);
    }

    private void EnsureReady()
    {
        if (_ready) return;

        _store = SettingsStore.Open(_paths);
        var downloadSettings = DownloadSettings.From(_store);
        _downloader = new Downloader(downloadSettings, _log);
        _tasks = new TaskCenter(Math.Max(1, downloadSettings.Concurrency), _log);
        _tasks.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshTasks);
        _modrinth = new ModrinthClient();
        _curseKey = ReadCurseKey();
        _curse = new CurseForgeClient(_curseKey);
        _installer = new ContentInstaller(_paths, _store, _downloader, _log);
        _importer = new ModpackImporter(_paths, _store, _downloader, _curse, _log);

        BuildKindBar();
        BuildFixedOptions();
        ReloadInstances();
        RefreshTasks();

        _ready = true;
    }

    /// <summary>
    /// CurseForge 的 API Key：设置页写的是 <c>curseForgeKey</c>；旧版/手写配置里可能是
    /// <c>cfApiKey</c>，两个都认，前者优先。
    /// </summary>
    private string ReadCurseKey()
    {
        if (_store is null) return string.Empty;
        var key = _store.Text("curseForgeKey").Trim();
        return key.Length > 0 ? key : _store.Text("cfApiKey").Trim();
    }

    // ===================== 静态选项 =====================

    private void BuildKindBar()
    {
        KindBar.Children.Clear();
        foreach (var spec in ContentKindSpec.All)
        {
            var button = new Button { Content = spec.Label, Tag = spec.Kind };
            button.Classes.Add("tab");
            var kind = spec.Kind;
            button.Click += (_, _) =>
            {
                if (_kind == kind) return;
                SetKind(kind);
                _ = SearchAsync(0);
            };
            KindBar.Children.Add(button);
        }

        MarkKindButtons();
    }

    private void SetKind(ContentKind kind)
    {
        _kind = kind;
        MarkKindButtons();
        RebuildLoaderBox(SelectedTag(LoaderBox));
        DetailStatus.Text = string.Empty;
    }

    /// <summary>加载器下拉随分类变化：光影是 iris/optifine；资源包/数据包没有加载器概念，整条下拉隐藏。</summary>
    private void RebuildLoaderBox(string? keep)
    {
        var options = ContentCatalog.LoadersFor(_kind);
        var current = keep ?? string.Empty;
        var valid = options.Any(item => string.Equals(item.Id, current, StringComparison.OrdinalIgnoreCase));

        _optionDepth += 1;
        try
        {
            LoaderBox.Items.Clear();
            foreach (var (id, label) in options)
            {
                LoaderBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
            }

            var index = 0;
            if (valid && current.Length > 0)
            {
                for (var i = 0; i < options.Count; i += 1)
                {
                    if (string.Equals(options[i].Id, current, StringComparison.OrdinalIgnoreCase)) index = i;
                }
            }

            LoaderBox.SelectedIndex = index;
            LoaderBox.IsEnabled = options.Count > 1;
            // 资源包 / 数据包只有「全部加载器」一项：整条藏起来，别让用户以为筛选没生效
            LoaderBox.IsVisible = options.Count > 1;
        }
        finally
        {
            _optionDepth = Math.Max(0, _optionDepth - 1);
        }
    }

    private void MarkKindButtons()
    {
        foreach (var child in KindBar.Children)
        {
            if (child is not Button button) continue;
            var active = button.Tag is ContentKind kind && kind == _kind;
            button.Classes.Set("active", active);
        }
    }

    private void BuildFixedOptions()
    {
        _optionDepth += 1;
        try
        {
            RebuildLoaderBox(SelectedTag(LoaderBox));

            SortBox.Items.Clear();
            foreach (var (sort, label) in ContentCatalog.Sorts)
            {
                SortBox.Items.Add(new ComboBoxItem { Content = label, Tag = sort.ToString() });
            }

            SortBox.SelectedIndex = 0;

            var source = SelectedTag(SourceBox);
            SourceBox.Items.Clear();
            SourceBox.Items.Add(new ComboBoxItem { Content = "全部来源", Tag = "all" });
            SourceBox.Items.Add(new ComboBoxItem { Content = "Modrinth", Tag = "modrinth" });
            SourceBox.Items.Add(new ComboBoxItem { Content = "CurseForge", Tag = "curseforge" });
            SourceBox.SelectedIndex = source switch { "modrinth" => 1, "curseforge" => 2, _ => 0 };
            UpdateSourceAvailability();
            BuildVersionOptions(SelectedTag(VersionBox));
        }
        finally
        {
            _optionDepth = Math.Max(0, _optionDepth - 1);
        }
    }

    private void UpdateSourceAvailability()
    {
        var available = _curse?.Available ?? false;
        var reason = _curse?.UnavailableReason ?? "需要 API Key（设置 → 社区资源）";

        foreach (var item in SourceBox.Items.OfType<ComboBoxItem>())
        {
            switch (item.Tag as string)
            {
                case "curseforge":
                    // 缺 Key 时也允许选中：选中后才在结果区给出「去设置填 Key」的引导，
                    // 直接禁用下拉项会让用户不知道发生了什么。
                    item.IsEnabled = true;
                    item.Content = available ? "CurseForge" : "CurseForge（需 Key）";
                    ToolTip.SetTip(item, available ? null : reason);
                    break;
                case "all":
                    item.Content = available ? "全部来源" : "Modrinth（无 CF Key）";
                    break;
            }
        }

        ToolTip.SetTip(SourceBox, available ? "来源：Modrinth / CurseForge" : reason);

        if (!available && SelectedTag(SourceBox) == "curseforge")
        {
            ShowCurseKeyNotice();
        }
        else if (NoticeText.Text?.StartsWith("CurseForge 未启用", StringComparison.Ordinal) == true)
        {
            SetNotice(string.Empty, isError: false);
        }
        else
        {
            CurseKeyButton.IsVisible = false;
        }
    }

    private void BuildVersionOptions(string preferred)
    {
        var previous = SelectedTag(VersionBox);
        if (!string.IsNullOrWhiteSpace(preferred)) previous = preferred;

        VersionBox.Items.Clear();
        VersionBox.Items.Add(new ComboBoxItem { Content = "全部版本", Tag = string.Empty });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in _instances.Select(instance => instance.McVersion).Where(v => v.Length > 0))
        {
            if (seen.Add(version))
            {
                VersionBox.Items.Add(new ComboBoxItem { Content = version + "（实例）", Tag = version });
            }
        }

        foreach (var version in CommonMcVersions)
        {
            if (seen.Add(version))
            {
                VersionBox.Items.Add(new ComboBoxItem { Content = version, Tag = version });
            }
        }

        SelectTag(VersionBox, previous);
    }

    private void SelectVersionTag(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        if (!VersionBox.Items.OfType<ComboBoxItem>().Any(item => string.Equals(item.Tag as string, version, StringComparison.OrdinalIgnoreCase)))
        {
            VersionBox.Items.Add(new ComboBoxItem { Content = version, Tag = version });
        }

        SelectTag(VersionBox, version);
    }

    private void ReloadInstances()
    {
        try
        {
            _instances = VersionScanner.Scan(_paths).ToList();
        }
        catch (Exception error)
        {
            _instances = new List<InstanceInfo>();
            _log("资源中心：读取实例列表失败——" + error.Message);
        }

        var previous = SelectedTag(TargetBox);
        _optionDepth += 1;
        try
        {
            TargetBox.Items.Clear();
            TargetBox.Items.Add(new ComboBoxItem { Content = "（未选择实例）", Tag = string.Empty });
            foreach (var instance in _instances)
            {
                var suffix = instance.McVersion.Length > 0
                    ? "（" + instance.McVersion + (string.IsNullOrWhiteSpace(instance.Loader) ? string.Empty : " · " + instance.Loader) + "）"
                    : string.Empty;
                TargetBox.Items.Add(new ComboBoxItem { Content = instance.Name + suffix, Tag = instance.Id });
            }

            if (previous.Length > 0) SelectTag(TargetBox, previous);
            else TargetBox.SelectedIndex = _instances.Count > 0 ? 1 : 0;
        }
        finally
        {
            _optionDepth = Math.Max(0, _optionDepth - 1);
        }

        ReloadInstalledIndex();
        BuildVersionOptions(SelectedTag(VersionBox));
    }

    // ===================== 搜索 =====================

    private ContentQuery CurrentQuery(int offset) => new()
    {
        Text = SearchBox.Text?.Trim() ?? string.Empty,
        Kind = _kind,
        McVersion = SelectedTag(VersionBox),
        Loader = SelectedTag(LoaderBox),
        Sort = ParseSort(SelectedTag(SortBox)),
        Offset = Math.Max(0, offset),
        Limit = 20,
    };

    private static ContentSort ParseSort(string tag) =>
        Enum.TryParse<ContentSort>(tag, ignoreCase: true, out var sort) ? sort : ContentSort.Relevance;

    private async Task SearchAsync(int offset)
    {
        if (!_ready) return;

        // 正在搜索时再切筛选：记下最后一次请求，等本轮结束立刻重跑
        if (_searching)
        {
            _pendingOffset = offset;
            return;
        }

        _searching = true;
        var sequence = ++_searchSeq;
        SearchButton.IsEnabled = false;
        SearchButton.Content = "搜索中…";
        PrevButton.IsEnabled = false;
        NextButton.IsEnabled = false;
        PageText.Text = "搜索中…";
        if (NoticeText.Text?.StartsWith("搜索失败", StringComparison.Ordinal) == true) SetNotice(string.Empty, isError: false);

        // 翻页 / 换筛选先清空旧结果，避免旧页条目和新请求串在一起
        HitList.Children.Clear();
        _hitRows.Clear();
        _selectedHit = null;
        HitList.Children.Add(new TextBlock
        {
            Text = "搜索中…",
            Foreground = DimColor,
            FontSize = 12,
            Margin = new Thickness(8),
        });

        // 兜底超时：Modrinth 偶发长时间无响应时，界面不能永远停在「搜索中…」
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        try
        {
            var query = CurrentQuery(offset);
            var selected = SelectedTag(SourceBox);

            var sources = new List<IContentSource>();
            if (selected is "all" or "" or "modrinth") sources.Add(_modrinth!);
            if (selected is "all" or "curseforge" && _curse is { Available: true }) sources.Add(_curse);
            if (sources.Count == 0)
            {
                // 明确选了 CurseForge 但没有 Key：给提示 + 去设置按钮，不偷偷退回 Modrinth
                ShowCurseKeyNotice();
                PageText.Text = "没有结果";
                HitList.Children.Clear();
                HitList.Children.Add(new TextBlock
                {
                    Text = "先填 CurseForge API Key 才能搜索 CurseForge。",
                    Foreground = DimColor,
                    FontSize = 12,
                    Margin = new Thickness(8),
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            var parts = await Task.WhenAll(sources.Select(source => TrySearchAsync(source, query, timeout.Token)));
            if (sequence != _searchSeq) return;

            var notices = new List<string>();
            foreach (var part in parts)
            {
                if (!string.IsNullOrWhiteSpace(part.Error)) notices.Add(part.Error!);
            }

            if (!string.IsNullOrWhiteSpace(_curse!.UnavailableReason) && selected is "all" or "")
            {
                notices.Add("CurseForge 未参与：" + _curse.UnavailableReason);
            }

            var result = parts.Length == 1 && parts[0].Error is null && parts[0].Result is not null
                ? parts[0].Result!
                : Merge(parts, query);

            if (!string.IsNullOrWhiteSpace(result.Notice)) notices.Add(result.Notice!);

            ShowResult(new ContentSearchResult
            {
                Hits = result.Hits,
                Total = result.Total,
                Offset = result.Offset,
                Limit = result.Limit,
                Notice = notices.Count == 0 ? null : string.Join("；", notices.Distinct()),
            });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (sequence != _searchSeq) return;
            var reason = ContentText.ErrorReason(error);
            SetNotice("搜索失败：" + reason + "（点「搜索」重试）", isError: true);
            PageText.Text = "搜索失败";
            HitList.Children.Clear();
            HitList.Children.Add(new TextBlock
            {
                Text = "搜索失败：" + reason,
                Foreground = FailColor,
                FontSize = 12,
                Margin = new Thickness(8),
                TextWrapping = TextWrapping.Wrap,
            });
            _log("资源中心：搜索失败——" + error.Message);
        }
        finally
        {
            // _searching 是互斥闸门，能走到 finally 的调用一定是持有者：无条件恢复，
            // 否则任何一次异常/超时都可能让按钮永久停在「搜索中…」
            _searching = false;
            SearchButton.IsEnabled = true;
            SearchButton.Content = "搜索";

            if (_pendingOffset is { } next)
            {
                _pendingOffset = null;
                _ = SearchAsync(next);
            }
        }
    }

    private static async Task<(ContentSearchResult? Result, string? Error)> TrySearchAsync(
        IContentSource source, ContentQuery query, CancellationToken token)
    {
        try
        {
            var result = await source.SearchAsync(query, token);
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "请求超时（18 秒）");
        }
        catch (Exception error)
        {
            return (null, source.UnavailableReason is { Length: > 0 } reason ? reason : ContentText.ErrorReason(error));
        }
    }

    /// <summary>多来源合并：按来源轮流取一条，保证两边都能露头。</summary>
    private static ContentSearchResult Merge(IReadOnlyList<(ContentSearchResult? Result, string? Error)> parts, ContentQuery query)
    {
        var hits = new List<ContentHit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        var depth = parts.Count == 0 ? 0 : parts.Max(part => part.Result?.Hits.Count ?? 0);

        foreach (var part in parts)
        {
            total += part.Result?.Total ?? 0;
        }

        for (var index = 0; index < depth; index++)
        {
            foreach (var part in parts)
            {
                var source = part.Result;
                if (source is null || index >= source.Hits.Count) continue;
                var hit = source.Hits[index];
                if (!seen.Add(HitKey(hit))) continue;
                hits.Add(hit);
            }
        }

        return new ContentSearchResult { Hits = hits, Total = total, Offset = query.Offset, Limit = query.Limit };
    }

    private void ShowResult(ContentSearchResult result)
    {
        _result = result;
        RenderHits(result);

        var total = result.Total > 0 ? result.Total : result.Hits.Count;
        if (result.Hits.Count == 0)
        {
            PageText.Text = total > 0 ? "共 " + total + " 条" : "没有结果";
        }
        else
        {
            var first = result.Offset + 1;
            var last = result.Offset + result.Hits.Count;
            PageText.Text = $"第 {first}–{last} 条 · 共 {total} 条";
        }

        PrevButton.IsEnabled = result.Offset > 0;
        NextButton.IsEnabled = result.Offset + result.Hits.Count < total;

        UpdateQuickInstallButton();
        if (!string.IsNullOrWhiteSpace(result.Notice)) SetNotice(result.Notice!, isError: false);
    }

    private void RenderHits(ContentSearchResult result)
    {
        ReloadInstalledIndex();

        HitList.Children.Clear();
        _hitRows.Clear();

        if (result.Hits.Count == 0)
        {
            HitList.Children.Add(new TextBlock
            {
                Text = "没有找到结果，试试换个关键词或放宽版本筛选。",
                Foreground = DimColor,
                FontSize = 12,
                Margin = new Thickness(8),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var hit in result.Hits)
        {
            var row = BuildHitRow(hit);
            _hitRows[HitKey(hit)] = row;
            HitList.Children.Add(row);
        }

        MarkSelectedHit();
    }

    private Border BuildHitRow(ContentHit hit)
    {
        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("46,*,Auto") };
        var icon = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(6),
            Background = ThemeStore.Brush("Ink850Brush", "#0A1119"),
            BorderBrush = RowLine,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        ShowIcon(icon, hit.IconUrl, hit.Initial);
        grid.Children.Add(icon);

        var body = new StackPanel { Spacing = 2, Margin = new Thickness(8, 0, 8, 0) };
        var title = new TextBlock
        {
            Text = hit.Title,
            Foreground = TextColor,
            FontSize = 13,
        };
        body.Children.Add(title);
        var description = new TextBlock
        {
            Text = Short(hit.Description, 140),
            Foreground = DimColor,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        body.Children.Add(description);
        var meta = new TextBlock
        {
            Text = $"{hit.SourceLabel} · {ContentText.Count(hit.Downloads)} 次下载" + (hit.Author.Length > 0 ? " · " + hit.Author : string.Empty),
            Foreground = DimColor,
            FontSize = 10,
        };
        body.Children.Add(meta);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        var badges = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
        badges.Children.Add(Badge(hit.SourceLabel, DimColor, RowBg, RowLine));

        if (IsInstalled(hit))
        {
            var installedBadge = Badge("已安装", AccentColor, InstalledBg, InstalledLine);
            ToolTip.SetTip(installedBadge, "在选中实例的目标目录里找到了同名文件（或安装台账里有记录）");
            badges.Children.Add(installedBadge);
        }

        Grid.SetColumn(badges, 2);
        grid.Children.Add(badges);

        row.Child = grid;
        row.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(row).Properties.IsLeftButtonPressed) SelectHit(hit);
        };
        return row;
    }

    private void SelectHit(ContentHit hit)
    {
        _selectedHit = hit;
        MarkSelectedHit();

        DetailTitle.Text = hit.Title;
        DetailMeta.Text = $"{hit.SourceLabel} · {ContentText.Count(hit.Downloads)} 次下载" + (hit.Author.Length > 0 ? " · " + hit.Author : string.Empty);
        DetailDesc.Text = string.IsNullOrWhiteSpace(hit.Description) ? "正在读取描述…" : ContentText.FromMarkdown(hit.Description);
        DetailStatus.Text = string.Empty;
        ShowIcon(DetailIconHost, hit.IconUrl, hit.Initial);

        _versions.Clear();
        VersionList.Children.Clear();
        _versionRows.Clear();
        VersionList.Children.Add(new TextBlock { Text = "正在读取版本列表…", Foreground = DimColor, FontSize = 11 });
        UpdateQuickInstallButton();

        var sequence = ++_detailSeq;
        _ = LoadDetailAsync(hit, sequence);
    }

    private async Task LoadDetailAsync(ContentHit hit, int sequence)
    {
        try
        {
            var source = SourceFor(hit.Source);
            var query = CurrentQuery(0);

            var project = await source.GetProjectAsync(hit, CancellationToken.None);
            if (sequence != _detailSeq) return;

            DetailTitle.Text = string.IsNullOrWhiteSpace(project.Title) ? hit.Title : project.Title;
            var description = string.IsNullOrWhiteSpace(project.Description) ? hit.Description : project.Description;
            DetailDesc.Text = string.IsNullOrWhiteSpace(description)
                ? "（这个工程没有提供描述）"
                : Short(ContentText.FromMarkdown(description), 4000);
            if (project.Updated.Length > 0) DetailMeta.Text += " · 更新于 " + Short(project.Updated, 10);

            var versions = await source.GetVersionsAsync(hit, query, CancellationToken.None);
            if (sequence != _detailSeq) return;

            _versions.Clear();
            _versions.AddRange(versions);
            RenderVersions();

            if (versions.Count == 0)
            {
                DetailStatus.Text = "没有与当前筛选（版本 / 加载器）匹配的文件，把筛选改成「全部」再试。";
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (sequence != _detailSeq) return;
            DetailDesc.Text = ContentText.FromMarkdown(hit.Description);
            VersionList.Children.Clear();
            DetailStatus.Text = "读取详情失败：" + ContentText.ErrorReason(error);
        }
    }

    private void RenderVersions()
    {
        VersionList.Children.Clear();
        _versionRows.Clear();
        if (_versions.Count == 0) return;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,96,84,72,68") };
        header.Children.Add(Muted("版本号", 10));
        AddCell(header, "游戏版本", 1);
        AddCell(header, "加载器", 2);
        AddCell(header, "发布日期", 3);
        VersionList.Children.Add(header);

        foreach (var version in _versions)
        {
            VersionList.Children.Add(BuildVersionRow(version));
        }

        UpdateQuickInstallButton();
    }

    private Control BuildVersionRow(ContentVersion version)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,96,84,72,68") };
        grid.Children.Add(Label(version.VersionNumber.Length > 0 ? version.VersionNumber : version.Name, TextColor, 11.5));
        AddCell(grid, version.GameVersionText, 1);
        AddCell(grid, version.LoaderText, 2);
        AddCell(grid, version.DateText, 3);

        var button = new Button { Content = _kind == ContentKind.Modpack ? "导入" : "安装", HorizontalAlignment = HorizontalAlignment.Right };
        button.Classes.Add("tiny");
        button.Click += (_, _) => _ = StartVersionAsync(version);
        Grid.SetColumn(button, 4);
        grid.Children.Add(button);

        var status = new TextBlock
        {
            Text = string.Empty,
            Foreground = AccentColor,
            FontSize = 10,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextWrapping = TextWrapping.Wrap,
        };

        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(grid);
        panel.Children.Add(status);

        _versionRows[version.VersionId] = new VersionRowUi { Button = button, Status = status };

        return new Border
        {
            BorderBrush = RowLine,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 6),
            Child = panel,
        };
    }

    private static void AddCell(Grid grid, string text, int column)
    {
        var block = Label(text, DimColor, 10.5);
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    // ===================== 安装 =====================

    private async Task StartVersionAsync(ContentVersion version)
    {
        var hit = _selectedHit;
        if (hit is null) return;

        if (_installingVersionId is not null)
        {
            DetailStatus.Text = "还有一个安装任务在进行，等它完成再试。";
            return;
        }

        if (string.IsNullOrWhiteSpace(version.DownloadUrl))
        {
            DetailStatus.Text = "这个文件没有可用的下载地址（可能只提供外链）。";
            return;
        }

        if (_kind == ContentKind.Modpack || hit.Kind == ContentKind.Modpack)
        {
            await InstallPackAsync(hit, version);
            return;
        }

        var instance = CurrentInstance();
        if (instance is null)
        {
            DetailStatus.Text = _instances.Count == 0
                ? "还没有实例：先到「版本」页新建一个实例。"
                : "先在「安装到」里选一个实例。";
            return;
        }

        ContentInstallResult? installed = null;
        var title = $"安装 {Short(hit.Title, 24)} {Short(version.VersionNumber, 16)}";
        _installingVersionId = version.VersionId;
        var row = _versionRows.TryGetValue(version.VersionId, out var ui) ? ui : null;
        if (row is not null)
        {
            row.Button.IsEnabled = false;
            row.Button.Content = "0%";
            row.Status.IsVisible = true;
            row.Status.Text = "准备下载…";
        }

        DetailStatus.Text = $"正在安装到 {instance.Name}…";
        UpdateQuickInstallButton();

        var task = _tasks!.Enqueue(title, "content", new[] { ("download", "下载并写入实例") }, async (task1, token) =>
        {
            installed = await _installer!.InstallAsync(instance, hit, version, progress =>
            {
                _tasks!.Report(task1, progress);
                Dispatcher.UIThread.Post(() => ShowInstallProgress(version, progress));
            }, token);
        });

        try
        {
            await task.Completion;

            switch (task.Status)
            {
                case TaskStatus.Done when installed is { Skipped: true }:
                    DetailStatus.Text = "已安装过（" + installed.RelativePath + "），跳过。";
                    _log("资源中心：已安装过，跳过——" + installed.RelativePath);
                    SetVersionRowState(version, "已安装", installed: true);
                    break;
                case TaskStatus.Done:
                    DetailStatus.Text = $"已安装到 {instance.Name}：{installed?.RelativePath}";
                    // 日志按「已安装 <项目名> → <实例名>」写，方便用户在日志面板里回溯
                    _log($"已安装 {hit.Title} → {instance.Name}");
                    if (installed is not null && installed.RelativePath.Length > 0)
                    {
                        _log($"资源中心：写入 {instance.Name}/{installed.RelativePath}（重新打开实例页即可看到）");
                    }

                    SetVersionRowState(version, "已完成", installed: true);
                    _installedMemo.Remove(HitKey(hit));
                    ReloadInstalledIndex();
                    if (_result is not null && !_searching) RenderHits(_result);
                    break;
                case TaskStatus.Failed:
                    DetailStatus.Text = "安装失败：" + (task.Error ?? "未知原因");
                    _log($"安装失败：{hit.Title} → {instance.Name}：{task.Error ?? "未知原因"}");
                    SetVersionRowState(version, "失败", installed: false);
                    break;
                case TaskStatus.Canceled:
                    DetailStatus.Text = "安装已取消。";
                    _log($"安装已取消：{hit.Title} → {instance.Name}");
                    SetVersionRowState(version, "已取消", installed: false);
                    break;
            }
        }
        finally
        {
            _installingVersionId = null;
            if (row is not null)
            {
                row.Button.IsEnabled = true;
                row.Button.Content = _kind == ContentKind.Modpack ? "导入" : "安装";
            }

            UpdateQuickInstallButton();
        }
    }

    /// <summary>安装进度：版本行按钮显示百分比，行尾显示文件名，详情卡同步一行。</summary>
    private void ShowInstallProgress(ContentVersion version, InstallProgress progress)
    {
        if (_installingVersionId != version.VersionId) return;

        var percent = progress.BytesTotal > 0
            ? (int)Math.Clamp(progress.BytesDone * 100.0 / progress.BytesTotal, 0, 100)
            : -1;
        var text = percent >= 0 ? percent + "%" : "下载中…";

        if (_versionRows.TryGetValue(version.VersionId, out var ui))
        {
            ui.Button.Content = percent >= 0 ? percent + "%" : "…";
            ui.Status.IsVisible = true;
            ui.Status.Text = string.IsNullOrWhiteSpace(progress.Current) ? text : text + " · " + progress.Current;
        }

        var instance = CurrentInstance();
        DetailStatus.Text = $"正在安装 {Short(_selectedHit?.Title, 28)} → {(instance?.Name ?? "实例")} · {text}";
        // 主按钮本身就是「行内进度」最显眼的一处：安装中直接显示百分比。
        QuickInstallButton.Content = percent >= 0 ? "安装中 " + percent + "%" : "安装中…";
    }

    private void SetVersionRowState(ContentVersion version, string text, bool installed)
    {
        if (!_versionRows.TryGetValue(version.VersionId, out var ui)) return;
        ui.Status.IsVisible = true;
        ui.Status.Text = text;
        ui.Status.Foreground = installed ? AccentColor : DimColor;
    }

    /// <summary>在线整合包：先下到缓存，再走导入对话框（可改实例名）。</summary>
    private async Task InstallPackAsync(ContentHit hit, ContentVersion version)
    {
        var cacheDir = Path.Combine(_paths.DataDir, "cache", "packs");
        Directory.CreateDirectory(cacheDir);

        var fileName = version.FileName.Length > 0
            ? version.FileName
            : ContentText.Slug(hit.Title) + (hit.Source == ContentSource.Modrinth ? ".mrpack" : ".zip");
        var destination = Path.Combine(cacheDir, fileName);
        var item = new DownloadItem(new[] { version.DownloadUrl }, destination, version.Sha1, version.FileSize > 0 ? version.FileSize : null, fileName);

        var task = _tasks!.Enqueue($"下载整合包 {Short(hit.Title, 24)}", "pack", new[] { ("download", "下载整合包文件") }, async (task1, token) =>
        {
            await _downloader!.DownloadAsync(item, (done, size) => _tasks!.Report(task1, new InstallProgress
            {
                Phase = "download",
                BytesDone = done,
                BytesTotal = size,
                Current = fileName,
            }), token);
        });

        await task.Completion;
        if (task.Status != TaskStatus.Done)
        {
            DetailStatus.Text = "整合包下载失败：" + (task.Error ?? "已取消");
            return;
        }

        var dialog = new ModpackImportDialog(destination, ModpackImporter.DefaultInstanceName(destination), IsolationEnabled, _paths.DataDir);
        if (!await ShowDialogAsync(dialog)) return;

        // 记来源：projectId 优先用 slug（Modrinth 页面链接要用它），没有 slug 再退回 id。
        // CurseForge 的整合包不参与 Modrinth 更新检查，所以不传 projectId（导入器会记 type=local）。
        var modrinthProjectId = hit.Source == ContentSource.Modrinth
            ? (string.IsNullOrWhiteSpace(hit.Slug) ? hit.Id : hit.Slug)
            : string.Empty;
        await RunImportAsync(
            dialog.SourcePath,
            dialog.InstanceName,
            projectId: modrinthProjectId,
            versionId: version.VersionId,
            versionNumber: version.VersionNumber);
    }

    private async void OnImportClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            await ImportLocalPackAsync();
        }
        catch (Exception error)
        {
            SetNotice("打开导入窗口失败：" + error.Message, isError: true);
        }
    }

    /// <summary>打开导入对话框并执行导入（下载页快捷卡也走这里）。</summary>
    public async Task ImportLocalPackAsync()
    {
        EnsureReady();

        var dialog = new ModpackImportDialog(string.Empty, string.Empty, IsolationEnabled, _paths.DataDir);
        if (!await ShowDialogAsync(dialog)) return;

        await RunImportAsync(dialog.SourcePath, dialog.InstanceName);
    }

    private bool IsolationEnabled => _store?.Flag("versionIsolation", true) ?? true;

    /// <summary>上一次本地导入失败的原因（DownloadPage 拖放时用它显示失败原因）。</summary>
    public string LastImportError { get; private set; } = string.Empty;

    /// <summary>
    /// 拖放整合包入口：复用资源中心已有的下载器 / 任务中心 / 导入器，
    /// 返回导入结果；失败返回 null，原因同时写进 <see cref="LastImportError"/> 和通知行。
    /// </summary>
    public async Task<ModpackImportResult?> ImportDroppedPackAsync(string sourcePath, string instanceName)
    {
        EnsureReady();
        LastImportError = string.Empty;
        return await RunImportAsync(sourcePath, instanceName);
    }

    // ===================== 拖入文件安装 =====================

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
            SetNotice("拖放处理失败：" + error.Message, isError: true);
            _log("拖放：处理失败 " + error.Message);
        }
    }

    private void SetDropOverlay(bool visible) => DropOverlay.IsVisible = visible;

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
            SetNotice("没有读到本地文件路径（网页里的内容或远程文件拖不进来）。", isError: true);
            _log("拖放：没有拿到本地文件路径");
            return;
        }

        var probes = DropProbe.TryProbeAll(paths);
        var supported = probes.Where(item => item.Kind != DropKind.Unsupported).ToList();
        if (supported.Count == 0)
        {
            var reason = probes.Count > 0 ? probes[0].Message : "未知原因。";
            SetNotice("不支持这个文件：" + reason, isError: true);
            _log($"拖放：不支持 {probes.FirstOrDefault()?.FileName ?? paths[0]}（{reason}）");
            return;
        }

        if (supported[0].IsPack)
        {
            var dialog = DropImportWindow.ForModpack(supported[0], _paths, IsolationEnabled);
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is null) return;
            if (!await dialog.ShowAsync(owner) || !dialog.Confirmed) return;

            var result = await ImportDroppedPackAsync(supported[0].Path, dialog.InstanceName);
            if (result is null)
            {
                SetNotice("导入失败：" + (LastImportError.Length > 0 ? LastImportError : "已取消"), isError: true);
                return;
            }

            var ignored = supported.Count > 1 ? "（一次只处理一个整合包，其余已忽略）" : string.Empty;
            SetNotice($"导入完成：实例「{result.VersionId}」· {result.Summary}{ignored}", isError: false);
            _log($"拖放：整合包「{supported[0].FileName}」→ 实例「{result.VersionId}」，{result.ModCount} 个 Mod、{result.OverrideFiles} 个覆盖文件。");
            return;
        }

        await InstallDroppedModsAsync(supported);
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
            SetNotice("目标实例不存在（可能刚被删除）。", isError: true);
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
            SetNotice("复制失败：" + string.Join("；", failed), isError: true);
            _log($"拖放：{probes.Count} 个文件复制到「{instance.Id}」全部失败");
            return;
        }

        var name = instance.Name.Length > 0 ? instance.Name : instance.Id;
        var message = $"已放入实例「{name}」的 mods/：{copied.Count} 个文件";
        if (failed.Count > 0) message += "（失败 " + failed.Count + " 个：" + string.Join("；", failed) + "）";
        SetNotice(message, isError: failed.Count > 0);
        _log($"拖放：{string.Join("、", copied.Select(Path.GetFileName))} → 实例「{instance.Id}」/mods");
    }

    private async Task<bool> ShowDialogAsync(Window dialog)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return false;
        return await dialog.ShowDialog<bool>(owner);
    }

    /// <summary>
    /// 执行导入。<paramref name="projectId"/> 非空 = 从 Modrinth 在线安装，导入器会把
    /// <c>source.type</c> 记成 <c>modpack</c>（参与整合包更新检查）；本地导入则记 <c>local</c>。
    /// </summary>
    private async Task<ModpackImportResult?> RunImportAsync(
        string sourcePath,
        string instanceName,
        string projectId = "",
        string versionId = "",
        string versionNumber = "")
    {
        sourcePath = (sourcePath ?? string.Empty).Trim().Trim('"');
        if (sourcePath.Length == 0)
        {
            SetNotice("先填写整合包路径（.mrpack / .zip / 懒人包文件夹）。", isError: true);
            LastImportError = "没有整合包路径。";
            return null;
        }

        var format = ModpackFormat.Unknown;
        try
        {
            format = ModpackImporter.Detect(sourcePath);
        }
        catch (Exception error)
        {
            SetNotice("读取整合包信息失败：" + error.Message, isError: true);
            LastImportError = "读取整合包信息失败：" + error.Message;
            return null;
        }

        if (format == ModpackFormat.Unknown)
        {
            SetNotice("无法识别这个整合包：支持 .mrpack、CurseForge 导出的 .zip、直接打包 .minecraft 的 .zip，以及懒人包文件夹。", isError: true);
            LastImportError = "无法识别这个整合包。";
            return null;
        }

        ModpackImportResult? result = null;
        var task = _tasks!.Enqueue($"导入整合包 {Short(Path.GetFileName(sourcePath.TrimEnd('\\', '/')), 32)}", "pack",
            ModpackImporter.StepLabels(format), async (task1, token) =>
            {
                result = await _importer!.ImportAsync(
                    new ModpackImportRequest
                    {
                        SourcePath = sourcePath,
                        InstanceName = instanceName,
                        SourceProjectId = projectId,
                        SourceVersionId = versionId,
                        SourceVersionNumber = versionNumber
                    },
                    progress => _tasks!.Report(task1, progress),
                    token);
            });

        await task.Completion;

        if (task.Status != TaskStatus.Done)
        {
            SetNotice("整合包导入失败：" + (task.Error ?? "已取消"), isError: true);
            LastImportError = task.Error ?? "已取消";
            return null;
        }

        var warnings = result is null || result.Warnings.Count == 0 ? string.Empty : "（" + string.Join("；", result.Warnings) + "）";
        SetNotice($"整合包导入完成：{result!.VersionId} · {result.Summary}{warnings}", isError: false);
        _log($"资源中心：整合包「{result.VersionId}」导入完成，{result.ModCount} 个 Mod、{result.OverrideFiles} 个覆盖文件。");
        LastImportError = string.Empty;

        ReloadInstances();
        _onChanged?.Invoke();
        return result;
    }

    // ===================== 任务列表 =====================

    private void RefreshTasks()
    {
        if (_tasks is null || TaskList is null) return;

        var tasks = _tasks.Snapshot();
        TaskCard.IsVisible = tasks.Count > 0;
        TaskList.Children.Clear();
        foreach (var task in tasks)
        {
            TaskList.Children.Add(BuildTaskRow(task));
        }
    }

    private Control BuildTaskRow(LauncherTask task)
    {
        var panel = new StackPanel { Spacing = 2 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Text = task.Title,
            Foreground = TextColor,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var status = new TextBlock
        {
            Text = task.StatusLabel,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = task.Status switch
            {
                TaskStatus.Done => AccentColor,
                TaskStatus.Failed => FailColor,
                _ => DimColor,
            },
        };
        Grid.SetColumn(status, 1);
        head.Children.Add(status);
        panel.Children.Add(head);

        if (task.Status is TaskStatus.Running or TaskStatus.Waiting)
        {
            panel.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = 1,
                Value = task.Fraction,
                Height = 4,
                Margin = new Thickness(0, 2),
            });
        }

        var line = string.Join(" · ", new[] { task.Stage, task.Detail, task.ByteText, task.SpeedText, task.EtaText }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        if (line.Length > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = line,
                Foreground = DimColor,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        if (!string.IsNullOrWhiteSpace(task.Error) && task.Status != TaskStatus.Canceled)
        {
            panel.Children.Add(new TextBlock
            {
                Text = task.Error,
                Foreground = FailColor,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (task.CanCancel)
        {
            var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Left };
            cancel.Classes.Add("tiny");
            var id = task.Id;
            cancel.Click += (_, _) => _tasks?.Cancel(id);
            panel.Children.Add(cancel);
        }

        return new Border
        {
            Background = RowBg,
            BorderBrush = RowLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = panel,
        };
    }

    // ===================== 交互 =====================

    private void OnSearchClicked(object? sender, RoutedEventArgs e) => _ = SearchAsync(0);

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SearchAsync(0);
        }
    }

    private void OnPrevClicked(object? sender, RoutedEventArgs e) => _ = SearchAsync(Math.Max(0, (_result?.Offset ?? 0) - 20));

    private void OnNextClicked(object? sender, RoutedEventArgs e) => _ = SearchAsync((_result?.Offset ?? 0) + 20);

    /// <summary>窗口变窄时把两栏堆成上下两段。</summary>
    private void ApplyLayout(double width)
    {
        if (double.IsNaN(width) || width <= 0) width = Bounds.Width > 0 ? Bounds.Width : 1100;
        var narrow = width < 980;
        if (narrow == _narrow && BodyGrid.RowDefinitions.Count == (narrow ? 2 : 1)) return;

        _narrow = narrow;
        if (narrow)
        {
            BodyGrid.ColumnDefinitions = new ColumnDefinitions("*");
            BodyGrid.RowDefinitions = new RowDefinitions("*,*");
            Grid.SetColumn(ListCard, 0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(DetailCard, 0);
            Grid.SetRow(DetailCard, 1);
            DetailCard.Margin = new Thickness(0, 12, 0, 0);
        }
        else
        {
            BodyGrid.ColumnDefinitions = new ColumnDefinitions("*,380");
            BodyGrid.RowDefinitions = new RowDefinitions("*");
            Grid.SetColumn(ListCard, 0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(DetailCard, 1);
            Grid.SetRow(DetailCard, 0);
            DetailCard.Margin = new Thickness(12, 0, 0, 0);
        }
    }

    // ===================== 小工具 =====================

    /// <summary>重新扫描选中实例的目标目录（mods/ 等），并清掉「已安装」判定缓存。</summary>
    private void ReloadInstalledIndex()
    {
        _installed = InstalledIndex.Load(_paths, CurrentInstance(), _kind);
        _installedMemo.Clear();
    }

    private bool IsInstalled(ContentHit hit)
    {
        var key = HitKey(hit);
        if (_installedMemo.TryGetValue(key, out var cached)) return cached;

        bool matched;
        try
        {
            matched = _installed.Matches(hit);
        }
        catch (Exception)
        {
            matched = false;
        }

        _installedMemo[key] = matched;
        return matched;
    }

    private void UpdateQuickInstallButton()
    {
        var hasInstance = CurrentInstance() is not null;
        var hasVersion = _versions.Any(version => !string.IsNullOrWhiteSpace(version.DownloadUrl));
        QuickInstallButton.IsEnabled = hasInstance && hasVersion && _installingVersionId is null;

        if (_selectedHit is null)
        {
            QuickInstallButton.Content = "安装最新";
            return;
        }

        QuickInstallButton.Content = IsInstalled(_selectedHit) ? "重新安装" : "安装最新";
    }

    private void OnQuickInstallClicked(object? sender, RoutedEventArgs e)
    {
        var version = _versions.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.DownloadUrl)) ?? _versions.FirstOrDefault();
        if (version is null)
        {
            DetailStatus.Text = "这个项目没有可安装的版本。";
            return;
        }

        _ = StartVersionAsync(version);
    }

    /// <summary>CurseForge 缺 Key 的引导：优先按内容找主窗口左导航「设置」按钮并触发它的 Click。</summary>
    private async void OnCurseKeyClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            var nav = window.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(button => string.Equals(button.Content as string, "设置", StringComparison.Ordinal));
            if (nav is not null)
            {
                nav.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                _log("资源中心：已跳到「设置」页——在「社区资源」里填写 CurseForge API Key。");
                return;
            }
        }

        // 兜底：把路径提示复制到剪贴板，再在页面上说明一次
        const string hint = "CMC 启动器 → 设置 → 社区资源 → CurseForge API Key";
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(hint);
                SetNotice("已复制设置路径到剪贴板：" + hint, isError: false);
                return;
            }
        }
        catch (Exception)
        {
            // 剪贴板被占用时继续走日志提示
        }

        _log("资源中心：请到「设置 → 社区资源」填写 CurseForge API Key（" + hint + "）。");
        SetNotice("请到「设置 → 社区资源」填写 CurseForge API Key。", isError: true, showCurseKey: true);
    }

    private void ShowCurseKeyNotice()
    {
        var reason = _curse?.UnavailableReason ?? "需要 API Key（设置 → 社区资源）";
        SetNotice("CurseForge 未启用：" + reason, isError: true, showCurseKey: true);
    }

    private static Border Badge(string text, IBrush foreground, IBrush background, IBrush border) => new()
    {
        Background = background,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2),
        HorizontalAlignment = HorizontalAlignment.Right,
        Child = new TextBlock { Text = text, Foreground = foreground, FontSize = 10 },
    };

    private IContentSource SourceFor(ContentSource source) =>
        source == ContentSource.CurseForge && _curse is { Available: true } ? _curse : _modrinth!;

    private InstanceInfo? CurrentInstance()
    {
        var id = SelectedTag(TargetBox);
        return id.Length == 0 ? null : _instances.FirstOrDefault(instance => instance.Id == id);
    }

    private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

    private static void SelectTag(ComboBox box, string tag)
    {
        if (tag.Length == 0)
        {
            box.SelectedIndex = box.Items.Count > 0 ? 0 : -1;
            return;
        }

        for (var index = 0; index < box.Items.Count; index++)
        {
            if (box.Items[index] is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = index;
                return;
            }
        }

        box.SelectedIndex = box.Items.Count > 0 ? 0 : -1;
    }

    private static string HitKey(ContentHit hit) => (hit.Source == ContentSource.Modrinth ? "m" : "c") + ":" + hit.Id;

    private void MarkSelectedHit()
    {
        if (_selectedHit is null) return;
        var key = HitKey(_selectedHit);
        foreach (var pair in _hitRows)
        {
            pair.Value.Background = pair.Key == key ? SelectedBg : Brushes.Transparent;
        }
    }

    private void SetNotice(string text, bool isError, bool showCurseKey = false)
    {
        NoticeText.Text = text;
        NoticeText.Foreground = isError ? FailColor : DimColor;
        NoticeText.IsVisible = text.Length > 0;
        CurseKeyButton.IsVisible = showCurseKey && text.Length > 0;
    }

    private static string Short(string? text, int max)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    private static TextBlock Label(string text, IBrush brush, double size) => new()
    {
        Text = text,
        Foreground = brush,
        FontSize = size,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock Muted(string text, double size) => new()
    {
        Text = text,
        Foreground = DimColor,
        FontSize = size,
    };

    private static readonly System.Net.Http.HttpClient IconHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>图标：先显示首字母占位，网络图异步补上（失败就保持占位，同一 URL 只下载一次）。</summary>
    private void ShowIcon(Border host, string url, string initial)
    {
        host.Tag = url;
        host.Child = new TextBlock
        {
            Text = initial,
            Foreground = DimColor,
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (string.IsNullOrWhiteSpace(url)) return;

        if (_icons.TryGetValue(url, out var cached))
        {
            if (cached is not null) host.Child = CreateImage(cached);
            return;
        }

        if (!_iconLoads.TryGetValue(url, out var pending))
        {
            pending = Task.Run(() => DownloadIconAsync(url));
            _iconLoads[url] = pending;

            // 整个应用只写一次缓存；下载失败的 null 也记住，避免每次滚动/翻页重试
            _ = pending.ContinueWith(task =>
            {
                var bitmap = task.IsCompletedSuccessfully ? task.Result : null;
                Dispatcher.UIThread.Post(() =>
                {
                    _icons[url] = bitmap;
                    _iconLoads.Remove(url);
                });
            }, TaskScheduler.Default);
        }

        _ = ApplyIconAsync(host, url, pending);
    }

    private static async Task<Bitmap?> DownloadIconAsync(string url)
    {
        try
        {
            var bytes = await IconHttp.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>等待共享的下载任务，回来时确认这个占位块还属于同一个 URL（详情卡会被复用）。</summary>
    private static async Task ApplyIconAsync(Border host, string url, Task<Bitmap?> pending)
    {
        Bitmap? bitmap;
        try
        {
            bitmap = await pending;
        }
        catch (Exception)
        {
            return;
        }

        if (bitmap is null) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (string.Equals(host.Tag as string, url, StringComparison.Ordinal)) host.Child = CreateImage(bitmap);
        });
    }

    private static Image CreateImage(Bitmap bitmap) => new()
    {
        Source = bitmap,
        Stretch = Stretch.UniformToFill,
    };
}
