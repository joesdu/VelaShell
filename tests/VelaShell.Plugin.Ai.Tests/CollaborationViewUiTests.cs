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
        Assert.Contains("codex mcp add", view.ActiveMcpConfigSnippet);

        view.SelectMcpFormatTab("json");
        Assert.Contains("\"mcpServers\"", view.ActiveMcpConfigSnippet);
        Assert.AreEqual("json", view.ActiveMcpConfigLanguage);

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
    public Task FeishuChannel_RendersArcQrCodeVectorPathWithZeroLeaks() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        int baseline = host.Arena.ActiveCount;

        var view = new CollaborationView(context, new Loc("en"), () => Task.CompletedTask);
        host.Mount(view);
        await view.LoadAsync();

        view.SetBridgeEnabled(true);
        view.AddChannel(ChannelKind.Feishu);
        view.Channels[0].AppId = "cli_test_app_123";
        view.ApplyLoc();
        host.Pump();

        Assert.Contains("cli_test_app_123", view.Channels[0].InviteQrUrl);
        VectorPathTable? vecTable = VectorPathTable.TryGetFor(host.Arena);
        Assert.IsNotNull(vecTable);
        Assert.IsGreaterThan(0, vecTable!.Count, "ArcQrCode should emit GPU VectorPath layers.");

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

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
