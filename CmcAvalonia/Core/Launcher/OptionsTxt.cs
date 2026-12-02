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
            message = "options.txt 不存在（首次启动由游戏生成），跳过全屏同步";
            return PatchResult.Missing;
        }

        try
        {
            var text = File.ReadAllText(file);
            var next = PatchFullscreen(text, fullscreen);
            if (string.Equals(text, next, StringComparison.Ordinal))
            {
                message = $"options.txt fullscreen 已是 {(fullscreen ? "true" : "false")}，无需改动";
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

            message = $"options.txt 已同步 fullscreen:{(fullscreen ? "true" : "false")}";
            return PatchResult.Patched;
        }
        catch (Exception ex)
        {
            message = $"options.txt 同步失败（{ex.Message}），游戏仍会按参数启动";
            return PatchResult.Missing;
        }
    }
}
