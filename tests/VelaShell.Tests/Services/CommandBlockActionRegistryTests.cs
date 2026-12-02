using VelaShell.Infrastructure.Plugins;
using VelaShell.PluginSdk.Terminal;
using VelaShell.PluginSdk.Logging;
using VelaShell.Services.Plugins;
using VelaShell.Terminal.Semantics;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Services;

/// <summary>
/// 插件命令块动作(SDK 2.2.2)在宿主这边:注册表的顺序与替换、插件终端能力的登记校验与停用撤下、
/// 交给插件的快照与主机描述。
/// </summary>
[TestClass]
public sealed class CommandBlockActionRegistryTests
{
    private static CommandBlockActionDescriptor Action(string id, string title = "交给 AI 分析",
        Func<TerminalCommandBlock, CancellationToken, Task>? execute = null)
        => new(id, title, execute ?? ((_, _) => Task.CompletedTask));

    private static HostTerminal Terminal(string pluginId, CommandBlockActionRegistry? registry, MemoryLog? log = null)
        => new(pluginId, log ?? new MemoryLog(), () => null, new PluginPermissionGate(null, null), registry);

    private static readonly TerminalCommandBlock Block = new("session", "make", "boom", 2);

    [TestMethod]
    public void Registry_KeepsRegistrationOrder_AndReplacingKeepsThePosition()
    {
        var registry = new CommandBlockActionRegistry();
        int changes = 0;
        registry.Changed += () => changes++;

        IDisposable first = registry.Register("a", Action("a.one", "一"), new MemoryLog());
        registry.Register("b", Action("b.two", "二"), new MemoryLog());
        registry.Register("a", Action("a.one", "One") with { FailedTitle = "Why" }, new MemoryLog());

        IReadOnlyList<CommandBlockMenuAction> snapshot = registry.Snapshot();
        Assert.AreSequenceEqual(new[] { "a.one", "b.two" }, snapshot.Select(a => a.Id).ToArray());
        Assert.AreEqual("One", snapshot[0].Title, "同 id 再登记替换文字(换语言),位置不变。");
        Assert.AreEqual("Why", snapshot[0].FailedTitle);
        Assert.AreEqual("a", registry.OwnerOf("a.one"));

        first.Dispose();
        Assert.HasCount(2, registry.Snapshot(), "被替换掉的那份的句柄释放时,不碰后来的登记。");
        Assert.AreEqual(3, changes);
    }

    [TestMethod]
    public void Registry_DisposingAnIdenticalEarlierRegistration_DoesNotRemoveTheNewerOne()
    {
        // 同一个描述符实例登记两次:按值相等的记录会让旧句柄误删新登记,注册表按引用认。
        var registry = new CommandBlockActionRegistry();
        CommandBlockActionDescriptor action = Action("a.one");
        var log = new MemoryLog();

        IDisposable older = registry.Register("a", action, log);
        IDisposable newer = registry.Register("a", action, log);
        older.Dispose();
        Assert.HasCount(1, registry.Snapshot());

        newer.Dispose();
        newer.Dispose();
        Assert.IsEmpty(registry.Snapshot());
    }

    [TestMethod]
    public async Task Registry_Invoke_HandsTheBlockToTheOwner_OffTheCallingThread_AndLogsFailures()
    {
        var registry = new CommandBlockActionRegistry();
        var received = new TaskCompletionSource<TerminalCommandBlock>(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new MemoryLog();
        registry.Register("a", Action("a.ok", execute: (block, _) =>
        {
            received.TrySetResult(block);
            return Task.CompletedTask;
        }), log);
        registry.Register("a", Action("a.boom", execute: (_, _) => throw new InvalidOperationException("kaput")), log);

        Assert.IsTrue(registry.Invoke("a.ok", Block));
        Assert.AreSame(Block, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsTrue(registry.Invoke("a.boom", Block));
        for (int i = 0; i < 100 && !log.Messages.Any(m => m.Contains("a.boom", StringComparison.Ordinal)); i++)
        {
            await Task.Delay(20);
        }
        Assert.IsTrue(log.Messages.Any(m => m.Contains("a.boom", StringComparison.Ordinal)), "插件的异常记进它自己的日志,不冒到宿主。");

        Assert.IsFalse(registry.Invoke("a.gone", Block), "插件刚停用、动作已撤:不交。");
    }

    [TestMethod]
    [DataRow("other.plugin.ask")]
    [DataRow("velashell.ai")]
    [DataRow("velashell.ai.")]
    [DataRow("velashell.aix.ask")]
    public void HostTerminal_RejectsIdsThatAreNotThePluginsOwn(string id)
    {
        var registry = new CommandBlockActionRegistry();
        using HostTerminal terminal = Terminal("velashell.ai", registry);

        Assert.ThrowsExactly<ArgumentException>(() => terminal.RegisterCommandBlockAction(Action(id)));
        Assert.IsEmpty(registry.Snapshot());
    }

    [TestMethod]
    public void HostTerminal_RejectsAnEmptyTitle()
    {
        var registry = new CommandBlockActionRegistry();
        using HostTerminal terminal = Terminal("velashell.ai", registry);

        Assert.Throws<ArgumentException>(() => terminal.RegisterCommandBlockAction(Action("velashell.ai.ask", "  ")));
        Assert.IsEmpty(registry.Snapshot());
    }

    [TestMethod]
    public void HostTerminal_WithoutARegistry_DoesNotAdvertiseSupport()
    {
        using HostTerminal terminal = Terminal("velashell.ai", registry: null);

        Assert.IsFalse(terminal.SupportsCommandBlockActions);
        Assert.ThrowsExactly<NotSupportedException>(() => terminal.RegisterCommandBlockAction(Action("velashell.ai.ask")));
    }

    [TestMethod]
    public void HostTerminal_Dispose_RemovesEverythingThePluginRegistered_AndOnlyThat()
    {
        var registry = new CommandBlockActionRegistry();
        HostTerminal ai = Terminal("velashell.ai", registry);
        using HostTerminal other = Terminal("acme.notes", registry);
        Assert.IsTrue(ai.SupportsCommandBlockActions);

        ai.RegisterCommandBlockAction(Action("velashell.ai.ask"));
        ai.RegisterCommandBlockAction(Action("velashell.ai.ask", "Ask AI"));   // 换语言重登记
        other.RegisterCommandBlockAction(Action("acme.notes.save", "存进笔记"));

        ai.Dispose();

        Assert.AreSequenceEqual(new[] { "acme.notes.save" }, registry.Snapshot().Select(a => a.Id).ToArray());
        Assert.ThrowsExactly<ObjectDisposedException>(() => ai.RegisterCommandBlockAction(Action("velashell.ai.ask")),
            "停用之后迟到的登记不该再挂上去。");
    }

    [TestMethod]
    public void ToPluginBlock_CopiesTheSnapshot_AndDropsABlankDirectory()
    {
        Guid session = Guid.NewGuid();
        var snapshot = new CommandBlockSnapshot("make", new CommandOutput("boom", 1, 12, true), 2);

        TerminalCommandBlock block = MainWindowViewModel.ToPluginBlock(session, snapshot, "root@web-1", " ");

        Assert.AreEqual(session.ToString(), block.SessionId);
        Assert.AreEqual("make", block.Command);
        Assert.AreEqual("boom", block.Output);
        Assert.AreEqual(2, block.ExitCode);
        Assert.AreEqual(12, block.OmittedLines);
        Assert.IsTrue(block.HadHiddenText);
        Assert.AreEqual("root@web-1", block.Host);
        Assert.IsNull(block.WorkingDirectory);
        Assert.IsTrue(Guid.TryParse(block.SessionId, out _), "插件拿它调终端能力时,宿主按 Guid 解析。");
    }

    [TestMethod]
    [DataRow("root", "web-1", 22, null, "root@web-1")]
    [DataRow("root", "web-1", 2222, null, "root@web-1:2222")]
    [DataRow(null, "web-1", 0, null, "web-1")]
    [DataRow(null, null, 22, "pwsh", "local: pwsh")]
    [DataRow(null, " ", 22, null, null)]
    public void DescribeHost_IsForDisplayOnly(string? user, string? host, int port, string? shell, string? expected)
        => Assert.AreEqual(expected, MainWindowViewModel.DescribeHost(user, host, port, shell));
}

/// <summary>收集插件日志的最小替身(本测试工程不引 SDK 的测试包)。</summary>
internal sealed class MemoryLog : IPluginLogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public void Write(PluginLogLevel level, string message, Exception? exception = null) => _messages.Enqueue(message);
}
