using VelaShell.Infrastructure.Plugins;
using VelaShell.PluginSdk;
using VelaShell.TestPlugin;

namespace VelaShell.Infrastructure.Tests.Plugins;

/// <summary>
/// 隔离模式真实端到端:PluginManager 拉起真实的 VelaShell.PluginHost 子进程,
/// 经命名管道握手、跨进程激活夹具插件、停用后进程回收。
/// </summary>
// 这一族用例会真的拉起、杀掉、回收 VelaShell.PluginHost **子进程**,并按墙钟时间等状态收敛。
// 与别的类并行跑时,几套子进程互相抢 CPU,等待窗口被拖长到超时 —— 表现就是
// "单跑 2 秒就过,全量跑 31 秒还挂",而且挂的是哪一条只取决于调度顺序。串行执行本类即可根治。
[TestClass]
[DoNotParallelize]
[TestCategory("Plugins")]
public class IsolatedPluginTests
{
    private string _root = null!;
    private string _dataRoot = null!;

    [TestInitialize]
    public void Setup()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "velashell-tests", Guid.NewGuid().ToString("N"));
        _root = Path.Combine(baseDir, "plugins");
        _dataRoot = Path.Combine(baseDir, "plugin-data");
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        }
        catch
        {
            // 子进程退出与文件释放是异步的,清不掉留给临时目录。
        }
    }

    private void StageFixture(string hostMode)
    {
        string dir = Path.Combine(_root, "hello");
        Directory.CreateDirectory(dir);
        File.Copy(typeof(TestFixturePlugin).Assembly.Location, Path.Combine(dir, "VelaShell.TestPlugin.dll"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), $$"""
            { "id": "velashell.test-fixture", "version": "0.1.0", "displayName": "Test Fixture",
              "entry": "VelaShell.TestPlugin.dll", "hostMode": "{{hostMode}}" }
            """);
    }

    [TestMethod]
    public async Task IsolatedPlugin_ActivatesInChildProcess_AndDeactivatesCleanly()
    {
        StageFixture("isolated");
        var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0",
            ActivationTimeout = TimeSpan.FromSeconds(30),
            // 冷启动一个 .NET 子进程 + 建 Avalonia 归这一项管(见 IsolatedStartupTimeout)。
            // CI 上四个测试程序集同时在跑,子进程要跟它们抢两个核 —— 这个数只决定
            // "等多久才判失败",健康时一分钱不花,给足了才不会把机器忙判成插件坏。
            IsolatedStartupTimeout = TimeSpan.FromSeconds(60),
            DeactivationTimeout = TimeSpan.FromSeconds(10)
        });
        await manager.StartAsync();
        PluginDescriptor descriptor = manager.Plugins.Single();
        Assert.AreEqual(PluginState.Active, descriptor.State, descriptor.Error);
        // 激活计数由插件进程本地写入存储:文件存在即证明跨进程激活真实跑通。
        Assert.IsTrue(File.Exists(Path.Combine(_dataRoot, "velashell.test-fixture", "storage.json")),
            "插件进程应把激活计数写入其数据目录");

        await manager.DisposeAsync();
        Assert.AreEqual(PluginState.Deactivated, manager.Plugins.Single().State);
    }

    /// <summary>真子进程里的插件报状态:文字过线、点击送回那个进程跑回调;进程崩了之后那一句灰显、没有按钮。</summary>
    [TestMethod]
    public async Task IsolatedPlugin_StatusReachesTheHost_ClicksRunInTheChild_AndACrashDropsTheButton()
    {
        StageFixture("isolated");
        var statuses = new PluginStatusService();
        await using var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0",
            ActivationTimeout = TimeSpan.FromSeconds(30),
            IsolatedStartupTimeout = TimeSpan.FromSeconds(60),
            DeactivationTimeout = TimeSpan.FromSeconds(10),
            CrashRestartBackoff = [],
            UiFactory = (id, log) => new PluginStatusTests.StatusUi(statuses.Open(id, log)),
            Statuses = statuses
        });
        await manager.StartAsync();
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, manager.Plugins.Single().Error);
        PluginStatusSnapshot shown = statuses.Get(TestFixturePlugin.Id)!;
        Assert.AreEqual("fixture ready", shown.Text);
        Assert.AreEqual("Refresh", shown.ActionLabel);
        Assert.IsTrue(shown.IsLive);

        await statuses.RunActionAsync(TestFixturePlugin.Id, shown.Revision);
        Assert.IsTrue(await PluginStatusTests.EventuallyAsync(() => statuses.Get(TestFixturePlugin.Id)?.Text == "fixture refreshed"));
        Assert.IsTrue(statuses.Get(TestFixturePlugin.Id)!.IsLive);

        using (var child = System.Diagnostics.Process.GetProcessById(manager.GetIsolatedProcessId(TestFixturePlugin.Id)!.Value))
        {
            child.Kill();
        }
        Assert.IsTrue(await PluginStatusTests.EventuallyAsync(() => statuses.Get(TestFixturePlugin.Id) is { IsLive: false }));
        Assert.AreEqual("fixture refreshed", statuses.Get(TestFixturePlugin.Id)!.Text);
    }

    /// <summary>
    /// 启动预算耗尽时,报出来的必须是"没连上",而不是激活超时。
    /// </summary>
    /// <remarks>
    /// 这条钉的是一次真实的误导:CI 上隔离插件偶发失败,报告写的是
    /// 「Activation timed out after 30s」,而用例总耗时只有 10 秒 —— 因为连接阶段
    /// 那个写死的 10 秒窗口逸出一个裸 OperationCanceledException,被统一记成了激活超时。
    /// 秒数与阶段全是错的,查的人只能从头猜起。阶段自报家门之后,同样的失败一眼能定位。
    /// </remarks>
    [TestMethod]
    public async Task IsolatedPlugin_StartupBudgetExhausted_BlamesTheConnectPhase()
    {
        StageFixture("isolated");
        var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0",
            ActivationTimeout = TimeSpan.FromSeconds(30),
            // 子进程再快也起不到 1 毫秒:这一段必然超时,而激活时限还剩得满满的 ——
            // 两个数分开之后,报错才说得清是哪一段没赶上。
            IsolatedStartupTimeout = TimeSpan.FromMilliseconds(1),
            DeactivationTimeout = TimeSpan.FromSeconds(10)
        });
        await manager.StartAsync();

        PluginDescriptor descriptor = manager.Plugins.Single();
        Assert.AreEqual(PluginState.Failed, descriptor.State);
        Assert.Contains("did not connect", descriptor.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain("Activation timed out", descriptor.Error!, StringComparison.Ordinal);
        await manager.DisposeAsync();
    }

    [TestMethod]
    public async Task IsolatedPlugin_EntryMissing_FailsWithoutAffectingHost()
    {
        string dir = Path.Combine(_root, "ghost");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """
            { "id": "a.ghost", "version": "1.0.0", "displayName": "G", "entry": "Ghost.dll", "hostMode": "isolated" }
            """);
        var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0"
        });
        await manager.StartAsync();
        Assert.AreEqual(PluginState.Failed, manager.Plugins.Single().State);
        await manager.DisposeAsync();
    }

    [TestMethod]
    public async Task IsolatedPlugin_CrashedProcess_RestartsWithBackoff_ThenFailsWhenExceeded()
    {
        StageFixture("isolated");
        var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0",
            ActivationTimeout = TimeSpan.FromSeconds(30),
            IsolatedStartupTimeout = TimeSpan.FromSeconds(60), // 同上:子进程冷启动的预算与激活分开
            DeactivationTimeout = TimeSpan.FromSeconds(10),
            // 测试用极短退避:只允许 1 次自动重启,第二次崩溃即放弃。
            CrashRestartBackoff = [TimeSpan.FromMilliseconds(100)],
            CrashRestartWindow = TimeSpan.FromMinutes(5)
        });
        await manager.StartAsync();
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, manager.Plugins.Single().Error);
        int firstPid = manager.GetIsolatedProcessId("velashell.test-fixture")!.Value;

        // 第一次崩溃:强杀子进程 → 应按退避自动重启为新进程。
        System.Diagnostics.Process.GetProcessById(firstPid).Kill();
        await WaitForAsync(() => manager.Plugins.Single().State == PluginState.Active
                                 && manager.GetIsolatedProcessId("velashell.test-fixture") is { } pid
                                 && pid != firstPid,
            TimeSpan.FromSeconds(30), "崩溃后应自动重启为新的插件进程");
        int secondPid = manager.GetIsolatedProcessId("velashell.test-fixture")!.Value;
        Assert.AreNotEqual(firstPid, secondPid);

        // 第二次崩溃:超过退避上限 → Failed,不再重启。
        System.Diagnostics.Process.GetProcessById(secondPid).Kill();
        await WaitForAsync(() => manager.Plugins.Single().State == PluginState.Failed,
            TimeSpan.FromSeconds(15), "窗口内第二次崩溃应判 Failed 放弃自愈");
        Assert.Contains("crashed", manager.Plugins.Single().Error);

        await manager.DisposeAsync();
    }

    [TestMethod]
    public async Task IsolatedPlugin_AfterDeactivation_HostProcessLeavesOnItsOwn()
    {
        // 宿主进程必须自己退场,不能靠父进程那一刀:主程序退出路径上的兜底强杀是有时限的
        // (App 退出只给容器 2 秒),一旦子进程没能自行收摊,它就会活过主程序 ——
        // 实测留下过一个孤儿 VelaShell.PluginHost,锁着 bin\plugins 里的 dll,
        // 下一次编译直接以 MSB3027「文件被另一进程锁定」失败。
        // 自退场的三个码:0 = 停用应答后自退,2 = 管道断后自退,3 = 父进程消失后自退;
        // 被 Process.Kill 强杀则是 -1。
        StageFixture("isolated");
        var manager = new PluginManager(new()
        {
            PluginRoots = [_root],
            DataRootDirectory = _dataRoot,
            HostVersion = "1.0.0",
            ActivationTimeout = TimeSpan.FromSeconds(30),
            IsolatedStartupTimeout = TimeSpan.FromSeconds(60), // 同上:子进程冷启动的预算与激活分开
            DeactivationTimeout = TimeSpan.FromSeconds(10)
        });
        await manager.StartAsync();
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, manager.Plugins.Single().Error);

        int pid = manager.GetIsolatedProcessId("velashell.test-fixture")!.Value;
        // 自己开一个句柄:PluginManager 释放后它那份 Process 就没了,退出码得从这里读。
        // 必须在进程还活着时把 Handle 抓在手里,否则退出后 ExitCode 会抛
        //「Process was not started by this object」。
        using var host = System.Diagnostics.Process.GetProcessById(pid);
        _ = host.Handle;

        await manager.DisposeAsync();

        Assert.IsTrue(host.WaitForExit(15_000), "停用后插件宿主进程必须退出");
        Assert.IsTrue(host.ExitCode is 0 or 2 or 3,
            $"宿主应自行退场(0/2/3),实际退出码 {host.ExitCode} —— 其它码说明它是被父进程强杀的,"
            + "而强杀在主程序退出路径上只有 2 秒预算,超时就会留下孤儿进程。");
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, string message)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(100);
        }
        Assert.Fail(message);
    }

    [TestMethod]
    public void Manifest_HostMode_ParsesCaseInsensitive()
    {
        PluginManifest manifest = PluginManifestReader.Parse("""
            { "id": "a.b", "version": "1.0.0", "displayName": "X", "entry": "X.dll", "hostMode": "isolated" }
            """);
        Assert.AreEqual(PluginHostMode.Isolated, manifest.HostMode);
        PluginManifest defaulted = PluginManifestReader.Parse("""
            { "id": "a.b", "version": "1.0.0", "displayName": "X", "entry": "X.dll" }
            """);
        Assert.AreEqual(PluginHostMode.InProcess, defaulted.HostMode);
    }
}
