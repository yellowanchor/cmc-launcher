using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>模型输出不是合法 JSON 时抛这个，消息里带原文片段，便于在 CLI 里定位。</summary>
public sealed class PlanJsonException : Exception
{
    public PlanJsonException(string message, string snippet) : base(message)
    {
        Snippet = snippet;
    }

    /// <summary>出错位置附近的原文（已压成一行）。</summary>
    public string Snippet { get; }
}

/// <summary>
/// 从模型回复里抠 JSON：模型经常包 ```json 围栏、或前后加解释文字、或字符串里带大括号，
/// 所以不能直接 JsonNode.Parse 全文，要按括号配对找第一个完整的对象。
/// </summary>
public static class JsonExtract
{
    public static JsonObject ParseObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new PlanJsonException("模型没有返回内容。", string.Empty);

        var text = raw.Trim();
        var start = text.IndexOf('{');
        if (start < 0) throw new PlanJsonException("模型输出里找不到 JSON 对象。", Head(text));

        var end = FindObjectEnd(text, start);
        if (end < 0) throw new PlanJsonException("模型输出的 JSON 括号没有闭合。", Head(text));

        var slice = text[start..(end + 1)];
        try
        {
            return JsonNode.Parse(slice) as JsonObject
                   ?? throw new PlanJsonException("模型返回的 JSON 不是对象。", Head(slice));
        }
        catch (JsonException ex)
        {
            throw new PlanJsonException("JSON 解析失败：" + ex.Message, Head(slice));
        }
    }

    public static string Head(string? text, int max = 240)
    {
        var value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    /// <summary>从 start（必须是 '{'）开始按字符串状态扫描，返回配对 '}' 的下标；失败返回 -1。</summary>
    public static int FindObjectEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0) return i;
                    break;
            }
        }

        return -1;
    }
}
