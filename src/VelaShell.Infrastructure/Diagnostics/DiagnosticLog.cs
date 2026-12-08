using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using VelaShell.Core.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace VelaShell.Infrastructure.Diagnostics;

/// <summary>
/// 应用级诊断日志:用 Serilog 把统一日志(<see cref="AppLog" />)按类别落进 <c>~/.velashell/logs</c>,并单独记录未处理异常。
/// </summary>
/// <remarks>
/// <para>
/// 调用点一律只认 <see cref="ILogger" />(经 <see cref="AppLog" /> 或 DI 注入的 <c>ILogger&lt;T&gt;</c>);
/// Serilog 只在本类里装配落盘管道 —— 保留结构化消息模板、命名属性与作用域,同时不让第三方日志类型散进业务代码。
/// </para>
/// <para>
/// 同一个目录里按类别(<c>SourceContext</c>)分三份子管道,均开 <c>shared: true</c>(第二个进程在单实例互斥锁前写启动失败或转发结果时不会撞文件锁,
/// 导出诊断包共享读也畅通无阻):
/// <list type="bullet">
/// <item><description>诊断日志 <c>velashell-yyyyMMdd.log</c>:除 <see cref="RemoteEditCategory" /> 以外的全部类别,每天上限 64 MB,诊断包默认收它。</description></item>
/// <item><description>外部编辑日志 <c>remote-edit-yyyyMMdd.log</c>:只收 <see cref="RemoteEditCategory" />,每天上限 1 MB;里面满是本机与远端文件路径,只在导出框里勾上了才进诊断包。</description></item>
/// <item><description>启动失败记录 <c>startup.log</c>:只收 <see cref="StartupFailureCategory" />(同时也会进诊断日志)。</description></item>
/// </list>
/// 仍走 <see cref="Trace" /> 的第三方库输出经 <see cref="TraceToLogListener" /> 转进类别 <c>Trace</c>。未处理异常另写一份 <c>crash-*.txt</c>,下次启动由消息中心提示。
/// </para>
/// <para>
/// 默认只落 Information 及以上。环境变量 <c>VELASHELL_LOG_LEVEL</c>(<c>Debug</c> / <c>Trace</c> / <c>Verbose</c> / <c>Warning</c> …)改诊断日志门槛;
/// <c>VELASHELL_SUGGEST_DIAG=1</c> 用 Serilog 的 <c>MinimumLevel.Override</c> 只给命令补全(类别 <see cref="SuggestCategory" />)放开 Debug。
/// </para>
/// <para>全部方法都不抛异常:诊断设施自己把应用带崩是最糟糕的结局。</para>
/// </remarks>
public static class DiagnosticLog
{
    /// <summary>外部编辑会话的类别;单独落 <c>remote-edit-yyyyMMdd.log</c>,不进诊断日志。</summary>
    public const string RemoteEditCategory = "RemoteEdit";

    /// <summary>启动 / 单实例转发失败的类别;另落一份 <c>startup.log</c>。</summary>
    public const string StartupFailureCategory = "StartupFailure";

    /// <summary>命令补全链路的诊断类别(Debug 级,<c>VELASHELL_SUGGEST_DIAG=1</c> 时落盘)。</summary>
    public const string SuggestCategory = "Suggest";

    /// <summary>改诊断日志门槛的环境变量。</summary>
    public const string LevelEnvironmentVariable = "VELASHELL_LOG_LEVEL";

    /// <summary>诊断日志一天的体积上限(64 MB)。</summary>
    public const long DefaultMainMaxBytesPerDay = 64L * 1024 * 1024;

    /// <summary>外部编辑日志一天的体积上限(1 MB)。</summary>
    public const long DefaultRemoteEditMaxBytesPerDay = 1024 * 1024;

    /// <summary>
    /// 落盘行模板:<c>2026-12-01 10:00:00.123 [07] WRN [SSH] 正文</c>,有异常时全文接在下一行。
    /// <c>{Message:lj}</c> 的 <c>l</c> 去掉字符串参数两侧的引号 —— 否则 <c>[SSH] root@db1:22 closed</c> 会变成带引号的字面量,破坏诊断包的脱敏匹配。
    /// </summary>
    internal const string OutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{ThreadId}] {Level:u3} [{SourceContext}] {Message:lj}{NewLine}{Exception}";

    private const string LogPrefix = "velashell-";
    private const string CrashPrefix = "crash-";
    private const string SeenMarkerName = "crash.seen";
    private const string StartupLogName = "startup.log";
    private const long StartupMaxBytes = 4L * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly ILogger StartupLog = AppLog.For("Startup");
    private static readonly ILogger StartupFailureLog = AppLog.For(StartupFailureCategory);
    private static readonly ILogger SelfLog = AppLog.For("DiagnosticLog");
    private static readonly ILogger CrashLog = AppLog.For("Crash");
    private static readonly Lock Gate = new();

    private static IDisposable? _registration;
    private static TraceToLogListener? _traceListener;

    /// <summary>日志目录;尚未初始化时为 null。</summary>
    public static string? Directory { get; private set; }

    /// <summary>
    /// 初始化诊断日志:建目录、装配 Serilog 管道挂进 <see cref="AppLog" />、挂 <c>Trace</c> 兜底、写一行启动横幅,并在后台清理过期文件。
    /// 重复调用只有第一次生效。
    /// </summary>
    /// <param name="logsDirectory">日志目录(<c>VelaShellStoragePaths.LogsDirectory</c>)。</param>
    /// <param name="retainDays">日志保留天数,超过即删。</param>
    public static void Initialize(string logsDirectory, int retainDays = 7)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
        {
            return;
        }
        lock (Gate)
        {
            if (_registration is not null)
            {
                return;
            }
            try
            {
                System.IO.Directory.CreateDirectory(logsDirectory);
                bool suggestDebug = Environment.GetEnvironmentVariable("VELASHELL_SUGGEST_DIAG") == "1";
                SerilogPipeline pipeline = CreatePipeline(logsDirectory, ResolveLevel(), suggestDebug, retainDays);
                Log.Logger = pipeline.Logger;
                _registration = AppLog.AddProvider(pipeline.Provider, disposeOnRemove: true);
                _traceListener = new TraceToLogListener();
                Trace.Listeners.Add(_traceListener);
                Directory = logsDirectory;
            }
            catch
            {
                // 目录建不出来(只读介质 / 受限环境)就当没有日志,绝不能挡住启动。
                Directory = null;
                _registration = null;
                _traceListener = null;
                return;
            }
        }
        if (StartupLog.IsEnabled(LogLevel.Information))
        {
            StartupLog.LogInformation("VelaShell {Version} pid={ProcessId} os={Os} arch={Arch}",
                Version(), Environment.ProcessId, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture);
        }

        // 清理是目录枚举 + 删除(含崩溃记录与旧文件),属于 IO:放后台,不占启动路径。
        _ = Task.Run(() => Prune(logsDirectory, retainDays));
    }

    /// <summary>进程退出时刷盘并释放 Serilog 文件句柄(幂等)。</summary>
    public static void CloseAndFlush()
    {
        IDisposable? registration;
        TraceToLogListener? listener;
        lock (Gate)
        {
            registration = _registration;
            _registration = null;
            listener = _traceListener;
            _traceListener = null;
        }
        try
        {
            if (listener is not null)
            {
                Trace.Listeners.Remove(listener);
            }
            registration?.Dispose();
            Log.CloseAndFlush();
        }
        catch
        {
            // 退出路径绝不因日志收尾抛异常。
        }
    }

    /// <summary>记录启动或单实例转发失败(诊断日志与 <c>startup.log</c> 各一份);失败时静默,不影响启动。</summary>
    public static void WriteStartupFailure(string message, Exception? exception = null) =>
        StartupFailureLog.LogError(exception, "{Message}", message);

    /// <summary>
    /// 装配一套指向 <paramref name="logsDirectory" /> 的 Serilog 管道(供 <see cref="Initialize" /> 与单元测试共用)。
    /// 释放返回的 <see cref="SerilogPipeline" /> 即刷盘并关闭三个文件子管道。
    /// </summary>
    internal static SerilogPipeline CreatePipeline(
        string logsDirectory,
        LogEventLevel minimumLevel = LogEventLevel.Information,
        bool suggestDebug = false,
        int retainDays = 7,
        long mainMaxBytes = DefaultMainMaxBytesPerDay,
        long remoteEditMaxBytes = DefaultRemoteEditMaxBytesPerDay)
    {
        int retainedFiles = Math.Max(1, retainDays);
        LoggerConfiguration config = new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .Enrich.With<ContextEnricher>();

        if (suggestDebug && minimumLevel > LogEventLevel.Debug)
        {
            config.MinimumLevel.Override(SuggestCategory, LogEventLevel.Debug);
        }
        if (minimumLevel > LogEventLevel.Information)
        {
            // 外部编辑日志常开,不受主日志门槛收紧的影响;主日志子管道自己排除了 RemoteEdit。
            config.MinimumLevel.Override(RemoteEditCategory, LogEventLevel.Information);
        }
        if (minimumLevel > LogEventLevel.Error)
        {
            config.MinimumLevel.Override(StartupFailureCategory, LogEventLevel.Error);
        }

        // 三个子管道均开 shared: true —— 第二个进程在单实例互斥锁之前写启动失败/转发结果时不会撞文件锁,导出诊断包也能并行共享读。
        config
            .WriteTo.Logger(sub => sub
                .Filter.ByExcluding(static e => IsCategory(e, RemoteEditCategory))
                .WriteTo.File(
                    Path.Combine(logsDirectory, "velashell-.log"),
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: mainMaxBytes,
                    rollOnFileSizeLimit: false,
                    retainedFileCountLimit: retainedFiles,
                    shared: true,
                    encoding: Utf8NoBom,
                    outputTemplate: OutputTemplate))
            .WriteTo.Logger(sub => sub
                .Filter.ByIncludingOnly(static e => IsCategory(e, RemoteEditCategory))
                .WriteTo.File(
                    Path.Combine(logsDirectory, "remote-edit-.log"),
                    restrictedToMinimumLevel: LogEventLevel.Information,
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: remoteEditMaxBytes,
                    rollOnFileSizeLimit: false,
                    retainedFileCountLimit: retainedFiles,
                    shared: true,
                    encoding: Utf8NoBom,
                    outputTemplate: OutputTemplate))
            .WriteTo.Logger(sub => sub
                .Filter.ByIncludingOnly(static e => IsCategory(e, StartupFailureCategory))
                .WriteTo.File(
                    Path.Combine(logsDirectory, StartupLogName),
                    restrictedToMinimumLevel: LogEventLevel.Information,
                    fileSizeLimitBytes: StartupMaxBytes,
                    rollOnFileSizeLimit: false,
                    shared: true,
                    encoding: Utf8NoBom,
                    outputTemplate: OutputTemplate));

        Logger logger = config.CreateLogger();
        return new SerilogPipeline(logger, new SerilogLoggerProvider(logger, dispose: true));
    }

    /// <summary>诊断日志的门槛:默认 Information,<c>VELASHELL_LOG_LEVEL</c> 既认 .NET 的 <see cref="LogLevel" /> 名也认 Serilog 的 <see cref="LogEventLevel" /> 名。</summary>
    internal static LogEventLevel ResolveLevel(string? value = null)
    {
        string? raw = (value ?? Environment.GetEnvironmentVariable(LevelEnvironmentVariable))?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return LogEventLevel.Information;
        }
        if (Enum.TryParse(raw, ignoreCase: true, out LogEventLevel serilogLevel))
        {
            return serilogLevel;
        }
        if (Enum.TryParse(raw, ignoreCase: true, out LogLevel melLevel) && melLevel != LogLevel.None)
        {
            return melLevel switch
            {
                LogLevel.Trace => LogEventLevel.Verbose,
                LogLevel.Debug => LogEventLevel.Debug,
                LogLevel.Information => LogEventLevel.Information,
                LogLevel.Warning => LogEventLevel.Warning,
                LogLevel.Error => LogEventLevel.Error,
                LogLevel.Critical => LogEventLevel.Fatal,
                _ => LogEventLevel.Information,
            };
        }
        return LogEventLevel.Information;
    }

    /// <summary>
    /// 写一份崩溃记录。文件名带秒级时间戳,内容是类别 + 时间 + 异常全文。
    /// </summary>
    /// <param name="kind">崩溃类别(如 <c>UnhandledException</c>)。</param>
    /// <param name="detail">异常对象或其它可 <c>ToString</c> 的现场信息。</param>
    /// <returns>写出的文件路径;未初始化或写失败时为 null。</returns>
    public static string? WriteCrash(string kind, object? detail)
    {
        if (Directory is not { } directory)
        {
            return null;
        }
        try
        {
            string path = Path.Combine(
                directory,
                string.Create(CultureInfo.InvariantCulture, $"{CrashPrefix}{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt"));
            File.WriteAllText(
                path,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{kind}{Environment.NewLine}{DateTime.Now:O}{Environment.NewLine}VelaShell {Version()}{Environment.NewLine}{Environment.NewLine}{detail}{Environment.NewLine}"));
            CrashLog.LogError("{Kind}: written to {Path}", kind, path);
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 取出一份"上次运行留下、且还没提示过"的崩溃记录;取走即标记为已看,不会重复提示。
    /// </summary>
    /// <param name="path">最新的未提示崩溃文件路径。</param>
    /// <returns>存在未提示的崩溃记录时为 true。</returns>
    public static bool TryTakeUnseenCrash(out string path)
    {
        path = "";
        if (Directory is not { } directory)
        {
            return false;
        }
        try
        {
            string marker = Path.Combine(directory, SeenMarkerName);
            DateTime seenUpTo = File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : DateTime.MinValue;

            FileInfo? newest = null;
            foreach (string file in System.IO.Directory.EnumerateFiles(directory, CrashPrefix + "*.txt"))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc > seenUpTo && (newest is null || info.LastWriteTimeUtc > newest.LastWriteTimeUtc))
                {
                    newest = info;
                }
            }
            if (newest is null)
            {
                return false;
            }
            // 标记文件的写入时间就是"看到哪儿了"的水位线。
            File.WriteAllText(marker, newest.Name);
            path = newest.FullName;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>用系统文件管理器打开日志目录。目录不存在或平台不支持时静默返回 false。</summary>
    /// <returns>是否成功发起打开。</returns>
    public static bool OpenLogsDirectory()
    {
        if (Directory is not { } directory || !System.IO.Directory.Exists(directory))
        {
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            SelfLog.LogWarning("打开日志目录失败:{Error}", ex.Message);
            return false;
        }
    }

    /// <summary>删除超过保留期的日志与崩溃文件。</summary>
    internal static void Prune(string directory, int retainDays)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, retainDays));
            foreach (string file in System.IO.Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(file);
                bool ours = name.StartsWith(LogPrefix, StringComparison.Ordinal)
                            || name.StartsWith(CrashPrefix, StringComparison.Ordinal)
                            || name.StartsWith("remote-edit-", StringComparison.Ordinal)
                            || name.Equals("remote-edit.log", StringComparison.Ordinal)
                            || name.StartsWith("vcxsrv-", StringComparison.Ordinal)
                            || name.Equals("vcxsrv.log", StringComparison.Ordinal)
                            || name.Equals(StartupLogName, StringComparison.Ordinal);
                if (ours && File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // 清理失败无关紧要:下次启动再试。
        }
    }

    private static bool IsCategory(LogEvent logEvent, string expected) =>
        logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out LogEventPropertyValue? value)
        && value is ScalarValue { Value: string s }
        && string.Equals(s, expected, StringComparison.Ordinal);

    private static string Version() =>
        typeof(DiagnosticLog).Assembly.GetName().Version?.ToString() ?? "unknown";

    internal sealed record SerilogPipeline(Logger Logger, SerilogLoggerProvider Provider) : IDisposable
    {
        public void Dispose() => Provider.Dispose();
    }

    /// <summary>补齐托管线程号(两位数字)与缺省类别,免得为这十行代码再引一个 Enricher 包。</summary>
    private sealed class ContextEnricher : ILogEventEnricher
    {
        private static readonly LogEventProperty DefaultContext = new(Constants.SourceContextPropertyName, new ScalarValue("VelaShell"));
        private static readonly LogEventProperty[] CachedThreads =
            [.. Enumerable.Range(0, 64).Select(id => new LogEventProperty("ThreadId", new ScalarValue(id.ToString("D2", CultureInfo.InvariantCulture))))];

        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            int id = Environment.CurrentManagedThreadId;
            LogEventProperty thread = (uint)id < (uint)CachedThreads.Length
                ? CachedThreads[id]
                : new LogEventProperty("ThreadId", new ScalarValue(id.ToString("D2", CultureInfo.InvariantCulture)));
            logEvent.AddPropertyIfAbsent(thread);
            logEvent.AddPropertyIfAbsent(DefaultContext);
        }
    }
}
