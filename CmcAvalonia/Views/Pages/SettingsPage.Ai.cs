using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CmcAvalonia.Core.Ai;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 设置页的「AI 崩溃分析」分组（P8）。配置写 CMC/ai/config.json，密钥写 CMC/ai/keys.json（DPAPI），
/// 不碰 settings.json，所以这里单独一个「保存 AI 设置」按钮。
/// </summary>
public partial class SettingsPage
{
    private AiConfig _aiConfig = new();

    /// <summary>下拉选项只建一次，避免每次 Load 都重复追加。</summary>
    private bool _aiPresetBuilt;

    /// <summary>程序回填 baseUrl / model 时置 true，防止 TextChanged 把预设误判成「自定义」。</summary>
    private bool _aiPresetSyncing;

    /// <summary>连接测试专用：20 秒超时，比完整分析的 90 秒短，避免界面像卡死。</summary>
    private static readonly HttpClient AiTestHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    private void LoadAiValues()
    {
        _aiConfig = AiConfig.Load(_paths);
        BuildAiPresetOptions();
        SetSwitch(AiSwitch, _aiConfig.Enabled);
        SetSwitch(AiAutoSwitch, _aiConfig.AutoAnalyze);
        SelectByTag(AiProviderBox, _aiConfig.IsLocalAgent ? AiConfig.ProviderLocalAgent : AiConfig.ProviderOpenAi);
        AiBaseUrlBox.Text = _aiConfig.BaseUrl;
        AiModelBox.Text = _aiConfig.Model;
        AiCooldownBox.Text = _aiConfig.CooldownSeconds.ToString();
        AiTempBox.Text = _aiConfig.Temperature.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        AiMaxTokensBox.Text = _aiConfig.MaxTokens.ToString();
        AiLogLinesBox.Text = _aiConfig.LogLines.ToString();
        AiAgentCommandBox.Text = _aiConfig.LocalAgentCommand;
        AiReportDirText.Text = AiPaths.ReportsDir(_paths);
        AiKeyBox.Text = string.Empty;
        AiStatusText.Text = string.Empty;

        _aiPresetSyncing = true;
        try
        {
            SelectByTag(AiPresetBox, ResolvePreset(_aiConfig).Id);
        }
        finally
        {
            _aiPresetSyncing = false;
        }

        UpdateAiPanels();
        UpdateAiKeyState();
    }

    private void BuildAiPresetOptions()
    {
        if (_aiPresetBuilt) return;
        foreach (var preset in AiProviders.All())
        {
            AiPresetBox.Items.Add(new ComboBoxItem { Content = preset.Name, Tag = preset.Id });
        }

        _aiPresetBuilt = true;
    }

    /// <summary>配置里的 provider 可能是旧值（openai-compatible），按 baseUrl 兜底反查。</summary>
    private static AiProviderPreset ResolvePreset(AiConfig config)
    {
        if (config.IsLocalAgent) return AiProviders.Find("openai") ?? AiProviders.Custom;
        return AiProviders.Find(config.Provider) ?? AiProviders.Match(config.BaseUrl);
    }

    /// <summary>当前下拉对应的预设；下拉还没选时按 baseUrl 反查。</summary>
    private AiProviderPreset CurrentAiPreset()
    {
        var id = SelectedTag(AiPresetBox);
        return AiProviders.Find(id) ?? AiProviders.Match(AiBaseUrlBox.Text);
    }

    private void UpdateAiPanels()
    {
        bool local = string.Equals(SelectedTag(AiProviderBox), AiConfig.ProviderLocalAgent, StringComparison.OrdinalIgnoreCase);
        AiAgentPanel.IsVisible = local;
        AiPresetRow.IsVisible = !local;
        AiBaseUrlPanel.IsVisible = !local;
        AiModelPanel.IsVisible = !local;
        AiKeyPanel.IsVisible = !local;
        AiKeyStatusText.IsVisible = !local;
        AiPresetBox.IsEnabled = !local;
        AiBaseUrlBox.IsEnabled = !local;
        AiModelBox.IsEnabled = !local;
        AiCooldownBox.IsEnabled = true;
        AiEnableHintText.Text = IsSwitchOn(AiSwitch)
            ? "已启用：崩溃判定成立后可以手动分析；勾选自动分析后还会在冷却允许时自动发送。"
            : "关闭时：不收集上下文、不发送请求，也拒绝保存密钥。";

        ApplyPresetVisuals(CurrentAiPreset(), local);
    }

    /// <summary>按当前预设刷新备注、模型水印、Key 区域启用状态。</summary>
    private void ApplyPresetVisuals(AiProviderPreset preset, bool localAgent)
    {
        var custom = string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase);
        AiPresetNoteText.Text = custom
            ? "自定义：手动填写服务地址与模型。"
            : string.IsNullOrWhiteSpace(preset.Note)
                ? preset.Name
                : $"{preset.Name} · {preset.Note}";

        bool needsKey = preset.NeedsKey && !localAgent;
        AiKeyPanel.IsEnabled = needsKey;
        AiKeyLocalHint.IsVisible = !localAgent && !preset.NeedsKey;
        AiKeyBox.Watermark = !preset.NeedsKey
            ? "本地服务无需 Key"
            : custom
                ? "粘贴 API Key 后点「保存」"
                : $"粘贴 {preset.Name} 的 API Key 后点「保存」";
        AiModelBox.Watermark = string.IsNullOrWhiteSpace(preset.DefaultModel) ? "模型名" : preset.DefaultModel;
    }

    private void UpdateAiKeyState()
    {
        var preset = CurrentAiPreset();
        if (!string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase) && !preset.NeedsKey)
        {
            AiKeyStatusText.Text = "密钥：本地服务无需 Key（Ollama 默认只监听本机）。";
            return;
        }

        var protectedText = AiKeys.ReadProtected(_paths);
        if (string.IsNullOrEmpty(protectedText))
        {
            AiKeyStatusText.Text = "密钥：未保存。密钥只以 DPAPI 密文写入 CMC/ai/keys.json。";
            return;
        }

        var prefix = protectedText.Length > 12 ? protectedText[..12] + "…" : protectedText;
        var decrypts = AiKeys.ReadApiKey(_paths) is not null;
        AiKeyStatusText.Text = decrypts
            ? $"密钥：已保存（DPAPI）· 密文前缀 {prefix} · 长度 {protectedText.Length}"
            : $"密钥：文件里有密文（{prefix}），但当前 Windows 账户解不开，请重新保存。";
    }

    private void OnNavAiClicked(object? sender, RoutedEventArgs e) => ShowSection("ai");

    private void OnAiToggleEnabled(object? sender, RoutedEventArgs e)
    {
        SetSwitch(AiSwitch, !IsSwitchOn(AiSwitch));
        UpdateAiPanels();
        SaveAiSwitch("enabled", IsSwitchOn(AiSwitch),
            IsSwitchOn(AiSwitch) ? "已打开 AI 崩溃分析（已写入 config.json）。" : "AI 分析已关闭：关闭状态下保存密钥会被拒绝。");
    }

    private void OnAiToggleAuto(object? sender, RoutedEventArgs e)
    {
        SetSwitch(AiAutoSwitch, !IsSwitchOn(AiAutoSwitch));
        SaveAiSwitch("autoAnalyze", IsSwitchOn(AiAutoSwitch),
            IsSwitchOn(AiAutoSwitch) ? "已打开自动分析（还需要总开关打开）。" : "已关闭自动分析。");
    }

    /// <summary>
    /// 开关立即写回 config.json：这样关掉开关后再点主窗口的「分析这次崩溃」能马上得到
    /// 「AI 分析已关闭」，不需要先点一次「保存 AI 设置」。
    /// </summary>
    private void SaveAiSwitch(string key, bool value, string status)
    {
        try
        {
            var saved = AiConfig.Load(_paths);
            if (key == "enabled")
            {
                saved.Enabled = value;
                if (!value) saved.AutoAnalyze = false;
            }
            else
            {
                saved.AutoAnalyze = value;
            }

            saved.Save(_paths);
            _aiConfig = saved;
            SetAiStatus(status, true);
            _log($"AI 设置已更新：{key}={value}（{AiPaths.ConfigFile(_paths)}）");
        }
        catch (Exception error)
        {
            SetAiStatus("保存开关失败：" + error.Message, false);
        }
    }

    private void OnAiProviderChanged(object? sender, SelectionChangedEventArgs e) => UpdateAiPanels();

    /// <summary>选中预设：自动填 baseUrl / model；自定义则保留用户当前输入。</summary>
    private void OnAiPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_aiPresetSyncing || !_aiPresetBuilt) return;

        var preset = CurrentAiPreset();
        if (!string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase))
        {
            _aiPresetSyncing = true;
            try
            {
                AiBaseUrlBox.Text = preset.BaseUrl;
                AiModelBox.Text = preset.DefaultModel;
            }
            finally
            {
                _aiPresetSyncing = false;
            }
        }

        UpdateAiPanels();
        UpdateAiKeyState();
    }

    /// <summary>手动改了 baseUrl/model 后，如果和预设不一致就把下拉切成「自定义」。</summary>
    private void OnAiEndpointTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_aiPresetSyncing || !_aiPresetBuilt) return;

        var preset = CurrentAiPreset();
        if (string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase)) return;

        bool baseMatches = string.Equals(
            AiProviders.NormalizeBaseUrl(AiBaseUrlBox.Text),
            AiProviders.NormalizeBaseUrl(preset.BaseUrl),
            StringComparison.OrdinalIgnoreCase);
        bool modelMatches = string.Equals(
            (AiModelBox.Text ?? string.Empty).Trim(),
            preset.DefaultModel,
            StringComparison.OrdinalIgnoreCase);
        if (baseMatches && modelMatches) return;

        _aiPresetSyncing = true;
        try
        {
            SelectByTag(AiPresetBox, AiProviders.CustomId);
        }
        finally
        {
            _aiPresetSyncing = false;
        }

        bool local = string.Equals(SelectedTag(AiProviderBox), AiConfig.ProviderLocalAgent, StringComparison.OrdinalIgnoreCase);
        ApplyPresetVisuals(CurrentAiPreset(), local);
        UpdateAiKeyState();
    }

    private void OnAiSave(object? sender, RoutedEventArgs e)
    {
        var config = ReadAiForm();
        if (config is null) return;
        try
        {
            config.Save(_paths);
            _aiConfig = config;
            LoadAiValuesKeepStatus();
            SetAiStatus("AI 设置已保存到 " + AiPaths.ConfigFile(_paths), true);
            _log($"AI 设置已保存：enabled={config.Enabled} autoAnalyze={config.AutoAnalyze} provider={config.Provider}");
        }
        catch (Exception error)
        {
            SetAiStatus("保存 AI 设置失败：" + error.Message, false);
        }
    }

    private void LoadAiValuesKeepStatus()
    {
        var status = AiStatusText.Text;
        var ok = AiStatusText.Foreground == OkBrush;
        LoadAiValues();
        if (!string.IsNullOrEmpty(status))
        {
            AiStatusText.Text = status;
            AiStatusText.Foreground = ok ? OkBrush : ErrorBrush;
        }
    }

    private void OnAiSaveKey(object? sender, RoutedEventArgs e)
    {
        var config = ReadAiForm();
        if (config is null) return;
        var key = (AiKeyBox.Text ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            SetAiStatus("先在「API 密钥」里粘贴密钥，再点保存。", false);
            return;
        }

        try
        {
            // 先落配置（保证 enabled 与密钥一致），再加密保存密钥
            config.Save(_paths);
            _aiConfig = config;
            AiKeys.Save(_paths, config, key);
            AiKeyBox.Text = string.Empty;
            UpdateAiKeyState();
            SetAiStatus("密钥已用 DPAPI 加密保存（CMC/ai/keys.json，不含明文）。", true);
            _log("AI 密钥已保存（DPAPI 密文）。");
        }
        catch (Exception error)
        {
            SetAiStatus(error.Message, false);
        }
    }

    private void OnAiClearKey(object? sender, RoutedEventArgs e)
    {
        AiKeys.Clear(_paths);
        UpdateAiKeyState();
        SetAiStatus("已清除保存的密钥。", true);
    }

    private async void OnAiTest(object? sender, RoutedEventArgs e)
    {
        var config = ReadAiForm();
        if (config is null) return;
        if (!config.Enabled)
        {
            SetAiStatus("AI 分析已关闭：请先打开开关并保存，再测试连接。", false);
            return;
        }

        AiTestButton.IsEnabled = false;
        AiSaveButton.IsEnabled = false;
        SetAiStatus("正在测试连接…", true);
        try
        {
            if (config.IsLocalAgent)
            {
                config.Save(_paths);
                _aiConfig = config;
                var analyzer = new AiAnalyzer(_paths, _log);
                var (ok, message) = await analyzer.TestConnectionAsync(config);
                SetAiStatus(message, ok);
                _log("AI 测试连接：" + message);
            }
            else
            {
                var (ok, message) = await TestAiConnectionAsync(config);
                SetAiStatus(message, ok);
                _log("AI 测试连接：" + (ok ? "成功" : "失败（详见界面提示，日志不含密钥）"));
            }
        }
        catch (Exception error)
        {
            SetAiStatus("测试连接失败：" + error.Message, false);
            _log("AI 测试连接失败：" + error.Message);
        }
        finally
        {
            AiTestButton.IsEnabled = true;
            AiSaveButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 最小连接测试：POST {baseUrl}/chat/completions，max_tokens=8，prompt 固定「ping」。
    /// Key 只放在 Authorization 头里，任何日志/状态都不回显它。
    /// </summary>
    private async Task<(bool Ok, string Message)> TestAiConnectionAsync(AiConfig config)
    {
        var preset = AiProviders.Find(config.Provider) ?? AiProviders.Match(config.BaseUrl);
        var key = (AiKeyBox.Text ?? string.Empty).Trim();
        if (key.Length == 0) key = AiKeys.ReadApiKey(_paths) ?? string.Empty;
        if (preset.NeedsKey && key.Length == 0)
        {
            return (false, $"「{preset.Name}」需要 API Key：先在密钥框粘贴并点「保存」，或临时粘在框里直接测试。");
        }

        var url = AiAnalyzer.JoinUrl(AiProviders.NormalizeBaseUrl(config.BaseUrl), "chat/completions");
        var payload = new JsonObject
        {
            ["model"] = config.Model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "ping" },
            },
            ["max_tokens"] = 8,
            ["stream"] = false,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (key.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        var started = Stopwatch.StartNew();
        using var response = await AiTestHttp.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        started.Stop();

        if (!response.IsSuccessStatusCode)
        {
            var detail = (body ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (detail.Length > 200) detail = detail[..200] + "…";
            if (detail.Length == 0) detail = "（服务端没有返回正文）";
            return (false, $"连接失败 · HTTP {(int)response.StatusCode} {response.ReasonPhrase} · {detail}");
        }

        string model = config.Model;
        try
        {
            if (JsonNode.Parse(body)?["model"] is JsonValue value
                && value.TryGetValue<string>(out var returned)
                && !string.IsNullOrWhiteSpace(returned))
            {
                model = returned;
            }
        }
        catch
        {
            // 响应体不是 JSON 也不影响「HTTP 成功」这个结论。
        }

        return (true, $"连接正常 · 模型 {model} · 用时 {started.ElapsedMilliseconds} ms");
    }

    private void OnAiOpenReportDir(object? sender, RoutedEventArgs e)
    {
        var dir = AiPaths.ReportsDir(_paths);
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            bool ok = Shell.OpenFolder(dir, out var via);
            SetAiStatus(ok ? $"已用 {via} 打开报告目录。" : $"打开失败（{via}）：低权限环境下无法调起资源管理器，路径：{dir}", ok);
        }
        catch (Exception error)
        {
            SetAiStatus("打开报告目录失败：" + error.Message + "，路径：" + dir, false);
        }
    }

    /// <summary>把表单读成 AiConfig；数字非法时提示并返回 null。</summary>
    private AiConfig? ReadAiForm()
    {
        var presetId = string.Equals(SelectedTag(AiProviderBox), AiConfig.ProviderLocalAgent, StringComparison.OrdinalIgnoreCase)
            ? AiConfig.ProviderLocalAgent
            : SelectedTag(AiPresetBox) ?? AiProviders.CustomId;

        var config = new AiConfig
        {
            Enabled = IsSwitchOn(AiSwitch),
            AutoAnalyze = IsSwitchOn(AiAutoSwitch),
            Provider = presetId,
            BaseUrl = AiProviders.NormalizeBaseUrl(AiBaseUrlBox.Text),
            Model = (AiModelBox.Text ?? string.Empty).Trim(),
            LocalAgentCommand = (AiAgentCommandBox.Text ?? string.Empty).Trim(),
        };

        if (!TryReadInt(AiCooldownBox, "冷却秒数", 0, 86400, out var cooldown, out var error))
        {
            SetAiStatus(error, false);
            return null;
        }

        if (!TryReadDouble(AiTempBox, "温度", 0, 2, out var temperature, out error))
        {
            SetAiStatus(error, false);
            return null;
        }

        if (!TryReadInt(AiMaxTokensBox, "最大 tokens", 128, 32000, out var maxTokens, out error))
        {
            SetAiStatus(error, false);
            return null;
        }

        if (!TryReadInt(AiLogLinesBox, "日志行数", 50, 2000, out var logLines, out error))
        {
            SetAiStatus(error, false);
            return null;
        }

        config.CooldownSeconds = cooldown;
        config.Temperature = temperature;
        config.MaxTokens = maxTokens;
        config.LogLines = logLines;

        if (config.Provider == AiConfig.ProviderLocalAgent)
        {
            if (string.IsNullOrWhiteSpace(config.LocalAgentCommand))
            {
                SetAiStatus("本地 agent 模式需要先填命令模板（默认空 = 未配置，分析时会提示）。", false);
            }
        }
        else if (string.IsNullOrWhiteSpace(config.BaseUrl))
        {
            SetAiStatus("服务地址不能为空，例如 https://api.openai.com/v1", false);
            return null;
        }
        else if (string.IsNullOrWhiteSpace(config.Model))
        {
            SetAiStatus("模型名不能为空。", false);
            return null;
        }

        return config;
    }

    private static bool TryReadInt(TextBox box, string label, int min, int max, out int value, out string error)
    {
        error = string.Empty;
        if (!int.TryParse((box.Text ?? string.Empty).Trim(), out value))
        {
            error = $"{label} 必须是整数。";
            return false;
        }

        if (value < min || value > max)
        {
            error = $"{label} 超出范围（{min}–{max}）。";
            return false;
        }

        return true;
    }

    private static bool TryReadDouble(TextBox box, string label, double min, double max, out double value, out string error)
    {
        error = string.Empty;
        var text = (box.Text ?? string.Empty).Trim();
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            error = $"{label} 必须是数字（用小数点）。";
            return false;
        }

        if (value < min || value > max)
        {
            error = $"{label} 超出范围（{min}–{max}）。";
            return false;
        }

        return true;
    }

    private void SetAiStatus(string text, bool ok)
    {
        AiStatusText.Text = text;
        AiStatusText.Foreground = ok ? OkBrush : ErrorBrush;
    }
}
