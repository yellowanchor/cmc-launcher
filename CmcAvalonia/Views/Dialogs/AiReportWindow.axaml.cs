using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CmcAvalonia.Core.Ai;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Theming;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// AI 崩溃报告阅读窗：六节 Markdown 简渲染 + 来源标记 + 缺节提示 + 打开目录 / 删除。
/// 只读文件，不发任何请求。
/// </summary>
public partial class AiReportWindow : Window
{
    private static IBrush BodyBrush => ThemeStore.Brush("TextSoftBrush", "#C7D3E2");
    private static IBrush HeadBrush => ThemeStore.Brush("TextBrush", "#E6EDF6");
    private static IBrush MutedBrush => ThemeStore.Brush("MutedBrush", "#8B9BB0");
    private static IBrush OkBrush => ThemeStore.Brush("AccentBrush", "#3DD68C");
    private static IBrush ErrorBrush => ThemeStore.Brush("DangerBrush", "#F87171");
    private static readonly FontFamily MonoFont = new("Consolas");

    private CmcPaths? _paths;
    private Action<string> _log = _ => { };
    private string _reportDir = string.Empty;
    private bool _deleteArmed;

    public AiReportWindow()
    {
        InitializeComponent();
    }

    public AiReportWindow(CmcPaths paths, string reportDir, Action<string> log) : this()
    {
        _paths = paths;
        _reportDir = reportDir;
        _log = log;
        LoadReport();
    }

    private void LoadReport()
    {
        try
        {
            var reportFile = Path.Combine(_reportDir, "report.md");
            if (!File.Exists(reportFile))
            {
                var latest = _paths is null ? null : AiPaths.LatestReport(_paths);
                if (latest is not null && File.Exists(latest)) reportFile = latest;
            }

            if (!File.Exists(reportFile))
            {
                TitleText.Text = "还没有 AI 报告";
                PathText.Text = _reportDir;
                ReportBody.Children.Add(new TextBlock
                {
                    Text = "这个目录里还没有 report.md。可以先在崩溃横幅上点「分析这次崩溃」。",
                    Foreground = BodyBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
                OpenDirButton.IsEnabled = false;
                DeleteButton.IsEnabled = false;
                return;
            }

            var markdown = File.ReadAllText(reportFile);
            PathText.Text = reportFile;
            TitleText.Text = "AI 崩溃报告 · " + Path.GetFileName(_reportDir);

            var provider = ReadProvider();
            SourceText.Text = "来源：" + AiReportValidator.ProviderLabel(provider);
            SourceText.Foreground = provider == AiConfig.ProviderLocalAgent ? OkBrush : ThemeStore.Brush("TypeMsaBrush", "#8FD3FF");

            var complete = AiReportValidator.HasAllSections(markdown, out var missing);
            CompleteText.Text = complete ? "六节齐全" : "缺节：" + string.Join("、", missing);
            CompleteText.Foreground = complete ? OkBrush : ErrorBrush;
            MissingBanner.IsVisible = !complete;
            MissingText.Text = complete
                ? string.Empty
                : $"这份报告缺少小节：{string.Join("、", missing)}。模型没有完全按固定六节返回，下面内容可能不完整，请人工核对。";

            Render(markdown);
        }
        catch (Exception error)
        {
            StatusText.Text = "读取报告失败：" + error.Message;
            StatusText.Foreground = ErrorBrush;
        }
    }

    private string ReadProvider()
    {
        try
        {
            var meta = Path.Combine(_reportDir, "meta.json");
            if (!File.Exists(meta)) return AiConfig.ProviderOpenAi;
            if (JsonNode.Parse(File.ReadAllText(meta)) is JsonObject root &&
                root["provider"] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return text ?? AiConfig.ProviderOpenAi;
            }
        }
        catch
        {
            // 读不到 meta 就当 AI 来源
        }

        return AiConfig.ProviderOpenAi;
    }

    // ===================== Markdown 简渲染 =====================

    private void Render(string markdown)
    {
        ReportBody.Children.Clear();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();
        var code = new List<string>();
        bool inCode = false;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var text = StripInline(string.Join(" ", paragraph)).Trim();
            paragraph.Clear();
            if (text.Length == 0) return;
            ReportBody.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = BodyBrush,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
            });
        }

        void FlushCode()
        {
            if (code.Count == 0) return;
            var block = new Border
            {
                Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
                BorderBrush = ThemeStore.Brush("Ink850Brush", "#141C27"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8),
                Margin = new Thickness(0, 2),
                Child = new TextBlock
                {
                    Text = string.Join("\n", code),
                    FontFamily = MonoFont,
                    FontSize = 11.5,
                    Foreground = ThemeStore.Brush("MutedBrush", "#A9BBD0"),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            code.Clear();
            ReportBody.Children.Add(block);
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode)
                {
                    inCode = false;
                    FlushCode();
                }
                else
                {
                    inCode = true;
                    FlushParagraph();
                }

                continue;
            }

            if (inCode)
            {
                code.Add(raw);
                continue;
            }

            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                FlushParagraph();
                var level = line.TakeWhile(c => c == '#').Count();
                var text = StripInline(line[level..]).Trim();
                if (text.Length == 0) continue;
                ReportBody.Children.Add(new TextBlock
                {
                    Text = text,
                    Foreground = HeadBrush,
                    FontSize = level <= 1 ? 18 : level == 2 ? 15.5 : 13.5,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(0, level <= 2 ? 12 : 8, 0, 2),
                    TextWrapping = TextWrapping.Wrap,
                });
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                ReportBody.Children.Add(new TextBlock
                {
                    Text = "•  " + StripInline(trimmed[2..]),
                    Foreground = BodyBrush,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19,
                    Margin = new Thickness(10, 0, 0, 0),
                });
                continue;
            }

            if (trimmed.StartsWith("|", StringComparison.Ordinal))
            {
                FlushParagraph();
                if (trimmed.All(c => c is '|' or '-' or ':' or ' ')) continue;
                ReportBody.Children.Add(new TextBlock
                {
                    Text = trimmed,
                    FontFamily = MonoFont,
                    FontSize = 11,
                    Foreground = ThemeStore.Brush("MutedBrush", "#A9BBD0"),
                    TextWrapping = TextWrapping.Wrap,
                });
                continue;
            }

            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                FlushParagraph();
                ReportBody.Children.Add(new TextBlock
                {
                    Text = StripInline(trimmed.TrimStart('>').Trim()),
                    Foreground = MutedBrush,
                    FontSize = 12,
                    FontStyle = FontStyle.Italic,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(10, 0, 0, 0),
                });
                continue;
            }

            if (trimmed is "---" or "***")
            {
                FlushParagraph();
                ReportBody.Children.Add(new Border
                {
                    Height = 1,
                    Background = ThemeStore.Brush("Ink850Brush", "#141C27"),
                    Margin = new Thickness(0, 6),
                });
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            paragraph.Add(trimmed);
        }

        if (inCode) FlushCode();
        FlushParagraph();
    }

    private static string StripInline(string text)
    {
        var cleaned = text.Replace("**", string.Empty).Replace("`", string.Empty).Replace("~~", string.Empty);
        return cleaned;
    }

    // ===================== 按钮 =====================

    private void OnOpenDir(object? sender, RoutedEventArgs e)
    {
        if (_paths is null) return;
        Directory.CreateDirectory(_reportDir);
        if (Shell.OpenFolder(_reportDir, out var via))
        {
            StatusText.Text = "已用 " + via + " 打开报告目录。";
            StatusText.Foreground = OkBrush;
        }
        else
        {
            StatusText.Text = $"打开失败（{via}）：低权限环境下调不起资源管理器。路径：{_reportDir}";
            StatusText.Foreground = ErrorBrush;
        }
    }

    private void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (!_deleteArmed)
        {
            _deleteArmed = true;
            DeleteButton.Content = "再点一次确认删除";
            StatusText.Text = "删除后无法恢复（整个报告目录）。再点一次「确认删除」执行。";
            StatusText.Foreground = ThemeStore.Brush("WarningBrush", "#F6C177");
            return;
        }

        try
        {
            if (Directory.Exists(_reportDir)) Directory.Delete(_reportDir, true);
            _log("已删除 AI 报告目录：" + _reportDir);
            Close();
        }
        catch (Exception error)
        {
            StatusText.Text = "删除失败：" + error.Message;
            StatusText.Foreground = ErrorBrush;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
