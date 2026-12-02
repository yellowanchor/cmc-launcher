using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Modpack;
using CmcAvalonia.Views.Dialogs;

namespace CmcAvalonia.Views.Pages.Instance;

/// <summary>
/// 版本设置 → 导出。勾选状态存 versions/&lt;id&gt;/CMC/export.json，
/// 导出实际工作交给 Core/ModpackExport（后台线程压缩，UI 只收进度）。
/// </summary>
public partial class ExportPanelView : UserControl
{
    private CmcPaths _paths = null!;
    private InstanceInfo _instance = null!;
    private CmcSettings _settings = null!;
    private Action<string> _log = _ => { };
    private Action _changed = () => { };

    private ExportConfig _config = new();
    private ExportFormat _format = ExportFormat.Zip;
    private bool _busy;
    private int _estimateSeq;

    private readonly List<string> _resourcepackAll = new();
    private readonly List<string> _shaderpackAll = new();
    private readonly List<CheckBox> _resourcepackBoxes = new();
    private readonly List<CheckBox> _shaderpackBoxes = new();

    public ExportPanelView()
    {
        InitializeComponent();
        foreach (var box in SelectionBoxes())
        {
            box.Click += OnSelectionToggled;
        }
    }

    /// <summary>挂到实例页时调用一次。</summary>
    public void Attach(CmcPaths paths, InstanceInfo instance, CmcSettings settings,
        Action<string> log, Action changed)
    {
        _paths = paths;
        _instance = instance;
        _settings = settings;
        _log = log;
        _changed = changed;
        Reload();
    }

    /// <summary>每次切到本子页时刷新（只读磁盘现状）。</summary>
    public void Refresh()
    {
        if (_instance is null) return;
        Reload();
    }

    private CheckBox[] SelectionBoxes() => new[]
    {
        ChkMods, ChkModData, ChkConfig, ChkTacz, ChkMaps, ChkJei, ChkPatchouli,
        ChkOptions, ChkServers, ChkResourcepacks, ChkShaderpacks, ChkScreenshots,
        ChkStructures, ChkSaves, ChkIcon, ChkBundleAll, ChkOnlyModrinth,
    };

    private void Reload()
    {
        _config = ExportConfig.Load(_instance, _log);
        _format = _config.Format;

        var version = string.IsNullOrWhiteSpace(_config.PackVersion)
            ? ExportConfig.DefaultPackVersion(_instance)
            : _config.PackVersion;
        PackVersionBox.Text = version;
        ApplySelection(_config.Selection);
        LoadPicks();
        UpdateFormatUi();
        HeaderHintText.Text = $"{_instance.Name} · {_instance.Loader} {_instance.LoaderVersion} · Minecraft {_instance.McVersion}";
        _ = UpdateEstimateAsync();
    }

    private static System.Reflection.PropertyInfo? BoolProp(CheckBox box) =>
        box.Tag is string name ? typeof(ExportSelection).GetProperty(name) : null;

    private void ApplySelection(ExportSelection selection)
    {
        foreach (var box in SelectionBoxes())
        {
            if (box.Tag is not string name) continue;
            var prop = BoolProp(box);
            if (prop is null) continue;
            try { box.IsChecked = (bool)(prop.GetValue(selection) ?? false); }
            catch { /* 属性名对不上就保持默认 */ }
        }
    }

    private ExportSelection ReadSelection(ExportSelection selection)
    {
        foreach (var box in SelectionBoxes())
        {
            var prop = BoolProp(box);
            if (prop is null || prop.PropertyType != typeof(bool)) continue;
            try { prop.SetValue(selection, box.IsChecked == true); }
            catch { /* ignore */ }
        }
        return selection;
    }

    private void OnSelectionToggled(object? sender, RoutedEventArgs e)
    {
        _ = UpdateEstimateAsync();
    }

    private void OnFormatClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && tag == "mrpack")
        {
            _format = ExportFormat.Mrpack;
        }
        else
        {
            _format = ExportFormat.Zip;
        }
        UpdateFormatUi();
        _ = UpdateEstimateAsync();
    }

    private void UpdateFormatUi()
    {
        SetActive(FormatZipButton, _format == ExportFormat.Zip);
        SetActive(FormatMrpackButton, _format == ExportFormat.Mrpack);

        if (_format == ExportFormat.Zip)
        {
            FormatHintText.Text =
                "zip：归档根目录直接铺 mods/、config/、options.txt 等，解压进 .minecraft 即可用。";
            PackVersionHint.Text = "zip 不用整合包版本，导出后第一个文件夹名就是它。";
            AdvancedHint.Text = "仅 .mrpack 使用：zip 模式下 Mod 一律原样打包。";
        }
        else
        {
            FormatHintText.Text =
                ".mrpack：包根是 overrides/ + modrinth.index.json，可被 Modrinth App / Prism 等直接导入。";
            PackVersionHint.Text = "写进 modrinth.index.json 的 versionId（整合包自身版本，不是 MC 版本）。";
            AdvancedHint.Text = "只对 .mrpack 生效。查不到 Modrinth 项目时会退回「打包进 overrides」。";
        }

        ChkBundleAll.IsEnabled = _format == ExportFormat.Mrpack;
        ChkOnlyModrinth.IsEnabled = _format == ExportFormat.Mrpack;
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
        {
            if (!button.Classes.Contains("active")) button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    // ── 资源包 / 光影 自选 ─────────────────────────────────────────────

    private void LoadPicks()
    {
        _resourcepackAll.Clear();
        _shaderpackAll.Clear();
        _resourcepackBoxes.Clear();
        _shaderpackBoxes.Clear();
        ResourcepackPicksPanel.Children.Clear();
        ShaderpackPicksPanel.Children.Clear();

        var gameDir = _instance.GameDir(_paths);
        foreach (var name in ListEntries(Path.Combine(gameDir, "resourcepacks")))
        {
            _resourcepackAll.Add(name);
            var box = MakePickBox(name, _resourcepackBoxes);
            ResourcepackPicksPanel.Children.Add(box);
        }
        foreach (var name in ListEntries(Path.Combine(gameDir, "shaderpacks")))
        {
            _shaderpackAll.Add(name);
            var box = MakePickBox(name, _shaderpackBoxes);
            ShaderpackPicksPanel.Children.Add(box);
        }

        if (_resourcepackAll.Count == 0) ResourcepackTitle.Text = "资源包（空）";
        if (_shaderpackAll.Count == 0) ShaderpackTitle.Text = "光影（空）";
        RefreshPickChecks();
    }

    private static IEnumerable<string> ListEntries(string dir)
    {
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        try
        {
            return Directory.GetFileSystemEntries(dir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n) && !n!.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                            && !n.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private CheckBox MakePickBox(string name, List<CheckBox> target)
    {
        var box = new CheckBox
        {
            Content = name,
            Tag = name,
            FontSize = 11.5,
            Margin = new Avalonia.Thickness(0, 1, 0, 1),
        };
        box.Click += OnPickToggled;
        target.Add(box);
        return box;
    }

    private void OnPickToggled(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string name } box) return;
        var isResource = _resourcepackBoxes.Contains(box) || _resourcepackAll.Contains(name);
        var all = isResource ? _resourcepackAll : _shaderpackAll;
        var picks = isResource
            ? _config.Selection.ResourcepackPicks
            : _config.Selection.ShaderpackPicks;

        // 空数组 = 全选：点单项时先物化全量，再增删；删回全量时回落空数组。
        var chosen = picks.Count > 0 ? picks.ToList() : all.ToList();
        if (box.IsChecked == true)
        {
            if (!chosen.Contains(name)) chosen.Add(name);
        }
        else
        {
            chosen.Remove(name);
        }
        var normalized = chosen.Count == all.Count
            ? new List<string>()
            : all.Where(chosen.Contains).ToList();

        if (isResource) _config.Selection.ResourcepackPicks = normalized;
        else _config.Selection.ShaderpackPicks = normalized;

        RefreshPickChecks();
        _ = UpdateEstimateAsync();
    }

    private void RefreshPickChecks()
    {
        ApplyPickChecks(_resourcepackBoxes, _resourcepackAll, _config.Selection.ResourcepackPicks);
        ApplyPickChecks(_shaderpackBoxes, _shaderpackAll, _config.Selection.ShaderpackPicks);
    }

    private static void ApplyPickChecks(List<CheckBox> boxes, List<string> all, List<string> picks)
    {
        foreach (var box in boxes)
        {
            if (box.Tag is not string name) continue;
            box.IsChecked = picks.Count == 0 || picks.Contains(name);
        }
        // picks 里可能有已删除的文件，去掉它，避免保存后永远"只选部分"。
        picks.RemoveAll(p => !all.Contains(p));
    }

    private async Task UpdateEstimateAsync()
    {
        if (_instance is null) return;
        var seq = ++_estimateSeq;
        var selection = ReadSelection(_config.Selection.Clone());
        EstimateText.Text = "估算中…";
        long bytes;
        try
        {
            bytes = await Task.Run(() => ModpackExport.EstimateBytes(_paths, _instance, selection));
        }
        catch
        {
            bytes = -1;
        }
        if (seq != _estimateSeq) return;
        EstimateText.Text = bytes < 0 ? string.Empty : "约 " + ModpackExport.FormatSize(bytes);
    }

    // ── 保存 / 导出 ───────────────────────────────────────────────────

    private void OnSaveSelection(object? sender, RoutedEventArgs e)
    {
        ReadSelection(_config.Selection);
        _config.Format = _format;
        _config.PackVersion = (PackVersionBox.Text ?? string.Empty).Trim();
        try
        {
            _config.Save(_instance);
            SetStatus("勾选已保存到 CMC/export.json", false);
            _log("已保存导出勾选：" + ExportConfig.FileFor(_instance));
            _changed();
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message, true);
            _log("保存导出勾选失败：" + ex.Message);
        }
    }

    private async void OnExport(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_instance is null) return;

        var selection = ReadSelection(_config.Selection.Clone());
        var packVersion = (PackVersionBox.Text ?? string.Empty).Trim();
        if (packVersion.Length == 0) packVersion = ExportConfig.DefaultPackVersion(_instance);

        var isMrpack = _format == ExportFormat.Mrpack;
        var ext = isMrpack ? ".mrpack" : ".zip";
        var suggested = SafeFileName(_instance.Name) + "-" + SafeFileName(packVersion) + ext;

        string? target;
        if (ProcessContext.IsLowIntegrity())
        {
            _log("导出：当前进程为低完整性级别（Low IL），系统保存对话框无法显示，改用内置保存窗口");
            target = await PathPrompt.SaveAsync(this, isMrpack ? "导出 Modrinth 整合包（.mrpack）" : "导出整合包（zip）",
                "低完整性级别（Low IL）会话里系统保存对话框不可用，这里直接填目录和文件名（默认在实例的 CMC 目录）。",
                Path.Combine(_instance.Dir, "CMC"), suggested, _paths.Root);
        }
        else
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null)
            {
                SetStatus("无法打开保存对话框：没有窗口上下文", true);
                return;
            }

            _log("导出：打开保存对话框（格式 " + ext + "）");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = isMrpack ? "导出 Modrinth 整合包（.mrpack）" : "导出整合包（zip）",
                SuggestedFileName = suggested,
                DefaultExtension = ext.TrimStart('.'),
                ShowOverwritePrompt = true,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(isMrpack ? "Modrinth 整合包" : "ZIP 压缩包")
                    {
                        Patterns = new[] { "*" + ext },
                        MimeTypes = isMrpack ? new[] { "application/x-modrinth-modpack+zip" } : new[] { "application/zip" },
                    },
                    FilePickerFileTypes.All,
                },
            });

            if (file is null)
            {
                _log("导出：保存对话框返回为空（已取消）");
                return;
            }
            target = file.TryGetLocalPath();
            _log("导出：保存对话框返回 " + (target ?? "<无本地路径>"));
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            _log("导出：没有拿到保存路径（已取消）");
            return;
        }
        if (string.IsNullOrWhiteSpace(target))
        {
            SetStatus("只能保存到本地路径（该对话框没给出本地文件）", true);
            return;
        }
        if (!target.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) target += ext;

        _busy = true;
        ExportButton.IsEnabled = false;
        SaveSelectionButton.IsEnabled = false;
        SetStatus("正在导出…", false);
        ExportProgressText.Text = string.Empty;

        var progress = new Progress<string>(text => ExportProgressText.Text = text);
        try
        {
            var result = await ModpackExport.ExportAsync(_paths, _instance, _format, packVersion,
                selection, target, progress);

            var message = $"已导出：{result.FilePath}（{ModpackExport.FormatSize(result.Bytes)}）";
            _log(message);
            SetStatus(message, false);
            ExportProgressText.Text =
                $"共 {result.Files} 个文件" +
                (isMrpack
                    ? $"；Modrinth 直链 {result.Linked} 个，打包进 overrides {result.Bundled} 个"
                    : string.Empty) +
                (result.SkippedDisabled > 0 ? $"；跳过已禁用 Mod {result.SkippedDisabled} 个" : string.Empty);

            // 导出成功顺手把本次勾选与版本号记下来
            _config.Format = _format;
            _config.PackVersion = packVersion;
            _config.Selection = selection;
            _config.Save(_instance);
            _changed();
        }
        catch (Exception ex)
        {
            SetStatus("导出失败：" + ex.Message, true);
            ExportProgressText.Text = string.Empty;
            _log("导出失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            ExportButton.IsEnabled = true;
            SaveSelectionButton.IsEnabled = true;
        }
    }

    private static string SafeFileName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((name ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = "modpack";
        return clean.Length > 60 ? clean[..60] : clean;
    }

    private void SetStatus(string text, bool error)
    {
        ExportStatusText.Text = text;
        ExportStatusText.Foreground = error
            ? Avalonia.Media.Brush.Parse("#F87171")
            : Avalonia.Media.Brush.Parse("#3DD68C");
    }
}
