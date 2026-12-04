using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CmcAvalonia.Core.Ai;

/// <summary>一条对话消息。<c>Role</c> 只会是 system / user / assistant。</summary>
public sealed record AiMessage(string Role, string Content);

/// <summary>
/// 统一的 Chat Completions 返回。失败不抛异常，把可读原因放在 <see cref="Error"/> 里，
/// 让崩溃分析和整合包规划都能自己决定「提示用户」还是「降级到规则模式」。
/// </summary>
public sealed class AiChatResult
{
    public bool Ok { get; init; }

    public string Content { get; init; } = string.Empty;

    public string Error { get; init; } = string.Empty;

    public int StatusCode { get; init; }

    public int TokensIn { get; init; }

    public int TokensOut { get; init; }

    public static AiChatResult Success(string content, int tokensIn = 0, int tokensOut = 0) => new()
    {
        Ok = true,
        Content = content,
        TokensIn = tokensIn,
        TokensOut = tokensOut,
    };

    public static AiChatResult Failure(string error, int statusCode = 0) => new()
    {
        Ok = false,
        Error = error,
        StatusCode = statusCode,
    };
}

/// <summary>
/// 与「OpenAI 兼容」的 <c>/chat/completions</c> 对话客户端。
/// 崩溃分析（AiAnalyzer）和整合包规划（ModpackPlanner）共用这一份，避免两套 HTTP 代码走偏。
/// </summary>
public static class AiClient
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "cmc-avalonia/0.2 (Minecraft launcher)");
        return client;
    }

    /// <summary>基础地址缺协议时补 https、缺 /v1 时补上，与设置页「测试连接」保持同一套规则。</summary>
    public static string Endpoint(AiConfig config) => JoinUrl(AiProviders.NormalizeBaseUrl(config.BaseUrl), "chat/completions");

    /// <summary>
    /// 发一次对话。取消/超时/网络错误都变成 <see cref="AiChatResult.Failure"/>，不抛异常。
    /// </summary>
    public static async Task<AiChatResult> ChatAsync(
        AiConfig config,
        string apiKey,
        IReadOnlyList<AiMessage> messages,
        CancellationToken ct,
        int? maxTokens = null)
    {
        if (messages.Count == 0) return AiChatResult.Failure("没有要发送的消息。");
        if (string.IsNullOrWhiteSpace(config.Model)) return AiChatResult.Failure("AI 模型名为空，请先在设置里选择服务商与模型。");

        var array = new JsonArray();
        foreach (var message in messages)
        {
            array.Add(new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content,
            });
        }

        var payload = new JsonObject
        {
            ["model"] = config.Model.Trim(),
            ["messages"] = array,
            ["temperature"] = Math.Round(config.Temperature, 2),
            ["max_tokens"] = maxTokens ?? config.MaxTokens,
            ["stream"] = false,
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(config))
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey.Trim());
            }

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return AiChatResult.Failure(ExplainHttp((int)response.StatusCode, body), (int)response.StatusCode);
            }

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (System.Text.Json.JsonException)
            {
                return AiChatResult.Failure("服务返回的不是 JSON（可能地址少写了 /v1，或指向了网页）："
                    + Head(body, 200));
            }

            var choice = root?["choices"]?[0];
            var content = Text(choice?["message"]?["content"]);
            if (content.Length == 0) content = Text(choice?["delta"]?["content"]);
            if (content.Length == 0)
            {
                return AiChatResult.Failure("服务返回的 JSON 里没有 choices[0].message.content：" + Head(body, 200));
            }

            return AiChatResult.Success(
                content,
                Number(root?["usage"]?["prompt_tokens"]),
                Number(root?["usage"]?["completion_tokens"]));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AiChatResult.Failure("AI 请求超时（90 秒），可以换更快的模型或减小规模。");
        }
        catch (OperationCanceledException)
        {
            return AiChatResult.Failure("AI 请求已取消。");
        }
        catch (HttpRequestException ex)
        {
            return AiChatResult.Failure("网络错误：" + ex.Message);
        }
        catch (Exception ex)
        {
            return AiChatResult.Failure("AI 请求失败：" + ex.Message);
        }
    }

    /// <summary>HTTP 状态码 → 用户能看懂的一句话（不同服务商的文案差异太大，统一在这里解释）。</summary>
    public static string ExplainHttp(int status, string body)
    {
        var tail = string.IsNullOrWhiteSpace(body) ? string.Empty : "：" + Head(body, 200);
        return status switch
        {
            401 or 403 => $"鉴权失败（HTTP {status}），请检查 API Key{tail}",
            404 => $"接口地址不对（HTTP 404），检查服务商地址是否包含 /v1{tail}",
            429 => $"请求太频繁或额度用尽（HTTP 429）{tail}",
            >= 500 => $"服务端错误（HTTP {status}）{tail}",
            _ => $"服务返回 HTTP {status}{tail}",
        };
    }

    private static string JoinUrl(string baseUrl, string relative)
    {
        var root = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (root.Length == 0) return relative;
        return root + "/" + relative.TrimStart('/');
    }

    private static string Text(JsonNode? node)
    {
        if (node is null) return string.Empty;
        try
        {
            return node.GetValue<string>() ?? string.Empty;
        }
        catch (Exception)
        {
            return node.ToJsonString();
        }
    }

    private static int Number(JsonNode? node)
    {
        if (node is null) return 0;
        try
        {
            return node.GetValue<int>();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string Head(string text, int max)
    {
        var value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }
}
