using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace VelaShell.Plugin.Ai.Configuration;

internal static class OpenAiPromptAffinity
{
    internal const string EndpointVariable = "VELASHELL_OPENAI_PROMPT_CACHE_ENDPOINT";

    // A loopback port, catalog entry or model name does not identify Magpie. Opt a gateway in
    // by its entire effective Base URL, so a model override cannot inherit a different endpoint's capability.
    internal static bool SupportsEndpoint(string baseUrl, string? optedInUrl)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/'), UriKind.Absolute, out Uri? endpoint)
            || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0) return false;
        return (endpoint.Scheme == "https" && endpoint.IdnHost == "api.openai.com" && endpoint.IsDefaultPort)
            || (Uri.TryCreate(optedInUrl?.TrimEnd('/'), UriKind.Absolute, out Uri? optedIn)
                && optedIn.UserInfo.Length == 0 && optedIn.Fragment.Length == 0 && endpoint.Equals(optedIn));
    }

    internal static void Apply(ChatOptions options, ResolvedModel model, string conversationId)
    {
        if (model.Protocol is not (ChatProtocol.OpenAiChatCompletions or ChatProtocol.OpenAiResponses)
            || !SupportsEndpoint(model.BaseUrl, Environment.GetEnvironmentVariable(EndpointVariable))) return;

        // Both IDs are local persistent identifiers. Never derive a key from a message, IM handle,
        // session target, credential or run id. Separate providers cannot correlate their keys.
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{model.Provider.Id}\0{conversationId}")));
        Func<IChatClient, object?>? previous = options.RawRepresentationFactory;
#pragma warning disable OPENAI001, SCME0001 // Responses options and the SDK's additional wire properties.
        options.RawRepresentationFactory = client =>
        {
            object? raw = previous?.Invoke(client);
            if (model.Protocol == ChatProtocol.OpenAiResponses)
            {
                CreateResponseOptions responses = raw as CreateResponseOptions ?? new CreateResponseOptions();
                responses.PromptCacheKey = key;
                return responses;
            }
            ChatCompletionOptions chat = raw as ChatCompletionOptions ?? new ChatCompletionOptions();
            // OpenAI 2.15 exposes a typed key on Responses, but not on Chat Completions.
            chat.Patch.Set("$.prompt_cache_key"u8, key);
            return chat;
        };
#pragma warning restore OPENAI001, SCME0001
    }
}
