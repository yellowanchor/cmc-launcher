using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Cloud;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Tasks;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 「上传云存档」勾选页（规格 §2.1）。返回 <see cref="Selection"/>：
/// 整合包 / 包名 / 7 个内容键 / 具体世界，全部由 CloudPage 拿去打包上传。
/// </summary>
public partial class UploadOptionsWindow : Window
{
    private CmcPaths _paths = null!;
    private string _remoteDir = "mcsave";
    private readonly List<InstanceInfo> _instances = new();
    private readonly List<LocalWorld> _worlds = new();
    private readonly List<(string Name, CheckBox Box)> _worldChecks = new();
    private readonly Dictionary<string, TextBlock> _sizeTexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _debounce;

    private int _estimateToken;

    /// <summary>点了「开始上传」才有值；取消 / 关闭窗口时为 null。</summary>
    public UploadSelection? Selection { get; private set; }

    /// <summary>Avalonia XAML 加载器要求公开无参构造。</summary>
    public UploadOptionsWindow()
    {
        InitializeComponent();
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = RefreshEstimateAsync();
        };
        Closed += (_, _) => _debounce.Stop();
        _sizeTexts[CloudKeys.Saves] = SavesSize;
        _sizeTexts[CloudKeys.Settings] = SettingsSize;
        _sizeTexts[CloudKeys.Options] = OptionsSize;
        _sizeTexts[CloudKeys.Tasks] = TasksSize;
        _sizeTexts[CloudKeys.Maps] = MapsSize;
        _sizeTexts[CloudKeys.Screenshots] = ScreenshotsSize;
        _sizeTexts[CloudKeys.Mods] = ModsSize;
    }

    public UploadOptionsWindow(CmcPaths paths, IReadOnlyList<InstanceInfo> instances, string? currentInstanceId, string remoteDir)
        : this()
    {
        _paths = paths;
        _remoteDir = CloudSettings.NormalizeRemoteDir(remoteDir);
        _instances.AddRange(instances);
        PackageNameBox.Text = UploadSelection.DefaultPackageName();

        foreach (var instance in _instances)
        {
            InstanceBox.Items.Add(new ComboBoxItem
            {
                Content = $"{instance.Name}（{(instance.Summary.Length == 0 ? instance.Id : instance.Summary)}）",
                Tag = instance,
            });
        }

        var pick = _instances.FirstOrDefault(instance => instance.Id == currentInstanceId) ?? _instances.FirstOrDefault();
        if (pick is not null)
        {
            InstanceBox.SelectedIndex = _instances.IndexOf(pick);
        }
        else
        {
            SubtitleText.Text = "还没有任何整合包：请先在「下载」页安装一个版本。";
            StartButton.IsEnabled = false;
        }

        RefreshWorlds();
        UpdateRemotePathText();
        ScheduleEstimate();
    }

    private InstanceInfo? CurrentInstance =>
        (InstanceBox.SelectedItem as ComboBoxItem)?.Tag as InstanceInfo;

    private void OnInstanceChanged(object? sender, SelectionChangedEventArgs e)
    {
        RefreshWorlds();
        UpdateRemotePathText();
        ScheduleEstimate();
    }

    private void UpdateRemotePathText()
    {
        var instance = CurrentInstance;
        RemotePathText.Text = instance is null
            ? string.Empty
            : $"将上传到：{_remoteDir}/{instance.Id}/<包名>.zip（远端目录不存在会自动创建）";
    }

    /// <summary>世界列表跟着整合包走：每个整合包（隔离实例）有自己的 saves 目录。</summary>
    private void RefreshWorlds()
    {
        WorldsEmptyText.IsVisible = false;
        WorldList.Children.Clear();
        _worldChecks.Clear();
        _worlds.Clear();

        var instance = CurrentInstance;
        if (instance is null) return;
        if (_paths is null) return;

        try
        {
            _worlds.AddRange(CloudSaves.ListLocalWorlds(instance.GameDir(_paths)));
        }
        catch (Exception ex)
        {
            WorldList.Children.Add(new TextBlock
            {
                Text = "读取本地存档失败：" + ex.Message,
                Classes = { "tiny" },
            });
            return;
        }

        WorldsEmptyText.IsVisible = _worlds.Count == 0;
        WorldsTitle.Text = _worlds.Count == 0
            ? "选择要上传的世界"
            : $"选择要上传的世界（{_worlds.Count} 个，默认全选）";

        foreach (var world in _worlds)
        {
            var box = new CheckBox
            {
                IsChecked = true,
                Content = $"{world.LevelName}（目录 {world.Name} · {Humanize.Bytes(world.Size)}）",
                Tag = world.Name,
            };
            box.IsCheckedChanged += (_, _) => ScheduleEstimate();
            _worldChecks.Add((world.Name, box));
            WorldList.Children.Add(box);
        }
    }

    private void OnWorldsAll(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _worldChecks) box.IsChecked = true;
        ScheduleEstimate();
    }

    private void OnWorldsNone(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _worldChecks) box.IsChecked = false;
        ScheduleEstimate();
    }

    private void OnContentChanged(object? sender, RoutedEventArgs e)
    {
        // 「存档」没勾时世界列表整体收起（勾回来原来的勾选还在，不必重扫目录）。
        if (WorldsBox is not null) WorldsBox.IsVisible = SavesCheck.IsChecked != false;
        ScheduleEstimate();
    }

    private void OnPackageNameChanged(object? sender, TextChangedEventArgs e) => ScheduleEstimate();

    private void ScheduleEstimate()
    {
        if (SavesCheck is null) return; // 构造过程中控件还没挂好
        _debounce.Stop();
        _debounce.Start();
    }

    private UploadSelection? BuildSelection()
    {
        var instance = CurrentInstance;
        if (instance is null) return null;

        var selection = new UploadSelection
        {
            Instance = instance,
            PackageName = (PackageNameBox.Text ?? string.Empty).Trim(),
            Saves = SavesCheck.IsChecked == true,
            Settings = SettingsCheck.IsChecked == true,
            Options = OptionsCheck.IsChecked == true,
            Tasks = TasksCheck.IsChecked == true,
            Maps = MapsCheck.IsChecked == true,
            Screenshots = ScreenshotsCheck.IsChecked == true,
            Mods = ModsCheck.IsChecked == true,
        };
        foreach (var (name, box) in _worldChecks)
        {
            if (box.IsChecked == true) selection.Worlds.Add(name);
        }
        return selection;
    }

    /// <summary>实时大小估算：只枚举文件、不压缩，切勾选 280ms 防抖。</summary>
    private async Task RefreshEstimateAsync()
    {
        var token = ++_estimateToken;
        if (_paths is null) return;
        var selection = BuildSelection();
        if (selection is null)
        {
            EstimateText.Text = "先选一个整合包";
            return;
        }

        EstimateText.Text = "估算中…";
        PackagePlan plan;
        try
        {
            plan = await Task.Run(() => PackageBuilder.Collect(_paths, selection));
        }
        catch (Exception ex)
        {
            if (token == _estimateToken) EstimateText.Text = "估算失败：" + ex.Message;
            return;
        }

        if (token != _estimateToken) return; // 已经有更新的估算请求，丢弃旧结果

        EstimateText.Text = plan.TotalFiles == 0
            ? "没有可打包的文件（检查一下勾选）"
            : $"预计 {plan.TotalFiles} 个文件 · {Humanize.Bytes(plan.TotalBytes)}";

        foreach (var (key, text) in _sizeTexts)
        {
            var files = plan.FilesFor(key);
            text.Text = files == 0 ? "—" : $"{files} 个 · {Humanize.Bytes(plan.BytesFor(key))}";
        }

        // 存档那一行显示「已选世界 / 全部世界」，比只显示字节数有用。
        if (SavesCheck.IsChecked == true && _worldChecks.Count > 0)
        {
            var picked = _worldChecks.Count(item => item.Box.IsChecked == true);
            SavesSize.Text = $"{picked}/{_worldChecks.Count} 个世界 · {Humanize.Bytes(plan.BytesFor(CloudKeys.Saves))}";
        }
    }

    private void OnStart(object? sender, RoutedEventArgs e)
    {
        WarningText.IsVisible = false;
        var selection = BuildSelection();
        if (selection is null)
        {
            Warn("先选一个整合包。");
            return;
        }
        if (selection.Settings == false && selection.Saves == false && selection.Options == false &&
            selection.Tasks == false && selection.Maps == false && selection.Screenshots == false && selection.Mods == false)
        {
            Warn("至少勾一项要上传的内容。");
            return;
        }
        if (selection.Saves && _worldChecks.Count > 0 && _worldChecks.All(item => item.Box.IsChecked != true))
        {
            Warn("勾了「存档」但没有选世界：至少选一个，或者把「存档」取消。");
            return;
        }
        if (string.IsNullOrWhiteSpace(selection.PackageName))
        {
            selection.PackageName = UploadSelection.DefaultPackageName();
            PackageNameBox.Text = selection.PackageName;
        }

        Selection = selection;
        Close(true);
    }

    private void Warn(string message)
    {
        WarningText.Text = message;
        WarningText.IsVisible = true;
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Selection = null;
        Close(false);
    }

    /// <summary>按住空白处拖动窗口（无边框窗口的常规操作）。</summary>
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
