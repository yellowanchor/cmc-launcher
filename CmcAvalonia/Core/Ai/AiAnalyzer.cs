using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Ai;

/// <summary>一次分析的结果（界面只读这个）。</summary>
public sealed class AiAnalysisResult
{
    public required bool Ok { get; init; }
    public required string Provider { get; init; }
    public required string Message { get; init; }
    public bool Disabled { get; init; }
    public bool DryRun { get; init; }
    public bool NeedKey { get; init; }
    public string? ReportId { get; init; }
    public string? ReportMarkdown { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> MissingSections { get; init; } = Array.Empty<string>();

    public static AiAnalysisResult Fail(string message, string provider = AiConfig.ProviderOpenAi, bool disabled = false, bool needKey = false, string? error = null, bool dryRun = false) =>
        new()
        {
            Ok = false,
            Provider = provider,
            Message = message,
            Disabled = disabled,
            NeedKey = needKey,
            Error = error,
            DryRun = dryRun,
        };
}

/// <summary>崩溃上下文 + 本次报告目录（点「分析这次崩溃」时复用同一份上下文）。</summary>
public sealed class CrashAnalysis
{
    public required CrashDetection Crash { get; init; }
    public required AiContext Context { get; init; }
    public required string Id { get; init; }
    public required string ContextDir { get; init; }
    public AiAnalysisResult? Result { get; set; }
}

/// <summary>
/// AI 崩溃分析服务：OpenAI 兼容接口 + 本地 agent 两种来源，报告落 CMC/ai/reports。
/// 只做「分析」，不做崩溃判定（判定在 MinecraftLauncher 里）。
/// </summary>
public sealed class AiAnalyzer
{
    private const int MaxResponseChars = 400_000;
    private const int LocalAgentTimeoutMs = 180_000;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    private readonly CmcPaths _paths;
    private readonly Action<string> _log;
    private DateTime _lastAutoAt = DateTime.MinValue;

    public AiAnalyzer(CmcPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    public AiConfig LoadConfig() => AiConfig.Load(_paths);

    /// <summary>准备上下文（写 context.json / context.md），并生成本次报告 id。</summary>
    public CrashAnalysis Prepare(CrashDetection crash, int logLines = 400, string? id = null)
    {
        var context = AiContextCollector.Collect(_paths, crash, Math.Clamp(logLines, 50, 2000));
        var reportId = id ?? AiReports.NewId(crash.Instance);
        var dir = AiReports.SaveContext(_paths, context, reportId);
        _log($"AI 上下文已保存：{dir}");
        return new CrashAnalysis { Crash = crash, Context = context, Id = reportId, ContextDir = dir };
    }

    /// <summary>自动分析冷却：返回剩余秒数（0 = 可以跑）。</summary>
    public int CooldownRemaining(AiConfig config)
    {
        if (_lastAutoAt == DateTime.MinValue) return 0;
        var elapsed = (DateTime.Now - _lastAutoAt).TotalSeconds;
        var remain = config.CooldownSeconds - elapsed;
        return remain <= 0 ? 0 : (int)Math.Ceiling(remain);
    }

    /// <summary>手动/自动共用的分析入口。关闭状态下手动调用会返回 Disabled 提示。</summary>
    public async Task<AiAnalysisResult> AnalyzeAsync(CrashAnalysis analysis, AiConfig config, bool automatic, CancellationToken ct = default)
    {
        if (!config.Enabled)
        {
            var result = AiAnalysisResult.Fail("AI 分析已关闭：请先在「设置 → AI 崩溃分析」里打开开关。", config.Provider, disabled: true);
            analysis.Result = result;
            return result;
        }

        if (automatic)
        {
            var remaining = CooldownRemaining(config);
            if (remaining > 0)
            {
                var result = AiAnalysisResult.Fail($"自动分析仍在冷却中，请 {remaining} 秒后再试。", config.Provider);
                analysis.Result = result;
                return result;
            }

            _lastAutoAt = DateTime.Now;
        }

        var started = Stopwatch.StartNew();
        try
        {
            string text;
            string provider;
            if (config.IsLocalAgent)
            {
                provider = AiConfig.ProviderLocalAgent;
                if (string.IsNullOrWhiteSpace(config.LocalAgentCommand))
                {
                    var result = AiAnalysisResult.Fail(
                        "本地 agent 模式还没配置命令：请到「设置 → AI 崩溃分析」填写命令模板（支持 {promptFile} / {context} / {report} 占位符）。",
                        provider);
                    analysis.Result = result;
                    return result;
                }

                text = await RunLocalAgentAsync(config, analysis, ct).ConfigureAwait(false);
            }
            else
            {
                provider = AiConfig.ProviderOpenAi;
                var key = AiKeys.ReadApiKey(_paths);
                if (string.IsNullOrWhiteSpace(key))
                {
                    var result = AiAnalysisResult.Fail(
                        "还没有保存 API 密钥：请到「设置 → AI 崩溃分析」保存密钥后再试。",
                        provider, needKey: true);
                    analysis.Result = result;
                    return result;
                }

                text = await CallChatAsync(config, key, analysis.Context, ct).ConfigureAwait(false);
            }

            text = CleanOutput(text);
            if (string.IsNullOrWhiteSpace(text))
            {
                var empty = AiAnalysisResult.Fail("模型返回了空内容，请检查服务地址 / 模型名。", provider);
                analysis.Result = empty;
                return empty;
            }

            var complete = AiReportValidator.HasAllSections(text, out var missing);
            AiReports.SaveReport(_paths, analysis.Id, analysis.Context, text, provider, complete, started.ElapsedMilliseconds, null);
            _log($"AI 报告已生成（{AiReportValidator.ProviderLabel(provider)}，{(complete ? "六节齐全" : "缺节：" + string.Join("、", missing))}）：{Path.Combine(analysis.ContextDir, "report.md")}");

            var ok = new AiAnalysisResult
            {
                Ok = true,
                Provider = provider,
                Message = complete
                    ? $"分析完成，报告已保存（{AiReportValidator.ProviderLabel(provider)}）。"
                    : $"分析完成，但模型输出缺少小节：{string.Join("、", missing)}。",
                ReportId = analysis.Id,
                ReportMarkdown = AiReports.ReadReport(new AiReportInfo(analysis.Id, analysis.ContextDir, DateTime.Now, analysis.Context.Instance.Name, provider, true, complete, 0)),
                MissingSections = missing,
            };
            analysis.Result = ok;
            return ok;
        }
        catch (OperationCanceledException)
        {
            var result = AiAnalysisResult.Fail("分析已取消。", config.Provider);
            analysis.Result = result;
            return result;
        }
        catch (Exception error)
        {
            _log("AI 分析失败：" + error.Message);
            var result = AiAnalysisResult.Fail("分析失败：" + error.Message, config.Provider, error: error.Message);
            analysis.Result = result;
            return result;
        }
    }

    /// <summary>测试连接：先 GET /models，失败再发一条极短消息。</summary>
    public async Task<(bool Ok, string Message)> TestConnectionAsync(AiConfig config, CancellationToken ct = default)
    {
        if (!config.Enabled)
        {
            return (false, "AI 分析已关闭：请先打开开关再测试连接。");
        }

        try
        {
            if (config.IsLocalAgent)
            {
                if (string.IsNullOrWhiteSpace(config.LocalAgentCommand))
                {
                    return (false, "本地 agent 模式还没配置命令，请填写命令模板。");
                }

                var probe = new CrashAnalysis
                {
                    Crash = new CrashDetection
                    {
                        Instance = new InstanceInfo { Id = "probe", Dir = _paths.DataDir, Name = "连接测试" },
                        ExitCode = 1,
                        Seconds = 1,
                        SawStopping = false,
                        Verdict = "probe",
                    },
                    Context = AiContextCollector.Collect(_paths, new CrashDetection
                    {
                        Instance = new InstanceInfo { Id = "probe", Dir = _paths.DataDir, Name = "连接测试" },
                        ExitCode = 1,
                        Seconds = 1,
                        SawStopping = false,
                        Verdict = "probe",
                    }, 50),
                    Id = "probe",
                    ContextDir = AiPaths.Dir(_paths),
                };
                var text = await RunLocalAgentAsync(config, probe, ct, timeoutMs: 20_000).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(text)
                    ? (false, "命令执行成功但没有任何输出。")
                    : (true, "本地 agent 可执行，返回 " + text.Length + " 字符。");
            }

            var key = AiKeys.ReadApiKey(_paths);
            if (string.IsNullOrWhiteSpace(key))
            {
                return (false, "还没有保存 API 密钥。");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, JoinUrl(config.BaseUrl, "models"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var count = 0;
                try
                {
                    if (JsonNode.Parse(body)?["data"] is JsonArray array) count = array.Count;
                }
                catch { }

                return (true, count > 0
                    ? $"连接成功：/models 返回 {count} 个模型。"
                    : "连接成功：/models 已响应。");
            }

            // /models 不通（有些兼容服务没实现）→ 发一条最短的消息试试
            var text2 = await CallChatAsync(config, key, AiContextCollector.Collect(_paths, new CrashDetection
            {
                Instance = new InstanceInfo { Id = "probe", Dir = _paths.DataDir, Name = "连接测试" },
                ExitCode = 1,
                Seconds = 1,
                SawStopping = false,
                Verdict = "probe",
            }, 50), ct, probe: true).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text2)
                ? (false, "服务返回空内容。")
                : (true, "连接成功：已收到模型的简短回复。");
        }
        catch (Exception error)
        {
            return (false, "连接失败：" + error.Message);
        }
    }

    // ===================== OpenAI 兼容调用 =====================

    private static async Task<string> CallChatAsync(AiConfig config, string key, AiContext context, CancellationToken ct, bool probe = false)
    {
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = AiPrompt.SystemPrompt },
            new JsonObject { ["role"] = "user", ["content"] = probe ? "这是一次连接测试，请只回复「连接成功」四个字。" : AiPrompt.Build(context) },
        };
        var payload = new JsonObject
        {
            ["model"] = config.Model,
            ["messages"] = messages,
            ["temperature"] = Math.Round(config.Temperature, 2),
            ["max_tokens"] = probe ? 16 : config.MaxTokens,
            ["stream"] = false,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, JoinUrl(config.BaseUrl, "chat/completions"))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ExplainHttp((int)response.StatusCode, body));
        }

        try
        {
            var root = JsonNode.Parse(body);
            var text = root?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(text)) return text!;
            var delta = root?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(delta)) return delta!;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("服务返回的不是 JSON（可能地址少写了 /v1，或指向了网页）：" + Truncate(body, 160));
        }

        throw new InvalidOperationException("服务返回的 JSON 里没有 choices[0].message.content：" + Truncate(body, 160));
    }

    // ===================== 本地 agent =====================

    private async Task<string> RunLocalAgentAsync(AiConfig config, CrashAnalysis analysis, CancellationToken ct, int timeoutMs = LocalAgentTimeoutMs)
    {
        var prompt = AiPrompt.Build(analysis.Context);
        var tmp = Path.Combine(AiPaths.Dir(_paths), "tmp");
        Directory.CreateDirectory(tmp);
        var promptFile = Path.Combine(tmp, $"prompt-{analysis.Id}.txt");
        File.WriteAllText(promptFile, prompt, new UTF8Encoding(false));

        var command = config.LocalAgentCommand;
        var usedPlaceholder = false;
        foreach (var token in new[] { "{promptFile}", "{prompt}", "{context}", "{report}" })
        {
            if (command.Contains(token, StringComparison.OrdinalIgnoreCase)) usedPlaceholder = true;
        }

        command = command
            .Replace("{promptFile}", promptFile, StringComparison.OrdinalIgnoreCase)
            .Replace("{context}", Path.Combine(analysis.ContextDir, "context.json"), StringComparison.OrdinalIgnoreCase)
            .Replace("{report}", analysis.ContextDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{prompt}", prompt, StringComparison.OrdinalIgnoreCase);

        if (!usedPlaceholder) command += " \"" + promptFile + "\"";

        var (fileName, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/c " + command)
            : ("/bin/sh", "-c " + command);

        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _paths.DataDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("本地 agent 命令没能启动。");

        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw new InvalidOperationException(timeout.IsCancellationRequested
                ? $"本地 agent 超过 {timeoutMs / 1000} 秒没有结束，已终止。"
                : "本地 agent 已取消。");
        }

        var output = Truncate(await outputTask.ConfigureAwait(false), MaxResponseChars);
        var errorText = Truncate(await errorTask.ConfigureAwait(false), 4000);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"本地 agent 退出码 {process.ExitCode}：{Truncate(errorText, 600)}");
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            throw new InvalidOperationException("本地 agent 没有任何输出。stderr：" + Truncate(errorText, 400));
        }

        _log($"本地 agent 执行完成（{process.ExitCode}），输出 {output.Length} 字符。");
        return output;
    }

    // ===================== 小工具 =====================

    public static string JoinUrl(string baseUrl, string path)
    {
        var text = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (text.Length == 0) text = "https://api.openai.com/v1";
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text;
        }

        if (text.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^"/chat/completions".Length];
        }

        return text + "/" + path.TrimStart('/');
    }

    public static string ExplainHttp(int status, string body)
    {
        var detail = Truncate(body, 200).Replace("\n", " ");
        return status switch
        {
            401 or 403 => $"密钥无效或没有权限（HTTP {status}）：检查 API Key 是否正确、是否还有额度。",
            404 => $"接口地址或模型名不对（HTTP 404）：检查服务地址是否包含 /v1、模型名是否存在。",
            429 => "请求太频繁或额度用尽（HTTP 429），稍后再试。",
            408 => "请求超时（HTTP 408）。",
            >= 500 => $"服务端错误（HTTP {status}），稍后再试或换一个服务地址。",
            _ => $"接口返回 HTTP {status}：{detail}",
        };
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? string.Empty : text[..max] + "…";

    /// <summary>去掉模型整体包的一层 ``` 围栏。</summary>
    private static string CleanOutput(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        var firstLineEnd = trimmed.IndexOf('\n');
        if (firstLineEnd < 0) return trimmed;
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence <= firstLineEnd) return trimmed;
        return trimmed[(firstLineEnd + 1)..lastFence].Trim();
    }
}
