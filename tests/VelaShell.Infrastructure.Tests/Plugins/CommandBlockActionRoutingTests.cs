using System.IO.Pipes;
using System.Text.Json;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Capabilities;
using VelaShell.Infrastructure.Plugins.Isolated;
using VelaShell.PluginHost;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Terminal;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Infrastructure.Tests.Plugins;

/// <summary>
/// 隔离模式下的终端命令块动作(SDK 2.2.2,<c>terminal/blockAction/*</c>):经真实管道登记、点击回流、
/// 替换与撤下、插件停用时清理,以及宿主不支持时插件进程一条请求都不发。
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class CommandBlockActionRoutingTests
{
    private const string PluginId = "acme.notes";

    [TestMethod]
    public async Task IsolatedPlugin_RegistersThroughThePipe_AndClicksComeBack()
    {
        var terminal = new FakeTerminal();
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(terminal);
        using var router = new PluginCapabilityRouter(context, pair.Host, "token", "1");
        pair.Host.SetRequestHandler(router.HandleRequestAsync);
        pair.Host.SetNotificationHandler(router.HandleNotification);
        HandshakeResponse hello = (await pair.Plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5)))!;
        Assert.IsTrue(hello.SupportsCommandBlockActions, "宿主的终端能力支持,握手就宣告。");

        var proxy = new RpcTerminal(pair.Plugin, new CollectingLogger(), hello.SupportsCommandBlockActions);
        pair.Plugin.SetNotificationHandler((method, payload) =>
        {
            if (method == PluginRpc.TerminalBlockActionInvoke && payload is { } element
                && element.Deserialize<TerminalCommandBlockInvocation>() is { } invocation)
            {
                proxy.OnBlockAction(invocation);
            }
        });
        var received = new TaskCompletionSource<TerminalCommandBlock>(TaskCreationOptions.RunContinuationsAsynchronously);

        IDisposable registration = proxy.RegisterCommandBlockAction(new(PluginId + ".save", "存进笔记", (block, _) =>
        {
            received.TrySetResult(block);
            return Task.CompletedTask;
        })
        { FailedTitle = "存进故障笔记" });

        CommandBlockActionDescriptor onHost = terminal.BlockActions[PluginId + ".save"];
        Assert.AreEqual("存进笔记", onHost.Title);
        Assert.AreEqual("存进故障笔记", onHost.FailedTitle);

        var block = new TerminalCommandBlock("s-1", "make", "boom", 2)
        {
            OmittedLines = 3,
            HadHiddenText = true,
            WorkingDirectory = "/srv",
            Host = "root@web-1"
        };
        await terminal.ClickCommandBlockActionAsync(PluginId + ".save", block);
        TerminalCommandBlock got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(block, got, "字段一个不少地跨过管道。");

        registration.Dispose();
        await WaitUntil(() => !terminal.BlockActions.ContainsKey(PluginId + ".save"));
    }

    [TestMethod]
    public async Task RegisteringAnotherPluginsId_IsRejected_AndNothingStaysOnEitherSide()
    {
        var terminal = new FakeTerminal();
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(terminal);
        using var router = new PluginCapabilityRouter(context, pair.Host, "token", "1");
        pair.Host.SetRequestHandler(router.HandleRequestAsync);
        await pair.Plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5));
        var proxy = new RpcTerminal(pair.Plugin, new CollectingLogger(), supportsCommandBlockActions: true);

        Assert.Throws<Exception>(() => proxy.RegisterCommandBlockAction(
            new("velashell.ai.ask-command-block", "冒充", (_, _) => Task.CompletedTask)));

        Assert.IsEmpty(terminal.BlockActions);
    }

    [TestMethod]
    public async Task RouterDispose_RemovesEverythingThePluginRegistered()
    {
        var terminal = new FakeTerminal();
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(terminal);
        var router = new PluginCapabilityRouter(context, pair.Host, "token", "1");
        pair.Host.SetRequestHandler(router.HandleRequestAsync);
        await pair.Plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5));
        var proxy = new RpcTerminal(pair.Plugin, new CollectingLogger(), supportsCommandBlockActions: true);
        proxy.RegisterCommandBlockAction(new(PluginId + ".a", "A", (_, _) => Task.CompletedTask));
        proxy.RegisterCommandBlockAction(new(PluginId + ".b", "B", (_, _) => Task.CompletedTask));
        Assert.HasCount(2, terminal.BlockActions);

        router.Dispose();   // 插件进程崩了 / 被停用

        Assert.IsEmpty(terminal.BlockActions, "插件进程没了,侧栏里不留点了没人接的项。");
    }

    [TestMethod]
    public async Task WhenTheHostDoesNotSupportIt_TheHandshakeSaysSo_AndThePluginSendsNothing()
    {
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(new FakeTerminal { CommandBlockActionsSupported = false });
        using var router = new PluginCapabilityRouter(context, pair.Host, "token", "1");
        pair.Host.SetRequestHandler(router.HandleRequestAsync);
        HandshakeResponse hello = (await pair.Plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5)))!;
        Assert.IsFalse(hello.SupportsCommandBlockActions);

        int calls = 0;
        await using Pair legacy = await Pair.Open();
        legacy.Host.SetRequestHandler((_, _, _) => { calls++; return Task.FromResult<object?>(null); });
        var proxy = new RpcTerminal(legacy.Plugin, new CollectingLogger(), hello.SupportsCommandBlockActions);

        Assert.IsFalse(proxy.SupportsCommandBlockActions);
        Assert.ThrowsExactly<NotSupportedException>(() => proxy.RegisterCommandBlockAction(
            new(PluginId + ".save", "存进笔记", (_, _) => Task.CompletedTask)));
        Assert.AreEqual(0, calls);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
        {
            await Task.Delay(20);
        }
        Assert.IsTrue(condition());
    }

    private sealed class Pair : IAsyncDisposable
    {
        public required RpcConnection Host { get; init; }
        public required RpcConnection Plugin { get; init; }

        public static async Task<Pair> Open()
        {
            string name = PluginProcessClient.CreatePipeName();
            var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            Task waiting = server.WaitForConnectionAsync();
            await client.ConnectAsync(5000);
            await waiting;
            var pair = new Pair { Host = new(server), Plugin = new(client) };
            pair.Host.Start();
            pair.Plugin.Start();
            return pair;
        }

        public async ValueTask DisposeAsync()
        {
            await Plugin.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    private static PluginContext Context(FakeTerminal terminal) => new()
    {
        PluginId = PluginId,
        PluginVersion = "1",
        DataDirectory = Path.GetTempPath(),
        Host = new TestHostInfo(),
        Log = new CollectingLogger(),
        Storage = new InMemoryStorage(),
        TimeSeries = new InMemoryTimeSeries(),
        Sessions = new FakeSessions(),
        RemoteFs = new FakeRemoteFs(),
        RemoteExec = new FakeRemoteExec(),
        RemoteTunnel = new FakeRemoteTunnel(),
        Network = new FakeNetwork(),
        TerminalView = new FakeTerminalViewApi(),
        Commands = new RecordingCommands(),
        Events = new PluginEventHub(new CollectingLogger(), null, null, null),
        Theme = new StaticHostTheme(),
        Ui = new FakeUi(),
        Secrets = new FakeSecrets(),
        Clipboard = new FakeClipboard(),
        Terminal = terminal,
        Protocols = new UnavailableProtocols(),
        Workspaces = new UnavailableWorkspaces(),
        Shutdown = CancellationToken.None,
    };
}
