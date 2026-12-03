using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Theming;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 设置页：左侧分组 + 右侧单列卡片。
/// 数据读写全部走 <see cref="SettingsStore"/>，与 Electron 旧版共用同一份 CMC/settings.json；
/// 保存时只改本页负责的键，文件里其它未知键原样保留。
/// </summary>
public partial class SettingsPage : UserControl, ILauncherPage
{
    // 状态文字颜色：每次取当前主题资源，切浅色主题后立刻跟着变
    private static IBrush OkBrush => ThemeBrush("AccentBrush", "#3DD68C");
    private static IBrush ErrorBrush => ThemeBrush("DangerBrush", "#F87171");

    // 左侧分组标签，顺序必须与 _navButtons/_cards 一致
    private static readonly string[] NavTags = { "start", "java", "window", "download", "community", "network", "ai", "theme" };

    private readonly CmcPaths _paths;
    private readonly CmcSettings _settings;
    private readonly Action<string> _log;
    private readonly Action _onSaved;
    private readonly SettingsStore _store;

    private readonly List<Button> _navButtons = new();
    private readonly List<Border> _cards = new();
    private readonly List<string> _warnings = new();
    private readonly List<Button> _presetButtons = new();

    private ThemeStore _themeStore = null!;

    /// <summary>模糊/暗化滑杆的防抖定时器：拖动时每帧都会触发，落盘只跟最后 400ms。</summary>
    private DispatcherTimer? _themeSaveTimer;

    /// <summary>程序化回填滑杆值时抑制 ValueChanged 的写盘。</summary>
    private bool _syncingTheme;

    /// <summary>主题控件完成初值填充后才允许滑杆事件落盘。</summary>
    private bool _themeReady;

    private bool _curseKeyRevealed;

    /// <summary>
    /// 无参构造：Avalonia 的 XAML 编译器要求根类型有公共无参构造函数，
    /// 运行时页面一律走下面带参数的构造函数，这里只在设计器/预编译时被实例化。
    /// </summary>
    public SettingsPage()
    {
        InitializeComponent();

        _paths = CmcPaths.Resolve(Array.Empty<string>());
        _settings = CmcSettings.Load(_paths);
        _log = _ => { };
        _onSaved = () => { };
        _store = SettingsStore.Open(_paths);
        _themeStore = ThemeStore.Current ?? ThemeStore.Load(_paths);

        InitializePage();
    }

    /// <summary>供 MainWindow 创建页面的构造函数（签名不能改）。</summary>
    public SettingsPage(CmcPaths paths, CmcSettings settings, Action<string> log, Action onSaved)
    {
        InitializeComponent();

        _paths = paths;
        _settings = settings;
        _log = log;
        _onSaved = onSaved;
        _store = SettingsStore.Open(paths);
        _themeStore = ThemeStore.Current ?? ThemeStore.Load(paths);

        InitializePage();
    }

    /// <summary>两个构造函数共用的初始化：绑定左栏分组、显示第一组、读入当前配置。</summary>
    private void InitializePage()
    {
        _navButtons.AddRange(new[] { NavStart, NavJava, NavWindow, NavDownload, NavCommunity, NavNetwork, NavAi, NavTheme });
        _cards.AddRange(new[] { CardStart, CardJava, CardWindow, CardDownload, CardCommunity, CardNetwork, CardAi, CardTheme });

        ConfigPathText.Text = "配置文件：" + _store.FilePath;
        ShowSection("start");
        LoadValues();
        LoadAiValues();
        LoadThemeValues();
    }

    public void OnActivated()
    {
        // 页面实例会被 MainWindow 缓存复用；这里不强制重读，避免丢掉用户正在编辑的内容
    }

    // ===================== 左侧导航 =====================

    private void OnNavStartClicked(object? sender, RoutedEventArgs e) => ShowSection("start");
    private void OnNavJavaClicked(object? sender, RoutedEventArgs e) => ShowSection("java");
    private void OnNavWindowClicked(object? sender, RoutedEventArgs e) => ShowSection("window");
    private void OnNavDownloadClicked(object? sender, RoutedEventArgs e) => ShowSection("download");
    private void OnNavCommunityClicked(object? sender, RoutedEventArgs e) => ShowSection("community");
    private void OnNavNetworkClicked(object? sender, RoutedEventArgs e) => ShowSection("network");
    private void OnNavThemeClicked(object? sender, RoutedEventArgs e) => ShowSection("theme");

    private void ShowSection(string tag)
    {
        int index = Array.IndexOf(NavTags, tag);
        if (index < 0) index = 0;
        for (int i = 0; i < _navButtons.Count; i++)
        {
            var button = _navButtons[i];
            bool active = i == index;
            if (active)
            {
                if (!button.Classes.Contains("active")) button.Classes.Add("active");
            }
            else
            {
                button.Classes.Remove("active");
            }
            _cards[i].IsVisible = active;
        }
    }

    // ===================== 读取配置 =====================

    private void LoadValues()
    {
        // 读入期间控件的 ValueChanged / SelectionChanged 只会刷新展示文字，无需额外抑制
        // ---- 启动 ----
        int memory = _store.Int("memoryMB", _settings.MemoryMb, 1024, 32768);
        MemorySlider.Value = memory;
        UpdateMemoryText();
        SelectByTag(GcBox, _store.Text("gcMode", "tuned-g1gc"));
        UpdateGcHint();
        SetSwitch(IsolationSwitch, _store.Flag("versionIsolation", true));
        SelectByTag(VisibilityBox, _store.Text("launcherVisibility", "keep"));
        UpdateVisibilityHint();
        SelectByTag(PriorityBox, _store.Text("processPriority", "normal"));

        // ---- Java ----
        JavaPathBox.Text = _store.Text("javaPath", "");
        JavaList.ItemsSource = null;
        JavaList.IsVisible = false;
        JavaStatusText.Text = "点「扫描」查找本机已安装的 Java。";

        // ---- 窗口 ----
        SelectByTag(WindowModeBox, _store.Text("windowMode", "default"));
        WindowWidthBox.Text = _store.Int("windowWidth", _settings.WindowWidth, 100, 99999).ToString(CultureInfo.InvariantCulture);
        WindowHeightBox.Text = _store.Int("windowHeight", _settings.WindowHeight, 100, 99999).ToString(CultureInfo.InvariantCulture);
        UpdateWindowUi();

        // ---- 下载 ----
        SelectByTag(DownloadSourceBox, _store.SectionText("download", "source", "official-first"));
        SelectByTag(VersionSourceBox, _store.SectionText("download", "versionSource", "official-first"));
        ConcurrencyBox.Text = _store.SectionInt("download", "concurrency", 12, 1, 32).ToString(CultureInfo.InvariantCulture);
        TimeoutBox.Text = _store.SectionInt("download", "timeoutMs", 20000, 1000, 600000).ToString(CultureInfo.InvariantCulture);
        SpeedLimitSlider.Value = _store.SectionInt("download", "speedLimitKb", 0, 0, 20480);
        UpdateSpeedText();
        SetSwitch(SslSwitch, _store.Flag("verifySsl", true));

        // ---- 社区资源 ----
        SelectByTag(FileNameFormatBox, _store.SectionText("community", "fileNameFormat", "bracket"));
        SelectByTag(ModStyleBox, _store.SectionText("community", "modStyle", "name-first"));
        CurseKeyBox.Text = _store.Text("curseForgeKey", "");

        // ---- 网络 / 界面 ----
        RetriesBox.Text = _store.SectionInt("network", "retries", 2, 0, 5).ToString(CultureInfo.InvariantCulture);
        ProxyBox.Text = _store.SectionText("network", "proxy", "");
        SetSwitch(AnimSwitch, _store.SectionFlag("interface", "animations", true));
        AnimSpeedSlider.Value = _store.SectionNumber("interface", "animSpeed", 1.0, 0.5, 2.0);
        UpdateAnimText();

        // 启动器窗口模式：新键优先，没有就回到旧版同名键
        var launcherMode = _store.Text("launcherWindowMode", "");
        if (string.IsNullOrWhiteSpace(launcherMode)) launcherMode = _store.Text("windowMode", "default");
        SelectByTag(LauncherWindowModeBox, launcherMode);
        SelectByTag(HomeModuleBox, _store.Text("homeModule", "logs"));

        if (!string.IsNullOrEmpty(_store.LoadError))
        {
            SetStatus("配置文件解析失败，已按默认值显示：" + _store.LoadError, false);
            _log("[设置] 读取配置失败：" + _store.LoadError);
        }
    }

    private void OnReload(object? sender, RoutedEventArgs e)
    {
        LoadValues();
        LoadAiValues();
        LoadThemeValues();
        SetStatus("已重新载入 CMC/settings.json。", true);
        _log("设置已重新载入");
    }

    // ===================== 控件联动 =====================

    private void OnMemoryChanged(object? sender, RangeBaseValueChangedEventArgs e) => UpdateMemoryText();

    private void UpdateMemoryText()
    {
        int value = (int)Math.Round(MemorySlider.Value);
        MemoryValueText.Text = value.ToString(CultureInfo.InvariantCulture) + " MB";
    }

    private void OnGcChanged(object? sender, SelectionChangedEventArgs e) => UpdateGcHint();

    private void UpdateGcHint()
    {
        if (GcHintText is null) return;
        GcHintText.Text = SelectedTag(GcBox) switch
        {
            "auto-zgc" => "尽量使用 ZGC：JVM 支持时加 -XX:+UseZGC，否则自动回退 G1GC。",
            "generational-zgc" => "尽量使用分代 ZGC：JVM 支持时加 -XX:+UseZGC -XX:+ZGenerational。",
            "g1gc" => "标准 G1GC：只加 -XX:+UseG1GC。",
            "tuned-g1gc" => "调优 G1GC：总是 G1GC，附带 PCL 调优参数（默认）。",
            "custom" => "自定义：不添加任何 GC 参数，完全交给「附加 JVM 参数」。",
            _ => string.Empty
        };
    }

    private void OnVisibilityChanged(object? sender, SelectionChangedEventArgs e) => UpdateVisibilityHint();

    private void UpdateVisibilityHint()
    {
        if (VisibilityHintText is null) return;
        VisibilityHintText.Text = SelectedTag(VisibilityBox) switch
        {
            "close" => "游戏启动后立刻关闭启动器。",
            "hide-exit-close" => "启动后隐藏启动器窗口，游戏退出后关闭。",
            "hide-exit-reopen" => "启动后隐藏启动器窗口，游戏退出后重新显示。",
            "minimize" => "启动后最小化启动器窗口。",
            _ => "启动后保持窗口不变。"
        };
    }

    private void OnWindowModeChanged(object? sender, SelectionChangedEventArgs e) => UpdateWindowUi();

    private void UpdateWindowUi()
    {
        if (WindowModeBox is null) return;
        var tag = SelectedTag(WindowModeBox) ?? "default";
        bool custom = tag == "custom";
        WindowWidthBox.IsEnabled = custom;
        WindowHeightBox.IsEnabled = custom;
        WindowWidthBox.Opacity = custom ? 1.0 : 0.45;
        WindowHeightBox.Opacity = custom ? 1.0 : 0.45;
        WindowHintText.Text = tag switch
        {
            "fullscreen" => "全屏：忽略下面的宽高。",
            "launcher" => "与启动器窗口一样大。",
            "custom" => "自定义尺寸：下面的宽高生效。",
            "maximized" => "以最大化窗口启动。",
            _ => "默认：854 × 480。"
        };
    }

    private void OnSpeedLimitChanged(object? sender, RangeBaseValueChangedEventArgs e) => UpdateSpeedText();

    private void UpdateSpeedText()
    {
        int kb = (int)Math.Round(SpeedLimitSlider.Value);
        if (kb <= 0)
        {
            SpeedLimitText.Text = "不限制";
        }
        else if (kb >= 1024)
        {
            SpeedLimitText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB/s（{1} KB/s）", kb / 1024.0, kb);
        }
        else
        {
            SpeedLimitText.Text = kb.ToString(CultureInfo.InvariantCulture) + " KB/s";
        }
    }

    private void OnAnimSpeedChanged(object? sender, RangeBaseValueChangedEventArgs e) => UpdateAnimText();

    private void UpdateAnimText()
    {
        AnimSpeedText.Text = AnimSpeedSlider.Value.ToString("0.0", CultureInfo.InvariantCulture) + "×";
    }

    private void OnToggleIsolation(object? sender, RoutedEventArgs e) => SetSwitch(IsolationSwitch, !IsSwitchOn(IsolationSwitch));
    private void OnToggleSsl(object? sender, RoutedEventArgs e) => SetSwitch(SslSwitch, !IsSwitchOn(SslSwitch));
    private void OnToggleAnim(object? sender, RoutedEventArgs e) => SetSwitch(AnimSwitch, !IsSwitchOn(AnimSwitch));

    // ===================== 启动器背景（多张 + 轮播） =====================
    //
    // 选图后**立刻**写盘并通知主窗口重绘，不等「保存设置」按钮：
    // 背景图是所见即所得的东西，让用户点两次保存很容易忘。
    // 数据结构见 Core/ThemeStore.cs 的 background{paths, rotate, intervalSec, blur, dim}。

    /// <summary>重建背景图列表（缩略图 + 文件名 + 上移/移除），并同步轮播开关与间隔下拉。</summary>
    private void RefreshBackgroundUi()
    {
        var paths = _themeStore.BackgroundPaths;
        _syncingTheme = true;
        try
        {
            BackgroundListPanel.Children.Clear();
            for (var i = 0; i < paths.Count; i++)
            {
                BackgroundListPanel.Children.Add(BuildBackgroundRow(paths[i], i));
            }

            BackgroundEmptyText.IsVisible = paths.Count == 0;
            BackgroundCountText.Text = paths.Count + " 张";

            // 轮播开关：不足 2 张时置灰 + 提示（配置里也可能残留 rotate=true，这里按「实际可用」显示）
            var canRotate = paths.Count >= 2;
            RotateSwitch.IsEnabled = canRotate;
            SetSwitch(RotateSwitch, canRotate && _themeStore.BackgroundRotate);
            RotateHintText.Text = canRotate
                ? $"当前 {paths.Count} 张，每 {DescribeInterval(_themeStore.BackgroundIntervalSec)} 换一张。"
                : "至少 2 张才能轮播";

            RotationIntervalBox.IsEnabled = canRotate;
            SelectByTag(RotationIntervalBox, _themeStore.BackgroundIntervalSec.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            _syncingTheme = false;
        }
    }

    /// <summary>一行背景图：64×36 裁切缩略图 + 文件名 + 上移 / 移除。</summary>
    private Control BuildBackgroundRow(string fileName, int index)
    {
        var thumb = new Border { Classes = { "bgThumb" }, Margin = new Thickness(0, 0, 0, 0) };
        var full = BackgroundImage.Resolve(_paths, fileName);
        if (full is not null)
        {
            try
            {
                using var stream = File.OpenRead(full);
                thumb.Child = new Image
                {
                    Source = new Avalonia.Media.Imaging.Bitmap(stream),
                    Stretch = Stretch.UniformToFill,
                };
            }
            catch
            {
                // 坏图 / 文件被删：留一个空底块，不打断整个列表
            }
        }

        var name = new TextBlock { Text = fileName, Classes = { "bgName" }, Margin = new Thickness(10, 0, 10, 0) };
        ToolTip.SetTip(name, fileName);

        var up = new Button { Content = "上移", Tag = fileName, IsEnabled = index > 0 };
        up.Classes.Add("ghost");
        up.Classes.Add("rowAction");
        up.Click += OnBackgroundMoveUp;
        ToolTip.SetTip(up, "上移一位");
        Avalonia.Automation.AutomationProperties.SetName(up, "上移 " + fileName);

        var remove = new Button { Content = "移除", Tag = fileName, Margin = new Thickness(8, 0, 0, 0) };
        remove.Classes.Add("ghost");
        remove.Classes.Add("rowAction");
        remove.Click += OnBackgroundRemove;
        ToolTip.SetTip(remove, "从轮播里移除这张（不删 CMC/background 里的文件）");
        Avalonia.Automation.AutomationProperties.SetName(remove, "移除 " + fileName);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
        };
        row.Children.Add(thumb);
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        Grid.SetColumn(up, 2);
        row.Children.Add(up);
        Grid.SetColumn(remove, 3);
        row.Children.Add(remove);
        return row;
    }

    private void OnBackgroundMoveUp(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string fileName }) return;
        _themeStore.MoveBackground(fileName, -1);
        RefreshBackgroundUi();
        SetStatus("背景图顺序已更新", true);
        _log("[设置] 背景图上移：" + fileName);
    }

    private void OnBackgroundRemove(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string fileName }) return;
        // 只从轮播列表里移除，文件留在 CMC/background 里（「清空全部」才会删文件）
        _themeStore.RemoveBackground(fileName);
        RemoveLegacyBackgroundKey();
        RefreshBackgroundUi();
        SetStatus("已移除背景图：" + fileName, true);
        _log("[设置] 移除背景图：" + fileName);
    }

    private async void OnAddBackground(object? sender, RoutedEventArgs e)
    {
        // 系统文件对话框在 Low IL 下不可用，用内置的「粘贴路径」窗口（支持一次多行/分号多张）
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            SetStatus("添加失败：找不到主窗口", false);
            return;
        }

        IReadOnlyList<string> picked;
        try
        {
            picked = await BackgroundImage.PromptPathsAsync(
                owner,
                "添加启动器背景",
                "把图片的完整路径粘贴进来（资源管理器中 Shift+右键 → 复制文件地址）。\n" +
                "可以一行一个，也可以一次粘贴多个路径（用分号分隔）。\n" +
                "支持 png / jpg / webp / bmp / gif；图片会被复制到 CMC/background/。");
        }
        catch (Exception error)
        {
            _log("[设置] 打开选图窗口失败：" + error.Message);
            SetStatus("打开选图窗口失败：" + error.Message, false);
            return;
        }

        if (picked.Count == 0) return;

        var added = new List<string>();
        var failed = 0;
        foreach (var source in picked)
        {
            var (fileName, error) = BackgroundImage.Import(_paths, source);
            if (fileName is null)
            {
                failed++;
                _log("[设置] 背景图导入失败：" + source + " " + error);
                continue;
            }

            if (!added.Contains(fileName, StringComparer.OrdinalIgnoreCase)) added.Add(fileName);
        }

        if (added.Count == 0)
        {
            SetStatus("没有可添加的图片" + (failed > 0 ? $"（{failed} 张失败）" : ""), false);
            return;
        }

        try
        {
            _themeStore.AddBackgrounds(added, BlurSlider.Value, DimSlider.Value);
            RemoveLegacyBackgroundKey();
            RefreshBackgroundUi();
            SetStatus($"已添加 {added.Count} 张背景图" + (failed > 0 ? $"（{failed} 张失败）" : ""), true);
            _log($"[设置] 添加背景图 {added.Count} 张：" + string.Join(", ", added));
        }
        catch (Exception ex)
        {
            SetStatus("保存背景图设置失败：" + ex.Message, false);
        }
    }

    private void OnClearBackground(object? sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var fileName in _themeStore.BackgroundPaths.ToArray())
            {
                BackgroundImage.Delete(_paths, fileName);
            }

            _themeStore.ClearBackground();
            _syncingTheme = true;
            try
            {
                BlurSlider.Value = 0;
                DimSlider.Value = 0;
            }
            finally
            {
                _syncingTheme = false;
            }
            UpdateBlurText();
            UpdateDimText();
            RefreshBackgroundUi();
            RemoveLegacyBackgroundKey();
            SetStatus("已清空全部背景图，恢复纯色背景。", true);
            _log("[设置] 已清空背景图");
        }
        catch (Exception ex)
        {
            SetStatus("清空背景图失败：" + ex.Message, false);
        }
    }

    private void OnRotateToggle(object? sender, RoutedEventArgs e)
    {
        if (_themeStore.BackgroundPaths.Count < 2)
        {
            RefreshBackgroundUi();
            return;
        }

        var next = !IsSwitchOn(RotateSwitch);
        _themeStore.SetRotation(next, _themeStore.BackgroundIntervalSec);
        RefreshBackgroundUi();
        SetStatus(next ? "已开启背景轮播" : "已关闭背景轮播", true);
        _log("[设置] 背景轮播：" + (next ? "开" : "关"));
    }

    private void OnRotationIntervalChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_themeReady || _syncingTheme) return;
        if (SelectedTag(RotationIntervalBox) is not string tag || !int.TryParse(tag, out var seconds)) return;
        if (seconds == _themeStore.BackgroundIntervalSec) return;

        _themeStore.SetRotation(_themeStore.BackgroundRotate, seconds);
        RefreshBackgroundUi();
        SetStatus($"轮播间隔已改为 {DescribeInterval(seconds)}", true);
    }

    private static string DescribeInterval(int seconds) => seconds switch
    {
        30 => "30 秒",
        60 => "1 分钟",
        300 => "5 分钟",
        600 => "10 分钟",
        _ => seconds + " 秒",
    };

    private void RemoveLegacyBackgroundKey()
    {
        try
        {
            _store.Save(root => root.Remove("backgroundImage"));
        }
        catch (Exception ex)
        {
            _log("[设置] 清理旧背景图键失败：" + ex.Message);
        }
    }

    // ===================== 主题与背景 =====================

    private void LoadThemeValues()
    {
        _syncingTheme = true;
        try
        {
            BuildPresetCards();
            BlurSlider.Value = _themeStore.BackgroundBlur;
            DimSlider.Value = _themeStore.BackgroundDim;
            UpdateBlurText();
            UpdateDimText();
            RefreshBackgroundUi();
            RefreshThemeSelection();
        }
        finally
        {
            _syncingTheme = false;
            _themeReady = true;
        }
    }

    /// <summary>生成 6 张预设色卡（颜色来自 Core/Themes.cs，XAML 里不留预设色值）。</summary>
    private void BuildPresetCards()
    {
        PresetPanel.Children.Clear();
        _presetButtons.Clear();

        foreach (var preset in ThemePresets.All)
        {
            var swatches = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 3,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            };
            foreach (var hex in preset.Swatches)
            {
                swatches.Children.Add(new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.Parse(hex)),
                });
            }

            var content = new StackPanel { Spacing = 6, Width = 76 };
            content.Children.Add(swatches);
            content.Children.Add(new TextBlock
            {
                Text = preset.Name,
                FontSize = 11.5,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            });

            var button = new Button { Tag = preset.Id, Content = content };
            button.Classes.Add("preset");
            button.Click += OnPresetClicked;
            ToolTip.SetTip(button, preset.Description);
            Avalonia.Automation.AutomationProperties.SetName(button, preset.Name);
            _presetButtons.Add(button);
            PresetPanel.Children.Add(button);
        }
    }

    /// <summary>按当前预设刷新色卡选中描边；主题切换后由 MainWindow 调用。</summary>
    public void RefreshThemeSelection()
    {
        foreach (var button in _presetButtons)
        {
            bool selected = button.Tag is string id &&
                            string.Equals(id, _themeStore.Preset.Id, StringComparison.Ordinal);
            button.Classes.Set("selected", selected);
        }
    }

    private void OnPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        _themeStore.SetPreset(id);
        RefreshThemeSelection();
        SetStatus($"已切换主题：{ThemePreset.Find(id)?.Name ?? id}（即时生效）", true);
    }

    private void UpdateBlurText()
    {
        BlurValueText.Text = ((int)Math.Round(BlurSlider.Value)).ToString(CultureInfo.InvariantCulture) + " px";
    }

    private void UpdateDimText()
    {
        DimValueText.Text = ((int)Math.Round(DimSlider.Value)).ToString(CultureInfo.InvariantCulture) + " %";
    }

    private void OnBackgroundBlurChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateBlurText();
        if (!_themeReady || _syncingTheme) return;
        ScheduleThemeSave();
    }

    private void OnBackgroundDimChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateDimText();
        if (!_themeReady || _syncingTheme) return;
        ScheduleThemeSave();
    }

    /// <summary>拖动滑杆时即时预览（Changed 会重画背景），400ms 后再落盘。</summary>
    private void ScheduleThemeSave()
    {
        if (_themeSaveTimer is null)
        {
            _themeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _themeSaveTimer.Tick += (_, _) =>
            {
                _themeSaveTimer?.Stop();
                if (!_themeReady) return;
                // 只改模糊度 / 暗化：不动图片列表，也不重启轮播计时
                _themeStore.SetBackgroundOptions(BlurSlider.Value, DimSlider.Value);
            };
        }

        _themeSaveTimer.Stop();
        _themeSaveTimer.Start();
    }

    private static bool IsSwitchOn(Button button) => button.Classes.Contains("on");

    private static void SetSwitch(Button button, bool on)
    {
        button.Content = on ? "开" : "关";
        if (on)
        {
            if (!button.Classes.Contains("on")) button.Classes.Add("on");
        }
        else
        {
            button.Classes.Remove("on");
        }
    }

    private static string? SelectedTag(ComboBox box)
    {
        if (box is null) return null;
        return (box.SelectedItem as ComboBoxItem)?.Tag as string;
    }

    /// <summary>按 ComboBoxItem.Tag 选中；找不到就选第一项，不抛异常。</summary>
    private static void SelectByTag(ComboBox box, string? tag)
    {
        int index = 0;
        int found = -1;
        foreach (var item in box.Items)
        {
            if (found < 0 && item is ComboBoxItem ci && string.Equals(ci.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                found = index;
            index++;
        }
        if (box.ItemCount == 0) return;
        box.SelectedIndex = found >= 0 ? found : 0;
    }

    // ===================== Java =====================

    private void OnScanJava(object? sender, RoutedEventArgs e)
    {
        try
        {
            JavaScanButton.IsEnabled = false;
            JavaStatusText.Text = "正在扫描常见安装位置…";

            // 当前手填的路径会由 SettingsStore 作为「当前设置」列在最前面
            var current = (JavaPathBox.Text ?? string.Empty).Trim();
            var found = SettingsStore.ScanJava(_paths, current);

            if (found.Count == 0)
            {
                JavaList.ItemsSource = null;
                JavaList.IsVisible = false;
                JavaStatusText.Text = "没有在常见位置找到 Java。可以手动填写 java.exe 完整路径，或安装 JDK 后重试。";
                _log("[设置] 未扫描到 Java");
                return;
            }

            JavaList.ItemsSource = found;
            JavaList.IsVisible = true;
            JavaStatusText.Text = $"找到 {found.Count} 个 Java，点一行即可填入上面的路径。";
            _log($"[设置] 扫描到 {found.Count} 个 Java");
        }
        catch (Exception ex)
        {
            JavaStatusText.Text = "扫描失败：" + ex.Message;
            _log("[设置] 扫描 Java 失败：" + ex.Message);
        }
        finally
        {
            JavaScanButton.IsEnabled = true;
        }
    }

    private void OnClearJava(object? sender, RoutedEventArgs e)
    {
        JavaPathBox.Text = string.Empty;
        JavaList.SelectedItem = null;
        JavaStatusText.Text = "已切回「自动选择 Java」。";
        _log("[设置] Java 路径已清空（自动选择）");
    }

    private void OnJavaPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (JavaList.SelectedItem is not JavaCandidate candidate) return;
        JavaPathBox.Text = candidate.Path;
        JavaStatusText.Text = "已选择：" + candidate.Path;
        _log("[设置] 选用 Java：" + candidate.Path);
    }

    // ===================== CurseForge Key =====================

    private void OnRevealCurseKey(object? sender, RoutedEventArgs e)
    {
        _curseKeyRevealed = !_curseKeyRevealed;
        CurseKeyBox.RevealPassword = _curseKeyRevealed;
        CurseKeyRevealButton.Content = _curseKeyRevealed ? "隐藏" : "显示";
    }

    // ===================== 保存 =====================

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (!_store.CanSave)
        {
            SetStatus("保存失败：配置文件无法解析，已拒绝写入以免覆盖旧数据。", false);
            _log("[设置] 保存被拒绝：settings.json 解析失败，未写入磁盘");
            return;
        }

        _warnings.Clear();

        int memory = (int)Math.Round(MemorySlider.Value / 512.0) * 512;
        memory = Math.Clamp(memory, 1024, 32768);

        int concurrency = ReadInt(ConcurrencyBox, "下载并发数", 12, 1, 32);
        int timeout = ReadInt(TimeoutBox, "单文件超时", 20000, 1000, 600000);
        int speed = (int)Math.Round(SpeedLimitSlider.Value);
        speed = Math.Clamp(speed, 0, 20480);
        int retries = ReadInt(RetriesBox, "失败重试次数", 2, 0, 5);
        int width = ReadInt(WindowWidthBox, "窗口宽度", 854, 100, 99999);
        int height = ReadInt(WindowHeightBox, "窗口高度", 480, 100, 99999);
        double animSpeed = Math.Round(AnimSpeedSlider.Value * 10.0) / 10.0;
        animSpeed = Math.Clamp(animSpeed, 0.5, 2.0);

        string javaPath = (JavaPathBox.Text ?? string.Empty).Trim();
        string proxy = (ProxyBox.Text ?? string.Empty).Trim();
        string curseKey = (CurseKeyBox.Text ?? string.Empty).Trim();

        string windowMode = SelectedTag(WindowModeBox) ?? "default";
        string visibility = SelectedTag(VisibilityBox) ?? "keep";
        string priority = SelectedTag(PriorityBox) ?? "normal";
        string gcMode = SelectedTag(GcBox) ?? "tuned-g1gc";
        string downloadSource = SelectedTag(DownloadSourceBox) ?? "official-first";
        string versionSource = SelectedTag(VersionSourceBox) ?? "official-first";
        string fileNameFormat = SelectedTag(FileNameFormatBox) ?? "bracket";
        string modStyle = SelectedTag(ModStyleBox) ?? "name-first";
        bool isolation = IsSwitchOn(IsolationSwitch);
        bool verifySsl = IsSwitchOn(SslSwitch);
        bool animations = IsSwitchOn(AnimSwitch);

        try
        {
            _store.Save(root =>
            {
                // ---- 启动 ----
                root["memoryMode"] = "custom"; // 拖动过滑杆即为自定义内存
                root["memoryMB"] = memory;
                root["gcMode"] = gcMode;
                root["versionIsolation"] = isolation;
                root["launcherVisibility"] = visibility;
                root["processPriority"] = priority;

                // javaPath 为空表示自动选择，写成 null（与旧版一致），而不是删掉键
                root["javaPath"] = javaPath.Length == 0 ? null : JsonValue.Create(javaPath);

                // ---- 窗口 ----
                root["windowMode"] = windowMode;
                root["windowWidth"] = width;
                root["windowHeight"] = height;

                // ---- 下载 ----
                var download = SettingsStore.Child(root, "download");
                download["source"] = downloadSource;
                download["versionSource"] = versionSource;
                download["concurrency"] = concurrency;
                download["timeoutMs"] = timeout;
                download["speedLimitKb"] = speed;
                root["verifySsl"] = verifySsl;

                // ---- 社区资源 ----
                var community = SettingsStore.Child(root, "community");
                community["fileNameFormat"] = fileNameFormat;
                community["modStyle"] = modStyle;
                root["curseForgeKey"] = curseKey;

                // ---- 网络 / 界面 ----
                var network = SettingsStore.Child(root, "network");
                network["retries"] = retries;
                network["proxy"] = proxy;

                var ui = SettingsStore.Child(root, "interface");
                ui["animations"] = animations;
                ui["animSpeed"] = animSpeed;

                // ---- 启动器窗口（和上面游戏窗口分开存） ----
                root["launcherWindowMode"] = SelectedTag(LauncherWindowModeBox) ?? "default";
                root["homeModule"] = SelectedTag(HomeModuleBox) ?? "logs";
            });

            string message = "设置已保存到 CMC/settings.json（主题与背景已即时写入 theme.json）。";
            if (_warnings.Count > 0) message += "（" + string.Join("；", _warnings) + "）";
            SetStatus(message, true);
            _log("设置已保存");
            foreach (var warning in _warnings) _log("[设置] " + warning);

            try
            {
                _onSaved();
            }
            catch (Exception ex)
            {
                _log("[设置] 保存后的刷新回调失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message, false);
            _log("设置保存失败：" + ex.Message);
        }
    }

    /// <summary>读整数：非法值回落默认、越界自动夹紧，并把最终值写回输入框（不抛异常）。</summary>
    private int ReadInt(TextBox box, string label, int fallback, int min, int max)
    {
        string raw = (box.Text ?? string.Empty).Trim();
        bool parsed = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value);
        if (!parsed)
        {
            value = fallback;
            if (raw.Length > 0) _warnings.Add($"{label}「{raw}」不是有效整数，已按 {fallback} 保存");
        }

        int clamped = Math.Clamp(value, min, max);
        if (parsed && clamped != value) _warnings.Add($"{label} {value} 超出 {min}–{max}，已按 {clamped} 保存");
        box.Text = clamped.ToString(CultureInfo.InvariantCulture);
        return clamped;
    }

    private void SetStatus(string text, bool ok)
    {
        StatusText.Text = text;
        StatusText.Foreground = ThemeBrush(ok ? "AccentBrush" : "DangerBrush", ok ? "#3DD68C" : "#F87171");
    }

    /// <summary>取主题画刷（资源键优先，取不到再用兜底十六进制）；主题切换后每次重新查。</summary>
    private static IBrush ThemeBrush(string key, string fallback)
    {
        if (Application.Current is { } app && app.Resources.TryGetResource(key, null, out var value) && value is IBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse(fallback));
    }
}
