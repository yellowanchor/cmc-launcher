using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 「日志」页：把主窗口底部那块小日志卡升级成一个完整视图，并按类别查看落盘日志。
///
/// 四个分类（见 <see cref="AppLog"/>）：
///   · 全部   —— 内存 <see cref="LogBus"/>（5000 行环形缓冲，实时；与底部日志卡同源）
///   · 启动器 —— CMC/logs/launcher-YYYYMMDD.log（UI 操作、实例扫描、设置、账号、杂项）
///   · 下载   —— CMC/logs/download/YYYYMMDD.log（安装/下载任务行）
///   · 游戏   —— CMC/logs/game/&lt;实例id&gt;-YYYYMMDD-HHmmss.log（每次启动一个，用下拉切换）
///
/// 内存模式实时追加；文件模式是只读快照（切换分类 / 切回页面时重读文件尾部），
/// 搜索、级别筛选、复制、打开目录、清空对两种模式都可用（「清空」不会删磁盘文件）。
/// </summary>
public partial class LogsPage : UserControl, ILauncherPage
{
    /// <summary>文件视图最多读最后多少行（和内存缓冲一致，避免 8 MB 日志卡界面）。</summary>
    private const int FileTailLines = 5000;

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

    /// <summary>当前分类：all / launcher / download / game。</summary>
    private string _mode = "all";

    /// <summary>游戏分类下选中的日志文件（绝对路径）。</summary>
    private string? _gameFile;

    /// <summary>程序在重建下拉列表时不要把它当成用户切换。</summary>
    private bool _suppressGameFile;

    private int _sourceLines;
    private bool _fileExists;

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
        UpdateModeVisuals();
        Rebuild();
    }

    /// <summary>当前分类（供外部/调试查看）。</summary>
    public string Mode => _mode;

    /// <summary>页面被切换到前台：补上不可见期间漏掉的日志 / 重新读一遍文件。</summary>
    public void OnActivated()
    {
        if (_mode != "all")
        {
            Rebuild();
            return;
        }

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

    // ---------- 分类切换 ----------

    private void OnModeClicked(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        var mode = (sender as Button)?.Tag as string;
        if (string.IsNullOrEmpty(mode) || string.Equals(mode, _mode, StringComparison.Ordinal)) return;

        _mode = mode;
        UpdateModeVisuals();
        Rebuild();
    }

    private void UpdateModeVisuals()
    {
        SetTabActive(TabAll, _mode == "all");
        SetTabActive(TabLauncher, _mode == "launcher");
        SetTabActive(TabDownload, _mode == "download");
        SetTabActive(TabGame, _mode == "game");

        if (GameFilePanel is not null) GameFilePanel.IsVisible = _mode == "game";
        if (_mode == "game") RefreshGameFiles();
    }

    private static void SetTabActive(Button? button, bool active)
    {
        if (button is null) return;
        if (active)
        {
            if (!button.Classes.Contains("active")) button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    /// <summary>重建「日志文件」下拉：显示「实例id · MM-dd HH:mm」，Tag 存绝对路径。</summary>
    private void RefreshGameFiles()
    {
        if (GameFileBox is null) return;

        var items = new List<ComboBoxItem>();
        foreach (var entry in AppLog.ListGameLogs())
        {
            var label = entry.Modified == DateTime.MinValue
                ? entry.InstanceId
                : entry.InstanceId + " · " + entry.Modified.ToString("MM-dd HH:mm");
            items.Add(new ComboBoxItem { Content = label, Tag = entry.Path });
        }

        var previous = _gameFile;
        _suppressGameFile = true;
        try
        {
            GameFileBox.ItemsSource = items;
            ComboBoxItem? selected = null;
            if (previous is not null)
            {
                selected = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, previous, StringComparison.OrdinalIgnoreCase));
            }

            selected ??= items.Count > 0 ? items[0] : null;
            GameFileBox.SelectedItem = selected;
            _gameFile = selected?.Tag as string;
        }
        finally
        {
            _suppressGameFile = false;
        }
    }

    private void OnGameFileChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressGameFile) return;

        _gameFile = (GameFileBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (_mode == "game") Rebuild();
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
        // 文件分类是只读快照：新行只在切换分类 / 回到本页时重读文件，不实时插行
        if (_mode != "all")
        {
            _needRebuild = true;
            return;
        }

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

        // 内存被清空不影响磁盘文件视图
        if (_mode != "all") return;

        _sourceLines = 0;
        _rows.Clear();
        UpdateHeader();
        UpdateEmptyState();
    }

    private void Flush()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Flush);
            return;
        }

        if (_mode != "all")
        {
            lock (_gate)
            {
                _pending.Clear();
                _flushScheduled = false;
            }
            _needRebuild = true;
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
            _sourceLines++;
            if (!Match(line, search, level)) continue;
            AppendRow(line);
        }

        ScrollToEnd();
        UpdateHeader();
        UpdateEmptyState();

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

        if (SearchBox is null || LevelBox is null) return;

        _search = SearchBox.Text ?? string.Empty;
        var search = _search;
        var level = _level;

        _rows.Clear();
        _sourceLines = 0;
        _fileExists = false;

        if (_mode == "all")
        {
            foreach (var line in LogBus.Current.Snapshot())
            {
                _sourceLines++;
                if (!Match(line, search, level)) continue;
                AppendRow(line);
            }
        }
        else
        {
            var path = CurrentFilePath();
            _fileExists = FileExists(path);
            foreach (var line in ReadTailLines(path, FileTailLines))
            {
                _sourceLines++;
                if (!Match(line, search, level)) continue;
                AppendRow(line);
            }
        }

        ScrollToEnd();
        UpdateHeader();
        UpdateEmptyState();
    }

    private void AppendRow(string line)
    {
        var (isError, isWarn) = Classify(line);
        _rows.Add(new LogRow(line, isError, isWarn));

        // 环形缓冲本身最多 5000，界面行数再兜一层，防止过滤切换时短暂超出
        while (_rows.Count > LogBus.Capacity) _rows.RemoveAt(0);
    }

    // ---------- 路径 ----------

    /// <summary>当前分类对应的文件；「全部」返回汇总 latest.log，游戏分类返回下拉选中的文件。</summary>
    private string? CurrentFilePath()
    {
        var day = DateTime.Now.ToString("yyyyMMdd");
        return _mode switch
        {
            "launcher" => AppLog.LauncherLogPath ?? Path.Combine(_paths.DataDir, "logs", "launcher-" + day + ".log"),
            "download" => AppLog.DownloadLogPath ?? Path.Combine(_paths.DataDir, "logs", "download", day + ".log"),
            "game" => _gameFile,
            _ => AppLog.LatestLogPath ?? Path.Combine(_paths.DataDir, "logs", "latest.log"),
        };
    }

    private static bool FileExists(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读文件最后 <paramref name="max"/> 行（共享读，日志正在写也能读）。</summary>
    private static List<string> ReadTailLines(string? path, int max)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(path) || max < 1) return result;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            var ring = new Queue<string>(max);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (ring.Count >= max) ring.Dequeue();
                ring.Enqueue(line);
            }

            result.AddRange(ring);
        }
        catch
        {
            // 文件被删 / 被独占：当作空文件，界面给空态提示
        }

        return result;
    }

    // ---------- 视图刷新 ----------

    private void UpdateHeader()
    {
        if (HeaderText is null) return;

        var shown = _rows.Count == _sourceLines ? string.Empty : $"（显示 {_rows.Count} 行）";

        switch (_mode)
        {
            case "launcher":
            case "download":
            {
                var path = CurrentFilePath();
                var name = _mode == "launcher" ? "启动器运行日志" : "下载日志";
                HeaderText.Text = $"{name} · 文件：{DisplayPath(path)}（{DescribeSize(path)}，共 {_sourceLines} 行{shown}）";
                break;
            }

            case "game":
            {
                if (_gameFile is null)
                {
                    HeaderText.Text = "游戏日志 · 还没有游戏日志文件（每次启动游戏会在 CMC/logs/game/ 下新建一个）";
                    break;
                }

                HeaderText.Text = $"游戏日志 · 文件：{DisplayPath(_gameFile)}（{DescribeSize(_gameFile)}，共 {_sourceLines} 行{shown}）";
                break;
            }

            default:
            {
                var latest = AppLog.LatestLogPath ?? Path.Combine(_paths.DataDir, "logs", "latest.log");
                HeaderText.Text = $"当前会话 {LogBus.Current.Count} 行{shown} · 汇总文件：{DisplayPath(latest)}（{DescribeSize(latest)}）";
                break;
            }
        }
    }

    private void UpdateEmptyState()
    {
        if (EmptyText is null) return;

        if (_rows.Count > 0)
        {
            EmptyText.IsVisible = false;
            return;
        }

        EmptyText.IsVisible = true;
        EmptyText.Text = _mode switch
        {
            "all" => _sourceLines == 0
                ? "本次会话还没有日志。"
                : "没有匹配的日志行（清空搜索或切换级别试试）。",
            "game" => _gameFile is null
                ? "还没有游戏日志文件。启动一次游戏后，这里会按「实例id · 时间」列出 CMC/logs/game/ 下的日志。"
                : "该游戏日志文件不存在或为空。",
            _ => _fileExists
                ? "没有匹配的日志行（清空搜索或切换级别试试）。"
                : "这个日志文件还没生成（该类别今天还没有写入过日志）。",
        };
    }

    private string DisplayPath(string? file)
    {
        if (string.IsNullOrEmpty(file)) return "（未选择文件）";

        try
        {
            return Path.GetRelativePath(_paths.Root, file).Replace('\\', '/');
        }
        catch
        {
            return file;
        }
    }

    private static string DescribeSize(string? file)
    {
        if (string.IsNullOrEmpty(file)) return "尚未生成";

        try
        {
            var info = new FileInfo(file);
            return info.Exists ? FormatSize(info.Length) : "尚未生成";
        }
        catch
        {
            return "大小未知";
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
        var dir = _mode switch
        {
            "launcher" => Path.Combine(_paths.DataDir, "logs"),
            "download" => Path.Combine(_paths.DataDir, "logs", "download"),
            "game" => Path.Combine(_paths.DataDir, "logs", "game"),
            _ => Path.Combine(_paths.DataDir, "logs"),
        };

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            // 目录建不出来交给 OpenFolder 报错
        }

        var ok = Shell.OpenFolder(dir, out var diagnostics);
        _log(ok ? "打开日志目录：" + dir : "打开日志目录失败：" + diagnostics);
    }

    private void OnClearLogs(object? sender, RoutedEventArgs e)
    {
        if (_mode == "all")
        {
            // 只清内存：latest.log 由 GameLog 持续写，手动删会影响排查崩溃
            LogBus.Current.Clear();
            return;
        }

        // 文件视图：只清空当前列表显示，不删除磁盘上的日志文件
        _rows.Clear();
        _sourceLines = 0;
        UpdateHeader();
        UpdateEmptyState();
        _log("已清空日志列表显示（磁盘日志文件未删除）");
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
