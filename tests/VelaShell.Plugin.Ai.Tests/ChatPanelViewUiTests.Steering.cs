using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    private const string ListSessionsSse = """
        data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call1","type":"function","function":{"name":"list_sessions","arguments":"{}"}}]},"finish_reason":null}]}

        data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]


        """;

    private static async Task<ChatPanelView> MountForSteeringAsync(WowUiHeadlessHost host, TestPluginContext context,
        string baseUrl, ChatMode mode = ChatMode.Chat)
    {
        var store = new AiSettingsStore(context);
        AiProvider provider = StubProvider("Stub", baseUrl, "m");
        await store.SaveAsync(new AiSettings
        {
            Providers = [provider], ActiveModelId = provider.Models[0].Id, Mode = mode, SuggestFollowUps = false
        });
        await store.SetApiKeyAsync(provider.Id, "sk-test");
        var panel = host.Mount(new ChatPanelView(context, store));
        await host.PumpUntilAsync(() => !panel.NeedsProviderSetup);
        return panel;
    }

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root)
    {
        yield return root;
        for (NodeId child = arena.GetTopology(root).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
        {
            foreach (NodeId descendant in Nodes(arena, child)) yield return descendant;
        }
    }

    private static NodeId ButtonNamed(WowUiHeadlessHost host, ChatPanelView panel, string name)
        => Nodes(host.Arena, panel.RootNode).Single(id => host.Arena.GetTag(id) == ElementTag.Button
            && SemanticsTree.ResolveNode(host.Arena, id).Name == name);

    private static void PressEnter(WowUiHeadlessHost host, ChatPanelView panel, KeyModifiers modifiers = KeyModifiers.None)
    {
        host.Pump();
        NodeId input = Nodes(host.Arena, panel.RootNode).Single(id => host.Arena.GetTag(id) == ElementTag.Input);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, input) { KeyCode = (ushort)VirtualKey.Enter, Modifiers = modifiers });
        host.Pump();
    }

    [TestMethod]
    public Task BusyEnter_MergesFollowUpsWithoutInterruptingOrConsumingAnotherDraft() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, holdFirstStream: true);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        var loc = new Loc(context.Host.Locale);
        NodeId send = ButtonNamed(host, panel, loc["Send"]);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        host.Pump();
        Assert.AreEqual(send, ButtonNamed(host, panel, loc["Stop"]));
        Assert.AreEqual(loc["InputPlaceholderBusy"], panel.InputPlaceholder);
        panel.SetInputText("second");
        PressEnter(host, panel, KeyModifiers.Shift);
        Assert.AreEqual("second\n", panel.InputText);
        Assert.IsEmpty(panel.QueuedDrafts);
        PressEnter(host, panel);
        Assert.IsEmpty(panel.InputText);
        panel.AttachCommandBlock("attached.log", "PAYLOAD_AT_SUBMIT", "third");
        PressEnter(host, panel);
        Assert.IsEmpty(panel.ComposerAttachments);
        Assert.HasCount(2, panel.QueuedDrafts);
        Assert.HasCount(1, stub.Requests);
        Assert.IsTrue(panel.IsBusy);

        panel.SwitchConversation("other");
        panel.AttachCommandBlock("other.log", "UNSENT_PAYLOAD", "later");
        Assert.IsEmpty(panel.QueuedDrafts);
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        host.Pump();
        Assert.HasCount(2, stub.Requests);
        Assert.Contains("second", stub.Requests[1]);
        Assert.Contains("third", stub.Requests[1]);
        Assert.Contains("PAYLOAD_AT_SUBMIT", stub.Requests[1]);
        Assert.DoesNotContain("UNSENT_PAYLOAD", stub.Requests[1]);
        Assert.AreEqual("later", panel.InputText);
        Assert.HasCount(1, panel.ComposerAttachments);
        Assert.IsEmpty(panel.VisibleMessages);
        panel.SwitchConversation("");
        Assert.HasCount(4, panel.VisibleMessages);
        Assert.AreEqual("second\n\nthird\n[attached.log]", panel.VisibleMessages[2].Content);
        Assert.IsEmpty(panel.QueuedDrafts);
        Assert.IsFalse(panel.IsBusy);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task QueuedChip_RecallsTextAndAttachmentsWithoutResending() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, holdFirstStream: true);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        panel.AttachCommandBlock("logs", "body", "recall me");
        PressEnter(host, panel);
        panel.SetInputText("draft");
        host.Pump();
        NodeId chip = Nodes(host.Arena, panel.RootNode).Single(id => host.Arena.GetText(id) == "recall me");
        while (!chip.IsNone && host.Arena.GetTag(chip) != ElementTag.Button) chip = host.Arena.GetTopology(chip).Parent;
        Assert.IsFalse(chip.IsNone);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, chip));
        host.Pump();
        Assert.AreEqual("draft\n\nrecall me", panel.InputText);
        Assert.AreEqual("logs", panel.ComposerAttachments.Single().Name);
        Assert.IsEmpty(panel.QueuedDrafts);
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.HasCount(1, stub.Requests);
        Assert.AreEqual("draft\n\nrecall me", panel.InputText);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task StopOrFailure_RestoresUndeliveredQueueBehindUnsentDraft(bool fail) => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var stub = new KeyAuthStub((_, _) => (400, "{\"error\":{\"message\":\"invalid request\"}}"),
            holdProbeKey: "Bearer sk-test", holdFirstRequest: true);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        var loc = new Loc(context.Host.Locale);
        Task run = panel.SendAsync("first");
        await stub.Held.Task.WaitAsync(TimeSpan.FromSeconds(15));
        for (int i = 0; i < 10; i++) await panel.SendAsync($"queued {i}");
        panel.SetInputText("unsent");
        PressEnter(host, panel);
        Assert.AreEqual(loc.F("QueueFull", 10), panel.StatusText);
        Assert.AreEqual("unsent", panel.InputText);
        Assert.HasCount(10, panel.QueuedDrafts);
        if (fail) stub.Release();
        else host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, ButtonNamed(host, panel, loc["Stop"])));
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        host.Pump();
        Assert.AreEqual(loc["Send"], panel.SendTip);
        Assert.AreEqual(loc["QueueReturned"], panel.StatusText);
        Assert.AreEqual("unsent\n\n" + string.Join("\n\n", Enumerable.Range(0, 10).Select(i => $"queued {i}")), panel.InputText);
        Assert.IsEmpty(panel.QueuedDrafts);
        Assert.HasCount(1, stub.Requests);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task EmptyReplay_KeepsDeliveredSteeringWithoutDuplicatingHistory() => WowUiHeadlessHost.RunAsync(async host =>
    {
        string blank = SimpleAnswerSse.Replace("Hello from WowUI!", " ", StringComparison.Ordinal);
        await using var stub = new SseStub(SimpleAnswerSse, hold: true, streamingReply: i => i < 3 ? blank : SimpleAnswerSse);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        await panel.SendAsync("REPLAY_MARKER", fromUser: false);
        Assert.IsFalse(panel.ActiveConversation.SteeringQueue.Snapshot().Single().UserInitiated);
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.HasCount(3, stub.Requests);
        Assert.Contains("REPLAY_MARKER", stub.Requests[1]);
        Assert.Contains("REPLAY_MARKER", stub.Requests[2]);
        Assert.HasCount(2, panel.VisibleMessages);
        Assert.AreEqual("REPLAY_MARKER", panel.VisibleMessages[1].Steps.Single().SteeringText);
        Assert.HasCount(3, panel.ActiveConversation.History);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task NewChat_DiscardsOldQueueWithoutCancellingReplacement() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, holdFirstStream: true);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        await panel.SendAsync("OLD_QUEUE");
        panel.StartNewChat();
        Task replacement = panel.SendAsync("new chat");
        stub.Release();
        await Task.WhenAll(run, replacement).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.HasCount(2, stub.Requests);
        Assert.DoesNotContain("OLD_QUEUE", stub.Requests[1]);
        Assert.HasCount(2, panel.VisibleMessages);
        Assert.AreEqual("new chat", panel.VisibleMessages[0].Content);
        Assert.IsEmpty(panel.InputText);
        Assert.IsEmpty(panel.QueuedDrafts);
        Assert.IsFalse(panel.IsBusy);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task ToolContinuation_SteersBeforeNextRequestAndPersistsExactlyOnce() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, hold: true, streamingReply: i => i == 1 ? ListSessionsSse : SimpleAnswerSse);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl, ChatMode.Agent);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        await panel.SendAsync("STEER_NOW");
        Assert.HasCount(1, panel.QueuedDrafts);
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        host.Pump();
        Assert.HasCount(2, stub.Requests);
        Assert.Contains("call1", stub.Requests[1]);
        Assert.Contains("STEER_NOW", stub.Requests[1]);
        Assert.HasCount(2, panel.VisibleMessages);
        Assert.AreEqual("STEER_NOW", panel.VisibleMessages[1].Steps.Single(s => s.SteeringText is not null).SteeringText);
        Assert.IsTrue(Nodes(host.Arena, panel.RootNode).Any(id => host.Arena.GetText(id) == "STEER_NOW"));
        Assert.IsEmpty(panel.QueuedDrafts);
        Assert.HasCount(3, panel.ActiveConversation.History);
        Assert.AreEqual("STEER_NOW", panel.ActiveConversation.History[1].Text);
        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        IReadOnlyList<ChatEntry> rows = await history.LoadAsync(panel.ActiveConversation.ConversationId);
        Assert.HasCount(3, rows);
        Assert.AreEqual("first", rows[0].Text);
        Assert.AreEqual("STEER_NOW", rows[1].Text);
        Assert.AreEqual("assistant", rows[2].Role);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });
}
