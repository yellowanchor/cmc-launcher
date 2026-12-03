using System;
using System.Collections.Generic;
using System.Globalization;

namespace CmcAvalonia.Core.Launcher;

/// <summary>
/// 运行日志的唯一内存数据源（单例）。
///
/// 设计约束（为什么要抽出来）：
///   1. 主窗口底部的日志卡、独立的「日志」页必须看同一份数据。以前只有 TextBox 里的文本，
///      页面一多就会出现「两处日志不同步」，所以内存日志统一放在这里，UI 只做订阅。
///   2. 内存里只保留最近 <see cref="Capacity"/> 行（环形缓冲）：MC 启动瞬间每秒几百行，
///      无上限列表会让内存和界面一起变慢；落盘由 <see cref="GameLog"/> 负责，格式不变。
///   3. 事件在调用 <see cref="Append"/> 的那个线程上触发（可能是后台线程），订阅方自己负责
///      回 UI 线程；这里不引用任何 Avalonia 类型，方便核心层复用与单测。
/// </summary>
public sealed class LogBus
{
    /// <summary>环形缓冲上限：超出后丢弃最旧的行。</summary>
    public const int Capacity = 5000;

    private static readonly Lazy<LogBus> LazyInstance =
        new(() => new LogBus(), System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>进程内唯一实例。</summary>
    public static LogBus Current => LazyInstance.Value;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new(Capacity);

    /// <summary>新增一行（已带 [HH:mm:ss] 前缀）。可能在任意线程触发。</summary>
    public event Action<string>? LineAdded;

    /// <summary>内存日志被清空（磁盘上的 latest.log 不动）。</summary>
    public event Action? Cleared;

    private LogBus()
    {
    }

    /// <summary>当前内存里保留的行数。</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _lines.Count;
        }
    }

    /// <summary>
    /// 追加一行日志：自动补 <c>[HH:mm:ss] </c> 前缀后入环形缓冲，再通知订阅者。
    /// 行号/时间戳只在这里加一次，避免「底部日志卡和日志页各加一次」导致两边不一致。
    /// </summary>
    public void Append(string line)
    {
        if (line is null) return;

        var text = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + line;
        lock (_gate)
        {
            while (_lines.Count >= Capacity) _lines.Dequeue();
            _lines.Enqueue(text);
        }

        var handler = LineAdded;
        if (handler is null) return;

        // 单个订阅者抛异常不能影响其它订阅者（也不能把异常带回写日志的线程）
        foreach (var callback in handler.GetInvocationList())
        {
            try
            {
                ((Action<string>)callback)(text);
            }
            catch
            {
                // 订阅方自己的问题：忽略，日志本身已经进缓冲了
            }
        }
    }

    /// <summary>取当前内存日志的快照（拷贝，可以随便遍历）。</summary>
    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _lines.ToArray();
    }

    /// <summary>清空内存日志并通知订阅者；<c>CMC/logs/latest.log</c> 不受影响。</summary>
    public void Clear()
    {
        lock (_gate) _lines.Clear();

        var handler = Cleared;
        if (handler is null) return;

        foreach (var callback in handler.GetInvocationList())
        {
            try
            {
                ((Action)callback)();
            }
            catch
            {
                // 同上：清理失败不影响其它订阅者
            }
        }
    }
}
