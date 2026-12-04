using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 两段式提示词：先拆玩法需求线，再分批从候选池里选 Mod。
/// 之所以让模型「只输出 JSON」，是因为本地没有 function calling 的兼容要求——
/// 弱模型、Ollama 也能用；解析失败由 JsonExtract 兜住，不会把解释文字当结果。
/// </summary>
public static class PlanPrompt
{
    /// <summary>Modrinth 的 Mod 类目白名单：模型偶尔会编出不存在的类目，编了就搜不到东西。</summary>
    public static readonly IReadOnlyList<string> Categories = new[]
    {
        "adventure", "decoration", "economy", "equipment", "food", "game-mechanics",
        "library", "magic", "management", "minigame", "mobs", "optimization",
        "storage", "technology", "transportation", "utility", "worldgen",
    };

    public const string OutlineSystem = """
你是 Minecraft 整合包策划。把用户的玩法描述拆成 8-12 条「需求线」，每条线对应一个检索方向。
只能输出 JSON，不要解释、不要 Markdown 代码围栏。格式：
{"name":"整合包名，最多 20 个字","lines":[{"id":"唯一英文小写 id","label":"中文名","group":"core","queries":["英文检索词"],"categories":["technology"],"count":4}]}
规则：
1. 每条线 2-3 个英文检索词，全部小写，不含版本号，不含 minecraft / mod 字样，用具体玩法的英文名（如 tech、magic、guns、quests）。
2. categories 只能从给定类目里选，最多 2 个。
3. group：core=玩法主体，optimization=性能或光影，optional=锦上添花。
4. count 是该线希望安装的 Mod 数量，范围 2-6；所有 count 之和不能超过用户给的上限。
5. 用户明确说不要的玩法，不要拆成需求线。
6. id 只能用小写字母、数字和连字符，不能重复。
""";

    public const string SelectSystem = """
你是 Minecraft 整合包策划。已经为用户检索出候选 Mod，请在候选里挑选。
只能输出 JSON，不要解释：{"picks":[{"line":"需求线 id","projectId":"候选里的 id","reason":"不超过 40 个字的中文理由"}]}
规则：
1. projectId 必须是候选列表里出现过的 id，不要编造，不要给 URL。
2. 同一个 projectId 只能出现一次。
3. 每条线挑到它需要的数量；候选不够就少挑，不要凑数。
4. reason 说明它怎么满足这条线（玩法机制、兼容性、口碑），不要只写「热门」。
5. 同一条线里避免选功能重复的 Mod（例如两个小地图、两个配方查看器）。
""";

    /// <summary>单次拆解的输入。规模决定「直接选 Mod」的数量上限，依赖库另算名额。</summary>
    public static string OutlineUser(NormalizedRequest request)
    {
        var builder = new StringBuilder();
        builder.AppendLine("玩法描述：" + (request.Description.Length > 0 ? request.Description : "一个均衡的原版增强整合包"));
        builder.AppendLine("Minecraft 版本：" + request.McVersion);
        builder.AppendLine("加载器：" + request.LoaderLabel + " " + request.LoaderVersion);
        builder.AppendLine("规模：" + PackBudgets.Label(request.Scale));
        builder.AppendLine("直接选 Mod 的数量上限：" + DirectModTarget(request.Scale) + " 个（依赖库另外计入文件数预算）");
        if (request.Excludes.Count > 0)
        {
            builder.AppendLine("不要的玩法或 Mod：" + string.Join("、", request.Excludes));
        }

        builder.AppendLine("可用类目：" + string.Join(", ", Categories));
        builder.AppendLine("请输出 JSON。");
        return builder.ToString();
    }

    /// <summary>分批选择的输入：一批最多 3 条线，避免一次塞进整包候选把上下文撑爆。</summary>
    public static string SelectUser(NormalizedRequest request, string candidateBlock)
    {
        var builder = new StringBuilder();
        builder.AppendLine("玩法描述：" + (request.Description.Length > 0 ? request.Description : "均衡增强"));
        builder.AppendLine("Minecraft 版本：" + request.McVersion + "，加载器 " + request.LoaderLabel);
        if (request.Excludes.Count > 0)
        {
            builder.AppendLine("不要的玩法或 Mod：" + string.Join("、", request.Excludes));
        }

        builder.AppendLine();
        builder.AppendLine("候选（每行：projectId | slug | 标题 | 下载量 | 简介）：");
        builder.AppendLine(candidateBlock);
        builder.AppendLine("请输出 JSON。");
        return builder.ToString();
    }

    /// <summary>直接选 Mod 的目标数量：按「文件数预算 - 依赖库预算」估算，留一点余量给裁剪。</summary>
    public static int DirectModTarget(PackScale scale) => scale switch
    {
        PackScale.Light => 16,
        PackScale.Standard => 28,
        _ => 40,
    };

    /// <summary>候选行里把简介压到一行，避免换行把模型输出格式带偏。</summary>
    public static string OneLine(string? text, int max)
    {
        var value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        while (value.Contains("  ")) value = value.Replace("  ", " ");
        return value.Length <= max ? value : value[..max] + "…";
    }
}
