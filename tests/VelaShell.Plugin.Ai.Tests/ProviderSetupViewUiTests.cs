using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Headless WowUI + ArcDesign UI tests for <see cref="ProviderSetupView"/> and <see cref="ProviderProxyLinks"/>.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class ProviderSetupViewUiTests
{
    [TestMethod]
    public void ProxyRecommendations_ParseLinksAcrossAllFiveLocales() => WowUiHeadlessHost.Run(host =>
    {
        foreach (string locale in new[] { "en", "zh-Hans", "zh-Hant", "ja", "ko" })
        {
            var loc = new Loc(locale);
            string text = loc["SetupApiKeyOnlyNotice"];
            IReadOnlyList<ProviderProxyLinkPart> parts = ProviderProxyLinks.ParseParts(text);
            string[] urls = [.. parts.Where(p => p.Url is not null).Select(p => p.Url!)];
            Assert.AreSequenceEqual(["https://usemagpie.ai/", "https://astra-gate.si/"], urls);
            Assert.AreEqual(text, string.Concat(parts.Select(p => p.Text)));

            var notice = new ProviderProxyNotice { Title = loc["NoticeTitle"], NoticeText = text };
            host.Mount(notice);
            host.VerifyThemesAndLayout(notice);
            host.UnmountAndAssertZeroLeaks(notice);
        }
    });

    [TestMethod]
    public Task ProviderSetupView_MountsCreatesProviderAndPersistsSecret() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var settings = new AiSettings();
        int baseline = host.Arena.ActiveCount;

        var view = new ProviderSetupView(context, store, settings, new Loc("en"));
        string? changedId = null;
        view.ProviderChanged += id => changedId = id;
        host.Mount(view);
        host.VerifyThemesAndLayout(view);

        view.SelectCatalog("custom-openai");
        await view.SaveAsync();
        host.Pump();

        Assert.IsNotNull(changedId);
        Assert.HasCount(1, settings.Providers);
        AiSettings reloaded = await store.LoadAsync();
        Assert.HasCount(1, reloaded.Providers);

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public void MergeCatalogue_PreservesManualContextWindowAndAddsNewModels()
    {
        var existing = new AiModelConfig { Model = "m1", MaxInputTokens = 16000, ContextWindowIsManual = true };
        var target = new AiProvider { Models = [existing], AvailableModels = ["m1"] };
        var before = new AiProvider
        {
            Models = [new AiModelConfig { Id = existing.Id, Model = "m1", MaxInputTokens = 16000, ContextWindowIsManual = true }],
            AvailableModels = ["m1"]
        };
        var catalogue = new AiProvider
        {
            Models =
            [
                new AiModelConfig { Id = existing.Id, Model = "m1", MaxInputTokens = 128000 },
                new AiModelConfig { Model = "m2", MaxInputTokens = 64000 }
            ],
            AvailableModels = ["m1", "m2"]
        };

        ProviderSetupView.MergeCatalogue(target, before, catalogue, baseline: null, changedModels: null);

        Assert.AreEqual(16000, existing.MaxInputTokens, "Manual context window must be preserved.");
        Assert.HasCount(2, target.Models);
        Assert.Contains("m2", target.AvailableModels);
    }
}
