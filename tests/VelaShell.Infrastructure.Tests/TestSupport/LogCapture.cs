using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Infrastructure.Tests.TestSupport;

/// <summary>
/// 测试里接住统一日志(<see cref="AppLog" />)的落点:构造即挂上,释放即摘下。
/// </summary>
/// <remarks>
/// <see cref="Lines" /> 每条排成 <c>[类别] 正文</c>,有异常时接一个空格与异常全文 —— 与诊断日志里那一行去掉时间戳、线程与级别之后的样子一致,
/// 断言照着日志里看到的写即可。<see cref="AppLog" /> 是进程级的,并行跑的用例写的行也会进来:断言要按内容筛,不要数总条数。
/// </remarks>
internal sealed class LogCapture : ILogSink, IDisposable
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly Func<string, bool>? _accepts;
    private readonly LogLevel _minimum;
    private readonly IDisposable _registration;

    /// <param name="category">只收这个类别;<c>null</c> = 全收。</param>
    /// <param name="minimum">只收这个级别及以上。</param>
    public LogCapture(string? category = null, LogLevel minimum = LogLevel.Trace)
    {
        _accepts = category is null ? null : c => c == category;
        _minimum = minimum;
        _registration = AppLog.AddSink(this);
    }

    /// <summary>收到的日志,按写入顺序。</summary>
    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    /// <summary>收到的日志,每条一行 <c>[类别] 正文</c>。</summary>
    public IReadOnlyList<string> Lines => [.. _entries.Select(Render)];

    /// <summary>收到的日志连成一段文本,一条一行。</summary>
    public string Text => string.Join(Environment.NewLine, Lines);

    /// <summary>等到有一行满足条件(日志常在后台线程上写)。</summary>
    /// <param name="match">要等的那一行。</param>
    /// <param name="timeout">最多等多久。</param>
    /// <param name="skip">跳过前面已经收到的这么多条(只等之后写的)。</param>
    public async Task<string> WaitForAsync(Func<string, bool> match, TimeSpan timeout, int skip = 0)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            if (Lines.Skip(skip).FirstOrDefault(match) is { } line)
            {
                return line;
            }
            if (cts.IsCancellationRequested)
            {
                throw new TimeoutException($"没有等到期望的日志行。已收到:{Environment.NewLine}{string.Join(Environment.NewLine, Lines)}");
            }
            await Task.Delay(20, CancellationToken.None);
        }
    }

    public bool IsEnabled(string category, LogLevel level) => level >= _minimum && (_accepts is null || _accepts(category));

    public void Write(in LogEntry entry) => _entries.Enqueue(entry);

    public void Dispose() => _registration.Dispose();

    private static string Render(LogEntry e) =>
        $"[{e.Category}] {e.Message}{(e.Exception is null ? "" : " " + e.Exception)}";
}
