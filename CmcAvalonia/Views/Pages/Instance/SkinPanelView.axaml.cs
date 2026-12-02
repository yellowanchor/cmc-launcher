using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views.Dialogs;

namespace CmcAvalonia.Views.Pages.Instance;

/// <summary>
/// 版本设置 → 皮肤。账户皮肤存 CMC/skins/&lt;accountId&gt;.png；
/// 预览按旧版拼正视图（头/躯干/双臂/双腿，scale=6，最近邻）。
/// </summary>
public partial class SkinPanelView : UserControl
{
    private const int Scale = 6;

    // 旧版 SkinCard 的裁剪表：源矩形(8,8,8,8) 等，目标坐标按 16×32 正视图摆放。
    private static readonly (int Sx, int Sy, int Sw, int Sh, int Dx, int Dy, int Dw, int Dh)[] Parts =
    {
        (8, 8, 8, 8, 4, 0, 8, 8),      // 头
        (20, 20, 8, 12, 4, 8, 8, 12),  // 躯干
        (44, 20, 4, 12, 0, 8, 4, 12),  // 右臂
        (36, 52, 4, 12, 12, 8, 4, 12), // 左臂
        (4, 20, 4, 12, 4, 20, 4, 12),  // 右腿
        (20, 52, 4, 12, 8, 20, 4, 12), // 左腿
    };

    private CmcPaths _paths = null!;
    private InstanceInfo _instance = null!;
    private Action<string> _log = _ => { };
    private Action _changed = () => { };

    private AccountEntry? _account;
    private SkinState? _state;
    private RenderTargetBitmap? _preview;

    public SkinPanelView()
    {
        InitializeComponent();
    }

    public void Attach(CmcPaths paths, InstanceInfo instance, Action<string> log, Action changed)
    {
        _paths = paths;
        _instance = instance;
        _log = log;
        _changed = changed;
        Refresh();
    }

    public void Refresh()
    {
        if (_instance is null) return;
        try
        {
            _account = AccountStore.Open(_paths, _log).Current;
        }
        catch (Exception ex)
        {
            _account = null;
            StatusText.Text = "读取账户失败：" + ex.Message;
        }

        if (_account is null)
        {
            _state = null;
            SetPreview(null);
            AccountText.Text = "没有登录账户";
            PresetText.Text = string.Empty;
            HeaderHintText.Text = "先在「账户」页添加一个账户，再回来设置皮肤。";
            SetButtonsEnabled(false);
            PathHintText.Text = string.Empty;
            return;
        }

        SetButtonsEnabled(true);
        _state = Skins.Read(_paths, _account.Id, _account.Name);
        AccountText.Text = _account.DisplayName;
        HeaderHintText.Text = $"皮肤文件：{Skins.FileFor(_paths, _account.Id)}";
        PathHintText.Text = "内置皮肤来自 Mojang 默认 Steve / Alex，可离线使用。";
        ApplyPreview(_state);
        ApplyStatusText.Text = $"当前实例：{_instance.Name}（{_instance.McVersion}，pack_format {Skins.PackFormat(_instance.McVersion)}）";
        StatusText.Text = string.Empty;
    }

    private void ApplyPreview(SkinState state)
    {
        var bytes = state.Bytes ?? BuiltinSkins.Bytes(BuiltinSkins.Steve);
        SetPreview(BuildPreview(bytes));
        PresetText.Text = state.Preset switch
        {
            BuiltinSkins.Steve => "当前：Steve（内置）",
            BuiltinSkins.Alex => "当前：Alex（内置）",
            _ => state.HasSkin ? "当前：自定义" : "当前：未设置（预览 Steve）",
        };
    }

    private void SetPreview(RenderTargetBitmap? bitmap)
    {
        var old = _preview;
        _preview = bitmap;
        PreviewImage.Source = bitmap;
        old?.Dispose();
    }

    private void SetButtonsEnabled(bool enabled)
    {
        SteveButton.IsEnabled = enabled;
        AlexButton.IsEnabled = enabled;
        RandomButton.IsEnabled = enabled;
        CustomButton.IsEnabled = enabled;
        ApplyButton.IsEnabled = enabled;
    }

    private static RenderTargetBitmap? BuildPreview(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        Bitmap? source = null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            source = new Bitmap(stream);
            var target = new RenderTargetBitmap(new PixelSize(16 * Scale, 32 * Scale), new Vector(96, 96));
            using (var context = target.CreateDrawingContext())
            using (context.PushRenderOptions(new RenderOptions
                   {
                       BitmapInterpolationMode = BitmapInterpolationMode.None,
                   }))
            {
                foreach (var p in Parts)
                {
                    context.DrawImage(
                        source,
                        new Rect(p.Sx, p.Sy, p.Sw, p.Sh),
                        new Rect(p.Dx * Scale, p.Dy * Scale, p.Dw * Scale, p.Dh * Scale));
                }
            }
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            source?.Dispose();
        }
    }

    private void OnSteve(object? sender, RoutedEventArgs e) => ApplyPreset(BuiltinSkins.Steve);

    private void OnAlex(object? sender, RoutedEventArgs e) => ApplyPreset(BuiltinSkins.Alex);

    private void OnRandom(object? sender, RoutedEventArgs e) => ApplyPreset("random");

    private void ApplyPreset(string preset)
    {
        if (_account is null) return;
        try
        {
            var saved = Skins.SavePreset(_paths, _account.Id, preset);
            Refresh();
            StatusText.Text = $"已保存内置皮肤：{saved}（{Path.GetFileName(Skins.FileFor(_paths, _account.Id))}）";
            StatusText.Foreground = Brush.Parse("#3DD68C");
            _log($"账户 {_account.DisplayName} 的皮肤已设为 {saved}");
            _changed();
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存皮肤失败：" + ex.Message;
            StatusText.Foreground = Brush.Parse("#F87171");
        }
    }

    private async void OnCustom(object? sender, RoutedEventArgs e)
    {
        if (_account is null) return;
        string? path;
        if (ProcessContext.IsLowIntegrity())
        {
            path = await PathPrompt.OpenAsync(this, "选择皮肤 PNG（64×64 或 64×32）",
                "低完整性级别（Low IL）会话里系统文件对话框不可用，这里直接填 PNG 的完整路径。",
                _instance.Dir, "skin.png", _paths.Root);
        }
        else
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null)
            {
                StatusText.Text = "无法打开文件对话框：没有窗口上下文";
                return;
            }

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择皮肤 PNG（64×64 或 64×32）",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Minecraft 皮肤 PNG") { Patterns = new[] { "*.png" } },
                    FilePickerFileTypes.All,
                },
            });

            var file = files.FirstOrDefault();
            if (file is null) return;
            path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                StatusText.Text = "只能读取本地文件";
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            if (!Skins.IsSkin(bytes, out var error))
            {
                StatusText.Text = "皮肤不可用：" + error;
                StatusText.Foreground = Brush.Parse("#F87171");
                return;
            }
            Skins.Save(_paths, _account.Id, bytes);
            Refresh();
            StatusText.Text = "已保存自定义皮肤：" + Path.GetFileName(path);
            StatusText.Foreground = Brush.Parse("#3DD68C");
            _log($"账户 {_account.DisplayName} 的皮肤已换成 {Path.GetFileName(path)}");
            _changed();
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取皮肤失败：" + ex.Message;
            StatusText.Foreground = Brush.Parse("#F87171");
        }
    }

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        if (_account is null || _state?.Bytes is not { Length: > 0 } bytes) return;
        try
        {
            var zip = Skins.ApplyToInstance(_paths, _instance, _account.Name, bytes, _log);
            ApplyStatusText.Text = $"已写入 resourcepacks/{zip}，并追加到 options.txt 的 resourcePacks 末尾。";
            ApplyStatusText.Foreground = Brush.Parse("#3DD68C");
            _log($"已把 {_account.DisplayName} 的皮肤应用到 {_instance.Name}：{zip}");
            _changed();
        }
        catch (Exception ex)
        {
            ApplyStatusText.Text = "应用失败：" + ex.Message;
            ApplyStatusText.Foreground = Brush.Parse("#F87171");
            _log("应用皮肤失败：" + ex.Message);
        }
    }
}
