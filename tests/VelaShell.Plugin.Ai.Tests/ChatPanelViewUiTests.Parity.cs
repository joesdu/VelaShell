using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Layout;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    [TestMethod]
    public Task NarrowPanel_StarterFillsDraftAndMenusKeepSendVisible() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var loc = new Loc(context.Host.Locale);
        int baseline = host.Arena.ActiveCount;
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel, 370, 720);
        NodeId Text(string text) => Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetText(n) == text);
        NodeId starter = Text(loc["Starter1"]);
        Assert.IsFalse(Text(loc["EmptyTitle"]).IsNone);
        Assert.IsFalse(Text(loc["LocalWorkspace"]).IsNone);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, starter));
        host.Pump(370, 720);
        Assert.AreEqual(loc["Starter1"], panel.InputText);
        var send = host.Arena.GetBoxModel(ButtonNamed(host, panel, loc["Send"])).BorderBox;
        var input = host.Arena.GetBoxModel(Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input)).BorderBox;
        Assert.IsTrue(send.Width >= 20 && send.X + send.Width <= 370 && send.Y + send.Height <= 720, $"{send}");
        Assert.IsTrue(send.Y >= input.Y + input.Height, $"{input} / {send}");
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 370, 720);

    [TestMethod]
    public Task History_LongTranscriptFollowsLatestAndKeepsInlineCommandsIntact() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;
        var store = new ChatHistoryStore(context);
        await store.InitAsync();
        string id = ChatHistoryStore.NewConversationId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 24; i++)
            await store.AppendAsync(id, now, i, i % 2 == 0 ? "user" : "assistant",
                i % 2 == 0 ? "Disk space?" : "Run `df -h` and check **Avail**.");
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel, 370, 720);
        await panel.LoadHistoryAsync(id);
        for (int i = 0; i < 4; i++) host.Pump(370, 720);
        NodeId code = Nodes(host.Arena, panel.RootNode).First(n => host.Arena.GetText(n) == "Run df -h and check Avail.");
        var spans = host.Session.Pipeline.GetNodeTextStyle(code)?.Spans;
        Assert.IsTrue(spans?.Any(run => run.Text == "df -h" && run.BackgroundRgba != 0) == true);
        NodeId stream = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.ScrollView);
        var scroll = LayoutStyleTable.GetScrollState(host.Arena, stream);
        Assert.IsTrue(scroll.MaxScrollY > 0);
        Assert.AreEqual(scroll.MaxScrollY, scroll.ScrollOffsetY, 1f);
        LayoutStyleTable.SetScrollOffset(host.Arena, stream, 0, 0);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Scroll, code));
        host.Pump(370, 720);
        panel.SetMode(ChatMode.Chat);
        host.Pump(370, 720);
        Assert.AreEqual(0f, LayoutStyleTable.GetScrollState(host.Arena, stream).ScrollOffsetY, 1f);
        var loc = new Loc(context.Host.Locale);
        NodeId jump = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetText(n) == loc["ScrollToBottom"]);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, jump));
        host.Pump(370, 720);
        scroll = LayoutStyleTable.GetScrollState(host.Arena, stream);
        Assert.AreEqual(scroll.MaxScrollY, scroll.ScrollOffsetY, 1f);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 370, 720);

    [TestMethod]
    public Task Settings_GlobalPreferencesAreReachableFromModelInventory() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        await panel.OpenSettingsDialogAsync();
        var settings = (SettingsView)context.FakeUi.LastPanel.CreateContent();
        host.Mount(settings);
        var loc = new Loc(context.Host.Locale);
        NodeId global = Nodes(host.Arena, settings.RootNode).Single(n => host.Arena.GetText(n) == loc["GlobalSettings"]);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, global));
        await host.PumpUntilAsync(() => context.FakeUi.Panels.Count == 2);
        var preferences = (GlobalSettingsView)context.FakeUi.LastPanel.CreateContent();
        host.UnmountAndAssertZeroLeaks(settings);
        host.Mount(preferences);
        await preferences.SaveAsync();
        host.UnmountAndAssertZeroLeaks(preferences);
        await panel.DetachAsync();
        panel.Dispose();
    });

    [TestMethod]
    public Task ModelMenu_ThinkingIsConversationLocalAndClearedOnModelChange() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiProvider provider = StubProvider("Provider", "https://example.invalid", "first");
        provider.Models.Add(new AiModelConfig { Name = "Second", Model = "second", SupportsReasoning = false });
        await store.SaveAsync(new AiSettings { Providers = [provider], ActiveModelId = provider.Models[0].Id });
        var panel = new ChatPanelView(context, store);
        host.Mount(panel);
        await host.PumpUntilAsync(() => !panel.NeedsProviderSetup);
        panel.ReasoningMenu.Single(m => m.Key == nameof(ReasoningLevel.High)).OnSelect!.Invoke();
        Assert.AreEqual(ReasoningLevel.High, panel.ActiveProviderForRequest?.Reasoning);
        Assert.AreEqual(ReasoningLevel.Default, panel.ActiveProvider?.Config.Reasoning);
        panel.SwitchConversation("another");
        Assert.AreEqual(ReasoningLevel.Default, panel.ActiveProviderForRequest?.Reasoning);
        panel.SwitchConversation("");
        Assert.AreEqual(ReasoningLevel.High, panel.ActiveProviderForRequest?.Reasoning);
        panel.ModelMenu.Single(m => m.Key == provider.Models[1].Id).OnSelect!.Invoke();
        Assert.IsEmpty(panel.ReasoningMenu);
        panel.ModelMenu.Single(m => m.Key == provider.Models[0].Id).OnSelect!.Invoke();
        Assert.AreEqual(ReasoningLevel.Default, panel.ActiveProviderForRequest?.Reasoning);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task History_ConfirmsClearRenamesAndRestoresReasoningAndToolResult() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new ChatHistoryStore(context);
        await store.InitAsync();
        string id = ChatHistoryStore.NewConversationId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await store.AppendAsync(id, now, 0, "user", "original");
        await store.AppendAsync(id, now, 1, "assistant", "reply");
        await store.AppendMetaAsync(id, 1, new ChatTurnMeta("example", 2000, "thought", 1000, [new ChatToolCall("read", "{}", "ok")]));
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel);
        panel.ToggleHistory();
        await host.PumpUntilAsync(() => panel.HistoryRows.Count == 1);
        panel.HandleClearHistory();
        var saved = await store.ListSessionsAsync();
        Assert.HasCount(1, saved);
        panel.BeginRename(panel.HistoryRows[0]);
        await panel.RenameAsync("Renamed");
        Assert.AreEqual("Renamed", panel.HistoryRows.Single().Title);
        await panel.LoadHistoryAsync(id);
        host.Pump();
        Assert.AreEqual("thought", panel.VisibleMessages[1].Reasoning);
        Assert.AreEqual("ok", panel.VisibleMessages[1].ToolCalls.Single().Result);
        panel.ToggleHistory();
        await host.PumpUntilAsync(() => panel.HistoryRows.Count == 1);
        panel.HandleClearHistory();
        panel.HandleClearHistory();
        await host.PumpUntilAsync(() => panel.HistoryRows.Count == 0);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });
}
