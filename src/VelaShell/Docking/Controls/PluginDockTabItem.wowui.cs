using VelaShell.Controls.Controls;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>插件面板文档的停靠标签项呈现。</summary>
public partial class PluginDockTabItem
{
    private PluginDocument? PluginDoc => Document as PluginDocument;

    private bool HasTabIcon
    {
        get { _ = ModelRevision; return PluginDoc?.TabIcon is not null; }
    }

    private VectorPath? TabIconData
    {
        get { _ = ModelRevision; return PluginDoc?.TabIcon?.Path; }
    }

    private ColorGlyph? TabIconGlyph
    {
        get { _ = ModelRevision; return PluginDoc?.TabIcon?.Glyph; }
    }

    private double TabIconViewBox
    {
        get { _ = ModelRevision; return PluginDoc?.TabIcon?.ViewBoxSize ?? 24d; }
    }

    private ColorRgba? TabIconFill
    {
        get { _ = ModelRevision; return PluginDoc?.TabIcon?.Fill; }
    }

    private ColorRgba IconForeground => VelaShellDesignTokens.ResolveTokens(MountedArena).Accent;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        AttachBaseState(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        WireBaseAfterBuild(ref ctx, rootNode, ref disposables);

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    protected override IReadOnlyList<ArcMenuItem> BuildContextMenuItems()
    {
        var items = new List<ArcMenuItem>(14);
        AppendCloseMenuItems(items);
        AppendPinMenuItem(items, includeLeadingSeparator: true);
        AppendSplitAndMaximizeMenuItems(items);
        AppendTabsPositionAndMultiRowItems(items, includePositionItems: false);
        return items;
    }
}
