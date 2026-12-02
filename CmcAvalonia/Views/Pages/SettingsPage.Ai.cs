using System;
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

    private void LoadAiValues()
    {
        _aiConfig = AiConfig.Load(_paths);
        SetSwitch(AiSwitch, _aiConfig.Enabled);
        SetSwitch(AiAutoSwitch, _aiConfig.AutoAnalyze);
        SelectByTag(AiProviderBox, _aiConfig.Provider);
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
        UpdateAiPanels();
        UpdateAiKeyState();
    }

    private void UpdateAiPanels()
    {
        bool local = string.Equals(SelectedTag(AiProviderBox), AiConfig.ProviderLocalAgent, StringComparison.OrdinalIgnoreCase);
        AiAgentPanel.IsVisible = local;
        AiBaseUrlBox.IsEnabled = !local;
        AiModelBox.IsEnabled = !local;
        AiCooldownBox.IsEnabled = true;
        AiEnableHintText.Text = IsSwitchOn(AiSwitch)
            ? "已启用：崩溃判定成立后可以手动分析；勾选自动分析后还会在冷却允许时自动发送。"
            : "关闭时：不收集上下文、不发送请求，也拒绝保存密钥。";
    }

    private void UpdateAiKeyState()
    {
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
            config.Save(_paths);
            _aiConfig = config;
            var analyzer = new AiAnalyzer(_paths, _log);
            var (ok, message) = await analyzer.TestConnectionAsync(config);
            SetAiStatus(message, ok);
            _log("AI 测试连接：" + message);
        }
        catch (Exception error)
        {
            SetAiStatus("测试连接失败：" + error.Message, false);
        }
        finally
        {
            AiTestButton.IsEnabled = true;
            AiSaveButton.IsEnabled = true;
        }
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
        var config = new AiConfig
        {
            Enabled = IsSwitchOn(AiSwitch),
            AutoAnalyze = IsSwitchOn(AiAutoSwitch),
            Provider = SelectedTag(AiProviderBox) == AiConfig.ProviderLocalAgent
                ? AiConfig.ProviderLocalAgent
                : AiConfig.ProviderOpenAi,
            BaseUrl = (AiBaseUrlBox.Text ?? string.Empty).Trim(),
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
