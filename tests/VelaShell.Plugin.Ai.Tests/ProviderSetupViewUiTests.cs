using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Style;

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
        NodeId sidebar = Nodes(host.Arena, view.RootNode).Single(n =>
            host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-setup-sidebar")));
        Assert.AreEqual(218f, host.Arena.GetBoxModel(sidebar).BorderBox.Width, 0.1f);

        view.SelectCatalog("custom-openai");
        await view.SaveAsync();
        Assert.IsEmpty(settings.Providers);
        Assert.AreEqual(new Loc("en")["SetupNeedsBaseUrl"], view.ProgressText);
        view.OnBaseUrlChanged("https://relay.example/v1");
        view.OnApiKeyChanged("test-secret");
        Assert.AreEqual("https://relay.example/v1/chat/completions", view.Preview.Route);
        Assert.DoesNotContain("test-secret", view.Preview.Header);
        await view.SaveAsync();
        host.Pump();

        Assert.IsNotNull(changedId);
        Assert.HasCount(1, settings.Providers);
        AiSettings reloaded = await store.LoadAsync();
        Assert.HasCount(1, reloaded.Providers);
        Assert.IsEmpty(reloaded.Providers[0].Models);
        string? saved = await store.GetApiKeyAsync(changedId);
        Assert.AreEqual("test-secret", saved);
        Assert.IsEmpty(view.ApiKeyValue);
        Assert.IsFalse(view.HasUnsavedInput);
        view.OnBaseUrlChanged("https://new.example/v1");
        Assert.Contains("<API_KEY>", view.Preview.Header);
        Task pending = view.SaveAsync();
        await host.PumpUntilAsync(() => view.Confirmation?.IsOpen == true);
        view.Confirmation!.Dismiss();
        await pending;
        Assert.AreEqual("https://relay.example/v1", settings.Providers[0].BaseUrl);
        Assert.IsTrue(view.HasUnsavedInput);
        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public void LocalPreview_StripsSecretsAndUsesProtocolPaths()
    {
        const string url = "https://user:password@relay.example/v1/?token=private#fragment";
        var anthropic = LocalRequestPreview.Format(url, ChatProtocol.AnthropicMessages, true);
        Assert.AreEqual("https://relay.example/v1/messages", anthropic.Route);
        Assert.StartsWith("x-api-key:", anthropic.Header);
        Assert.AreEqual("https://relay.example/v1/responses", LocalRequestPreview.Format(url, ChatProtocol.OpenAiResponses, false).Route);
        Assert.IsNull(LocalRequestPreview.Format("file:///invalid", ChatProtocol.OpenAiImages, false).Route);
    }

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

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root)
    {
        for (NodeId node = arena.GetTopology(root).FirstChild; !node.IsNone; node = arena.GetTopology(node).NextSibling)
        {
            yield return node;
            foreach (NodeId child in Nodes(arena, node)) yield return child;
        }
    }
}
