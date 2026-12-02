using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using CmcAvalonia.Core;

namespace CmcAvalonia.Views;

/// <summary>
/// 主窗口的「无边框外壳」与「概览页账户切换」两块逻辑（partial 拆分，避免 MainWindow.axaml.cs 继续膨胀）。
///
/// 外壳：SystemDecorations=None 之后 Windows 既不画标题栏也不画强调色边框，代价是丢掉了系统缩放边，
/// 所以这里做三件事：
/// 1. 顶栏空白处 PointerPressed → BeginMoveDrag，双击 → 最大化/还原；
/// 2. 8 条贴边的透明 Border → BeginResizeDrag(WindowEdge)，恢复四边 + 四角缩放；
/// 3. 按 WindowState 维护圆角：正常态 14px、最大化 0px（最大化时窗口贴满工作区，圆角会在屏幕边上留缺口）。
///
/// 账户面板：读 AccountStore.Snapshot()，按 正版/离线/皮肤站 三页签列出账户；
/// 头像从 CMC/skins/&lt;id&gt;.png 取 (8,8,8,8) 那块脸放大到 32×32（最近邻，保持像素风），
/// 没有皮肤文件就退回内置 Steve/Alex。点一行 → AccountStore.Select → 复用 OnAccountsChanged 刷新顶部账户行。
/// </summary>
public partial class MainWindow
{
    private const double ShellCornerRadius = 14;

    private readonly List<Border> _resizeHandles = new();
    private readonly Dictionary<string, Bitmap?> _headCache = new();
    private string _accountTab = AccountTypes.Offline;
    private bool _accountTabChosen;
    private bool _chromeReady;
    private double _shellRadius = ShellCornerRadius;

    /// <summary>启动时恢复窗口位置：句柄可能要到 Show 之后才生效，所以在 Opened 里补一次。</summary>
    private PixelPoint? _pendingPosition;

    /// <summary>构造函数末尾调用：接好外壳交互、初始化账户面板。此时 ApplyWindowMode 已跑过（CanResize/WindowState 都定了）。</summary>
    private void InitializeChrome()
    {
        _resizeHandles.AddRange(new[]
        {
            ResizeNorth, ResizeSouth, ResizeWest, ResizeEast,
            ResizeNorthWest, ResizeNorthEast, ResizeSouthWest, ResizeSouthEast,
        });

        ResizeNorth.Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        ResizeSouth.Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        ResizeWest.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        ResizeEast.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        ResizeNorthWest.Cursor = new Cursor(StandardCursorType.TopLeftCorner);
        ResizeNorthEast.Cursor = new Cursor(StandardCursorType.TopRightCorner);
        ResizeSouthWest.Cursor = new Cursor(StandardCursorType.BottomLeftCorner);
        ResizeSouthEast.Cursor = new Cursor(StandardCursorType.BottomRightCorner);

        ApplyShellShape();
        SizeChanged += (_, _) => UpdateShellClip();
        PropertyChanged += OnShellPropertyChanged;
        Opened += (_, _) =>
        {
            if (_pendingPosition is PixelPoint remembered) Position = remembered;
            else if (WindowState == WindowState.Normal) CenterOnPrimaryScreen();
            UpdateShellClip();
        };

        _chromeReady = true;
        RefreshAccountList();
    }

    private void OnShellPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty) ApplyShellShape();
    }

    /// <summary>
    /// 把窗口摆到主屏工作区正中。
    /// 注意 Avalonia 的 Screen.WorkingArea 是「按 DPI 放大过的坐标」（2560×1380 = 2048×1104 × 1.25），
    /// 而 Window.Position 是真实像素，所以要先 / Scaling 换算，否则窗口会偏向右下、压到任务栏下面。
    /// （CenterScreen 自己算的时候就是踩了这个坑，所以这里不用它。）
    /// </summary>
    private void CenterOnPrimaryScreen()
    {
        var screen = Screens.Primary;
        if (screen is null) return;

        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);
        var area = PhysicalArea(screen);

        Position = new PixelPoint(
            (int)Math.Round(area.X + Math.Max(0, (area.Width - width) / 2)),
            (int)Math.Round(area.Y + Math.Max(0, (area.Height - height) / 2)));
    }

    /// <summary>把 Screen.WorkingArea（DPI 放大过的坐标）换算成真实像素矩形。</summary>
    private static Rect PhysicalArea(Screen screen)
    {
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var area = screen.WorkingArea;
        return new Rect(area.X / scale, area.Y / scale, area.Width / scale, area.Height / scale);
    }

    /// <summary>记住的窗口位置是否还落在某块屏幕的工作区里（按真实像素比较，防止换屏后窗口飞出去）。</summary>
    private bool IsPositionOnScreen(PixelPoint position)
    {
        var width = Width;
        var height = Height;
        foreach (var screen in Screens.All)
        {
            var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
            var target = new Rect(position.X, position.Y, width * scale, height * scale);
            if (PhysicalArea(screen).Intersects(target)) return true;
        }
        return false;
    }

    /// <summary>窗口状态变化后重排圆角 / 描边 / 缩放热区。</summary>
    private void ApplyShellShape()
    {
        var maximized = WindowState == WindowState.Maximized;
        _shellRadius = maximized ? 0 : ShellCornerRadius;

        WindowFrame.CornerRadius = new CornerRadius(_shellRadius);
        WindowOutline.CornerRadius = new CornerRadius(_shellRadius);
        // 最大化时不画描边：否则屏幕四边会出现一条 1px 线，跟「去掉蓝框」的诉求打架
        WindowOutline.IsVisible = !maximized;

        var resizable = !maximized && CanResize;
        foreach (var handle in _resizeHandles) handle.IsVisible = resizable;

        UpdateShellClip();
    }

    /// <summary>把 WindowFrame 裁成圆角矩形：Border 的 CornerRadius 只影响自身背景，不会裁子元素，必须自己给 Clip。</summary>
    private void UpdateShellClip()
    {
        var size = WindowFrame.Bounds.Size;
        if (_shellRadius <= 0 || size.Width < 1 || size.Height < 1)
        {
            WindowFrame.Clip = null;
            return;
        }

        WindowFrame.Clip = new RectangleGeometry(new Rect(size), _shellRadius, _shellRadius);
    }

    // ---------- 顶栏：拖动 / 双击最大化 ----------

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled) return;

        // 顶栏里的按钮自己不参与拖动（按钮的事件一般已被标记 Handled，这里再防一层）
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        try
        {
            BeginMoveDrag(e);
        }
        catch (InvalidOperationException)
        {
            // 平台不支持拖动时静默放弃，不要让异常冒到 UI 线程
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    // ---------- 缩放热区 ----------

    private void OnResizeHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control handle || handle.Tag is not string tag) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (WindowState == WindowState.Maximized || !CanResize) return;
        if (!Enum.TryParse<WindowEdge>(tag, ignoreCase: true, out var edge)) return;

        try
        {
            BeginResizeDrag(edge, e);
            e.Handled = true;
        }
        catch (InvalidOperationException)
        {
            // 同上：不支持缩放的平台直接忽略
        }
    }

    // ---------- 最小化 / 关闭 ----------

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    // ---------- 概览页：账户切换面板 ----------

    private void OnAccountTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag) return;
        _accountTab = AccountTypes.Normalize(tag);
        _accountTabChosen = true;
        RefreshAccountList();
    }

    private void OnAccountRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not AccountEntry entry) return;

        var current = _accounts.Current;
        if (current is not null && string.Equals(current.Id, entry.Id, StringComparison.Ordinal)) return;

        try
        {
            _accounts.Select(entry);
            // 复用账户页同一条刷新链路：重读 accounts.json → 顶部「账户」行 + 本面板 + 日志一起更新
            OnAccountsChanged();
        }
        catch (Exception error)
        {
            AppendLog("切换账户失败：" + error.Message);
        }
    }

    /// <summary>重建页签计数与账户列表。账户增删 / 改名 / 切换后都会被 RefreshAccountDisplay 调到。</summary>
    private void RefreshAccountList()
    {
        if (!_chromeReady) return;

        var snapshot = _accounts.Snapshot();
        var current = snapshot.Current;
        if (!_accountTabChosen && current is not null)
        {
            _accountTab = current.Type;
            _accountTabChosen = true;
        }

        SetAccountTab(AccountTabMsa, "正版", snapshot.Msa.Count, AccountTypes.Msa);
        SetAccountTab(AccountTabOffline, "离线", snapshot.Offline.Count, AccountTypes.Offline);
        SetAccountTab(AccountTabAuthlib, "皮肤站", snapshot.Authlib.Count, AccountTypes.Authlib);
        AccountPanelCount.Text = snapshot.All.Count == 0 ? "暂无账户" : $"共 {snapshot.All.Count} 个账户";

        AccountList.Children.Clear();

        var rows = _accountTab switch
        {
            AccountTypes.Msa => snapshot.Msa,
            AccountTypes.Authlib => snapshot.Authlib,
            _ => snapshot.Offline,
        };

        if (rows.Count == 0)
        {
            AccountList.Children.Add(BuildEmptyAccountState());
            return;
        }

        foreach (var entry in rows)
        {
            var isCurrent = current is not null && string.Equals(current.Id, entry.Id, StringComparison.Ordinal);
            AccountList.Children.Add(BuildAccountRow(entry, isCurrent));
        }
    }

    private void SetAccountTab(Button tab, string label, int count, string type)
    {
        tab.Content = $"{label} · {count}";
        tab.Classes.Set("active", string.Equals(_accountTab, type, StringComparison.Ordinal));
    }

    private Control BuildEmptyAccountState()
    {
        var stack = new StackPanel { Spacing = 4, Margin = new Thickness(2, 8, 2, 4) };
        stack.Children.Add(new TextBlock
        {
            Text = $"还没有{AccountTypes.Label(_accountTab)}账户",
            FontSize = 12.5,
            Foreground = HexBrush("#C7D3E2"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = "去左侧「账户」页添加 / 登录后，这里会显示每个账号的皮肤头像。",
            FontSize = 11,
            Foreground = HexBrush("#6F7F94"),
            TextWrapping = TextWrapping.Wrap,
        });
        return stack;
    }

    private Control BuildAccountRow(AccountEntry entry, bool isCurrent)
    {
        var row = new Button
        {
            Tag = entry,
            Padding = new Thickness(8, 5),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
        };
        row.Classes.Add("acct");
        if (isCurrent) row.Classes.Add("current");
        row.Click += OnAccountRowClick;

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        var avatar = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 10, 0),
            Background = HexBrush("#111B26"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            ClipToBounds = true,
        };

        var head = GetAccountHead(entry);
        if (head is not null)
        {
            var image = new Image
            {
                Source = head,
                Width = 32,
                Height = 32,
                Stretch = Stretch.Fill,
            };
            // 最近邻放大，保留 MC 的像素颗粒感（3D 皮肤 8×8 的脸 → 32×32）
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.None);
            avatar.Child = image;
        }
        else
        {
            avatar.Child = new TextBlock
            {
                Text = InitialOf(entry.DisplayName),
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = HexBrush(TypeColor(entry.Type)),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
        }
        layout.Children.Add(avatar);

        var texts = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        texts.Children.Add(new TextBlock
        {
            Text = entry.DisplayName,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = HexBrush("#E6EDF6"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var meta = AccountTypes.Label(entry.Type);
        if (entry.Uuid.Length >= 8) meta += $" · {entry.Uuid[..8]}";
        texts.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = HexBrush("#6F7F94"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(texts, 1);
        layout.Children.Add(texts);

        if (isCurrent)
        {
            var badge = new Border
            {
                Background = HexBrush("#102019"),
                BorderBrush = HexBrush("#1D3A2C"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 2),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new TextBlock { Text = "当前", FontSize = 11, Foreground = HexBrush("#3DD68C") },
            };
            Grid.SetColumn(badge, 2);
            layout.Children.Add(badge);
        }
        else
        {
            var hint = new TextBlock
            {
                Text = "切换",
                FontSize = 11,
                Foreground = HexBrush("#6F7F94"),
                Margin = new Thickness(4, 0, 2, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            Grid.SetColumn(hint, 2);
            layout.Children.Add(hint);
        }

        row.Content = layout;
        AutomationProperties.SetName(row, $"{entry.DisplayName} · {AccountTypes.Label(entry.Type)}" + (isCurrent ? " · 当前" : ""));
        return row;
    }

    /// <summary>账号头像：皮肤文件变了（mtime 变了）就重新解码，否则复用缓存。</summary>
    private Bitmap? GetAccountHead(AccountEntry entry)
    {
        var path = Skins.FileFor(_paths, entry.Id);
        var stamp = 0L;
        try
        {
            if (File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (IOException)
        {
            // 拿不到 mtime 就当没变，最多用旧头像
        }

        var key = entry.Id + "|" + stamp;
        if (_headCache.TryGetValue(key, out var cached)) return cached;

        Bitmap? head = null;
        try
        {
            var state = Skins.Read(_paths, entry.Id, entry.DisplayName);
            var bytes = state.Bytes ?? BuiltinSkins.Bytes(
                entry.Type == AccountTypes.Authlib ? BuiltinSkins.Alex : BuiltinSkins.Steve);
            head = BuildHeadBitmap(bytes);
        }
        catch (Exception)
        {
            head = null;
        }

        _headCache[key] = head;
        return head;
    }

    /// <summary>把 64×64 皮肤图里 (8,8,8,8) 的脸画到 32×32 的位图上。</summary>
    private static Bitmap? BuildHeadBitmap(byte[]? png)
    {
        if (png is null || png.Length == 0) return null;

        try
        {
            using var stream = new MemoryStream(png, writable: false);
            using var source = new Bitmap(stream);
            var target = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
            using (var context = target.CreateDrawingContext())
            using (context.PushRenderOptions(new RenderOptions
                   {
                       BitmapInterpolationMode = BitmapInterpolationMode.None,
                   }))
            {
                context.DrawImage(source, new Rect(8, 8, 8, 8), new Rect(0, 0, 32, 32));
            }
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string InitialOf(string name) =>
        string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();

    private static string TypeColor(string type) => AccountTypes.Normalize(type) switch
    {
        AccountTypes.Msa => "#5AA9E6",
        AccountTypes.Authlib => "#B98CFF",
        _ => "#3DD68C",
    };

    private static IBrush HexBrush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
