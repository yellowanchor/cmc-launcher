using System;
using System.IO;
using System.Text;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// <c>options.txt</c> 的小补丁：移植旧版 <c>core/optionsTxt.ts</c> 的 <c>patchOptionsFullscreen</c>
/// 与 <c>applyWindowPreference</c>。
///
/// 目标：只改 <c>fullscreen:</c> 这一行，其它行（按键绑定、资源包列表等）原样保留，
/// 换行符风格（CRLF/LF）和末尾换行也保持原样。
/// </summary>
public static class OptionsTxt
{
    /// <summary>给日志用的结果：patched / unchanged / missing。</summary>
    public enum PatchResult
    {
        /// <summary>文件本来就是这个值，没动。</summary>
        Unchanged,

        /// <summary>改写了 fullscreen 行。</summary>
        Patched,

        /// <summary>options.txt 不存在（gameDir 里还没启动过一次），跳过。</summary>
        Missing,
    }

    /// <summary>启动器默认语言：简体中文。只在 options.txt 里**没有** <c>lang:</c> 行时补，玩家自己改过就不动。</summary>
    public const string DefaultLanguage = "zh_cn";

    /// <summary>
    /// 纯函数：确保文本里有 <c>lang:</c> 行；已有（不管是什么值）就原样返回，没有就追加 <c>lang:zh_cn</c>。
    /// 换行符风格与末尾换行保持原样。
    /// </summary>
    public static string PatchLanguage(string text, string language = DefaultLanguage)
    {
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n");
        var trailing = normalized.EndsWith("\n", StringComparison.Ordinal);
        var body = trailing ? normalized[..^1] : normalized;
        var lines = body.Length == 0 ? Array.Empty<string>() : body.Split('\n');

        foreach (var line in lines)
        {
            if (line.StartsWith("lang:", StringComparison.Ordinal)) return text;
        }

        var list = new System.Collections.Generic.List<string>(lines) { "lang:" + language };
        var result = string.Join("\n", list) + "\n";
        return nl == "\r\n" ? result.Replace("\n", "\r\n") : result;
    }

    /// <summary>
    /// 把文本里的 <c>lang:</c> 行改成目标值；没有就追加。只给「一次性迁移」用。
    /// </summary>
    public static string ForceLanguage(string text, string language = DefaultLanguage)
    {
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n");
        var trailing = normalized.EndsWith("\n", StringComparison.Ordinal);
        var body = trailing ? normalized[..^1] : normalized;
        var lines = body.Length == 0 ? Array.Empty<string>() : body.Split('\n');

        var replaced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("lang:", StringComparison.Ordinal))
            {
                lines[i] = "lang:" + language;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            var list = new System.Collections.Generic.List<string>(lines) { "lang:" + language };
            lines = list.ToArray();
        }

        var result = string.Join("\n", lines) + "\n";
        return nl == "\r\n" ? result.Replace("\n", "\r\n") : result;
    }

    /// <summary>
    /// 一次性迁移标记：游戏自己生成的 options.txt 默认是 <c>lang:en_us</c>，
    /// 启动器第一次看到时改成简中并写这个标记；之后玩家自己在游戏里改语言就不会再被覆盖。
    /// </summary>
    private static string LanguageMarker(string gameDir) => Path.Combine(gameDir, ".cmc-lang-default");

    /// <summary>纯函数：把文本里的 fullscreen 行改成目标值，找不到就插到末尾。</summary>
    public static string PatchFullscreen(string text, bool fullscreen)
    {
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var line = fullscreen ? "fullscreen:true" : "fullscreen:false";

        // 统一成 \n 处理，最后再换回去
        var normalized = text.Replace("\r\n", "\n");
        var trailing = normalized.EndsWith("\n", StringComparison.Ordinal);
        var body = trailing ? normalized[..^1] : normalized;
        var lines = body.Length == 0 ? Array.Empty<string>() : body.Split('\n');

        var replaced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("fullscreen:", StringComparison.Ordinal))
            {
                lines[i] = line;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            var list = new System.Collections.Generic.List<string>(lines) { line };
            lines = list.ToArray();
        }

        var result = string.Join("\n", lines) + (trailing || !replaced ? "\n" : string.Empty);
        // 补 fullscreen 行时也保证末尾有换行，避免 MC 追加时连成一行
        if (!result.EndsWith("\n", StringComparison.Ordinal)) result += "\n";
        return nl == "\r\n" ? result.Replace("\n", "\r\n") : result;
    }

    /// <summary>
    /// 写入游戏目录的 options.txt。文件不存在时不创建（等 MC 自己生成，避免造出半个配置）。
    /// </summary>
    public static PatchResult Apply(string gameDir, bool fullscreen, out string message)
    {
        var file = Path.Combine(gameDir, "options.txt");
        message = string.Empty;

        if (!File.Exists(file))
        {
            // 全新实例第一次启动前由启动器建一份最小 options.txt：
            // 只写语言与全屏两项，其余键等 MC 自己补齐（MC 会在后续启动时追加，不会清空已有行）。
            try
            {
                var seed = "lang:" + DefaultLanguage + "\n" + "fullscreen:" + (fullscreen ? "true" : "false") + "\n";
                File.WriteAllText(file, seed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                message = $"已生成 options.txt（默认简体中文 zh_cn，全屏 {(fullscreen ? "true" : "false")}）";
                return PatchResult.Patched;
            }
            catch (Exception ex)
            {
                message = $"生成 options.txt 失败（{ex.Message}），游戏首次启动会用英文默认值";
                return PatchResult.Missing;
            }
        }

        try
        {
            var text = File.ReadAllText(file);

            // 语言：缺失就补；等于 MC 默认的 en_us 且没迁移过 → 一次性改成简中（尊重玩家之后的选择）
            var next = PatchLanguage(text);
            var marker = LanguageMarker(gameDir);
            if (string.Equals(text, next, StringComparison.Ordinal) &&
                text.Contains("lang:en_us", StringComparison.Ordinal) &&
                !File.Exists(marker))
            {
                next = ForceLanguage(text);
                try { File.WriteAllText(marker, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { }
            }

            var languageAdded = !string.Equals(text, next, StringComparison.Ordinal);
            next = PatchFullscreen(next, fullscreen);
            if (string.Equals(text, next, StringComparison.Ordinal))
            {
                message = $"options.txt 已是 fullscreen:{(fullscreen ? "true" : "false")}、语言 {DefaultLanguage}，无需改动";
                return PatchResult.Unchanged;
            }

            File.WriteAllText(file, next, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            // 保留一份备份，改坏了还能手动恢复（旧版也是这个思路）
            try
            {
                File.Copy(file, file + ".bak", overwrite: true);
            }
            catch
            {
                // 备份失败不影响本次启动
            }

            message = languageAdded
                ? $"options.txt 已补语言 {DefaultLanguage} 并同步 fullscreen:{(fullscreen ? "true" : "false")}"
                : $"options.txt 已同步 fullscreen:{(fullscreen ? "true" : "false")}";
            return PatchResult.Patched;
        }
        catch (Exception ex)
        {
            message = $"options.txt 同步失败（{ex.Message}），游戏仍会按参数启动";
            return PatchResult.Missing;
        }
    }
}
