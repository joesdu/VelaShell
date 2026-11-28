using Avalonia.Controls;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    private void InitProviderConnection()
    {
        // Use the editor's space, not the window width: the provider sidebar is resizable.
        ProviderConnectionCards.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 600;
            if (stacked == (Grid.GetRow(ProviderCredentialsCard) == 1)) return;
            ProviderConnectionCards.ColumnDefinitions = [with(stacked ? "*" : "1.12*,*")];
            ProviderConnectionCards.RowDefinitions = [with(stacked ? "Auto,Auto" : "Auto")];
            ProviderConnectionCards.RowSpacing = stacked ? 12 : 0;
            Grid.SetColumn(ProviderCredentialsCard, stacked ? 0 : 1);
            Grid.SetRow(ProviderCredentialsCard, stacked ? 1 : 0);
        };
        ProviderBaseUrlBox.TextChanged += (_, _) => RefreshProviderConnectionPreview();
        ProviderProtocolCombo.SelectionChanged += (_, _) => RefreshProviderConnectionPreview();
        // TextChanged bubbles from both the new-key box and any dynamically created pencil editor.
        ProviderKeyPanel.AddHandler(TextBox.TextChangedEvent, (_, _) => RefreshProviderConnectionPreview());
        ProviderApiKeyRows.Children.CollectionChanged += (_, _) => RefreshProviderConnectionPreview();
        RefreshProviderConnectionPreview();
    }

    private void ApplyProviderConnectionLoc()
    {
        ProviderConnectionTitle.Text = _loc["SetupConnection"];
        ProviderCredentialsTitle.Text = _loc["ProviderCredentialsTitle"];
        ProviderCredentialInheritanceHint.Text = _loc["ProviderCredentialInheritance"];
        ProviderPreviewTitle.Text = _loc["ProviderDefaultPreview"];
        ProviderPreviewHint.Text = _loc["ProviderPreviewHint"];
        RefreshProviderConnectionPreview();
    }

    private void RefreshProviderConnectionPreview()
    {
        string? address = ProviderBaseUrlBox.Text?.Trim();
        AiProvider? provider = SelectedProvider;
        bool sameOrigin = provider is not null && AiSettingsStore.SameOrigin(provider.BaseUrl, address);
        // A different origin cannot inherit any saved slot. The Add box is not part of Save:
        // it can add a key to the saved endpoint only, not to an unsaved replacement endpoint.
        bool hasKey = !string.IsNullOrWhiteSpace(PendingProviderKey)
            || sameOrigin && (!string.IsNullOrWhiteSpace(ProviderNewApiKeyBox.Text)
                || _keyRows.Any(row => ReferenceEquals(provider, row.Provider) && !string.IsNullOrWhiteSpace(row.Key)));
        (string? route, string header) = LocalRequestPreview.Format(address, (ChatProtocol)ProviderProtocolCombo.SelectedIndex, hasKey);
        ProviderPreviewRoute.Text = route ?? _loc["SetupPreviewUnavailable"];
        ProviderPreviewHeader.Text = header;
    }
}

// Both provider forms render the same protocol-level sketch; never take the credential value here.
internal static class LocalRequestPreview
{
    internal static (string? Route, string Header) Format(string? root, ChatProtocol protocol, bool hasKey, bool imageModel = false)
    {
        string? path = protocol switch
        {
            ChatProtocol.OpenAiImages => "/images/generations",
            ChatProtocol.OpenAiChatCompletions or ChatProtocol.OpenAiResponses when imageModel => "/images/generations",
            ChatProtocol.OpenAiChatCompletions => "/chat/completions",
            ChatProtocol.OpenAiResponses => "/responses",
            ChatProtocol.AnthropicMessages => "/v1/messages",
            _ => null
        };
        if (path is null) return (null, "—");
        string? route = null;
        if (Uri.TryCreate(root, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https")
        {
            // Userinfo, query and fragment can carry tokens. Never fall back to echoing raw input.
            string endpoint = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            route = AiSettingsStore.ClientBaseUrl(endpoint, protocol) + path;
        }
        string header = protocol == ChatProtocol.AnthropicMessages ? "x-api-key: " : "Authorization: Bearer ";
        return (route, header + (hasKey ? "••••••••" : "<API_KEY>"));
    }
}
