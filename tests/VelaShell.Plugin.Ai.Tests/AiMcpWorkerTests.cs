using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Isolated;
using VelaShell.Infrastructure.Tests.Plugins;
using VelaShell.Plugin.Ai.Interop;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
[DoNotParallelize]
public sealed class AiMcpWorkerTests
{
    [TestMethod]
    public async Task AiMcpWorker_RealChild_Authenticates_UsesHostSessions_Reloads_AndStops()
    {
        using var fake = new TestPluginContext();
        fake.FakeSessions.AddConnected(host: "worker-test-server", username: "test");
        using PluginContext context = WorkerTestContext.Create(fake);
        PluginProcessClient? child = null;
        await using var workers = new PluginWorkers(async (type, token) =>
        {
            child = await PluginProcessClient.StartAsync(new PluginManifest
            {
                Id = context.PluginId,
                Version = context.PluginVersion,
                DisplayName = "AI worker test",
                Entry = "VelaShell.Plugin.Ai.dll"
            }, Path.Combine(AppContext.BaseDirectory, "worker-fixture", "VelaShell.Plugin.Ai.dll"),
                context, "999.0.0", context.DataDirectory, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
                token, workerType: type);
            return child;
        }, TimeSpan.Zero, context.Shutdown);
        fake.Workers = workers;
        await using var service = new AiMcpWorkerClient(fake);
        var settings = new McpServerSettingsStore(fake);
        await settings.SaveAsync(new McpServerSettings { Enabled = false });
        await service.ReloadAsync();
        Assert.IsNull(child, "Disabled MCP must not start a worker.");
        int port = FreePort();
        await settings.SaveAsync(new McpServerSettings { Enabled = true, Port = port });
        string secret = await settings.TokenAsync();
        await service.ReloadAsync();
        Assert.IsNotNull(child);
        int pid = child.ProcessId;
        Assert.AreNotEqual(Environment.ProcessId, pid);
        JsonElement status = await child.InvokeAsync("status");
        Assert.AreEqual(pid, status.GetProperty("ProcessId").GetInt32());
        Assert.IsTrue(status.GetProperty("IsRunning").GetBoolean());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        using HttpResponseMessage denied = await http.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        using HttpResponseMessage initialized = await http.PostAsJsonAsync("mcp", new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "initialize",
            @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "worker-test", version = "1" } }
        });
        Assert.AreEqual(HttpStatusCode.OK, initialized.StatusCode);
        http.DefaultRequestHeaders.Add("Mcp-Session-Id", initialized.Headers.GetValues("Mcp-Session-Id").Single());
        http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
        using HttpResponseMessage called = await http.PostAsJsonAsync("mcp", new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "list_sessions", arguments = new { } }
        });
        string body = await called.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, called.StatusCode, body);
        Assert.Contains("worker-test-server", body);
        await service.ReloadAsync();
        Assert.AreEqual(pid, child.ProcessId, "Reload must reuse the worker.");
        await settings.SaveAsync(new McpServerSettings { Enabled = false, Port = port });
        await service.ReloadAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!HasExited(pid)) await Task.Delay(20, timeout.Token);
        Assert.IsTrue(HasExited(pid));
    }

    /// <summary>宿主不支持 worker 时,对外 MCP 服务端退回进程内运行,而不是整个消失。</summary>
    [TestMethod]
    public async Task AiMcpWorkerClient_WithoutWorkerSupport_FallsBackToInProcessEndpoint()
    {
        using var context = new TestPluginContext();
        var settings = new McpServerSettingsStore(context);
        int port = FreePort();
        await settings.SaveAsync(new McpServerSettings { Enabled = true, Port = port });
        await using (var service = new AiMcpWorkerClient(context))
        {
            await service.ReloadAsync();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(15)
            };
            using HttpResponseMessage denied = await http.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode, "The in-process endpoint must be listening.");
        }
        Assert.Contains(e => e.Message.Contains("runs inside the host process", StringComparison.Ordinal), context.CollectingLog.Entries);
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static bool HasExited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }
}
