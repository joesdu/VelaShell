using Avalonia.Controls;
using Avalonia.VisualTree;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class SettingsViewUiTests
{
    private static async Task OpenModelDetailRowAsync(SettingsView view, AiModelConfig model)
    {
        if (!view.GetControl<StackPanel>("ProviderModelsWorkspace").IsVisible)
            Click(view.GetControl<Button>("ModelsTabButton"));
        await PumpAsync();
        Click(view.GetControl<ItemsControl>("ProviderModelsList").GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("inventoryRow") && b.DataContext is WorkspaceModelRow row && row.Model == model));
        await PumpAsync();
    }

    [TestMethod]
    public void ModelDetailTabs_KeepOneDraftAcrossTabsAndRefresh_AndReopenOnCallSettings()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            AiSettings settings = TwoProviders();
            AiProvider provider = settings.Providers[0];
            provider.BaseUrl = "https://unshown-user@relay.example:8443/v1?q=hidden#fragment";
            AiModelConfig model = provider.Models[0];
            (Window window, SettingsView view, _, _) = await ShowAsync(context, settings);
            try
            {
                await OpenModelDetailRowAsync(view, model);
                TabControl tabs = view.GetControl<TabControl>("ModelDetailTabs");
                Assert.AreEqual(0, tabs.SelectedIndex);
                view.GetControl<TextBox>("ModelBox").Text = "edited-model";
                view.GetControl<TextBox>("ProviderPromptBox").Text = "model prompt";
                tabs.SelectedIndex = 1;
                view.GetControl<TextBox>("StopBox").Text = "first\nsecond";
                view.GetControl<TextBox>("PriceCachedBox").Text = "3";
                tabs.SelectedIndex = 2;
                await PumpAsync();
                Assert.IsFalse(view.GetControl<CheckBox>("ModelOverrideCheck").IsChecked);
                Assert.AreEqual("https://relay.example:8443/v1  ·  OpenAI Chat Completions",
                    view.GetControl<TextBlock>("ModelInheritedEndpoint").Text);
                view.RefreshCatalogModels();
                await PumpAsync();
                Assert.AreEqual(2, tabs.SelectedIndex);
                Assert.AreNotEqual("edited-model", model.Model);
                Click(view.GetControl<Button>("SaveButton"));
                await WaitUntilAsync(() => view.GetControl<TextBlock>("StatusText").Text == new Loc("en")["Saved"]);
                Assert.AreEqual("edited-model", model.Model);
                Assert.AreEqual("model prompt", model.SystemPrompt);
                Assert.AreEqual("first\nsecond", model.StopSequences);
                Assert.AreEqual(3d, model.CachedInputPricePerMillion);
                Click(view.GetControl<Button>("BackToProviderButton"));
                await PumpAsync();
                await OpenModelDetailRowAsync(view, provider.Models[1]);
                Assert.AreEqual(0, tabs.SelectedIndex);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void DisablingModelOverrides_ProbeAndSaveUseProviderWithoutForwardingModelKey()
    {
        OnUi(async () =>
        {
            await using var providerHost = new SseStub(ProbeAnswerSse);
            await using var overrideHost = new SseStub(ProbeAnswerSse);
            using var context = new TestPluginContext();
            var model = new AiModelConfig
            {
                Model = "m",
                BaseUrlOverride = overrideHost.BaseUrl,
                Protocol = ChatProtocol.AnthropicMessages,
                HasOwnApiKey = true
            };
            var provider = new AiProvider { BaseUrl = providerHost.BaseUrl, Models = [model] };
            var settings = new AiSettings { Providers = [provider] };
            var store = new AiSettingsStore(context);
            await store.AddProviderApiKeyAsync(settings, provider, "provider-slot");
            await store.SetApiKeyAsync(model.Id, "model-slot");
            (Window window, SettingsView view, _, _) = await ShowAsync(context, settings);
            try
            {
                await OpenModelDetailRowAsync(view, model);
                TabControl tabs = view.GetControl<TabControl>("ModelDetailTabs");
                tabs.SelectedIndex = 2;
                CheckBox overrides = view.GetControl<CheckBox>("ModelOverrideCheck");
                Assert.IsTrue(overrides.IsChecked);
                overrides.IsChecked = false;
                tabs.SelectedIndex = 1;
                Assert.IsFalse(view.GetControl<StackPanel>("PromptCachePanel").IsVisible);
                Assert.IsTrue(view.GetControl<TextBox>("TemperatureBox").IsEnabled);
                await StartTestAsync(view).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.AreEqual("Bearer provider-slot", providerHost.Authorizations.Single());
                Assert.IsEmpty(overrideHost.Requests);
                Assert.AreEqual("model-slot", await store.GetApiKeyAsync(model.Id));
                tabs.SelectedIndex = 2;
                overrides.IsChecked = true;
                Assert.AreEqual(overrideHost.BaseUrl, view.GetControl<TextBox>("BaseUrlBox").Text);
                Assert.IsTrue(view.GetControl<StackPanel>("PromptCachePanel").IsVisible);
                overrides.IsChecked = false;
                Click(view.GetControl<Button>("SaveButton"));
                await WaitUntilAsync(() => view.GetControl<TextBlock>("StatusText").Text == new Loc("en")["Saved"]);
                Assert.IsFalse(model.HasOwnApiKey);
                Assert.IsNull(model.BaseUrlOverride);
                Assert.IsNull(model.Protocol);
                Assert.IsNull(await store.GetApiKeyAsync(model.Id));
                Assert.AreEqual("provider-slot", await store.GetApiKeyAsync(provider.Id));
            }
            finally { window.Close(); }
        });
    }
}
