using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Ai;

/// <summary>AI 崩溃分析的落盘位置（严格沿用旧版路径）。</summary>
public static class AiPaths
{
    public static string Dir(CmcPaths paths) => Path.Combine(paths.DataDir, "ai");

    public static string ConfigFile(CmcPaths paths) => Path.Combine(Dir(paths), "config.json");

    public static string KeysFile(CmcPaths paths) => Path.Combine(Dir(paths), "keys.json");

    public static string ReportsDir(CmcPaths paths) => Path.Combine(Dir(paths), "reports");

    /// <summary>最近一次报告的 Markdown 副本（旧版 CMC/ai/latest.md）。</summary>
    public static string LatestReport(CmcPaths paths) => Path.Combine(Dir(paths), "latest.md");

    /// <summary>最近一次崩溃上下文的 JSON 副本（旧版 CMC/ai/latest.context.json）。</summary>
    public static string LatestContext(CmcPaths paths) => Path.Combine(Dir(paths), "latest.context.json");

    public static string ReportDir(CmcPaths paths, string id) => Path.Combine(ReportsDir(paths), id);
}

/// <summary>
/// CMC/ai/config.json。旧版是嵌套结构（http/anthropic/agent/include…），
/// 新版按 P8 规格改成扁平结构；读取时仍兼容旧文件里的嵌套字段，避免升级后配置丢失。
/// </summary>
public sealed class AiConfig
{
    /// <summary>旧版「OpenAI 兼容」协议标记，只用于报告标签与默认值兼容。</summary>
    public const string ProviderOpenAi = "openai-compatible";

    public const string ProviderLocalAgent = "local-agent";

    /// <summary>新配置默认的预设 id（见 AiProviders）。</summary>
    public const string DefaultProviderId = "openai";

    /// <summary>总开关，默认关闭：关闭时不收集、不发送、也拒绝把密钥写进磁盘。</summary>
    public bool Enabled { get; set; }

    /// <summary>崩溃后自动分析（还要 Enabled 为 true 才生效）。</summary>
    public bool AutoAnalyze { get; set; }

    /// <summary>
    /// 服务商预设 id（openai / deepseek / moonshot / zhipu / dashscope / siliconflow / ollama / custom）；
    /// 本地 agent 模式固定写 local-agent。旧配置只有 baseUrl 时，加载阶段会用 AiProviders.Match 推断。
    /// </summary>
    public string Provider { get; set; } = DefaultProviderId;

    /// <summary>OpenAI 兼容服务地址，例如 https://api.deepseek.com/v1。</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    public string Model { get; set; } = "gpt-4o-mini";

    public double Temperature { get; set; } = 0.2;

    public int MaxTokens { get; set; } = 1800;

    /// <summary>自动分析的冷却秒数（默认 120）。</summary>
    public int CooldownSeconds { get; set; } = 120;

    /// <summary>本地 agent 命令模板；空 = 未配置（点分析会提示）。</summary>
    public string LocalAgentCommand { get; set; } = string.Empty;

    /// <summary>上下文里携带的日志行数（默认 400）。</summary>
    public int LogLines { get; set; } = 400;

    public bool IsLocalAgent => string.Equals(Provider, ProviderLocalAgent, StringComparison.OrdinalIgnoreCase);

    public AiConfig Clone() => new()
    {
        Enabled = Enabled,
        AutoAnalyze = AutoAnalyze,
        Provider = Provider,
        BaseUrl = BaseUrl,
        Model = Model,
        Temperature = Temperature,
        MaxTokens = MaxTokens,
        CooldownSeconds = CooldownSeconds,
        LocalAgentCommand = LocalAgentCommand,
        LogLines = LogLines,
    };

    public static AiConfig Load(CmcPaths paths)
    {
        var config = new AiConfig();
        try
        {
            var file = AiPaths.ConfigFile(paths);
            if (!File.Exists(file)) return config;
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject root) return config;

            config.Enabled = Bool(root, "enabled", false);
            config.AutoAnalyze = Bool(root, "autoAnalyze", false);
            config.BaseUrl = Str(root, "baseUrl", config.BaseUrl).Trim();
            config.Model = Str(root, "model", config.Model).Trim();
            config.Temperature = Num(root, "temperature", config.Temperature, 0, 2);
            config.MaxTokens = Int(root, "maxTokens", config.MaxTokens, 128, 32000);
            config.CooldownSeconds = Int(root, "cooldownSeconds", config.CooldownSeconds, 0, 86400);
            config.LocalAgentCommand = Str(root, "localAgentCommand", string.Empty).Trim();
            config.LogLines = Int(root, "logLines", config.LogLines, 50, 2000);

            // ---- 旧版嵌套结构兼容 ---------------------------------------
            if (root["http"] is JsonObject http)
            {
                if (Str(root, "baseUrl", string.Empty).Length == 0)
                    config.BaseUrl = Str(http, "baseUrl", config.BaseUrl).Trim();
                if (Str(root, "model", string.Empty).Length == 0)
                    config.Model = Str(http, "model", config.Model).Trim();
                if (root["temperature"] is null) config.Temperature = Num(http, "temperature", config.Temperature, 0, 2);
                if (root["maxTokens"] is null) config.MaxTokens = Int(http, "maxOutputTokens", config.MaxTokens, 128, 32000);
            }
            if (root["agent"] is JsonObject agent && config.LocalAgentCommand.Length == 0)
                config.LocalAgentCommand = Str(agent, "command", string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(config.BaseUrl)) config.BaseUrl = "https://api.openai.com/v1";
            if (string.IsNullOrWhiteSpace(config.Model)) config.Model = "gpt-4o-mini";

            // provider 放在 baseUrl 之后解析：旧文件可能没有 provider，或者只有旧值
            // openai-compatible，此时靠 baseUrl 反查预设，不破坏旧配置。
            config.Provider = ResolveProvider(Str(root, "provider", string.Empty), config.BaseUrl);
        }
        catch
        {
            // 配置坏了就用默认值，不影响启动器
        }

        return config;
    }

    public void Save(CmcPaths paths)
    {
        var file = AiPaths.ConfigFile(paths);

        // 在旧文件上改，而不是整份重写：这样用户/新版本写进来的未知字段不会丢。
        var root = ReadExisting(file);
        root["enabled"] = Enabled;
        root["autoAnalyze"] = AutoAnalyze;
        root["provider"] = IsLocalAgent ? ProviderLocalAgent : NormalizePresetId(Provider, BaseUrl);
        root["baseUrl"] = BaseUrl ?? string.Empty;
        root["model"] = Model ?? string.Empty;
        root["temperature"] = Math.Round(Temperature, 2);
        root["maxTokens"] = MaxTokens;
        root["cooldownSeconds"] = CooldownSeconds;
        root["localAgentCommand"] = LocalAgentCommand ?? string.Empty;
        root["logLines"] = LogLines;
        WriteJson(file, root);
    }

    private static JsonObject ReadExisting(string file)
    {
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject existing) return existing;
        }
        catch
        {
            // 旧文件坏了就按新文件写，不影响界面
        }

        return new JsonObject();
    }

    /// <summary>
    /// JsonNode.ToJsonString(options) 会先把 options 标记为只读；.NET 8 要求此时必须有
    /// TypeInfoResolver，否则抛「must specify a TypeInfoResolver setting」。这里显式给反射解析器。
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static void WriteJson(string path, JsonNode node)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var json = node.ToJsonString(JsonOptions);
        var temp = path + ".tmp-" + Environment.ProcessId;
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    /// <summary>
    /// 读取时的 provider 兼容：
    /// - local-agent（旧版还写过 agent / local）→ 本地 agent；
    /// - 已知预设 id → 原样保留；
    /// - custom → 原样保留（不要因为 baseUrl 碰巧像某个预设就改掉用户的选择）；
    /// - 旧版 openai-compatible / 空值 / 非法值 → 用 baseUrl 反查预设。
    /// </summary>
    private static string ResolveProvider(string? raw, string baseUrl)
    {
        var key = (raw ?? string.Empty).Trim();
        if (key.Equals(ProviderLocalAgent, StringComparison.OrdinalIgnoreCase) ||
            key.Equals("agent", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            return ProviderLocalAgent;
        }

        if (key.Equals(AiProviders.CustomId, StringComparison.OrdinalIgnoreCase)) return AiProviders.CustomId;

        var preset = AiProviders.Find(key);
        return preset?.Id ?? AiProviders.Match(baseUrl).Id;
    }

    /// <summary>写盘前的 provider 兜底：不认识的值按 baseUrl 反查，避免写出空 provider。</summary>
    private static string NormalizePresetId(string? provider, string baseUrl)
    {
        var key = (provider ?? string.Empty).Trim();
        if (key.Equals(AiProviders.CustomId, StringComparison.OrdinalIgnoreCase)) return AiProviders.CustomId;
        return AiProviders.Find(key)?.Id ?? AiProviders.Match(baseUrl).Id;
    }

    private static bool Bool(JsonObject root, string key, bool fallback) =>
        root[key] is JsonValue value && value.TryGetValue<bool>(out var parsed) ? parsed : fallback;

    private static string Str(JsonObject root, string key, string fallback) =>
        root[key] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null ? text : fallback;

    private static int Int(JsonObject root, string key, int fallback, int min, int max)
    {
        if (root[key] is not JsonValue value) return fallback;
        var parsed = value.TryGetValue<int>(out var i) ? i
            : value.TryGetValue<double>(out var d) ? (int)Math.Round(d)
            : fallback;
        return Math.Clamp(parsed, min, max);
    }

    private static double Num(JsonObject root, string key, double fallback, double min, double max)
    {
        if (root[key] is not JsonValue value) return fallback;
        var parsed = value.TryGetValue<double>(out var d) ? d
            : value.TryGetValue<int>(out var i) ? i
            : fallback;
        return Math.Clamp(parsed, min, max);
    }
}
