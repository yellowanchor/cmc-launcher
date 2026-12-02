using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Ai;

/// <summary>ai/reports 下一条报告的元信息（meta.json）。</summary>
public sealed record AiReportInfo(
    string Id,
    string Dir,
    DateTime CreatedAt,
    string VersionName,
    string Provider,
    bool Ok,
    bool Complete,
    long Bytes)
{
    public string ProviderLabel => AiReportValidator.ProviderLabel(Provider);
    public string CompleteLabel => Complete ? "六节齐全" : "缺节";
}

/// <summary>报告目录的读写：context.json / context.md / report.md / meta.json + latest.* 覆盖。</summary>
public static class AiReports
{
    public static string NewId(InstanceInfo instance) =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{Sanitize(instance.Id)}";

    public static string Sanitize(string text)
    {
        var cleaned = Regex.Replace(text ?? string.Empty, @"[\\/:*?""<>|\s]+", "_").Trim('_');
        if (cleaned.Length == 0) cleaned = "instance";
        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }

    /// <summary>写 context.json + context.md，并覆盖 latest.context.json。</summary>
    public static string SaveContext(CmcPaths paths, AiContext context, string id)
    {
        var dir = AiPaths.ReportDir(paths, id);
        Directory.CreateDirectory(dir);
        var json = context.ToJson().ToJsonString(AiConfig.JsonOptions);
        File.WriteAllText(Path.Combine(dir, "context.json"), json, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "context.md"), context.ToMarkdown(), new UTF8Encoding(false));
        File.WriteAllText(AiPaths.LatestContext(paths), json, new UTF8Encoding(false));
        return dir;
    }

    /// <summary>拼「报告头 + AI 原文」的 Markdown（对齐旧版 composeReportMarkdown）。</summary>
    public static string Compose(AiContext context, string aiText, string provider, bool complete, string reportDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# CMC 崩溃分析报告 · {context.Instance.Name}");
        sb.AppendLine();
        sb.AppendLine("| 项目 | 内容 |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine($"| 实例 | {context.Instance.Name}（{context.Instance.Id}） |");
        sb.AppendLine($"| Minecraft | {(string.IsNullOrWhiteSpace(context.Instance.McVersion) ? context.Instance.Id : context.Instance.McVersion)} |");
        sb.AppendLine($"| 加载器 | {context.DescribeLoader()} |");
        sb.AppendLine($"| Java | {EscapeCell(context.JavaVersion)} |");
        sb.AppendLine($"| 内存 | {context.Options.MemoryMb} MB（{context.Options.MemorySource}） |");
        sb.AppendLine($"| 退出码 / 运行时长 | {context.Crash.ExitCode} / {context.Crash.Seconds:0.0} 秒 |");
        sb.AppendLine($"| 崩溃类型 | {context.Crash.KindLabel} |");
        sb.AppendLine($"| 分析来源 | {AiReportValidator.ProviderLabel(provider)} |");
        sb.AppendLine($"| 生成时间 | {DateTime.Now:yyyy-MM-dd HH:mm:ss} |");
        sb.AppendLine($"| 六节完整 | {(complete ? "是" : "否")} |");
        sb.AppendLine();
        sb.AppendLine("## AI 分析");
        sb.AppendLine();
        if (!complete)
        {
            sb.AppendLine("> 模型输出没有完全按六个小节返回，下面的内容可能缺节，请人工核对。");
            sb.AppendLine();
        }

        sb.AppendLine(aiText.Trim());
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("## 本次上下文");
        sb.AppendLine();
        sb.AppendLine($"- context.json：{Path.Combine(reportDir, "context.json")}");
        sb.AppendLine($"- context.md：{Path.Combine(reportDir, "context.md")}");
        sb.AppendLine($"- report.md：{Path.Combine(reportDir, "report.md")}");
        sb.AppendLine($"- ai/reports/{context.Instance.Id} 目录下的 context.json / context.md / report.md / meta.json");
        return sb.ToString();
    }

    private static string EscapeCell(string text) => (text ?? string.Empty).Replace("|", "\\|");

    /// <summary>写 report.md + meta.json，并覆盖 ai/latest.md。</summary>
    public static void SaveReport(
        CmcPaths paths,
        string id,
        AiContext context,
        string aiText,
        string provider,
        bool complete,
        long elapsedMs,
        string? error)
    {
        var dir = AiPaths.ReportDir(paths, id);
        Directory.CreateDirectory(dir);

        var markdown = Compose(context, aiText, provider, complete, dir);
        var reportFile = Path.Combine(dir, "report.md");
        File.WriteAllText(reportFile, markdown, new UTF8Encoding(false));
        File.WriteAllText(AiPaths.LatestReport(paths), markdown, new UTF8Encoding(false));

        var meta = new JsonObject
        {
            ["id"] = id,
            ["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["versionId"] = context.Instance.Id,
            ["versionName"] = context.Instance.Name,
            ["provider"] = provider,
            ["ok"] = error is null,
            ["bytes"] = Encoding.UTF8.GetByteCount(markdown),
            ["complete"] = complete,
            ["elapsedMs"] = elapsedMs,
            ["error"] = error,
        };
        AiConfig.WriteJson(Path.Combine(dir, "meta.json"), meta);
    }

    public static IReadOnlyList<AiReportInfo> List(CmcPaths paths)
    {
        var root = AiPaths.ReportsDir(paths);
        var list = new List<AiReportInfo>();
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                var id = Path.GetFileName(dir);
                var createdAt = Directory.GetCreationTime(dir);
                var versionName = id;
                var provider = AiConfig.ProviderOpenAi;
                var ok = true;
                var complete = false;
                long bytes = 0;

                var metaFile = Path.Combine(dir, "meta.json");
                if (File.Exists(metaFile) && JsonNode.Parse(File.ReadAllText(metaFile)) is JsonObject meta)
                {
                    if (meta["createdAt"] is JsonValue created && created.TryGetValue<string>(out var createdText) &&
                        DateTime.TryParse(createdText, out var parsed)) createdAt = parsed;
                    if (meta["versionName"] is JsonValue name && name.TryGetValue<string>(out var nameText)) versionName = nameText ?? versionName;
                    if (meta["provider"] is JsonValue prov && prov.TryGetValue<string>(out var provText)) provider = provText ?? provider;
                    if (meta["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var okBool)) ok = okBool;
                    if (meta["complete"] is JsonValue completeValue && completeValue.TryGetValue<bool>(out var completeBool)) complete = completeBool;
                    if (meta["bytes"] is JsonValue bytesValue && bytesValue.TryGetValue<long>(out var bytesLong)) bytes = bytesLong;
                }
                else
                {
                    var contextFile = Path.Combine(dir, "context.json");
                    if (File.Exists(contextFile) && JsonNode.Parse(File.ReadAllText(contextFile)) is JsonObject ctx)
                    {
                        if (ctx["version"] is JsonObject version && version["name"] is JsonValue name &&
                            name.TryGetValue<string>(out var nameText)) versionName = nameText ?? versionName;
                    }
                }

                list.Add(new AiReportInfo(id, dir, createdAt, versionName, provider, ok, complete, bytes));
            }
            catch
            {
                // 单个目录坏了跳过
            }
        }

        return list.OrderByDescending(x => x.CreatedAt).ToList();
    }

    public static string ReadReport(AiReportInfo info)
    {
        var file = Path.Combine(info.Dir, "report.md");
        return File.Exists(file) ? File.ReadAllText(file) : string.Empty;
    }

    public static void Delete(AiReportInfo info)
    {
        if (Directory.Exists(info.Dir)) Directory.Delete(info.Dir, true);
    }
}

/// <summary>六节校验与来源显示。</summary>
public static class AiReportValidator
{
    public static bool HasAllSections(string markdown, out IReadOnlyList<string> missing)
    {
        var found = new List<string>();
        foreach (var section in AiPrompt.Sections)
        {
            var pattern = @"^#{1,4}\s*(?:[一二三四五六]\s*[、.．]\s*)?" + Regex.Escape(section);
            if (!Regex.IsMatch(markdown ?? string.Empty, pattern, RegexOptions.Multiline))
            {
                found.Add(section);
            }
        }

        missing = found;
        return found.Count == 0;
    }

    public static string ProviderLabel(string provider) =>
        string.Equals(provider, AiConfig.ProviderLocalAgent, StringComparison.OrdinalIgnoreCase)
            ? "本地 agent"
            : "AI";
}
