using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CmcAvalonia.Core.Content;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>计划里的一个文件（一个 Mod / 资源包 / 依赖库）。锁死 versionId + sha1 才能重放与校验。</summary>
public sealed class PlanItem
{
    public string ProjectId { get; set; } = string.Empty;

    public string Slug { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string VersionId { get; set; } = string.Empty;

    public string VersionNumber { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string DownloadUrl { get; set; } = string.Empty;

    public string Kind { get; set; } = "mod";

    public string Group { get; set; } = "core";

    public long FileSize { get; set; }

    public string? Sha1 { get; set; }

    /// <summary>为什么选它：AI 写的短理由，或规则模式的「热门 X，下载量 Y 万」。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>ai / rule / dependency。</summary>
    public string Source { get; set; } = "ai";

    /// <summary>由哪几条需求线引入（依赖库记父 Mod 名）。</summary>
    public List<string> AddedBy { get; set; } = new();
}

public sealed class PlanEngineInfo
{
    /// <summary>ai / rule。</summary>
    public string Mode { get; set; } = "rule";

    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public int Calls { get; set; }

    public int TokensIn { get; set; }

    public int TokensOut { get; set; }

    public long ElapsedMs { get; set; }
}

public sealed class PlanRequestInfo
{
    public string Description { get; set; } = string.Empty;

    public string McVersion { get; set; } = string.Empty;

    public string Loader { get; set; } = string.Empty;

    public string LoaderVersion { get; set; } = string.Empty;

    public string Scale { get; set; } = "standard";

    public List<string> Excludes { get; set; } = new();

    public string InstanceName { get; set; } = string.Empty;
}

public sealed class PlanSkipped
{
    public string ProjectId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>来自哪条需求线（AI 的 line id 或规则线的 id）。</summary>
    public string Line { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;
}

public sealed class PlanGroups
{
    public List<PlanItem> Core { get; set; } = new();

    public List<PlanItem> Optimization { get; set; } = new();

    public List<PlanItem> Dependencies { get; set; } = new();

    public List<PlanItem> Optional { get; set; } = new();

    /// <summary>安装顺序：先把依赖库放前面，避免 M2 边下边装时缺库。</summary>
    public IEnumerable<PlanItem> All() => Core
        .Concat(Optimization)
        .Concat(Dependencies)
        .Concat(Optional);
}

/// <summary>
/// 一次规划的完整产物 = 计划文件（JSON）的数据模型。
/// JSON 是唯一事实来源：M2 安装、重放、UI 展示都读它，问题排查时也能直接看文件。
/// </summary>
public sealed class PlanDocument
{
    public int Schema { get; set; } = 1;

    public string CreatedAt { get; set; } = string.Empty;

    public PlanEngineInfo Engine { get; set; } = new();

    public PlanRequestInfo Request { get; set; } = new();

    public PlanGroups Groups { get; set; } = new();

    public List<PlanSkipped> Skipped { get; set; } = new();

    public List<string> Warnings { get; set; } = new();

    public int FileCount => Groups.All().Count();

    public long TotalBytes => Groups.All().Sum(item => item.FileSize);

    public JsonObject ToJson()
    {
        var groups = new JsonObject
        {
            ["core"] = ItemsToJson(Groups.Core),
            ["optimization"] = ItemsToJson(Groups.Optimization),
            ["dependencies"] = ItemsToJson(Groups.Dependencies),
            ["optional"] = ItemsToJson(Groups.Optional),
        };

        var skipped = new JsonArray();
        foreach (var item in Skipped)
        {
            skipped.Add(new JsonObject
            {
                ["projectId"] = item.ProjectId,
                ["title"] = item.Title,
                ["line"] = item.Line,
                ["reason"] = item.Reason,
            });
        }

        var warnings = new JsonArray();
        foreach (var warning in Warnings) warnings.Add(warning);

        return new JsonObject
        {
            ["schema"] = Schema,
            ["createdAt"] = CreatedAt,
            ["engine"] = new JsonObject
            {
                ["mode"] = Engine.Mode,
                ["provider"] = Engine.Provider,
                ["model"] = Engine.Model,
                ["calls"] = Engine.Calls,
                ["tokensIn"] = Engine.TokensIn,
                ["tokensOut"] = Engine.TokensOut,
                ["elapsedMs"] = Engine.ElapsedMs,
            },
            ["request"] = new JsonObject
            {
                ["description"] = Request.Description,
                ["mcVersion"] = Request.McVersion,
                ["loader"] = Request.Loader,
                ["loaderVersion"] = Request.LoaderVersion,
                ["scale"] = Request.Scale,
                ["excludes"] = ArrayOf(Request.Excludes),
                ["instanceName"] = Request.InstanceName,
            },
            ["groups"] = groups,
            ["skipped"] = skipped,
            ["warnings"] = warnings,
            ["totals"] = new JsonObject
            {
                ["files"] = FileCount,
                ["bytes"] = TotalBytes,
            },
        };
    }

    public static PlanDocument FromJson(JsonObject root)
    {
        var document = new PlanDocument
        {
            Schema = (int)JsonRead.Num(root, "schema"),
            CreatedAt = JsonRead.Str(root, "createdAt"),
            Engine = new PlanEngineInfo
            {
                Mode = JsonRead.Str(JsonRead.Obj(root, "engine"), "mode"),
                Provider = JsonRead.Str(JsonRead.Obj(root, "engine"), "provider"),
                Model = JsonRead.Str(JsonRead.Obj(root, "engine"), "model"),
                Calls = (int)JsonRead.Num(JsonRead.Obj(root, "engine"), "calls"),
                TokensIn = (int)JsonRead.Num(JsonRead.Obj(root, "engine"), "tokensIn"),
                TokensOut = (int)JsonRead.Num(JsonRead.Obj(root, "engine"), "tokensOut"),
                ElapsedMs = JsonRead.Num(JsonRead.Obj(root, "engine"), "elapsedMs"),
            },
            Request = new PlanRequestInfo
            {
                Description = JsonRead.Str(JsonRead.Obj(root, "request"), "description"),
                McVersion = JsonRead.Str(JsonRead.Obj(root, "request"), "mcVersion"),
                Loader = JsonRead.Str(JsonRead.Obj(root, "request"), "loader"),
                LoaderVersion = JsonRead.Str(JsonRead.Obj(root, "request"), "loaderVersion"),
                Scale = JsonRead.Str(JsonRead.Obj(root, "request"), "scale"),
                Excludes = JsonRead.StrList(JsonRead.Obj(root, "request"), "excludes").ToList(),
                InstanceName = JsonRead.Str(JsonRead.Obj(root, "request"), "instanceName"),
            },
        };

        var groups = JsonRead.Obj(root, "groups");
        document.Groups = new PlanGroups
        {
            Core = ItemsFromJson(groups?["core"] as JsonArray),
            Optimization = ItemsFromJson(groups?["optimization"] as JsonArray),
            Dependencies = ItemsFromJson(groups?["dependencies"] as JsonArray),
            Optional = ItemsFromJson(groups?["optional"] as JsonArray),
        };

        if (root["skipped"] is JsonArray skipped)
        {
            foreach (var node in skipped)
            {
                document.Skipped.Add(new PlanSkipped
                {
                    ProjectId = JsonRead.Str(node, "projectId"),
                    Title = JsonRead.Str(node, "title"),
                    Line = JsonRead.Str(node, "line"),
                    Reason = JsonRead.Str(node, "reason"),
                });
            }
        }

        document.Warnings.AddRange(JsonRead.StrList(root, "warnings"));
        return document;
    }

    /// <summary>写盘：CMC/ai/plans/yyyyMMdd-HHmmss.plan.json + 同名 .md。返回两个路径。</summary>
    public static (string JsonPath, string MdPath) Save(CmcPaths paths, PlanDocument document, string? directory = null)
    {
        var dir = directory ?? Path.Combine(paths.DataDir, "ai", "plans");
        Directory.CreateDirectory(dir);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var jsonPath = Path.Combine(dir, stamp + ".plan.json");
        var suffix = 2;
        while (File.Exists(jsonPath))
        {
            jsonPath = Path.Combine(dir, stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".plan.json");
            suffix++;
        }

        var mdPath = jsonPath[..^".plan.json".Length] + ".md";
        File.WriteAllText(jsonPath, document.ToJson().ToJsonString(JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(mdPath, document.ToMarkdown(), new UTF8Encoding(false));
        return (jsonPath, mdPath);
    }

    public static PlanDocument Load(string path)
    {
        var text = File.ReadAllText(path);
        var root = JsonNode.Parse(text) as JsonObject
                   ?? throw new InvalidDataException("计划文件不是 JSON 对象：" + path);
        return FromJson(root);
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // JsonNode.ToJsonString(options) 在「关闭反射」的环境里要求显式 resolver，
        // 不写会抛 “must specify a TypeInfoResolver setting”（实测 .NET 8 自包含/裁剪构建）。
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public string ToMarkdown()
    {
        var builder = new StringBuilder();
        builder.Append("# AI 整合包规划：").AppendLine(Title());
        builder.AppendLine();
        builder.AppendLine("## 概览");
        builder.AppendLine("| 项目 | 内容 |");
        builder.AppendLine("|:---:|:---:|");
        builder.Append("| 玩法 | ").Append(Cell(Request.Description)).AppendLine(" |");
        builder.Append("| MC 版本 | ").Append(Cell(Request.McVersion)).AppendLine(" |");
        builder.Append("| 加载器 | ").Append(Cell(Request.Loader + " " + Request.LoaderVersion)).AppendLine(" |");
        builder.Append("| 规模 | ").Append(Cell(Request.Scale)).AppendLine(" |");
        builder.Append("| 模式 | ").Append(Engine.Mode == "ai" ? "AI 规划" : "规则规划").AppendLine(" |");
        builder.Append("| 文件数 | ").Append(FileCount.ToString(CultureInfo.InvariantCulture)).AppendLine(" |");
        builder.Append("| 总体积 | ").AppendLine(Cell(FormatSize(TotalBytes)) + " |");
        builder.Append("| 生成时间 | ").AppendLine(Cell(CreatedAt) + " |");
        if (Request.Excludes.Count > 0)
        {
            builder.Append("| 排除 | ").Append(Cell(string.Join("、", Request.Excludes))).AppendLine(" |");
        }

        builder.AppendLine();
        AppendGroup(builder, "核心玩法", Groups.Core);
        AppendGroup(builder, "优化", Groups.Optimization);
        AppendGroup(builder, "依赖库", Groups.Dependencies);
        AppendGroup(builder, "可选", Groups.Optional);

        if (Skipped.Count > 0)
        {
            builder.AppendLine("## 跳过（" + Skipped.Count + "）");
            builder.AppendLine("| 项目 | 需求线 | 原因 |");
            builder.AppendLine("|:---:|:---:|:---|");
            foreach (var item in Skipped)
            {
                builder.Append("| ").Append(Cell(item.Title.Length > 0 ? item.Title : item.ProjectId))
                    .Append(" | ").Append(Cell(item.Line))
                    .Append(" | ").Append(Cell(item.Reason)).AppendLine(" |");
            }

            builder.AppendLine();
        }

        if (Warnings.Count > 0)
        {
            builder.AppendLine("## 警告");
            foreach (var warning in Warnings) builder.Append("- ").AppendLine(warning);
            builder.AppendLine();
        }

        if (Engine.Mode == "ai")
        {
            builder.AppendLine("## 模型用量");
            builder.AppendLine("| 项目 | 值 |");
            builder.AppendLine("|:---:|:---:|");
            builder.Append("| 服务商 / 模型 | ").Append(Cell(Engine.Provider + " / " + Engine.Model)).AppendLine(" |");
            builder.Append("| 调用次数 | ").Append(Engine.Calls.ToString(CultureInfo.InvariantCulture)).AppendLine(" |");
            builder.Append("| 输入 / 输出 token | ").Append(Engine.TokensIn.ToString(CultureInfo.InvariantCulture))
                .Append(" / ").Append(Engine.TokensOut.ToString(CultureInfo.InvariantCulture)).AppendLine(" |");
        }

        return builder.ToString();
    }

    private string Title()
    {
        var text = Request.Description.Trim();
        if (text.Length == 0) text = "未命名整合包";
        return text.Length <= 40 ? text : text[..40] + "…";
    }

    private static void AppendGroup(StringBuilder builder, string title, List<PlanItem> items)
    {
        if (items.Count == 0) return;
        builder.Append("## ").Append(title).Append('（').Append(items.Count).AppendLine("）");
        builder.AppendLine("| 模组 | 版本 | 文件 | 大小 | 理由 |");
        builder.AppendLine("|:---:|:---:|:---|:---:|:---|");
        foreach (var item in items)
        {
            builder.Append("| ").Append(Cell(item.Title.Length > 0 ? item.Title : item.ProjectId))
                .Append(" | ").Append(Cell(item.VersionNumber))
                .Append(" | ").Append(Cell(item.FileName))
                .Append(" | ").Append(Cell(FormatSize(item.FileSize)))
                .Append(" | ").Append(Cell(item.Reason)).AppendLine(" |");
        }

        builder.AppendLine();
    }

    private static string Cell(string? text) => (text ?? string.Empty).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "-";
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(value >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static JsonArray ItemsToJson(IEnumerable<PlanItem> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(new JsonObject
            {
                ["projectId"] = item.ProjectId,
                ["slug"] = item.Slug,
                ["title"] = item.Title,
                ["versionId"] = item.VersionId,
                ["versionNumber"] = item.VersionNumber,
                ["fileName"] = item.FileName,
                ["downloadUrl"] = item.DownloadUrl,
                ["kind"] = item.Kind,
                ["group"] = item.Group,
                ["fileSize"] = item.FileSize,
                ["sha1"] = item.Sha1,
                ["reason"] = item.Reason,
                ["source"] = item.Source,
                ["addedBy"] = ArrayOf(item.AddedBy),
            });
        }

        return array;
    }

    private static List<PlanItem> ItemsFromJson(JsonArray? array)
    {
        var list = new List<PlanItem>();
        if (array is null) return list;

        foreach (var node in array)
        {
            list.Add(new PlanItem
            {
                ProjectId = JsonRead.Str(node, "projectId"),
                Slug = JsonRead.Str(node, "slug"),
                Title = JsonRead.Str(node, "title"),
                VersionId = JsonRead.Str(node, "versionId"),
                VersionNumber = JsonRead.Str(node, "versionNumber"),
                FileName = JsonRead.Str(node, "fileName"),
                DownloadUrl = JsonRead.Str(node, "downloadUrl"),
                Kind = JsonRead.Str(node, "kind"),
                Group = JsonRead.Str(node, "group"),
                FileSize = JsonRead.Num(node, "fileSize"),
                Sha1 = JsonRead.Str(node, "sha1") is { Length: > 0 } sha1 ? sha1 : null,
                Reason = JsonRead.Str(node, "reason"),
                Source = JsonRead.Str(node, "source"),
                AddedBy = JsonRead.StrList(node, "addedBy").ToList(),
            });
        }

        return list;
    }

    private static JsonArray ArrayOf(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }
}
