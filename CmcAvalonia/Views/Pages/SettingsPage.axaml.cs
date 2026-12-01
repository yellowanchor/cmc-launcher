using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using CmcAvalonia.Core;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 设置页：左侧分组 + 右侧单列卡片。
/// 数据读写全部走 <see cref="SettingsStore"/>，与 Electron 旧版共用同一份 CMC/settings.json；
/// 保存时只改本页负责的键，文件里其它未知键原样保留。
/// </summary>
public partial class SettingsPage : UserControl, ILauncherPage
{
    // 与 AppStyles 里一致的主色，用于状态文字
    private static readonly IBrush OkBrush = new SolidColorBrush(Color.Parse("#3DD68C"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#F87171"));

    // 左侧分组标签，顺序必须与 _navButtons/_cards 一致
    private static readonly string[] NavTags = { "start", "java", "window", "download", "community", "network", "ai" };

    private readonly CmcPaths _paths;
    private readonly CmcSettings _settings;
    private readonly Action<string> _log;
    private readonly Action _onSaved;
    private readonly SettingsStore _store;

    private readonly List<Button> _navButtons = new();
    private readonly List<Border> _cards = new();
    private readonly List<string> _warnings = new();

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

        InitializePage();
    }

    /// <summary>两个构造函数共用的初始化：绑定左栏分组、显示第一组、读入当前配置。</summary>
    private void InitializePage()
    {
        _navButtons.AddRange(new[] { NavStart, NavJava, NavWindow, NavDownload, NavCommunity, NavNetwork, NavAi });
        _cards.AddRange(new[] { CardStart, CardJava, CardWindow, CardDownload, CardCommunity, CardNetwork, CardAi });

        ConfigPathText.Text = "配置文件：" + _store.FilePath;
        ShowSection("start");
        LoadValues();
        LoadAiValues();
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

        // 背景图：settings 里存文件名，文件实际在 CMC/background/
        var backgroundName = _store.Text("backgroundImage", "");
        UpdateBackgroundName(backgroundName);

        // 启动器窗口模式：新键优先，没有就回到旧版同名键
        var launcherMode = _store.Text("launcherWindowMode", "");
        if (string.IsNullOrWhiteSpace(launcherMode)) launcherMode = _store.Text("windowMode", "default");
        SelectByTag(LauncherWindowModeBox, launcherMode);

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

    // ===================== 启动器背景 =====================
    //
    // 选图后**立刻**写盘并通知主窗口重绘，不等「保存设置」按钮：
    // 背景图是所见即所得的东西，让用户点两次保存很容易忘。

    private void UpdateBackgroundName(string? fileName)
    {
        BackgroundNameText.Text = string.IsNullOrWhiteSpace(fileName) ? "未设置" : fileName;
    }

    private async void OnPickBackground(object? sender, RoutedEventArgs e)
    {
        // 系统文件对话框在 Low IL 下不可用，用内置的「粘贴路径」窗口
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            SetStatus("选图失败：找不到主窗口", false);
            return;
        }

        System.Threading.Tasks.Task<string?> pickTask;
        try
        {
            pickTask = BackgroundImage.PromptPathAsync(
            owner,
            "选择启动器背景",
            "把图片的完整路径粘贴进来（资源管理器中 Shift+右键 → 复制文件地址）。\n" +
            "支持 png / jpg / webp / bmp / gif；图片会被复制到 CMC/background/。");
        }
        catch (Exception pickError)
        {
            _log("[设置] 打开选图窗口失败：" + pickError.Message);
            SetStatus("打开选图窗口失败：" + pickError.Message, false);
            return;
        }

        var picked = await pickTask;

        if (string.IsNullOrWhiteSpace(picked)) return;

        var (fileName, error) = BackgroundImage.Import(_paths, picked);
        if (fileName is null)
        {
            SetStatus(error ?? "选图失败", false);
            _log("[设置] 背景图导入失败：" + error);
            return;
        }

        try
        {
            _store.Save(root => root["backgroundImage"] = fileName);
            UpdateBackgroundName(fileName);
            SetStatus("背景图已更新：" + fileName, true);
            _log("[设置] 背景图：" + fileName);
            _onSaved();               // 主窗口立刻换背景
        }
        catch (Exception ex)
        {
            SetStatus("保存背景图设置失败：" + ex.Message, false);
        }
    }

    private void OnClearBackground(object? sender, RoutedEventArgs e)
    {
        var current = _store.Text("backgroundImage", "");
        try
        {
            BackgroundImage.Delete(_paths, current);
            _store.Save(root => root["backgroundImage"] = (JsonNode?)null);
            UpdateBackgroundName(string.Empty);
            SetStatus("已清除背景图，恢复纯色背景。", true);
            _log("[设置] 已清除背景图");
            _onSaved();
        }
        catch (Exception ex)
        {
            SetStatus("清除背景图失败：" + ex.Message, false);
        }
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
            });

            string message = "设置已保存到 CMC/settings.json。";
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
        StatusText.Foreground = ok ? OkBrush : ErrorBrush;
    }
}
