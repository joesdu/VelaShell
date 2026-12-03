using System.Text.Json;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Agent.Web;
using VelaShell.Plugin.Ai.Bridge;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
[TestCategory("Plugins")]
[DoNotParallelize] // These tests temporarily opt a real loopback endpoint in via the process environment.
public sealed class OpenAiPromptAffinityWireTests
{
    private const string ChatToolCall = """
        data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call1","type":"function","function":{"name":"peek","arguments":"{}"}}]},"finish_reason":null}]}

        data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]


        """;

    private sealed class OptIn : IDisposable
    {
        private readonly string? _original = Environment.GetEnvironmentVariable(OpenAiPromptAffinity.EndpointVariable);
        public OptIn(string endpoint) => Environment.SetEnvironmentVariable(OpenAiPromptAffinity.EndpointVariable, endpoint);
        public void Dispose() => Environment.SetEnvironmentVariable(OpenAiPromptAffinity.EndpointVariable, _original);
    }

    [TestMethod]
    [DataRow(ChatProtocol.OpenAiChatCompletions)]
    [DataRow(ChatProtocol.OpenAiResponses)]
    public async Task DesktopOptions_KeepAffinityAcrossToolsAndTurns_WithoutReplacingNativeOptions(ChatProtocol protocol)
    {
        bool responses = protocol == ChatProtocol.OpenAiResponses;
        await using var stub = new SseStub(responses ? ResponsesWireTests.FunctionCallSse : ChatToolCall);
        using var optIn = new OptIn(stub.BaseUrl);
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var provider = new AiProvider { BaseUrl = stub.BaseUrl, DefaultProtocol = protocol };
        var model = new ResolvedModel(provider, new AiModelConfig { Model = "m", Reasoning = ReasoningLevel.Max });
        async Task<string?> TurnAsync(ResolvedModel target, string id, string message)
        {
            using IChatClient client = store.CreateClient(target, ProviderCredential.Key("k")).AsBuilder()
                .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = 1).Build();
            int start = stub.Requests.Count;
            ChatOptions options = ChatPanelView.CreateRequestOptions(target, id);
            options.Tools = [AIFunctionFactory.Create(() => "tool-result", "peek")];
            if (responses) NativeWebSearch.Apply(options, target, options.Tools, 3);
            await foreach (ChatResponseUpdate _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, message)], options)) { }
            string[] requests = [.. stub.Requests.Skip(start)];
            Assert.HasCount(2, requests);
            Assert.Contains("tool-result", requests[1]);
            string? first = null;
            for (int i = 0; i < requests.Length; i++)
            {
                using var json = JsonDocument.Parse(requests[i]);
                JsonElement body = json.RootElement;
                string? key = body.TryGetProperty("prompt_cache_key", out JsonElement value) ? value.GetString() : null;
                if (i == 0) first = key;
                else Assert.AreEqual(first, key, "The tool continuation must use the opening request's affinity.");
                if (responses)
                {
                    Assert.IsFalse(body.GetProperty("store").GetBoolean());
                    Assert.IsFalse(body.TryGetProperty("previous_response_id", out _));
                    Assert.AreEqual("max", body.GetProperty("reasoning").GetProperty("effort").GetString());
                    if (i == 0) Assert.Contains(tool =>
                        tool.GetProperty("type").GetString() is "web_search" or "web_search_preview", body.GetProperty("tools").EnumerateArray());
                }
                else Assert.AreEqual("max", body.GetProperty("reasoning_effort").GetString());
            }
            return first;
        }

        string? first = await TurnAsync(model, "private-history-id", "first question");
        Assert.IsNotNull(first);
        Assert.IsTrue(first.Length <= 64 && first.All(char.IsAsciiHexDigit));
        Assert.AreEqual(first, await TurnAsync(model, "private-history-id", "different question"));
        Assert.AreNotEqual(first, await TurnAsync(model, "other-history-id", "first question"));
        // Same host and port but a different base path can serve a strict API. A model override
        // must not inherit the provider address's capability, even for a provider named Magpie.
        provider.Name = "Magpie";
        var strict = new ResolvedModel(provider, new AiModelConfig { Model = "m", BaseUrlOverride = stub.BaseUrl + "/strict", Reasoning = ReasoningLevel.Max });
        Assert.IsNull(await TurnAsync(strict, "private-history-id", "first question"));
    }

    [TestMethod]
    public async Task Bridge_UsesHistoryConversation_NotPlatformChatId()
    {
        const string answer = "data: {\"id\":\"1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        await using var stub = new SseStub(answer);
        using var optIn = new OptIn(stub.BaseUrl);
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var provider = new AiProvider { BaseUrl = stub.BaseUrl, DefaultProtocol = ChatProtocol.OpenAiChatCompletions, Models = [new AiModelConfig { Model = "m" }] };
        await store.SaveAsync(new AiSettings { Providers = [provider], ActiveModelId = provider.Models[0].Id });
        await using var mcp = new McpManager(context);
        var runner = new BridgeAgentRunner(context, store, new ChatHistoryStore(context), mcp);
        var conversation = new BridgeConversation("channel", "private-group-id");
        async Task<string> SendAsync(string message)
        {
            await runner.RunAsync(conversation, new BridgeSettings { Mode = ChatMode.Chat },
                new InboundMessage("channel", conversation.ChatId, false, "private-user-id", "Ann", message, "m1", true),
                _ => Task.FromResult(false), new Loc("en"), null, null, CancellationToken.None);
            using var json = JsonDocument.Parse(stub.Requests[^1]);
            return json.RootElement.GetProperty("prompt_cache_key").GetString()!;
        }
        string first = await SendAsync("hello");
        Assert.AreEqual(first, await SendAsync("next question"));
        conversation.Reset(); // Same IM group and sender, new history.
        Assert.AreNotEqual(first, await SendAsync("hello"));
    }

    [TestMethod]
    [DataRow("https://api.openai.com/v1", true)]
    [DataRow("http://api.openai.com/v1", false)]
    [DataRow("https://api.openai.com:444/v1", false)]
    [DataRow("https://api.openai.com.example/v1", false)]
    [DataRow("http://localhost:1234/v1", false)]
    public void OnlyOfficialOpenAiIsEnabledWithoutAnOptIn(string endpoint, bool enabled)
        => Assert.AreEqual(enabled, OpenAiPromptAffinity.SupportsEndpoint(endpoint, null));
}
