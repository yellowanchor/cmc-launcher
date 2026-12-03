using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 「日志」页：把主窗口底部那块小日志卡升级成一个完整视图。
///
/// 数据源只有一个 —— <see cref="LogBus"/>（内存环形缓冲，最多 5000 行）：
///   · 主窗口 AppendLog 先写 GameLog（磁盘），再写 LogBus（内存）；
///   · 本页和底部日志卡都订阅 <see cref="LogBus.LineAdded"/>，所以两边永远同步；
///   · 页面不可见时不逐行入队，只记一个「脏」标记，切回来时用 Snapshot() 整体重建，
///     避免在后台做无意义的 UI 装箱。
/// </summary>
public partial class LogsPage : UserControl, ILauncherPage
{
    /// <summary>错误行判定：行内前缀（旧日志格式）或常见失败关键词。</summary>
    private static readonly string[] ErrorMarkers =
    {
        "[错误]", "[错误]", "错误", "失败", "异常", "exception", "error", "fatal", "崩溃"
    };

    /// <summary>警告行判定。</summary>
    private static readonly string[] WarnMarkers =
    {
        "[警告]", "[警告]", "警告", "warn"
    };

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly ObservableCollection<LogRow> _rows = new();
    private readonly List<string> _pending = new();
    private readonly object _gate = new();
    private readonly DispatcherTimer _searchDebounce;

    private bool _flushScheduled;
    private bool _needRebuild;
    private bool _hooked;
    private bool _ready;
    private string _search = string.Empty;
    private string _level = "all";

    // Avalonia XAML 设计器会调无参构造：此时没有真实命令行走参数，用「向上找数据根」的同一套逻辑。
    public LogsPage()
        : this(CmcPaths.Resolve(Array.Empty<string>()), _ => { })
    {
    }

    public LogsPage(CmcPaths paths, Action<string> log)
    {
        InitializeComponent();

        _paths = paths;
        _log = log;

        LogList.ItemsSource = _rows;

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            Rebuild();
        };

        // XAML 里的 SelectedIndex="0" 会在 InitializeComponent 期间触发 SelectionChanged，
        // 那时工具栏后半段的控件还没创建完；用 _ready 挡住这些「半初始化」回调。
        _ready = true;
        Rebuild();
    }

    /// <summary>页面被切换到前台：补上不可见期间漏掉的日志。</summary>
    public void OnActivated()
    {
        if (_needRebuild || _rows.Count == 0) Rebuild();
        else UpdateHeader();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_hooked)
        {
            LogBus.Current.LineAdded += OnLineAdded;
            LogBus.Current.Cleared += OnBusCleared;
            _hooked = true;
        }

        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_hooked)
        {
            LogBus.Current.LineAdded -= OnLineAdded;
            LogBus.Current.Cleared -= OnBusCleared;
            _hooked = false;
        }

        _searchDebounce.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    // ---------- 过滤 ----------

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;

        // 打字时不要每一帧都重建 5000 行，180ms 防抖后统一刷
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnLevelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;

        _level = (LevelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        Rebuild();
    }

    private bool Match(string line, string search, string level)
    {
        if (search.Length > 0 && line.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) return false;

        var (isError, isWarn) = Classify(line);
        return level switch
        {
            "error" => isError,
            "warn" => isWarn,
            "info" => !isError && !isWarn,
            _ => true
        };
    }

    private static (bool IsError, bool IsWarn) Classify(string line)
    {
        if (ContainsAny(line, ErrorMarkers)) return (true, false);
        if (ContainsAny(line, WarnMarkers)) return (false, true);
        return (false, false);
    }

    private static bool ContainsAny(string line, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }

        return false;
    }

    // ---------- 数据流 ----------

    private void OnLineAdded(string line)
    {
        // 页面在后台（被 PageHost 隐藏）时只记脏，不往 ObservableCollection 里塞东西
        if (!IsEffectivelyVisible)
        {
            _needRebuild = true;
            return;
        }

        lock (_gate)
        {
            _pending.Add(line);
            if (_flushScheduled) return;
            _flushScheduled = true;
        }

        Dispatcher.UIThread.Post(Flush);
    }

    private void OnBusCleared()
    {
        _needRebuild = false;
        lock (_gate)
        {
            _pending.Clear();
            _flushScheduled = false;
        }

        _rows.Clear();
        UpdateHeader();
    }

    private void Flush()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Flush);
            return;
        }

        List<string> batch;
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                _flushScheduled = false;
                return;
            }

            batch = new List<string>(_pending);
            _pending.Clear();
        }

        var search = _search;
        var level = _level;
        foreach (var line in batch)
        {
            if (!Match(line, search, level)) continue;
            AppendRow(line);
        }

        ScrollToEnd();
        UpdateHeader();

        var more = false;
        lock (_gate)
        {
            more = _pending.Count > 0;
            _flushScheduled = more;
        }

        if (more) Dispatcher.UIThread.Post(Flush);
    }

    private void Rebuild()
    {
        _needRebuild = false;

        _search = SearchBox.Text ?? string.Empty;

        var snapshot = LogBus.Current.Snapshot();
        var search = _search;
        var level = _level;

        _rows.Clear();
        foreach (var line in snapshot)
        {
            if (!Match(line, search, level)) continue;
            AppendRow(line);
        }

        ScrollToEnd();
        UpdateHeader();
    }

    private void AppendRow(string line)
    {
        var (isError, isWarn) = Classify(line);
        _rows.Add(new LogRow(line, isError, isWarn));

        // 环形缓冲本身最多 5000，界面行数再兜一层，防止过滤切换时短暂超出
        while (_rows.Count > LogBus.Capacity) _rows.RemoveAt(0);
    }

    // ---------- 视图刷新 ----------

    private void UpdateHeader()
    {
        if (HeaderText is null) return;

        var count = LogBus.Current.Count;
        var file = GameLog.For(_paths).FilePath;

        var size = "尚未生成";
        try
        {
            var info = new FileInfo(file);
            if (info.Exists) size = FormatSize(info.Length);
        }
        catch
        {
            size = "大小未知";
        }

        var shown = _rows.Count == count ? string.Empty : $"（显示 {_rows.Count} 行）";
        HeaderText.Text = $"当前会话 {count} 行{shown} · 文件：{DisplayPath(file)}（{size}）";
    }

    private string DisplayPath(string file)
    {
        try
        {
            return Path.GetRelativePath(_paths.Root, file).Replace('\\', '/');
        }
        catch
        {
            return file;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024d).ToString("0.0") + " KB";
        return (bytes / (1024d * 1024d)).ToString("0.0") + " MB";
    }

    private void ScrollToEnd()
    {
        if (AutoScrollBox is null || AutoScrollBox.IsChecked != true) return;
        if (_rows.Count == 0) return;
        LogList.ScrollIntoView(_rows[^1]);
    }

    // ---------- 工具栏动作 ----------

    private async void OnCopyAll(object? sender, RoutedEventArgs e)
    {
        var builder = new StringBuilder();
        foreach (var row in _rows) builder.AppendLine(row.Text);

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            _log("复制日志失败：当前窗口没有剪贴板");
            return;
        }

        try
        {
            await clipboard.SetTextAsync(builder.ToString());
            _log($"已复制 {_rows.Count} 行日志到剪贴板");
        }
        catch (Exception error)
        {
            _log("复制日志失败：" + error.Message);
        }
    }

    private void OnOpenLogDir(object? sender, RoutedEventArgs e)
    {
        // Shell.OpenFolder 在 Low IL 下会返回 false 并给出人能看懂的原因（和「更多 → 日志目录」一致）
        var dir = Path.Combine(_paths.DataDir, "logs");
        var ok = Shell.OpenFolder(dir, out var diagnostics);
        _log(ok ? "打开日志目录：" + dir : "打开日志目录失败：" + diagnostics);
    }

    private void OnClearLogs(object? sender, RoutedEventArgs e)
    {
        // 只清内存：latest.log 由 GameLog 持续写，手动删会影响排查崩溃
        LogBus.Current.Clear();
    }
}

/// <summary>日志页的一行：文本 + 级别标记（供 Classes.error / Classes.warn 绑定）。</summary>
public sealed class LogRow
{
    public LogRow(string text, bool isError, bool isWarn)
    {
        Text = text;
        IsError = isError;
        IsWarn = isWarn;
    }

    public string Text { get; }

    public bool IsError { get; }

    public bool IsWarn { get; }
}
