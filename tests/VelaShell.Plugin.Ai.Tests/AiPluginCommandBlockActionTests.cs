using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Terminal;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// AI 助手经 SDK 2.2.2 命令块动作登记「交给 AI 分析」:支持的宿主上登记(带失败时的文字、不再占命令面板),
/// 旧宿主上不登记也不报错。
/// </summary>
[TestClass]
public sealed class AiPluginCommandBlockActionTests
{
    private const string ActionId = "velashell.ai.ask-command-block";

    [TestMethod]
    public async Task Activate_RegistersTheAskAction_WithAFailedTitle()
    {
        using var context = new TestPluginContext { PluginId = "velashell.ai" };
        var plugin = new AiPlugin();

        await plugin.ActivateAsync(context, CancellationToken.None);
        try
        {
            Assert.IsTrue(context.FakeTerminal.BlockActions.TryGetValue(ActionId, out CommandBlockActionDescriptor? action));
            var loc = new Loc(context.Host.Locale);
            Assert.AreEqual(loc["BlockActionAsk"], action.Title);
            Assert.AreEqual(loc["BlockActionAskFailed"], action.FailedTitle);
            Assert.DoesNotContain(c => c.Id == ActionId, context.RecordingCommands.Registered,
                "不再是命令面板里的命令:它只在侧栏对着一条命令块时有意义。");
        }
        finally
        {
            await plugin.DeactivateAsync(CancellationToken.None);
        }
        // 停用时的撤下由宿主做(与命令、面板同一口径,见 AiPlugin.DeactivateAsync),
        // 宿主那边见 CommandBlockActionRegistryTests / CommandBlockActionRoutingTests。
    }

    [TestMethod]
    public async Task OnAnOldHost_NothingIsRegistered_AndActivationStillSucceeds()
    {
        using var context = new TestPluginContext { PluginId = "velashell.ai" };
        context.FakeTerminal.CommandBlockActionsSupported = false;
        var plugin = new AiPlugin();

        await plugin.ActivateAsync(context, CancellationToken.None);
        try
        {
            Assert.IsEmpty(context.FakeTerminal.BlockActions);
        }
        finally
        {
            await plugin.DeactivateAsync(CancellationToken.None);
        }
    }
}
