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
    public const string ProviderOpenAi = "openai-compatible";
    public const string ProviderLocalAgent = "local-agent";

    /// <summary>总开关，默认关闭：关闭时不收集、不发送、也拒绝把密钥写进磁盘。</summary>
    public bool Enabled { get; set; }

    /// <summary>崩溃后自动分析（还要 Enabled 为 true 才生效）。</summary>
    public bool AutoAnalyze { get; set; }

    /// <summary>openai-compatible 或 local-agent。</summary>
    public string Provider { get; set; } = ProviderOpenAi;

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
            config.Provider = NormalizeProvider(Str(root, "provider", ProviderOpenAi));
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
        }
        catch
        {
            // 配置坏了就用默认值，不影响启动器
        }

        return config;
    }

    public void Save(CmcPaths paths)
    {
        var root = new JsonObject
        {
            ["enabled"] = Enabled,
            ["autoAnalyze"] = AutoAnalyze,
            ["provider"] = IsLocalAgent ? ProviderLocalAgent : ProviderOpenAi,
            ["baseUrl"] = BaseUrl ?? string.Empty,
            ["model"] = Model ?? string.Empty,
            ["temperature"] = Math.Round(Temperature, 2),
            ["maxTokens"] = MaxTokens,
            ["cooldownSeconds"] = CooldownSeconds,
            ["localAgentCommand"] = LocalAgentCommand ?? string.Empty,
            ["logLines"] = LogLines,
        };
        WriteJson(AiPaths.ConfigFile(paths), root);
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

    private static string NormalizeProvider(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "local-agent" or "agent" or "local" => ProviderLocalAgent,
        "anthropic" => ProviderOpenAi, // 新版只保留 OpenAI 兼容 + 本地 agent
        _ => ProviderOpenAi,
    };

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
