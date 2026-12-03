using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using CmcAvalonia.Core.Data;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// Java 扫描：把系统里能找到的 java.exe 尽量都翻出来，而不是只看 JAVA_HOME。
///
/// 来源（按优先级，靠前的先显示）：
/// 1. 当前设置里填的路径（让用户确认「我现在用的是这个」）
/// 2. JAVA_HOME
/// 3. PATH 里各条目（javapath、手动加进 PATH 的 jdk）
/// 4. Program Files / Program Files (x86) 下各发行商的目录（Java、Adoptium、Corretto、Zulu、
///    BellSoft、Microsoft、GraalVM、Semeru、RedHat、JetBrains……）
/// 5. 用户目录下的 .jdks（IDEA 下载的）、.hmcl\java、scoop、Local\Programs
/// 6. .minecraft\runtime（官方下载器/本启动器装的 Java）
/// 7. 注册表 JavaSoft（Oracle 安装器写进去的 JavaHome）
///
/// 设计约束：任何一步失败都只是少一条候选，绝不让扫描本身抛异常（无权限目录很常见）。
/// </summary>
public static class JavaScanner
{
    /// <summary>候选根目录下面的子目录名，命中才算一个 JDK/JRE 家目录。</summary>
    private static readonly string[] VendorDirs =
    {
        "Java", "Eclipse Adoptium", "Eclipse Foundation", "AdoptOpenJDK", "Microsoft",
        "Amazon Corretto", "Zulu", "Azul", "BellSoft", "Liberica", "GraalVM",
        "Semeru", "IBM", "RedHat", "OpenJDK", "Temurin", "JetBrains", "Oracle"
    };

    public static List<JavaCandidate> Scan(CmcPaths paths, string current)
    {
        var results = new List<JavaCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            string full;
            try
            {
                full = Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch
            {
                return;
            }

            try
            {
                if (!File.Exists(full)) return;
            }
            catch
            {
                return;
            }

            if (!seen.Add(full)) return;

            // 架构不符的 exe（例如 x64 机器上 zulu 的 arm64 版）必须在这里剔除：
            // 一旦被执行，Windows 加载器会自己弹「计算机类型不匹配」的系统框，
            // 启动器的 try/catch 拦不住，用户看到的就是「点一下弹两个错误框」。
            if (!PeImage.CanRun(full)) return;

            results.Add(new JavaCandidate(full, source));
        }

        void AddHome(string? home, string source)
        {
            if (string.IsNullOrWhiteSpace(home)) return;
            Add(Path.Combine(home, "bin", "java.exe"), source);
        }

        // 1) 当前设置
        if (!string.IsNullOrWhiteSpace(current)) Add(SettingsStore.ExpandJavaPath(current), "当前设置");

        // 2) JAVA_HOME
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) AddHome(javaHome.Trim().Trim('"'), "JAVA_HOME");

        // 3) PATH（javapath 这类目录名不含 jdk，只能靠 java.exe 判断）
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            Add(Path.Combine(dir, "java.exe"), "PATH");
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        // 4) 各发行商的安装根目录：包一层 <Program Files>\<厂商>\<jdk-xx>，个别厂商（Microsoft）直接铺在 \Microsoft 下
        foreach (var root in new[] { programFiles, programFilesX86 })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var vendor in VendorDirs)
            {
                var vendorRoot = Path.Combine(root, vendor);
                foreach (var home in EnumerateJavaHomes(vendorRoot))
                {
                    AddHome(home, $"Program Files\\{vendor}");
                }
            }
        }

        // 5) 用户目录下的常见位置
        foreach (var home in EnumerateJavaHomes(Path.Combine(userProfile, ".jdks")))
            AddHome(home, "用户目录\\.jdks");

        foreach (var home in EnumerateJavaHomes(Path.Combine(userProfile, ".hmcl", "java")))
            AddHome(home, "HMCL 自带");
            // 说明：这里只读 HMCL 的 java 目录，不读写它的配置

        foreach (var vendor in VendorDirs)
        {
            foreach (var home in EnumerateJavaHomes(Path.Combine(localAppData, "Programs", vendor)))
                AddHome(home, $"用户目录\\Programs\\{vendor}");
        }

        foreach (var app in SafeDirectories(Path.Combine(userProfile, "scoop", "apps")))
        {
            foreach (var home in EnumerateJavaHomes(app))
                AddHome(home, "scoop");
        }

        foreach (var lib in SafeDirectories(Path.Combine(programData, "chocolatey", "lib")))
        {
            if (!lib.Contains("jdk", StringComparison.OrdinalIgnoreCase) &&
                !lib.Contains("java", StringComparison.OrdinalIgnoreCase)) continue;
            var tools = Path.Combine(lib, "tools");
            foreach (var home in EnumerateJavaHomes(tools)) AddHome(home, "chocolatey");
            AddHome(tools, "chocolatey");
        }

        // 6) .minecraft\runtime：官方下载器装在 %APPDATA%，便携实例装在数据根
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var gameDir in new[] { Path.Combine(appData, ".minecraft"), paths.GameDir })
        {
            foreach (var home in EnumerateRuntimeHomes(gameDir))
                AddHome(home, ".minecraft\\runtime");
        }

        // 7) 注册表（Oracle 安装器写的 JavaHome）
        foreach (var home in RegistryJavaHomes())
            AddHome(home, "注册表");

        // 8) 同类目录横向补扫：很多人把多个 JDK 平铺在同一个自定义目录里
        //    （例如 G:\java\java17、G:\java\java25、G:\java\zulu21…\zulu21…、G:\java\graalvm…\graalvm…）。
        //    这类目录既不在 PATH 也不在 Program Files，只能靠「已找到的 JDK 反推父目录」再扫一遍。
        //    父目录如果是系统大目录（Program Files / Windows / Users 等）就跳过，避免把整个盘翻一遍。
        var knownHomes = results
            .Select(candidate => JdkHomeOf(candidate.Path))
            .Where(home => !string.IsNullOrEmpty(home))
            .Select(home => home!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var home in knownHomes)
        {
            var parent = Path.GetDirectoryName(home);
            if (!IsSafeSiblingRoot(parent, programFiles, programFilesX86, userProfile, localAppData, programData))
                continue;

            foreach (var sibling in EnumerateJavaHomes(parent!))
                AddHome(sibling, $"同类目录 / {Path.GetFileName(parent)}");
        }

        return results;
    }

    /// <summary>枚举 root 下两层内的 JDK 家目录（root\jdk-17、root\jdk-17\jdk-17.0.9、root\jdk-17.0.9\bin\java.exe）。</summary>
    private static IEnumerable<string> EnumerateJavaHomes(string root)
    {
        if (File.Exists(Path.Combine(root, "bin", "java.exe")))
        {
            yield return root;
        }

        foreach (var first in SafeDirectories(root))
        {
            if (File.Exists(Path.Combine(first, "bin", "java.exe"))) yield return first;
            foreach (var second in SafeDirectories(first))
            {
                // <jdk>\jre\bin\java.exe 只是同一个 JDK 的内置 JRE，重复列出来没意义
                if (string.Equals(Path.GetFileName(second), "jre", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(Path.Combine(second, "bin", "java.exe"))) yield return second;
            }
        }
    }

    /// <summary>runtime 下有两层结构：runtime\&lt;组件&gt;\&lt;平台&gt;\bin\java.exe，两种层级都试。</summary>
    private static IEnumerable<string> EnumerateRuntimeHomes(string gameDir)
    {
        var runtime = Path.Combine(gameDir, "runtime");
        foreach (var first in SafeDirectories(runtime))
        {
            if (File.Exists(Path.Combine(first, "bin", "java.exe"))) yield return first;
            foreach (var second in SafeDirectories(first))
            {
                if (File.Exists(Path.Combine(second, "bin", "java.exe"))) yield return second;
            }
        }
    }

    /// <summary>
    /// 从 java.exe 反推它所在的 JDK 家目录：只有 …\&lt;home&gt;\bin\java.exe 这种结构才算，
    /// javapath、PATH 里散放的 java.exe 返回 null（猜出来的父目录没有意义）。
    /// </summary>
    private static string? JdkHomeOf(string exePath)
    {
        try
        {
            var bin = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(bin)) return null;
            if (!string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetDirectoryName(bin);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 父目录能不能当「同类目录」扫描：拒绝盘根、拒绝系统大目录，
    /// 否则会在 C:\Program Files、C:\Users 这种有几万个条目的目录上白跑。
    /// </summary>
    private static bool IsSafeSiblingRoot(
        string? parent,
        string programFiles,
        string programFilesX86,
        string userProfile,
        string localAppData,
        string programData)
    {
        if (string.IsNullOrWhiteSpace(parent)) return false;

        var trimmed = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length <= 2) return false; // "G:" / "G:\" 这种盘根

        var blocked = new[]
        {
            programFiles, programFilesX86, userProfile, localAppData, programData,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };

        foreach (var dir in blocked)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (string.Equals(trimmed, dir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // C:\Users、C:\ 之类：用户名目录的父级不扫（.jdks 已单独处理）
        if (trimmed.EndsWith(@"\Users", StringComparison.OrdinalIgnoreCase)) return false;

        return true;
    }

    /// <summary>安全地列子目录：无权限 / 不存在都返回空集合，不抛异常。</summary>
    private static IEnumerable<string> SafeDirectories(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Array.Empty<string>();
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 读注册表里的 JavaHome。用 reg.exe 而不是 Microsoft.Win32.Registry：
    /// 项目 TFM 是 net8.0（非 net8.0-windows），Registry 类型不保证可用，而 reg.exe 永远在。
    /// </summary>
    private static IEnumerable<string> RegistryJavaHomes()
    {
        var keys = new[]
        {
            @"HKLM\SOFTWARE\JavaSoft\Java Development Kit",
            @"HKLM\SOFTWARE\JavaSoft\Java Runtime Environment",
            @"HKLM\SOFTWARE\WOW6432Node\JavaSoft\Java Development Kit",
            @"HKLM\SOFTWARE\WOW6432Node\JavaSoft\Java Runtime Environment",
            @"HKCU\SOFTWARE\JavaSoft\Java Development Kit"
        };

        foreach (var key in keys)
        {
            foreach (var home in QueryJavaHome(key))
            {
                yield return home;
            }
        }
    }

    private static IEnumerable<string> QueryJavaHome(string key)
    {
        string output;
        try
        {
            var psi = new ProcessStartInfo("reg.exe", $"query \"{key}\" /s /v JavaHome")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null) yield break;
            output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 忽略 */ }
                yield break;
            }
        }
        catch
        {
            yield break;
        }

        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("JavaHome", StringComparison.OrdinalIgnoreCase)) continue;
            var index = trimmed.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var value = trimmed[(index + "REG_SZ".Length)..].Trim().Trim('"');
            if (value.Length > 0) yield return value;
        }
    }
}
