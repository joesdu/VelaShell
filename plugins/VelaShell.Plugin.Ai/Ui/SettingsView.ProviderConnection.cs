using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Ui;

// Non-generic component names for the WowUI template compiler.
internal sealed class AiSettingsIndexSelect : ArcSelect<int>;
internal sealed class AiSettingsIdSelect : ArcSelect<string>;

internal static class LocalRequestPreview
{
    internal static readonly IReadOnlyList<ArcSelectOption<int>> Protocols =
    [
        new((int)ChatProtocol.OpenAiChatCompletions, "OpenAI Chat Completions"),
        new((int)ChatProtocol.OpenAiResponses, "OpenAI Responses"),
        new((int)ChatProtocol.AnthropicMessages, "Anthropic Messages"),
        new((int)ChatProtocol.OpenAiImages, "OpenAI Images")
    ];

    // Accept presence only, never a credential. Strip URL userinfo, query and fragment too.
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
            string endpoint = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            route = AiSettingsStore.ClientBaseUrl(endpoint, protocol) + path;
        }
        string header = protocol == ChatProtocol.AnthropicMessages ? "x-api-key: " : "Authorization: Bearer ";
        return (route, header + (hasKey ? "••••••••" : "<API_KEY>"));
    }

    internal static bool ValidEndpoint(string url) => !url.Contains('<', StringComparison.Ordinal)
        && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https";
}

internal static class SettingsCommit
{
    // Retry the same frozen submission only. The store rechecks the owner, URL and saved slots.
    internal static async Task<string?> SaveAsync(ConfirmOverlay? dialog, Loc loc, AiProvider provider,
        AiModelConfig? model, bool replacing, Func<IReadOnlyCollection<string>?, Task<IReadOnlyList<string>>> commit)
    {
        IReadOnlyCollection<string>? confirmation = null;
        while (true)
        {
            try
            {
                IReadOnlyList<string> cleared = await commit(confirmation);
                if (cleared.Count == 0) return loc["Saved"];
                string text = loc[replacing ? "SetupSavedOtherKeysCleared" : "SetupSavedKeysCleared"];
                return loc.WithClearedModelKeys(text, KeyResetPrompt.ClearedModels(provider, cleared, loc));
            }
            catch (AiSettingsStore.ApiKeyResetRequiredException reset) when (dialog is not null)
            {
                bool accepted = model is null
                    ? await KeyResetPrompt.AskAsync(dialog, provider, reset, confirmation is not null, loc)
                    : await KeyResetPrompt.AskModelAsync(dialog, reset, confirmation is not null, loc);
                if (!accepted) return null;
                confirmation = reset.Confirmation;
            }
        }
    }
}
