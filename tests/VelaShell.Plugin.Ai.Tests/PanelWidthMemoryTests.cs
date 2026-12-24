using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>AI 的呈现宽度归宿主管理,插件只负责内容和重复打开的生命周期。</summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class PanelWidthMemoryTests
{
    private static async Task<(FakePanel Panel, ChatPanelView View)> OpenChatAsync(TestPluginContext context, WowUiHeadlessHost host)
    {
        context.FakeUi.CreateContentEagerly = true;
        var plugin = new AiPlugin();
        await plugin.ActivateAsync(context, CancellationToken.None);
        await context.RecordingCommands.RunAsync($"{context.PluginId}.chat");
        FakePanel panel = context.FakeUi.LastPanel;
        var view = (ChatPanelView)panel.CreateContent();
        host.Mount(view);
        return (panel, view);
    }

    [TestMethod]
    public Task OpeningChatAgain_ActivatesTheExistingPanel() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        (FakePanel panel, ChatPanelView view) = await OpenChatAsync(context, host);
        try
        {
            await context.RecordingCommands.RunAsync($"{context.PluginId}.chat");
            Assert.HasCount(1, context.FakeUi.Panels);
            Assert.AreSame(panel, context.FakeUi.LastPanel);
            Assert.AreEqual(1, panel.ActivateCount);
        }
        finally
        {
            await view.DetachAsync();
            host.UnmountAndAssertZeroLeaks(view);
        }
    });

    [TestMethod]
    public Task LegacyPluginWidth_IsNeitherAppliedNorUpdatedByTheAiPlugin() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        await new AiSettingsStore(context).SaveAsync(new AiSettings { PanelWidthPercent = 55 });
        (FakePanel panel, ChatPanelView view) = await OpenChatAsync(context, host);
        try
        {
            Assert.AreNotEqual(0.55, panel.Options.PlacementRatio);
            panel.RaisePlacementRatioChanged(0.42);
            view.SetMode(ChatMode.Agent);
            await host.PumpUntilAsync(() => view.Settings.Mode == ChatMode.Agent);
            AiSettings saved = await new AiSettingsStore(context).LoadAsync();
            Assert.AreEqual(55, saved.PanelWidthPercent);
            Assert.AreEqual(ChatMode.Agent, saved.Mode);
        }
        finally
        {
            await view.DetachAsync();
            host.UnmountAndAssertZeroLeaks(view);
        }
    });

    [TestMethod]
    public Task WindowAndDedicatedRegion_HaveIndependentReusableHandles() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        (FakePanel panel, ChatPanelView view) = await OpenChatAsync(context, host);
        ChatPanelView? windowView = null;
        try
        {
            await context.RecordingCommands.RunAsync($"{context.PluginId}.chat-window");
            FakePanel separate = context.FakeUi.LastPanel;
            windowView = (ChatPanelView)separate.CreateContent();
            Assert.AreEqual(PanelDisplayMode.Window, separate.Options.DisplayMode);
            Assert.AreNotSame(view, windowView);
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => context.RecordingCommands.RunAsync($"{context.PluginId}.chat")));
            Assert.HasCount(2, context.FakeUi.Panels);
            Assert.AreEqual(3, panel.ActivateCount);
            Assert.AreEqual(0, separate.ActivateCount);
        }
        finally
        {
            if (windowView is not null) await windowView.DetachAsync();
            await view.DetachAsync();
            host.UnmountAndAssertZeroLeaks(view);
        }
    });

    [TestMethod]
    public Task NarrowPanel_LayoutsCleanlyAt300Px() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        (FakePanel _, ChatPanelView view) = await OpenChatAsync(context, host);
        try
        {
            host.Pump(300f, 600f);
            host.Pump(800f, 600f);
            Assert.IsFalse(view.RootNode.IsNone);
        }
        finally
        {
            await view.DetachAsync();
            host.UnmountAndAssertZeroLeaks(view);
        }
    }, width: 300f, height: 600f);
}
