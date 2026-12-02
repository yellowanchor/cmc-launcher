using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 低完整性级别（Low IL）会话里系统文件对话框会阻塞 UI 线程且不显示窗口，
/// 这里提供一个内置的路径输入窗口作为兜底（目录 + 文件名 + 快捷目录）。
/// 正常权限下仍然走 IStorageProvider.SaveFilePickerAsync / OpenFilePickerAsync。
/// </summary>
public partial class PathPromptContent : UserControl
{
    private bool _overwriteArmed;

    public PathPromptContent()
    {
        InitializeComponent();
    }

    public void Configure(string title, string desc, bool open, string directory, string fileName,
        IReadOnlyList<(string Label, string Path)>? quickDirs, string confirmText)
    {
        PromptTitle.Text = title;
        PromptDesc.Text = desc;
        NameLabel.Text = open ? "文件名（要打开的文件）" : "文件名";
        ConfirmButton.Content = confirmText;
        DirectoryBox.Text = directory;
        NameBox.Text = fileName;
        QuickPanel.Children.Clear();
        if (quickDirs is not null)
        {
            foreach (var (label, path) in quickDirs)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var button = new Button { Content = label, Classes = { "ghost", "tiny" }, Tag = path, Margin = new Thickness(0, 0, 8, 8) };
                button.Click += (_, _) =>
                {
                    DirectoryBox.Text = path;
                    _overwriteArmed = false;
                    PromptError.Text = string.Empty;
                };
                QuickPanel.Children.Add(button);
            }
        }
    }

    public event Action<string>? Confirmed;

    private void OnCancel(object? sender, RoutedEventArgs e) => (TopLevel.GetTopLevel(this) as Window)?.Close();

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        var directory = (DirectoryBox.Text ?? string.Empty).Trim().TrimEnd('"');
        var name = (NameBox.Text ?? string.Empty).Trim().Trim('"');
        PromptError.Text = string.Empty;

        if (directory.Length == 0) { PromptError.Text = "请填写目录"; return; }
        if (name.Length == 0) { PromptError.Text = "请填写文件名"; return; }

        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(directory, name));
        }
        catch (Exception ex)
        {
            PromptError.Text = "路径无效：" + ex.Message;
            return;
        }

        var isOpen = string.Equals(ConfirmButton.Content as string, "打开", StringComparison.Ordinal);
        if (isOpen)
        {
            if (!File.Exists(full)) { PromptError.Text = "文件不存在：" + full; return; }
            Confirmed?.Invoke(full);
            return;
        }

        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(parent))
        {
            PromptError.Text = "路径无效：" + full;
            return;
        }

        try
        {
            if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
        }
        catch (Exception ex)
        {
            PromptError.Text = "无法创建目录：" + ex.Message;
            return;
        }

        if (File.Exists(full) && !_overwriteArmed)
        {
            _overwriteArmed = true;
            PromptError.Text = "文件已存在，再点一次「保存」覆盖它。";
            return;
        }

        Confirmed?.Invoke(full);
    }
}

public static class PathPrompt
{
    internal static IReadOnlyList<(string Label, string Path)> BuildQuickDirs(string instanceDir)
    {
        var list = new List<(string, string)>();
        var cache = Path.Combine(instanceDir, ".cache", "smoke");
        if (Directory.Exists(cache) || true) list.Add(("启动器缓存目录", cache));
        list.Add(("实例目录", instanceDir));
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop)) list.Add(("桌面", desktop));
        }
        catch { }
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home)) list.Add(("用户目录", home));
        }
        catch { }
        return list.Select(x => (x.Item1, x.Item2)).ToList();
    }

    public static async Task<string?> SaveAsync(Visual owner, string title, string desc, string defaultDirectory,
        string suggestedFileName, string instanceDir)
    {
        return await ShowAsync(owner, title, desc, false, defaultDirectory, suggestedFileName, "保存", instanceDir);
    }

    public static async Task<string?> OpenAsync(Visual owner, string title, string desc, string defaultDirectory,
        string suggestedFileName, string instanceDir)
    {
        return await ShowAsync(owner, title, desc, true, defaultDirectory, suggestedFileName, "打开", instanceDir);
    }

    private static async Task<string?> ShowAsync(Visual owner, string title, string desc, bool open, string directory,
        string fileName, string confirmText, string instanceDir)
    {
        var window = new Window
        {
            Title = title,
            Width = 560,
            Height = 330,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#070B10")),
        };

        var content = new PathPromptContent();
        content.Configure(title, desc, open, directory, fileName, BuildQuickDirs(instanceDir), confirmText);
        window.Content = content;

        string? result = null;
        content.Confirmed += path =>
        {
            result = path;
            window.Close();
        };

        var trace = Path.Combine(instanceDir, ".cache", "smoke", "pathprompt.log");
        void Trace(string text)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(trace)!);
                File.AppendAllText(trace, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\n");
            }
            catch { }
        }

        Trace("window created; content set");
        var parent = TopLevel.GetTopLevel(owner) as Window;
        Trace("parent=" + (parent is null ? "<null>" : parent.Title));
        try
        {
            if (parent is not null)
            {
                await window.ShowDialog(parent);
                Trace("ShowDialog returned");
            }
            else
            {
                window.Show();
                Trace("Show returned");
            }
        }
        catch (Exception ex)
        {
            Trace("show threw: " + ex.GetType().Name + ": " + ex.Message);
            throw;
        }

        Trace("result=" + (result ?? "<null>"));
        return result;
    }
}
