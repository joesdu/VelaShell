using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>文档型连接握手完成前的占位标签呈现（环形转圈 / 断线图标 + 名称 + 关闭）。</summary>
public partial class ConnectingDockTabItem
{
    private ConnectingDocument? ConnectingDoc => Document as ConnectingDocument;

    private bool IsConnecting
    {
        get { _ = ModelRevision; return ConnectingDoc?.IsConnecting == true; }
    }

    private bool HasError
    {
        get { _ = ModelRevision; return ConnectingDoc?.HasError == true; }
    }

    private ColorRgba StatusDotColor
    {
        get
        {
            _ = ModelRevision;
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(MountedArena);
            SessionStatus status = ConnectingDoc?.Status ?? SessionStatus.Connecting;
            return VelaShellDesignTokens.StatusDotColor(status, tokens);
        }
    }

    private ColorRgba AccentColor
    {
        get { _ = ModelRevision; return ConnectingDoc?.ConnectionAccentBrush ?? VelaShellDesignTokens.Transparent; }
    }

    private ColorRgba TrackColor => VelaShellDesignTokens.ResolveTokens(MountedArena).BorderSecondary;

    private ColorRgba ErrorColor => VelaShellDesignTokens.ResolveTokens(MountedArena).Error;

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
        var items = new List<ArcMenuItem>(10);
        AppendCloseMenuItems(items);
        AppendPinMenuItem(items, includeLeadingSeparator: true);
        AppendTabsPositionAndMultiRowItems(items, includePositionItems: false);
        return items;
    }
}
