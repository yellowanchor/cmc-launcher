using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Theming;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 「更多」页（旧版 App.tsx:1724-1802 + HelpCard.tsx）。
///
/// 三个小节：工具与进度 / 帮助 / 关于。帮助文章从旧版 `src/renderer/src/help/*.md`
/// 原样搬过来，存在本文件的常量里（旧版是 `?raw` 导入，新版没有打包 md 的机制，
/// 复制成常量最省事，也不引入 Markdown 依赖），由下面几十行的迷你渲染器负责
/// 标题 / 列表 / 引用 / 代码块 / 粗体 / 行内代码 / 链接。
/// </summary>
public partial class MorePage : UserControl, ILauncherPage
{
    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private readonly Action<bool> _onShowLogPanel;
    private readonly SettingsStore _store;
    private readonly List<Button> _navButtons = new();
    private string _section = "tools";
    private string _helpTopic = "start";

    // 调色板复用 AppStyles 的颜色值（代码里建控件拿不到 StaticResource，直接写色值）
    private static IBrush BodyBrush => ThemeStore.Brush("TextSoftBrush", "#C7D3E2");
    private static IBrush MutedBrush => ThemeStore.Brush("MutedBrush", "#8A99AC");
    private static IBrush AccentBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush CodeBrush => ThemeStore.Brush("TerminalTextBrush", "#9FE8C0");
    private static IBrush TitleBrush => ThemeStore.Brush("TextBrush", "#E6EDF6");

    /// <summary>
    /// 无参构造：Avalonia 的 XAML 编译器要求根类型有公共无参构造函数，
    /// 运行时页面一律走下面带参数的构造函数，这里只在设计器/预编译时被实例化。
    /// </summary>
    public MorePage()
    {
        InitializeComponent();
        var paths = CmcPaths.Resolve(Array.Empty<string>());
        _paths = paths;
        _log = _ => { };
        _onShowLogPanel = _ => { };
        _store = SettingsStore.Open(paths);
        InitializePage();
    }

    public MorePage(CmcPaths paths, Action<string> log, Action<bool> onShowLogPanel)
    {
        InitializeComponent();
        _paths = paths;
        _log = log;
        _onShowLogPanel = onShowLogPanel;
        _store = SettingsStore.Open(paths);
        InitializePage();
    }

    private void InitializePage()
    {
        _navButtons.Add(NavTools);
        _navButtons.Add(NavHelp);
        _navButtons.Add(NavAbout);
        foreach (var button in _navButtons) UiOptions.AttachHover(button);

        ShowSection("tools");
        LoadShowLogSwitch();
        FillAbout();
        ShowHelp("start");
    }

    // ---------- ILauncherPage ----------

    /// <summary>
    /// 每次切到本页刷新一次：日志开关可能被别处（设置页）改过，
    /// 从磁盘读回来的才是事实。
    /// </summary>
    public void OnActivated()
    {
        LoadShowLogSwitch();
        FillAbout();
    }

    // ---------- 小节切换 ----------

    private void OnNavTools(object? sender, RoutedEventArgs e) => ShowSection("tools");

    private void OnNavHelp(object? sender, RoutedEventArgs e) => ShowSection("help");

    private void OnNavAbout(object? sender, RoutedEventArgs e) => ShowSection("about");

    private void ShowSection(string section)
    {
        _section = section;
        ToolsSection.IsVisible = section == "tools";
        HelpSection.IsVisible = section == "help";
        AboutSection.IsVisible = section == "about";

        NavTools.Classes.Set("active", section == "tools");
        NavHelp.Classes.Set("active", section == "help");
        NavAbout.Classes.Set("active", section == "about");
    }

    // ---------- 工具 ----------

    private void OnOpenMinecraftDir(object? sender, RoutedEventArgs e) => OpenDir(_paths.GameDir, ".minecraft");

    private void OnOpenLauncherDir(object? sender, RoutedEventArgs e) => OpenDir(_paths.DataDir, "启动器目录");

    private void OnOpenLogsDir(object? sender, RoutedEventArgs e) =>
        OpenDir(Path.Combine(_paths.DataDir, "logs"), "日志目录");

    private void OpenDir(string dir, string label)
    {
        // Shell.OpenFolder 在 Low IL 下会直接返回 false 并给出人能看懂的原因
        var ok = Shell.OpenFolder(dir, out var diagnostics);
        ToolStatusText.Text = ok
            ? $"已交给资源管理器打开{label}：{dir}"
            : $"打不开{label}：{diagnostics}";
        ToolStatusText.Foreground = ok ? MutedBrush : ThemeStore.Brush("DangerBrush", "#F87171");
        _log(ok ? $"打开{label}：{dir}" : $"打开{label}失败：{diagnostics}");
    }

    /// <summary>重新扫描 Java：用 SettingsStore 里已有的扫描逻辑（和设置页同一个实现）。</summary>
    private async void OnRescanJava(object? sender, RoutedEventArgs e)
    {
        RescanJavaButton.IsEnabled = false;
        ToolStatusText.Foreground = MutedBrush;
        ToolStatusText.Text = "正在扫描 Java…（本机常见位置 + PATH + 启动器 jdk 目录）";

        try
        {
            var current = _store.Text("javaPath");
            var found = await Task.Run(() => SettingsStore.ScanJava(_paths, current));

            JavaResultCard.IsVisible = true;
            JavaResultTitle.Text = found.Count == 0
                ? "没有扫描到任何 Java"
                : $"扫描到 {found.Count} 个候选 Java";

            if (found.Count == 0)
            {
                JavaResultText.Text = "可以点版本设置里的「下载 Java」，或手动把 java.exe 路径填进设置 → 本地 Java。";
            }
            else
            {
                var shown = found.Take(8).Select(c => c.Display).ToList();
                if (found.Count > shown.Count) shown.Add($"…还有 {found.Count - shown.Count} 个未列出");
                JavaResultText.Text = string.Join(Environment.NewLine, shown);
            }

            ToolStatusText.Text = $"Java 扫描完成：{found.Count} 个候选。";
            _log($"重新扫描 Java：{found.Count} 个候选");
        }
        catch (Exception error)
        {
            JavaResultCard.IsVisible = true;
            JavaResultTitle.Text = "扫描失败";
            JavaResultText.Text = error.Message;
            ToolStatusText.Text = "Java 扫描失败：" + error.Message;
            ToolStatusText.Foreground = ThemeStore.Brush("DangerBrush", "#F87171");
            _log("重新扫描 Java 失败：" + error.Message);
        }
        finally
        {
            RescanJavaButton.IsEnabled = true;
        }
    }

    // ---------- 运行日志开关 ----------

    private void LoadShowLogSwitch()
    {
        // 缺省 true：保持现有观感（日志区一直是显示的），显式关掉才收起
        var on = _store.Flag("showLogPanel", true);
        ShowLogSwitch.Content = on ? "开" : "关";
        ShowLogSwitch.Classes.Set("on", on);
    }

    private void OnToggleShowLog(object? sender, RoutedEventArgs e)
    {
        var on = !string.Equals(ShowLogSwitch.Content as string, "开", StringComparison.Ordinal);
        try
        {
            _store.Save(root => root["showLogPanel"] = on);
            ShowLogSwitch.Content = on ? "开" : "关";
            ShowLogSwitch.Classes.Set("on", on);
            _onShowLogPanel(on);          // 主窗口立刻显隐日志区
            ToolStatusText.Foreground = MutedBrush;
            ToolStatusText.Text = on ? "已显示运行日志。" : "已隐藏运行日志（下次启动仍保持）。";
            _log(on ? "显示运行日志：开" : "显示运行日志：关");
        }
        catch (Exception error)
        {
            ToolStatusText.Foreground = ThemeStore.Brush("DangerBrush", "#F87171");
            ToolStatusText.Text = "保存失败：" + error.Message;
            _log("保存 showLogPanel 失败：" + error.Message);
        }
    }

    // ---------- 关于 ----------

    private void FillAbout()
    {
        AboutName.Text = BuildInfo.Name;
        AboutTagline.Text = $"{BuildInfo.Version} · {BuildInfo.Tagline}";
        AboutVersion.Text = BuildInfo.Version;
        AboutDotNet.Text = BuildInfo.DotNetVersion;
        AboutAvalonia.Text = BuildInfo.AvaloniaVersion + "（" + BuildInfo.Architecture + "）";
        AboutSystem.Text = BuildInfo.OsDescription;
        AboutDataDir.Text = _paths.Root;
        AboutRepo.Text = BuildInfo.Repository;
    }

    // ---------- 帮助 ----------

    private void OnHelpStart(object? sender, RoutedEventArgs e) => ShowHelp("start");

    private void OnHelpModpack(object? sender, RoutedEventArgs e) => ShowHelp("modpack");

    private void OnHelpJava(object? sender, RoutedEventArgs e) => ShowHelp("java");

    private void OnHelpIssues(object? sender, RoutedEventArgs e) => ShowHelp("issues");

    private void ShowHelp(string topic)
    {
        _helpTopic = topic;
        HelpStart.Classes.Set("active", topic == "start");
        HelpModpack.Classes.Set("active", topic == "modpack");
        HelpJava.Classes.Set("active", topic == "java");
        HelpIssues.Classes.Set("active", topic == "issues");

        var markdown = topic switch
        {
            "modpack" => HelpModpackMd,
            "java" => HelpJavaMd,
            "issues" => HelpIssuesMd,
            _ => HelpStartMd
        };

        HelpContent.Children.Clear();
        RenderMarkdown(HelpContent, markdown);
    }

    // ---------- 迷你 Markdown 渲染 ----------
    //
    // 只支持旧版帮助文章用到的语法：# / ## / ### 标题、- 列表、1. 有序项、> 引用、
    // ``` 代码块、**粗体**、`行内代码`、[文字](链接)。够用就行，不引第三方库。

    private void RenderMarkdown(StackPanel host, string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();
        var i = 0;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            host.Children.Add(MakeParagraph(JoinLines(paragraph)));
            paragraph.Clear();
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                i++;
                continue;
            }

            // 围栏代码块：一直吃到下一个 ``` 为止
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var code = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;   // 跳过结束围栏

                host.Children.Add(new Border
                {
                    Background = ThemeStore.Brush("TerminalBgBrush", "#05080C"),
                    BorderBrush = ThemeStore.Brush("Ink700Brush", "#1D2937"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10),
                    Margin = new Thickness(0, 4, 0, 4),
                    Child = new TextBlock
                    {
                        Text = string.Join("\n", code),
                        FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                        FontSize = 12,
                        Foreground = CodeBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushParagraph();
                host.Children.Add(MakeHeading(trimmed[2..], 20, new Thickness(0, 0, 0, 8)));
                i++;
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal) || trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var level = trimmed.StartsWith("### ", StringComparison.Ordinal) ? 3 : 2;
                var text = level == 3 ? trimmed[4..] : trimmed[3..];
                host.Children.Add(MakeHeading(text, level == 3 ? 14 : 15.5, new Thickness(0, 12, 0, 4)));
                i++;
                continue;
            }

            // 引用：连续的 > 行合成一段
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var quoted = new List<string>();
                while (i < lines.Length)
                {
                    var t = lines[i].Trim();
                    if (!t.StartsWith("> ", StringComparison.Ordinal) && t != ">") break;
                    quoted.Add(t == ">" ? string.Empty : t[2..]);
                    i++;
                }

                host.Children.Add(new Border
                {
                    BorderBrush = ThemeStore.Brush("Ink700Brush", "#2A3A4C"),
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(10, 2, 0, 2),
                    Margin = new Thickness(0, 4, 0, 6),
                    Child = MakeParagraph(JoinLines(quoted), 13, MutedBrush)
                });
                continue;
            }

            // 列表项（- / * / 1. 都当一类，反正帮助文章只有一层）
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                host.Children.Add(MakeListItem("•", trimmed[2..]));
                i++;
                continue;
            }

            var ordered = System.Text.RegularExpressions.Regex.Match(trimmed, @"^(\d+)\.\s+(.*)$");
            if (ordered.Success)
            {
                FlushParagraph();
                host.Children.Add(MakeListItem(ordered.Groups[1].Value + ".", ordered.Groups[2].Value));
                i++;
                continue;
            }

            paragraph.Add(trimmed);
            i++;
        }

        FlushParagraph();
    }

    /// <summary>
    /// 合并同一段的多行。中文之间直接拼（插空格会显得断开），
    /// 只有两侧都是拉丁字符时才补一个空格——和浏览器渲染 Markdown 硬换行的效果一致。
    /// </summary>
    private static string JoinLines(List<string> lines)
    {
        var text = string.Empty;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (text.Length == 0) { text = line; continue; }

            var last = text[^1];
            var first = line[0];
            var needSpace = last < 0x80 && first < 0x80 && !char.IsPunctuation(last) && last != '`';
            text += needSpace ? " " + line : line;
        }

        return text;
    }

    private static TextBlock MakeHeading(string text, double size, Thickness margin) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeight.SemiBold,
        Foreground = TitleBrush,
        TextWrapping = TextWrapping.Wrap,
        Margin = margin
    };

    private static Control MakeListItem(string bullet, string text)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16,*"),
            Margin = new Thickness(0, 2, 0, 2)
        };
        var marker = new TextBlock
        {
            Text = bullet,
            FontSize = 13,
            Foreground = AccentBrush,
            VerticalAlignment = VerticalAlignment.Top
        };
        var body = MakeParagraph(text, 13, BodyBrush);
        Grid.SetColumn(marker, 0);
        Grid.SetColumn(body, 1);
        grid.Children.Add(marker);
        grid.Children.Add(body);
        return grid;
    }

    private static TextBlock MakeParagraph(string text, double size = 13, IBrush? foreground = null)
    {
        var block = new TextBlock
        {
            FontSize = size,
            Foreground = foreground ?? BodyBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(size * 1.65),
            Margin = new Thickness(0, 2, 0, 2)
        };
        AppendInlines(block.Inlines, text);
        return block;
    }

    /// <summary>把 **粗体** / `代码` / [文字](链接) 拆成 Inline。识别不了就当普通文字。</summary>
    private static void AppendInlines(InlineCollection target, string text)
    {
        var buffer = new System.Text.StringBuilder();
        var i = 0;

        void Flush()
        {
            if (buffer.Length == 0) return;
            target.Add(new Run { Text = buffer.ToString() });
            buffer.Clear();
        }

        while (i < text.Length)
        {
            // **粗体**
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    target.Add(new Run { Text = text[(i + 2)..end], FontWeight = FontWeight.SemiBold });
                    i = end + 2;
                    continue;
                }
            }

            // `行内代码`
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    target.Add(new Run
                    {
                        Text = text[(i + 1)..end],
                        FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                        FontSize = 12,
                        Foreground = CodeBrush
                    });
                    i = end + 1;
                    continue;
                }
            }

            // [文字](链接)：只做样子（强调色 + 下划线），不拦点击——帮助里唯一的链接是 GitHub issue 页
            if (text[i] == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close > i + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var paren = text.IndexOf(')', close + 2);
                    if (paren > close + 2)
                    {
                        Flush();
                        target.Add(new Run
                        {
                            Text = text[(i + 1)..close],
                            Foreground = AccentBrush,
                            TextDecorations = TextDecorations.Underline
                        });
                        target.Add(new Run { Text = " " + text[(close + 2)..paren], FontSize = 11, Foreground = MutedBrush });
                        i = paren + 1;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
            i++;
        }

        Flush();
    }

    // ---------- 帮助文章正文（逐字来自旧版 src/renderer/src/help/*.md） ----------

    private const string HelpStartMd = """
# 第一次启动

1. 启动器会自动找 Java；找不到时会下载一个合适的 JDK 到 `CMC/jdk/`。
2. 「下载 → 原版游戏」选一个版本装上，左下角进度条走完就能启动。
3. 「账户」里点 `+` 添加离线账户，名字随意，仅本地使用。

> 数据都在启动器目录里：`.minecraft` 是游戏数据，`CMC` 是启动器的配置、日志和缓存。
> 换电脑直接把整个目录拷走即可。
""";

    private const string HelpJavaMd = """
# Java 与内存

- 1.12.2 及更早用 Java 8，1.16.5 用 8/11，1.17+ 用 17，1.20.5+ 用 21。
- 「设置 → 本地 Java」可以手动指定；默认自动选择，版本不匹配时会自动下载。
- 内存不是越大越好：整合包给 4–8 GB 通常够用，超过物理内存一半反而更卡。
- 进游戏卡顿可以试试「设置 → 进程优先级 → 高」，以及开启内存优化。
""";

    private const string HelpModpackMd = """
# 装整合包

- 直接把 `.zip` / `.mrpack` / `.7z` 拖进窗口。
- 也可以「下载 → 整合包 → 选择整合包…」。

索引型整合包（`.mrpack`）会装成一个独立版本，文件在
`versions/<版本名>/`，不会和别的整合包互相污染。

启动器自己导出时会生成标准 `.mrpack`：能在 Modrinth 查到的 Mod
只写哈希和下载地址，查不到的放进 `overrides/`，Prism 等启动器也能装。
""";

    private const string HelpIssuesMd = """
# 出问题了

## 游戏起不来
先看右下角提示，再打开版本设置 → 日志文件夹里的 `latest.log`；
开了 AI 分析的话，「AI 分析」页会有一份中文报告。

## 启动器打不开
删掉 `CMC/logs` 里最近的日志再试；仍然不行就把日志发到
[GitHub Issues](https://github.com/yellowanchor/cmc-launcher/issues)。

## 皮肤不显示
离线皮肤走资源包 + CustomSkinLoader：装成资源包后要在「选项 → 资源包」
里确认 `CMC-<玩家名>` 在右侧；装了 CustomSkinLoader 的整合包会额外写
`CustomSkinLoader/LocalSkin/skins/<玩家名>.png`。
""";
}
