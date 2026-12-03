using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// 启动器的自我描述（「更多 → 关于」卡用）。
///
/// 版本号写死在代码里（与 csproj 的 &lt;Version&gt; 保持一致，发测试版时两处一起改）：
/// 正版登录打通前一律 0.0.x-beta，不对外发布安装包。
/// </summary>
public static class BuildInfo
{
    /// <summary>启动器名称。</summary>
    public const string Name = "CMC 启动器";

    /// <summary>
    /// 启动器版本。**正版登录（MSA）打通之前一律停留在 0.0.x 测试版，不发布安装包**；
    /// 每次发测试版只递增补丁位（0.0.1 → 0.0.2 …）。
    /// </summary>
    public const string Version = "0.0.1-beta";

    /// <summary>一句话副标题。</summary>
    public const string Tagline = "Cloud Minecraft Launcher";

    /// <summary>仓库地址。</summary>
    public const string Repository = "https://github.com/yellowanchor/cmc-launcher";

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
