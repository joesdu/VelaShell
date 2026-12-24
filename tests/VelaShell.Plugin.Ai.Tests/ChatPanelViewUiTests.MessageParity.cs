using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    [TestMethod]
    public Task ChatPanelView_MessageParityShowsProviderModeToolDetailsAndActivity() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));

        var message = new ChatPanelView.MessageItem
        {
            Id = "assistant-1",
            IsUser = false,
            Author = "test-model",
            ProviderHint = "Stub · test-model",
            ModeHint = new Loc(context.Host.Locale)["ModeAgent"],
            StatusHint = new Loc(context.Host.Locale)["AgentCompleted"],
            Content = "The command completed."
        };
        message.Steps.Add(new ChatPanelView.ResponseStep("call-1", new ChatPanelView.ToolCallItem
        {
            Id = "call-1",
            Name = "run_command",
            Arguments = "{\"command\":\"echo parity\"}",
            Result = "parity output",
            Status = ArcAgentStepStatus.Done
        }));
        panel.ActiveConversation.Messages.Add(message);
        panel.ActiveConversation.RuntimeStatus = new Loc(context.Host.Locale)["AgentCompleted"];
        panel.ActiveConversation.RuntimeToolCalls = 1;
        panel.ActiveConversation.RuntimeSuccessfulToolCalls = 1;
        panel.ActiveConversation.RuntimeElapsed = TimeSpan.FromSeconds(1.2);
        host.Mount(panel, 520, 720);
        host.Pump(520, 720);

        string[] texts = Nodes(host.Arena, panel.RootNode)
            .Select(id => host.Arena.GetText(id) ?? "")
            .Where(text => text.Length > 0)
            .ToArray();
        Assert.Contains("Stub · test-model", texts);
        Assert.Contains(new Loc(context.Host.Locale)["ModeAgent"], texts);
        Assert.Contains("echo parity", texts);
        Assert.Contains("parity output", texts);
        Assert.IsTrue(texts.Any(text => text.Contains("Agent", StringComparison.OrdinalIgnoreCase)));

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    }, 520, 720);

    [TestMethod]
    public Task ChatPanelView_FollowUpSuggestionsRenderAsLocalisedChips() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        panel.ActiveConversation.FollowUpSuggestions.Add("Check the logs");
        host.Mount(panel, 520, 720);
        host.Pump(520, 720);

        var loc = new Loc(context.Host.Locale);
        Assert.Contains(loc["FollowUpSuggestions"], Nodes(host.Arena, panel.RootNode).Select(host.Arena.GetText));
        Assert.Contains("Check the logs", Nodes(host.Arena, panel.RootNode).Select(host.Arena.GetText));

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    }, 520, 720);

    [TestMethod]
    public void ChatPanelView_FollowUpParserCleansModelFormatting()
    {
        List<string> suggestions = ChatPanelView.ParseSuggestions("1. Check the logs\n- Show the disk usage\n\"Retry the command\"\nignored after three");

        Assert.HasCount(3, suggestions);
        Assert.AreEqual("Check the logs", suggestions[0]);
        Assert.AreEqual("Show the disk usage", suggestions[1]);
        Assert.AreEqual("Retry the command", suggestions[2]);
    }
}
