using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Mods;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Dialogs;
using CmcAvalonia.Views.Pages.Instance;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 版本设置页（每个实例都会进的页面）。
///
/// 左栏是子页导航，右侧所有子页都铺在同一格里、靠 IsVisible 切换——这样切子页不会重建控件，
/// 滚动位置和正在编辑的文本都不会丢。
///
/// 数据读写：
/// <list type="bullet">
/// <item><see cref="InstanceStore"/> —— versions/&lt;id&gt;/CMC/instance.json，只改自己的键，未知键保留</item>
/// <item><see cref="ModManager"/> —— mods/（与主窗口原来的 Mod 面板同一套逻辑）</item>
/// <item><see cref="VersionFolderStore"/> —— resourcepacks / shaderpacks / datapacks</item>
/// <item><see cref="OptionsTxtPacks"/> —— 资源包启停时同步 options.txt 的 resourcePacks</item>
/// </list>
/// </summary>
public partial class InstancePage : UserControl, ILauncherPage
{
    private static IBrush OkBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush ErrorBrush => ThemeStore.Brush("DangerBrush", "#F87171");

    private readonly List<Button> _navButtons = new();

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly Action _onChanged;

    private CmcSettings _settings;
    private InstanceInfo _instance;

    /// <summary>当前子页 tag（overview / settings / mods / packs / shaders / datapacks / shortcuts / 占位页）。</summary>
    private string _section = "overview";

    /// <summary>载入表单时置 true，用来屏蔽 Slider / ComboBox 在赋值过程中触发的事件。</summary>
    private bool _formLoading;

    /// <summary>设置子页打开时读到的快照，保存时用它算「哪些键真的变了」（保证 diff 最小）。</summary>
    private InstanceView? _formView;

    private string _windowMode = "default";

    private List<ModEntry> _mods = new();
    private string _modFilter = string.Empty;

    private List<FolderFile> _packs = new();
    private string _packFilter = string.Empty;
    private string _packFolder = "resourcepacks";

    /// <summary>数据包子页当前作用的存档（null = 仅实例数据包）；别的子页恒为 null。</summary>
    private string? _packSave;

    /// <summary>下拉框重建期间屏蔽 SelectionChanged，避免把「填充」当成「用户切换」。</summary>
    private bool _suppressSaveChange;

    /// <summary>拖放提示的自动隐藏计时器。</summary>
    private DispatcherTimer? _dropNoticeTimer;

    // ===================== 构造 =====================

    /// <summary>无参构造只给 XAML 设计器用（Avalonia 要求根类型有公共无参构造函数）。</summary>
    public InstancePage()
    {
        InitializeComponent();

        _paths = CmcPaths.Resolve(Array.Empty<string>());
        _settings = CmcSettings.Load(_paths);
        _instance = new InstanceInfo { Id = "preview", Dir = _paths.VersionsDir, Name = "版本设置" };
        _log = _ => { };
        _onChanged = () => { };

        InitializePage();
    }

    /// <summary>主窗口用的构造函数。</summary>
    public InstancePage(
        CmcPaths paths,
        InstanceInfo instance,
        CmcSettings settings,
        Action<string> log,
        Action onChanged)
    {
        InitializeComponent();

        _paths = paths;
        _instance = instance;
        _settings = settings;
        _log = log;
        _onChanged = onChanged;

        InitializePage();

        // 拖入安装：整页都能接，默认目标就是当前实例
        DropImportHelper.Attach(this, InstanceDropOverlay, () => new DropImportContext
        {
            Paths = _paths,
            Log = _log,
            CurrentInstance = _instance,
            Changed = _onChanged,
            Notice = ShowDropNotice,
        });
    }

    /// <summary>拖放结果提示（几秒后自动消失）。</summary>
    private void ShowDropNotice(string text)
    {
        InstanceDropNoticeText.Text = text;
        InstanceDropNotice.IsVisible = true;
        if (_dropNoticeTimer is null)
        {
            _dropNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _dropNoticeTimer.Tick += (_, _) =>
            {
                _dropNoticeTimer?.Stop();
                InstanceDropNotice.IsVisible = false;
            };
        }
        _dropNoticeTimer.Stop();
        _dropNoticeTimer.Start();
    }

    private void InitializePage()
    {
        _navButtons.AddRange(new[]
        {
            NavOverview, NavSettings, NavMods, NavPacks, NavShaders, NavDatapacks,
            NavShortcuts, NavExport, NavScreenshots, NavServers, NavSkin
        });

        // 窗口模式下拉在 XAML 里选中项是空的，这里挂上事件后再载入
        WindowModeBox.SelectionChanged += OnWindowModeChanged;

        UpdateSideHeader();
        ShowSection("overview");
    }

    /// <summary>页面切到前台时重新读一遍实例（目录可能在外部被改过）。</summary>
    public void OnActivated()
    {
        try
        {
            var found = VersionScanner.Scan(_paths)
                .FirstOrDefault(v => string.Equals(v.Id, _instance.Id, StringComparison.Ordinal));
            if (found is not null) _instance = found;
            _settings = CmcSettings.Load(_paths);
        }
        catch (Exception error)
        {
            _log("刷新实例信息失败：" + error.Message);
        }

        UpdateSideHeader();
        ShowSection(_section);
    }

    private void UpdateSideHeader()
    {
        SideInstanceName.Text = _instance.Name;
        SideInstanceMeta.Text = string.IsNullOrWhiteSpace(_instance.Summary) ? _instance.Id : _instance.Summary;
    }

    // ===================== 子页切换 =====================

    /// <summary>从启动页进入（左侧「版本」或概览卡「版本设置」）时，总是先回到概览子页。</summary>
    public void ResetToOverview() => ShowSection("overview");

    /// <summary>
    /// 从启动页「内存」指标卡跳进来时调用：先切到「设置」子页，再滚动到内存卡并把焦点给滑杆。
    /// 用 Dispatcher.Post 是为了等 SettingsPanel 完成一次布局（刚 IsVisible=true 时 Bounds 还是 0）。
    /// </summary>
    public void FocusMemory()
    {
        ShowSection("settings");
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            MemoryCard.BringIntoView();
            MemorySlider.Focus();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnNavClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) ShowSection(tag);
    }

    private void ShowSection(string tag)
    {
        _section = tag;

        NavOverview.Classes.Set("active", tag == "overview");
        NavSettings.Classes.Set("active", tag == "settings");
        NavMods.Classes.Set("active", tag == "mods");
        NavPacks.Classes.Set("active", tag == "packs");
        NavShaders.Classes.Set("active", tag == "shaders");
        NavDatapacks.Classes.Set("active", tag == "datapacks");
        NavShortcuts.Classes.Set("active", tag == "shortcuts");
        NavExport.Classes.Set("active", tag == "export");
        NavScreenshots.Classes.Set("active", tag == "screenshots");
        NavServers.Classes.Set("active", tag == "servers");
        NavSkin.Classes.Set("active", tag == "skin");

        var packSection = tag is "packs" or "shaders" or "datapacks";

        OverviewPanel.IsVisible = tag == "overview";
        SettingsPanel.IsVisible = tag == "settings";
        ModsPanel.IsVisible = tag == "mods";
        PacksPanel.IsVisible = packSection;
        ShortcutsPanel.IsVisible = tag == "shortcuts";
        SubPageHost.IsVisible = tag is "export" or "screenshots" or "servers" or "skin";

        switch (tag)
        {
            case "overview":
                LoadOverview();
                break;
            case "settings":
                LoadSettingsForm();
                break;
            case "mods":
                _ = LoadModsAsync();
                break;
            case "packs":
            case "shaders":
            case "datapacks":
                SetPackMode(tag);
                break;
            case "shortcuts":
                ShortcutsHintText.Text = $"版本目录：{_instance.Dir}";
                break;
            case "export":
            case "screenshots":
            case "servers":
            case "skin":
                ShowSubPage(tag);
                break;
        }
    }

    // ===================== 概览 =====================

    private InstanceView ReadView() => InstanceStore.Read(_instance, _settings, GlobalWindowMode(), _log);

    private void LoadOverview()
    {
        var view = ReadView();

        OverviewNameBox.Text = view.Name;
        OverviewDescBox.Text = view.Description;

        var loader = string.IsNullOrWhiteSpace(_instance.Loader)
            ? string.Empty
            : string.IsNullOrWhiteSpace(_instance.LoaderVersion)
                ? _instance.Loader
                : $"{_instance.Loader} {_instance.LoaderVersion}";
        var subtitle = string.Join(" · ", new[] { _instance.McVersion, loader, _instance.Id }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        OverviewMetaText.Text = subtitle;

        var gameDir = _instance.GameDir(_paths);
        OverviewGameDirText.Text = gameDir;
        OverviewJavaText.Text = string.IsNullOrWhiteSpace(view.JavaPath)
            ? string.IsNullOrWhiteSpace(_settings.JavaPath) ? "自动检测（跟随全局）" : $"跟随全局：{_settings.JavaPath}"
            : $"实例指定：{view.JavaPath}";
        OverviewMemoryText.Text = view.MemoryMb is { } memory
            ? $"实例覆盖：{memory} MB"
            : $"跟随全局：{_settings.MemoryMb} MB";
        OverviewWindowText.Text = view.WindowFollowsGlobal
            ? $"跟随全局：{DescribeWindow(view.WindowMode, view.WindowWidth, view.WindowHeight)}"
            : DescribeWindow(view.WindowMode, view.WindowWidth, view.WindowHeight);
        OverviewIdText.Text = _instance.Id;


        OverviewStatusText.Text = view.HasFile ? string.Empty : "这个实例还没有 instance.json，保存后会创建";
        OverviewStatusText.Foreground = OkBrush;
    }

    private void OnSaveOverview(object? sender, RoutedEventArgs e)
    {
        var view = ReadView();
        var name = (OverviewNameBox.Text ?? string.Empty).Trim();
        var description = (OverviewDescBox.Text ?? string.Empty).Trim();

        if (name.Length == 0)
        {
            OverviewStatusText.Text = "版本名称不能为空";
            OverviewStatusText.Foreground = ErrorBrush;
            _log("保存版本概览失败：版本名称不能为空");
            return;
        }

        var changed = new List<string>();
        if (!string.Equals(name, view.Name, StringComparison.Ordinal)) changed.Add("name");
        if (!string.Equals(description, view.Description, StringComparison.Ordinal)) changed.Add("description");

        if (changed.Count == 0)
        {
            OverviewStatusText.Text = "没有改动";
            OverviewStatusText.Foreground = OkBrush;
            return;
        }

        var ok = InstanceStore.Update(_instance, root =>
        {
            if (changed.Contains("name")) root["name"] = name;
            if (changed.Contains("description")) root["description"] = description;
        }, _log);

        if (!ok)
        {
            OverviewStatusText.Text = "保存失败，详见运行日志";
            OverviewStatusText.Foreground = ErrorBrush;
            return;
        }

        _log($"版本概览已保存：{string.Join("、", changed)}");
        OverviewStatusText.Text = "已保存";
        OverviewStatusText.Foreground = OkBrush;

        ReloadInstance();
        UpdateSideHeader();
        _onChanged();
    }

    private void ReloadInstance()
    {
        try
        {
            var found = VersionScanner.Scan(_paths)
                .FirstOrDefault(v => string.Equals(v.Id, _instance.Id, StringComparison.Ordinal));
            if (found is not null) _instance = found;
        }
        catch (Exception error)
        {
            _log("重新读取实例失败：" + error.Message);
        }
    }

    private void OnOpenVersionFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(_instance.Dir, "版本目录");

    private void OnOpenModsFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(Path.Combine(_instance.GameDir(_paths), "mods"), "mods 目录");

    // ===================== 设置 =====================

    private void LoadSettingsForm()
    {
        var view = ReadView();
        _formView = view;

        _formLoading = true;
        try
        {
            // 内存
            var followMemory = view.MemoryMb is null;
            MemorySlider.Minimum = InstanceStore.MinMemoryMb;
            MemorySlider.Maximum = InstanceStore.MaxMemoryMb;
            SetSwitch(MemoryFollowSwitch, followMemory);
            MemorySlider.IsEnabled = !followMemory;
            MemorySlider.Value = ClampMemory(view.MemoryMb ?? _settings.MemoryMb);
            UpdateMemoryText();

            // Java
            var followJava = string.IsNullOrWhiteSpace(view.JavaPath);
            SetSwitch(JavaFollowSwitch, followJava);
            JavaBox.IsEnabled = !followJava;
            JavaBox.Text = followJava ? string.Empty : view.JavaPath;
            JavaBox.Watermark = followJava
                ? string.IsNullOrWhiteSpace(_settings.JavaPath) ? "自动检测（全局未配置）" : $"全局：{_settings.JavaPath}"
                : "java.exe 的完整路径";
            JavaHintText.Text = followJava
                ? string.IsNullOrWhiteSpace(_settings.JavaPath)
                    ? "跟随全局：启动器会自动扫描可用的 Java"
                    : $"跟随全局：{_settings.JavaPath}"
                : "只对这个版本生效";

            JvmBox.Text = view.JvmArgs;
            GameArgsBox.Text = view.GameArgs;
            PreLaunchBox.Text = view.PreLaunchCommand;

            SetSwitch(AutoJoinSwitch, view.AutoJoinServer);
            SetSwitch(IsolationSwitch, view.Isolation);

            // 窗口
            _windowMode = NormalizeMode(view.WindowMode);
            SelectByTag(WindowModeBox, _windowMode);
            WindowWidthBox.Text = view.WindowWidth.ToString(CultureInfo.InvariantCulture);
            WindowHeightBox.Text = view.WindowHeight.ToString(CultureInfo.InvariantCulture);
            UpdateWindowHint();

            SettingsStatusText.Text = view.HasFile ? string.Empty : "保存后会为该实例创建 instance.json";
            SettingsStatusText.Foreground = OkBrush;
        }
        finally
        {
            _formLoading = false;
        }
    }

    private void OnToggleMemoryFollow(object? sender, RoutedEventArgs e)
    {
        if (_formLoading) return;
        var follow = !IsSwitchOn(MemoryFollowSwitch);
        SetSwitch(MemoryFollowSwitch, follow);
        MemorySlider.IsEnabled = !follow;
        if (!follow) MemorySlider.Value = ClampMemory(_settings.MemoryMb);
        UpdateMemoryText();
    }

    private void OnMemoryChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_formLoading) return;
        if (MemoryFollowSwitch is null || MemoryValueText is null) return;
        UpdateMemoryText();
    }

    private void UpdateMemoryText()
    {
        var value = ClampMemory((int)Math.Round(MemorySlider.Value));
        var follow = IsSwitchOn(MemoryFollowSwitch);
        MemoryValueText.Text = follow ? $"跟随全局 · {_settings.MemoryMb} MB" : $"{value} MB";
        MemoryHintText.Text = follow
            ? $"使用全局设置的内存 {_settings.MemoryMb} MB（可在「设置」页调整）"
            : $"只对这个版本生效：{value} MB";
    }

    private void OnToggleJavaFollow(object? sender, RoutedEventArgs e)
    {
        if (_formLoading) return;
        var follow = !IsSwitchOn(JavaFollowSwitch);
        SetSwitch(JavaFollowSwitch, follow);
        JavaBox.IsEnabled = !follow;
        if (follow)
        {
            JavaBox.Text = string.Empty;
            JavaHintText.Text = string.IsNullOrWhiteSpace(_settings.JavaPath)
                ? "跟随全局：启动器会自动扫描可用的 Java"
                : $"跟随全局：{_settings.JavaPath}";
        }
        else
        {
            JavaHintText.Text = "只对这个版本生效（留空仍会回退到全局）";
        }
    }

    private void OnToggleAutoJoin(object? sender, RoutedEventArgs e)
    {
        SetSwitch(AutoJoinSwitch, !IsSwitchOn(AutoJoinSwitch));
    }

    private void OnToggleIsolation(object? sender, RoutedEventArgs e)
    {
        SetSwitch(IsolationSwitch, !IsSwitchOn(IsolationSwitch));
    }

    private void OnWindowModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_formLoading) return;
        _windowMode = SelectedTag(WindowModeBox) ?? "default";
        UpdateWindowHint();
    }

    private void UpdateWindowHint()
    {
        var custom = string.Equals(_windowMode, "custom", StringComparison.Ordinal);
        WindowWidthBox.IsEnabled = custom;
        WindowHeightBox.IsEnabled = custom;
        WindowHintText.Text = _windowMode switch
        {
            "fullscreen" => "全屏运行（宽高不生效）",
            "maximized" => "以最大化窗口启动（宽高不生效）",
            "launcher" => "游戏窗口与启动器窗口尺寸一致",
            "custom" => "使用下面填写的宽和高考",
            _ => "使用 Minecraft 默认窗口 854 × 480"
        };
    }

    private void OnSaveSettings(object? sender, RoutedEventArgs e)
    {
        var view = _formView;
        if (view is null) return;

        var followMemory = IsSwitchOn(MemoryFollowSwitch);
        var memory = ClampMemory((int)Math.Round(MemorySlider.Value));
        int? newMemory = followMemory ? null : memory;

        var java = IsSwitchOn(JavaFollowSwitch) ? string.Empty : (JavaBox.Text ?? string.Empty).Trim();
        var jvm = (JvmBox.Text ?? string.Empty).Trim();
        var gameArgs = (GameArgsBox.Text ?? string.Empty).Trim();
        var preLaunch = (PreLaunchBox.Text ?? string.Empty).Trim();
        var autoJoin = IsSwitchOn(AutoJoinSwitch);
        var isolation = IsSwitchOn(IsolationSwitch);
        var mode = NormalizeMode(SelectedTag(WindowModeBox) ?? "default");

        if (!TryParseSize(WindowWidthBox.Text, 320, 7680, view.WindowWidth, out var width) ||
            !TryParseSize(WindowHeightBox.Text, 240, 4320, view.WindowHeight, out var height))
        {
            SettingsStatusText.Text = "窗口宽高必须是数字";
            SettingsStatusText.Foreground = ErrorBrush;
            _log("保存版本设置失败：窗口宽高必须是数字");
            return;
        }

        var changed = new List<string>();

        if (newMemory != view.MemoryMb) changed.Add("memoryMB");
        if (!string.Equals(java, view.JavaPath, StringComparison.Ordinal)) changed.Add("javaPath");
        if (!string.Equals(jvm, view.JvmArgs, StringComparison.Ordinal)) changed.Add("jvmArgs");
        if (!string.Equals(gameArgs, view.GameArgs, StringComparison.Ordinal)) changed.Add("gameArgs");
        if (!string.Equals(preLaunch, view.PreLaunchCommand, StringComparison.Ordinal)) changed.Add("preLaunchCommand");
        if (autoJoin != view.AutoJoinServer) changed.Add("autoJoinServer");
        if (isolation != view.Isolation) changed.Add("isolation");
        if (!string.Equals(mode, view.WindowMode, StringComparison.Ordinal) ||
            width != view.WindowWidth ||
            height != view.WindowHeight)
        {
            changed.Add("window");
        }

        if (changed.Count == 0)
        {
            SettingsStatusText.Text = "没有改动";
            SettingsStatusText.Foreground = OkBrush;
            return;
        }

        var ok = InstanceStore.Update(_instance, root =>
        {
            if (changed.Contains("memoryMB")) root["memoryMB"] = newMemory is { } memoryValue ? memoryValue : null;
            if (changed.Contains("javaPath")) root["javaPath"] = java.Length == 0 ? null : java;
            if (changed.Contains("jvmArgs")) WriteArgs(root, "jvmArgs", jvm);
            if (changed.Contains("gameArgs")) WriteArgs(root, "gameArgs", gameArgs);
            if (changed.Contains("preLaunchCommand")) root["preLaunchCommand"] = preLaunch;
            if (changed.Contains("autoJoinServer"))
            {
                // 旧版这里存的是服务器地址字符串，开关为开时要写回原地址，别把它丢了
                root["autoJoinServer"] = autoJoin
                    ? string.IsNullOrWhiteSpace(view.LegacyAutoJoinServer)
                        ? JsonValue.Create(true)
                        : JsonValue.Create(view.LegacyAutoJoinServer)
                    : JsonValue.Create(false);
            }
            if (changed.Contains("isolation")) root["isolation"] = isolation;
            if (changed.Contains("window"))
            {
                root["window"] = new JsonObject
                {
                    ["mode"] = mode,
                    ["width"] = width,
                    ["height"] = height
                };
            }
        }, _log);

        if (!ok)
        {
            SettingsStatusText.Text = "保存失败，详见运行日志";
            SettingsStatusText.Foreground = ErrorBrush;
            return;
        }

        _log($"版本设置已保存：{string.Join("、", changed)}");
        ReloadInstance();
        UpdateSideHeader();
        LoadSettingsForm();
        SettingsStatusText.Text = "已保存到 instance.json";
        SettingsStatusText.Foreground = OkBrush;
        _onChanged();
    }

    // ===================== Mod 管理 =====================

    private async Task LoadModsAsync()
    {
        var instance = _instance;
        ModCountText.Text = "正在读取 mods…";

        try
        {
            var mods = await Task.Run(() => ModManager.Scan(instance, _paths));
            if (!string.Equals(instance.Id, _instance.Id, StringComparison.Ordinal)) return;

            _mods = mods.ToList();
            ApplyModFilter();
            _log($"实例「{instance.Name}」共 {_mods.Count} 个 Mod（启用 {_mods.Count(m => m.Enabled)} / 禁用 {_mods.Count(m => !m.Enabled)}）");
        }
        catch (Exception error)
        {
            ModCountText.Text = "读取 Mod 列表失败";
            _log("读取 Mod 列表失败：" + error.Message);
        }
    }

    private void ApplyModFilter()
    {
        var filter = _modFilter.Trim();
        var list = filter.Length == 0
            ? _mods
            : _mods.Where(m =>
                m.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        ModList.ItemsSource = list;

        var enabled = _mods.Count(m => m.Enabled);
        ModCountText.Text = filter.Length == 0
            ? $"共 {_mods.Count} 个 Mod · 已启用 {enabled} · 已禁用 {_mods.Count - enabled}"
            : $"共 {_mods.Count} 个 Mod · 已启用 {enabled} · 筛选出 {list.Count} 个";

        ModEmptyText.IsVisible = list.Count == 0;
        ModEmptyText.Text = _mods.Count == 0
            ? "mods 目录是空的\n点右上角「从文件安装…」，或直接把 .jar 复制进 mods/"
            : $"没有匹配「{filter}」的 Mod";
    }

    private void OnModSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _modFilter = ModSearch.Text ?? string.Empty;
        if (ModList is not null) ApplyModFilter();
    }

    private void OnRefreshMods(object? sender, RoutedEventArgs e) => _ = LoadModsAsync();

    private void OnToggleMod(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModEntry mod }) return;
        try
        {
            var next = ModManager.SetEnabled(mod, !mod.Enabled);
            var index = _mods.IndexOf(mod);
            if (index >= 0) _mods[index] = next;
            ApplyModFilter();
            _log($"{(next.Enabled ? "已启用" : "已禁用")} Mod：{mod.Title}（{next.FileName}）");
        }
        catch (Exception error)
        {
            _log("切换 Mod 状态失败：" + error.Message);
        }
    }

    private async void OnDeleteMod(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModEntry mod }) return;
        var confirmed = await ConfirmAsync("删除 Mod", $"确定删除「{mod.Title}」吗？\n\n{mod.FileName}\n\n文件会被直接删除，无法从回收站恢复。");
        if (!confirmed) return;

        try
        {
            ModManager.Delete(mod);
            _mods.Remove(mod);
            ApplyModFilter();
            _log($"已删除 Mod：{mod.FileName}");
        }
        catch (Exception error)
        {
            _log("删除 Mod 失败：" + error.Message);
        }
    }

    private async void OnInstallMod(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            _log("无法打开文件选择器");
            return;
        }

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

            if (files.Count == 0) return;

            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    var dest = ModManager.Install(_instance, _paths, path);
                    _log($"已安装 Mod：{Path.GetFileName(dest)}");
                }
                catch (Exception error)
                {
                    _log($"安装 Mod 失败（{Path.GetFileName(path)}）：{error.Message}");
                }
            }

            await LoadModsAsync();
        }
        catch (Exception error)
        {
            _log("安装 Mod 失败：" + error.Message);
        }
    }

    // ===================== 资源包 / 光影 / 数据包 =====================

    private void SetPackMode(string tag)
    {
        _packFolder = tag switch
        {
            "shaders" => "shaderpacks",
            "datapacks" => "datapacks",
            _ => "resourcepacks"
        };

        PacksTitle.Text = _packFolder switch
        {
            "shaderpacks" => "光影",
            "datapacks" => "数据包",
            _ => "资源包"
        };

        PacksHintText.Text = _packFolder switch
        {
            "shaderpacks" => "目录 shaderpacks/。启停靠改名（.zip ↔ .zip.disabled），不改 options.txt（Minecraft 不记录光影选择）。",
            "datapacks" => "默认是实例级 datapacks/。上面的「作用范围」可以选某个存档，改操作该存档自己的 saves/<存档>/datapacks/（两边文件独立，不会互相复制）。",
            _ => "目录 resourcepacks/。启停会同步 options.txt 的 resourcePacks：只增删本条，其它条目的顺序不变。"
        };

        // 数据包子页才有「作用范围」；切走时清掉存档选择，避免回来时残留到别的子页
        if (_packFolder != "datapacks") _packSave = null;
        RefreshDatapackScopes();

        PacksSearch.Watermark = "搜索" + PacksTitle.Text + "名称";
        DownloadNewPackButton.Content = "下载新的" + PacksTitle.Text;
        _ = LoadPacksAsync();
    }

    // ===================== 数据包作用范围（实例级 / 存档级） =====================

    /// <summary>重建「作用范围」下拉：第一项固定是仅实例数据包，后面是含 level.dat 的存档目录名。</summary>
    private void RefreshDatapackScopes()
    {
        if (DatapackScopePanel is null) return;

        var isDatapack = _packFolder == "datapacks";
        DatapackScopePanel.IsVisible = isDatapack;
        if (!isDatapack)
        {
            DatapackScopeText.Text = string.Empty;
            return;
        }

        var gameDir = _instance.GameDir(_paths);
        var saves = VersionFolderStore.ScanSaves(gameDir);

        // 选中的存档被删了（或改名了）就退回实例级
        if (_packSave is not null && !saves.Contains(_packSave, StringComparer.CurrentCultureIgnoreCase))
        {
            _packSave = null;
        }

        var items = new List<string> { OnlyInstanceScopeLabel };
        items.AddRange(saves);

        _suppressSaveChange = true;
        try
        {
            DatapackSaveBox.ItemsSource = items;
            DatapackSaveBox.SelectedIndex = _packSave is null
                ? 0
                : Math.Max(0, items.FindIndex(name => string.Equals(name, _packSave, StringComparison.CurrentCultureIgnoreCase)));
        }
        finally
        {
            _suppressSaveChange = false;
        }

        DatapackScopeText.Text = _packSave is null
            ? $"实例级：{CurrentPackDir()}"
            : $"存档级：{CurrentPackDir()}";
    }

    private const string OnlyInstanceScopeLabel = "仅实例数据包";

    private void OnDatapackSaveChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSaveChange || _packFolder != "datapacks") return;

        var selected = DatapackSaveBox.SelectedItem as string;
        var next = string.IsNullOrEmpty(selected) || selected == OnlyInstanceScopeLabel ? null : selected;
        if (string.Equals(next, _packSave, StringComparison.CurrentCultureIgnoreCase)) return;

        _packSave = next;
        DatapackScopeText.Text = next is null ? $"实例级：{CurrentPackDir()}" : $"存档级：{CurrentPackDir()}";
        _log(next is null
            ? "数据包作用范围：仅实例数据包"
            : $"数据包作用范围：存档 {next}");
        _ = LoadPacksAsync();
    }

    /// <summary>当前要操作的数据包目录（实例级，或所选存档自己的 datapacks/）。</summary>
    private string CurrentPackDir()
    {
        var gameDir = _instance.GameDir(_paths);
        return _packFolder == "datapacks" && !string.IsNullOrEmpty(_packSave)
            ? VersionFolderStore.SaveDatapacksDir(gameDir, _packSave)
            : Path.Combine(gameDir, _packFolder);
    }

    /// <summary>日志后缀，让人一眼看出改的是存档级还是实例级。</summary>
    private string PackScopeSuffix =>
        _packFolder == "datapacks" && !string.IsNullOrEmpty(_packSave) ? $"（存档 {_packSave}）" : string.Empty;

    // ===================== 「下载新的…」入口（交给主窗口切资源页） =====================

    /// <summary>
    /// 版本页各子页右上角的「下载新的…」：切到资源中心并按本版本的 mc 版本 + 加载器预填筛选。
    /// 本页不自己建资源页——那样会有两份筛选状态，用户切回来看到的还是旧的。
    /// </summary>
    private void OpenResourcePage(string kind)
    {
        if (TopLevel.GetTopLevel(this) is not CmcAvalonia.Views.MainWindow main)
        {
            _log("找不到主窗口，无法切到资源中心");
            return;
        }

        main.OpenResource(kind, _instance.McVersion, _instance.Loader);
    }

    private void OnDownloadNewMod(object? sender, RoutedEventArgs e) => OpenResourcePage("mod");

    private void OnDownloadNewPack(object? sender, RoutedEventArgs e) =>
        OpenResourcePage(_packFolder switch
        {
            "shaderpacks" => "shader",
            "datapacks" => "datapack",
            _ => "resourcepack"
        });

    private async Task LoadPacksAsync()
    {
        var folder = _packFolder;
        var save = _packSave;
        var dir = CurrentPackDir();
        PacksCountText.Text = "正在读取…";

        try
        {
            var files = await Task.Run(() => VersionFolderStore.ScanDir(dir));
            // 用户已经切到别的子页 / 别的存档
            if (!string.Equals(folder, _packFolder, StringComparison.Ordinal) ||
                !string.Equals(save, _packSave, StringComparison.CurrentCultureIgnoreCase)) return;

            _packs = files.ToList();
            ApplyPackFilter();
        }
        catch (Exception error)
        {
            PacksCountText.Text = "读取失败";
            _log($"读取 {dir} 失败：{error.Message}");
        }
    }

    private void ApplyPackFilter()
    {
        var filter = _packFilter.Trim();
        var list = filter.Length == 0
            ? _packs
            : _packs.Where(f => f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        PackList.ItemsSource = list;

        var enabled = _packs.Count(f => f.Enabled);
        var scope = _packFolder == "datapacks" && !string.IsNullOrEmpty(_packSave)
            ? $"存档「{_packSave}」· "
            : string.Empty;
        PacksCountText.Text = filter.Length == 0
            ? $"{scope}共 {_packs.Count} 个 · 已启用 {enabled} · 已禁用 {_packs.Count - enabled}"
            : $"{scope}共 {_packs.Count} 个 · 筛选出 {list.Count} 个";

        PackEmptyText.IsVisible = list.Count == 0;
        PackEmptyText.Text = _packs.Count == 0
            ? $"这里还没有{PacksTitle.Text}\n点右上角「从文件导入…」，或把 .zip 放进 {(string.IsNullOrEmpty(_packSave) ? _packFolder : Path.Combine("saves", _packSave, "datapacks"))}/"
            : $"没有匹配「{filter}」的条目";
    }

    private void OnPacksSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _packFilter = PacksSearch.Text ?? string.Empty;
        if (PackList is not null) ApplyPackFilter();
    }

    private void OnRefreshPacks(object? sender, RoutedEventArgs e)
    {
        if (_packFolder == "datapacks") RefreshDatapackScopes();
        _ = LoadPacksAsync();
    }

    private void OnOpenPacksFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(CurrentPackDir(), PacksTitle.Text + "目录" + PackScopeSuffix);

    private void OnTogglePack(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FolderFile file }) return;

        try
        {
            var next = VersionFolderStore.SetEnabled(file, !file.Enabled);
            _log($"{(next.Enabled ? "已启用" : "已禁用")}{PacksTitle.Text}：{next.FileName}{PackScopeSuffix}");

            if (_packFolder == "resourcepacks")
            {
                var result = OptionsTxtPacks.SetEnabled(_instance.GameDir(_paths), next.FileName, next.Enabled, out var message);
                if (result != OptionsTxtPacks.Result.Unchanged) _log(message);
            }

            _ = LoadPacksAsync();
        }
        catch (Exception error)
        {
            _log($"切换{PacksTitle.Text}状态失败：" + error.Message);
        }
    }

    private async void OnDeletePack(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FolderFile file }) return;
        var confirmed = await ConfirmAsync($"删除{PacksTitle.Text}", $"确定删除「{file.Name}」吗？\n\n{file.FileName}\n\n文件会被直接删除，无法从回收站恢复。");
        if (!confirmed) return;

        try
        {
            // 资源包还挂在 options.txt 里的话，先把条目摘掉再删文件，避免游戏里留一个指向空文件的条目
            if (_packFolder == "resourcepacks" && file.Enabled)
            {
                var result = OptionsTxtPacks.SetEnabled(_instance.GameDir(_paths), file.FileName, false, out var message);
                if (result != OptionsTxtPacks.Result.Unchanged) _log(message);
            }

            VersionFolderStore.Delete(file);
            _log($"已删除{PacksTitle.Text}：{file.Name}（{file.FileName}）{PackScopeSuffix}");
            _ = LoadPacksAsync();
        }
        catch (Exception error)
        {
            _log($"删除{PacksTitle.Text}失败{PackScopeSuffix}：" + error.Message);
        }
    }

    private async void OnImportPacks(object? sender, RoutedEventArgs e)
    {
        var folder = _packFolder;
        var title = PacksTitle.Text;
        var gameDir = _instance.GameDir(_paths);
        var save = _packSave;
        var scopeSuffix = PackScopeSuffix;
        var targetDir = CurrentPackDir();
        var paths = new List<string>();

        try
        {
            // 低完整性级别会话里系统文件对话框会无声失败，按项目约定退回内置路径输入窗
            if (ProcessContext.IsLowIntegrity())
            {
                var picked = await PathPrompt.OpenAsync(this, $"导入{title}（低完整性模式）",
                    "低完整性级别（Low IL）会话里系统文件对话框不可用，这里直接填要导入的 .zip 完整路径。",
                    gameDir, string.Empty, _paths.Root);
                if (string.IsNullOrWhiteSpace(picked)) return;
                paths.Add(picked);
            }
            else
            {
                var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (storage is null)
                {
                    _log("无法打开文件选择器");
                    return;
                }

                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = $"导入{title}（可多选）",
                    AllowMultiple = true,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("压缩包 (.zip)") { Patterns = new[] { "*.zip" } },
                        new FilePickerFileType("所有文件") { Patterns = new[] { "*.*" } }
                    }
                });

                if (files.Count == 0) return;

                foreach (var item in files)
                {
                    var path = item.TryGetLocalPath();
                    if (!string.IsNullOrEmpty(path)) paths.Add(path);
                }
            }

            foreach (var path in paths)
            {
                try
                {
                    // 存档级数据包直接落到该存档的 datapacks/，不在实例级和存档级之间复制
                    var target = folder == "datapacks" && !string.IsNullOrEmpty(save)
                        ? VersionFolderStore.ImportToDir(targetDir, path)
                        : VersionFolderStore.Import(gameDir, folder, path);
                    var name = Path.GetFileName(target);
                    _log($"已导入{title}：{name}{scopeSuffix}");

                    // 资源包导入即启用，并同步 options.txt，否则文件名叫 .zip 但游戏里不会生效
                    if (folder == "resourcepacks")
                    {
                        var result = OptionsTxtPacks.SetEnabled(gameDir, name, true, out var message);
                        if (result != OptionsTxtPacks.Result.Unchanged) _log(message);
                    }
                }
                catch (Exception error)
                {
                    _log($"导入{title}失败（{Path.GetFileName(path)}）{scopeSuffix}：{error.Message}");
                }
            }

            if (string.Equals(folder, _packFolder, StringComparison.Ordinal) &&
                string.Equals(save, _packSave, StringComparison.CurrentCultureIgnoreCase))
            {
                await LoadPacksAsync();
            }
        }
        catch (Exception error)
        {
            _log($"导入{title}失败{scopeSuffix}：" + error.Message);
        }
    }

    // ===================== 快捷方式 =====================

    private void OnOpenShortcut(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var gameDir = _instance.GameDir(_paths);

        switch (tag)
        {
            case "version":
                OpenFolder(_instance.Dir, "版本目录");
                break;
            case "saves":
                OpenFolder(Path.Combine(gameDir, "saves"), "存档目录");
                break;
            case "mods":
                OpenFolder(Path.Combine(gameDir, "mods"), "Mod 目录");
                break;
            case "logs":
                var logs = Path.Combine(gameDir, "logs");
                try
                {
                    Directory.CreateDirectory(logs);
                }
                catch (Exception error)
                {
                    _log("创建 logs 目录失败：" + error.Message);
                    ShortcutsHintText.Text = "创建 logs 目录失败：" + error.Message;
                    return;
                }
                OpenFolder(logs, "日志目录");
                break;
            case "game":
                OpenFolder(_paths.GameDir, "游戏根目录");
                break;
        }
    }

    private void OpenFolder(string dir, string what)
    {
        if (Shell.OpenFolder(dir, out var diagnostics))
        {
            _log($"已打开{what}：{dir}");
            ShortcutsHintText.Text = $"已打开{what}：{dir}";
        }
        else
        {
            _log($"打开{what}失败：{dir}（{diagnostics}）");
            ShortcutsHintText.Text = $"打开{what}失败：{diagnostics}";
        }
    }

    // ===================== 导出 / 截图 / 服务器 / 皮肤 =====================

    private bool _subPagesAttached;

    /// <summary>四个子页第一次被打开时才挂数据（导出要读 export.json、截图要扫目录，启动时不做）。</summary>
    private void EnsureSubPages()
    {
        if (_subPagesAttached) return;
        _subPagesAttached = true;
        ExportPanel.Attach(_paths, _instance, _settings, _log, OnSubPageChanged);
        ScreenshotsPanel.Attach(_paths, _instance);
        ServersPanel.Attach(_paths, _instance, _log, OnSubPageChanged);
        SkinPanel.Attach(_paths, _instance, _log, OnSubPageChanged);
    }

    private void ShowSubPage(string tag)
    {
        EnsureSubPages();
        ExportPanel.IsVisible = tag == "export";
        ScreenshotsPanel.IsVisible = tag == "screenshots";
        ServersPanel.IsVisible = tag == "servers";
        SkinPanel.IsVisible = tag == "skin";

        switch (tag)
        {
            case "export":
                ExportPanel.Refresh();
                break;
            case "screenshots":
                ScreenshotsPanel.Refresh();
                break;
            case "servers":
                ServersPanel.Refresh();
                break;
            default:
                SkinPanel.Refresh();
                break;
        }
    }

    /// <summary>子页改了磁盘上的东西（导出勾选、servers.dat、皮肤）后刷新概览。</summary>
    private void OnSubPageChanged()
    {
        if (_section == "overview") LoadOverview();
    }

    // ===================== 小工具 =====================

    private static string NormalizeMode(string? mode) => mode switch
    {
        "fullscreen" => "fullscreen",
        "maximized" => "maximized",
        "launcher" => "launcher",
        "custom" => "custom",
        _ => "default"
    };

    private static string DescribeWindow(string mode, int width, int height) => mode switch
    {
        "fullscreen" => "全屏",
        "maximized" => "最大化",
        "launcher" => $"跟随启动器（{width} × {height}）",
        "custom" => $"自定义（{width} × {height}）",
        _ => $"默认（{width} × {height}）"
    };

    /// <summary>全局窗口模式不在 CmcSettings 里，直接读 settings.json 的 windowMode 键。</summary>
    private string GlobalWindowMode()
    {
        try
        {
            return SettingsStore.Open(_paths).Text("windowMode", "default");
        }
        catch (Exception)
        {
            return "default";
        }
    }

    private static int ClampMemory(int value) =>
        Math.Clamp(value, InstanceStore.MinMemoryMb, InstanceStore.MaxMemoryMb);

    private static bool TryParseSize(string? text, int min, int max, int fallback, out int value)
    {
        value = fallback;
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0) return true;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return false;
        value = Math.Clamp(parsed, min, max);
        return true;
    }

    /// <summary>
    /// 写参数字段时保留文件里原来的类型：旧版两种写法都有（数组 / 整串空格分隔），
    /// 原来是什么就写回什么，避免无意义的格式改动。
    /// </summary>
    private static void WriteArgs(JsonObject root, string key, string text)
    {
        var current = root[key];
        if (current is JsonArray)
        {
            var array = new JsonArray();
            foreach (var part in SplitArgs(text)) array.Add(part);
            root[key] = array;
            return;
        }

        if (text.Length == 0)
        {
            root[key] = null;
            return;
        }

        root[key] = text;
    }

    /// <summary>按空白切分参数（支持双引号包住带空格的值）。</summary>
    private static IEnumerable<string> SplitArgs(string text)
    {
        var buffer = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                }
                continue;
            }

            buffer.Append(ch);
        }

        if (buffer.Length > 0) yield return buffer.ToString();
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

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private static void SelectByTag(ComboBox box, string? tag)
    {
        if (box.ItemCount == 0) return;

        var index = 0;
        var found = -1;
        foreach (var item in box.Items)
        {
            if (found < 0 && item is ComboBoxItem ci &&
                string.Equals(ci.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                found = index;
            }
            index++;
        }

        box.SelectedIndex = found >= 0 ? found : 0;
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return false;

        var result = false;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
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
                    Foreground = ThemeStore.Brush("TextSoftBrush", "#C7D3E2")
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

        await dialog.ShowDialog(owner);
        return result;
    }
}
