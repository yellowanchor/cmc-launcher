using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CmcAvalonia.Core.Ai;
using Avalonia.Threading;
using CmcAvalonia.Core.Auth;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Controls;
using CmcAvalonia.Views.Dialogs;
using CmcAvalonia.Views.Pages;

namespace CmcAvalonia.Views;

public partial class MainWindow : Window
{
    private readonly CmcPaths _paths;
    private CmcSettings _settings;
    private AccountStore _accounts;
    private InstanceInfo? _selected;
    private readonly MinecraftLauncher _launcher;
    private bool _launching;

    /// <summary>主题/背景配置（CMC/theme.json）。App 启动时已经 Load+Apply，这里取同一个实例。</summary>
    private ThemeStore _theme = null!;

    /// <summary>日志区最多保留的字符数（超出后只留最后一段）。</summary>
    private const int MaxLogChars = 200_000;

    private readonly object _logGate = new();
    private readonly List<string> _logPending = new();
    private bool _logFlushScheduled;

    // ---------- 启动状态机（概览卡「启动游戏」状态区，见 OnLaunch / OnCancelLaunch） ----------
    private enum LaunchPhase
    {
        Idle,
        Preparing,
        Running,
        Finished,
        Failed,
    }

    private LaunchPhase _launchPhase = LaunchPhase.Idle;
    private CancellationTokenSource? _launchCts;
    private bool _cancelRequested;
    private DateTime _launchStartedUtc;
    private DispatcherTimer? _launchTicker;
    private DispatcherTimer? _dropNoticeTimer;

    public MainWindow()
    {
        InitializeComponent();
        _paths = CmcPaths.Resolve(Environment.GetCommandLineArgs());
        _theme = ThemeStore.Current ?? ThemeStore.Load(_paths);
        _theme.Apply();
        _settings = CmcSettings.Load(_paths);
        _accounts = AccountStore.Open(_paths, AppendLog);
        // 日志分流初始化（幂等）：之后 AppLog.Write 才会按「启动器 / 游戏 / 下载」三类落盘并写 latest.log。
        AppLog.Init(_paths);
        // 日志的唯一内存数据源：底部日志卡与「日志」页都订阅 LogBus，避免两份日志不同步
        LogBus.Current.LineAdded += OnLogLine;
        LogBus.Current.Cleared += OnLogCleared;
        _launcher = new MinecraftLauncher(_paths, AppendLog);
        _launcher.CrashDetected += OnCrashDetected;
        AppendLog("进程上下文：" + ProcessContext.Describe());
        RefreshAccountDisplay();
        LoadVersions();

        // 启动页底部模块板块（测试功能）：数据目录 + settings.json 里的 homeModule
        HomeModules.Configure(_paths.DataDir, SettingsStore.Open(_paths).Text("homeModule", "logs"), AppendLog);
        HomeModules.ModuleChanged += OnHomeModuleChanged;
        HomeModules.ModulesRequested += (_, _) => ShowPage("settings");
        HomeModules.ClearLogRequested += (_, _) => LogBus.Current.Clear();

        // 拖入安装：启动页整块 HomeRoot 都能接（整合包导入 / 模组按实例选）
        DropImportHelper.Attach(HomeRoot, HomeDropOverlay, () => new DropImportContext
        {
            Paths = _paths,
            Log = AppendLog,
            CurrentInstance = null,
            Changed = LoadVersions,
            Notice = ShowDropNotice,
        });

        // 背景图 / 日志区显隐 / 记住的窗口尺寸：都要在 LoadVersions 之后、首次显示之前应用
        ApplyWindowMode();
        ApplyBackground();
        ApplyLogPanelVisibility();
        _theme.Changed += OnThemeChanged;

        // 记住上次的窗口尺寸：只记「正常」状态下的尺寸，最大化时不动记录
        SizeChanged += OnWindowSizeChanged;
        Closing += OnWindowClosing;

        // 侧栏导航的 hover 变色按「设置 → 动画」的时长走（UiOptions 在 Program.Main 里已加载）
        foreach (var nav in new[] { NavHome, NavVersion, NavAccounts, NavDownload, NavCloud, NavLogs, NavSettings, NavMore })
            UiOptions.AttachHover(nav);

        // 自绘外壳（拖动 / 缩放热区 / 圆角）与概览页账户面板：放在 ApplyWindowMode 之后，
        // 因为缩放热区要看 CanResize、圆角要看 WindowState（构造函数里已经定下来了）
        InitializeChrome();
        TaskFloat.OpenRequested += OnTaskFloatOpenRequested;

        // 用户反馈「启动器窗口总是置顶」：显式清掉 Topmost。
        // 起因是调试脚本用 SetWindowPos(HWND_TOPMOST) 截图后没还原，窗口样式会一直留在 TOPMOST 位；
        // 这里在构造末尾和首次显示后各设一次 false（Avalonia 会下发 SetWindowPos NOTOPMOST）。
        Topmost = false;
        Opened += (_, _) => Topmost = false;

        // 背景层淡入淡出：给两层 Image 挂 Opacity 过渡，之后改 Opacity 就是 420ms 的交叉淡入，
        // 中间始终有一层图在画，不会闪白（见 RotateBackgroundAsync）。
        var backgroundFade = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(420),
                Easing = new CubicEaseInOut(),
            },
        };
        BackgroundImageA.Transitions = backgroundFade;
        BackgroundImageB.Transitions = backgroundFade;

        // 概览指标区：宽窗口 2×2、窄窗口（< 1080）单列 4 行，保证快捷操作卡的三颗按钮不挤
        UpdateOverviewMetricsLayout();
        SizeChanged += (_, _) => UpdateOverviewMetricsLayout();
    }

    /// <summary>
    /// 概览指标区自适应：两列时是 2×2（游戏目录 / Java / 内存 / 快捷操作），
    /// 窗口窄于 <see cref="MetricsTwoColumnMinWidth"/> 时改成单列 4 行 ——
    /// 960 宽（窗口下限）时右栏只有 ~446px，两列会让「打开游戏目录」挤到溢出，单列则绰绰有余。
    /// </summary>
    private const double MetricsTwoColumnMinWidth = 1080;

    private void UpdateOverviewMetricsLayout()
    {
        var width = Bounds.Width > 0 ? Bounds.Width : Width;
        var wide = width >= MetricsTwoColumnMinWidth;

        var cards = new[] { MetricGameDir, MetricJava, MetricMemory, QuickActionsCard };
        for (var i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            var row = wide ? i / 2 : i;
            var column = wide ? i % 2 : 0;
            Grid.SetRow(card, row);
            Grid.SetColumn(card, column);
            card.Margin = wide
                ? new Thickness(column == 0 ? 0 : 6, 0, column == 0 ? 6 : 0, row == 0 ? 6 : 0)
                : new Thickness(0, 0, 0, row == cards.Length - 1 ? 0 : 6);
        }

        MetricsGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,*" : "*");
        MetricsGrid.RowDefinitions = new RowDefinitions(wide ? "Auto,Auto" : "Auto,Auto,Auto,Auto");
    }

    // ---------- 启动器窗口尺寸记忆（旧版 core/windowSize.ts） ----------

    private const double LauncherDefaultWidth = 1180;
    private const double LauncherDefaultHeight = 800;

    private Size _lastNormalSize = new(LauncherDefaultWidth, LauncherDefaultHeight);

    /// <summary>
    /// 读窗口模式。优先读新键 launcherWindowMode；没有就退回旧版同名键 windowMode
    /// （旧版只有 default/fixed/maximized/remember/custom 五种，语义一致）。
    /// 之所以另开新键：settings.windowMode 是**游戏窗口**的模式（版本设置里可改），
    /// 启动器自己的窗口不该跟它抢同一个键。
    /// </summary>
    private static string ReadLauncherWindowMode(SettingsStore store)
    {
        var mode = store.Text("launcherWindowMode");
        if (string.IsNullOrWhiteSpace(mode)) mode = store.Text("windowMode");
        return mode.Trim().ToLowerInvariant();
    }

    private void ApplyWindowMode()
    {
        var store = SettingsStore.Open(_paths);
        var mode = ReadLauncherWindowMode(store);

        switch (mode)
        {
            case "maximized":
                WindowState = WindowState.Maximized;
                break;

            case "fixed":
                // 固定尺寸：不允许拉伸，但仍是 1180×800 的观感
                CanResize = false;
                break;

            case "remember":
            case "custom":
                var width = (double)store.Int("launcherWindowWidth", (int)LauncherDefaultWidth, 640, 20000);
                var height = (double)store.Int("launcherWindowHeight", (int)LauncherDefaultHeight, 480, 20000);

                // 换了小屏幕之后旧尺寸可能超出工作区，夹一下，别让窗口一出来就跑到屏幕外
                var screen = Screens.Primary;
                if (screen is not null)
                {
                    var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
                    var maxW = screen.WorkingArea.Width / scale - 40;
                    var maxH = screen.WorkingArea.Height / scale - 40;
                    width = Math.Clamp(width, 640, Math.Max(640, maxW));
                    height = Math.Clamp(height, 480, Math.Max(480, maxH));
                }

                Width = width;
                Height = height;
                _lastNormalSize = new Size(width, height);

                // 位置记忆：只有左上角还落在某块屏幕上才恢复（换显示器 / 拔副屏后别让窗口飞出去）
                var x = store.Int("launcherWindowX", int.MinValue, int.MinValue, int.MaxValue);
                var y = store.Int("launcherWindowY", int.MinValue, int.MinValue, int.MaxValue);
                if (x != int.MinValue && y != int.MinValue)
                {
                    var remembered = new PixelPoint(x, y);
                    if (IsPositionOnScreen(remembered))
                    {
                        // 有记忆位置时不要再用 CenterScreen，否则窗口先居中再跳，观感会闪
                        WindowStartupLocation = WindowStartupLocation.Manual;
                        Position = remembered;
                        _pendingPosition = remembered;
                    }
                }
                break;

            // default：保持 XAML 里的 1180×800，什么都不做
        }
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (WindowState == WindowState.Normal && e.NewSize.Width >= 640 && e.NewSize.Height >= 480)
            _lastNormalSize = e.NewSize;
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // 必须在下面的 early return 之前：无论窗口尺寸是否记忆，退出都要停掉 OpenList 子进程。
        try
        {
            GatewayService.ShutdownAll();
        }
        catch (Exception error)
        {
            AppendLog("停止内置网盘网关失败：" + error.Message);
        }

        try
        {
            var store = SettingsStore.Open(_paths);
            if (ReadLauncherWindowMode(store) is not ("remember" or "custom")) return;

            // 用 SizeChanged 记住的「正常」尺寸而不是当前 Width/Height：
            // 最大化关闭时 Width 是最大化后的值，写回去下次就只能全屏开了
            var width = (int)Math.Round(_lastNormalSize.Width);
            var height = (int)Math.Round(_lastNormalSize.Height);

            // 位置只在「正常」状态下记：最大化时 Position 是贴边后的坐标，记下来还原就错位了
            var position = Position;
            var rememberPosition = WindowState == WindowState.Normal;

            store.Save(root =>
            {
                root["launcherWindowMode"] = "remember";
                root["launcherWindowWidth"] = width;
                root["launcherWindowHeight"] = height;
                if (rememberPosition)
                {
                    root["launcherWindowX"] = position.X;
                    root["launcherWindowY"] = position.Y;
                }
            });
        }
        catch (Exception error)
        {
            // 关窗时保存失败不能拦住退出
            AppendLog("保存窗口尺寸失败：" + error.Message);
        }
    }

    // ---------- 背景图（CMC/theme.json 的 background.paths） ----------
    //
    // 两张 Image 交叉淡入淡出：
    // · 当前图在 _bgCurrent 那一层（Opacity=1），另一层预载下一张（Opacity=0）；
    // · 轮播 tick 时把下一张塞进另一层，两层各跑 420ms 的 Opacity 过渡（Transitions），
    //   中间始终有一层图在画，所以不会闪白；
    // · 模糊度 / 暗化 / 主题挨个变化只重设 Effect 与遮罩，不动「现在轮到第几张」，也不重启计时器，
    //   所以手动切主题或拖模糊滑杆不会打断轮播节奏（只有换图列表/换间隔才重排）。

    private readonly List<string> _bgShown = new();   // 当前生效的绝对路径（顺序与 theme 一致）
    private string _bgSourceKey = string.Empty;       // 文件名列表签名
    private string _bgRotateKey = string.Empty;       // rotate:interval 签名
    private int _bgIndex;
    private DispatcherTimer? _bgTimer;
    private bool _bgFading;
    private Image? _bgCurrent;                        // 当前完全不透明的那一层

    private void ApplyBackground()
    {
        var resolved = new List<string>();
        foreach (var name in _theme.BackgroundPaths)
        {
            var full = BackgroundImage.Resolve(_paths, name);
            if (full is not null) resolved.Add(full);
        }

        if (resolved.Count == 0)
        {
            StopBackgroundRotation();
            ClearBackgroundVisuals();
            return;
        }

        ApplyBackgroundVisuals();

        var sourceKey = string.Join("|", _theme.BackgroundPaths);
        var listChanged = !string.Equals(sourceKey, _bgSourceKey, StringComparison.Ordinal);

        _bgShown.Clear();
        _bgShown.AddRange(resolved);

        if (listChanged)
        {
            _bgSourceKey = sourceKey;
            _bgIndex = 0;
            ShowBackgroundImmediately(_bgShown[0]);
        }
        else if (_bgIndex >= _bgShown.Count)
        {
            _bgIndex = 0;
        }

        var rotateKey = $"{_theme.BackgroundRotate}:{_theme.BackgroundIntervalSec}";
        var restart = listChanged;
        if (!string.Equals(rotateKey, _bgRotateKey, StringComparison.Ordinal))
        {
            _bgRotateKey = rotateKey;
            restart = true;
        }

        if (restart) RestartBackgroundRotation();
    }

    /// <summary>背景层可见 + 模糊/暗化应用到两层 + 卡片半透明类。</summary>
    private void ApplyBackgroundVisuals()
    {
        BackgroundStage.IsVisible = true;
        BackgroundScrim.IsVisible = true;
        // 暗化遮罩：0–80%，保证亮图/浅色主题下文字仍然可读。
        BackgroundScrim.Opacity = Math.Clamp(_theme.BackgroundDim / 100.0, 0, 0.8);
        ApplyBackgroundEffect(BackgroundImageA);
        ApplyBackgroundEffect(BackgroundImageB);
        // 卡片改成半透明（Styles/AppStyles.axaml 里的 Panel.bg-photo Border.card），
        // 否则不透明的底色会把墙纸整片盖死，只剩窗口四周的一条边。
        if (!BackgroundRoot.Classes.Contains("bg-photo")) BackgroundRoot.Classes.Add("bg-photo");
    }

    /// <summary>模糊：BlurEffect.Radius 单位是 px；0 时直接摘掉效果，避免多余的离屏渲染。</summary>
    private void ApplyBackgroundEffect(Image image)
    {
        var radius = Math.Clamp(_theme.BackgroundBlur, 0, 30);
        image.Effect = radius > 0.01 ? new BlurEffect { Radius = radius } : null;
    }

    private void ClearBackgroundVisuals()
    {
        BackgroundImageA.Opacity = 0;
        BackgroundImageA.Source = null;
        BackgroundImageB.Opacity = 0;
        BackgroundImageB.Source = null;
        BackgroundStage.IsVisible = false;
        BackgroundScrim.IsVisible = false;
        BackgroundScrim.Opacity = 0;
        BackgroundRoot.Classes.Remove("bg-photo");
        _bgCurrent = null;
        _bgShown.Clear();
        _bgSourceKey = string.Empty;
    }

    /// <summary>列表变化时直接换第一张（不做淡入淡出，避免旧图残留一帧）。</summary>
    private void ShowBackgroundImmediately(string full)
    {
        var bitmap = LoadBackgroundBitmap(full);
        if (bitmap is null) return;

        var front = BackgroundImageA;
        var back = BackgroundImageB;

        back.Opacity = 0;
        back.Source = null;
        front.Opacity = 0;
        front.Source = bitmap;
        front.Opacity = 1;
        _bgCurrent = front;

        BackgroundStage.IsVisible = true;
        BackgroundScrim.IsVisible = true;
    }

    private Bitmap? LoadBackgroundBitmap(string full)
    {
        try
        {
            using var stream = File.OpenRead(full);
            return new Bitmap(stream);
        }
        catch (Exception error)
        {
            AppendLog("加载背景图失败：" + error.Message);
            return null;
        }
    }

    private void RestartBackgroundRotation()
    {
        _bgTimer?.Stop();
        if (!_theme.BackgroundRotate || _bgShown.Count < 2) return;

        if (_bgTimer is null)
        {
            _bgTimer = new DispatcherTimer();
            _bgTimer.Tick += OnBackgroundRotateTick;
        }

        _bgTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_theme.BackgroundIntervalSec, 5, 3600));
        _bgTimer.Start();
    }

    private void StopBackgroundRotation()
    {
        _bgTimer?.Stop();
    }

    private void OnBackgroundRotateTick(object? sender, EventArgs e) => _ = RotateBackgroundAsync();

    /// <summary>轮播一步：把下一张放到另一层，两层交叉过渡；同一时刻只跑一个切换。</summary>
    private async Task RotateBackgroundAsync()
    {
        if (_bgFading || _bgShown.Count < 2) return;

        var next = (_bgIndex + 1) % _bgShown.Count;
        var bitmap = LoadBackgroundBitmap(_bgShown[next]);
        if (bitmap is null)
        {
            _bgIndex = next; // 这张坏了（文件被删/解码失败）就跳过，下次换下一张
            return;
        }

        _bgFading = true;
        try
        {
            var outgoing = _bgCurrent ?? BackgroundImageA;
            var incoming = ReferenceEquals(outgoing, BackgroundImageA) ? BackgroundImageB : BackgroundImageA;

            ApplyBackgroundEffect(incoming);
            incoming.Source = bitmap;
            incoming.Opacity = 0;
            // 让 0 先渲染一帧，下一帧再改 1，Transitions 才能从 0 平滑过渡（同一帧里改两次会直接跳到 1）
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            incoming.Opacity = 1;
            outgoing.Opacity = 0;
            _bgCurrent = incoming;
            _bgIndex = next;
            AppendLog($"背景轮播：{Path.GetFileName(_bgShown[next])}（{next + 1}/{_bgShown.Count}）");

            await Task.Delay(460);
        }
        catch (Exception error)
        {
            AppendLog("切换背景图失败：" + error.Message);
        }
        finally
        {
            _bgFading = false;
        }
    }

    /// <summary>取主题画刷（资源键优先，取不到再用兜底十六进制）。</summary>
    private static IBrush ThemeBrush(string key, string fallback)
    {
        if (Application.Current is { } app && app.Resources.TryGetResource(key, null, out var value) && value is IBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse(fallback));
    }

    /// <summary>主题/背景参数变化：重画背景层；XAML 里的颜色由 DynamicResource 自动刷新，
    /// C# 生成的控件（账户行 / 版本行 / 各页面）持有的是切换前捕获的 Brush 实例，必须重建一次。</summary>
    private void OnThemeChanged()
    {
        ApplyBackground();
        RefreshAccountDisplay();
        RefreshVersionsKeepingSelection();
        UpdateInstanceActions();

        if (_pageCache.TryGetValue("settings", out var cached) && cached is SettingsPage settings)
            settings.RefreshThemeSelection();

        // 设置页保留实例（否则切换主题会跳回「启动」分组），其余页面按需重建。
        foreach (var key in _pageCache.Keys.Where(k => k != "settings").ToList())
            _pageCache.Remove(key);

        if (_page is not "home" and not "settings")
        {
            PageHost.Content = GetPage(_page);
            if (PageHost.Content is ILauncherPage launcherPage) launcherPage.OnActivated();
        }
    }

    /// <summary>底部日志区显隐（settings.showLogPanel，缺省显示以保持原有观感）。</summary>
    private void ApplyLogPanelVisibility()
    {
        ApplyLogPanelVisibility(SettingsStore.Open(_paths).Flag("showLogPanel", true));
    }

    private void ApplyLogPanelVisibility(bool visible)
    {
        // 模块化后没有独立日志卡了：设置里的开关只控制「运行日志」模块是否可选
        HomeModules.SetLogsAvailable(visible);
    }

    /// <summary>上一次 LoadVersions 时的实例 id 集合：用来发现「新出现的实例」并自动选中。</summary>
    private HashSet<string> _knownVersionIds = new(StringComparer.OrdinalIgnoreCase);

    private void LoadVersions()
    {
        var list = VersionScanner.Scan(_paths);
        var previousId = _selected?.Id;

        // 安装/导入完成后也要刷新列表：把「新冒出来的实例」找出来自动选中，
        // 否则用户装完整合包还停在旧实例上，看起来像「没刷新」。
        var ids = list.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = ids.Where(id => !_knownVersionIds.Contains(id)).ToList();
        _knownVersionIds = ids;

        VersionList.ItemsSource = list.Select(item => new VersionRow(item)).ToList();
        AppendLog($"发现 {list.Count} 个版本（{_paths.VersionsDir}）");
        NavVersion.IsEnabled = list.Count > 0;

        if (list.Count > 0)
        {
            var selectId = previousId is not null && ids.Contains(previousId)
                ? previousId
                : added.Count == 1 ? added[0] : list[0].Id;

            var index = -1;
            for (var i = 0; i < list.Count; i += 1)
            {
                if (string.Equals(list[i].Id, selectId, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
            }
            VersionList.SelectedIndex = index >= 0 ? index : 0;

            if (added.Count == 1)
            {
                AppendLog($"新实例已加入列表并选中：{added[0]}");
            }
        }
        else
        {
            _selected = null;
            UpdateInstanceActions();
            VersionName.Text = "没有找到版本";
            StatusText.Text = $"请把整合包放进 {_paths.VersionsDir}，或先用原启动器下载一个版本";
        }
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => LoadVersions();

    /// <summary>概览「快捷操作」卡里「版本设置」的可用态（没选中实例时置灰；顶栏已经没有业务按钮）。</summary>
    private void UpdateInstanceActions()
    {
        InstanceSettingsButton.IsEnabled = _selected is not null;
    }

    private void OnVersionSelected(object? sender, SelectionChangedEventArgs e)
    {
        _selected = (VersionList.SelectedItem as VersionRow)?.Instance;
        UpdateInstanceActions();
        if (_selected is null) return;

        VersionName.Text = _selected.Name;
        VersionMeta.Text = string.IsNullOrWhiteSpace(_selected.Summary) ? _selected.Id : $"{_selected.Summary} · {_selected.Id}";
        GameDirText.Text = _selected.GameDir(_paths);
        ToolTip.SetTip(GameDirText, GameDirText.Text);
        var java = _launcher.FindJavaFor(_selected, _settings);
        _currentJavaPath = java;
        JavaText.Text = java ?? "未找到（请在版本设置里指定 java.exe）";
        ToolTip.SetTip(JavaText, JavaText.Text);
        MemoryText.Text = $"{LaunchOptions.Load(_paths, _selected).MemoryMb} MB";
        ToolTip.SetTip(MemoryText, MemoryText.Text);

        RefreshAccountDisplay();

        // 启动过程中切版本：不要覆盖状态区（否则「正在启动…」会被「准备就绪」盖掉）
        if (_launchPhase == LaunchPhase.Idle)
        {
            LaunchButton.IsEnabled = java is not null;
            StatusText.Text = java is null ? "缺少 Java，无法启动" : "准备就绪";
        }

        NavVersion.IsEnabled = true;
        HomeModules.SetCurrentMcVersion(_selected.McVersion);
        if (_page == "instance" && !string.Equals(_selected.Id, _instancePageId, StringComparison.Ordinal))
            ShowPage("instance");
    }

    private async void OnLaunch(object? sender, RoutedEventArgs e)
    {
        if (_selected is null || _launching) return;
        if (_launcher.FindJavaFor(_selected, _settings) is null) return;

        var instance = _selected;
        var settings = _settings;
        var account = _accounts.Current;
        var started = false;

        // 启动中：按钮置灰但保留原文案（旁边多一个「取消启动」），状态区换成 spinner + 提示
        _launching = true;
        _cancelRequested = false;
        _launchPhase = LaunchPhase.Preparing;
        DisposeLaunchCts();
        _launchCts = new CancellationTokenSource();
        _lastCrash = null;
        _lastAnalysis = null;
        CrashBanner.IsVisible = false;
        CrashProgressText.IsVisible = false;

        LaunchButton.IsEnabled = false;
        LaunchButton.Content = "启动中…";
        CancelLaunchButton.IsVisible = true;
        LaunchSpinnerView.IsVisible = _page == "home";
        StatusText.Foreground = ThemeStore.Brush("TextSoftBrush", "#D6DEE8");
        StatusText.Text = "正在启动…（可点取消）";
        SetLaunchDetail("正在准备启动参数、检查登录状态…");
        var preparingClock = Stopwatch.StartNew();

        // 微软账户：令牌快过期时用 refresh_token 静默续期；失效则引导重新登录
        if (account?.Type == AccountTypes.Msa)
        {
            StatusText.Text = "正在检查微软登录状态…";
            try
            {
                var clientId = SettingsStore.Open(_paths).Text("msClientId");
                await MsaAuth.EnsureSessionAsync(account, clientId, AppendLog);
                _accounts.Save();
                RefreshAccountDisplay();
            }
            catch (MsaAuthException error)
            {
                AppendLog("微软登录续期失败：" + error.Message);
                FinishLaunchPrerender("微软登录已失效，请到「账户 → 正版」重新登录", error.Message, openAccounts: true);
                return;
            }
            catch (Exception error)
            {
                AppendLog("微软登录续期失败（继续使用上次保存的令牌）：" + error.Message);
            }

            if (AbortIfCancelled()) return;
        }

        // 皮肤站账户：先校验令牌，失效则引导重新登录；再确保 authlib-injector.jar 存在
        string? injectorJar = null;
        if (account?.Type == AccountTypes.Authlib)
        {
            StatusText.Text = "正在校验皮肤站登录…";
            bool valid;
            try
            {
                valid = await YggdrasilAuth.ValidateAsync(
                    account.ServerUrl, account.AccessToken, account.ClientToken, AppendLog);
            }
            catch (Exception error)
            {
                AppendLog("校验皮肤站令牌失败（按有效处理）：" + error.Message);
                valid = true;
            }
            if (!valid)
            {
                AppendLog("皮肤站登录已失效：请到「账户 → 皮肤站」重新登录");
                FinishLaunchPrerender("皮肤站登录已失效，请重新登录", null, openAccounts: true);
                return;
            }

            StatusText.Text = "正在准备皮肤站鉴权…";
            AppendLog($"皮肤站账户「{account.DisplayName}」：检查 authlib-injector …");
            try
            {
                injectorJar = await AuthlibInjector.EnsureJarAsync(_paths, AppendLog);
                if (injectorJar is null)
                {
                    StatusText.Text = "缺少 authlib-injector，仍可启动但不带皮肤站登录";
                    AppendLog("警告：没有可用的 authlib-injector.jar，启动参数不会注入 -javaagent（游戏内将不是皮肤站登录状态）。");
                }
            }
            catch (Exception error)
            {
                AppendLog("准备 authlib-injector 失败：" + error.Message);
            }

            if (AbortIfCancelled()) return;
        }

        // 最短显示 1.2 秒：库已缓存时「准备」阶段只有几十毫秒，太快看不到动画（用户反馈）。
        await EnsureMinPreparingAsync(preparingClock);
        if (AbortIfCancelled()) return;

        // 启动配置（内存/GC/窗口/可见性/优先级/实例高级设置）一次性解析好
        var options = LaunchOptions.Load(_paths, _selected, ClientSizeForLaunch(), ScreenWorkArea(), account, injectorJar);
        var plan = options.Visibility;

        AppendLog($"=== 启动 {instance.Name} ({instance.Id}) ===");
        AppendLog("本次配置: " +
                  $"内存 {options.MemoryMb} MB（{options.MemorySource}）" +
                  $" · GC {GcModes.Label(options.GcMode)}" +
                  $" · 窗口 {WindowSizing.Describe(options.Window)}" +
                  $" · 可见性 {plan.Description}" +
                  $" · 优先级 {ProcessPriority.Label(options.ProcessPriority)}");
        if (options.MemoryOptimize) AppendLog("内存优化已开启（追加 PCL 风格 JVM 调优参数）");
        if (!string.IsNullOrWhiteSpace(options.PreLaunchCommand)) AppendLog("启动前命令: " + options.PreLaunchCommand);
        if (!string.IsNullOrWhiteSpace(options.AutoJoinServer)) AppendLog("自动进服: " + options.AutoJoinServer);

        try
        {
            // MinecraftLauncher.Launch 是同步阻塞到游戏退出的（没有 CancellationToken），
            // 所以「取消启动」只能作用于 UI：停止等待/隐藏 spinner，不去改启动器核心逻辑。
            var result = await Task.Run(() => _launcher.Launch(
                instance, settings, options,
                () =>
                {
                    started = true;
                    // 启动后动作（隐藏/最小化）延迟 900ms 执行，让用户看到「启动中…」
                    Dispatcher.UIThread.Post(() => _ = ApplyVisibilityAfterStartAsync(plan));
                    // 进程已拉起：spinner 收起，状态区切到运行计时
                    Dispatcher.UIThread.Post(ShowGameRunning);
                }));

            if (result.Crashed) FinishLaunchFailure($"游戏异常退出（退出码 {result.ExitCode}）", result.Verdict);
            else FinishLaunchSuccess(result.Seconds, started);

            AppendLog($"启动结果: {result.Summary}（运行 {result.Seconds:0.0} 秒）");
        }
        catch (Exception error)
        {
            AppendLog("启动失败：" + error.Message);
            FinishLaunchFailure("启动失败", error.Message);
        }
        finally
        {
            _launching = false;

            // 兜底：万一有异常路径没走到上面的收尾，也不能把按钮永远卡在「启动中…」
            if (_launchPhase == LaunchPhase.Preparing) ResetLaunchUi("启动结束");

            if (started) ApplyVisibilityAfterExit(plan);
        }
    }

    // ---------- 启动状态区（概览卡按钮旁的 spinner / 文案 / 取消） ----------

    /// <summary>「取消启动」按钮：只做 UI 侧停止，启动器核心（同步 Launch）不参与取消。</summary>
    private void OnCancelLaunch(object? sender, RoutedEventArgs e)
    {
        if (_launchPhase != LaunchPhase.Preparing) return;

        _cancelRequested = true;
        try
        {
            _launchCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 启动流程刚好收尾完了：忽略
        }

        LaunchSpinnerView.IsVisible = false;
        CancelLaunchButton.IsVisible = false;
        StatusText.Text = "正在启动…（取消已发送）";
        AppendLog("用户点了「取消启动」：UI 侧停止显示启动动画（启动器核心不支持中断已开始的进程）。");
        SetLaunchDetail("已发送取消，若已进入游戏请手动关闭。");
    }

    /// <summary>登录校验阶段被用户取消：复位 UI 并结束本次启动。</summary>
    private bool AbortIfCancelled()
    {
        if (!_cancelRequested) return false;

        AppendLog("启动已取消（尚未进入游戏）：本次启动流程在准备阶段停止。");
        ResetLaunchUi("已取消启动");
        SetLaunchDetail("本次启动已取消，可以再次点「启动游戏」。");
        return true;
    }

    /// <summary>进入游戏（进程已拉起）：spinner 收起，状态区显示运行计时。</summary>
    private void ShowGameRunning()
    {
        if (_launchPhase != LaunchPhase.Preparing) return;

        _launchPhase = LaunchPhase.Running;
        _launchStartedUtc = DateTime.UtcNow;
        // 游戏运行期间动画继续转：它就是「游戏在跑」的指示（用户反馈看不到动画）
        LaunchSpinnerView.IsVisible = _page == "home" && !_cancelRequested;
        CancelLaunchButton.IsVisible = false;
        StatusText.Foreground = ThemeStore.Brush("AccentBrush", "#6EE7A8");
        UpdateRunningStatus();
        StartLaunchTicker();
        SetLaunchDetail("游戏已启动；关闭游戏后这里会显示结果。");
    }

    private void OnLaunchTick(object? sender, EventArgs e) => UpdateRunningStatus();

    private void UpdateRunningStatus()
    {
        if (_launchPhase != LaunchPhase.Running) return;

        var seconds = Math.Max(0, (int)(DateTime.UtcNow - _launchStartedUtc).TotalSeconds);
        StatusText.Text = $"游戏已运行 · 用时 {seconds} 秒";
    }

    private void StartLaunchTicker()
    {
        if (_launchTicker is null)
        {
            _launchTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _launchTicker.Tick += OnLaunchTick;
        }

        _launchTicker.Start();
    }

    private void StopLaunchTicker() => _launchTicker?.Stop();

    /// <summary>成功结束态：绿色「已启动」，第二行给一句人话。</summary>
    private void FinishLaunchSuccess(double seconds, bool everStarted)
    {
        _launchPhase = LaunchPhase.Finished;
        _launching = false;
        StopLaunchTicker();
        DisposeLaunchCts();

        LaunchButton.Content = "启动游戏";
        LaunchButton.IsEnabled = _selected is not null;
        CancelLaunchButton.IsVisible = false;
        LaunchSpinnerView.IsVisible = false;
        StatusText.Foreground = ThemeStore.Brush("TextSoftBrush", "#D6DEE8");
        StatusText.Text = everStarted
            ? $"已启动 · 游戏已退出（用时 {seconds:0.0} 秒）"
            : "已启动";
        SetLaunchDetail(everStarted ? "游戏进程已结束，可以再次启动。" : null);
    }

    /// <summary>失败结束态：红色结论 + 原因首行（异常堆栈只取第一行，避免撑爆状态区）。</summary>
    private void FinishLaunchFailure(string status, string? detail)
    {
        _launchPhase = LaunchPhase.Failed;
        _launching = false;
        StopLaunchTicker();
        DisposeLaunchCts();

        LaunchButton.Content = "启动游戏";
        LaunchButton.IsEnabled = _selected is not null;
        CancelLaunchButton.IsVisible = false;
        LaunchSpinnerView.IsVisible = false;
        StatusText.Foreground = ThemeStore.Brush("DangerBrush", "#F87171");
        StatusText.Text = status;
        SetLaunchDetail(detail);
    }

    /// <summary>启动前失败（登录失效等）：不抛异常，直接给红字结论并复位。</summary>
    private void FinishLaunchPrerender(string status, string? detail, bool openAccounts = false)
    {
        _launchPhase = LaunchPhase.Failed;
        _launching = false;
        StopLaunchTicker();
        DisposeLaunchCts();

        LaunchButton.Content = "启动游戏";
        LaunchButton.IsEnabled = _selected is not null;
        CancelLaunchButton.IsVisible = false;
        LaunchSpinnerView.IsVisible = false;
        StatusText.Foreground = ThemeStore.Brush("DangerBrush", "#F87171");
        StatusText.Text = status;
        SetLaunchDetail(detail);

        if (openAccounts) ShowPage("accounts");
    }

    /// <summary>回到「未启动」：不显示 spinner、按钮可用。</summary>
    private void ResetLaunchUi(string status)
    {
        _launchPhase = LaunchPhase.Idle;
        _launching = false;
        _cancelRequested = false;
        StopLaunchTicker();
        DisposeLaunchCts();

        LaunchButton.Content = "启动游戏";
        LaunchButton.IsEnabled = _selected is not null;
        CancelLaunchButton.IsVisible = false;
        LaunchSpinnerView.IsVisible = false;
        StatusText.Foreground = ThemeStore.Brush("TextSoftBrush", "#D6DEE8");
        StatusText.Text = status;
        SetLaunchDetail(null);
    }

    private void DisposeLaunchCts()
    {
        _launchCts?.Dispose();
        _launchCts = null;
    }

    private void SetLaunchDetail(string? detail)
    {
        var line = FirstLine(detail);
        LaunchDetailText.Text = line;
        LaunchDetailText.IsVisible = !string.IsNullOrWhiteSpace(line);
    }

    /// <summary>取字符串的第一行（异常 Message 可能是多行）。</summary>
    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var trimmed = text.Trim();
        var index = trimmed.IndexOfAny(new[] { '\r', '\n' });
        return index < 0 ? trimmed : trimmed[..index].Trim();
    }

    /// <summary>启动器客户区尺寸（窗口模式 = 与启动器相同时用）。</summary>
    private (int Width, int Height)? ClientSizeForLaunch()
    {
        var width = (int)Math.Round(ClientSize.Width);
        var height = (int)Math.Round(ClientSize.Height);
        if (width < WindowSizing.MinSize || height < WindowSizing.MinSize) return null;
        return (width, height);
    }

    /// <summary>
    /// 主屏工作区尺寸（DIP，不含任务栏）——窗口模式 = 最大化时用。
    /// Avalonia 的 WorkingArea 是物理像素，要除以缩放比才是 DIP（与旧版 Electron 的 workAreaSize 对齐）。
    /// </summary>
    private (int Width, int Height)? ScreenWorkArea()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return null;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var width = (int)Math.Round(screen.WorkingArea.Width / scaling);
        var height = (int)Math.Round(screen.WorkingArea.Height / scaling);
        if (width < WindowSizing.MinSize || height < WindowSizing.MinSize) return null;
        return (width, height);
    }

    /// <summary>启动后动作：延迟 900ms 再隐藏/最小化（旧版 ipc.ts 的行为）。</summary>
    private async Task ApplyVisibilityAfterStartAsync(VisibilityPlan plan)
    {
        if (plan.AfterStart == WindowAction.None) return;
        try
        {
            await Task.Delay(900);
        }
        catch
        {
            // 应用正在退出，忽略
        }

        switch (plan.AfterStart)
        {
            case WindowAction.Hide:
                Hide();
                break;
            case WindowAction.Minimize:
                WindowState = WindowState.Minimized;
                break;
        }
    }

    /// <summary>游戏退出后动作：恢复显示或关闭启动器。</summary>
    private void ApplyVisibilityAfterExit(VisibilityPlan plan)
    {
        switch (plan.AfterExit)
        {
            case WindowAction.Show:
                Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                break;
            case WindowAction.Close:
                Close();
                break;
        }
    }

    private void OnOpenGameDir(object? sender, RoutedEventArgs e) => OpenFolder(_paths.GameDir);

    /// <summary>
    /// 概览页三张指标卡的点击行为（用户要求：目录能点进文件夹，内存能跳到版本设置）：
    /// <c>Tag</c> 取值 gamedir / java / memory，见 MainWindow.axaml 的 MetricGameDir/MetricJava/MetricMemory。
    /// </summary>
    private void OnMetricPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: string tag }) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;

        switch (tag)
        {
            case "gamedir":
                if (_selected is not null) OpenFolder(_selected.GameDir(_paths));
                else OpenFolder(_paths.GameDir);
                break;

            case "java":
                if (string.IsNullOrWhiteSpace(_currentJavaPath) || !File.Exists(_currentJavaPath))
                {
                    AppendLog("Java：还没有可用的 java.exe，先去版本设置里指定或让启动器自动下载。");
                    return;
                }
                // 打开 java.exe 所在目录（不是选中文件），用户要的是"进到文件夹里"
                OpenFolder(Path.GetDirectoryName(_currentJavaPath)!);
                break;

            case "memory":
                if (_selected is null) return;
                ShowPage("instance");
                if (GetPage("instance") is Pages.InstancePage page) page.FocusMemory();
                break;
        }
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

    private void OnClearLog(object? sender, RoutedEventArgs e) => LogBus.Current.Clear();

    // ---------- 左侧导航 / 页面宿主 ----------

    private string _page = "home";
    private readonly Dictionary<string, Control> _pageCache = new();

    /// <summary>当前版本设置页对应的实例 id（用来判断切版本时要不要重建页面）。</summary>
    private string _instancePageId = string.Empty;

    /// <summary>概览页 Java 卡片当前显示的 java.exe 绝对路径（点卡片打开其所在目录用）。</summary>
    private string? _currentJavaPath;

    private void OnNavHome(object? sender, RoutedEventArgs e) => ShowPage("home");

    private void OnNavAccounts(object? sender, RoutedEventArgs e) => ShowPage("accounts");

    private void OnNavDownload(object? sender, RoutedEventArgs e) => ShowPage("download");

    private void OnNavCloud(object? sender, RoutedEventArgs e) => ShowPage("cloud");

    private void OnNavLogs(object? sender, RoutedEventArgs e) => ShowPage("logs");

    private void OnNavSettings(object? sender, RoutedEventArgs e) => ShowPage("settings");

    private void OnNavMore(object? sender, RoutedEventArgs e) => ShowPage("more");

    private void OnNavVersion(object? sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            AppendLog("还没有选择版本：先在左侧版本列表里选一个");
            return;
        }

        if (_pageCache.TryGetValue("instance:" + _selected.Id, out var cached) && cached is Pages.InstancePage page)
            page.ResetToOverview();

        ShowPage("instance");
    }

    private void OnVersionDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e) => OnNavVersion(sender, e);

    /// <summary>启动页概览卡上的「版本设置」按钮：和左侧「版本」导航同一个页面。</summary>
    private void OnOpenInstanceSettings(object? sender, RoutedEventArgs e) => OnNavVersion(sender, e);

    /// <summary>
    /// 右下角悬浮任务按钮被点击：打开「安装详情」窗口。
    /// <c>TaskDetailWindow</c> 只依赖 TaskCenter 的快照，所以按钮还没绑定任务时也能开（显示空态）。
    /// 注意 Owner 不能赋值，必须走 ShowDialog(owner)。
    /// </summary>
    private void OnTaskFloatOpenRequested(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var window = new TaskDetailWindow(TaskFloat.Tasks);
        window.ShowDialog(owner);
    }

    private void ShowPage(string page)
    {
        // 「版本」页必须有选中实例，否则退回启动页（例如版本被外部删掉了）
        if (page == "instance" && _selected is null) page = "home";

        _page = page;
        var home = page == "home";
        HomeRoot.IsVisible = home;
        PageHost.IsVisible = !home;

        // 启动动画只在概览页可见、且处于「启动中」时跑；切到别的页面立刻停掉，避免后台逐帧开销
        LaunchSpinnerView.IsVisible = home && (_launchPhase is LaunchPhase.Preparing or LaunchPhase.Running) && !_cancelRequested;

        NavHome.Classes.Set("active", home);
        NavVersion.Classes.Set("active", page == "instance");
        NavAccounts.Classes.Set("active", page == "accounts");
        NavDownload.Classes.Set("active", page == "download");
        NavCloud.Classes.Set("active", page == "cloud");
        NavLogs.Classes.Set("active", page == "logs");
        NavSettings.Classes.Set("active", page == "settings");
        NavMore.Classes.Set("active", page == "more");

        if (home) return;

        var control = GetPage(page);
        PageHost.Content = control;
        // 页面切换的淡入：时长取自「设置 → 动画」，关掉动画时等于瞬切
        UiOptions.FadeIn(PageHost);
        if (control is ILauncherPage launcherPage) launcherPage.OnActivated();
    }

    /// <summary>
    /// 版本页「下载新的 Mod / 资源包 / 光影 / 数据包」的入口：
    /// 切到下载页的资源 tab（内嵌资源中心），按当前版本的 mc 版本 + 加载器预填筛选。
    /// </summary>
    public void OpenResource(string kind, string mcVersion, string loader)
    {
        ShowPage("download");
        if (GetPage("download") is Pages.DownloadPage downloadPage)
            downloadPage.OpenResourceTab(kind, mcVersion, loader);
    }

    /// <summary>
    /// 设置页写盘之后的回调：重读内存/Java 等启动参数，并立刻应用那些会影响主窗口的项
    /// （背景图、日志区显隐、动画时长），不能等下次启动。
    /// </summary>
    private void OnSettingsSaved()
    {
        _settings = CmcSettings.Load(_paths);
        LoadVersions();
        ApplyBackground();
        ApplyLogPanelVisibility();
        UiOptions.Load(_paths);
        HomeModules.Configure(_paths.DataDir, SettingsStore.Open(_paths).Text("homeModule", "logs"), AppendLog);
    }

    private Control GetPage(string page)
    {
        if (_page == "instance" || page == "instance")
        {
            var instance = _selected;
            if (instance is null) return new Pages.ComingSoonPage("版本设置", "先在左侧选一个版本。");

            // 按实例 id 缓存：切回同一个版本时保留页面状态，切到别的版本才重建
            var key = "instance:" + instance.Id;
            if (_pageCache.TryGetValue(key, out var cachedInstance)) return cachedInstance;

            _instancePageId = instance.Id;
            var instancePage = new Pages.InstancePage(_paths, instance, _settings, AppendLog, OnInstanceChanged);
            _pageCache[key] = instancePage;
            return instancePage;
        }

        if (_pageCache.TryGetValue(page, out var cached)) return cached;

        Control created = page switch
        {
            "accounts" => new Pages.AccountsPage(_paths, AppendLog, OnAccountsChanged),
            "settings" => new Pages.SettingsPage(_paths, _settings, AppendLog, OnSettingsSaved),
            "download" => new Pages.DownloadPage(_paths, _settings, AppendLog, () => LoadVersions()),
            "resource" => new Pages.ResourcePage(_paths, AppendLog, () => LoadVersions()),
            "cloud" => new Pages.CloudPage(_paths, AppendLog, () => _selected),
            "logs" => new Pages.LogsPage(_paths, AppendLog),
            "more" => new Pages.MorePage(_paths, AppendLog, ApplyLogPanelVisibility),
            _ => new Pages.ComingSoonPage("页面", "未知页面。")
        };

        _pageCache[page] = created;
        return created;
    }

    /// <summary>
    /// 账户变化：重建下方「账户切换」面板（头像 + 名字 + 类型都在面板里）。
    /// 概览指标区现在只有 3 张指标卡 + 1 张快捷操作卡，不再有账户卡。
    /// </summary>
    private void RefreshAccountDisplay()
    {
        RefreshAccountList();

        // 正版 / 皮肤站账号：后台拉一次头像。24h 内命中缓存时 EnsureRemoteSkinAsync 直接返回 false，
        // 所以这里可以放心在每次刷新时调用（离线账号根本不发请求）。
        _ = WarmAccountSkinsAsync();
    }

    /// <summary>把所有账户的皮肤预热一遍；真有账号下到新皮肤时刷新账户行与概览头像（不重启即生效）。</summary>
    private async Task WarmAccountSkinsAsync()
    {
        try
        {
            var entries = _accounts.Snapshot().All;
            var fetched = await Task.Run(() => SkinCache.WarmAsync(_paths, entries, AppendLog));
            if (fetched <= 0) return;

            // 第二轮通常就命中 24h 缓存（fetched = 0）自然收敛，不会无限循环
            await Dispatcher.UIThread.InvokeAsync(RefreshAccountDisplay);
        }
        catch (Exception error)
        {
            AppendLog("皮肤预热失败：" + error.Message);
        }
    }

    /// <summary>
    /// 版本设置页写盘成功后的回调：重读全局设置（内存/Java 可能变）并刷新版本列表，
    /// 但保持当前选中的版本，不能把用户从版本页弹回第一个实例。
    /// </summary>
    private void OnInstanceChanged()
    {
        _settings = CmcSettings.Load(_paths);
        RefreshVersionsKeepingSelection();
    }

    private void RefreshVersionsKeepingSelection()
    {
        var currentId = _selected?.Id;
        var list = VersionScanner.Scan(_paths);
        VersionList.ItemsSource = list.Select(item => new VersionRow(item)).ToList();
        NavVersion.IsEnabled = list.Count > 0;

        var index = -1;
        for (var i = 0; i < list.Count; i += 1)
        {
            if (string.Equals(list[i].Id, currentId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index >= 0) VersionList.SelectedIndex = index;
        else if (list.Count > 0) VersionList.SelectedIndex = 0;
        else
        {
            _selected = null;
            UpdateInstanceActions();
            VersionName.Text = "没有找到版本";
        }
    }

    /// <summary>账户页改动了 accounts.json：重新打开存储并同步概览卡。</summary>
    private void OnAccountsChanged()
    {
        _accounts = AccountStore.Open(_paths, AppendLog);
        RefreshAccountDisplay();
        var current = _accounts.Current;
        AppendLog(current is null
            ? "当前账户：无"
            : $"当前账户：{current.DisplayName} · {AccountTypes.Label(current.Type)}");
    }

    // ---------- helpers ----------

    /// <summary>准备阶段至少显示 1.2 秒；取消时不补延迟。</summary>
    private async Task EnsureMinPreparingAsync(Stopwatch clock)
    {
        var remaining = TimeSpan.FromMilliseconds(1200) - clock.Elapsed;
        if (remaining <= TimeSpan.Zero) return;

        try
        {
            await Task.Delay(remaining, _launchCts?.Token ?? CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // 用户取消：不补延迟，交给 AbortIfCancelled 收尾
        }
    }

    private void OnHomeModuleChanged(object? sender, string module)
    {
        try
        {
            SettingsStore.Open(_paths).Save(root => root["homeModule"] = HomeModuleHost.Normalize(module));
        }
        catch (Exception error)
        {
            AppendLog("保存启动页模块设置失败：" + error.Message);
        }
    }

    /// <summary>底部拖放结果提示（几秒后自动消失）。</summary>
    private void ShowDropNotice(string text)
    {
        HomeDropNoticeText.Text = text;
        HomeDropNotice.IsVisible = true;
        if (_dropNoticeTimer is null)
        {
            _dropNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _dropNoticeTimer.Tick += (_, _) =>
            {
                _dropNoticeTimer?.Stop();
                HomeDropNotice.IsVisible = false;
            };
        }
        _dropNoticeTimer.Stop();
        _dropNoticeTimer.Start();
    }

    private void AppendLog(string line)
    {
        // 1) 先落盘：AppLog 按类别分流（这里是「启动器运行日志」→ CMC/logs/launcher-YYYYMMDD.log），
        //    同时继续写汇总 CMC/logs/latest.log，保持旧的排查习惯；内部有锁，任何线程都能直接写。
        AppLog.Write(LogCategory.Launcher, line);

        // 2) 再进内存：LogBus 是唯一内存数据源（加时间戳 + 环形缓冲 5000 行）。
        //    底部日志卡和「日志」页都只订阅它，所以不会出现两份不同步的日志。
        LogBus.Current.Append(line);
    }

    /// <summary>LogBus 新行回调（可能在后台线程）：攒一批再一次性刷到底部日志卡。</summary>
    private void OnLogLine(string line)
    {
        lock (_logGate)
        {
            _logPending.Add(line);
            if (_logFlushScheduled) return;
            _logFlushScheduled = true;
        }

        if (Dispatcher.UIThread.CheckAccess()) FlushLog();
        else Dispatcher.UIThread.Post(FlushLog);
    }

    /// <summary>LogBus 清空回调：底部日志卡同步清掉（磁盘上的 latest.log 不动）。</summary>
    private void OnLogCleared()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnLogCleared);
            return;
        }

        lock (_logGate)
        {
            _logPending.Clear();
            _logFlushScheduled = false;
        }

        HomeModules.LogTextBox.Text = string.Empty;
    }

    /// <summary>把缓冲区里的日志一次性写进日志区（只在 UI 线程执行）。</summary>
    private void FlushLog()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(FlushLog);
            return;
        }

        List<string> batch;
        lock (_logGate)
        {
            if (_logPending.Count == 0)
            {
                _logFlushScheduled = false;
                return;
            }
            batch = new List<string>(_logPending);
            _logPending.Clear();
        }

        // LogBus 入库时已经补好 [HH:mm:ss]，这里只负责拼文本（同一行不会被加两次时间戳）
        var builder = new StringBuilder();
        var existing = HomeModules.LogTextBox.Text ?? string.Empty;
        if (existing.Length > 0 && existing.Length <= MaxLogChars) builder.Append(existing);
        foreach (var item in batch)
        {
            builder.Append(item).Append('\n');
        }

        var text = builder.ToString();
        if (text.Length > MaxLogChars)
        {
            // 超长时保留最后一段，并尽量从换行处开始，避免半行
            var cut = text.Length - MaxLogChars;
            var newline = text.IndexOf('\n', cut);
            text = newline >= 0 ? text[(newline + 1)..] : text[cut..];
        }

        HomeModules.LogTextBox.Text = text;
        HomeModules.LogTextBox.CaretIndex = text.Length;

        var more = false;
        lock (_logGate)
        {
            more = _logPending.Count > 0;
            _logFlushScheduled = more;
        }

        // 还有积压就再排一次，让出事件循环，避免 UI 线程被刷日志独占
        if (more) Dispatcher.UIThread.Post(FlushLog);
    }

    // ===================== AI 崩溃分析（P8） =====================

    private CrashDetection? _lastCrash;
    private CrashAnalysis? _lastAnalysis;
    private bool _analyzing;
    private string? _lastReportDir;

    /// <summary>MinecraftLauncher 在崩溃判定成立后回调（后台线程）→ 回到 UI 线程显示横幅。</summary>
    private void OnCrashDetected(CrashDetection crash)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _lastCrash = crash;
            _lastAnalysis = null;
            _lastReportDir = null;

            CrashTypeText.Text = $"{crash.KindLabel} · 运行 {crash.Seconds:0.0} 秒";
            CrashDetailText.Text = string.IsNullOrWhiteSpace(crash.Hint) ? crash.Verdict : crash.Hint;
            CrashProgressText.IsVisible = false;
            CrashProgressText.Text = string.Empty;
            CrashBanner.IsVisible = true;

            AppendLog("崩溃横幅已显示：可点「分析这次崩溃」手动分析。");
            var config = AiConfig.Load(_paths);
            if (config.Enabled && config.AutoAnalyze)
            {
                _ = RunAiAnalysisAsync(automatic: true);
            }
        });
    }

    private void OnDismissCrash(object? sender, RoutedEventArgs e)
    {
        CrashBanner.IsVisible = false;
        CrashProgressText.IsVisible = false;
        AppendLog("已忽略本次崩溃提示（报告文件仍保留在 CMC/ai/reports）。");
    }

    private void OnAnalyzeCrash(object? sender, RoutedEventArgs e) => _ = RunAiAnalysisAsync(automatic: false);

    private void OnViewAiReport(object? sender, RoutedEventArgs e)
    {
        string? dir = _lastReportDir;
        if (dir is null)
        {
            var latest = AiReports.List(_paths).FirstOrDefault();
            dir = latest?.Dir;
        }

        if (dir is null)
        {
            CrashProgressText.IsVisible = true;
            CrashProgressText.Foreground = ThemeBrush("WarningBrush", "#F6C177");
            CrashProgressText.Text = "还没有 AI 报告：先点「分析这次崩溃」。";
            return;
        }

        OpenAiReport(dir);
    }

    private void OpenAiReport(string dir)
    {
        try
        {
            var window = new AiReportWindow(_paths, dir, AppendLog);
            window.ShowDialog(this);
        }
        catch (Exception error)
        {
            AppendLog("打开 AI 报告失败：" + error.Message);
        }
    }

    /// <summary>手动/自动分析共用。<paramref name="automatic"/> 为 true 时受 cooldown 限制。</summary>
    private async Task RunAiAnalysisAsync(bool automatic)
    {
        if (_analyzing || _lastCrash is null) return;

        var crash = _lastCrash;
        var config = AiConfig.Load(_paths);
        if (!config.Enabled)
        {
            CrashProgressText.IsVisible = true;
            CrashProgressText.Foreground = ThemeBrush("WarningBrush", "#F6C177");
            CrashProgressText.Text = "AI 分析已关闭：请到「设置 → AI 崩溃分析」打开开关（并保存）。";
            AppendLog("AI 分析已关闭，本次崩溃没有发送给任何服务。");
            return;
        }

        _analyzing = true;
        AnalyzeCrashButton.IsEnabled = false;
        CrashProgressText.IsVisible = true;
        CrashProgressText.Foreground = ThemeBrush("AccentBrush", "#3DD68C");
        CrashProgressText.Text = automatic ? "正在自动分析…（采集上下文并请求模型）" : "正在分析…（采集上下文并请求模型）";

        try
        {
            var analyzer = new AiAnalyzer(_paths, AppendLog);
            var analysis = _lastAnalysis ?? analyzer.Prepare(crash, config.LogLines);
            _lastAnalysis = analysis;
            _lastReportDir = analysis.ContextDir;

            var result = await analyzer.AnalyzeAsync(analysis, config, automatic);
            if (result.Ok)
            {
                CrashProgressText.Text = result.Message + (result.MissingSections.Count == 0 ? "" : "（缺节已高亮）");
                AppendLog(result.Message);
                if (!automatic) OpenAiReport(analysis.ContextDir);
            }
            else
            {
                CrashProgressText.Foreground = ThemeBrush("DangerBrush", "#F87171");
                CrashProgressText.Text = result.Message;
                AppendLog("AI 分析未完成：" + result.Message);
            }
        }
        catch (Exception error)
        {
            CrashProgressText.Foreground = ThemeBrush("DangerBrush", "#F87171");
            CrashProgressText.Text = "分析失败：" + error.Message;
            AppendLog("AI 分析失败：" + error.Message);
        }
        finally
        {
            _analyzing = false;
            AnalyzeCrashButton.IsEnabled = true;
        }
    }
}

/// <summary>
/// 版本列表的展示行：左侧「本地游戏」列表要显示两行（版本名 + MC 版本 · 加载器），
/// 选中判定仍绑在 ListBoxItem 上，所以这里只做展示，不改动 <see cref="InstanceInfo"/>。
/// </summary>
public sealed class VersionRow
{
    public VersionRow(InstanceInfo instance) => Instance = instance;

    public InstanceInfo Instance { get; }

    public string Name => Instance.Name;

    /// <summary>第二行小字：<c>MC 1.20.1 · Fabric 0.15.7</c>；读不到时退回实例 id。</summary>
    public string Meta
    {
        get
        {
            var detail = string.IsNullOrWhiteSpace(Instance.Summary) ? Instance.McVersion : Instance.Summary;
            if (!string.IsNullOrWhiteSpace(detail))
                return detail.StartsWith("MC ", StringComparison.OrdinalIgnoreCase) ? detail : "MC " + detail;

            // 纯原版实例的 versions/<id> 一般就叫 1.21.4 这类版本号，补一个 MC 前缀更清楚
            var id = Instance.Id;
            return id.Length > 0 && char.IsDigit(id[0]) && id.Contains('.') ? "MC " + id : id;
        }
    }

    /// <summary>UIA / 调试器里显示版本名，而不是类型全名。</summary>
    public override string ToString() => Name;
}
