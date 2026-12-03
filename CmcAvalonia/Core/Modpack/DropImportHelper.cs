using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Mods;
using CmcAvalonia.Core.Net;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Dialogs;

namespace CmcAvalonia.Core.Modpack;

/// <summary>一次拖放动作的上下文：数据目录、日志、当前实例、改动回调、提示回调。</summary>
public sealed class DropImportContext
{
    public required CmcPaths Paths { get; init; }

    /// <summary>写运行日志（LogBus / 页面日志）。</summary>
    public required Action<string> Log { get; init; }

    /// <summary>版本页传当前实例：模组直接复制到它的 mods/，整合包仍问实例名。</summary>
    public InstanceInfo? CurrentInstance { get; init; }

    /// <summary>导入/复制完成后通知页面刷新（版本列表等）。</summary>
    public Action? Changed { get; init; }

    /// <summary>给用户的一句话提示（页面底部 toast）。</summary>
    public Action<string>? Notice { get; init; }
}

/// <summary>
/// 启动页 / 版本页共用的拖放落地入口：探测 → 选对话框 → 导入或复制 → 写日志 → 提示。
///
/// 下载页与资源页保留各自的既有实现（那里有任务中心和资源页的导入状态机），不经过这里，
/// 避免共享代码把已经稳定的拖放路径改坏。
/// </summary>
public static class DropImportHelper
{
    /// <summary>
    /// 给 <paramref name="target"/> 挂载整套拖放处理器，<paramref name="overlay"/> 是高亮层。
    /// <paramref name="context"/> 每次拖放时才求值（当前实例可能在两次拖放之间变了）。
    /// </summary>
    public static void Attach(Control target, Control overlay, Func<DropImportContext> context)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(context);

        // Grid/Border 默认没有背景，命中测试会漏掉空白区域
        if (target is Panel panel) panel.Background ??= Brushes.Transparent;
        else if (target is Border border) border.Background ??= Brushes.Transparent;
        // UserControl / ContentControl（版本页整页）也要有背景才能接到空白区域的拖放
        else if (target is ContentControl content) content.Background ??= Brushes.Transparent;

        overlay.IsHitTestVisible = false;
        overlay.IsVisible = false;
        DragDrop.SetAllowDrop(target, true);

        var dropping = false;

        target.AddHandler(DragDrop.DragEnterEvent, (_, e) =>
        {
            e.Handled = true;
            if (ReadDroppedPaths(e.Data).Count > 0) SetOverlay(overlay, true);
        });

        target.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var hasFiles = ReadDroppedPaths(e.Data).Count > 0;
            e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
            SetOverlay(overlay, hasFiles);
            e.Handled = true;
        });

        target.AddHandler(DragDrop.DragLeaveEvent, (_, e) =>
        {
            e.Handled = true;
            // 子控件之间移动也会触发 DragLeave；只有真正离开目标区域才收起高亮
            if (!new Rect(target.Bounds.Size).Contains(e.GetPosition(target))) SetOverlay(overlay, false);
        });

        target.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            SetOverlay(overlay, false);
            if (dropping) return; // 同一次 Drop 只处理一次
            dropping = true;
            DropImportContext? ctx = null;
            try
            {
                ctx = context();
                var owner = TopLevel.GetTopLevel(target) as Window;
                await HandleDroppedAsync(ctx, ReadDroppedPaths(e.Data), owner);
            }
            catch (Exception error)
            {
                ctx?.Log("拖放：处理失败：" + error);
                ctx?.Notice?.Invoke("拖放处理失败：" + error.Message);
            }
            finally
            {
                dropping = false;
            }
        });
    }

    private static void SetOverlay(Control overlay, bool visible)
    {
        if (overlay.IsVisible != visible) overlay.IsVisible = visible;
    }

    /// <summary>从 IDataObject 里读本地路径；网页拖拽/远程文件拿不到路径时返回空表。</summary>
    public static List<string> ReadDroppedPaths(IDataObject? data)
    {
        var paths = new List<string>();
        if (data is null || !data.Contains(DataFormats.Files)) return paths;

#pragma warning disable CS8602 // GetFiles 的元素在旧版 Avalonia 上可能为 null
        foreach (var item in data.GetFiles())
        {
            var path = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && !paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                paths.Add(path);
            if (paths.Count >= DropProbe.MaxFiles) break;
        }
#pragma warning restore CS8602

        return paths;
    }

    private static async Task HandleDroppedAsync(DropImportContext ctx, IReadOnlyList<string> paths, Window? owner)
    {
        if (paths.Count == 0)
        {
            ctx.Log("拖放：没有读到本地文件路径（网页里的内容或远程文件拖不进来）。");
            ctx.Notice?.Invoke("没有读到本地文件路径（只支持资源管理器里的文件）");
            return;
        }

        var probes = DropProbe.TryProbeAll(paths);
        var supported = probes.Where(probe => probe.Kind != DropKind.Unsupported).ToList();
        if (supported.Count == 0)
        {
            var message = probes.Count > 0 && probes[0].Message.Length > 0
                ? probes[0].Message
                : "不认识的格式（支持 .mrpack / 整合包 zip / 模组 jar / 懒人包文件夹）";
            ctx.Log($"拖放：不支持「{Path.GetFileName(paths[0])}」— {message}");
            ctx.Notice?.Invoke("不支持这个文件：" + message);
            return;
        }

        if (supported[0].IsPack)
        {
            await ImportPackAsync(ctx, supported[0], supported.Count > 1, owner);
            return;
        }

        await InstallModsAsync(ctx, supported, owner);
    }

    // ── 整合包 ──────────────────────────────────────────────────────────────

    private static async Task ImportPackAsync(DropImportContext ctx, DropProbeResult probe, bool multiple, Window? owner)
    {
        if (owner is null)
        {
            ctx.Log("拖放：找不到窗口，无法打开整合包导入对话框。");
            return;
        }

        var paths = SettingsStore.Open(ctx.Paths);
        var dialog = DropImportWindow.ForModpack(probe, ctx.Paths, paths.Flag("versionIsolation", true));
        if (!await dialog.ShowAsync(owner) || !dialog.Confirmed) return;

        if (multiple)
            ctx.Log($"拖放：同时拖入 {probe.EntryCount} 个包，先处理「{probe.FileName}」，其余请单独拖入。");

        ctx.Log($"拖放：开始导入「{probe.FileName}」→ 实例「{dialog.InstanceName}」…");
        ctx.Notice?.Invoke($"正在导入「{probe.FileName}」，进度见运行日志…");

        try
        {
            var store = SettingsStore.Open(ctx.Paths);
            var downloader = new Downloader(DownloadSettings.From(store), ctx.Log);
            var curseKey = store.Text("curseForgeKey", "");
            if (curseKey.Length == 0) curseKey = store.Text("cfApiKey", "");
            var importer = new ModpackImporter(ctx.Paths, store, downloader, new CurseForgeClient(curseKey), ctx.Log);

            var result = await importer.ImportAsync(
                new ModpackImportRequest { SourcePath = probe.Path, InstanceName = dialog.InstanceName },
                progress => ctx.Log($"  导入 [{progress.Phase}] {progress.Done}/{progress.Total} {progress.Current}"));

            if (!result.Ok)
            {
                ctx.Log("拖放：整合包导入失败（详见上面的日志）。");
                ctx.Notice?.Invoke("导入失败，详见运行日志");
                return;
            }

            ctx.Changed?.Invoke();
            ctx.Log($"拖放：整合包「{probe.FileName}」→ 实例「{result.VersionId}」，{result.ModCount} 个 Mod、{result.OverrideFiles} 个覆盖文件。");
            ctx.Notice?.Invoke($"导入完成：实例「{result.VersionId}」· {result.Summary}");
        }
        catch (Exception error)
        {
            ctx.Log("拖放：整合包导入失败：" + error);
            ctx.Notice?.Invoke("导入失败：" + error.Message);
        }
    }

    // ── 模组 ────────────────────────────────────────────────────────────────

    private static async Task InstallModsAsync(DropImportContext ctx, List<DropProbeResult> probes, Window? owner)
    {
        if (ctx.CurrentInstance is { } current)
        {
            if (owner is null) return;
            var names = string.Join("、", probes.Take(3).Select(probe => probe.FileName));
            var more = probes.Count > 3 ? $" 等 {probes.Count} 个文件" : "";
            var ok = await ConfirmAsync(owner, "把模组放进当前实例？",
                $"目标实例：{current.Name}\n\n{names}{more} 会复制到该实例的 mods/ 目录（已存在的文件会自动改名，不会覆盖）。");
            if (!ok) return;

            var copied = CopyMods(ctx, current, probes);
            if (copied > 0)
            {
                ctx.Changed?.Invoke();
                ctx.Log($"拖放：已把 {copied} 个模组放进实例「{current.Name}」的 mods/。");
                ctx.Notice?.Invoke($"已放入当前实例「{current.Name}」的 mods/：{copied} 个文件");
            }
            return;
        }

        // 启动页：没有「当前实例」概念，先让用户选目标实例
        var instances = VersionScanner.Scan(ctx.Paths);
        if (instances.Count == 0)
        {
            ctx.Log("拖放：还没有任何实例，无法安装模组。");
            ctx.Notice?.Invoke("还没有实例，请先安装一个版本");
            return;
        }

        if (owner is null) return;

        var dialog = DropImportWindow.ForMod(probes[0], ctx.Paths, instances);
        if (!await dialog.ShowAsync(owner) || !dialog.Confirmed) return;

        var target = instances.FirstOrDefault(item => item.Id == dialog.TargetInstanceId);
        if (target is null)
        {
            ctx.Log("拖放：没有找到选中的实例。");
            return;
        }

        var count = CopyMods(ctx, target, probes);
        if (count > 0)
        {
            ctx.Changed?.Invoke();
            ctx.Log($"拖放：已把 {count} 个模组放进实例「{target.Name}」的 mods/。");
            ctx.Notice?.Invoke($"已放入实例「{target.Name}」的 mods/：{count} 个文件");
        }
    }

    private static int CopyMods(DropImportContext ctx, InstanceInfo instance, List<DropProbeResult> probes)
    {
        var copied = 0;
        foreach (var probe in probes)
        {
            try
            {
                var target = ModManager.Install(instance, ctx.Paths, probe.Path);
                copied++;
                ctx.Log($"  模组 {probe.FileName} → {target}");
            }
            catch (Exception error)
            {
                ctx.Log($"  模组 {probe.FileName} 复制失败：{error.Message}");
                ctx.Notice?.Invoke("有模组复制失败，详见运行日志");
            }
        }

        return copied;
    }

    // ── 轻量确认框 ──────────────────────────────────────────────────────────

    private static async Task<bool> ConfirmAsync(Window owner, string title, string message)
    {
        var confirmed = false;
        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            SystemDecorations = SystemDecorations.BorderOnly,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeStore.Brush("Ink900Brush", "#0B1018"),
            ShowInTaskbar = false,
        };

        var body = new StackPanel { Margin = new Thickness(20), Spacing = 14 };
        body.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeStore.Brush("TextBrush", "#E6EDF6"),
        });
        body.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = ThemeStore.Brush("TextSoftBrush", "#9FB0C4"),
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancel = new Button { Content = "取消" };
        cancel.Classes.Add("ghost");
        var ok = new Button { Content = "确定" };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => { confirmed = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        body.Children.Add(buttons);

        dialog.Content = body;
        await dialog.ShowDialog(owner);
        return confirmed;
    }
}
