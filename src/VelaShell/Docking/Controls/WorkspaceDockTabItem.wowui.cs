using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>由插件全权渲染的会话文档（Redis / MySQL / …）的停靠标签项呈现。</summary>
public partial class WorkspaceDockTabItem
{
    private NodeId _editorNode = NodeId.None;

    private PluginWorkspaceDocument? WorkspaceDoc => Document as PluginWorkspaceDocument;

    private ColorRgba StatusDotColor
    {
        get
        {
            _ = ModelRevision;
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(MountedArena);
            SessionStatus status = WorkspaceDoc?.Status ?? SessionStatus.Disconnected;
            return VelaShellDesignTokens.StatusDotColor(status, tokens);
        }
    }

    private ColorRgba AccentColor
    {
        get { _ = ModelRevision; return WorkspaceDoc?.ConnectionAccentBrush ?? VelaShellDesignTokens.Transparent; }
    }

    private bool HasTabIcon
    {
        get { _ = ModelRevision; return WorkspaceDoc?.TabIcon is not null; }
    }

    private VectorPath? TabIconData
    {
        get { _ = ModelRevision; return WorkspaceDoc?.TabIcon?.Path; }
    }

    private ColorGlyph? TabIconGlyph
    {
        get { _ = ModelRevision; return WorkspaceDoc?.TabIcon?.Glyph; }
    }

    private double TabIconViewBox
    {
        get { _ = ModelRevision; return WorkspaceDoc?.TabIcon?.ViewBoxSize ?? 24d; }
    }

    private ColorRgba? TabIconFill
    {
        get { _ = ModelRevision; return WorkspaceDoc?.TabIcon?.Fill; }
    }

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
        if (!_editorNode.IsNone)
        {
            RegisterTitleEditorNode(_editorNode);
        }
    }
}
