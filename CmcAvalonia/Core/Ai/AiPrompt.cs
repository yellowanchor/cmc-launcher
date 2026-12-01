using System;
using System.Text;

namespace CmcAvalonia.Core.Ai;

/// <summary>
/// 固定提示词的 C# 移植（对应旧版 src/shared/ai.ts 的 buildSystemPrompt / buildFixedPrompt）。
/// 六节顺序与标题是硬要求，报告校验也依赖同一份常量。
/// </summary>
public static class AiPrompt
{
    /// <summary>报告必须包含的六个小节标题。</summary>
    public static readonly string[] Sections = { "结论", "直接原因", "证据", "修复步骤", "还需要的信息", "本次上下文清单" };

    public const string SystemPrompt =
        "你是一名 Minecraft Java 版崩溃排查专家，熟悉 Forge / NeoForge / Fabric / Quilt 的启动流程、" +
        "常见的 Mod 冲突与 Java 运行时问题。\n" +
        "你只能依据用户提供的上下文判断，不要编造上下文里不存在的日志行、Mod 或配置。\n" +
        "输出必须是中文 Markdown，并且严格按下面六个小节书写，标题文字不许改动、不许合并、不许省略：\n" +
        "## 一、结论\n## 二、直接原因\n## 三、证据\n## 四、修复步骤\n## 五、还需要的信息\n## 六、本次上下文清单\n" +
        "如果证据不足，在「二、直接原因」里写「无法确定唯一原因」，并在「五、还需要的信息」里列出需要用户补充的内容。";

    /// <summary>拼出完整提示词。本地 agent 模式直接把这段当命令行输入的正文。</summary>
    public static string Build(AiContext ctx)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是 Minecraft Java 版崩溃排查专家。下面是一个 Minecraft 启动器导出的崩溃上下文（JSON），请分析并按要求输出报告。");
        sb.AppendLine();
        sb.AppendLine("请严格按以下六个小节输出（标题文字必须完全一致，顺序不变）：");
        sb.AppendLine("## 一、结论");
        sb.AppendLine("用 2–4 句话说明这次崩溃最可能是什么问题、严重程度、能不能自己修好。");
        sb.AppendLine("## 二、直接原因");
        sb.AppendLine("指出导致崩溃的那个具体原因（哪个 Mod / 哪个 Java 参数 / 哪个文件 / 哪个退出信号）。无法确定就写「无法确定唯一原因」，并说明最可能的两个候选。");
        sb.AppendLine("## 三、证据");
        sb.AppendLine("逐条引用上下文里的原始日志行（保留行内关键字段，例如 Mod 名、类名、异常名、退出码），说明每条证据支持什么结论。");
        sb.AppendLine("## 四、修复步骤");
        sb.AppendLine("按优先级给可执行步骤：第一类「先做这些就能好」；第二类「需要改配置 / 换 Java / 调内存」；第三类「需要逐个禁用 Mod 二分定位」。每步都要写清楚点哪里、改什么值。");
        sb.AppendLine("## 五、还需要的信息");
        sb.AppendLine("列出为了进一步确认还需要用户补充什么（例如完整的 latest.log、crash-report 文件名、复现步骤）。没有就写「暂无」。");
        sb.AppendLine("## 六、本次上下文清单");
        sb.AppendLine("列出你实际用到的上下文内容（日志行数、Mod 数量、Java 版本、内存、退出码等），让用户知道你的判断基于什么。");
        sb.AppendLine();
        sb.AppendLine("补充要求：");
        sb.AppendLine("1. 证据必须来自下面的上下文，不要凭空编造日志行或 Mod 名称；");
        sb.AppendLine("2. 修复步骤要能直接照做，不要只说「检查一下 Mod」；");
        sb.AppendLine("3. 如果怀疑 Mod 冲突，给出具体的二分定位做法（先禁用哪一半）；");
        sb.AppendLine("4. 如果上下文不足以判断，明确写「无法确定」，不要硬猜。");
        sb.AppendLine();
        sb.AppendLine("崩溃概要：");
        sb.AppendLine($"- 实例：{ctx.Instance.Name}（{ctx.Instance.Id}）");
        sb.AppendLine($"- Minecraft：{ctx.Instance.McVersion} · 加载器：{ctx.DescribeLoader()}");
        sb.AppendLine($"- Java：{ctx.JavaVersion}");
        sb.AppendLine($"- 内存：{ctx.Options.MemoryMb} MB（{ctx.Options.MemorySource}）");
        sb.AppendLine($"- 崩溃类型：{ctx.Crash.KindLabel}");
        sb.AppendLine($"- 退出码：{ctx.Crash.ExitCode}，运行 {ctx.Crash.Seconds:0.0} 秒");
        if (!string.IsNullOrWhiteSpace(ctx.Crash.Hint)) sb.AppendLine($"- 启动器诊断提示：{ctx.Crash.Hint}");
        sb.AppendLine($"- Mod 数量：{ctx.Mods.Count}");
        sb.AppendLine();
        sb.AppendLine("崩溃上下文（JSON）：");
        sb.AppendLine("```json");
        sb.AppendLine(ctx.ToJson().ToJsonString());
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("（同一份上下文也以 context.json / context.md 的形式保存在启动器的 ai/reports/ 目录里，供你在本地核对。）");
        return sb.ToString();
    }
}
