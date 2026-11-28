using System.Text.Json;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
[TestCategory("Plugins")]
public sealed class PromptCacheTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TwoToolContinuations_MoveOnlyTheRollingWireBreakpoint_WhenEnabled(bool enabled)
    {
        await using var stub = new SseStub("", streamingReply: Reply);
        using var context = new TestPluginContext();
        using IChatClient client = CreateClient(context, stub, enabled).AsBuilder().UseFunctionInvocation().Build();
        List<ChatMessage> history = [new(ChatRole.System, "stable"), new(ChatRole.User, "question")];
        // 不能只证明没给历史分配新字典:带有其它属性的块也不能被就地加标。
        history[1].Contents[0].AdditionalProperties = new() { ["keep"] = 1 };
        int calls = 0;
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => $"result {++calls}", "lookup")] };
        await foreach (ChatResponseUpdate _ in client.GetStreamingResponseAsync(history, options)) { }

        Assert.AreEqual(2, calls);
        IReadOnlyList<string> requests = stub.Requests;
        Assert.HasCount(3, requests);
        for (int i = 0; i < requests.Count; i++)
        {
            using JsonDocument doc = JsonDocument.Parse(requests[i]);
            JsonElement root = doc.RootElement;
            Assert.AreEqual(enabled ? 2 : 0, requests[i].Split("\"cache_control\"").Length - 1);
            JsonElement system = root.GetProperty("system")[0];
            Assert.AreEqual("stable", system.GetProperty("text").GetString());
            JsonElement last = root.GetProperty("messages").EnumerateArray().Last().GetProperty("content").EnumerateArray().Last();
            Assert.AreEqual(i == 0 ? "text" : "tool_result", last.GetProperty("type").GetString());
            if (i > 0) Assert.AreEqual($"call_{i}", last.GetProperty("tool_use_id").GetString());
            if (enabled)
            {
                Assert.AreEqual("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
                Assert.AreEqual("ephemeral", last.GetProperty("cache_control").GetProperty("type").GetString());
            }
        }
        Assert.IsNull(history[0].Contents[0].AdditionalProperties);
        Assert.HasCount(1, history[1].Contents[0].AdditionalProperties!);
        Assert.AreEqual(1, history[1].Contents[0].AdditionalProperties!["keep"]);
    }

    [TestMethod]
    public async Task TrailingThinkingBlock_IsReplayedWithoutACacheMarker()
    {
        await using var stub = new SseStub(Reply(3));
        using var context = new TestPluginContext();
        using IChatClient client = CreateClient(context, stub, true);
        var answer = new TextContent("answer");
        var thinking = new TextReasoningContent("reasoning") { ProtectedData = "signature" };
        ChatMessage[] history = [new(ChatRole.User, "question"), new(ChatRole.Assistant, [answer, thinking])];
        await foreach (ChatResponseUpdate _ in client.GetStreamingResponseAsync(history)) { }
        using JsonDocument doc = JsonDocument.Parse(stub.Requests.Single());
        JsonElement blocks = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.AreEqual("ephemeral", blocks[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.AreEqual("signature", blocks[1].GetProperty("signature").GetString());
        Assert.IsFalse(blocks[1].TryGetProperty("cache_control", out _));
        Assert.IsNull(answer.AdditionalProperties);
    }

    [TestMethod]
    public async Task StandaloneSideQuery_DoesNotRequestACacheWrite()
    {
        await using var stub = new SseStub(Reply(3));
        using var context = new TestPluginContext();
        using IChatClient client = CreateClient(context, stub, true);
        await foreach (ChatResponseUpdate _ in client.GetStreamingResponseAsync("one-off summary or probe")) { }
        Assert.DoesNotContain("\"cache_control\"", stub.Requests.Single());
    }

    private static IChatClient CreateClient(TestPluginContext context, SseStub stub, bool enabled)
    {
        var provider = new AiProvider { BaseUrl = stub.BaseUrl, DefaultProtocol = ChatProtocol.AnthropicMessages };
        var model = new AiModelConfig { Model = "m", MaxTokens = 64, PromptCaching = enabled };
        return new AiSettingsStore(context).CreateClient(new ResolvedModel(provider, model), ProviderCredential.Key("k"));
    }

    private static string Reply(int step)
    {
        object block = step <= 2 ? new { type = "tool_use", id = $"call_{step}", name = "lookup", input = new { } }
            : new { type = "text", text = "" };
        object delta = step <= 2 ? new { type = "input_json_delta", partial_json = "{}" } : new { type = "text_delta", text = "done" };
        string reason = step <= 2 ? "tool_use" : "end_turn";
        static string Event(string type, object payload) => $"event: {type}\ndata: {JsonSerializer.Serialize(payload)}\n\n";
        return Event("message_start", new
        {
            type = "message_start",
            message = new
            {
                id = $"msg_{step}",
                type = "message",
                role = "assistant",
                model = "m",
                content = Array.Empty<object>(),
                usage = new { input_tokens = 1, output_tokens = 0 }
            }
        })
            + Event("content_block_start", new { type = "content_block_start", index = 0, content_block = block })
            + Event("content_block_delta", new { type = "content_block_delta", index = 0, delta })
            + Event("content_block_stop", new { type = "content_block_stop", index = 0 })
            + Event("message_delta", new { type = "message_delta", delta = new { stop_reason = reason, stop_sequence = (string?)null }, usage = new { output_tokens = 1 } })
            + Event("message_stop", new { type = "message_stop" });
    }
}
