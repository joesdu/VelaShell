using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>Localized API-key-only notice card with clickable Magpie / Astra gateway links.</summary>
public sealed partial class ProviderProxyNotice
{
    internal sealed record IndexedPart(string Key, string Text, string? Url);

    internal IReadOnlyList<IndexedPart> LinkItems
    {
        get
        {
            IReadOnlyList<ProviderProxyLinkPart> parsed = ProviderProxyLinks.ParseParts(NoticeText ?? "");
            var links = new List<IndexedPart>(2);
            for (int i = 0; i < parsed.Count; i++)
            {
                if (!string.IsNullOrEmpty(parsed[i].Url))
                {
                    links.Add(new IndexedPart($"l{i}", parsed[i].Text, parsed[i].Url));
                }
            }
            return links;
        }
    }

    internal IReadOnlyList<IndexedPart> Parts
    {
        get
        {
            IReadOnlyList<ProviderProxyLinkPart> parsed = ProviderProxyLinks.ParseParts(NoticeText ?? "");
            var list = new IndexedPart[parsed.Count];
            for (int i = 0; i < parsed.Count; i++)
            {
                list[i] = new IndexedPart($"p{i}", parsed[i].Text, parsed[i].Url);
            }
            return list;
        }
    }

    private void OpenUrl(string url) => OnOpenLink?.Invoke(url);

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
