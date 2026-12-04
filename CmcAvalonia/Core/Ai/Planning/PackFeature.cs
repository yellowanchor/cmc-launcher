using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Ai.Planning;

/// <summary>
/// 「AI 辅助制作整合包」的总开关键。默认关闭：它会调用用户自己的 API Key 产生费用，
/// 必须由用户显式打开；关闭时 UI 入口只显示一句提示，CLI 也拒绝执行。
/// </summary>
public static class PackFeature
{
    public const string Key = "experimental.aiPack";

    public const string Label = "AI 辅助整合包制作（实验性）";

    public static bool IsEnabled(SettingsStore settings) => settings.Flag(Key, false);
}
