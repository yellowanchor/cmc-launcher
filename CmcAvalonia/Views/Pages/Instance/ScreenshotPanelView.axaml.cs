using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Pages.Instance;

/// <summary>截图缩略图条目：Thumb 按需异步填充，避免一次性解码全尺寸。</summary>
public sealed class ShotItem : INotifyPropertyChanged
{
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Meta { get; init; } = string.Empty;

    private Bitmap? _thumb;
    public Bitmap? Thumb
    {
        get => _thumb;
        set
        {
            _thumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>版本设置 → 截图。扫 screenshots/*.png|jpg，360px 缩略图缓存到 CMC/cache/shots。</summary>
public partial class ScreenshotPanelView : UserControl
{
    private const int ThumbWidth = 360;
    private const int LightboxWidth = 1600;

    private CmcPaths _paths = null!;
    private InstanceInfo _instance = null!;
    private readonly ObservableCollection<ShotItem> _items = new();
    private int _generation;

    public ScreenshotPanelView()
    {
        InitializeComponent();
        ShotsList.ItemsSource = _items;
    }

    public void Attach(CmcPaths paths, InstanceInfo instance)
    {
        _paths = paths;
        _instance = instance;
        Refresh();
    }

    public string ScreenshotDir => Path.Combine(_instance.GameDir(_paths), "screenshots");

    public async void Refresh()
    {
        if (_instance is null) return;
        var gen = ++_generation;
        var files = new List<FileInfo>();
        try
        {
            var dir = ScreenshotDir;
            if (Directory.Exists(dir))
            {
                files = Directory.GetFiles(dir)
                    .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                                || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                                || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();
            }
        }
        catch
        {
            files = new List<FileInfo>();
        }
        if (gen != _generation) return;

        _items.Clear();
        EmptyPanel.IsVisible = files.Count == 0;
        CountText.Text = files.Count == 0 ? string.Empty : $"{files.Count} 张";
        HeaderHintText.Text = ScreenshotDir;
        EmptyHintText.Text = "在游戏里按 F2 截的图会自动出现在这里。";

        foreach (var file in files)
        {
            var item = new ShotItem
            {
                Path = file.FullName,
                Name = file.Name,
                Meta = $"{file.LastWriteTime:yyyy-MM-dd HH:mm} · {FormatSize(file.Length)}",
            };
            _items.Add(item);
            var thumb = await LoadThumbAsync(file);
            if (gen != _generation) return;
            item.Thumb = thumb;
        }
    }

    private async Task<Bitmap?> LoadThumbAsync(FileInfo file)
    {
        try
        {
            var cacheDir = Path.Combine(_paths.DataDir, "cache", "shots");
            var key = Sha1($"{file.FullName}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{ThumbWidth}");
            var cachePath = Path.Combine(cacheDir, key + ".png");
            if (File.Exists(cachePath))
            {
                var cached = await Task.Run(() =>
                {
                    try { return new Bitmap(cachePath); } catch { return null; }
                });
                if (cached is not null) return cached;
            }

            return await Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(cacheDir);
                    using var stream = File.OpenRead(file.FullName);
                    using var bitmap = Bitmap.DecodeToWidth(stream, ThumbWidth, BitmapInterpolationMode.MediumQuality);
                    if (bitmap is null) return null;
                    bitmap.Save(cachePath);
                    return new Bitmap(cachePath);
                }
                catch
                {
                    return null;
                }
            });
        }
        catch
        {
            return null;
        }
    }

    private static string Sha1(string text)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.0") + " KB",
        _ => (bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB",
    };

    private void OnRefresh(object? sender, RoutedEventArgs e) => Refresh();

    private void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        var dir = ScreenshotDir;
        try { Directory.CreateDirectory(dir); } catch { /* ignore */ }
        Shell.OpenFolder(dir, out _);
    }

    private async void OnShotClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ShotItem item }) return;
        await OpenLightboxAsync(item);
    }

    private async Task OpenLightboxAsync(ShotItem item)
    {
        Bitmap? full = null;
        try
        {
            full = await Task.Run(() =>
            {
                try
                {
                    using var stream = File.OpenRead(item.Path);
                    return Bitmap.DecodeToWidth(stream, LightboxWidth, BitmapInterpolationMode.HighQuality);
                }
                catch
                {
                    return null;
                }
            });
        }
        catch
        {
            full = null;
        }

        var window = new Window
        {
            Title = item.Name,
            Width = 1000,
            Height = 760,
            MinWidth = 480,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#070B10"),
        };

        var nameText = new TextBlock
        {
            Text = item.Name,
            FontSize = 13,
            Foreground = Brush.Parse("#E6EDF6"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var metaText = new TextBlock
        {
            Text = item.Meta,
            FontSize = 11,
            Foreground = Brush.Parse("#8A99AC"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var revealButton = new Button { Content = "打开所在目录", Classes = { "ghost" } };
        revealButton.Click += (_, _) =>
        {
            Shell.RevealInFolder(item.Path, out var diagnostics);
            if (!string.IsNullOrEmpty(diagnostics)) metaText.Text = diagnostics;
        };
        var closeButton = new Button { Content = "关闭", Classes = { "ghost" } };
        closeButton.Click += (_, _) => window.Close();

        var topBar = new Border
        {
            Padding = new Thickness(14, 10),
            Background = Brush.Parse("#0B1018"),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children = { nameText, metaText },
                    },
                },
            },
        };
        if (topBar.Child is Grid grid)
        {
            Grid.SetColumn(revealButton, 1);
            Grid.SetColumn(closeButton, 2);
            revealButton.Margin = new Thickness(0, 0, 8, 0);
            grid.Children.Add(revealButton);
            grid.Children.Add(closeButton);
        }

        var imageArea = new Border
        {
            Background = Brush.Parse("#04070B"),
            Child = full is null
                ? (Control)new TextBlock
                {
                    Text = "无法读取这张截图。",
                    Foreground = Brush.Parse("#F87171"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
                : new Image { Source = full, Stretch = Stretch.Uniform, Margin = new Thickness(10) },
        };

        var dock = new Avalonia.Controls.DockPanel { LastChildFill = true };
        Avalonia.Controls.DockPanel.SetDock(topBar, Avalonia.Controls.Dock.Top);
        dock.Children.Add(topBar);
        dock.Children.Add(imageArea);
        window.Content = dock;

        window.Closed += (_, _) => full?.Dispose();
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is not null) await window.ShowDialog(owner);
        else window.Show();
    }
}
