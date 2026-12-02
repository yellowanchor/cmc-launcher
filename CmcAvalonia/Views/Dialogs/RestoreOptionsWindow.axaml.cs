using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>「还原哪些内容」的选择结果：目标整合包 + 内容键 + （存档）具体世界。</summary>
public sealed class RestoreChoice
{
    public required InstanceInfo Instance { get; init; }
    public HashSet<string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Worlds { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 还原勾选页：manifest 里有什么就列什么，包里没有的键置灰（规格 §3.2）。
/// 目标实例默认当前选中版本；包来自别的实例时给出黄色提示（不阻止，用户自己决定）。
/// </summary>
public partial class RestoreOptionsWindow : Window
{
    private readonly List<InstanceInfo> _instances = new();
    private readonly List<(string Key, CheckBox Box)> _keyChecks = new();
    private readonly List<(string Name, CheckBox Box)> _worldChecks = new();
    private PackageManifest _manifest = new();
    private string _packageVersion = string.Empty;

    public RestoreChoice? Choice { get; private set; }

    /// <summary>Avalonia XAML 加载器要求公开无参构造。</summary>
    public RestoreOptionsWindow()
    {
        InitializeComponent();
    }

    public RestoreOptionsWindow(PackageManifest manifest, string packageVersion, long size,
        IReadOnlyList<InstanceInfo> instances, string? currentInstanceId)
        : this()
    {
        _manifest = manifest;
        _packageVersion = packageVersion;
        _instances.AddRange(instances);

        PackageText.Text = $"「{manifest.PackageName}」来自整合包「{manifest.InstanceName}」（{manifest.InstanceId}）";
        var created = manifest.CreatedAt;
        if (DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            created = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        PackageDetailText.Text = $"创建于 {created} · 压缩包 {Humanize.Bytes(size)} · 包含：{manifest.Summary}";

        foreach (var instance in _instances)
        {
            InstanceBox.Items.Add(new ComboBoxItem
            {
                Content = $"{instance.Name}（{(instance.Summary.Length == 0 ? instance.Id : instance.Summary)}）",
                Tag = instance,
            });
        }

        // 优先选当前实例；当前实例不存在（比如刚被删了）时退到包自己的实例，再退到第一个。
        var pick = _instances.FirstOrDefault(instance => instance.Id == currentInstanceId)
                   ?? _instances.FirstOrDefault(instance => instance.Id == manifest.InstanceId)
                   ?? _instances.FirstOrDefault();
        if (pick is not null) InstanceBox.SelectedIndex = _instances.IndexOf(pick);
        else
        {
            MismatchText.Text = "本地没有任何整合包，无法还原。";
            MismatchText.IsVisible = true;
            RestoreButton.IsEnabled = false;
        }

        BuildEntries();
        BuildWorlds();
        UpdateMismatch();
    }

    private InstanceInfo? CurrentInstance => (InstanceBox.SelectedItem as ComboBoxItem)?.Tag as InstanceInfo;

    private void BuildEntries()
    {
        EntryList.Children.Clear();
        _keyChecks.Clear();

        // 先按固定顺序列（和上传页一致），再补 manifest 里出现的未知键（前向兼容）。
        var ordered = new List<PackageEntryInfo>();
        foreach (var (key, label, _) in CloudKeys.All)
        {
            var entry = _manifest.Entry(key);
            ordered.Add(entry ?? new PackageEntryInfo { Key = key, Label = label, Included = false, FileCount = 0, Bytes = 0 });
        }
        foreach (var entry in _manifest.Entries)
        {
            if (CloudKeys.IsKnown(entry.Key)) continue;
            ordered.Add(entry);
        }

        foreach (var entry in ordered)
        {
            var available = entry.Included && (entry.FileCount > 0 || entry.Key == CloudKeys.Settings);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2) };
            var box = new CheckBox
            {
                Content = available
                    ? entry.Label
                    : $"{entry.Label}（包里没有）",
                IsChecked = available,
                IsEnabled = available,
                Tag = entry.Key,
            };
            box.IsCheckedChanged += (_, _) => UpdateHint();
            AutomationProperties.SetAutomationId(box, "restore-key-" + entry.Key);
            row.Children.Add(box);

            var size = new TextBlock
            {
                Text = available ? $"{entry.FileCount} 个文件 · {Humanize.Bytes(entry.Bytes)}" : "—",
                Classes = { "tiny" },
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            Grid.SetColumn(size, 1);
            row.Children.Add(size);

            _keyChecks.Add((entry.Key, box));
            EntryList.Children.Add(row);
        }
        UpdateHint();
    }

    private void BuildWorlds()
    {
        WorldList.Children.Clear();
        _worldChecks.Clear();
        var saves = _manifest.Entry(CloudKeys.Saves);
        if (saves is null || saves.Worlds.Count == 0)
        {
            WorldsBox.IsVisible = false;
            return;
        }

        WorldsBox.IsVisible = true;
        WorldsTitle.Text = $"选择要还原的世界（{saves.Worlds.Count} 个，默认全选）";
        foreach (var world in saves.Worlds)
        {
            var box = new CheckBox { Content = world, IsChecked = true, Tag = world };
            box.IsCheckedChanged += (_, _) => UpdateHint();
            _worldChecks.Add((world, box));
            WorldList.Children.Add(box);
        }
    }

    private void OnWorldsAll(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _worldChecks) box.IsChecked = true;
        UpdateHint();
    }

    private void OnWorldsNone(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _worldChecks) box.IsChecked = false;
        UpdateHint();
    }

    private void OnInstanceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (MismatchText is null) return;
        UpdateMismatch();
        UpdateHint();
    }

    private void UpdateMismatch()
    {
        var instance = CurrentInstance;
        if (instance is null) return;
        var fromOther = !string.Equals(instance.Id, _manifest.InstanceId, StringComparison.OrdinalIgnoreCase);
        MismatchText.IsVisible = fromOther;
        if (fromOther)
        {
            MismatchText.Text = $"该备份来自「{_manifest.InstanceName}」（{_manifest.InstanceId}），仍要还原到「{instance.Name}」（{instance.Id}）吗？" +
                                "设置类文件会写进目标整合包，请确认没选错。";
        }
    }

    private int SelectedKeys() => _keyChecks.Count(item => item.Box.IsChecked == true && item.Box.IsEnabled);

    private void UpdateHint()
    {
        var savesBox = _keyChecks.FirstOrDefault(item => item.Key == CloudKeys.Saves).Box;
        if (savesBox is not null) WorldsBox.IsVisible = savesBox.IsChecked == true && _worldChecks.Count > 0;
        HintText.Text = SelectedKeys() == 0
            ? "至少勾一项，否则没有内容可还原。"
            : "不会删除本地多出来的存档/文件，只覆盖勾选的部分。";
    }

    private void OnRestore(object? sender, RoutedEventArgs e)
    {
        var instance = CurrentInstance;
        if (instance is null)
        {
            HintText.Text = "先选一个目标整合包。";
            return;
        }

        var choice = new RestoreChoice { Instance = instance };
        foreach (var (key, box) in _keyChecks)
        {
            if (box.IsChecked == true && box.IsEnabled) choice.Keys.Add(key);
        }
        foreach (var (world, box) in _worldChecks)
        {
            if (box.IsChecked == true) choice.Worlds.Add(world);
        }

        if (choice.Keys.Count == 0)
        {
            HintText.Text = "至少勾一项要还原的内容。";
            return;
        }
        if (choice.Keys.Contains(CloudKeys.Saves) && _worldChecks.Count > 0 && choice.Worlds.Count == 0)
        {
            HintText.Text = "勾了存档但一个世界都没选：至少选一个，或取消「存档」。";
            return;
        }

        Choice = choice;
        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Choice = null;
        Close(false);
    }

    private void OnFramePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source)
        {
            foreach (var ancestor in source.GetVisualAncestors())
            {
                if (ancestor is Button or CheckBox or TextBox or ComboBox) return;
            }
        }
        BeginMoveDrag(e);
    }
}
