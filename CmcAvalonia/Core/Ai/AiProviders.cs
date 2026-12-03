using System;
using System.Collections.Generic;
using System.Linq;

namespace CmcAvalonia.Core.Ai;

/// <summary>
/// 一个内置服务商预设。纯数据，不依赖 Avalonia / 网络，方便单独跑断言。
/// </summary>
/// <param name="Id">稳定 id，会写进 CMC/ai/config.json 的 provider 字段。</param>
/// <param name="Name">下拉里显示的名字。</param>
/// <param name="BaseUrl">OpenAI 兼容接口的根地址（通常到 /v1 这一层）。</param>
/// <param name="DefaultModel">选中预设时自动填进「模型」的常用模型。</param>
/// <param name="NeedsKey">是否必须 API Key；本地 Ollama 为 false。</param>
/// <param name="Note">下拉下方的备注（如「国内直连」「无需 Key」）。</param>
public sealed record AiProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    string DefaultModel,
    bool NeedsKey,
    string Note);

/// <summary>
/// AI 崩溃分析的内置服务商预设表 + 纯函数工具。
/// 这里只做「字符串 → 预设」的换算，不读配置、不发请求，所以可以脱离 UI 自测。
/// </summary>
public static class AiProviders
{
    public const string CustomId = "custom";

    /// <summary>顺序就是下拉里的顺序（与需求给出的表一致），末尾一定是「自定义」。</summary>
    private static readonly AiProviderPreset[] Presets =
    {
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4o-mini", true, "需外网"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat", true, "国内直连"),
        new("moonshot", "月之暗面 Kimi", "https://api.moonshot.cn/v1", "moonshot-v1-8k", true, "国内直连"),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", true, "国内直连"),
        new("dashscope", "阿里通义", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", true, "国内直连 · OpenAI 兼容模式"),
        new("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct", true, "有免费额度"),
        new("ollama", "本地 Ollama", "http://127.0.0.1:11434/v1", "qwen2.5:7b", false, "无需 Key · 本地服务"),
        new("custom", "自定义", string.Empty, string.Empty, true, "手动填写服务地址与模型"),
    };

    /// <summary>全部预设（按下拉顺序，末尾一定是「自定义」）。</summary>
    public static IReadOnlyList<AiProviderPreset> All() => Presets;

    /// <summary>按 id 查找；未知 id 返回 null（大小写与首尾空格不敏感）。</summary>
    public static AiProviderPreset? Find(string? id)
    {
        var key = (id ?? string.Empty).Trim();
        if (key.Length == 0) return null;
        return Presets.FirstOrDefault(preset => string.Equals(preset.Id, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>「自定义」预设本身（永远存在）。</summary>
    public static AiProviderPreset Custom => Find(CustomId)!;

    /// <summary>该预设建议填的模型；未知 id / 自定义返回空串。</summary>
    public static string SuggestModel(string? id) => Find(id)?.DefaultModel ?? string.Empty;

    /// <summary>
    /// 规范化服务地址：
    /// 1. 去首尾空格、补 https://；
    /// 2. 去掉尾部多余的 /；
    /// 3. 去掉误填的 /chat/completions（程序会自己拼）；
    /// 4. 末段已经是版本号（v1 / v4 / v1beta …）就不再补，否则补 /v1。
    /// 这样 ollama（…/v1）、dashscope（…/compatible-mode/v1）、智谱（…/v4）都不会被补成 /v1/v1。
    /// </summary>
    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var text = (baseUrl ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text;
        }

        text = text.TrimEnd('/');

        const string chatPath = "/chat/completions";
        if (text.EndsWith(chatPath, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^chatPath.Length].TrimEnd('/');
        }

        if (text.Length == 0) return string.Empty;
        return HasVersionSuffix(text) ? text : text + "/v1";
    }

    /// <summary>
    /// 根据用户已填的 baseUrl 反查预设，用于旧配置升级时把「只有 baseUrl」的配置显示成正确的服务商。
    /// 认不出时返回 <see cref="Custom"/>，绝不返回 null。
    /// </summary>
    public static AiProviderPreset Match(string? baseUrl)
    {
        var raw = (baseUrl ?? string.Empty).Trim();
        if (raw.Length == 0) return Custom;

        var normalized = NormalizeBaseUrl(raw);
        if (normalized.Length == 0 || !Uri.TryCreate(normalized, UriKind.Absolute, out var target))
        {
            return Custom;
        }

        foreach (var preset in Presets)
        {
            if (preset.Id == CustomId) continue;
            if (!Uri.TryCreate(preset.BaseUrl, UriKind.Absolute, out var candidate)) continue;
            if (!string.Equals(target.Host, candidate.Host, StringComparison.OrdinalIgnoreCase)) continue;
            if (target.Port != candidate.Port) continue;

            var targetPath = target.AbsolutePath.TrimEnd('/');
            var candidatePath = candidate.AbsolutePath.TrimEnd('/');
            if (targetPath.Length == 0 || candidatePath.Length == 0) return preset;
            if (string.Equals(targetPath, candidatePath, StringComparison.OrdinalIgnoreCase)) return preset;

            // 用户可能只填到域名，或者多填/少填了一段路径（如 dashscope 的 compatible-mode）
            if (targetPath.StartsWith(candidatePath + "/", StringComparison.OrdinalIgnoreCase) ||
                candidatePath.StartsWith(targetPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        // 本机 Ollama：localhost 与 127.0.0.1 视为同一个服务
        if (IsOllamaAddress(target)) return Find("ollama")!;

        return Custom;
    }

    private static bool IsOllamaAddress(Uri uri)
    {
        if (uri.Port != 11434) return false;
        if (string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>末段是不是 v1 / v2 / v4 / v1beta 这类版本号。</summary>
    private static bool HasVersionSuffix(string url)
    {
        var slash = url.LastIndexOf('/');
        var segment = slash >= 0 ? url[(slash + 1)..] : url;
        if (segment.Length < 2) return false;
        if (segment[0] != 'v' && segment[0] != 'V') return false;

        var index = 1;
        while (index < segment.Length && char.IsDigit(segment[index])) index++;
        if (index == 1) return false; // 只有 v，没有数字

        // 允许 v1beta / v2alpha1 这种后缀（只允许字母，防止把 /v1/foo 误判）
        for (; index < segment.Length; index++)
        {
            if (!char.IsLetter(segment[index])) return false;
        }

        return true;
    }
}
