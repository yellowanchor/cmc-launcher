using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Core.Web;

namespace CmcAvalonia.Views.Controls;

/// <summary>
/// 启动页底部的模块化板块（测试功能）：运行日志 / MC 新闻 / MC 版本推送。
///
/// - 日志模块只是把 <see cref="LogTextBox"/> 暴露出去，渲染仍由 MainWindow 的 LogBus 管线负责；
/// - 新闻与版本模块后台拉取（McFeeds 内部 15 秒超时），失败只在列表里显示「拉取失败：原因（点击重试）」；
/// - 结果由 McFeeds 缓存到 CMC/cache/*.json（30 分钟）；
/// - 选中项变化通过 <see cref="ModuleChanged"/> 交给 MainWindow 写 settings.json 的 homeModule。
/// </summary>
public partial class HomeModuleHost : UserControl
{
    public const string LogsModule = "logs";
    public const string NewsModuleId = "news";
    public const string VersionsModuleId = "versions";

    public const string DefaultModule = LogsModule;
    public const string BetaTip = "测试功能：模块可能在后续版本变动";

    private string _dataDir = "";
    private string _module = LogsModule;
    private string _currentMc = "";
    private bool _logsAvailable = true;
    private bool _newsLoading;
    private bool _versionsLoading;
    private bool _themeHooked;
    private Action<string>? _log;
    private McNewsFeed? _newsFeed;
    private McVersionFeed? _versionFeed;

    /// <summary>用户切换了模块（参数是 logs / news / versions），由宿主持久化。</summary>
    public event EventHandler<string>? ModuleChanged;

    /// <summary>点了「模块」按钮：跳到设置页的「网络与界面」。</summary>
    public event EventHandler? ModulesRequested;

    /// <summary>点了日志区右上角的「清空」。</summary>
    public event EventHandler? ClearLogRequested;

    public HomeModuleHost()
    {
        InitializeComponent();
    }

    public string CurrentModule => _module;

    public string DataDir => _dataDir;

    /// <summary>把 homeModule 合法化成三个模块之一（未知值回退运行日志）。</summary>
    public static string Normalize(string? module) => module switch
    {
        NewsModuleId => NewsModuleId,
        VersionsModuleId => VersionsModuleId,
        _ => LogsModule,
    };

    /// <summary>宿主启动时调用：数据目录 + settings.json 里的 homeModule。</summary>
    public void Configure(string dataDir, string module, Action<string>? log = null)
    {
        _dataDir = dataDir;
        _log = log;

        if (!_themeHooked)
        {
            _themeHooked = true;
            // 主题切换后重建列表文字颜色（行是代码创建的，拿不到 DynamicResource）
            if (ThemeStore.Current is { } theme) theme.Changed += OnThemeChanged;
        }

        SelectModule(Normalize(module), save: false);
    }

    /// <summary>设置页关掉「启动页显示运行日志」时，日志 tab 跟着隐藏。</summary>
    public void SetLogsAvailable(bool available)
    {
        _logsAvailable = available;
        TabLogs.IsVisible = available;
        if (!available && _module == LogsModule) SelectModule(NewsModuleId, save: true);
    }

    /// <summary>在当前实例变化时刷新「当前实例 MC x.x」提示。</summary>
    public void SetCurrentMcVersion(string? mcVersion)
    {
        _currentMc = mcVersion?.Trim() ?? "";
        RenderCurrentMc();
    }

    /// <summary>切到某个模块；<paramref name="save"/> 为 true 时通过 <see cref="ModuleChanged"/> 通知宿主写盘。</summary>
    public void SelectModule(string module, bool save)
    {
        var normalized = Normalize(module);
        if (normalized == LogsModule && !_logsAvailable) normalized = NewsModuleId;
        _module = normalized;

        var logs = _module == LogsModule;
        var news = _module == NewsModuleId;
        var versions = _module == VersionsModuleId;

        LogTextBox.IsVisible = logs;
        ClearLogButton.IsVisible = logs;
        NewsModule.IsVisible = news;
        VersionsModule.IsVisible = versions;

        TabLogs.Classes.Set("active", logs);
        TabNews.Classes.Set("active", news);
        TabVersions.Classes.Set("active", versions);

        if (news) _ = LoadNewsAsync(force: false);
        if (versions) _ = LoadVersionsAsync(force: false);

        if (save) ModuleChanged?.Invoke(this, _module);
    }

    private void OnTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) SelectModule(tag, save: true);
    }

    private void OnModules(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ModulesRequested?.Invoke(this, EventArgs.Empty);

    private void OnClearLog(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ClearLogRequested?.Invoke(this, EventArgs.Empty);

    private void OnRefreshNews(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _ = LoadNewsAsync(force: true);

    private void OnRefreshVersions(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _ = LoadVersionsAsync(force: true);

    // ── 新闻 ────────────────────────────────────────────────────────────────

    private async Task LoadNewsAsync(bool force)
    {
        if (_newsLoading) return;
        if (_dataDir.Length == 0)
        {
            ShowNewsError("还没有确定数据目录");
            return;
        }

        _newsLoading = true;
        try
        {
            ShowNewsStatus(force ? "正在重新拉取 MC 新闻…" : "正在拉取 MC 新闻…");
            var feed = await McFeeds.LoadNewsAsync(_dataDir, force, _log);
            _newsFeed = feed;
            if (feed.Ok) RenderNews(feed);
            else ShowNewsError(feed.Error.Length > 0 ? feed.Error : "没有拿到新闻");
        }
        catch (Exception error)
        {
            _log?.Invoke("MC 新闻模块异常：" + error);
            ShowNewsError(error.Message);
        }
        finally
        {
            _newsLoading = false;
        }
    }

    private void ShowNewsStatus(string text)
    {
        NewsTitle.Text = "MC 新闻";
        NewsList.Children.Clear();
        var status = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Margin = new Thickness(2, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        status.Classes.Add("moduleMeta");
        NewsList.Children.Add(status);
    }

    private void ShowNewsError(string error)
    {
        NewsTitle.Text = "MC 新闻";
        NewsList.Children.Clear();
        var retry = new Button
        {
            Content = $"拉取失败：{Trim(error, 90)}（点击重试）",
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4, 2),
        };
        retry.Classes.Add("ghost");
        retry.Classes.Add("tiny");
        retry.Click += OnRefreshNews;
        NewsList.Children.Add(retry);
    }

    private void RenderNews(McNewsFeed feed)
    {
        NewsTitle.Text = $"MC 新闻 · {feed.Items.Count} 条";
        NewsList.Children.Clear();

        foreach (var item in feed.Items)
        {
            var title = new TextBlock
            {
                Text = item.Title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            title.Classes.Add("moduleTitle");

            var date = new TextBlock
            {
                Text = item.Date,
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            date.Classes.Add("moduleMeta");

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            grid.Children.Add(title);
            Grid.SetColumn(date, 1);
            grid.Children.Add(date);

            var row = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 3),
            };
            row.Classes.Add("ghost");
            if (item.Link.Length > 0)
            {
                row.Click += (_, _) => OpenLink(item.Link);
                ToolTip.SetTip(row, item.Link);
            }
            else
            {
                row.IsEnabled = false;
            }

            NewsList.Children.Add(row);
        }
    }

    // ── 版本 ────────────────────────────────────────────────────────────────

    private async Task LoadVersionsAsync(bool force)
    {
        if (_versionsLoading) return;
        if (_dataDir.Length == 0)
        {
            ShowVersionsError("还没有确定数据目录");
            return;
        }

        _versionsLoading = true;
        try
        {
            ShowVersionsStatus(force ? "正在重新拉取版本清单…" : "正在拉取版本清单…");
            var feed = await McFeeds.LoadVersionsAsync(_dataDir, force, _log);
            _versionFeed = feed;
            if (feed.Ok) RenderVersions(feed);
            else ShowVersionsError(feed.Error.Length > 0 ? feed.Error : "没有拿到版本清单");
        }
        catch (Exception error)
        {
            _log?.Invoke("MC 版本模块异常：" + error);
            ShowVersionsError(error.Message);
        }
        finally
        {
            _versionsLoading = false;
        }
    }

    private void ShowVersionsStatus(string text)
    {
        VersionsTitle.Text = "MC 版本推送";
        VersionList.Children.Clear();
        var status = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Margin = new Thickness(2, 2, 0, 0),
        };
        status.Classes.Add("moduleMeta");
        VersionList.Children.Add(status);
    }

    private void ShowVersionsError(string error)
    {
        VersionsTitle.Text = "MC 版本推送";
        VersionList.Children.Clear();
        var retry = new Button
        {
            Content = $"拉取失败：{Trim(error, 90)}（点击重试）",
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4, 2),
        };
        retry.Classes.Add("ghost");
        retry.Classes.Add("tiny");
        retry.Click += OnRefreshVersions;
        VersionList.Children.Add(retry);
    }

    private void RenderVersions(McVersionFeed feed)
    {
        VersionsTitle.Text = $"最新正式版 {feed.LatestRelease} · 最新快照 {feed.LatestSnapshot}";
        RenderCurrentMc();
        VersionList.Children.Clear();

        foreach (var release in feed.Releases)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var id = new TextBlock
            {
                Text = release.Id,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
            };
            id.Classes.Add("moduleTitle");
            var marker = new TextBlock
            {
                Text = release.Id == feed.LatestRelease ? " ← 最新" : "",
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 0, 0),
            };
            marker.Classes.Add("moduleAccent");
            var date = new TextBlock
            {
                Text = release.Date,
                FontSize = 10.5,
            };
            date.Classes.Add("moduleMeta");

            grid.Children.Add(id);
            Grid.SetColumn(marker, 1);
            grid.Children.Add(marker);
            Grid.SetColumn(date, 2);
            grid.Children.Add(date);

            VersionList.Children.Add(new Border
            {
                Padding = new Thickness(2, 2),
                Child = grid,
            });
        }

        if (feed.Releases.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "版本清单里没有正式版",
                FontSize = 11.5,
            };
            empty.Classes.Add("moduleMeta");
            VersionList.Children.Add(empty);
        }
    }

    private void RenderCurrentMc()
    {
        if (CurrentMcText is null) return; // 设计器/构造顺序保护
        CurrentMcText.Text = _currentMc.Length > 0 ? $"当前实例 MC {_currentMc}" : "当前实例：未选择版本";
    }

    // ── 公共 ────────────────────────────────────────────────────────────────

    private void OnThemeChanged()
    {
        if (_newsFeed is { Ok: true } news && _module == NewsModuleId) RenderNews(news);
        if (_versionFeed is { Ok: true } versions && _module == VersionsModuleId) RenderVersions(versions);
    }

    private void OpenLink(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            _log?.Invoke($"打开新闻链接失败：{error.Message}");
        }
    }

    private static string Trim(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}
