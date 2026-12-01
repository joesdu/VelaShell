using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace VelaShell.Core.Logging;

/// <summary>
/// 应用统一的日志入口:各处一律经 <see cref="ILogger" /> 写日志,底层由宿主启动时接入的
/// <see cref="ILoggerProvider" />(Serilog)落盘,调试器输出与测试捕获经 <see cref="ILogSink" /> 并联。
/// </summary>
/// <remarks>
/// <para>
/// 取日志器有两条路,最终进的是同一条管道:类里放一个 <c>private static readonly ILogger Log = AppLog.For("SSH");</c>
/// (静态类、视图模型这类不经 DI 构造的地方都能用);经 DI 构造的服务直接要 <see cref="ILogger{TCategoryName}" />,
/// 容器里注册的工厂就是 <see cref="Factory" />。类别名就是日志行里方括号那一段(<c>[SSH]</c>、<c>[Sync]</c>),
/// 它沿用了此前 <c>Trace.WriteLine("[SSH] …")</c> 的前缀,日志里搜得到的东西不变;诊断包的脱敏规则也认它。
/// </para>
/// <para>
/// 日志器可以在任何时候取(静态字段初始化时 Serilog 管道多半还没挂上):它每写一次都转发给当时挂着的
/// <see cref="ILoggerProvider" /> 与 <see cref="ILogSink" />,原封不动保留结构化消息模板、命名属性与作用域,
/// 后端后挂上来照样生效。<b>写日志从不抛异常</b>:提供程序或某个落点出错都吞掉 —— 写日志的地方往往正在处理另一个异常。
/// </para>
/// </remarks>
public static class AppLog
{
    private static readonly ConcurrentDictionary<string, AppLogger> Loggers = new(StringComparer.Ordinal);
    private static readonly Lock Gate = new();
    private static ProviderSlot[] _providers = [];
    private static ILogSink[] _sinks = [DebuggerLogSink.Instance];

    /// <summary>注册进 DI 容器的工厂;<see cref="ILogger{TCategoryName}" /> 的类别取类型名(去掉命名空间)。</summary>
    public static ILoggerFactory Factory { get; } = new AppLoggerFactory();

    /// <summary>当前挂着的日志提供程序(如 <c>SerilogLoggerProvider</c>)。</summary>
    internal static ProviderSlot[] Providers => Volatile.Read(ref _providers);

    /// <summary>当前挂着的轻量落点(调试器输出、测试捕获)。</summary>
    internal static ILogSink[] Sinks => Volatile.Read(ref _sinks);

    /// <summary>取某个类别的日志器;同一个类别总是同一个实例。</summary>
    /// <param name="category">类别,即日志行里方括号那一段(如 <c>SSH</c>、<c>Plugin:velashell.ai</c>)。</param>
    public static ILogger For(string category) => Loggers.GetOrAdd(category, static c => new AppLogger(c));

    /// <summary>以类型名(不含命名空间)为类别取日志器。</summary>
    public static ILogger For<T>() => For(typeof(T).Name);

    /// <summary>
    /// 挂上一个标准的 <see cref="ILoggerProvider" />(原样接收结构化模板、属性与作用域);释放返回值即摘下。
    /// </summary>
    /// <param name="provider">日志提供程序(如 <c>SerilogLoggerProvider</c>)。</param>
    /// <param name="disposeOnRemove">摘下时是否顺带释放 <paramref name="provider" />。</param>
    /// <returns>释放即摘下这个提供程序。</returns>
    public static IDisposable AddProvider(ILoggerProvider provider, bool disposeOnRemove = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var slot = new ProviderSlot(provider, disposeOnRemove);
        lock (Gate)
        {
            _providers = [.. _providers, slot];
        }
        return new ProviderRegistration(slot);
    }

    /// <summary>挂上一个轻量落点(调试器输出、测试捕获);释放返回值即摘下。</summary>
    /// <param name="sink">落点。</param>
    /// <returns>释放即摘下这个落点。</returns>
    public static IDisposable AddSink(ILogSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (Gate)
        {
            _sinks = [.. _sinks, sink];
        }
        return new SinkRegistration(sink);
    }

    private static void RemoveProvider(ProviderSlot slot)
    {
        lock (Gate)
        {
            _providers = [.. _providers.Where(s => !ReferenceEquals(s, slot))];
        }
        slot.DisposeIfOwned();
    }

    private static void RemoveSink(ILogSink sink)
    {
        lock (Gate)
        {
            _sinks = [.. _sinks.Where(s => !ReferenceEquals(s, sink))];
        }
    }

    /// <summary>DI 里的类别是完整类型名;<c>VelaShell.</c> 开头的类型去掉命名空间,日志行里与手写的类别一样短。</summary>
    internal static string ShortenCategory(string category) =>
        category.StartsWith("VelaShell.", StringComparison.Ordinal) && !category.Contains(' ') && !category.Contains(':')
            ? category[(category.LastIndexOf('.') + 1)..]
            : category;

    internal sealed class ProviderSlot(ILoggerProvider provider, bool disposeOnRemove)
    {
        private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);

        public ILogger Get(string category) => _loggers.GetOrAdd(category, provider.CreateLogger);

        public void DisposeIfOwned()
        {
            if (!disposeOnRemove)
            {
                return;
            }
            try
            {
                provider.Dispose();
            }
            catch
            {
                // 关闭日志提供程序出错绝不影响退出路径。
            }
        }
    }

    private sealed class ProviderRegistration(ProviderSlot slot) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                RemoveProvider(slot);
            }
        }
    }

    private sealed class SinkRegistration(ILogSink sink) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                RemoveSink(sink);
            }
        }
    }

    private sealed class AppLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => For(ShortenCategory(categoryName));

        public void AddProvider(ILoggerProvider provider) => AppLog.AddProvider(provider);

        public void Dispose()
        {
        }
    }
}

/// <summary>一条已经格式化好的日志(供调试器输出与测试捕获使用)。</summary>
/// <param name="Timestamp">本地时间。</param>
/// <param name="ThreadId">写日志的托管线程 id。</param>
/// <param name="Level">级别。</param>
/// <param name="Category">类别(日志行里方括号那一段)。</param>
/// <param name="Message">格式化后的正文,不含异常。</param>
/// <param name="Exception">随附的异常;落点把它的全文接在正文下一行。</param>
public readonly record struct LogEntry(DateTime Timestamp, int ThreadId, LogLevel Level, string Category, string Message, Exception? Exception)
{
    /// <summary>
    /// 统一的一行格式:<c>2026-12-01 10:00:00.123 [07] WRN [SSH] 正文</c>,有异常时全文接在下一行。
    /// </summary>
    public string Format() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{ThreadId:D2}] {LevelLabel(Level)} [{Category}] {Message}{(Exception is null ? "" : Environment.NewLine + Exception)}");

    /// <summary>三个字母的级别标签(与 Serilog 的 <c>{Level:u3}</c> 对齐)。</summary>
    public static string LevelLabel(LogLevel level) => level switch
    {
        LogLevel.Trace => "VRB",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "FTL",
        _ => "---",
    };
}

/// <summary>轻量日志落点(调试器输出、测试里的捕获)。实现不得抛异常;抛了也会被吞掉。</summary>
public interface ILogSink
{
    /// <summary>这个类别、这个级别的日志要不要。</summary>
    bool IsEnabled(string category, LogLevel level);

    /// <summary>写一条。</summary>
    void Write(in LogEntry entry);
}

internal sealed class AppLogger(string category) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        AppLog.ProviderSlot[] providers = AppLog.Providers;
        if (providers.Length == 0)
        {
            return null;
        }
        if (providers.Length == 1)
        {
            return TryBeginScope(providers[0], state);
        }
        var scopes = new List<IDisposable>(providers.Length);
        foreach (AppLog.ProviderSlot slot in providers)
        {
            if (TryBeginScope(slot, state) is { } scope)
            {
                scopes.Add(scope);
            }
        }
        return scopes.Count == 0 ? null : new CompositeScope(scopes);
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        if (logLevel == LogLevel.None)
        {
            return false;
        }
        foreach (AppLog.ProviderSlot slot in AppLog.Providers)
        {
            if (ProviderEnabled(slot, logLevel))
            {
                return true;
            }
        }
        foreach (ILogSink sink in AppLog.Sinks)
        {
            if (SinkEnabled(sink, logLevel))
            {
                return true;
            }
        }
        return false;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.None)
        {
            return;
        }
        foreach (AppLog.ProviderSlot slot in AppLog.Providers)
        {
            try
            {
                ILogger target = slot.Get(category);
                if (target.IsEnabled(logLevel))
                {
                    target.Log(logLevel, eventId, state, exception, formatter);
                }
            }
            catch
            {
                // 见 AppLog 的类型注释:写日志绝不影响调用方。
            }
        }
        LogEntry? entry = null;
        foreach (ILogSink sink in AppLog.Sinks)
        {
            if (!SinkEnabled(sink, logLevel))
            {
                continue;
            }
            entry ??= new LogEntry(DateTime.Now, Environment.CurrentManagedThreadId, logLevel, category, Render(state, exception, formatter), exception);
            try
            {
                sink.Write(entry.Value);
            }
            catch
            {
                // 同上。
            }
        }
    }

    private IDisposable? TryBeginScope<TState>(AppLog.ProviderSlot slot, TState state)
        where TState : notnull
    {
        try
        {
            return slot.Get(category).BeginScope(state);
        }
        catch
        {
            return null;
        }
    }

    private bool ProviderEnabled(AppLog.ProviderSlot slot, LogLevel level)
    {
        try
        {
            return slot.Get(category).IsEnabled(level);
        }
        catch
        {
            return false;
        }
    }

    private bool SinkEnabled(ILogSink sink, LogLevel level)
    {
        try
        {
            return sink.IsEnabled(category, level);
        }
        catch
        {
            return false;
        }
    }

    private static string Render<TState>(TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            return formatter(state, exception);
        }
        catch (Exception ex)
        {
            return $"(log message could not be formatted: {ex.GetType().Name}) {state}";
        }
    }

    private sealed class CompositeScope(List<IDisposable> scopes) : IDisposable
    {
        public void Dispose()
        {
            for (int i = scopes.Count - 1; i >= 0; i--)
            {
                try
                {
                    scopes[i].Dispose();
                }
                catch
                {
                }
            }
        }
    }
}

/// <summary>调试器挂着时把日志送进它的输出窗口(此前 <c>Trace</c> 的默认监听器做的就是这件事)。</summary>
internal sealed class DebuggerLogSink : ILogSink
{
    public static readonly DebuggerLogSink Instance = new();

    public bool IsEnabled(string category, LogLevel level) => level >= LogLevel.Debug && Debugger.IsLogging();

    public void Write(in LogEntry entry) => Debugger.Log((int)entry.Level, entry.Category, entry.Format() + Environment.NewLine);
}
