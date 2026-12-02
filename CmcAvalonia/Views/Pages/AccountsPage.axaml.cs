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
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CmcAvalonia.Core.Auth;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Theming;

namespace CmcAvalonia.Views.Pages;

public partial class AccountsPage : UserControl, ILauncherPage
{
    private static IBrush OfflineBrush => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush MsaBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush AuthlibBrush => ThemeStore.Brush("WarningBrush", "#F2A65A");
    private static IBrush MutedBrush => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush ErrorBrush => ThemeStore.Brush("DangerBrush", "#F87171");
    private static IBrush OkBrush => ThemeStore.Brush("TerminalTextBrush", "#9FE8C0");

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly Action _changed;
    private AccountStore _store;
    private string _tab = "";
    private bool _hasShownTab;
    private bool _authlibBusy;
    private bool _msaBusy;
    private CancellationTokenSource? _msaCts;

    public AccountsPage()
        : this(CmcPaths.Resolve(Array.Empty<string>()), _ => { }, () => { })
    {
    }

    public AccountsPage(CmcPaths paths, Action<string> log, Action changed)
    {
        _paths = paths;
        _log = log;
        _changed = changed;
        _store = AccountStore.Open(paths, log);
        InitializeComponent();

        ClientIdBox.Text = SettingsStore.Open(paths).Text("msClientId");
        ReloadAccounts();

        var current = _store.Current;
        ShowTab(current is null ? AccountTypes.Offline : current.Type);
    }

    public void OnActivated()
    {
        _store = AccountStore.Open(_paths, _log);
        var clientId = SettingsStore.Open(_paths).Text("msClientId");
        if (!ClientIdBox.IsFocused) ClientIdBox.Text = clientId;
        ReloadAccounts();
        if (!_hasShownTab)
        {
            var current = _store.Current;
            ShowTab(current is null ? AccountTypes.Offline : current.Type);
        }

        // 头像可能还没拉过（或已过 24h 缓存），进页面时后台补一次；拉完再刷新列表
        _ = WarmSkinsAsync();
    }

    /// <summary>后台拉取皮肤站 / 正版头像；内部有 24h 缓存与 8s 超时，失败只记日志不打扰用户。</summary>
    private async Task WarmSkinsAsync()
    {
        try
        {
            var entries = _store.Snapshot().All;
            var fetched = await Task.Run(() => SkinCache.WarmAsync(_paths, entries, _log));
            if (fetched <= 0) return;
            await Dispatcher.UIThread.InvokeAsync(ReloadAccounts);
        }
        catch (Exception error)
        {
            _log("皮肤预热失败：" + error.Message);
        }
    }

    // ---------------- 页签 ----------------

    private void OnTabMsa(object? sender, RoutedEventArgs e) => ShowTab(AccountTypes.Msa);
    private void OnTabOffline(object? sender, RoutedEventArgs e) => ShowTab(AccountTypes.Offline);
    private void OnTabAuthlib(object? sender, RoutedEventArgs e) => ShowTab(AccountTypes.Authlib);

    private void ShowTab(string tab)
    {
        _tab = AccountTypes.Normalize(tab);
        _hasShownTab = true;
        MsaScroll.IsVisible = _tab == AccountTypes.Msa;
        OfflineScroll.IsVisible = _tab == AccountTypes.Offline;
        AuthlibScroll.IsVisible = _tab == AccountTypes.Authlib;
        TabMsa.Classes.Set("active", _tab == AccountTypes.Msa);
        TabOffline.Classes.Set("active", _tab == AccountTypes.Offline);
        TabAuthlib.Classes.Set("active", _tab == AccountTypes.Authlib);
    }

    // ---------------- 数据刷新 ----------------

    private void ReloadAccounts()
    {
        var snapshot = _store.Snapshot();
        UpdateCurrentCard(snapshot.Current);

        var offlineRows = snapshot.Offline.Select(a => new AccountRow(_paths, a)).ToList();
        var msaRows = snapshot.Msa.Select(a => new AccountRow(_paths, a)).ToList();
        var authlibRows = snapshot.Authlib.Select(a => new AccountRow(_paths, a)).ToList();

        OfflineList.ItemsSource = offlineRows;
        MsaList.ItemsSource = msaRows;
        AuthlibList.ItemsSource = authlibRows;
        OfflineEmpty.IsVisible = offlineRows.Count == 0;
        MsaEmpty.IsVisible = msaRows.Count == 0;
        AuthlibEmpty.IsVisible = authlibRows.Count == 0;
        OfflineCount.Text = $"{offlineRows.Count} 个";
        MsaCount.Text = $"{msaRows.Count} 个";
        AuthlibCount.Text = $"{authlibRows.Count} 个";

        var servers = new List<string> { YggdrasilAuth.DefaultServer };
        foreach (var account in snapshot.Authlib)
        {
            if (account.ServerUrl.Length > 0 &&
                !servers.Contains(account.ServerUrl, StringComparer.OrdinalIgnoreCase))
            {
                servers.Add(account.ServerUrl);
            }
        }
        ServerHistoryBox.ItemsSource = servers;
    }

    private void UpdateCurrentCard(AccountEntry? current)
    {
        if (current is null)
        {
            CurrentName.Text = "未登录";
            CurrentTypeText.Text = "未选择";
            CurrentTypeText.Foreground = MutedBrush;
            CurrentUuid.Text = "请先添加离线账户，或登录皮肤站 / 微软账户。";
            CurrentInitial.Text = "?";
            CurrentAvatarImage.Source = null;
            CurrentAvatarImage.IsVisible = false;
            CurrentAvatar.Background = ThemeStore.Brush("Ink700Brush", "#263443");
            SwitchCurrentButton.IsEnabled = false;
            return;
        }

        CurrentName.Text = current.DisplayName;
        CurrentTypeText.Text = AccountTypes.Label(current.Type);
        CurrentTypeText.Foreground = BrushFor(current.Type);
        CurrentUuid.Text = current.Type == AccountTypes.Authlib
            ? $"{current.ServerUrl} · UUID {current.Uuid}"
            : $"UUID {current.Uuid}";

        // 64×64 头像：和概览卡 / 切换面板同一个 SkinCache，账号一切换立刻换图
        var head = SkinCache.Head(_paths, current, 64);
        CurrentAvatarImage.Source = head;
        CurrentAvatarImage.IsVisible = head is not null;
        if (head is not null)
        {
            CurrentInitial.Text = string.Empty;
            CurrentAvatar.Background = ThemeStore.Brush("Ink800Brush", "#111B26");
        }
        else
        {
            CurrentInitial.Text = InitialOf(current.DisplayName);
            CurrentAvatar.Background = BrushFor(current.Type);
        }

        SwitchCurrentButton.IsEnabled = _store.Accounts.Count > 1;
    }

    // ---------------- 当前账户 / 切换 ----------------

    private void OnSwitchCurrent(object? sender, RoutedEventArgs e)
    {
        var accounts = _store.Snapshot().All;
        if (accounts.Count == 0)
        {
            SetTabStatus("还没有任何账户，请先添加或登录。", error: true);
            return;
        }

        var panel = new StackPanel { Spacing = 4, Width = 280 };
        panel.Children.Add(new TextBlock
        {
            Text = "选择账户",
            FontSize = 12,
            Foreground = MutedBrush,
            Margin = new Thickness(8, 4, 8, 6),
        });

        var flyout = new Flyout { Content = panel };
        foreach (var account in accounts)
        {
            var button = new Button
            {
                Content = $"{account.DisplayName}  ·  {AccountTypes.Label(account.Type)}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Classes = { "ghost" },
            };
            var captured = account;
            button.Click += (_, _) =>
            {
                try
                {
                    _store.Select(captured);
                    ReloadAccounts();
                    _changed();
                    SetTabStatus($"已切换到 {captured.DisplayName}");
                    _log($"切换账户：{captured.DisplayName}（{AccountTypes.Label(captured.Type)}）");
                }
                catch (Exception error)
                {
                    SetTabStatus("切换失败：" + error.Message, error: true);
                }
                flyout.Hide();
            };
            panel.Children.Add(button);
        }
        flyout.ShowAt(SwitchCurrentButton);
    }

    private void OnSelectRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRow row }) return;
        try
        {
            _store.Select(row.Entry);
            ReloadAccounts();
            _changed();
            SetTabStatus($"已切换到 {row.Name}");
            _log($"切换账户：{row.Name}（{AccountTypes.Label(row.Entry.Type)}）");
        }
        catch (Exception error)
        {
            SetTabStatus("切换失败：" + error.Message, error: true);
        }
    }

    private async void OnRenameRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRow row }) return;
        if (row.Entry.Type != AccountTypes.Offline) return;

        var value = await PromptAsync("修改离线账户名",
            $"为「{row.Name}」输入新名字（3–16 位字母、数字或下划线）。改名后会重新计算离线 UUID。",
            row.Name);
        if (value is null) return;

        try
        {
            _store.Rename(row.Entry, value);
            ReloadAccounts();
            _changed();
            _log($"离线账户改名：{row.Name} → {value.Trim()}");
            SetTabStatus($"已改名为 {value.Trim()}，UUID 已重新计算。");
        }
        catch (AccountException error)
        {
            OfflineStatus.Text = error.Message;
            OfflineStatus.Foreground = ErrorBrush;
        }
        catch (Exception error)
        {
            OfflineStatus.Text = "改名失败：" + error.Message;
            OfflineStatus.Foreground = ErrorBrush;
        }
    }

    private async void OnReloginRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRow row }) return;
        if (row.Entry.Type == AccountTypes.Msa)
        {
            ShowTab(AccountTypes.Msa);
            await StartMsaLoginAsync();
            return;
        }
        if (row.Entry.Type == AccountTypes.Authlib)
        {
            ShowTab(AccountTypes.Authlib);
            ServerBox.Text = row.Entry.ServerUrl.Length > 0 ? row.Entry.ServerUrl : YggdrasilAuth.DefaultServer;
            AuthlibUserBox.Text = row.Entry.Name;
            AuthlibPasswordBox.Text = "";
            AuthlibStatus.Text = "请重新输入密码后点「登录」。";
            AuthlibStatus.Foreground = MutedBrush;
            AuthlibPasswordBox.Focus();
        }
    }

    private async void OnDeleteRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRow row }) return;
        var label = AccountTypes.Label(row.Entry.Type);
        var confirmed = await ConfirmAsync("删除账户",
            $"确定删除「{row.Name}」（{label}）？\n\n只删除本地的账户记录，不会影响皮肤站 / 微软服务器上的账号。");
        if (!confirmed) return;

        try
        {
            var name = row.Name;
            _store.Remove(row.Entry);
            ReloadAccounts();
            _changed();
            _log($"已删除账户：{name}（{label}）");
            SetTabStatus($"已删除 {name}");
        }
        catch (Exception error)
        {
            SetTabStatus("删除失败：" + error.Message, error: true);
        }
    }

    // ---------------- 离线 ----------------

    private void OnAddOffline(object? sender, RoutedEventArgs e)
    {
        try
        {
            var entry = _store.AddOffline(OfflineNameBox.Text ?? "");
            OfflineNameBox.Text = "";
            OfflineStatus.Foreground = OkBrush;
            OfflineStatus.Text = $"已添加并切换到 {entry.Name}。";
            _log($"添加离线账户：{entry.Name}（{entry.Uuid}）");
            ReloadAccounts();
            _changed();
        }
        catch (AccountException error)
        {
            OfflineStatus.Foreground = ErrorBrush;
            OfflineStatus.Text = error.Message;
        }
        catch (Exception error)
        {
            OfflineStatus.Foreground = ErrorBrush;
            OfflineStatus.Text = "添加失败：" + error.Message;
        }
    }

    // ---------------- 皮肤站 ----------------

    private async void OnAuthlibLogin(object? sender, RoutedEventArgs e)
    {
        await LoginAuthlibAsync();
    }

    private async Task LoginAuthlibAsync()
    {
        if (_authlibBusy) return;
        _authlibBusy = true;
        AuthlibLoginButton.IsEnabled = false;
        AuthlibStatus.Foreground = MutedBrush;
        AuthlibStatus.Text = "正在登录皮肤站…";
        try
        {
            var session = await YggdrasilAuth.AuthenticateAsync(
                ServerBox.Text ?? "",
                AuthlibUserBox.Text ?? "",
                AuthlibPasswordBox.Text ?? "",
                _log);
            ServerBox.Text = session.ServerUrl;
            _store.UpsertAuthlib(
                session.ServerUrl,
                session.AccessToken,
                session.ClientToken,
                session.ProfileId,
                session.ProfileName);
            AuthlibPasswordBox.Text = "";
            AuthlibStatus.Foreground = OkBrush;
            AuthlibStatus.Text = $"登录成功：{session.ProfileName}（已设为当前账户）";
            _log($"皮肤站登录成功：{session.ProfileName} @ {session.ServerUrl}");
            ReloadAccounts();
            _changed();
        }
        catch (YggdrasilAuthException error)
        {
            // 直接把服务端 errorMessage 原文展示给用户。
            AuthlibStatus.Foreground = ErrorBrush;
            AuthlibStatus.Text = error.Message;
            _log("皮肤站登录失败：" + error.Message);
        }
        catch (Exception error)
        {
            AuthlibStatus.Foreground = ErrorBrush;
            AuthlibStatus.Text = "皮肤站登录失败：" + error.Message;
            _log("皮肤站登录失败：" + error.Message);
        }
        finally
        {
            AuthlibLoginButton.IsEnabled = true;
            _authlibBusy = false;
        }
    }

    private void OnServerHistoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ServerHistoryBox.SelectedItem is string server)
        {
            ServerBox.Text = server;
            ServerHistoryBox.SelectedItem = null;
        }
    }

    // ---------------- 微软 ----------------

    private void OnSaveClientId(object? sender, RoutedEventArgs e)
    {
        var clientId = (ClientIdBox.Text ?? "").Trim();
        try
        {
            var store = SettingsStore.Open(_paths);
            store.Save(root => root["msClientId"] = clientId);
            MsaStatus.Foreground = OkBrush;
            MsaStatus.Text = clientId.Length == 0
                ? "已清空 msClientId。没有客户端 ID 无法登录微软账户。"
                : "客户端 ID 已保存到 settings.json 的 msClientId。";
            _log(clientId.Length == 0 ? "已清空 msClientId" : $"已保存 msClientId：{clientId}");
        }
        catch (Exception error)
        {
            MsaStatus.Foreground = ErrorBrush;
            MsaStatus.Text = "保存客户端 ID 失败：" + error.Message;
        }
    }

    private async void OnStartMsaLogin(object? sender, RoutedEventArgs e)
    {
        await StartMsaLoginAsync();
    }

    private async Task StartMsaLoginAsync()
    {
        if (_msaBusy) return;
        var clientId = (ClientIdBox.Text ?? "").Trim();
        if (clientId.Length == 0)
        {
            MsaStatus.Foreground = MutedBrush;
            MsaStatus.Text =
                "还没有填写微软客户端 ID，所以现在不能登录。\n" +
                "请到 Azure 门户（portal.azure.com）→「应用注册」→ 新注册，\n" +
                "账户类型选「个人 Microsoft 账户」，平台选「移动和桌面应用」，重定向 URI 不用填；\n" +
                "创建后把「应用程序(客户端) ID」填到上面的输入框并点「保存」。";
            _log("微软登录：clientId 为空，已显示配置说明");
            return;
        }

        _msaBusy = true;
        _msaCts = new CancellationTokenSource();
        StartMsaButton.IsEnabled = false;
        CancelMsaButton.IsVisible = true;
        DeviceCodeCard.IsVisible = false;
        MsaStatus.Foreground = MutedBrush;
        MsaStatus.Text = "正在向微软请求设备码…";
        try
        {
            var session = await MsaAuth.LoginInteractiveAsync(clientId, info =>
            {
                DeviceCodeCard.IsVisible = true;
                DeviceCodeUri.Text = info.VerificationUri;
                DeviceCodeText.Text = info.UserCode;
                DeviceCodeHint.Text = "等待授权…（请勿关闭启动器）";
                MsaStatus.Text = $"请在 {info.VerificationUri} 输入代码 {info.UserCode}";
            }, _log, _msaCts.Token);

            _store.UpsertMsa(
                session.ProfileId,
                session.Name,
                session.Token.RefreshToken,
                session.MinecraftAccessToken,
                session.ExpiresAt,
                session.Xuid);
            MsaStatus.Foreground = OkBrush;
            MsaStatus.Text = $"登录成功：{session.Name}（已设为当前账户）";
            DeviceCodeCard.IsVisible = false;
            _log($"微软登录成功：{session.Name}（{session.Uuid}）");
            ReloadAccounts();
            _changed();
        }
        catch (OperationCanceledException)
        {
            MsaStatus.Foreground = MutedBrush;
            MsaStatus.Text = "已取消微软登录。";
            _log("微软登录：用户取消");
        }
        catch (MsaAuthException error)
        {
            MsaStatus.Foreground = ErrorBrush;
            MsaStatus.Text = error.Message;
            _log("微软登录失败：" + error.Message);
        }
        catch (Exception error)
        {
            MsaStatus.Foreground = ErrorBrush;
            MsaStatus.Text = "微软登录失败：" + error.Message;
            _log("微软登录失败：" + error.Message);
        }
        finally
        {
            _msaCts?.Dispose();
            _msaCts = null;
            _msaBusy = false;
            StartMsaButton.IsEnabled = true;
            CancelMsaButton.IsVisible = false;
            DeviceCodeHint.Text = "等待授权…";
        }
    }

    private void OnCancelMsaLogin(object? sender, RoutedEventArgs e)
    {
        _msaCts?.Cancel();
        MsaStatus.Text = "正在取消…";
    }

    // ---------------- helpers ----------------

    private void SetTabStatus(string text, bool error = false)
    {
        var target = _tab switch
        {
            AccountTypes.Msa => MsaStatus,
            AccountTypes.Authlib => AuthlibStatus,
            _ => OfflineStatus,
        };
        target.Foreground = error ? ErrorBrush : OkBrush;
        target.Text = text;
    }

    internal static string InitialOf(string? name)
    {
        var value = (name ?? "").Trim();
        return value.Length == 0 ? "?" : value[..1].ToUpperInvariant();
    }

    internal static IBrush BrushFor(string? type) => AccountTypes.Normalize(type) switch
    {
        AccountTypes.Msa => MsaBrush,
        AccountTypes.Authlib => AuthlibBrush,
        _ => OfflineBrush,
    };

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var result = false;
        var owner = TopLevel.GetTopLevel(this) as Window;
        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
            ShowInTaskbar = false,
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
                    Foreground = ThemeStore.Brush("TextSoftBrush", "#C7D3E2"),
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, confirmButton },
                },
            },
        };

        if (owner is not null) await dialog.ShowDialog(owner);
        else dialog.Show();
        return result;
    }

    private async Task<string?> PromptAsync(string title, string message, string initial)
    {
        string? result = null;
        var owner = TopLevel.GetTopLevel(this) as Window;
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
            ShowInTaskbar = false,
        };

        var box = new TextBox
        {
            Text = initial,
            MaxLength = 16,
            Classes = { "field" },
        };
        var confirmButton = new Button { Content = "确定", Classes = { "primary" } };
        var cancelButton = new Button { Content = "取消", Classes = { "ghost" } };
        void Accept()
        {
            result = box.Text;
            dialog.Close();
        }
        confirmButton.Click += (_, _) => Accept();
        cancelButton.Click += (_, _) => dialog.Close();
        box.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) Accept();
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeStore.Brush("TextSoftBrush", "#C7D3E2"),
                },
                box,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, confirmButton },
                },
            },
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        if (owner is not null) await dialog.ShowDialog(owner);
        else dialog.Show();
        return result;
    }
}

/// <summary>账户列表绑定模型（只读，供 ItemsControl 使用）。</summary>
public sealed class AccountRow
{
    private readonly CmcPaths _paths;

    public AccountRow(CmcPaths paths, AccountEntry entry)
    {
        _paths = paths;
        Entry = entry;
    }

    public AccountEntry Entry { get; }
    public string Name => Entry.DisplayName;
    public string Initial => AccountsPage.InitialOf(Entry.DisplayName);
    public IBrush AvatarBrush => AccountsPage.BrushFor(Entry.Type);

    /// <summary>32×32 皮肤头像；没有皮肤文件时回退内置 Steve/Alex，与概览卡 / 切换面板同源。</summary>
    public Bitmap? Head => SkinCache.Head(_paths, Entry);

    public bool IsCurrent => Entry.IsCurrent;
    public bool ShowSwitch => !IsCurrent;
    public bool ShowRename => Entry.Type == AccountTypes.Offline;
    public bool ShowRelogin => Entry.Type != AccountTypes.Offline;

    public string Meta => Entry.Type switch
    {
        AccountTypes.Msa => $"微软正版 · UUID {Entry.Uuid}",
        AccountTypes.Authlib => $"皮肤站 · {Entry.ServerUrl}",
        _ => $"离线 · UUID {Entry.Uuid}",
    };
}
