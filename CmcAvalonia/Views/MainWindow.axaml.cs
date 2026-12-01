using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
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
using CmcAvalonia.Core.Auth;

namespace CmcAvalonia.Views;

public partial class MainWindow : Window
{
    private readonly CmcPaths _paths;
    private CmcSettings _settings;
    private AccountStore _accounts;
    private InstanceInfo? _selected;
    private readonly MinecraftLauncher _launcher;
    private readonly GameLog _gameLog;
    private bool _launching;

    private List<ModEntry> _mods = new();
    private string _modFilter = string.Empty;
    private bool _modsLoading;
    private string _modsVersionId = string.Empty;

    /// <summary>日志区最多保留的字符数（超出后只留最后一段）。</summary>
    private const int MaxLogChars = 200_000;

    private readonly object _logGate = new();
    private readonly List<string> _logPending = new();
    private bool _logFlushScheduled;

    public MainWindow()
    {
        InitializeComponent();
        _paths = CmcPaths.Resolve(Environment.GetCommandLineArgs());
        _settings = CmcSettings.Load(_paths);
        _accounts = AccountStore.Open(_paths, AppendLog);
        _gameLog = GameLog.For(_paths);
        _launcher = new MinecraftLauncher(_paths, AppendLog);
        RootText.Text = $"数据目录：{_paths.Root}";
        AppendLog("进程上下文：" + ProcessContext.Describe());
        RefreshAccountDisplay();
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
        MemoryText.Text = $"{LaunchOptions.Load(_paths, _selected).MemoryMb} MB";

        RefreshAccountDisplay();

        LaunchButton.IsEnabled = true;
        StatusText.Text = java is null ? "缺少 Java，无法启动" : "准备就绪";
        if (java is null) LaunchButton.IsEnabled = false;

        _ = LoadModsAsync(_selected);
    }

    private async void OnLaunch(object? sender, RoutedEventArgs e)
    {
        if (_selected is null || _launching) return;
        if (_launcher.FindJava(_selected, _settings) is null) return;

        var instance = _selected;
        var settings = _settings;
        var account = _accounts.Current;
        var started = false;

        _launching = true;
        LaunchButton.IsEnabled = false;
        LaunchButton.Content = "启动中…";
        StatusText.Text = "启动中…";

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
                StatusText.Text = "微软登录已失效，请到「账户 → 正版」重新登录";
                ShowPage("accounts");
                _launching = false;
                LaunchButton.Content = "启动游戏";
                LaunchButton.IsEnabled = true;
                return;
            }
            catch (Exception error)
            {
                AppendLog("微软登录续期失败（继续使用上次保存的令牌）：" + error.Message);
            }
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
                StatusText.Text = "皮肤站登录已失效，请重新登录";
                ShowPage("accounts");
                _launching = false;
                LaunchButton.Content = "启动游戏";
                LaunchButton.IsEnabled = true;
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
        }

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
            var result = await Task.Run(() => _launcher.Launch(
                instance, settings, options,
                () =>
                {
                    started = true;
                    // 启动后动作（隐藏/最小化）延迟 900ms 执行，让用户看到「启动中…」
                    Dispatcher.UIThread.Post(() => _ = ApplyVisibilityAfterStartAsync(plan));
                }));

            StatusText.Text = result.Summary;
            AppendLog($"启动结果: {result.Summary}（运行 {result.Seconds:0.0} 秒）");
        }
        catch (Exception error)
        {
            AppendLog("启动失败：" + error.Message);
            StatusText.Text = "启动失败";
        }
        finally
        {
            _launching = false;
            LaunchButton.Content = "启动游戏";
            LaunchButton.IsEnabled = true;
            if (started)
            {
                ApplyVisibilityAfterExit(plan);
            }
        }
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

    private void OnNavAccounts(object? sender, RoutedEventArgs e) => ShowPage("accounts");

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
        NavAccounts.Classes.Set("active", page == "accounts");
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
            "accounts" => new Pages.AccountsPage(_paths, AppendLog, OnAccountsChanged),
            "settings" => new Pages.SettingsPage(_paths, _settings, AppendLog, () => { _settings = CmcSettings.Load(_paths); LoadVersions(); }),
            "download" => new Pages.ComingSoonPage("下载中心", "原版/加载器安装与资源下载正在实现中。"),
            "more" => new Pages.ComingSoonPage("更多", "帮助、关于、文件夹工具正在实现中。"),
            _ => new Pages.ComingSoonPage("页面", "未知页面。")
        };

        _pageCache[page] = created;
        return created;
    }

    /// <summary>刷新概览卡里的「账户」行（名称 · 类型中文名）。</summary>
    private void RefreshAccountDisplay()
    {
        var account = _accounts.Current;
        AccountText.Text = account is null
            ? "未登录（离线名将用 Player）"
            : $"{account.DisplayName} · {AccountTypes.Label(account.Type)}";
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
        // 1) 先落盘：GameLog 内部有锁，任何线程都能直接写，界面忙时日志文件不会落后。
        _gameLog.Write(line);

        // 2) 界面显示走「攒一批再一次性刷」：MC 启动瞬间每秒几百行，
        //    逐行给 TextBox.Text 赋值会反复重排整段文本（实测会拖到 14 行/秒），必须批处理。
        lock (_logGate)
        {
            _logPending.Add(line);
            if (_logFlushScheduled) return;
            _logFlushScheduled = true;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            FlushLog();
        }
        else
        {
            Dispatcher.UIThread.Post(FlushLog);
        }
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

        var stamp = DateTime.Now.ToString("HH:mm:ss");
        var builder = new StringBuilder();
        var existing = LogBox.Text ?? string.Empty;
        if (existing.Length > 0 && existing.Length <= MaxLogChars) builder.Append(existing);
        foreach (var item in batch)
        {
            builder.Append('[').Append(stamp).Append("] ").Append(item).Append('\n');
        }

        var text = builder.ToString();
        if (text.Length > MaxLogChars)
        {
            // 超长时保留最后一段，并尽量从换行处开始，避免半行
            var cut = text.Length - MaxLogChars;
            var newline = text.IndexOf('\n', cut);
            text = newline >= 0 ? text[(newline + 1)..] : text[cut..];
        }

        LogBox.Text = text;
        LogBox.CaretIndex = text.Length;

        var more = false;
        lock (_logGate)
        {
            more = _logPending.Count > 0;
            _logFlushScheduled = more;
        }

        // 还有积压就再排一次，让出事件循环，避免 UI 线程被刷日志独占
        if (more) Dispatcher.UIThread.Post(FlushLog);
    }
}
