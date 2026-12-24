using System.Text.RegularExpressions;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>A text or clickable gateway link segment inside the localized API-key notice.</summary>
internal sealed record ProviderProxyLinkPart(string Text, string? Url);

internal static partial class ProviderProxyLinks
{
    /// <summary>Splits <paramref name="text"/> into plain text and clickable gateway links (<c>Magpie</c> / <c>Astra</c>).</summary>
    public static IReadOnlyList<ProviderProxyLinkPart> ParseParts(string text)
    {
        var parts = new List<ProviderProxyLinkPart>();
        foreach (string part in GatewayRegex().Split(text))
        {
            if (part.Length == 0) continue;
            string? url = part switch
            {
                "Magpie" => "https://usemagpie.ai/",
                "Astra" => "https://astra-gate.si/",
                _ => null
            };
            parts.Add(new ProviderProxyLinkPart(part, url));
        }
        return parts;
    }

    [GeneratedRegex("(Magpie|Astra)")]
    private static partial Regex GatewayRegex();
}
