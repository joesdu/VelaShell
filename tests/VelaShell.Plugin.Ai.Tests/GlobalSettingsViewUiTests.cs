using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
[TestCategory("Plugins")]
public sealed class GlobalSettingsViewUiTests
{
    [TestMethod]
    public Task ModelSelectionSurvivesRefreshAndWebDraftPreservesLimits() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var first = new AiModelConfig { Model = "first" };
        var second = new AiModelConfig { Model = "second" };
        var image = new AiModelConfig { Model = "image", Protocol = ChatProtocol.OpenAiImages };
        var provider = new AiProvider { Name = "Test", Models = [first, second, image] };
        var settings = new AiSettings
        {
            Providers = [provider],
            WebSearch = new WebSearchOptions { Enabled = true, MaxResults = 13, MaxFetchChars = 12345 }
        };
        await store.SaveAsync(settings);
        int baseline = host.Arena.ActiveCount;
        var view = new GlobalSettingsView(context, store, settings, new Loc("en"), s => store.SaveAsync(s), _ => { });
        host.Mount(view);
        view.SelectCandidate(second.Id);
        view.RefreshFromProviders(false);
        Assert.AreEqual(second.Id, view.CandidateId);
        view.AddFailoverModel(view.CandidateId);
        view.AddFailoverModel(first.Id);
        view.MoveFailover(1, -1);
        view.SelectImageModel(image.Id);
        view.OnWebMaxResultsChanged("invalid");
        view.OnWebAllowedHostsChanged("host1\nhost2:8080");
        host.VerifyThemesAndLayout(view, 820, 680);
        await view.SaveAsync();
        AiSettings saved = await store.LoadAsync();
        Assert.AreEqual(image.Id, saved.ImageModelId);
        Assert.AreSequenceEqual(new[] { first.Id, second.Id }, saved.FailoverChain.Select(row => row.ModelId).ToArray());
        Assert.AreEqual(13, saved.WebSearch.MaxResults);
        Assert.AreEqual(12345, saved.WebSearch.MaxFetchChars);
        Assert.AreEqual("host1\nhost2:8080", saved.WebSearch.AllowedPrivateHosts);
        view.RemoveFailover(first.Id);
        view.RemoveFailover(second.Id);
        view.AddFailoverModel(image.Id);
        Assert.IsFalse(view.CanProbeAll);
        host.UnmountAndAssertZeroLeaks(view, baseline);
    });
}
