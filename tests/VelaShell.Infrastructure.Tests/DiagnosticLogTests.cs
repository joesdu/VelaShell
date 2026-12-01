using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using VelaShell.Core.Logging;
using VelaShell.Infrastructure.Diagnostics;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// 诊断日志(<see cref="DiagnosticLog" /> 的 Serilog 管道与 <see cref="AppLog" />)的行为契约。
/// </summary>
/// <remarks>
/// <see cref="DiagnosticLog.Initialize" /> 是进程级单例,这里用同一个管道工厂
/// <see cref="DiagnosticLog.CreatePipeline" /> 对着临时目录做端到端验证:文件名、行格式、与脱敏规则的兼容、
/// 按类别分流、级别覆盖、每日体积上限、多实例共享写、在线导出诊断包,以及保留期清理。
/// </remarks>
[TestClass]
[DoNotParallelize]
public sealed partial class DiagnosticLogTests : IDisposable
{
    private readonly string _directory;

    public DiagnosticLogTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"velashell_serilog_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[\d{2,}\] WRN \[SerilogTest\] disk C: is 97% full$")]
    private static partial Regex ExpectedLineShape();

    [TestMethod]
    public void Pipeline_FormatsLineWithTimestampThreadLevelCategory_AndUnquotedStrings()
    {
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            AppLog.For("SerilogTest").LogWarning("disk {Disk} is {Percent:F0}% full", "C:", 97.4);
        }

        string path = Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log");
        Assert.IsTrue(File.Exists(path), "Serilog 应当按 velashell-yyyyMMdd.log 命名当天的主日志。");
        string[] lines = File.ReadAllLines(path);
        string line = lines.Single(l => l.Contains("[SerilogTest]", StringComparison.Ordinal));
        Assert.IsTrue(ExpectedLineShape().IsMatch(line), $"行格式不对(注意字符串参数不能被加上引号):{line}");
    }

    [TestMethod]
    public void Pipeline_PutsTheExceptionOnTheFollowingLines()
    {
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            AppLog.For("SerilogErrTest").LogError(new InvalidOperationException("inner detail"), "boom on {Host}", "node-1");
        }

        string text = File.ReadAllText(Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log"));
        Assert.Contains("ERR [SerilogErrTest] boom on node-1", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: inner detail", text, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Pipeline_SshDisconnectLine_MatchesDiagnosticRedactor()
    {
        // {Message:lj} 去掉字符串参数两侧引号的回归守门:一旦少了 l,root@db1:22 被套上引号,脱敏正则就会漏遮主机与用户名。
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            AppLog.For("SSH").LogInformation("{Line}",
                "alice@old-bastion:2222 closed (connected since 2026-12-01 09:00:00 +08:00): closed locally");
        }

        string raw = File.ReadAllText(Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log"));
        var redactor = new DiagnosticRedactor([], [], null, null, null);
        string redacted = redactor.Redact(raw);
        Assert.DoesNotContain("alice", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("old-bastion", redacted, StringComparison.Ordinal);
        Assert.Contains("[SSH] <user-1>@<host-1>:2222 closed", redacted, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Pipeline_IsolatesRemoteEditIntoItsOwnDailyFile_EvenWhenMainThresholdIsWarning()
    {
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory, minimumLevel: LogEventLevel.Warning))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            AppLog.For(DiagnosticLog.RemoteEditCategory).LogInformation("[open] new {Remote} -> {Local}", "/etc/nginx.conf", @"C:\tmp\nginx.conf");
            AppLog.For("SSH").LogInformation("ordinary info below warning threshold");
            AppLog.For("SSH").LogWarning("ssh warning kept");
        }

        string mainPath = Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log");
        string remoteEditPath = Path.Combine(_directory, $"remote-edit-{DateTime.Now:yyyyMMdd}.log");
        Assert.IsTrue(File.Exists(remoteEditPath), "外部编辑日志应落进 remote-edit-yyyyMMdd.log。");
        string remoteText = File.ReadAllText(remoteEditPath);
        Assert.Contains("[RemoteEdit] [open] new /etc/nginx.conf -> C:\\tmp\\nginx.conf", remoteText, StringComparison.Ordinal);

        string mainText = File.ReadAllText(mainPath);
        Assert.DoesNotContain("nginx.conf", mainText, StringComparison.Ordinal, "外部编辑日志满是路径,绝不能混进诊断包默认收的主日志");
        Assert.DoesNotContain("ordinary info below warning threshold", mainText, StringComparison.Ordinal);
        Assert.Contains("ssh warning kept", mainText, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Pipeline_WritesStartupFailureToBothStartupLogAndMainLog()
    {
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            DiagnosticLog.WriteStartupFailure("Forwarding launch to the running instance failed.", new IOException("pipe busy"));
        }

        string startupPath = Path.Combine(_directory, "startup.log");
        string mainPath = Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log");
        Assert.IsTrue(File.Exists(startupPath), "startup.log 应当以固定文件名创建。");
        foreach (string path in new[] { startupPath, mainPath })
        {
            string content = File.ReadAllText(path);
            Assert.Contains("ERR [StartupFailure] Forwarding launch to the running instance failed.", content, StringComparison.Ordinal);
            Assert.Contains("System.IO.IOException: pipe busy", content, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void Pipeline_SuggestDiagOverride_EnablesDebugOnlyForSuggestCategory()
    {
        ILogger suggest = AppLog.For(DiagnosticLog.SuggestCategory);
        ILogger other = AppLog.For("OtherCategoryForLevelTest");

        using (DiagnosticLog.SerilogPipeline off = DiagnosticLog.CreatePipeline(_directory, suggestDebug: false))
        using (AppLog.AddProvider(off.Provider))
        {
            Assert.IsFalse(suggest.IsEnabled(LogLevel.Debug), "默认关闭时每键热路径的 IsEnabled(Debug) 必须为 false");
            Assert.IsFalse(other.IsEnabled(LogLevel.Debug));
        }

        using (DiagnosticLog.SerilogPipeline on = DiagnosticLog.CreatePipeline(_directory, suggestDebug: true))
        using (AppLog.AddProvider(on.Provider))
        {
            Assert.IsTrue(suggest.IsEnabled(LogLevel.Debug), "开了补全诊断后 Suggest 的 Debug 放行");
            Assert.IsFalse(other.IsEnabled(LogLevel.Debug), "其它类别的 Debug 仍然拦住");
            suggest.LogDebug("[changed] input={Input}", "ls");
            other.LogDebug("other debug must be dropped");
        }

        string text = File.ReadAllText(Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log"));
        Assert.Contains("DBG [Suggest] [changed] input=ls", text, StringComparison.Ordinal);
        Assert.DoesNotContain("other debug must be dropped", text, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Pipeline_StopsAtTheDailyCap_WithoutRollingExtraFiles()
    {
        using (DiagnosticLog.SerilogPipeline pipeline = DiagnosticLog.CreatePipeline(_directory, mainMaxBytes: 600))
        using (AppLog.AddProvider(pipeline.Provider))
        {
            for (int i = 0; i < 100; i++)
            {
                AppLog.For("FloodTest").LogWarning("line {Index:D3} — something is flooding the log", i);
            }
        }

        string[] files = Directory.GetFiles(_directory, "velashell-*.log");
        Assert.HasCount(1, files, "到了当天上限直接停写,不拆出一堆 _001.log");
        // SharedFileSink 在当前长度小于上限时完整写出那一条(避免截成半行),之后全部丢弃:100 行原本近 9 KB,实际停在跨过上限的那一行。
        long sizeAfterFirstRun = new FileInfo(files[0]).Length;
        Assert.IsLessThan(900L, sizeAfterFirstRun);
        Assert.IsLessThan(12, File.ReadAllLines(files[0]).Length);

        using (DiagnosticLog.SerilogPipeline again = DiagnosticLog.CreatePipeline(_directory, mainMaxBytes: 600))
        using (AppLog.AddProvider(again.Provider))
        {
            AppLog.For("FloodTest").LogWarning("after restart");
        }
        Assert.AreEqual(sizeAfterFirstRun, new FileInfo(files[0]).Length, "重启后额度按当天文件已有大小继续算");
    }

    [TestMethod]
    public async Task Pipeline_SharedMode_AllowsSecondInstanceWrite_AndLiveDiagnosticBundleExport()
    {
        // 真实场景:主实例正开着管道持有当天日志,第二个进程在单实例互斥锁之前写一条启动失败,随后用户在关于页导出诊断包。
        using DiagnosticLog.SerilogPipeline first = DiagnosticLog.CreatePipeline(_directory);
        using IDisposable reg1 = AppLog.AddProvider(first.Provider);
        AppLog.For("SSH").LogInformation("{Line}", "bob@prod.example.com:22 closed (connected since 2026-12-01 09:00:00 +08:00): closed locally");

        using (DiagnosticLog.SerilogPipeline second = DiagnosticLog.CreatePipeline(_directory))
        {
            ILogger secondStartup = second.Provider.CreateLogger(DiagnosticLog.StartupFailureCategory);
            secondStartup.LogError("--newwin was refused because its data root is already in use.");
        }

        string zipPath = Path.Combine(_directory, "bundle.zip");
        DiagnosticBundleResult result = await DiagnosticBundle.WriteAsync(
            zipPath,
            new DiagnosticBundleRequest("1.9.3", _directory, [], new DiagnosticRedactor([], [], null, null, null)));

        Assert.AreEqual(1, result.LogFiles);
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry? entry = zip.GetEntry($"logs/velashell-{DateTime.Now:yyyyMMdd}.log");
        Assert.IsNotNull(entry);
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        string bundled = await reader.ReadToEndAsync();
        Assert.Contains("--newwin was refused", bundled, StringComparison.Ordinal, "第二个进程在主进程持锁期间写的行也落进来了");
        Assert.DoesNotContain("bob", bundled, StringComparison.Ordinal, "在线读取的主日志照样经过脱敏");
        Assert.DoesNotContain("prod.example.com", bundled, StringComparison.Ordinal);
    }

    [TestMethod]
    public void AppLog_PreservesStructuredPropertiesAndScopesForProviders()
    {
        var probe = new StructuredProbeProvider();
        using (AppLog.AddProvider(probe))
        {
            ILogger logger = AppLog.For("StructProbe");
            using (logger.BeginScope("req-42"))
            {
                logger.LogInformation("Connected to {Host}:{Port}", "10.0.0.1", 22);
            }
        }

        Assert.AreEqual("req-42", probe.LastScope);
        Assert.Contains(new KeyValuePair<string, object?>("Host", "10.0.0.1"), probe.LastProperties);
        Assert.Contains(new KeyValuePair<string, object?>("Port", 22), probe.LastProperties);
    }

    [TestMethod]
    public void AppLog_LoggerFromDi_UsesTheShortTypeNameAsCategory()
    {
        using var capture = new LogCapture(nameof(DiagnosticLogTests));

        ILogger<DiagnosticLogTests> logger = new Logger<DiagnosticLogTests>(AppLog.Factory);
        logger.LogInformation("from di");

        Assert.Contains($"[{nameof(DiagnosticLogTests)}] from di", capture.Lines);
    }

    [TestMethod]
    public void AppLog_SwallowsThrowingProvidersAndSinks()
    {
        using var capture = new LogCapture("throwing-test");
        using (AppLog.AddProvider(new ThrowingProvider()))
        using (AppLog.AddSink(new ThrowingSink()))
        {
            AppLog.For("throwing-test").LogWarning("still delivered");
        }

        Assert.Contains("[throwing-test] still delivered", capture.Lines, "提供程序或落点出错不影响其他落点,也不抛给调用方");
    }

    [TestMethod]
    public void TraceBridge_ForwardsWholeLinesIntoTheUnifiedLog()
    {
        using var capture = new LogCapture("Trace");
        var bridge = new TraceToLogListener();

        bridge.Write("part-one ");
        bridge.Write("part-two");
        bridge.WriteLine(" end");

        Assert.Contains("[Trace] part-one part-two end", capture.Lines);
    }

    [TestMethod]
    public void ResolveLevel_DefaultsToInformation_AndAcceptsBothMelAndSerilogNames()
    {
        Assert.AreEqual(LogEventLevel.Information, DiagnosticLog.ResolveLevel(""));
        Assert.AreEqual(LogEventLevel.Information, DiagnosticLog.ResolveLevel("bogus"));
        Assert.AreEqual(LogEventLevel.Information, DiagnosticLog.ResolveLevel("None"), "None 会把诊断日志整个关掉,忽略回退默认");
        Assert.AreEqual(LogEventLevel.Debug, DiagnosticLog.ResolveLevel("debug"));
        Assert.AreEqual(LogEventLevel.Verbose, DiagnosticLog.ResolveLevel("Trace"));
        Assert.AreEqual(LogEventLevel.Verbose, DiagnosticLog.ResolveLevel("Verbose"));
        Assert.AreEqual(LogEventLevel.Warning, DiagnosticLog.ResolveLevel("Warning"));
        Assert.AreEqual(LogEventLevel.Fatal, DiagnosticLog.ResolveLevel("Critical"));
        Assert.AreEqual(LogEventLevel.Fatal, DiagnosticLog.ResolveLevel("Fatal"));
    }

    [TestMethod]
    public void Prune_DeletesFilesOlderThanTheRetentionWindow()
    {
        string stale = Path.Combine(_directory, "velashell-20200101.log");
        string fresh = Path.Combine(_directory, $"velashell-{DateTime.Now:yyyyMMdd}.log");
        string foreign = Path.Combine(_directory, "someone-elses.txt");
        File.WriteAllText(stale, "old");
        File.WriteAllText(fresh, "new");
        File.WriteAllText(foreign, "not ours");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-30));

        DiagnosticLog.Prune(_directory, retainDays: 7);

        Assert.IsFalse(File.Exists(stale), "超过保留期的日志应被删除。");
        Assert.IsTrue(File.Exists(fresh), "当天的日志不该被删。");
        Assert.IsTrue(File.Exists(foreign), "不是我们写的文件一律不碰。");
    }

    [TestMethod]
    public void Prune_AlsoSweepsOldCrashReportsAndRemoteEditLogs()
    {
        string crash = Path.Combine(_directory, "crash-20200101-000000-000.txt");
        string remoteEdit = Path.Combine(_directory, "remote-edit-20200101.log");
        File.WriteAllText(crash, "boom");
        File.WriteAllText(remoteEdit, "old edit");
        File.SetLastWriteTimeUtc(crash, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(remoteEdit, DateTime.UtcNow.AddDays(-30));

        DiagnosticLog.Prune(_directory, retainDays: 7);

        Assert.IsFalse(File.Exists(crash));
        Assert.IsFalse(File.Exists(remoteEdit));
    }

    [TestMethod]
    public void Prune_OnAMissingDirectory_DoesNotThrow()
    {
        DiagnosticLog.Prune(Path.Combine(_directory, "nope"), retainDays: 7);

        Assert.IsTrue(Directory.Exists(_directory));
    }

    [TestMethod]
    public void WriteCrash_BeforeInitialize_ReturnsNullInsteadOfThrowing()
    {
        if (DiagnosticLog.Directory is not null)
        {
            Assert.Inconclusive("本进程已初始化过 DiagnosticLog,跳过未初始化路径的断言。");
            return;
        }

        Assert.IsNull(DiagnosticLog.WriteCrash("Test", new InvalidOperationException("boom")));
        Assert.IsFalse(DiagnosticLog.TryTakeUnseenCrash(out _));
        Assert.IsFalse(DiagnosticLog.OpenLogsDirectory());
    }

    private sealed class StructuredProbeProvider : ILoggerProvider, ILogger
    {
        public object? LastScope { get; private set; }

        public List<KeyValuePair<string, object?>> LastProperties { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull
        {
            LastScope = state;
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                LastProperties.AddRange(pairs);
            }
        }

        public void Dispose()
        {
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class ThrowingProvider : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => throw new UnreachableException("scope failure must be swallowed");

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new UnreachableException("provider failure must be swallowed");

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingSink : ILogSink
    {
        public bool IsEnabled(string category, LogLevel level) => true;

        public void Write(in LogEntry entry) => throw new UnreachableException("sink failure must be swallowed");
    }
}
