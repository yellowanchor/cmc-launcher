using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Pages.Instance;

/// <summary>
/// 版本设置 → 服务器。读写实例目录的 servers.dat（gzip NBT），
/// 顺序即游戏内顺序；「自动进入」写 instance.json 的 autoJoinServer。
/// </summary>
public partial class ServerPanelView : UserControl
{
    private sealed class RowUi
    {
        public required ServerEntry Entry { get; init; }
        public required TextBlock PingText { get; init; }
        public required Button PingButton { get; init; }
    }

    private CmcPaths _paths = null!;
    private InstanceInfo _instance = null!;
    private Action<string> _log = _ => { };
    private Action _changed = () => { };

    private List<ServerEntry> _servers = new();
    private readonly List<RowUi> _rows = new();
    private string _autoName = string.Empty;
    private int _editIndex = -1;
    private bool _busy;

    public ServerPanelView()
    {
        InitializeComponent();
    }

    private string GameDir => _instance.GameDir(_paths);

    private string ServerFile => ServerList.FileFor(GameDir);

    public void Attach(CmcPaths paths, InstanceInfo instance, Action<string> log, Action changed)
    {
        _paths = paths;
        _instance = instance;
        _log = log;
        _changed = changed;
        Refresh();
    }

    public void Refresh()
    {
        if (_instance is null) return;
        try
        {
            _servers = ServerList.Read(GameDir);
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取 servers.dat 失败：" + ex.Message;
            _log("读取 servers.dat 失败：" + ex.Message);
            _servers = new List<ServerEntry>();
        }
        _autoName = ReadAutoJoinName();
        Rebuild();
    }

    private string ReadAutoJoinName()
    {
        try
        {
            var file = InstanceStore.FileFor(_instance);
            if (!File.Exists(file)) return string.Empty;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.TryGetProperty("autoJoinServer", out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // 文件坏了就当没设置
        }
        return string.Empty;
    }

    private void Rebuild()
    {
        ServerListPanel.Children.Clear();
        _rows.Clear();
        EmptyPanel.IsVisible = _servers.Count == 0;
        CountText.Text = _servers.Count == 0 ? string.Empty : $"{_servers.Count} 个";
        FileText.Text = File.Exists(ServerFile) ? "servers.dat" : "servers.dat（首次保存时创建）";
        HeaderHintText.Text = "写前自动备份 servers.dat.bak；列表顺序 = 游戏内顺序。";

        for (var i = 0; i < _servers.Count; i++)
        {
            ServerListPanel.Children.Add(BuildRow(_servers[i], i));
        }
    }

    private Control BuildRow(ServerEntry entry, int index)
    {
        var nameText = new TextBlock
        {
            Text = entry.DisplayName,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#E6EDF6"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleStack.Children.Add(nameText);
        if (entry.Hidden == true)
        {
            titleStack.Children.Add(Badge("隐藏"));
        }
        if (!string.IsNullOrEmpty(_autoName) && string.Equals(_autoName, entry.Name, StringComparison.Ordinal))
        {
            titleStack.Children.Add(Badge("登录后自动进入"));
        }

        var ipText = new TextBlock
        {
            Text = entry.Ip,
            FontSize = 11.5,
            Foreground = Brush.Parse("#8A99AC"),
        };
        var pingText = new TextBlock
        {
            Text = "未测试",
            FontSize = 11.5,
            Foreground = Brush.Parse("#6F8098"),
        };

        var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(titleStack);
        left.Children.Add(ipText);
        left.Children.Add(pingText);

        var pingButton = SmallButton("测试");
        pingButton.Click += async (_, _) => await PingRowAsync(entry, pingText, pingButton);

        var upButton = SmallButton("↑");
        upButton.IsEnabled = index > 0;
        upButton.Click += (_, _) => Move(index, -1);

        var downButton = SmallButton("↓");
        downButton.IsEnabled = index < _servers.Count - 1;
        downButton.Click += (_, _) => Move(index, +1);

        var autoButton = SmallButton(_autoName == entry.Name ? "取消自动" : "自动进入");
        autoButton.Click += (_, _) => ToggleAutoJoin(entry);

        var editButton = SmallButton("编辑");
        editButton.Click += (_, _) => BeginEdit(index);

        var deleteButton = SmallButton("删除");
        deleteButton.Click += (_, _) => Delete(index);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(pingButton);
        right.Children.Add(upButton);
        right.Children.Add(downButton);
        right.Children.Add(autoButton);
        right.Children.Add(editButton);
        right.Children.Add(deleteButton);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        right.Margin = new Thickness(12, 0, 0, 0);
        grid.Children.Add(left);
        grid.Children.Add(right);

        var border = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(12, 10),
            Child = grid,
        };

        _rows.Add(new RowUi { Entry = entry, PingText = pingText, PingButton = pingButton });
        return border;
    }

    private static Button SmallButton(string text) => new()
    {
        Content = text,
        Classes = { "ghost", "tiny" },
        FontSize = 11.5,
        Padding = new Thickness(10, 4),
    };

    private static Border Badge(string text)
    {
        var badge = new Border
        {
            Classes = { "badge" },
            Padding = new Thickness(7, 2),
            CornerRadius = new CornerRadius(6),
            Background = Brush.Parse("#15271F"),
            BorderBrush = Brush.Parse("#1F4636"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = Brush.Parse("#5BE3A5"),
            },
        };
        return badge;
    }

    // ── 增删改 / 排序 ──────────────────────────────────────────────────

    private void OnAddClicked(object? sender, RoutedEventArgs e)
    {
        _editIndex = -1;
        FormTitle.Text = "添加服务器";
        ServerNameBox.Text = string.Empty;
        ServerAddressBox.Text = string.Empty;
        FormStatusText.Text = string.Empty;
        EditForm.IsVisible = true;
        ServerNameBox.Focus();
    }

    private void OnCancelEdit(object? sender, RoutedEventArgs e)
    {
        EditForm.IsVisible = false;
        _editIndex = -1;
    }

    private void BeginEdit(int index)
    {
        if (index < 0 || index >= _servers.Count) return;
        _editIndex = index;
        var entry = _servers[index];
        FormTitle.Text = "编辑服务器";
        ServerNameBox.Text = entry.Name;
        ServerAddressBox.Text = entry.Ip;
        FormStatusText.Text = string.Empty;
        EditForm.IsVisible = true;
        ServerNameBox.Focus();
    }

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var name = (ServerNameBox.Text ?? string.Empty).Trim();
        var address = (ServerAddressBox.Text ?? string.Empty).Trim();
        var error = ServerList.Validate(name, address);
        if (error is not null)
        {
            SetFormStatus(error, true);
            return;
        }

        var target = new ServerEntry { Name = name, Ip = address };
        if (_editIndex >= 0 && _editIndex < _servers.Count)
        {
            var old = _servers[_editIndex];
            target.Icon = old.Icon;
            target.Hidden = old.Hidden;
            target.AcceptTextures = old.AcceptTextures;
            target.Raw = old.Raw;
            // 改名时同步「自动进入」指向，否则关联会断掉
            if (!string.IsNullOrEmpty(_autoName) && _autoName == old.Name && old.Name != name)
            {
                _autoName = name;
                WriteAutoJoin(name);
            }
            _servers[_editIndex] = target;
        }
        else
        {
            _servers.Add(target);
        }

        if (!WriteServers()) return;
        EditForm.IsVisible = false;
        _editIndex = -1;
        Refresh();
        StatusText.Text = $"已保存：{target.Name}（{target.Ip}）";
    }

    private void Delete(int index)
    {
        if (index < 0 || index >= _servers.Count) return;
        var entry = _servers[index];
        _servers.RemoveAt(index);
        if (!string.IsNullOrEmpty(_autoName) && _autoName == entry.Name)
        {
            _autoName = string.Empty;
            WriteAutoJoin(string.Empty);
        }
        if (!WriteServers()) return;
        Refresh();
        StatusText.Text = $"已删除：{entry.DisplayName}（已留 servers.dat.bak）";
    }

    private void Move(int index, int delta)
    {
        var target = index + delta;
        if (index < 0 || target < 0 || index >= _servers.Count || target >= _servers.Count) return;
        (_servers[index], _servers[target]) = (_servers[target], _servers[index]);
        if (!WriteServers()) return;
        Refresh();
        StatusText.Text = "顺序已保存";
    }

    private bool WriteServers()
    {
        try
        {
            ServerList.Write(GameDir, _servers, _log);
            _changed();
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存 servers.dat 失败：" + ex.Message;
            _log("保存 servers.dat 失败：" + ex.Message);
            return false;
        }
    }

    private void ToggleAutoJoin(ServerEntry entry)
    {
        var next = string.Equals(_autoName, entry.Name, StringComparison.Ordinal) ? string.Empty : entry.Name;
        _autoName = next;
        WriteAutoJoin(next);
        Refresh();
        StatusText.Text = string.IsNullOrEmpty(next)
            ? "已关闭自动进入服务器"
            : $"登录后自动进入：{entry.DisplayName}";
    }

    private void WriteAutoJoin(string name)
    {
        try
        {
            InstanceStore.Update(_instance, root =>
            {
                if (string.IsNullOrEmpty(name)) root["autoJoinServer"] = false;
                else root["autoJoinServer"] = name;
            }, _log);
            _changed();
        }
        catch (Exception ex)
        {
            StatusText.Text = "写入实例设置失败：" + ex.Message;
        }
    }

    private void SetFormStatus(string text, bool error)
    {
        FormStatusText.Text = text;
        FormStatusText.Foreground = error ? Brush.Parse("#F87171") : Brush.Parse("#3DD68C");
    }

    // ── ping ───────────────────────────────────────────────────────────

    private async void OnPingAll(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        PingAllButton.IsEnabled = false;
        StatusText.Text = "正在测试全部服务器（3 秒超时）…";
        try
        {
            using var gate = new SemaphoreSlim(4);
            var tasks = _rows.Select(async row =>
            {
                await gate.WaitAsync();
                try { await PingRowAsync(row.Entry, row.PingText, row.PingButton); }
                finally { gate.Release(); }
            }).ToArray();
            await Task.WhenAll(tasks);
            var online = _rows.Count(r => r.PingText.Text?.StartsWith("离线") == false
                                          && r.PingText.Text != "未测试");
            StatusText.Text = $"测试完成：{online}/{_rows.Count} 在线";
        }
        catch (Exception ex)
        {
            StatusText.Text = "测试失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            PingAllButton.IsEnabled = true;
        }
    }

    private async Task PingRowAsync(ServerEntry entry, TextBlock text, Button button)
    {
        text.Text = "测试中…";
        text.Foreground = Brush.Parse("#8A99AC");
        button.IsEnabled = false;
        try
        {
            var ping = await ServerList.PingAsync(entry.Ip, TimeSpan.FromSeconds(3));
            if (ping.Online)
            {
                text.Text = ping.Summary;
                text.Foreground = Brush.Parse("#3DD68C");
            }
            else
            {
                text.Text = "离线" + (string.IsNullOrEmpty(ping.Error) ? string.Empty : " · " + ping.Error);
                text.Foreground = Brush.Parse("#F87171");
            }
        }
        catch (Exception ex)
        {
            text.Text = "离线 · " + ex.Message;
            text.Foreground = Brush.Parse("#F87171");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
