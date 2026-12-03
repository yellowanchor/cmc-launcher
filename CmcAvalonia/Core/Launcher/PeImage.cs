using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// PE 头的架构探测：用来在执行 java.exe 之前判断「这个二进制能不能在当前进程的 CPU 架构上跑」。
///
/// 为什么需要它（真实踩坑）：
/// 用户机器上同时装了 x64 的 zulu 和 arm64 的 zulu（或者 IDEA 自动下的 arm64 JDK）。
/// 启动器一旦对这个 arm64 的 java.exe 执行 <c>java -version</c>，Windows 加载器自己会弹一个
/// 「计算机类型不匹配」的系统错误框——这个框是 loader 弹的，.NET 的 try/catch **抓不到**，
/// 于是表现为「点一下启动器就弹两个系统错误框」。
///
/// 做法：读 DOS 头的 <c>e_lfanew</c>（偏移 0x3C）找到 PE 签名，再读 COFF 头的 Machine 字段，
/// 和当前进程架构比对，不匹配就在扫描阶段直接跳过，连尝试都不尝试。
/// </summary>
public enum PeMachine
{
    Unknown = 0,
    I386 = 0x014C,
    Amd64 = 0x8664,
    Arm64 = 0xAA64,
    Arm = 0x01C4,
}

public static class PeImage
{
    /// <summary>
    /// 读 PE 头的 Machine 字段；文件不存在、不是 PE（比如 .cmd 包装脚本）、读不了都返回 <see cref="PeMachine.Unknown"/>。
    /// </summary>
    public static PeMachine MachineOf(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return PeMachine.Unknown;

        try
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);

            if (stream.Length < 0x40) return PeMachine.Unknown;

            // DOS 头："MZ" + e_lfanew(0x3C) 指向 PE 头
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > stream.Length - 6) return PeMachine.Unknown;

            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return PeMachine.Unknown; // 'PE\0\0'

            var machine = reader.ReadUInt16();
            return machine switch
            {
                0x014C => PeMachine.I386,
                0x8664 => PeMachine.Amd64,
                0xAA64 => PeMachine.Arm64,
                0x01C4 => PeMachine.Arm,
                _ => PeMachine.Unknown,
            };
        }
        catch
        {
            return PeMachine.Unknown;
        }
    }

    /// <summary>当前进程（也就是 Windows 会用来加载子进程的架构）。</summary>
    public static PeMachine HostMachine => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => PeMachine.I386,
        Architecture.X64 => PeMachine.Amd64,
        Architecture.Arm64 => PeMachine.Arm64,
        Architecture.Arm => PeMachine.Arm,
        _ => PeMachine.Unknown,
    };

    /// <summary>
    /// 这个 exe 能不能在当前机器上跑。
    ///
    /// 注意：**不确定就当作能跑**（返回 true）。原因：
    /// <list type="bullet">
    /// <item>脚本/壳（PE 读不出来）仍然有被执行的可能，不能因为探测失败就丢掉用户指定的路径；</item>
    /// <item>x86 程序在 x64 Windows 上有 WOW64 兼容层，是能跑的（会弹 UAC 与否另说）。</item>
    /// </list>
    /// 只有「读出了明确的 PE 架构，并且和目标架构互不兼容」才返回 false。
    /// </summary>
    public static bool CanRun(string exePath, PeMachine? host = null)
    {
        var machine = MachineOf(exePath);
        if (machine == PeMachine.Unknown) return true;

        var target = host ?? HostMachine;
        if (target == PeMachine.Unknown) return true;

        if (machine == target) return true;

        // x86 二进制在 x64 / arm64 上都能通过 WOW64 / 模拟跑起来
        if (machine == PeMachine.I386 && target is PeMachine.Amd64 or PeMachine.Arm64) return true;

        // x64 二进制在 arm64 上，Windows 11 有 x64 模拟层（Windows on ARM）
        if (machine == PeMachine.Amd64 && target == PeMachine.Arm64) return true;

        return false;
    }

    /// <summary>给日志用的人类可读名字。</summary>
    public static string Describe(PeMachine machine) => machine switch
    {
        PeMachine.I386 => "x86",
        PeMachine.Amd64 => "x64",
        PeMachine.Arm64 => "arm64",
        PeMachine.Arm => "arm",
        _ => "未知架构",
    };
}
