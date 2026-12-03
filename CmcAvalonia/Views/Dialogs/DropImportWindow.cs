using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Install;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Core.Theming;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 拖放导入的确认框。两种形态：
/// <list type="bullet">
/// <item>整合包：展示探测到的格式 / MC 版本 / 加载器，只让用户确认实例名（重名自动顺延）。</item>
/// <item>模组：让用户选一个已有实例，把 jar / zip 复制进它的 mods/。</item>
/// </list>
/// 纯代码构建（和 <c>ModpackImportDialog</c> 一样），不依赖 XAML 编译。
/// </summary>
public sealed class DropImportWindow : Window
{
    private static IBrush TextColor => ThemeStore.Brush("TextBrush", "#E6EDF6");
    private static IBrush DimColor => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush FailColor => ThemeStore.Brush("DangerBrush", "#F87171");
    private static IBrush AccentColor => ThemeStore.Brush("AccentBrush", "#3DD68C");

    private readonly DropProbeResult _probe;
    private readonly CmcPaths _paths;
    private readonly TextBox? _nameBox;
    private readonly ComboBox? _instanceBox;
    private readonly TextBlock _errorText;
    private readonly TextBlock? _nameHint;
    private readonly TextBlock? _targetText;
    private readonly Button _confirm;
    private readonly IReadOnlyList<InstanceInfo> _instances;

    private DropImportWindow(DropProbeResult probe, CmcPaths paths, IReadOnlyList<InstanceInfo> instances, bool packMode, bool isolation)
    {
        _probe = probe;
        _paths = paths;
        _instances = instances;

        Title = packMode ? "导入整合包" : "安装模组";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeStore.Brush("Ink850Brush", "#0B1219");

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(18, 16, 18, 16) };

        body.Children.Add(new TextBlock
        {
            Text = packMode ? "导入整合包" : "安装模组",
            Foreground = TextColor,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
        });
        body.Children.Add(new TextBlock
        {
            Text = probe.FileName,
            Foreground = TextColor,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        body.Children.Add(new TextBlock
        {
            Text = probe.KindLabel + (probe.Message.Length > 0 ? " · " + probe.Message : string.Empty),
            Foreground = probe.Kind == DropKind.Unsupported ? FailColor : AccentColor,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });

        _errorText = new TextBlock
        {
            Foreground = FailColor,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        _confirm = new Button
        {
            Content = packMode ? "开始导入" : "复制到 mods",
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0),
        };
        _confirm.Classes.Add("primary");

        if (packMode)
        {
            body.Children.Add(Caption("目标 MC 版本"));
            body.Children.Add(new Border
            {
                Child = new TextBlock
                {
                    Text = probe.McVersion.Length > 0 ? probe.McVersion : "包内未声明（导入时会失败）",
                    Foreground = probe.McVersion.Length > 0 ? TextColor : ThemeStore.Brush("WarningBrush", "#FBBF24"),
                    FontSize = 12,
                },
                Background = ThemeStore.Brush("Ink900Brush", "#080D13"),
                BorderBrush = ThemeStore.Brush("Ink700Brush", "#1D2937"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
            });

            body.Children.Add(Caption("加载器"));
            body.Children.Add(new Border
            {
                Child = new TextBlock
                {
                    Text = probe.LoaderLabel,
                    Foreground = TextColor,
                    FontSize = 12,
                },
                Background = ThemeStore.Brush("Ink900Brush", "#080D13"),
                BorderBrush = ThemeStore.Brush("Ink700Brush", "#1D2937"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
            });

            body.Children.Add(Caption("实例名称"));
            _nameBox = new TextBox
            {
                Text = SuggestedName(probe),
                Watermark = "新实例的名字",
                Classes = { "field" },
            };
            _nameBox.TextChanged += (_, _) => RefreshNameHint();
            body.Children.Add(_nameBox);

            _nameHint = new TextBlock
            {
                Foreground = DimColor,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            body.Children.Add(_nameHint);

            body.Children.Add(new TextBlock
            {
                Text = isolation
                    ? "版本隔离已开启：会写到 versions/<名字>/。"
                    : "版本隔离已关闭：仍会实例化到 versions/<名字>/（整合包始终单独成实例）。",
                Foreground = isolation ? DimColor : ThemeStore.Brush("WarningBrush", "#FBBF24"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            body.Children.Add(Caption("放到哪个实例的 mods"));
            _instanceBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = instances.Select(InstanceLabel).ToList(),
            };
            if (instances.Count > 0) _instanceBox.SelectedIndex = 0;

            _instanceBox.SelectionChanged += (_, _) => RefreshModTarget();
            body.Children.Add(_instanceBox);

            _targetText = new TextBlock
            {
                Foreground = DimColor,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            body.Children.Add(_targetText);

            if (probe.Kind == DropKind.ModZip)
            {
                body.Children.Add(new TextBlock
                {
                    Text = "注意：Minecraft 只加载 mods/ 里的 .jar，zip 会原样复制过去；如果 zip 里是 Mod，请先把 .jar 解压出来再拖。",
                    Foreground = ThemeStore.Brush("WarningBrush", "#FBBF24"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            if (instances.Count == 0)
            {
                _confirm.IsEnabled = false;
                _errorText.Text = "还没有任何实例，请先在「下载」页安装原版或导入一个整合包。";
                _errorText.IsVisible = true;
            }

            RefreshModTarget();
        }

        var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Classes.Add("ghost");
        cancel.Click += (_, _) => Close(false);

        _confirm.Click += (_, _) => Submit();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_confirm);

        body.Children.Add(_errorText);
        body.Children.Add(buttons);

        Content = new Border
        {
            BorderBrush = ThemeStore.Brush("Ink700Brush", "#1D2937"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(10),
            Background = ThemeStore.Brush("Ink850Brush", "#0E1620"),
            Child = body,
        };

        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) Close(false);
        };

        if (packMode) RefreshNameHint();
    }

    /// <summary>用户确认后的实例名（已按现有重名规则顺延）。</summary>
    public string InstanceName { get; private set; } = string.Empty;

    /// <summary>模组模式下选中的实例 Id。</summary>
    public string TargetInstanceId { get; private set; } = string.Empty;

    public bool Confirmed { get; private set; }

    /// <summary>整合包模式：确认实例名。</summary>
    public static DropImportWindow ForModpack(DropProbeResult probe, CmcPaths paths, bool isolation) =>
        new(probe, paths, Array.Empty<InstanceInfo>(), packMode: true, isolation);

    /// <summary>模组模式：选择目标实例。</summary>
    public static DropImportWindow ForMod(DropProbeResult probe, CmcPaths paths, IReadOnlyList<InstanceInfo> instances) =>
        new(probe, paths, instances, packMode: false, isolation: true);

    public System.Threading.Tasks.Task<bool> ShowAsync(Window owner) => ShowDialog<bool>(owner);

    private static string SuggestedName(DropProbeResult probe)
    {
        var fromFile = ModpackImporter.DefaultInstanceName(probe.Path);
        if (fromFile.Length > 0) return fromFile;
        var fromPack = Fs.SanitizeName(probe.PackName);
        return fromPack.Length > 0 ? fromPack : "新实例";
    }

    private static string InstanceLabel(InstanceInfo instance)
    {
        var name = instance.Name.Length > 0 ? instance.Name : instance.Id;
        return name == instance.Id ? name : $"{name}（{instance.Id}）";
    }

    private void RefreshNameHint()
    {
        if (_nameBox is null || _nameHint is null) return;
        var desired = Fs.SanitizeName(_nameBox.Text ?? string.Empty);
        if (desired.Length == 0)
        {
            _nameHint.Text = "实例名不能为空。";
            _nameHint.Foreground = FailColor;
            return;
        }

        var unique = Fs.UniqueVersionId(_paths, desired);
        if (unique == desired)
        {
            _nameHint.Text = $"将创建实例：{unique}";
            _nameHint.Foreground = DimColor;
        }
        else
        {
            _nameHint.Text = $"「{desired}」已存在，会自动顺延为：{unique}";
            _nameHint.Foreground = ThemeStore.Brush("WarningBrush", "#FBBF24");
        }
    }

    private void RefreshModTarget()
    {
        var instance = SelectedInstance();
        if (_targetText is not null)
        {
            _targetText.Text = instance is null
                ? string.Empty
                : "将复制到：" + Path.Combine(instance.GameDir(_paths), "mods", _probe.FileName);
        }
    }

    private InstanceInfo? SelectedInstance()
    {
        if (_instanceBox is null) return null;
        var index = _instanceBox.SelectedIndex;
        return index >= 0 && index < _instances.Count ? _instances[index] : null;
    }

    private void Submit()
    {
        if (_nameBox is not null)
        {
            var desired = Fs.SanitizeName(_nameBox.Text ?? string.Empty);
            if (desired.Length == 0)
            {
                _errorText.Text = "先给新实例起个名字。";
                _errorText.IsVisible = true;
                return;
            }

            InstanceName = Fs.UniqueVersionId(_paths, desired);
            Confirmed = true;
            Close(true);
            return;
        }

        var instance = SelectedInstance();
        if (instance is null)
        {
            _errorText.Text = "先选一个实例。";
            _errorText.IsVisible = true;
            return;
        }

        TargetInstanceId = instance.Id;
        Confirmed = true;
        Close(true);
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        Foreground = DimColor,
        FontSize = 12,
        Margin = new Thickness(0, 4, 0, 0),
    };
}
