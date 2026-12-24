using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Bridge;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Interop;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Headless WowUI + ArcDesign UI tests for <see cref="CollaborationView"/> including
/// <see cref="WowUI.ArcDesign.ArcQrCode"/>, <see cref="WowUI.ArcDesign.ArcTabs"/>, and <see cref="WowUI.ArcDesign.ArcCodeBlock"/>.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class CollaborationViewUiTests
{
    [TestMethod]
    public Task View_DefaultsBridgeOffAndMcpServerOn() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;

        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();
        host.VerifyThemesAndLayout(view);

        Assert.IsFalse(view.BridgeEnabled);
        Assert.IsTrue(view.McpEnabled);
        Assert.IsFalse(view.McpAutoApproveDownloads);
        Assert.IsFalse(view.McpAutoApproveUploads);
        Assert.AreEqual(ChatMode.Plan, new McpServerSettings().Mode);

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task McpFormatTabs_SwitchBetweenClaudeCodexCopilotAndJson() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();

        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();

        Assert.HasCount(4, view.McpFormatTabs);
        view.SelectMcpFormatTab("claude");
        Assert.Contains("claude mcp add", view.ActiveMcpConfigSnippet);

        view.SelectMcpFormatTab("codex");
        Assert.Contains("[mcp_servers.velashell]", view.ActiveMcpConfigSnippet);
        Assert.Contains("http_headers", view.ActiveMcpConfigSnippet);
        Assert.AreEqual("toml", view.ActiveMcpConfigLanguage);
        string oldToken = view.McpTokenText;
        Assert.Contains(oldToken, view.ActiveMcpConfigSnippet);
        await view.RotateTokenAsync();
        Assert.AreNotEqual(oldToken, view.McpTokenText);
        view.OnMcpPortChanged("4096");
        foreach (string format in new[] { "copilot", "json" })
        {
            view.SelectMcpFormatTab(format);
            Assert.AreEqual("json", view.ActiveMcpConfigLanguage);
            using var doc = System.Text.Json.JsonDocument.Parse(view.ActiveMcpConfigSnippet);
            var server = doc.RootElement.GetProperty(format == "json" ? "mcpServers" : "servers").GetProperty("velashell");
            Assert.AreEqual("http://127.0.0.1:4096/mcp", server.GetProperty("url").GetString());
            Assert.AreEqual($"Bearer {view.McpTokenText}", server.GetProperty("headers").GetProperty("Authorization").GetString());
            if (format == "copilot") Assert.AreEqual("http", server.GetProperty("type").GetString());
        }

        host.UnmountAndAssertZeroLeaks(view);
    });

    [TestMethod]
    public Task TransferAutoApproval_LoadsAndSavesEachDirectionIndependently() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new McpServerSettingsStore(context);
        await store.SaveAsync(new McpServerSettings { AutoApproveDownloads = true });

        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();

        Assert.IsTrue(view.McpAutoApproveDownloads);
        Assert.IsFalse(view.McpAutoApproveUploads);

        view.SetMcpAutoApproveDownloads(false);
        view.SetMcpAutoApproveUploads(true);
        await view.SaveAsync();

        McpServerSettings saved = await store.LoadAsync();
        Assert.IsFalse(saved.AutoApproveDownloads);
        Assert.IsTrue(saved.AutoApproveUploads);

        host.UnmountAndAssertZeroLeaks(view);
    });

    [TestMethod]
    public Task OnlySuccessfulProbeWithInvite_RendersArcQrCodeWithZeroLeaks() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;

        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();

        view.SetBridgeEnabled(true);
        view.AddChannel(ChannelKind.Feishu);
        view.Channels[0].AppId = "cli_test_app_123";
        view.Channels[0].Result = new ChannelProbeResult(true, "ok", null);
        Assert.IsEmpty(view.Channels[0].InviteQrUrl);
        view.AddChannel(ChannelKind.Telegram);
        var bot = view.Channels[1];
        Assert.IsFalse(bot.NeedsAppId);
        bot.Result = new ChannelProbeResult(false, "failed", "https://example.test/invalid");
        Assert.IsEmpty(bot.InviteQrUrl);
        host.Pump();
        int before = VectorPathTable.TryGetFor(host.Arena)?.Count ?? 0;
        bot.Result = new ChannelProbeResult(true, "ok", "https://example.test/invite");
        view.ApplyLoc();
        host.Pump();
        Assert.IsGreaterThan(before, VectorPathTable.TryGetFor(host.Arena)?.Count ?? 0);
        VectorPathTable? vecTable = VectorPathTable.TryGetFor(host.Arena);
        Assert.IsNotNull(vecTable);
        Assert.IsGreaterThan(0, vecTable!.Count, "ArcQrCode should emit GPU VectorPath layers.");

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task Pairing_UsesFrozenLimitedGroupScope_AndPendingActionsSurviveSave() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;
        var saved = context.FakeSessions.AddSaved(name: "prod", host: "srv.example", group: "Ops");
        var store = new BridgeSettingsStore(context);
        await store.SaveAsync(new BridgeSettings { Enabled = true, Channels = [new ChannelConfig { Id = "ch" }] });
        await using var bridge = new BridgeService(context, new AiSettingsStore(context));
        var group = new PendingChat("ch", "room", true, "Lee", DateTimeOffset.UtcNow);
        bridge.Pairing.Remember(group);
        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask, bridge);
        host.Mount(view);
        await view.LoadAsync();
        view.IssueSelfPairCode();
        Assert.IsNull(bridge.Pairing.Template);
        Assert.IsFalse(string.IsNullOrEmpty(view.ActivePairCode));
        var option = view.ScopeChoices.Single(o => !o.Group);
        view.SetScopeChoice(view.PairScope, option, true);
        view.IssueGroupPairCode();
        view.SetScopeChoice(view.PairScope, option, false);
        var grant = bridge.Pairing.Template;
        Assert.IsNotNull(grant);
        Assert.IsTrue(grant.IsGroup);
        Assert.IsFalse(grant.Scope.IsUnrestricted);
        Assert.AreEqual(saved.SavedSessionId, grant.Scope.SavedIds.Single());
        bridge.Pairing.Revoke();
        view.RefreshPairingState();
        Assert.IsEmpty(view.ActivePairCode);
        await view.AllowPendingAsync(view.Pending.Single());
        Assert.IsEmpty(view.Pending);
        bridge.Pairing.Remember(group with { ChatId = "ignored" });
        view.RefreshPairingState();
        view.IgnorePending(view.Pending.Single());
        host.Pump();
        await view.SaveAsync();
        var settings = await store.LoadAsync();
        Assert.AreEqual("room", settings.Channels.Single().Grants.Single().ChatId);
        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task MissingPinAndScopes_RoundTripWithoutRestoringRevokedChats() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var saved = context.FakeSessions.AddSaved(name: "prod", host: "srv.example", group: "Ops");
        var store = new BridgeSettingsStore(context);
        await store.SaveAsync(new BridgeSettings
        {
            Enabled = true, ModelId = "deleted",
            Channels = [new ChannelConfig { Id = "ch", AllowedChats = ["old"] }]
        });
        var loc = new Loc("en");
        var view = new CollaborationView(context, loc, () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();
        Assert.IsTrue(view.RemovedModelSelected);
        view.IssueSelfPairCode();
        Assert.AreEqual(loc["PairNeedsBridge"], view.StatusText);
        var ch = view.Channels.Single();
        view.RemoveGrant(ch, ch.Grants.Single());
        view.AddGrant(ch);
        var row = ch.Grants.Single();
        row.Grant.ChatId = " room ";
        view.SetGrantMode(row, 3);
        view.SetGrantApproval(row, 0);
        view.SetLimited(row.Grant.Scope, 1);
        view.SetScopeChoice(row.Grant.Scope, view.ScopeChoices.Single(o => o.Group), true);
        view.SetLimited(view.McpScope, 1);
        view.SetScopeChoice(view.McpScope, view.ScopeChoices.Single(o => !o.Group), true);
        view.SelectMcpApproval((int)ApprovalMode.Ask);
        view.OnMcpPortChanged("9");
        host.VerifyThemesAndLayout(view);
        await view.SaveAsync();
        var bridge = await store.LoadAsync();
        Assert.AreEqual("deleted", bridge.ModelId);
        Assert.AreEqual("room", bridge.Channels.Single().AllowedChats.Single());
        var grant = bridge.Channels.Single().Grants.Single();
        Assert.AreEqual(ChatMode.Agent, grant.Mode);
        Assert.IsNull(grant.Approval);
        Assert.AreEqual("Ops", grant.Scope.Groups.Single());
        var mcp = await new McpServerSettingsStore(context).LoadAsync();
        Assert.AreEqual(1024, mcp.Port);
        Assert.AreEqual(ApprovalMode.Ask, mcp.Approval);
        Assert.IsNotNull(mcp.Scope);
        Assert.AreEqual(ScopeKind.Limited, mcp.Scope.Kind);
        Assert.AreEqual(saved.SavedSessionId, mcp.Scope.SavedIds.Single());
        view.SelectModel(null);
        await view.SaveAsync();
        bridge = await store.LoadAsync();
        Assert.IsNull(bridge.ModelId);
        Assert.IsFalse(view.ModelOptions.Any(o => o.Id == "deleted"));
        host.UnmountAndAssertZeroLeaks(view);
    });

    [TestMethod]
    public Task WeCom_StoresCallbackSecretsSeparatelyAndDeletesAllSlotsOnRemoval() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();
        view.SetBridgeEnabled(true);
        view.AddChannel(ChannelKind.WeCom);
        var ch = view.Channels.Single();
        ch.Secret = "test";
        ch.AgentId = "42";
        ch.CallbackToken = "callback";
        ch.AesKey = "key";
        ch.Port = "66000";
        ch.Path = "events";
        ch.Users = " ann \n\n sam ";
        host.Pump();
        await view.SaveAsync();
        var store = new BridgeSettingsStore(context);
        var settings = await store.LoadAsync();
        var cfg = settings.Channels.Single();
        Assert.AreEqual("42", cfg.AgentId);
        Assert.AreEqual(65535, cfg.WebhookPort);
        Assert.AreEqual("/events", cfg.WebhookPath);
        Assert.HasCount(2, cfg.AllowedUsers);
        ch.CallbackToken = ch.AesKey = "";
        await view.SaveAsync();
        string? token = await store.GetSecretAsync(ch.Id, "token");
        Assert.AreEqual("callback", token);
        view.RemoveChannel(ch.Id);
        await view.SaveAsync();
        foreach (string slot in new[] { "secret", "token", "aeskey" })
        {
            string? value = await store.GetSecretAsync(ch.Id, slot);
            Assert.IsNull(value);
        }
        host.UnmountAndAssertZeroLeaks(view);
    });

    [TestMethod]
    public void TeamConsole_TracksTaskRunAndEnablesActionsOnlyWithLiveCallbacks() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        var task = new TeamTaskInfo("one", "Inspect", "scout", "running", [], null, 1, null, "run", "", "", TimeSpan.FromSeconds(1));
        var team = new TeamBoardSnapshot("id", "Investigate", "running",
            [new TeamMemberInfo("scout", "reader", null, false, 0), new TeamMemberInfo("helper", "reviewer", null, false, 1)],
            [task], [new TeamMessageInfo(DateTimeOffset.UtcNow, "scout", "helper", "peer", "Trace ready", "one")], TimeSpan.FromSeconds(2));
        var run = new SubagentSnapshot("run", "reader", "running", "", "partial", [], [], task.Elapsed, TeamTaskId: "one");
        string? cancelled = null, reassigned = null;
        var session = new TeamConsoleSession(team, [run]) { Cancel = id => cancelled = id };
        var view = new TeamConsoleView(session, new ConsoleHost());
        host.Mount(view);
        view.ShowRail("feed");
        view.SetFeedParty("helper");
        view.SetFeedQuery("TRACE");
        Assert.HasCount(1, view.FilteredMessages.ToList());
        host.Pump();
        view.SelectMember("scout");
        host.Pump();
        view.SelectTask("one");
        host.Pump();
        view.CancelSelected();
        Assert.AreEqual("run", cancelled);
        Assert.IsFalse(view.CanCancel);
        var failed = team with { Phase = "failed", Tasks = [task with { Status = "failed" }] };
        session.Update(failed, [run with { Status = "failed" }]);
        host.Pump();
        Assert.IsFalse(view.CanRetry);
        session.Retry = (id, assignee) => { reassigned = id + ":" + assignee; return "Retrying"; };
        view.Refresh();
        host.Pump();
        Assert.IsTrue(view.CanRetry);
        view.RetrySelected("helper");
        Assert.AreEqual("one:helper", reassigned);
        view.DrawerBack();
        Assert.AreEqual("scout", view.SelectedMemberTitle);
        view.CloseDrawer();
        host.Pump();
        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    private sealed class ConsoleHost : ITeamConsoleHost
    {
        public Loc Loc { get; } = new("en");
        public ResolvedModel? FindModel(string? modelId) => null;
        public string ReasoningLabel(ResolvedModel model) => "";
        public void OpenLink(Uri uri) { }
    }

    [TestMethod]
    public Task Window_ClosesOnEscapeHook() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        context.FakeUi.CreateContentEagerly = true;
        var plugin = new AiPlugin();
        await plugin.ActivateAsync(context, CancellationToken.None);
        try
        {
            await context.RecordingCommands.RunAsync($"{context.PluginId}.collaboration");
            FakePanel panel = context.FakeUi.LastPanel;
            var view = (CollaborationView)panel.CreateContent();
            host.Mount(view);
            Assert.IsTrue(panel.IsOpen);

            var esc = new RoutedEvent(EventKind.KeyDown, view.RootNode) { KeyCode = (int)VirtualKey.Escape };
            ChatPanelView.DispatchEscapeIfHooked(view, host.Arena, esc);
            await host.PumpUntilAsync(() => !panel.IsOpen);
            Assert.IsFalse(panel.IsOpen);

            host.UnmountAndAssertZeroLeaks(view);
        }
        finally
        {
            await plugin.DeactivateAsync(CancellationToken.None);
        }
    });
}
