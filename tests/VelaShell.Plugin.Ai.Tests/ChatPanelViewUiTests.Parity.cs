using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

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
    public Task Composer_FocusUsesOneOuterRingAndKeepsSendControlInside() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var loc = new Loc(context.Host.Locale);
        var panel = host.Mount(new ChatPanelView(context, new AiSettingsStore(context)), 370, 720);
        NodeId ClassNode(string className) => Nodes(host.Arena, panel.RootNode)
            .Single(id => host.Arena.GetClassAtoms(id).Contains(CssAtomRegistry.Intern(className)));

        NodeId wrap = ClassNode("ai-chat-input-wrap");
        NodeId textareaBox = ClassNode("arc-textarea-box");
        NodeId input = Nodes(host.Arena, panel.RootNode).Single(id => host.Arena.GetTag(id) == ElementTag.Input);
        NodeId send = ButtonNamed(host, panel, loc["Send"]);
        ComputedStyle idleInner = StyleResolver.GetComputedStyle(host.Arena, textareaBox);
        ComputedStyle idleOuter = StyleResolver.GetComputedStyle(host.Arena, wrap);
        ComputedStyle idleSend = StyleResolver.GetComputedStyle(host.Arena, send);
        Assert.AreEqual(0, idleInner.BoxShadow.LayerCount, "The textarea starts without an inner focus ring.");

        Assert.IsTrue(host.Session.Context.Focus.Focus(input, FocusOrigin.Programmatic));
        host.Pump(370, 720);

        ComputedStyle focusedInner = StyleResolver.GetComputedStyle(host.Arena, textareaBox);
        ComputedStyle focusedOuter = StyleResolver.GetComputedStyle(host.Arena, wrap);
        Assert.AreEqual(0, focusedInner.BoxShadow.LayerCount, "The outer composer owns the focus ring.");
        Assert.AreEqual(0f, focusedInner.Border.Top, 0.01f);
        Assert.AreEqual(1f, focusedOuter.Border.Top, 0.01f);
        Assert.AreNotEqual(idleOuter.BorderColorRgba, focusedOuter.BorderColorRgba, "Focus must switch the outer border to the accent token.");

        Assert.IsTrue(host.Session.Context.Focus.Focus(send, FocusOrigin.Keyboard));
        host.Pump(370, 720);
        ComputedStyle focusedSend = StyleResolver.GetComputedStyle(host.Arena, send);
        Assert.AreEqual(1f, focusedSend.Border.Top, 0.01f);
        Assert.AreNotEqual(idleSend.BorderColorRgba, focusedSend.BorderColorRgba, "Keyboard focus must use the send border token.");
        Assert.IsFalse(focusedSend.Outline.IsVisible, "The send control must not add a second outline layer.");

        LayoutRect composer = host.Arena.GetBoxModel(wrap).BorderBox;
        LayoutRect sendBox = host.Arena.GetBoxModel(send).BorderBox;
        Assert.AreEqual(22f, sendBox.Width, 0.1f);
        Assert.AreEqual(22f, sendBox.Height, 0.1f);
        Assert.IsTrue(sendBox.X >= composer.X && sendBox.Right <= composer.Right
            && sendBox.Y >= composer.Y && sendBox.Bottom <= composer.Bottom,
            $"Send control escaped composer: {composer} / {sendBox}");

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    }, 370, 720);

    [TestMethod]
    public Task Composer_BusyFlowLightOwnsActiveAccentWithoutDangerBorder() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = host.Mount(new ChatPanelView(context, new AiSettingsStore(context)), 370, 720);
        NodeId ClassNode(string className) => Nodes(host.Arena, panel.RootNode)
            .Single(id => host.Arena.GetClassAtoms(id).Contains(CssAtomRegistry.Intern(className)));

        NodeId wrap = ClassNode("ai-chat-input-wrap");
        NodeId send = Nodes(host.Arena, panel.RootNode).Single(id =>
            host.Arena.GetClassAtoms(id).Contains(CssAtomRegistry.Intern("ai-chat-send")));
        ComputedStyle idle = StyleResolver.GetComputedStyle(host.Arena, wrap);
        Assert.IsTrue(host.Session.Context.Focus.Focus(send, FocusOrigin.Keyboard));
        host.Pump(370, 720);
        uint keyboardFocusBorder = StyleResolver.GetComputedStyle(host.Arena, send).BorderColorRgba;

        using var cts = new CancellationTokenSource();
        panel.ActiveConversation.Cts = cts;
        panel.SetMode(ChatMode.Agent);
        host.Pump(370, 720);

        ComputedStyle busy = StyleResolver.GetComputedStyle(host.Arena, wrap);
        Assert.AreEqual(idle.BorderColorRgba, busy.BorderColorRgba,
            "Streaming must not add a second composer border under the flow light.");
        Assert.IsTrue(host.Session.Pipeline.HasActiveAnimations, "Busy composer must start the perimeter flow-light animations.");
        Assert.AreEqual(8, host.Session.Pipeline.Animations.ActiveKeyframeCount,
            "Dual point-symmetric comets around all 4 edges must run 8 compositor keyframe tracks.");

        List<NodeId> comets = [.. Nodes(host.Arena, panel.RootNode).Where(id =>
            host.Session.Pipeline.GetNodeBackgroundGradient(id) is not null)];
        Assert.HasCount(8, comets, "All 8 perimeter comet segments (2 comets x 4 edges) must bind cached gradients.");
        Assert.IsTrue(comets.All(id => MathF.Abs(StyleResolver.GetComputedStyle(host.Arena, id).Opacity - 1f) < 0.01f));

        ComputedStyle focusedSend = StyleResolver.GetComputedStyle(host.Arena, send);
        Assert.AreEqual(keyboardFocusBorder, focusedSend.BorderColorRgba,
            "Busy stop state must keep the normal keyboard-focus border, not add a danger border layer.");

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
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

    [TestMethod]
    public Task ChatPanelView_FollowsHostFontScaleAndHotReloadsLocale() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;
        var panel = host.Mount(new ChatPanelView(context, new AiSettingsStore(context)), 420, 720);
        var prose = host.Mount(new ChatProse { Content = "Markdown **body** with `code`" }, 420, 200);
        host.Pump(420, 720);

        ArcConfigProvider? windowProvider = ArcThemeContext.TryGetCurrent(host.Arena)?.Provider;
        Assert.IsNotNull(windowProvider, "Expected shared window ArcConfigProvider.");

        NodeId ClassNode(string className) => Nodes(host.Arena, panel.RootNode)
            .First(id => host.Arena.GetClassAtoms(id).Contains(CssAtomRegistry.Intern(className)));

        NodeId titleNode = ClassNode("ai-chat-empty-title");
        NodeId sessionNode = ClassNode("ai-chat-session");
        NodeId exampleNode = ClassNode("ai-chat-example");
        NodeId placeholderNode = ClassNode("ai-chat-placeholder");

        // 缩小至宿主 10pt 阶梯：TypeXS=8, TypeSM=9, TypeBase=10, TypeLG=12。
        windowProvider.UpdateTheme(
            windowProvider.CurrentConfig with { FontSize = 10f },
            new ArcGlobalTokenPatch { TypeXS = 8f, TypeSM = 9f, TypeBase = 10f, TypeLG = 12f });
        host.Session.Context.InvalidateTheme();
        for (int i = 0; i < 3; i++) host.Pump(420, 720);

        Assert.AreEqual(12f, host.Arena.GetVisualStyle(titleNode).FontSize, 0.1f, "欢迎标题应跟随 TypeLG 缩放。");
        Assert.AreEqual(9f, host.Arena.GetVisualStyle(sessionNode).FontSize, 0.1f, "会话按钮应跟随 TypeSM 缩放。");
        Assert.AreEqual(8f, host.Arena.GetVisualStyle(exampleNode).FontSize, 0.1f, "示例按钮应跟随 TypeXS 缩放。");
        Assert.AreEqual(9f, host.Arena.GetVisualStyle(placeholderNode).FontSize, 0.1f, "输入框占位符应跟随 TypeSM 缩放。");
        Assert.AreEqual(10f, prose.Renderer.Theme.BaseFontSize, 0.1f, "ChatProse Markdown 正文字号应跟随宿主基准字号。");

        // 放大至宿主 16pt 阶梯：TypeXS=14, TypeSM=15, TypeBase=16, TypeLG=18。
        windowProvider.UpdateTheme(
            windowProvider.CurrentConfig with { FontSize = 16f },
            new ArcGlobalTokenPatch { TypeXS = 14f, TypeSM = 15f, TypeBase = 16f, TypeLG = 18f });
        host.Session.Context.InvalidateTheme();
        for (int i = 0; i < 3; i++) host.Pump(420, 720);

        Assert.AreEqual(18f, host.Arena.GetVisualStyle(titleNode).FontSize, 0.1f);
        Assert.AreEqual(15f, host.Arena.GetVisualStyle(sessionNode).FontSize, 0.1f);
        Assert.AreEqual(14f, host.Arena.GetVisualStyle(exampleNode).FontSize, 0.1f);
        Assert.AreEqual(15f, host.Arena.GetVisualStyle(placeholderNode).FontSize, 0.1f);
        Assert.AreEqual(16f, prose.Renderer.Theme.BaseFontSize, 0.1f);

        // 语言热切换：已打开的 ChatPanelView 无需重建即刷新文案。
        string enTitle = panel.EmptyTitle;
        string enHistoryTip = panel.HistoryTip;
        context.HostEvents.RaiseLocaleChanged("zh-Hans");
        await host.PumpUntilAsync(() => panel.EmptyTitle != enTitle);
        Assert.AreEqual(new Loc("zh-Hans")["EmptyTitle"], panel.EmptyTitle);
        Assert.AreEqual(new Loc("zh-Hans")["History"], panel.HistoryTip);
        Assert.AreNotEqual(enHistoryTip, panel.HistoryTip);
        Assert.AreEqual(new Loc("zh-Hans")["Starter1"], panel.StarterPromptItems[0].Title);
        Assert.IsTrue(Nodes(host.Arena, panel.RootNode).Any(n => host.Arena.GetText(n) == new Loc("zh-Hans")["EmptyTitle"]));

        context.HostEvents.RaiseLocaleChanged("en");
        await host.PumpUntilAsync(() => panel.EmptyTitle == enTitle);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(prose);
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 420, 720);
}
