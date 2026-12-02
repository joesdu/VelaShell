using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Infrastructure.Diagnostics;

/// <summary>
/// 把仍然走 <see cref="Trace" /> 的输出(第三方库、尚未迁走的代码)转进统一日志,类别 <c>Trace</c>。
/// </summary>
/// <remarks>
/// 本仓库的代码一律经 <see cref="ILogger" /> 写日志;这个监听器只兜底,保证漏网的 <c>Trace.WriteLine</c> 照样落盘。
/// <c>Trace.Write</c> 的分段输出攒到 <c>WriteLine</c> 才成一条,否则会拆成一堆各带时间戳的碎行。
/// </remarks>
public sealed class TraceToLogListener : TraceListener
{
    private static readonly ILogger Log = AppLog.For("Trace");

    private readonly Lock _gate = new();
    private readonly StringBuilder _pending = new();

    /// <inheritdoc />
    public override void Write(string? message)
    {
        if (message is null)
        {
            return;
        }
        lock (_gate)
        {
            _pending.Append(message);
        }
    }

    /// <inheritdoc />
    public override void WriteLine(string? message)
    {
        string line;
        lock (_gate)
        {
            _pending.Append(message);
            line = _pending.ToString();
            _pending.Clear();
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("{Line}", line);
        }
    }
}
