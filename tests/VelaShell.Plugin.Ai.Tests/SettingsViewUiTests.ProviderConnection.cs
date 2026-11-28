using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class SettingsViewUiTests
{
    [TestMethod]
    public void SupportedEndpointsHint_StaysAboveAddProviderAcrossWorkspaceTabs()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, SettingsView view, _, _) = await ShowAsync(context, TwoProviders());
            try
            {
                ContentControl note = view.GetControl<ContentControl>("PolicyNotice");
                TextBlock body = note.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Inlines?.Count > 0);
                Assert.IsTrue(body.IsEffectivelyVisible);
                Assert.HasCount(2, body.Inlines!.OfType<Avalonia.Controls.Documents.InlineUIContainer>());
                Button add = view.GetControl<Button>("AddButton");
                foreach (string? tab in new[] { "ModelsTabButton", "ConnectionTabButton" })
                {
                    Click(view.GetControl<Button>(tab));
                    await PumpAsync();
                    Assert.IsTrue(note.IsEffectivelyVisible && add.IsEffectivelyVisible);
                    Point origin = note.TranslatePoint(default, add)!.Value;
                    Assert.AreEqual(0d, origin.X, 1d);
                    Assert.IsLessThanOrEqualTo(0d, origin.Y + note.Bounds.Height);
                    Assert.IsLessThan(15d, -(origin.Y + note.Bounds.Height));
                }
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void ProviderHeader_ResultStaysLevelWithTypeWhenDescriptionWraps()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, SettingsView view, _, _) = await ShowAsync(context, TwoProviders());
            try
            {
                TextBlock type = view.GetControl<TextBlock>("WorkspaceType");
                TextBlock result = view.GetControl<TextBlock>("TestBadgeText");
                result.Text = "测试通过 · 02:42";
                view.GetControl<Border>("TestBadge").IsVisible = true;
                view.GetControl<TextBlock>("WorkspaceDescription").Text = "First line\nSecond line";
                window.UpdateLayout();
                Point middle = result.TranslatePoint(new Point(0, result.Bounds.Height / 2), type)!.Value;
                Assert.AreEqual(type.Bounds.Height / 2, middle.Y, 1d);
                Assert.IsGreaterThan(type.Bounds.Width, middle.X);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void ProviderConnectionPreview_UsesDraftProtocolAndNeverSendsCredentials()
    {
        OnUi(async () =>
        {
            await using var endpoint = new SseStub(ProbeAnswerSse);
            using var context = new TestPluginContext();
            var provider = new AiProvider { BaseUrl = endpoint.BaseUrl + "/v1" };
            var settings = new AiSettings { Providers = [provider] };
            var store = new AiSettingsStore(context);
            await store.AddProviderApiKeyAsync(settings, provider, "saved-primary");
            await store.AddProviderApiKeyAsync(settings, provider, "saved-secondary");
            (Window window, SettingsView view, _, _) = await ShowAsync(context, settings);
            try
            {
                TextBlock route = view.GetControl<TextBlock>("ProviderPreviewRoute");
                TextBlock header = view.GetControl<TextBlock>("ProviderPreviewHeader");
                TextBox address = view.GetControl<TextBox>("ProviderBaseUrlBox");
                ComboBox protocol = view.GetControl<ComboBox>("ProviderProtocolCombo");
                await WaitUntilAsync(() => header.Text == "Authorization: Bearer ••••••••");
                Assert.AreEqual(provider.BaseUrl + "/chat/completions", route.Text);

                address.Text = endpoint.BaseUrl.Replace("://", "://user:private@", StringComparison.Ordinal) + "/v1/?token=private#private";
                protocol.SelectedIndex = (int)ChatProtocol.AnthropicMessages;
                await PumpAsync();
                Assert.AreEqual(endpoint.BaseUrl + "/v1/messages", route.Text);
                Assert.AreEqual("x-api-key: ••••••••", header.Text);

                // A new origin would clear the saved slots. An explicitly staged replacement is separate.
                address.Text = "https://other.example/api";
                protocol.SelectedIndex = (int)ChatProtocol.OpenAiImages;
                await PumpAsync();
                Assert.AreEqual("https://other.example/api/images/generations", route.Text);
                Assert.AreEqual("Authorization: Bearer <API_KEY>", header.Text);
                StackPanel rows = view.GetControl<StackPanel>("ProviderApiKeyRows");
                Click(rows.GetLogicalDescendants().OfType<Button>().First(b => b.Name == "ProviderKeyEditButton"));
                rows.GetLogicalDescendants().OfType<TextBox>().First(b => b.Name == "ProviderKeyEditBox").Text = "draft-only";
                await PumpAsync();
                Assert.AreEqual("Authorization: Bearer ••••••••", header.Text);

                address.Text = "not a URI";
                await PumpAsync();
                Assert.AreEqual(new Loc("en")["SetupPreviewUnavailable"], route.Text);
                Assert.AreEqual("saved-primary", await store.GetApiKeyAsync(provider.Id));
                Assert.AreEqual(endpoint.BaseUrl + "/v1", provider.BaseUrl);
                Assert.IsEmpty(endpoint.Requests);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void ProviderConnectionCards_StackInNarrowEditorWithoutLosingDraft()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, SettingsView view, _, _) = await ShowAsync(context,
                new AiSettings { Providers = [new AiProvider { BaseUrl = "https://relay.example/v1" }] });
            try
            {
                Border endpoint = view.GetControl<Border>("ProviderEndpointCard");
                Border credentials = view.GetControl<Border>("ProviderCredentialsCard");
                TextBox key = view.GetControl<TextBox>("ProviderNewApiKeyBox");
                key.Text = "draft-only";
                window.Width = 1120;
                await PumpAsync();
                Assert.IsTrue(credentials.Bounds.X >= endpoint.Bounds.Right && endpoint.Bounds.Width > 0);
                window.Width = 640;
                await PumpAsync();
                Assert.IsTrue(credentials.Bounds.Y >= endpoint.Bounds.Bottom && endpoint.Bounds.Height > 0);
                Assert.AreEqual("draft-only", key.Text);
                Assert.AreNotEqual('\0', key.PasswordChar);
            }
            finally { window.Close(); }
        });
    }
}
