using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using VelaShell.Core.Data;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Capabilities;
using VelaShell.Infrastructure.Plugins.Isolated;
using VelaShell.PluginHost;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Testing;
using VelaShell.PluginSdk.Ui;
using VelaShell.TestPlugin;

namespace VelaShell.Infrastructure.Tests.Plugins;

/// <summary>
/// 插件在「插件管理」那一行上的状态(<see cref="IUiApi.SetPluginStatusAsync" /> / <c>ui/status</c>):
/// 整条替换、跨重启保留、停用即丢回调、按钮在后台线程跑且不可重入,以及隔离模式经真实管道的往返。
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class PluginStatusTests
{
    private const string PluginId = "acme.index";

    /// <summary>按 JSON 落地的存储:存不下、读不回的东西在这里就露馅。</summary>
    private sealed class JsonStore : IAppDataStore
    {
        private readonly Dictionary<string, string> _documents = [];

        public int Writes { get; private set; }

        public bool Broken { get; init; }

        public string Json => string.Concat(_documents.Values);

        public Task<T?> GetAsync<T>(string collection, string id, CancellationToken cancellationToken = default) where T : class =>
            Broken ? throw new IOException("disk") : Task.FromResult(
                _documents.TryGetValue($"{collection}/{id}", out string? json) ? JsonSerializer.Deserialize<T>(json) : null);

        public Task<List<T>> GetAllAsync<T>(string collection, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult(new List<T>());

        public Task UpsertAsync<T>(string collection, string id, T value, CancellationToken cancellationToken = default) where T : class
        {
            if (Broken)
            {
                throw new IOException("disk");
            }
            Writes++;
            _documents[$"{collection}/{id}"] = JsonSerializer.Serialize(value);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collection, string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>与宿主进程内 PluginUiApi 同一个做法的最小界面能力:状态转给会话,停用时释放会话。</summary>
    internal sealed class StatusUi(PluginStatusSession session) : IUiApi, IDisposable
    {
        public bool SupportsPluginStatus => true;

        public Task SetPluginStatusAsync(PluginStatus? status, CancellationToken cancellationToken = default) =>
            session.SetAsync(status, cancellationToken);

        public Task<IPluginPanel> ShowPanelAsync(PanelOptions options, Func<object> contentFactory, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void Dispose() => session.Dispose();
    }

    internal static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(20);
        }
        return condition();
    }

    private static PluginStatus Status(string text, Func<CancellationToken, Task>? action = null, string label = "登录",
        PluginStatusLevel level = PluginStatusLevel.Normal) => new()
        {
            Text = text,
            Level = level,
            Action = action is null ? null : new(label, action)
        };

    /// <summary>设置即整条替换(包括按钮);重启后只剩文字与级别,标成「上次那句」、没有按钮;清除之后重启也不再冒出来。</summary>
    [TestMethod]
    public async Task Status_ReplacesTheWholeLine_AndOnlyTextAndLevelSurviveARestart()
    {
        var store = new JsonStore();
        var service = new PluginStatusService(store);
        using PluginStatusSession session = service.Open(PluginId, new CollectingLogger());
        Assert.IsNull(service.Get(PluginId));

        await session.SetAsync(Status("未登录", _ => Task.CompletedTask, label: "Sign in", level: PluginStatusLevel.Warning));

        PluginStatusSnapshot shown = service.Get(PluginId)!;
        Assert.AreEqual("未登录", shown.Text);
        Assert.AreEqual(PluginStatusLevel.Warning, shown.Level);
        Assert.AreEqual("Sign in", shown.ActionLabel);
        Assert.IsTrue(shown.IsLive);
        Assert.IsFalse(shown.IsActionRunning);
        // 按钮文字用 ASCII:JsonSerializer 把中文写成 \uXXXX,拿中文去找永远找不到。
        Assert.Contains(PluginId, store.Json);
        Assert.DoesNotContain("Sign in", store.Json, "按钮不落盘");

        var restarted = new PluginStatusService(store);
        Assert.IsNull(restarted.Get(PluginId), "还没读盘");
        await restarted.LoadAsync();
        Assert.AreEqual(new("未登录", PluginStatusLevel.Warning, IsLive: false), restarted.Get(PluginId));

        await session.SetAsync(Status("已登录"));
        Assert.IsNull(service.Get(PluginId)!.ActionLabel, "新的一条没有按钮,旧按钮跟着没了");

        await session.SetAsync(null);
        Assert.IsNull(service.Get(PluginId));
        var cleared = new PluginStatusService(store);
        await cleared.LoadAsync();
        Assert.IsNull(cleared.Get(PluginId));
    }

    /// <summary>
    /// 还没读盘就有插件报状态(启动时激活):别的插件上次留下的不许被整份覆盖掉,这次清掉的也不许被晚到的读盘带回来;
    /// 内容没变不重写盘。
    /// </summary>
    [TestMethod]
    public async Task Status_SetBeforeTheStoreIsRead_KeepsOtherPluginsAndWinsOverTheStoredOne()
    {
        var store = new JsonStore();
        var first = new PluginStatusService(store);
        foreach (string id in (string[])["a", "b", "c"])
        {
            await first.Open(id, new CollectingLogger()).SetAsync(Status("上次 " + id));
        }

        var second = new PluginStatusService(store);
        PluginStatusSession a = second.Open("a", new CollectingLogger());
        await a.SetAsync(Status("这次 a"));
        await second.Open("b", new CollectingLogger()).SetAsync(null);
        await second.LoadAsync();

        Assert.AreEqual("这次 a", second.Get("a")!.Text);
        Assert.IsNull(second.Get("b"));
        Assert.AreEqual("上次 c", second.Get("c")!.Text);

        int writes = store.Writes;
        await a.SetAsync(Status("这次 a", _ => Task.CompletedTask));
        Assert.AreEqual(writes, store.Writes, "文字与级别没变,不必写盘");
        Assert.AreEqual("登录", second.Get("a")!.ActionLabel);

        var third = new PluginStatusService(store);
        await third.LoadAsync();
        Assert.AreEqual("这次 a", third.Get("a")!.Text);
        Assert.IsNull(third.Get("b"));
        Assert.AreEqual("上次 c", third.Get("c")!.Text);
    }

    /// <summary>先过 SDK 的 Normalize:截断、压成一行;不合格的抛 ArgumentException,原来那一条不动。已取消的令牌不生效。</summary>
    [TestMethod]
    public async Task Status_IsNormalized_AndRejectedOnesLeaveTheCurrentLineAlone()
    {
        var service = new PluginStatusService();
        using PluginStatusSession session = service.Open(PluginId, new CollectingLogger());
        await session.SetAsync(Status("索引\r\n80%" + new string('x', 500)));
        Assert.StartsWith("索引  80%x", service.Get(PluginId)!.Text);
        Assert.HasCount(PluginStatus.MaxTextLength, service.Get(PluginId)!.Text);

        await session.SetAsync(Status("索引 80%"));
        await Assert.ThrowsAsync<ArgumentException>(() => session.SetAsync(Status("  ")));
        await Assert.ThrowsAsync<ArgumentException>(() => session.SetAsync(Status("x", _ => Task.CompletedTask, label: " ")));
        await Assert.ThrowsAsync<OperationCanceledException>(() => session.SetAsync(Status("取消的"), new CancellationToken(canceled: true)));
        Assert.AreEqual("索引 80%", service.Get(PluginId)!.Text);
    }

    /// <summary>停用:那一行变回「上次那句」、没有按钮;插件的回调不再被宿主引用;停用之后再设抛 ObjectDisposedException,行不会被点亮。</summary>
    [TestMethod]
    public async Task Close_DropsTheCallback_AndLaterCallsCannotReviveTheLine()
    {
        var service = new PluginStatusService();
        PluginStatusSession session = service.Open(PluginId, new CollectingLogger());
        WeakReference callback = SetWithCollectableCallback(session);
        Collect();
        Assert.IsTrue(callback.IsAlive, "停用之前宿主当然握着回调 —— 否则下面的断言什么都没证明。");
        var changed = new List<string>();
        service.Changed += changed.Add;

        session.Dispose();

        Collect();
        Assert.IsFalse(callback.IsAlive, "停用后宿主还握着插件的回调,插件的 ALC 就回收不掉。");
        Assert.AreEqual(new("索引 80%", PluginStatusLevel.Normal, IsLive: false), service.Get(PluginId));
        Assert.AreSequenceEqual([PluginId], changed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => session.SetAsync(Status("又亮了", _ => Task.CompletedTask)));
        Assert.IsFalse(service.Get(PluginId)!.IsLive);

        // 重新激活:激活后还没报过之前仍是上次那句;旧会话再关一次不影响新会话。
        using PluginStatusSession next = service.Open(PluginId, new CollectingLogger());
        Assert.IsFalse(service.Get(PluginId)!.IsLive);
        await next.SetAsync(Status("索引 90%"));
        session.Dispose();
        Assert.IsTrue(service.Get(PluginId)!.IsLive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SetWithCollectableCallback(PluginStatusSession session)
    {
        object target = new();
        session.SetAsync(Status("索引 80%", _ => Task.FromResult(target))).GetAwaiter().GetResult();
        return new(target);
    }

    private static void Collect()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>
    /// 按钮在后台线程跑;没跑完时标成在跑、再点不重入,但插件这时换上的另一个按钮点得动;
    /// 点的是旧的一份不跑;停用时令牌被取消。
    /// </summary>
    [TestMethod]
    public async Task Action_RunsOffTheCallingThread_IsNotReentrant_AndIsCancelledOnClose()
    {
        var service = new PluginStatusService();
        var log = new CollectingLogger();
        PluginStatusSession session = service.Open(PluginId, log);
        int logins = 0, cancels = 0;
        bool pooled = false;
        CancellationToken seen = default;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task> login = async token =>
        {
            pooled = Thread.CurrentThread.IsThreadPoolThread;
            seen = token;
            logins++;
            await gate.Task.WaitAsync(token);
        };
        await session.SetAsync(Status("未登录", login));
        long stale = service.Get(PluginId)!.Revision;

        // 从一条专用线程上点:回调不许就地跑在点的那条线程(真宿主里是 UI 线程)上。
        Task running = null!;
        var clicker = new Thread(() => running = service.RunActionAsync(PluginId, stale));
        clicker.Start();
        clicker.Join();
        Assert.IsTrue(await EventuallyAsync(() => Volatile.Read(ref logins) == 1));
        Assert.IsTrue(pooled);
        Assert.IsTrue(service.Get(PluginId)!.IsActionRunning);
        await service.RunActionAsync(PluginId, stale);
        Assert.AreEqual(1, logins, "还没跑完,再点不重入");

        await session.SetAsync(Status("登录中", _ =>
        {
            cancels++;
            return Task.CompletedTask;
        }, label: "取消"));
        Assert.IsFalse(service.Get(PluginId)!.IsActionRunning, "换上来的是另一个按钮");
        await service.RunActionAsync(PluginId, stale);
        Assert.AreEqual(0, cancels, "点在旧按钮上,不能跑新按钮的动作");
        await service.RunActionAsync(PluginId, service.Get(PluginId)!.Revision);
        Assert.AreEqual(1, cancels);

        await session.SetAsync(Status("未登录", login));
        Assert.IsTrue(service.Get(PluginId)!.IsActionRunning, "又换回同一个按钮,上一次还在跑");

        session.Dispose();
        Assert.IsTrue(seen.IsCancellationRequested);
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsEmpty(log.Entries, "停用引起的取消不算插件出错");
        await service.RunActionAsync(PluginId, service.Get(PluginId)!.Revision);
        Assert.AreEqual(1, logins);
    }

    /// <summary>回调抛异常(同步抛、异步抛、返回 null 任务)都只记进插件日志,之后还能再点。</summary>
    [TestMethod]
    public async Task Action_FailuresGoToThePluginLog()
    {
        var service = new PluginStatusService();
        var log = new CollectingLogger();
        using PluginStatusSession session = service.Open(PluginId, log);
        foreach (Func<CancellationToken, Task> broken in (Func<CancellationToken, Task>[])
                 [_ => throw new InvalidOperationException("sync"), _ => Task.FromException(new InvalidOperationException("async")), _ => null!])
        {
            await session.SetAsync(Status("未登录", broken));
            await service.RunActionAsync(PluginId, service.Get(PluginId)!.Revision);
            Assert.IsFalse(service.Get(PluginId)!.IsActionRunning);
        }
        Assert.HasCount(3, log.Entries);
        Assert.IsTrue(log.Entries.All(entry => entry.Level == PluginLogLevel.Error));
    }

    /// <summary>卸载删掉那一句(盘上也删);启动清扫删掉不在已装列表里的;订阅方抛异常、存储坏了都不碍插件的事。</summary>
    [TestMethod]
    public async Task ForgetAndSweep_RemoveOnlyTheUninstalledPluginsStatus()
    {
        var store = new JsonStore();
        var service = new PluginStatusService(store);
        foreach (string id in (string[])["a", "a.b", "gone"])
        {
            await service.Open(id, new CollectingLogger()).SetAsync(Status("状态 " + id));
        }

        await service.ForgetPluginAsync("a");
        Assert.IsNull(service.Get("a"));

        var restarted = new PluginStatusService(store);
        await restarted.SweepUninstalledAsync(new HashSet<string>(StringComparer.Ordinal) { "a.b" });
        Assert.IsNull(restarted.Get("a"));
        Assert.IsNull(restarted.Get("gone"));
        Assert.AreEqual("状态 a.b", restarted.Get("a.b")!.Text);

        var broken = new PluginStatusService(new JsonStore { Broken = true });
        broken.Changed += _ => throw new InvalidOperationException("handler");
        await broken.LoadAsync();
        await broken.Open("a", new CollectingLogger()).SetAsync(Status("照样显示"));
        Assert.AreEqual("照样显示", broken.Get("a")!.Text);
    }

    /// <summary>
    /// 进程内插件走完整条激活路径:激活时报的状态带按钮;点按钮跑的是插件的回调;停用后灰显、没有按钮,
    /// 而且插件的 ALC 收得回来(回调捕获着插件上下文);再启用又亮起来;卸载后盘上也没有了。
    /// </summary>
    [TestMethod]
    public async Task InProcessPlugin_StatusFollowsItsLifecycle_AndNeverPinsItsAssemblies()
    {
        string baseDirectory = Path.Combine(Path.GetTempPath(), "velashell-tests", Guid.NewGuid().ToString("N"));
        string plugin = Path.Combine(baseDirectory, "plugins", "fixture");
        Directory.CreateDirectory(plugin);
        File.Copy(typeof(TestFixturePlugin).Assembly.Location, Path.Combine(plugin, TestFixturePlugin.EntryFileName));
        File.WriteAllText(Path.Combine(plugin, "plugin.json"), """
            { "id": "acme.status", "version": "1.0.0", "displayName": "Status",
              "entry": "VelaShell.TestPlugin.dll", "hostMode": "inProcess" }
            """);
        var store = new JsonStore();
        var statuses = new PluginStatusService(store);
        await using var manager = new PluginManager(new()
        {
            PluginRoots = [Path.Combine(baseDirectory, "plugins")],
            UserPluginRoot = Path.Combine(baseDirectory, "plugins"),
            DataRootDirectory = Path.Combine(baseDirectory, "plugin-data"),
            HostVersion = "1.0.0",
            CommandsFactory = (_, _) => new RecordingCommands(),
            UiFactory = (id, log) => new StatusUi(statuses.Open(id, log)),
            Statuses = statuses
        });
        var unloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.UnloadObserved += (_, collected) => unloaded.TrySetResult(collected);

        await manager.StartAsync();
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, manager.Plugins.Single().Error);
        PluginStatusSnapshot shown = statuses.Get("acme.status")!;
        Assert.AreEqual("fixture ready", shown.Text);
        Assert.AreEqual("Refresh", shown.ActionLabel);

        await manager.DisableAsync("acme.status");
        Assert.AreEqual(new("fixture ready", PluginStatusLevel.Normal, IsLive: false), statuses.Get("acme.status"));
        bool collected = await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsTrue(collected, "状态按钮的回调把插件的 ALC 扣住了");

        await manager.EnableAsync("acme.status");
        shown = statuses.Get("acme.status")!;
        Assert.IsTrue(shown.IsLive);
        await statuses.RunActionAsync("acme.status", shown.Revision);
        Assert.AreEqual("fixture refreshed", statuses.Get("acme.status")!.Text);
        Assert.Contains("fixture refreshed", store.Json);

        Assert.IsTrue(await manager.UninstallAsync("acme.status"));
        Assert.IsNull(statuses.Get("acme.status"));
        Assert.DoesNotContain("acme.status", store.Json);
    }

    /// <summary>
    /// 隔离插件经真实管道:握手宣告支持;设置、清除过线;点击以通知送回插件进程跑回调,不可重入;
    /// 旧宿主(没宣告)直接 NotSupported,一条 RPC 都不发。
    /// </summary>
    [TestMethod]
    public async Task IsolatedPlugin_StatusAndClicksTravelThroughThePipe()
    {
        var service = new PluginStatusService();
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(new StatusUi(service.Open(PluginId, new CollectingLogger())));
        using var router = new PluginCapabilityRouter(context, pair._host, "token", "1");
        pair._host.SetRequestHandler(router.HandleRequestAsync);
        HandshakeResponse? hello = await pair._plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5));
        Assert.IsTrue(hello!.SupportsPluginStatus);
        var log = new CollectingLogger();
        var ui = new PluginHostUi(PluginId, log, pair._plugin, supportsPluginStatus: hello.SupportsPluginStatus);
        int delivered = 0;
        pair._plugin.SetNotificationHandler((method, payload) =>
        {
            if (method == PluginRpc.UiStatusAction)
            {
                ui.OnStatusAction(payload!.Value.Deserialize<UiStatusActionInvocation>()!);
                Interlocked.Increment(ref delivered);
            }
        });

        int clicks = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ui.SetPluginStatusAsync(Status("未登录", async _ =>
        {
            Interlocked.Increment(ref clicks);
            await gate.Task;
            throw new InvalidOperationException("login failed");
        }, level: PluginStatusLevel.Error));
        PluginStatusSnapshot shown = service.Get(PluginId)!;
        Assert.AreEqual("未登录", shown.Text);
        Assert.AreEqual(PluginStatusLevel.Error, shown.Level);
        Assert.AreEqual("登录", shown.ActionLabel);

        await service.RunActionAsync(PluginId, shown.Revision);
        await service.RunActionAsync(PluginId, shown.Revision);
        Assert.IsTrue(await EventuallyAsync(() => Volatile.Read(ref delivered) == 2));
        Assert.IsTrue(await EventuallyAsync(() => Volatile.Read(ref clicks) == 1));
        gate.SetResult();
        Assert.IsTrue(await EventuallyAsync(() => log.Entries.Any(entry => entry.Exception?.Message == "login failed")));
        Assert.AreEqual(1, clicks, "上一次还没跑完,第二次点击不重入");

        await Assert.ThrowsAsync<ArgumentException>(() => ui.SetPluginStatusAsync(Status(" ")));
        await ui.SetPluginStatusAsync(null);
        Assert.IsNull(service.Get(PluginId));

        int calls = 0;
        await using Pair legacy = await Pair.Open();
        legacy._host.SetRequestHandler((_, _, _) => { calls++; return Task.FromResult<object?>(null); });
        var old = new PluginHostUi(PluginId, new CollectingLogger(), legacy._plugin);
        Assert.IsFalse(old.SupportsPluginStatus);
        await Assert.ThrowsAsync<NotSupportedException>(() => old.SetPluginStatusAsync(Status("x")));
        Assert.AreEqual(0, calls);
    }

    /// <summary>
    /// 插件进程里:点击在路上时插件换了按钮,那一下不许跑成新按钮的动作 —— 哪怕两个按钮写着一样的字。
    /// </summary>
    [TestMethod]
    public async Task IsolatedPlugin_AClickOnAReplacedButton_DoesNotRunTheNewOne()
    {
        await using Pair pair = await Pair.Open();
        pair._host.SetRequestHandler((_, _, _) => Task.FromResult<object?>(null));
        var ui = new PluginHostUi(PluginId, new CollectingLogger(), pair._plugin, supportsPluginStatus: true);
        int first = 0, second = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ui.SetPluginStatusAsync(Status("第一份", _ =>
        {
            Interlocked.Increment(ref first);
            return Task.CompletedTask;
        }));
        await ui.SetPluginStatusAsync(Status("第二份", _ =>
        {
            Interlocked.Increment(ref second);
            return gate.Task;
        }));

        ui.OnStatusAction(new(1));

        // 回调在后台跑,立刻数次数什么都证明不了。第三份的按钮同名:上面那一下要是跑起来了(卡在 gate 上),
        // 同名按钮就点不动,第三份的回调永远等不到 —— 等得到才说明它没跑。
        await ui.SetPluginStatusAsync(Status("第三份", _ =>
        {
            third.SetResult();
            return Task.CompletedTask;
        }));
        ui.OnStatusAction(new(3));
        await third.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, first);
        Assert.AreEqual(0, second);
        gate.SetResult();
    }

    /// <summary>隔离模式的请求可能乱序到:比已生效的旧就丢掉,最后显示的总是插件最后一次设的那条。</summary>
    [TestMethod]
    public async Task IsolatedPlugin_OutOfOrderRequestsAreDropped()
    {
        var service = new PluginStatusService();
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(new StatusUi(service.Open(PluginId, new CollectingLogger())));
        using var router = new PluginCapabilityRouter(context, pair._host, "token", "1");
        await router.HandleRequestAsync(PluginRpc.Handshake,
            JsonSerializer.SerializeToElement(new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level])), CancellationToken.None);
        Task Send(UiStatusRequest request) =>
            router.HandleRequestAsync(PluginRpc.UiStatus, JsonSerializer.SerializeToElement(request), CancellationToken.None);

        await Send(new(3, "索引 90%"));
        await Send(new(2, "索引 80%"));
        await Send(new(1, null));
        Assert.AreEqual("索引 90%", service.Get(PluginId)!.Text);

        await Send(new(4, null));
        Assert.IsNull(service.Get(PluginId));
    }

    /// <summary>界面能力不支持状态的宿主,握手不宣告。</summary>
    [TestMethod]
    public async Task HandshakeDoesNotAdvertiseStatusWhenTheHostCannotShowIt()
    {
        await using Pair pair = await Pair.Open();
        using PluginContext context = Context(new FakeUi { SupportsPluginStatus = false });
        using var router = new PluginCapabilityRouter(context, pair._host, "token", "1");
        pair._host.SetRequestHandler(router.HandleRequestAsync);
        HandshakeResponse? hello = await pair._plugin.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
            new HandshakeRequest("token", PluginId, "1", [VelaPluginApi.Level]), TimeSpan.FromSeconds(5));

        Assert.IsFalse(hello!.SupportsPluginStatus);
    }

    private sealed class Pair : IAsyncDisposable
    {
        internal required RpcConnection _host;
        internal required RpcConnection _plugin;

        internal static async Task<Pair> Open()
        {
            string name = PluginProcessClient.CreatePipeName();
            var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            Task waiting = server.WaitForConnectionAsync();
            await client.ConnectAsync(5000);
            await waiting;
            var pair = new Pair { _host = new(server), _plugin = new(client) };
            pair._host.Start();
            pair._plugin.Start();
            return pair;
        }

        public async ValueTask DisposeAsync()
        {
            await _plugin.DisposeAsync();
            await _host.DisposeAsync();
        }
    }

    private static PluginContext Context(IUiApi ui) => new()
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
        Ui = ui,
        Secrets = new FakeSecrets(),
        Clipboard = new FakeClipboard(),
        Terminal = new FakeTerminal(),
        Protocols = new UnavailableProtocols(),
        Workspaces = new UnavailableWorkspaces(),
        Shutdown = CancellationToken.None,
    };
}
