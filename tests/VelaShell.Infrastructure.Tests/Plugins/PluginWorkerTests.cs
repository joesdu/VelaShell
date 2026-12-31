using System.Diagnostics;
using System.Text.Json;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Isolated;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Testing;
using VelaShell.TestPlugin;

namespace VelaShell.Infrastructure.Tests.Plugins;

/// <summary>
/// worker 真实双进程用例:进程边界、能力代理、取消即终止、业务异常不误杀、随插件停用回收。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Plugins")]
public sealed class PluginWorkerTests
{
    private string _root = null!;

    [TestInitialize]
    public void Setup() => _root = Path.Combine(Path.GetTempPath(), "velashell-worker-tests", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 子进程退出与文件释放是异步的,清不掉留给临时目录。
        }
    }

    private static Task<PluginProcessClient> StartAsync(PluginContext context, string entryType, CancellationToken token) =>
        PluginProcessClient.StartAsync(new PluginManifest
        {
            Id = context.PluginId,
            Version = context.PluginVersion,
            DisplayName = "Worker test",
            Entry = TestFixturePlugin.EntryFileName
        }, typeof(EchoWorker).Assembly.Location, context, "999.0.0", context.DataDirectory,
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), token, workerType: entryType);

    [TestMethod]
    public async Task PluginWorker_RunsInChild_ProxiesCapabilities_RejectsPanels_AndStopsWithOwner()
    {
        using var fake = new TestPluginContext();
        using PluginContext context = WorkerTestContext.Create(fake);
        var owner = new PluginWorkers((type, token) => StartAsync(context, type, token), TimeSpan.Zero, fake.Shutdown);
        int pid;
        await using (owner)
        {
            IPluginWorkerClient client = await owner.StartAsync(typeof(EchoWorker).FullName!);
            pid = client.ProcessId;
            JsonElement status = await client.InvokeAsync("status");
            Assert.AreEqual(pid, status.GetProperty("ProcessId").GetInt32());
            Assert.AreNotEqual(Environment.ProcessId, pid);
            Assert.AreEqual(0, status.GetProperty("Sessions").GetInt32());
            JsonElement input = JsonSerializer.SerializeToElement(new { Value = "roundtrip" });
            JsonElement echoed = await client.InvokeAsync("echo", input);
            Assert.AreEqual("roundtrip", echoed.GetProperty("Value").GetString());
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => client.InvokeAsync("ui"));
            Assert.IsTrue(client.IsRunning, "A rejected panel must not take the worker down.");
        }
        Assert.IsTrue(HasExited(pid));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => owner.StartAsync(typeof(EchoWorker).FullName!));
    }

    [TestMethod]
    public async Task PluginWorker_BusinessTimeout_IsReturned_WithoutTerminatingTheWorker()
    {
        using var fake = new TestPluginContext();
        using PluginContext context = WorkerTestContext.Create(fake);
        await using PluginProcessClient client = await StartAsync(context, typeof(EchoWorker).FullName!, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => client.InvokeAsync("business-timeout"));
        Assert.IsTrue(client.IsRunning);
        Assert.IsFalse(HasExited(client.ProcessId));
        JsonElement status = await client.InvokeAsync("status");
        Assert.AreEqual(client.ProcessId, status.GetProperty("ProcessId").GetInt32());
    }

    [TestMethod]
    public async Task PluginWorker_CancellationTerminatesChild_WithoutReplayingCall()
    {
        using var fake = new TestPluginContext();
        using PluginContext context = WorkerTestContext.Create(fake);
        await using PluginProcessClient client = await StartAsync(context, typeof(EchoWorker).FullName!, CancellationToken.None);
        int pid = client.ProcessId;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.InvokeAsync("wait", cancellationToken: cancel.Token));
        await WaitForExitAsync(pid);
    }

    [TestMethod]
    public async Task PluginWorker_SurvivesGarbageCollection_AndCanLazyLoadAssembliesAfterActivation()
    {
        // PluginHost 使用可收集 ALC 装载插件与 worker。若激活返回后未持有 ALC 强引用,
        // GC 终结器会将 ALC 置为 Unloading,导致后续首次按需装载依赖程序集抛 0x80131509 (如 AiMcpWorker 首次收请求)。
        using var fake = new TestPluginContext();
        using PluginContext context = WorkerTestContext.Create(fake);
        await using PluginProcessClient client = await StartAsync(context, typeof(EchoWorker).FullName!, CancellationToken.None);
        string siblingAssembly = Path.Combine(AppContext.BaseDirectory, "VelaShell.TestPlugin.Terminal.dll");
        Assert.IsTrue(File.Exists(siblingAssembly), $"Missing test assembly: {siblingAssembly}");

        JsonElement payload = JsonSerializer.SerializeToElement(new { Path = siblingAssembly });
        JsonElement result = await client.InvokeAsync("gc-and-lazy-load", payload);

        Assert.IsFalse(result.GetProperty("Unloading").GetBoolean(), "PluginAssemblyLoadContext must not enter Unloading while the worker is active.");
        Assert.AreEqual("VelaShell.TestPlugin.Terminal", result.GetProperty("LoadedName").GetString());
    }

    [TestMethod]
    public async Task PluginWorker_EntryThatIsNotAWorker_FailsToStart()
    {
        using var fake = new TestPluginContext();
        using PluginContext context = WorkerTestContext.Create(fake);
        await Assert.ThrowsAsync<Exception>(() => StartAsync(context, typeof(TestFixturePlugin).FullName!, CancellationToken.None));
    }

    [TestMethod]
    public async Task PluginWorker_ManagerOwnsWorker_AndKeepsUiCommandsAfterWorkerStops()
    {
        string pluginDir = Path.Combine(_root, "plugins", "fixture");
        string dataDir = Path.Combine(_root, "data", TestFixturePlugin.Id);
        Directory.CreateDirectory(pluginDir);
        File.Copy(typeof(TestFixturePlugin).Assembly.Location, Path.Combine(pluginDir, TestFixturePlugin.EntryFileName));
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "plugin.json"), """
            { "id": "velashell.test-fixture", "version": "0.1.0", "displayName": "Worker fixture",
              "entry": "VelaShell.TestPlugin.dll", "hostMode": "inProcess" }
            """);
        var commands = new RecordingCommands();
        await using var manager = new PluginManager(new()
        {
            PluginRoots = [Path.Combine(_root, "plugins")],
            DataRootDirectory = Path.Combine(_root, "data"),
            HostVersion = "999.0.0",
            CommandsFactory = (_, _) => commands
        });
        await manager.StartAsync();
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, manager.Plugins.Single().Error);

        await commands.RunAsync($"{TestFixturePlugin.Id}.start-worker");
        int pid = await ReadWorkerPidAsync(dataDir);
        Assert.AreNotEqual(Environment.ProcessId, pid);
        Assert.IsFalse(HasExited(pid));
        using (var process = Process.GetProcessById(pid))
        {
            process.Kill();
            await process.WaitForExitAsync();
        }

        await commands.RunAsync($"{TestFixturePlugin.Id}.noop");
        Assert.AreEqual(PluginState.Active, manager.Plugins.Single().State, "A worker crash must not fail its in-process owner.");
        await commands.RunAsync($"{TestFixturePlugin.Id}.start-worker");
        int replacementPid = await ReadWorkerPidAsync(dataDir);
        Assert.AreNotEqual(pid, replacementPid);

        await manager.DisposeAsync();
        Assert.IsTrue(HasExited(replacementPid));
    }

    /// <summary>直接读文件而不是另开一个 <see cref="JsonFilePluginStorage" />:后者有内存缓存,读不到之后的写入。</summary>
    private static async Task<int> ReadWorkerPidAsync(string dataDir)
    {
        string text = await File.ReadAllTextAsync(Path.Combine(dataDir, "storage.json"));
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("worker-pid").GetInt32();
    }

    private static async Task WaitForExitAsync(int pid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!HasExited(pid))
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
