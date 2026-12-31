using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Interop;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
public sealed class McpClientInfoRuntimeTests
{
    [TestMethod]
    [DataRow("codex-mcp-client", "", "Codex")]
    [DataRow("claude-code", "", "Claude Code")]
    [DataRow("cursor-agent", "", "Cursor")]
    [DataRow("custom-tool", "My Ops Agent", "My Ops Agent")]
    [DataRow("", "", "MCP Client")]
    public void FriendlyClientName_NormalizesKnownExternalAgents(string rawName, string title, string expected)
    {
        Assert.AreEqual(expected, McpEndpoint.FriendlyClientName(rawName, title));
    }

    [TestMethod]
    public async Task InitializeAndDisconnect_PublishLiveConnectedClientSnapshotToStorage()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var context = new TestPluginContext();
        var store = new McpServerSettingsStore(context);
        await store.SaveAsync(new McpServerSettings { Enabled = true, Port = port, Mode = ChatMode.Agent });
        string token = await store.TokenAsync();

        await using var endpoint = new McpEndpoint(context, store);
        await endpoint.ReloadAsync();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
        };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        using var initMsg = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    clientInfo = new { name = "codex-mcp-client", version = "0.42.0" },
                },
            }),
        };
        using HttpResponseMessage initResp = await http.SendAsync(initMsg);
        initResp.EnsureSuccessStatusCode();
        string sessionId = initResp.Headers.GetValues("Mcp-Session-Id").Single();

        JsonElement published = default;
        for (int i = 0; i < 40; i++)
        {
            published = await context.Storage.GetAsync<JsonElement>(McpEndpoint.RuntimeStateStorageKey);
            if (published.ValueKind == JsonValueKind.Object
                && published.TryGetProperty("clients", out JsonElement arr)
                && arr.GetArrayLength() == 1)
            {
                break;
            }
            await Task.Delay(25);
        }

        Assert.AreEqual(JsonValueKind.Object, published.ValueKind);
        JsonElement client = published.GetProperty("clients")[0];
        Assert.AreEqual("Codex", client.GetProperty("displayName").GetString());
        Assert.AreEqual("0.42.0", client.GetProperty("version").GetString());
        Assert.AreEqual(sessionId, client.GetProperty("sessionId").GetString());

        bool disconnected = await endpoint.DisconnectSessionAsync(sessionId);
        Assert.IsTrue(disconnected);
        JsonElement afterDisconnect = await context.Storage.GetAsync<JsonElement>(McpEndpoint.RuntimeStateStorageKey);
        Assert.AreEqual(0, afterDisconnect.GetProperty("clients").GetArrayLength());
    }
}
