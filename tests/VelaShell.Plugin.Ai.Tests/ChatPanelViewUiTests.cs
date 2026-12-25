using System.Net;
using System.Net.Sockets;
using System.Text;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Headless WowUI + ArcDesign UI tests for <see cref="ChatPanelView"/>: mounting, theming, empty state,
/// starter prompts, live SSE streaming, history management, multi-session isolation, approvals, and failover.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed partial class ChatPanelViewUiTests
{
    private const string SimpleAnswerSse =
        "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"Hello from WowUI!\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":24,\"total_tokens\":144}}\n\n" +
        "data: [DONE]\n\n";

    private static AiProvider StubProvider(string name, string baseUrl, string model, int maxInputTokens = 128000)
        => new()
        {
            ModelsExpanded = true,
            Name = name,
            BaseUrl = baseUrl,
            DefaultProtocol = ChatProtocol.OpenAiChatCompletions,
            Models = [new AiModelConfig { Name = model, Model = model, MaxInputTokens = maxInputTokens }]
        };

    [TestMethod]
    public Task ChatPanelView_MountsThemesLayoutsAndUnmountsWithZeroLeaks() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;

        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel);
        Assert.Contains("ai-chat-phase-pulse", panel.ActiveStyleSheet.Keyframes.Select(keyframes => keyframes.Name));
        Assert.IsTrue(panel.ActiveStyleSheet.HasMediaRules, "Reduced-motion media state must be retained by the WowUI stylesheet.");
        await host.PumpUntilAsync(() => panel.NeedsProviderSetup);
        host.VerifyThemesAndLayout(panel);

        Assert.IsTrue(panel.ShowEmptyState);
        Assert.HasCount(4, panel.StarterPromptItems);
        Assert.HasCount(3, panel.ApprovalItems);
        Assert.HasCount(3, panel.ModeItems);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    });

    [TestMethod]
    public Task ChatPanelView_StreamsReplyAndPersistsHistory() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse);
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiProvider provider = StubProvider("Stub", stub.BaseUrl, "test-model");
        await store.SaveAsync(new AiSettings { Providers = [provider], ActiveModelId = provider.Models[0].Id, Mode = ChatMode.Chat });
        await store.SetApiKeyAsync(provider.Id, "sk-test");

        int baseline = host.Arena.ActiveCount;
        var panel = new ChatPanelView(context, store);
        host.Mount(panel);
        await host.PumpUntilAsync(() => !panel.NeedsProviderSetup);

        await panel.SendAsync("Explain df -h");
        host.Pump();

        Assert.IsFalse(panel.ShowEmptyState);
        Assert.HasCount(2, panel.VisibleMessages);
        Assert.IsTrue(panel.VisibleMessages[0].IsUser);
        Assert.AreEqual("Explain df -h", panel.VisibleMessages[0].Content);
        Assert.IsFalse(panel.VisibleMessages[1].IsUser);
        Assert.AreEqual("Hello from WowUI!", panel.VisibleMessages[1].Content);
        Assert.AreEqual(120, panel.ActiveConversation.LastInputTokens);

        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        IReadOnlyList<ChatSessionSummary> saved = await history.ListSessionsAsync();
        Assert.HasCount(1, saved);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    });

    [TestMethod]
    public Task ChatPanelView_HistoryToggleListsAndReloadsConversation() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        string convId = ChatHistoryStore.NewConversationId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await history.AppendAsync(convId, now, 0, "user", "Check disk usage");
        await history.AppendAsync(convId, now, 1, "assistant", "Run df -h.");

        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel);
        panel.ToggleHistory();
        await host.PumpUntilAsync(() => panel.HistoryRows.Count == 1);

        Assert.IsTrue(panel.IsHistoryOpen);
        Assert.AreEqual(convId, panel.HistoryRows[0].ConversationId);

        panel.ToggleHistory();
        Assert.IsFalse(panel.IsHistoryOpen);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task ChatPanelView_MultiSessionConversationsAreIsolated() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel);

        panel.SwitchConversation("ssh-1");
        Assert.AreEqual("ssh-1", panel.CurrentToolSessionId());
        panel.ActiveConversation.Messages.Add(new ChatPanelView.MessageItem
        {
            Id = "m1", IsUser = true, Author = "You", Content = "On server 1"
        });

        panel.SwitchConversation("ssh-2");
        Assert.AreEqual("ssh-2", panel.CurrentToolSessionId());
        Assert.IsEmpty(panel.VisibleMessages);

        panel.SwitchConversation("ssh-1");
        Assert.HasCount(1, panel.VisibleMessages);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task ChatPanelView_AttachCommandBlockAndDialogsWork() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        context.FakeUi.CreateContentEagerly = true;

        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel);

        panel.AttachCommandBlock("ls -la (0)", "total 12\ndrwxr-xr-x", "Explain this output");
        host.Pump();
        Assert.HasCount(1, panel.ComposerAttachments);
        Assert.AreEqual("Explain this output", panel.InputText);

        await panel.OpenSettingsDialogAsync();
        await panel.OpenGlobalSettingsDialogAsync();
        await panel.OpenToolsDialogAsync();
        await panel.OpenMcpServersDialogAsync();
        await panel.OpenProviderSetupDialogAsync();
        await panel.OpenContextDetailAsync();
        Assert.HasCount(6, context.FakeUi.Panels);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task ChatPanelView_UsageHoverAndContextPopupAnchorAboveUsageButton() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiProvider provider = StubProvider("Demo", "http://127.0.0.1:9", "demo-model");
        provider.Models[0].MaxInputTokens = 128_000;
        provider.Models[0].MaxTokens = 8192;
        var settings = new AiSettings
        {
            Providers = [provider],
            ActiveModelId = provider.Models[0].Id,
            CompactContext = true
        };
        await store.SaveAsync(settings);
        await store.SetApiKeyAsync(provider.Id, "sk-demo");

        var panel = new ChatPanelView(context, store);
        host.Mount(panel);
        await host.PumpUntilAsync(() => !panel.NeedsProviderSetup);

        panel.ActiveConversation.TotalInputTokens = 32_000;
        panel.ActiveConversation.TotalOutputTokens = 4_200;
        panel.ActiveConversation.LastInputTokens = 24_000;
        panel.ActiveConversation.LastCachedInputTokens = 18_000;
        panel.ActiveConversation.LastCacheWriteTokens = 2_000;
        panel.ActiveConversation.TotalCachedInputTokens = 20_000;
        panel.ActiveConversation.TotalCacheWriteTokens = 2_000;
        panel.ActiveConversation.Breakdown = new ContextBreakdown(
            System: 2_000,
            Summary: 600,
            BuiltinTools: [new ContextEntry("run_command", 1_400), new ContextEntry("read_file", 900)],
            McpServers: [new McpServerShare("github", [new ContextEntry("list_issues", 1_100)], Calls: 0)],
            Parts: new Dictionary<ContextPart, int> { [ContextPart.ToolResult] = 10_000, [ContextPart.User] = 4_000 },
            MessageCount: 8,
            Largest: [new ContextLargeItem(ContextPart.ToolResult, "run_command", 7_500)]);
        panel.SetMode(ChatMode.Agent);
        host.Pump();

        UsageFigures figures = panel.CurrentUsageFigures();
        Assert.IsGreaterThan(0, figures.CompactAt, "CompactAt must be computed when CompactContext is enabled.");
        Assert.IsTrue(figures.CompactionEnabled);
        Assert.Contains("Demo", figures.Model);
        Assert.Contains("demo-model", figures.Model);

        WowUI.Core.NodeId usageBtn = FindNodeByClass(host.Arena, panel.RootNode, "ai-chat-usage");
        Assert.IsFalse(usageBtn.IsNone, "Usage trigger button must be mounted when tokens are present.");
        WowUI.Core.LayoutRect usageBox = host.Arena.GetBoxModel(usageBtn).BorderBox;

        panel.ShowUsageHoverImmediate();
        host.Pump();
        Assert.IsTrue(panel.IsUsageHoverOpen, "Hovering usage button must open UsageDetailView overlay.");
        Assert.IsNotNull(panel.ActiveUsageHoverView);
        WowUI.Core.LayoutRect hoverBox = host.Arena.GetBoxModel(panel.ActiveUsageHoverView!.RootNode).BorderBox;
        Assert.IsGreaterThan(200f, hoverBox.Width);
        Assert.IsGreaterThan(120f, hoverBox.Height);
        Assert.IsLessThanOrEqualTo(usageBox.Y + 1f, hoverBox.Y + hoverBox.Height, "Hover card must anchor above the usage button.");
        Assert.IsGreaterThanOrEqualTo(0f, hoverBox.X);
        Assert.IsGreaterThanOrEqualTo(0f, hoverBox.Y);

        panel.ToggleContextPopup();
        host.Pump();
        Assert.IsFalse(panel.IsUsageHoverOpen, "Opening context detail popover must dismiss hover card.");
        Assert.IsTrue(panel.IsContextPopupOpen, "Clicking usage button must open anchored ContextDetailView popover.");
        Assert.IsNotNull(panel.ActiveContextPopupView);
        WowUI.Core.LayoutRect popupBox = host.Arena.GetBoxModel(panel.ActiveContextPopupView!.RootNode).BorderBox;
        Assert.IsGreaterThan(360f, popupBox.Width);
        Assert.IsGreaterThan(180f, popupBox.Height);
        Assert.IsLessThanOrEqualTo(usageBox.Y + 1f, popupBox.Y + popupBox.Height, "Context popover must anchor above the usage button.");
        Assert.IsGreaterThanOrEqualTo(0f, popupBox.X);
        Assert.IsGreaterThanOrEqualTo(0f, popupBox.Y);
        Assert.AreEqual(ContextDetailView.GridCells,
            CountNodesByClass(host.Arena, panel.ActiveContextPopupView.RootNode, "ai-ctx-cell"),
            "Context detail popover must render the 20x10 (200-cell) context grid.");

        WowUI.Controls.PortalOverlayManager? overlays = WowUI.Controls.PortalOverlayManager.TryGetForArena(host.Arena);
        Assert.IsNotNull(overlays);
        Assert.IsTrue(overlays!.HandleKeyDown(WowUI.Core.VirtualKey.Escape, WowUI.Core.KeyModifiers.None));
        host.Pump();
        Assert.IsFalse(panel.IsContextPopupOpen, "Escape must dismiss the context detail popover.");

        panel.ToggleContextPopup();
        host.Pump();
        Assert.IsTrue(panel.IsContextPopupOpen);

        await panel.DetachAsync();
        Assert.IsFalse(panel.IsContextPopupOpen);
        host.UnmountAndAssertZeroLeaks(panel);
    });

    private static WowUI.Core.NodeId FindNodeByClass(WowUI.Core.NodeArena arena, WowUI.Core.NodeId root, string className)
    {
        ushort atom = WowUI.Style.CssAtomRegistry.Intern(className);
        if (arena.GetClassAtoms(root).Contains(atom)) return root;
        for (WowUI.Core.NodeId child = arena.GetTopology(root).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
        {
            WowUI.Core.NodeId found = FindNodeByClass(arena, child, className);
            if (!found.IsNone) return found;
        }
        return WowUI.Core.NodeId.None;
    }

    private static int CountNodesByClass(WowUI.Core.NodeArena arena, WowUI.Core.NodeId root, string className)
    {
        ushort atom = WowUI.Style.CssAtomRegistry.Intern(className);
        int count = arena.GetClassAtoms(root).Contains(atom) ? 1 : 0;
        for (WowUI.Core.NodeId child = arena.GetTopology(root).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
        {
            count += CountNodesByClass(arena, child, className);
        }
        return count;
    }

    [TestMethod]
    public Task ChatPanelView_FailoverSwitchesToHealthyBackupModel() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var failing = new ErrorStub(HttpStatusCode.ServiceUnavailable);
        await using var backup = new SseStub(SimpleAnswerSse);
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiProvider p1 = StubProvider("Primary", failing.BaseUrl, "m-primary");
        AiProvider p2 = StubProvider("Backup", backup.BaseUrl, "m-backup");
        var settings = new AiSettings
        {
            Providers = [p1, p2],
            ActiveModelId = p1.Models[0].Id,
            Mode = ChatMode.Chat,
            FailoverChain = [new FailoverEntry { ModelId = p2.Models[0].Id }]
        };
        await store.SaveAsync(settings);
        await store.SetApiKeyAsync(p1.Id, "sk-1");
        await store.SetApiKeyAsync(p2.Id, "sk-2");

        var panel = new ChatPanelView(context, store)
        {
            RetryDelayOverride = (_, _) => Task.CompletedTask
        };
        host.Mount(panel);
        await host.PumpUntilAsync(() => !panel.NeedsProviderSetup);

        await panel.SendAsync("Failover test");
        host.Pump();

        Assert.HasCount(2, panel.VisibleMessages);
        Assert.AreEqual("Hello from WowUI!", panel.VisibleMessages[1].Content);
        Assert.AreEqual("m-backup", panel.VisibleMessages[1].Author);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    /// <summary>按真实 Authorization 应答,供 ConversationImagesTests 与密钥路由测试共用。</summary>
    internal sealed class KeyAuthStub : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Lock _gate = new();
        private readonly List<(string? Auth, string Body)> _requests = [];
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BaseUrl { get; }
        public IReadOnlyList<(string? Auth, string Body)> Requests { get { lock (_gate) return [.. _requests]; } }

        public KeyAuthStub(Func<string?, string, (int Status, string Body)> response, string? holdProbeKey = null, bool holdFirstRequest = false)
        {
            for (int attempt = 0; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    BaseUrl = $"http://127.0.0.1:{port}";
                    break;
                }
                catch (HttpListenerException ex) when (attempt < 9 && ex.ErrorCode is 5 or 183) { listener.Close(); }
                catch { listener.Close(); throw; }
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    bool held = false;
                    while (true)
                    {
                        HttpListenerContext request = await _listener.GetContextAsync();
                        using var reader = new StreamReader(request.Request.InputStream, Encoding.UTF8);
                        string body = await reader.ReadToEndAsync();
                        string? auth = request.Request.Headers["Authorization"];
                        lock (_gate) _requests.Add((auth, body));
                        bool pause = !held && auth == holdProbeKey && (holdFirstRequest || body.Contains("Reply with exactly:", StringComparison.Ordinal));
                        if (pause) { held = true; Held.TrySetResult(); }
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                if (pause) await _release.Task;
                                (int status, string content) = response(auth, body);
                                byte[] bytes = Encoding.UTF8.GetBytes(content.ReplaceLineEndings("\n"));
                                request.Response.StatusCode = status;
                                request.Response.ContentType = status == 200 ? "text/event-stream" : "application/json";
                                request.Response.ContentLength64 = bytes.Length;
                                await request.Response.OutputStream.WriteAsync(bytes);
                                request.Response.Close();
                            }
                            catch (Exception) { request.Response.Close(); }
                        });
                    }
                }
                catch (Exception) { }
            });
        }

        public void Release() => _release.TrySetResult();
        public void Dispose() { Release(); _listener.Close(); }
    }
}
