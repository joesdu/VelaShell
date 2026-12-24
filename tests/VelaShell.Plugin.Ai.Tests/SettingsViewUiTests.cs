using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Headless WowUI + ArcDesign UI tests for <see cref="SettingsView"/>: custom endpoint store switch,
/// cross-origin override warnings, provider/model CRUD, and probe connectivity.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class SettingsViewUiTests
{
    private const string ProbeAnswerSse =
        "data: {\"id\":\"1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    [TestMethod]
    public Task CustomEndpoint_HasAStoreSwitch_AndOfficialEntryDoesNot() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiProvider custom = ProviderCatalog.Find("custom-openai")!.CreateProvider();
        custom.BaseUrl = "https://relay.example/v1";
        custom.DefaultProtocol = ChatProtocol.OpenAiResponses;
        AiProvider official = ProviderCatalog.Find("openai")!.CreateProvider();
        var settings = new AiSettings { Providers = [custom, official], ActiveModelId = custom.Models[0].Id };
        await store.SaveAsync(settings);

        int baseline = host.Arena.ActiveCount;
        var view = new SettingsView(context, store, settings, new Loc("en"), () => { });
        host.Mount(view);
        host.VerifyThemesAndLayout(view);
        NodeId sidebar = Nodes(host.Arena, view.RootNode).Single(n =>
            host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-set-sidebar")));
        Assert.AreEqual(248f, host.Arena.GetBoxModel(sidebar).BorderBox.Width, 0.1f);

        view.SelectNav("provider:" + custom.Id);
        Assert.IsTrue(view.ShowCustomStoreSwitch);
        Assert.IsFalse(view.CustomStoreValue);

        view.SelectNav("provider:" + official.Id);
        Assert.IsFalse(view.ShowCustomStoreSwitch);

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task CrossOriginOverride_WarnsOnProviderAndModelForms() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var elsewhere = new AiModelConfig { Name = "Elsewhere", Model = "m", BaseUrlOverride = "https://other.example/v1" };
        var provider = new AiProvider
        {
            Name = "Primary",
            BaseUrl = "https://relay.example/v1",
            Models = [new AiModelConfig { Model = "home" }, elsewhere]
        };
        var settings = new AiSettings { Providers = [provider], ActiveModelId = elsewhere.Id };
        await store.SaveAsync(settings);

        var loc = new Loc("en");
        var view = new SettingsView(context, store, settings, loc, () => { });
        host.Mount(view);

        view.SelectNav("provider:" + provider.Id);
        Assert.AreEqual(loc.F("CrossOriginModelsNoKey", "Elsewhere"), view.CrossOriginModelsWarning);

        view.SelectNav("model:" + elsewhere.Id);
        Assert.IsTrue(view.ShowCrossOriginKeyWarning);
        Assert.IsTrue(SettingsView.IsCrossOrigin("https://relay.example/v1", "https://other.example/v1"));
        Assert.IsFalse(SettingsView.IsCrossOrigin("https://relay.example/v1", "https://RELAY.example:443/v2"));

        host.UnmountAndAssertZeroLeaks(view);
    });

    [TestMethod]
    public Task InventoryAndDetailEditsPreserveRuntimeOrderAndAutomaticLimits() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var first = new AiModelConfig { Name = "One", Model = "alpha" };
        var second = new AiModelConfig { Name = "Two", Model = "beta" };
        var provider = new AiProvider { Name = "Test", BaseUrl = "https://relay.example/v1", Models = [first, second] };
        var settings = new AiSettings { Providers = [provider], ActiveModelId = first.Id };
        await store.SaveAsync(settings);
        int baseline = host.Arena.ActiveCount;
        var view = new SettingsView(context, store, settings, new Loc("en"), () => { });
        host.Mount(view);
        view.ReloadFromCatalog(provider.Id);
        host.Pump();
        Assert.HasCount(1, view.NavItems);
        view.FilterInventory("BETA");
        host.Pump();
        Assert.IsFalse(view.InventoryRows.Single().CanReorder);
        await view.MoveInventoryAsync(second.Id, -1);
        Assert.IsNull(provider.InventoryModelOrder);
        view.FilterInventory("");
        await view.MoveInventoryAsync(second.Id, -1);
        Assert.AreEqual(second.Id, view.InventoryRows[0].Model.Id);
        view.SelectNav("model:" + first.Id);
        view.SelectDetails(1);
        view.SetTemperature("0.5");
        view.SetCachedPrice("0.25");
        host.Pump();
        view.SelectDetails(2);
        view.OnModelOverrideChanged(true);
        view.SelectOverrideProtocol((int)ChatProtocol.AnthropicMessages);
        host.VerifyThemesAndLayout(view);
        await view.SaveAsync();
        AiSettings saved = await store.LoadAsync();
        AiModelConfig model = saved.Providers[0].Models[0];
        Assert.AreEqual(first.Id, model.Id);
        Assert.AreEqual(first.Id, saved.ActiveModelId);
        Assert.AreEqual(0.5f, model.Temperature);
        Assert.AreEqual(0.25, model.CachedInputPricePerMillion);
        Assert.AreEqual(ChatProtocol.AnthropicMessages, model.Protocol);
        Assert.IsFalse(model.ContextWindowIsManual);
        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task SettingsView_AddModelTestAndDeletePersistCleanly() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(ProbeAnswerSse);
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var provider = new AiProvider
        {
            Name = "LocalStub",
            BaseUrl = stub.BaseUrl,
            DefaultProtocol = ChatProtocol.OpenAiChatCompletions,
            Models = [new AiModelConfig { Name = "M1", Model = "m1" }]
        };
        var settings = new AiSettings { Providers = [provider], ActiveModelId = provider.Models[0].Id };
        await store.SaveAsync(settings);
        await store.SetApiKeyAsync(provider.Id, "sk-probe");

        var health = new ProviderHealth();
        var view = new SettingsView(context, store, settings, new Loc("en"), () => { }, health);
        host.Mount(view);

        view.SelectNav("model:" + provider.Models[0].Id);
        await view.TestSelectedModelAsync();
        Assert.AreEqual(new Loc("en")["DotPassed"], view.StatusText);
        Assert.IsFalse(health.IsCooling(provider.Models[0].Id));

        view.SelectNav("provider:" + provider.Id);
        await view.AddModelAsync();
        Assert.HasCount(2, provider.Models);
        Task deletion = view.DeleteAsync(view.SelectedModel);
        await host.PumpUntilAsync(() => view.Confirmation?.IsOpen == true);
        view.Confirmation!.Accept();
        await host.PumpUntilAsync(() => view.Confirmation.IsOpen);
        view.Confirmation.Accept();
        await deletion;
        Assert.HasCount(1, provider.Models);
        Assert.IsTrue(view.Inventory);

        host.UnmountAndAssertZeroLeaks(view);
    });

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root)
    {
        for (NodeId node = arena.GetTopology(root).FirstChild; !node.IsNone; node = arena.GetTopology(node).NextSibling)
        {
            yield return node;
            foreach (NodeId child in Nodes(arena, node)) yield return child;
        }
    }
}
