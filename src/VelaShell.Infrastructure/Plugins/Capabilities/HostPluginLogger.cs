using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.PluginSdk.Logging;

namespace VelaShell.Infrastructure.Plugins.Capabilities;

/// <summary>
/// 插件日志的默认落点:宿主的统一日志,类别 <c>Plugin:插件 id</c>(隔离进程的输出是 <c>PluginHost:插件 id</c>);
/// 配了 <see cref="PluginLogFiles" /> 时另落一份到这个插件自己的日志文件(插件管理页「查看日志」读的就是它)。
/// </summary>
/// <remarks>
/// 插件经的是 SDK 契约 <see cref="IPluginLogger" />(那是对外契约,不能换成 <see cref="ILogger" />);
/// 在宿主这一侧把它接进 <see cref="ILogger" />,级别一一对应。零分配热路径不适用日志,无需更重的机制。
/// </remarks>
internal sealed class HostPluginLogger(string pluginId, PluginLogFiles? files = null) : IPluginLogger
{
    private readonly ILogger _log = AppLog.For($"Plugin:{pluginId}");
    private readonly ILogger _processLog = AppLog.For($"PluginHost:{pluginId}");

    public void Write(PluginLogLevel level, string message, Exception? exception = null)
    {
        LogLevel mapped = ToLogLevel(level);
        if (_log.IsEnabled(mapped))
        {
            _log.Log(mapped, exception, "{Message}", message);
        }
        files?.Append(pluginId, $"[{level}] {(exception is null ? message : $"{message} — {exception}")}");
    }

    /// <summary>隔离进程 stdout / stderr 的一行(未处理异常的堆栈、插件自己 <c>Console.WriteLine</c> 的都在这里)。</summary>
    /// <param name="isError">是否来自 stderr。</param>
    /// <param name="line">那一行。</param>
    public void WriteProcessOutput(bool isError, string line)
    {
        LogLevel processLevel = isError ? LogLevel.Warning : LogLevel.Information;
        if (_processLog.IsEnabled(processLevel))
        {
            _processLog.Log(processLevel, "{Line}", line);
        }
        files?.Append(pluginId, $"[{(isError ? "stderr" : "stdout")}] {line}");
    }

    /// <summary>宿主替插件记的生命周期事件(激活、激活失败、崩溃、重启),只进插件自己的日志文件 —— 宿主日志里已经有一行。</summary>
    /// <param name="message">事件说明。</param>
    public void WriteHostEvent(string message) => files?.Append(pluginId, $"[Host] {message}");

    internal static LogLevel ToLogLevel(PluginLogLevel level) => level switch
    {
        PluginLogLevel.Debug => LogLevel.Debug,
        PluginLogLevel.Warning => LogLevel.Warning,
        PluginLogLevel.Error => LogLevel.Error,
        _ => LogLevel.Information,
    };
}
