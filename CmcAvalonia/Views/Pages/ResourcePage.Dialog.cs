using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Dialogs;
using CmcAvalonia.Views.Pages.Instance;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 整合包导入对话框（旧版本会话框的替代）：包路径 + 实例名 + 识别结果。
/// 本机 Low 完整性跑不了系统文件对话框，所以路径输入框才是主入口，「浏览…」只是补一个内置选择器。
/// </summary>
public sealed class ModpackImportDialog : Window
{
    private static IBrush TextColor => ThemeStore.Brush("TextBrush", "#E6EDF6");
    private static IBrush DimColor => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush FailColor => ThemeStore.Brush("DangerBrush", "#F87171");
    private static IBrush AccentColor => ThemeStore.Brush("AccentBrush", "#3DD68C");

    private readonly TextBox _pathBox;
    private readonly TextBox _nameBox;
    private readonly TextBlock _detectText;
    private readonly TextBlock _errorText;
    private readonly string _quickDir;
    private bool _nameEdited;

    public ModpackImportDialog(string sourcePath, string instanceName, bool isolation, string quickDir)
    {
        _quickDir = quickDir ?? string.Empty;

        Title = "导入整合包";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeStore.Brush("Ink850Brush", "#0B1219");

        _pathBox = new TextBox
        {
            Text = sourcePath ?? string.Empty,
            Watermark = @"例：G:\mc启动器\CMC\.cache\smoke\test-import.mrpack",
            Classes = { "field" },
        };
        _pathBox.TextChanged += (_, _) => OnPathChanged();

        _nameBox = new TextBox { Text = instanceName ?? string.Empty, Watermark = "新实例的名字", Classes = { "field" } };
        _nameBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_nameBox.Text)) _nameEdited = true;
        };

        _detectText = new TextBlock { Text = "支持 .mrpack / CurseForge 导出的 .zip / 直接打包的 .zip / 懒人包文件夹", Foreground = DimColor, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        _errorText = new TextBlock { Foreground = FailColor, FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        browse.Classes.Add("ghost");
        browse.Click += async (_, _) => await BrowseAsync();

        var pathRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        pathRow.Children.Add(_pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Classes.Add("ghost");
        cancel.Click += (_, _) => Close(false);

        var confirm = new Button { Content = "开始导入", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 0, 0) };
        confirm.Classes.Add("primary");
        confirm.Click += (_, _) => Submit();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 0 };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(18, 16, 18, 16) };
        body.Children.Add(new TextBlock { Text = "导入本地整合包", Foreground = TextColor, FontSize = 15, FontWeight = FontWeight.SemiBold });
        body.Children.Add(new TextBlock
        {
            Text = "会装成一个新实例：先按包里的依赖装原版 + 加载器，再下载 Mod、解压覆盖文件。",
            Foreground = DimColor,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });

        body.Children.Add(Caption("整合包路径（.mrpack / .zip / 文件夹）"));
        body.Children.Add(pathRow);
        body.Children.Add(_detectText);

        body.Children.Add(Caption("实例名称"));
        body.Children.Add(_nameBox);

        body.Children.Add(new TextBlock
        {
            Text = isolation
                ? "版本隔离已开启：会写到 versions/<名字>/。"
                : "版本隔离已关闭：仍会实例化到 versions/<名字>/（旧版语义：整合包始终单独成实例）。",
            Foreground = isolation ? DimColor : ThemeStore.Brush("WarningBrush", "#FBBF24"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });

        body.Children.Add(_errorText);
        body.Children.Add(buttons);

        var frame = new Border
        {
            BorderBrush = ThemeStore.Brush("Ink700Brush", "#1D2937"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(10),
            Background = ThemeStore.Brush("Ink850Brush", "#0E1620"),
            Child = body,
        };

        Content = frame;

        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) Close(false);
        };

        OnPathChanged();
    }

    public string SourcePath { get; private set; } = string.Empty;

    public string InstanceName { get; private set; } = string.Empty;

    public bool Confirmed { get; private set; }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        Foreground = DimColor,
        FontSize = 12,
        Margin = new Thickness(0, 4, 0, 0),
    };

    private void OnPathChanged()
    {
        var path = (_pathBox.Text ?? string.Empty).Trim().Trim('"');
        if (path.Length == 0)
        {
            _detectText.Text = "支持 .mrpack / CurseForge 导出的 .zip / 直接打包的 .zip / 懒人包文件夹";
            _detectText.Foreground = DimColor;
        }
        else
        {
            ModpackFormat format;
            try
            {
                format = ModpackImporter.Detect(path);
            }
            catch (Exception error)
            {
                format = ModpackFormat.Unknown;
                _detectText.Text = "读取失败：" + error.Message;
                _detectText.Foreground = FailColor;
                return;
            }

            if (format == ModpackFormat.Unknown)
            {
                _detectText.Text = File.Exists(path) || Directory.Exists(path)
                    ? "无法识别：这个文件/目录不像整合包（需要 modrinth.index.json、manifest.json，或有 mods/ 等目录）。"
                    : "路径不存在。";
                _detectText.Foreground = FailColor;
            }
            else
            {
                _detectText.Text = "识别到：" + ModpackImportResult.FormatLabel(format);
                _detectText.Foreground = AccentColor;
            }
        }

        if (!_nameEdited)
        {
            _nameBox.Text = path.Length == 0 ? string.Empty : ModpackImporter.DefaultInstanceName(path);
        }
    }

    private async System.Threading.Tasks.Task BrowseAsync()
    {
        try
        {
            var startDirectory = _quickDir.Length > 0 ? _quickDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var picked = await PathPrompt.OpenAsync(
                this,
                "选择整合包",
                "选 .mrpack / .zip；懒人包请选文件夹（这里没有系统对话框，直接输路径也行）",
                startDirectory,
                string.Empty,
                _quickDir);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _pathBox.Text = picked;
            }
        }
        catch (Exception)
        {
            // 内置选择器不可用就算了，路径框还能手填。
        }
    }

    private void Submit()
    {
        var path = (_pathBox.Text ?? string.Empty).Trim().Trim('"');
        if (path.Length == 0)
        {
            Fail("先填写整合包路径。");
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            Fail("路径不存在：" + path);
            return;
        }

        ModpackFormat format;
        try
        {
            format = ModpackImporter.Detect(path);
        }
        catch (Exception error)
        {
            Fail("读取整合包失败：" + error.Message);
            return;
        }

        if (format == ModpackFormat.Unknown)
        {
            Fail("无法识别这个整合包：支持 .mrpack、CurseForge 导出的 .zip、直接打包 .minecraft 的 .zip，以及懒人包文件夹。");
            return;
        }

        var name = (_nameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0) name = ModpackImporter.DefaultInstanceName(path);

        SourcePath = path;
        InstanceName = name;
        Confirmed = true;
        Close(true);
    }

    private void Fail(string message)
    {
        _errorText.Text = message;
        _errorText.IsVisible = true;
    }
}
