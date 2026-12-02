using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CmcAvalonia.Core;
using CmcAvalonia.Core.Updates;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 版本页「概览」卡里的整合包级更新检查（与 Mod 级检查分开：这里比的是整个整合包版本）。
///
/// 来源记录在 <c>versions/&lt;id&gt;/CMC/instance.json</c> 的 <c>source</c> 键里：
/// 只有 <c>source.type == "modpack"</c>（且带 projectId）的实例才参与检查；
/// 手工创建 / 本地 .mrpack 导入的都显示「不参与整合包更新检查」并禁用按钮。
/// </summary>
public partial class InstancePage
{
    private static readonly IBrush ModpackDimBrush = new SolidColorBrush(Color.Parse("#9AA7B8"));

    private ModpackUpdateChecker? _modpackChecker;
    private InstanceSource? _modpackSource;
    private ModpackUpdateResult? _modpackResult;
    private bool _modpackBusy;

    // ===================== 概览卡：来源信息 =====================

    /// <summary>概览刷新时调用：重置结果区，按 source 决定按钮可用性。</summary>
    private void LoadModpackSourceInfo(InstanceView view)
    {
        _modpackSource = view.Source;
        _modpackResult = null;

        OverviewModpackUpdateText.IsVisible = false;
        OverviewModpackUpdateText.Text = string.Empty;
        ModpackCopyLinkButton.IsVisible = false;
        ModpackCopyLinkButton.IsEnabled = false;
        ModpackDownloadButton.IsVisible = false;
        ModpackDownloadButton.IsEnabled = false;

        var source = _modpackSource;
        if (source is null || !source.IsModpack)
        {
            OverviewModpackSourceText.Text = "本版本是手工创建或本地导入，不参与整合包更新检查" +
                (source is null ? string.Empty : $"（记录来源：{source.Summary}）");
            ModpackCheckButton.IsEnabled = false;
            return;
        }

        var current = string.IsNullOrWhiteSpace(source.VersionNumber) ? source.VersionId : source.VersionNumber;
        OverviewModpackSourceText.Text = $"来源：{source.Summary}" +
            (string.IsNullOrWhiteSpace(current) ? string.Empty : $"（当前 {current}）");

        if (!source.CanCheckUpdate)
        {
            OverviewModpackSourceText.Text += " · 缺少 projectId，无法检查更新";
            ModpackCheckButton.IsEnabled = false;
            return;
        }

        ModpackCheckButton.IsEnabled = !_modpackBusy;
    }

    // ===================== 检查更新 =====================

    private async void OnCheckModpackUpdate(object? sender, RoutedEventArgs e)
    {
        if (_modpackBusy) return;

        var source = _modpackSource;
        if (source is null || !source.CanCheckUpdate)
        {
            ShowModpackStatus("没有可检查的整合包来源（需要 source.type=modpack 且带 projectId）", isError: true);
            return;
        }

        _modpackBusy = true;
        ModpackCheckButton.IsEnabled = false;
        ModpackDownloadButton.IsVisible = false;
        ModpackCopyLinkButton.IsVisible = false;
        ShowModpackStatus("正在检查更新…", isError: false);

        try
        {
            var checker = _modpackChecker ??= new ModpackUpdateChecker(_log);
            _log($"检查整合包更新：{source.ProjectId}（当前 {source.VersionId}）");

            // HTTP 全异步，不阻塞 UI 线程；失败原文会进 Message，不往外抛
            var result = await checker.CheckAsync(source.ProjectId, source.VersionId);
            _modpackResult = result;
            RenderModpackResult(result);
        }
        catch (Exception error)
        {
            _log("检查整合包更新失败：" + error.Message);
            ShowModpackStatus("检查失败：" + error.Message, isError: true);
        }
        finally
        {
            _modpackBusy = false;
            ModpackCheckButton.IsEnabled = _modpackSource?.CanCheckUpdate == true;
        }
    }

    private void RenderModpackResult(ModpackUpdateResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            // 状态码 / 异常原文照抄，不去包装成「未知错误」
            ShowModpackStatus("检查失败：" + result.Message, isError: true);
            _log("整合包更新检查失败：" + result.Message);
            return;
        }

        var latest = result.Latest;
        if (latest is null)
        {
            ShowModpackStatus("检查完成，但没有拿到版本信息", isError: true);
            return;
        }

        if (!result.HasUpdate)
        {
            ShowModpackStatus($"已是最新：{latest.Summary}（版本 id {latest.VersionId}）", isError: false);
            _log($"整合包已是最新：{latest.Summary}");
            return;
        }

        var lines = new[]
        {
            $"有新版本：{latest.VersionNumber} · 发布 {latest.DateText}",
            $"　{latest.Name}".TrimEnd(),
            $"　页面：{latest.PageUrl}"
        };
        ShowModpackStatus(string.Join(Environment.NewLine, lines).TrimStart(), isError: false);

        ModpackCopyLinkButton.IsVisible = !string.IsNullOrWhiteSpace(latest.PageUrl);
        ModpackCopyLinkButton.IsEnabled = ModpackCopyLinkButton.IsVisible;
        ModpackDownloadButton.IsVisible = !string.IsNullOrWhiteSpace(latest.DownloadUrl);
        ModpackDownloadButton.IsEnabled = ModpackDownloadButton.IsVisible;
        ModpackDownloadButton.Content = "下载新版本";
        _log($"整合包有新版本：{latest.Summary}（{latest.VersionId}，发布 {latest.DateText}）");
    }

    private void ShowModpackStatus(string text, bool isError)
    {
        OverviewModpackUpdateText.Text = text;
        OverviewModpackUpdateText.Foreground = isError ? ErrorBrush : ModpackDimBrush;
        OverviewModpackUpdateText.IsVisible = true;
    }

    // ===================== 页面链接 / 下载 =====================

    private async void OnCopyModpackLink(object? sender, RoutedEventArgs e)
    {
        var url = _modpackResult?.Latest?.PageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                _log("没有可用的剪贴板");
                return;
            }

            await clipboard.SetTextAsync(url);
            _log("已复制整合包页面链接：" + url);
        }
        catch (Exception error)
        {
            _log("复制页面链接失败：" + error.Message);
        }
    }

    /// <summary>
    /// 下载新版本到 <c>CMC/tmp/modpacks/</c>。故意不自动替换现有实例：
    /// 覆盖安装会牵动 mods/config 的取舍，交给用户自己决定。
    /// </summary>
    private async void OnDownloadModpackUpdate(object? sender, RoutedEventArgs e)
    {
        if (_modpackBusy) return;

        var latest = _modpackResult?.Latest;
        if (latest is null) return;
        if (string.IsNullOrWhiteSpace(latest.DownloadUrl))
        {
            ShowModpackStatus("这个版本没有可下载的文件", isError: true);
            return;
        }

        var targetDir = Path.Combine(_paths.DataDir, "tmp", "modpacks");
        _modpackBusy = true;
        ModpackDownloadButton.IsEnabled = false;
        ShowModpackStatus($"正在下载 {latest.VersionNumber}…", isError: false);

        try
        {
            var checker = _modpackChecker ??= new ModpackUpdateChecker(_log);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var file = await checker.DownloadAsync(latest, targetDir, _log, cts.Token);

            ShowModpackStatus(
                $"已下载：{file}{Environment.NewLine}不会自动替换现有实例；需要时用「导入整合包」重新安装。",
                isError: false);
            _log("整合包新版本已下载：" + file);
        }
        catch (Exception error)
        {
            _log("下载整合包新版本失败：" + error.Message);
            ShowModpackStatus("下载失败：" + error.Message, isError: true);
        }
        finally
        {
            _modpackBusy = false;
            ModpackDownloadButton.IsEnabled = ModpackDownloadButton.IsVisible;
        }
    }
}
