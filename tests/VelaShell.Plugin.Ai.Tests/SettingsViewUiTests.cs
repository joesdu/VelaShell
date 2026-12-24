using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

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
        Assert.AreEqual(new Loc("en")["StatusOk"], view.StatusText);
        Assert.IsFalse(health.IsCooling(provider.Models[0].Id));

        view.SelectNav("provider:" + provider.Id);
        view.AddModelToSelectedProvider();
        Assert.HasCount(2, provider.Models);

        view.DeleteSelected();
        Assert.HasCount(1, provider.Models);

        host.UnmountAndAssertZeroLeaks(view);
    });
}
