using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// 启动器的自我描述（「更多 → 关于」卡用）。
///
/// 版本号写死在代码里而不是读 AssemblyInformationalVersion：
/// 这个项目没有配置 &lt;Version&gt;，读出来会是 1.0.0.0，对用户没有信息量。
/// 发新版时改这里的常量即可。
/// </summary>
public static class BuildInfo
{
    /// <summary>启动器名称。</summary>
    public const string Name = "CMC 启动器";

    /// <summary>启动器版本（旧版 Electron 是 0.1.0，Avalonia 重写版单独编号）。</summary>
    public const string Version = "1.0.0-avalonia";

    /// <summary>一句话副标题。</summary>
    public const string Tagline = "Cloud Minecraft Launcher";

    /// <summary>仓库地址：还没发布，先给占位文字。</summary>
    public const string Repository = "尚未发布";

    /// <summary>.NET 运行时描述，例如 ".NET 8.0.16"。</summary>
    public static string DotNetVersion => RuntimeInformation.FrameworkDescription;

    /// <summary>Avalonia 的具体版本（从加载的程序集读，避免和 csproj 里的版本号写重）。</summary>
    public static string AvaloniaVersion =>
        typeof(Avalonia.Application).Assembly.GetName().Version?.ToString(3) ?? "11.x";

    /// <summary>操作系统描述。</summary>
    public static string OsDescription => RuntimeInformation.OSDescription;

    /// <summary>进程位数（x64 / x86 / arm64）。</summary>
    public static string Architecture => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    /// <summary>标题栏 / 关于卡里的一行版本串。</summary>
    public static string Title => $"{Name} {Version} · {Tagline}";
}
