using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Theming;

/// <summary>
/// 主题配置的读写与运行时应用。
///
/// 配置在 <c>CMC/theme.json</c>：
/// <code>
/// {
///   "preset": "dark",
///   "accent": "#3DD68C",              // 可选，自定义强调色；挑预设时会被清掉
///   "background": { "paths": ["a.png", "b.png"], "rotate": true, "intervalSec": 60, "blur": 20, "dim": 40 }
/// }
/// 旧版 background 只有一张（{ "path": "a.png" }），读进来会自动迁移成 paths:[path]，写回新格式。
/// </code>
/// 写盘用「临时文件 + 替换」，并保留文件里不认识的键（与 SettingsStore 相同的策略）。
/// 切换主题时直接改写 <see cref="Application.Resources"/> 里的 11 个 Color 资源，
/// 页面上全部用 DynamicResource 引用，所以不用重启、也不用重建页面。
/// </summary>
public sealed class ThemeStore
{
    /// <summary>当前进程正在使用的实例；App 启动时通过 <see cref="Load"/> 赋值。</summary>
    public static ThemeStore? Current { get; private set; }

    /// <summary>按资源键取当前主题画刷；资源缺失时退回给定十六进制，保证窗体设计器/极端情况下不崩。</summary>
    public static IBrush Brush(string key, string fallback)
    {
        if (Application.Current is { } app &&
            app.Resources.TryGetResource(key, null, out var value) &&
            value is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Color.Parse(fallback));
    }

    private readonly CmcPaths _paths;
    private readonly string _filePath;

    private ThemeStore(CmcPaths paths)
    {
        _paths = paths;
        _filePath = Path.Combine(paths.DataDir, "theme.json");
    }

    public ThemePreset Preset { get; private set; } = ThemePresets.Default;
    public string? CustomAccent { get; private set; }

    /// <summary>
    /// 背景图列表（只存文件名，不含目录），文件位于 CMC/background/；空表示纯色背景。
    /// 旧版 theme.json 只有一张（background.path），读取时会自动迁移成这个列表。
    /// </summary>
    public IReadOnlyList<string> BackgroundPaths => _backgroundPaths;

    private readonly List<string> _backgroundPaths = new();

    /// <summary>是否自动轮播多张背景（至少 2 张时才有意义）。</summary>
    public bool BackgroundRotate { get; private set; }

    /// <summary>轮播间隔（秒）：30 / 60 / 300 / 600 四档，落盘时按整数存。</summary>
    public int BackgroundIntervalSec { get; private set; } = 60;

    /// <summary>背景图模糊半径，0–30 px。</summary>
    public double BackgroundBlur { get; private set; }

    /// <summary>背景图暗化遮罩不透明度，0–80 %。</summary>
    public double BackgroundDim { get; private set; } = 40;

    /// <summary>兼容旧调用：列表里的第一张（没有背景时 null）。</summary>
    public string? BackgroundPath => _backgroundPaths.Count > 0 ? _backgroundPaths[0] : null;

    public bool HasBackground => _backgroundPaths.Count > 0;

    /// <summary>当前生效的强调色（自定义优先，否则取预设）。</summary>
    public string AccentHex => string.IsNullOrWhiteSpace(CustomAccent) ? Preset.Accent : CustomAccent!;

    public string ConfigPath => _filePath;

    /// <summary>主题或背景参数变化后触发；MainWindow 用它重绘背景层。</summary>
    public event Action? Changed;

    // ===================== 读取 =====================

    public static ThemeStore Load(CmcPaths paths)
    {
        var store = new ThemeStore(paths);
        store.ReadFromDisk();
        Current = store;
        return store;
    }

    private void ReadFromDisk()
    {
        var existed = File.Exists(_filePath);
        var upgraded = false;
        JsonObject? root = null;
        if (existed)
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(_filePath)) as JsonObject;
            }
            catch
            {
                // 坏文件按默认主题处理；下次保存会覆盖成合法 JSON
                root = null;
            }
        }

        if (root is not null)
        {
            Preset = ThemePreset.Find(Str(root["preset"])) ?? ThemePresets.Default;

            var accent = Str(root["accent"]);
            if (!string.IsNullOrWhiteSpace(accent) && Color.TryParse(accent, out var parsed))
            {
                CustomAccent = ToHex(parsed);
                // 预设文字色是按预设强调色算的；自定义强调色只换强调色本身，
                // 保证文字对比度仍由预设负责。
            }

            if (root["background"] is JsonObject background)
            {
                // 新格式：paths 数组；旧格式：只有 path（单张）。
                // 旧格式读进来就迁移成列表，下一次 Save 会写回新格式（path 键被删掉）。
                if (background["paths"] is JsonArray list)
                {
                    foreach (var item in list)
                    {
                        var name = CleanFileName(Str(item));
                        if (name is not null) _backgroundPaths.Add(name);
                    }
                }

                if (_backgroundPaths.Count == 0)
                {
                    var single = CleanFileName(Str(background["path"]));
                    if (single is not null)
                    {
                        _backgroundPaths.Add(single);
                        // 旧格式（只有 path）立刻落盘成 paths 数组，别等用户下次改设置
                        upgraded = true;
                    }
                }

                BackgroundRotate = Bool(background["rotate"], false);
                BackgroundIntervalSec = (int)Math.Clamp(Num(background["intervalSec"], 60), 5, 3600);
                BackgroundBlur = Math.Clamp(Num(background["blur"], 0), 0, 30);
                BackgroundDim = Math.Clamp(Num(background["dim"], 40), 0, 80);
            }

            DedupeBackgrounds();
        }

        if (upgraded) Save();

        // 首次运行（还没有 theme.json）时，接管旧版写在 settings.json 里的背景图文件名，
        // 避免升级后用户的墙纸突然消失。之后 theme.json 就是唯一来源。
        if (!existed && _backgroundPaths.Count == 0)
        {
            try
            {
                var legacy = SettingsStore.Open(_paths).Text("backgroundImage", "");
                if (!string.IsNullOrWhiteSpace(legacy))
                {
                    var name = CleanFileName(legacy);
                    if (name is not null) _backgroundPaths.Add(name);
                    BackgroundBlur = 0;
                    BackgroundDim = 40;
                    Save();
                }
            }
            catch
            {
                // 迁移失败不影响启动
            }
        }
    }

    // ===================== 应用 =====================

    /// <summary>把当前预设写进 Application.Resources（11 个 Color + 对应画刷 + 派生色）。</summary>
    public void Apply()
    {
        if (Application.Current is not { } app) return;

        var ink950 = Parse(Preset.Ink950, Color.Parse("#070B10"));
        var ink900 = Parse(Preset.Ink900, Color.Parse("#0B1018"));
        var ink850 = Parse(Preset.Ink850, Color.Parse("#101722"));
        var ink800 = Parse(Preset.Ink800, Color.Parse("#151E2B"));
        var ink700 = Parse(Preset.Ink700, Color.Parse("#1D2937"));
        var accent = Parse(AccentHex, Color.Parse("#3DD68C"));
        var accentDim = Parse(Preset.AccentDim, Color.Parse("#2AAE73"));
        var accentOn = Parse(Preset.AccentOn, Color.Parse("#061018"));
        var text = Parse(Preset.Text, Color.Parse("#E6EDF6"));
        var textSoft = Parse(Preset.TextSoft, Color.Parse("#C7D3E2"));
        var muted = Parse(Preset.Muted, Color.Parse("#8A99AC"));

        // 一次改完全部 11 个键：每个键都会触发一次 DynamicResource 刷新，
        // 但都在同一个 UI 线程消息里完成，用户看不到中间态。
        SetColor(app, "Ink950", ink950);
        SetColor(app, "Ink900", ink900);
        SetColor(app, "Ink850", ink850);
        SetColor(app, "Ink800", ink800);
        SetColor(app, "Ink700", ink700);
        SetColor(app, "Accent", accent);
        SetColor(app, "AccentDim", accentDim);
        SetColor(app, "AccentOn", accentOn);
        SetColor(app, "Text", text);
        SetColor(app, "TextSoft", textSoft);
        SetColor(app, "Muted", muted);
        SetColor(app, "AccentColor", accent); // 旧别名

        // 画刷对象整体换新：即使 XAML 里的 Color="{DynamicResource ...}" 没接上，
        // 这里也能保证背景/前景色正确。
        SetBrush(app, "Ink950Brush", ink950);
        SetBrush(app, "Ink900Brush", ink900);
        SetBrush(app, "Ink850Brush", ink850);
        SetBrush(app, "Ink800Brush", ink800);
        SetBrush(app, "Ink700Brush", ink700);
        SetBrush(app, "AccentBrush", accent);
        SetBrush(app, "AccentDimBrush", accentDim);
        SetBrush(app, "AccentOnBrush", accentOn);
        SetBrush(app, "TextBrush", text);
        SetBrush(app, "TextSoftBrush", textSoft);
        SetBrush(app, "MutedBrush", muted);

        // 派生色：强调色悬停、强调色淡底、卡片玻璃底。
        // 浅色主题下强调色变深、玻璃底更不透明，保证白底/亮图上的文字对比度。
        bool light = IsLight(ink950);
        var accentHover = light ? Shade(accent, -0.12) : Shade(accent, 0.18);
        var accentSoft = Blend(accent, ink900, 0.14);
        var accentSoftHover = Blend(accent, ink900, 0.22);
        var accentSoftBorder = Blend(accent, ink900, 0.40);
        var glass = Color.FromArgb(light ? (byte)0xC0 : (byte)0x99, ink900.R, ink900.G, ink900.B);

        SetColor(app, "AccentHover", accentHover);
        SetBrush(app, "AccentHoverBrush", accentHover);
        SetBrush(app, "AccentSoftBrush", accentSoft);
        SetBrush(app, "AccentSoftHoverBrush", accentSoftHover);
        SetBrush(app, "AccentSoftBorderBrush", accentSoftBorder);
        SetBrush(app, "GlassBrush", glass);

        // 账户类型标识色：dark 下保持原亮蓝/亮紫，light 下压暗，避免浅底上看不清。
        var typeMsa = Parse("#5AA9E6", Color.Parse("#5AA9E6"));
        var typeAuthlib = Parse("#B98CFF", Color.Parse("#B98CFF"));
        if (light)
        {
            typeMsa = Shade(typeMsa, -0.22);
            typeAuthlib = Shade(typeAuthlib, -0.22);
        }
        // 语义色：浅色主题下把错误/警告压暗，保障白底对比度；深色回到原来的亮色。
        var danger = Parse(light ? "#C0392B" : "#F87171", Color.Parse("#F87171"));
        var warning = Parse(light ? "#B54708" : "#F6C177", Color.Parse("#F6C177"));
        var warningDim = Parse(light ? "#8A5A00" : "#C9A46A", Color.Parse("#C9A46A"));
        SetColor(app, "Danger", danger);
        SetBrush(app, "DangerBrush", danger);
        SetColor(app, "Warning", warning);
        SetBrush(app, "WarningBrush", warning);
        SetColor(app, "WarningDim", warningDim);
        SetBrush(app, "WarningDimBrush", warningDim);

        SetColor(app, "TypeMsa", typeMsa);
        SetColor(app, "TypeAuthlib", typeAuthlib);
        SetBrush(app, "TypeMsaBrush", typeMsa);
        SetBrush(app, "TypeAuthlibBrush", typeAuthlib);

        // 运行日志的终端配色：浅色主题下换成浅底深字，否则原来的亮绿字在白底上几乎看不清。
        var terminalBg = light ? Color.Parse("#F7F1F4") : Color.Parse("#05080C");
        var terminalText = light ? Color.Parse("#5C1F33") : Color.Parse("#9FE8C0");
        SetColor(app, "TerminalBg", terminalBg);
        SetColor(app, "TerminalText", terminalText);
        SetBrush(app, "TerminalBgBrush", terminalBg);
        SetBrush(app, "TerminalTextBrush", terminalText);

        // Fluent 的弹窗/滚动条/ComboBox 下拉跟随主题变体；仅切资源不会改变系统控件模板。
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    // ===================== 修改 =====================

    /// <summary>切换预设（自定义强调色会被清掉）。立即生效并落盘。</summary>
    public void SetPreset(string id)
    {
        var preset = ThemePreset.Find(id);
        if (preset is null) return;

        Preset = preset;
        CustomAccent = null;
        Apply();
        Save();
        Changed?.Invoke();
    }

    /// <summary>设置/清除自定义强调色。传 null 或非法值表示回到预设强调色。</summary>
    public void SetAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || !Color.TryParse(hex, out var color))
        {
            CustomAccent = null;
        }
        else
        {
            CustomAccent = ToHex(color);
        }

        Apply();
        Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// 兼容旧接口：设置**单张**背景图（传 null 等于清空）。
    /// 新代码用 <see cref="SetBackgrounds"/> / <see cref="AddBackgrounds"/> 管理多张。
    /// </summary>
    public void SetBackground(string? fileName, double? blur = null, double? dim = null)
    {
        var name = CleanFileName(fileName);
        _backgroundPaths.Clear();
        if (name is not null) _backgroundPaths.Add(name);
        if (blur.HasValue) BackgroundBlur = Math.Clamp(blur.Value, 0, 30);
        if (dim.HasValue) BackgroundDim = Math.Clamp(dim.Value, 0, 80);
        Commit();
    }

    /// <summary>整体替换背景图列表（列表为空 = 纯色背景）。只传文件名，图片由 BackgroundImage.Import 复制到 CMC/background/。</summary>
    public void SetBackgrounds(IEnumerable<string> fileNames, double? blur = null, double? dim = null)
    {
        _backgroundPaths.Clear();
        foreach (var name in fileNames)
        {
            var clean = CleanFileName(name);
            if (clean is not null) _backgroundPaths.Add(clean);
        }

        DedupeBackgrounds();
        if (blur.HasValue) BackgroundBlur = Math.Clamp(blur.Value, 0, 30);
        if (dim.HasValue) BackgroundDim = Math.Clamp(dim.Value, 0, 80);
        Commit();
    }

    /// <summary>追加背景图（已在列表里的同名文件不重复添加，保留原位置）。</summary>
    public void AddBackgrounds(IEnumerable<string> fileNames, double? blur = null, double? dim = null)
    {
        foreach (var name in fileNames)
        {
            var clean = CleanFileName(name);
            if (clean is null) continue;
            if (_backgroundPaths.Any(p => string.Equals(p, clean, StringComparison.OrdinalIgnoreCase))) continue;
            _backgroundPaths.Add(clean);
        }

        if (blur.HasValue) BackgroundBlur = Math.Clamp(blur.Value, 0, 30);
        if (dim.HasValue) BackgroundDim = Math.Clamp(dim.Value, 0, 80);
        Commit();
    }

    /// <summary>从列表里移除一张（不删磁盘文件，用户还能重新添加）。</summary>
    public void RemoveBackground(string? fileName)
    {
        var name = CleanFileName(fileName);
        if (name is null) return;
        var index = _backgroundPaths.FindIndex(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        _backgroundPaths.RemoveAt(index);
        if (_backgroundPaths.Count < 2) BackgroundRotate = false;
        Commit();
    }

    /// <summary>上移一位（delta=-1）；已经在顶部就不动。</summary>
    public void MoveBackground(string? fileName, int delta)
    {
        var name = CleanFileName(fileName);
        if (name is null) return;
        var index = _backgroundPaths.FindIndex(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;

        var target = Math.Clamp(index + delta, 0, _backgroundPaths.Count - 1);
        if (target == index) return;

        var item = _backgroundPaths[index];
        _backgroundPaths.RemoveAt(index);
        _backgroundPaths.Insert(target, item);
        Commit();
    }

    /// <summary>轮播开关/间隔（至少 2 张时开关才有意义；不足 2 张时强制关闭）。</summary>
    public void SetRotation(bool rotate, int? intervalSec = null)
    {
        if (intervalSec.HasValue) BackgroundIntervalSec = (int)Math.Clamp(intervalSec.Value, 5, 3600);
        BackgroundRotate = rotate && _backgroundPaths.Count >= 2;
        Commit();
    }

    /// <summary>只改模糊/暗化（拖滑杆时用，不动列表和轮播节奏）。</summary>
    public void SetBackgroundOptions(double? blur = null, double? dim = null)
    {
        if (blur.HasValue) BackgroundBlur = Math.Clamp(blur.Value, 0, 30);
        if (dim.HasValue) BackgroundDim = Math.Clamp(dim.Value, 0, 80);
        Commit();
    }

    /// <summary>清空全部背景图并重置模糊/暗化（theme.json 里的 background 节点会被整体删掉）。</summary>
    public void ClearBackground()
    {
        _backgroundPaths.Clear();
        BackgroundRotate = false;
        BackgroundBlur = 0;
        BackgroundDim = 0;
        Commit();
    }

    /// <summary>恢复默认主题 + 默认背景。供「重置」类操作使用。</summary>
    public void ResetAll()
    {
        Preset = ThemePresets.Default;
        CustomAccent = null;
        _backgroundPaths.Clear();
        BackgroundRotate = false;
        BackgroundBlur = 0;
        BackgroundDim = 0;
        Apply();
        Commit();
    }

    private void Commit()
    {
        Save();
        Changed?.Invoke();
    }

    /// <summary>只取文件名部分（防止 theme.json 被手改成 ../../evil.png 之类的越界路径）；空串返回 null。</summary>
    private static string? CleanFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var name = Path.GetFileName(fileName.Trim().Trim('"'));
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>去重（忽略大小写）并保持原顺序。</summary>
    private void DedupeBackgrounds()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = _backgroundPaths.Count - 1; i >= 0; i--)
        {
            if (!seen.Add(_backgroundPaths[i])) _backgroundPaths.RemoveAt(i);
        }
    }

    // ===================== 写盘 =====================

    private void Save()
    {
        // 每次都重新读磁盘，只改自己负责的键，文件里其它未知键/顺序其余部分保留。
        JsonObject root;
        try
        {
            root = File.Exists(_filePath)
                ? JsonNode.Parse(File.ReadAllText(_filePath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        root["preset"] = Preset.Id;
        if (string.IsNullOrWhiteSpace(CustomAccent))
        {
            root.Remove("accent");
        }
        else
        {
            root["accent"] = CustomAccent;
        }

        if (HasBackground)
        {
            var background = root["background"] as JsonObject ?? new JsonObject();
            root["background"] = background;

            var paths = new JsonArray();
            foreach (var name in _backgroundPaths) paths.Add(name);
            background["paths"] = paths;
            background["rotate"] = BackgroundRotate;
            background["intervalSec"] = BackgroundIntervalSec;
            background["blur"] = (int)Math.Round(BackgroundBlur);
            background["dim"] = (int)Math.Round(BackgroundDim);
            // 旧字段（单张）已被 paths 取代，写回时删掉，避免两份数据打架
            background.Remove("path");
        }
        else
        {
            // 没有背景图时整个节点删掉，theme.json 回到干净状态（验收：background 清空）
            root.Remove("background");
        }

        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            // .NET 8 下 JsonNode 写回需要显式 resolver，否则启动时迁移旧格式会抛
            // InvalidOperationException: JsonSerializerOptions instance must specify a TypeInfoResolver
            TypeInfoResolver = JsonSerializerOptions.Default.TypeInfoResolver,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = _filePath + ".tmp-" + Environment.ProcessId + "-" + DateTime.Now.Ticks;
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(_filePath))
            {
                try
                {
                    File.Replace(temp, _filePath, destinationBackupFileName: null);
                    return;
                }
                catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
                {
                    // 回退到 Move 覆盖
                }
            }

            File.Move(temp, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 临时文件删不掉不影响主流程
            }
        }
    }

    // ===================== 工具 =====================

    private static void SetColor(Application app, string key, Color color) => app.Resources[key] = color;

    private static void SetBrush(Application app, string key, Color color) => app.Resources[key] = new SolidColorBrush(color);

    private static Color Parse(string hex, Color fallback) => Color.TryParse(hex, out var c) ? c : fallback;

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static double Luminance(Color c) =>
        (0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B));

    private static double Channel(byte value)
    {
        double v = value / 255.0;
        return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static bool IsLight(Color c) => Luminance(c) > 0.5;

    /// <summary>amount &gt; 0 向白色提亮，&lt; 0 向黑色压暗。</summary>
    private static Color Shade(Color c, double amount)
    {
        double t = Math.Clamp(Math.Abs(amount), 0, 1);
        byte target = amount >= 0 ? (byte)255 : (byte)0;
        byte Mix(byte v) => (byte)Math.Clamp(Math.Round(v + (target - v) * t), 0, 255);
        return Color.FromArgb(c.A, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    /// <summary>把 fg 按 amount 混到 bg 上（结果不透明）。</summary>
    private static Color Blend(Color fg, Color bg, double amount)
    {
        double t = Math.Clamp(amount, 0, 1);
        byte Mix(byte f, byte b) => (byte)Math.Clamp(Math.Round(f * t + b * (1 - t)), 0, 255);
        return Color.FromArgb(255, Mix(fg.R, bg.R), Mix(fg.G, bg.G), Mix(fg.B, bg.B));
    }

    private static string? Str(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }

    private static double Num(JsonNode? node, double fallback)
    {
        if (node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number))
            return number;
        return fallback;
    }

    private static bool Bool(JsonNode? node, bool fallback)
    {
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        return fallback;
    }
}
