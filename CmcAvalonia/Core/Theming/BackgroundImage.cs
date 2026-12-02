using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Theming;

/// <summary>
/// 启动器背景图（旧版 settings.backgroundImage）。
///
/// 旧版把用户选的图片复制成 `CMC/background/wallpaper<ext>` 并把**绝对路径**写进 settings；
/// 新版改成「保留原文件名放进 `CMC/background/`，settings 只存文件名」——启动器被整个
/// 搬走（换盘、拷贝给别人）时背景图仍然有效。现在支持多张（theme.json 里是 paths 数组）。
///
/// 本会话是 Low 完整性（系统文件对话框不可用），所以选图走这里自带的一个
/// 「粘贴路径」小窗口，而不是 TopLevel.StorageProvider；多张 = 文本框里每行一个路径。
/// </summary>
public static class BackgroundImage
{
    /// <summary>允许的图片后缀（Avalonia 的 Bitmap 能解码的子集）。</summary>
    private static readonly string[] AllowedExtensions = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };

    /// <summary>背景图目录：`CMC/background/`（与旧版一致）。</summary>
    public static string Dir(CmcPaths paths) => Path.Combine(paths.DataDir, "background");

    /// <summary>
    /// 把 settings 里存的文件名还原成绝对路径；文件不存在 / 名为空时返回 null
    /// （背景图被用户手动删掉时主窗口就退回纯色）。
    /// </summary>
    public static string? Resolve(CmcPaths paths, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        // 只取文件名部分，防止 settings 被手改成 `../../evil.png` 之类的越界路径
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var full = Path.Combine(Dir(paths), name);
        return File.Exists(full) ? full : null;
    }

    /// <summary>把一张外部图片复制进背景目录，返回文件名 / 错误信息。</summary>
    public static (string? FileName, string? Error) Import(CmcPaths paths, string sourcePath)
    {
        sourcePath = (sourcePath ?? string.Empty).Trim().Trim('"');
        if (sourcePath.Length == 0) return (null, "请输入图片路径");
        if (!File.Exists(sourcePath)) return (null, "找不到这个文件：" + sourcePath);

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
            return (null, "只支持 png / jpg / webp / bmp / gif：" + ext);

        try
        {
            var name = Path.GetFileName(sourcePath);
            var dir = Dir(paths);
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, name);
            // 目标就是源文件时不复制（File.Copy 自己拷自己会抛 IOException）
            if (!string.Equals(Path.GetFullPath(dest), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourcePath, dest, overwrite: true);

            // 同名不同后缀的历史文件留着没用，顺手清掉，免得 background 目录越堆越多
            foreach (var old in Directory.EnumerateFiles(dir, "wallpaper*")) TryDelete(old);

            return (name, null);
        }
        catch (Exception ex)
        {
            return (null, "复制失败：" + ex.Message);
        }
    }

    /// <summary>删除某个背景文件（清空背景时调用）。文件已不在也算成功。</summary>
    public static void Delete(CmcPaths paths, string? fileName)
    {
        var full = Resolve(paths, fileName);
        if (full is not null) TryDelete(full);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 被占用就留着，不影响功能 */ }
    }

    /// <summary>
    /// 弹一个「粘贴/输入图片路径」的小窗口。返回用户确认的路径；取消返回 null。
    ///
    /// 用代码搭窗口而不是 XAML：只在这里用一次，省一个 axaml 文件；主题样式（Fluent）
    /// 是应用级的，代码建的控件照样有样式。
    /// </summary>
    public static async Task<string?> PromptPathAsync(Window owner, string title, string description, string initialText = "")
    {
        var picked = await PromptPathsAsync(owner, title, description, initialText, "使用这张图片");
        return picked.Count > 0 ? picked[0] : null;
    }

    /// <summary>
    /// 多张版本（「添加图片…」用）：文本框支持多行，每行一个完整路径（也可以用分号隔开），
    /// 一次导入多张 —— Low 完整性会话里没有系统文件对话框，这就是本机的「多选」实现。
    /// </summary>
    public static async Task<IReadOnlyList<string>> PromptPathsAsync(
        Window owner,
        string title,
        string description,
        string initialText = "",
        string confirmText = "添加图片")
    {
        var result = new TaskCompletionSource<IReadOnlyList<string>>();

        var box = new TextBox
        {
            Text = initialText,
            Watermark = "例如 G:\\图片\\bg1.png（每行一个，可多行）",
            Margin = new Thickness(0, 0, 0, 10),
            FontSize = 14,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 96,
            VerticalContentAlignment = VerticalAlignment.Top
        };

        var error = new TextBlock
        {
            Foreground = ThemeStore.Brush("DangerBrush", "#F87171"),
            FontSize = 12,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var ok = new Button { Content = confirmText, Classes = { "primary" }, IsDefault = true };
        var cancel = new Button { Content = "取消", Classes = { "ghost" }, IsCancel = true };

        var win = new Window
        {
            Title = title,
            Width = 660,
            Height = 360,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018")
        };

        void Finish(IReadOnlyList<string> value)
        {
            if (!result.TrySetResult(value)) return;
            win.Close();
        }

        ok.Click += (_, _) =>
        {
            var paths = SplitPaths(box.Text);
            if (paths.Count == 0)
            {
                error.Text = "请至少输入一个图片路径";
                error.IsVisible = true;
                return;
            }

            var missing = paths.FirstOrDefault(p => !File.Exists(p));
            if (missing is not null)
            {
                error.Text = "找不到这个文件：" + missing;
                error.IsVisible = true;
                return;
            }

            Finish(paths);
        };
        cancel.Click += (_, _) => Finish(Array.Empty<string>());
        win.Closed += (_, _) => result.TrySetResult(Array.Empty<string>());

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeStore.Brush("MutedBrush", "#8A93A3"),
            Margin = new Thickness(0, 0, 0, 12)
        });
        panel.Children.Add(box);
        panel.Children.Add(error);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, ok }
        });
        win.Content = panel;

        // 打开后把焦点给输入框并全选，用户可以直接 Ctrl+V
        win.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Background);

        await win.ShowDialog(owner);
        return await result.Task;
    }

    /// <summary>把文本框内容拆成路径列表：换行 / 分号分隔，去掉空行和两侧引号。</summary>
    public static List<string> SplitPaths(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var raw in text.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = raw.Trim().Trim('"').Trim();
            if (path.Length == 0) continue;
            if (list.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            list.Add(path);
        }
        return list;
    }
}
