using System.ComponentModel;
using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Docking.Model;
using VelaShell.Themes;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>SFTP / 双栏文件停靠标签项呈现。</summary>
public partial class SftpDockTabItem
{
    private NodeId _editorNode = NodeId.None;
    private ISftpDocumentContent? _observedContent;

    private SftpDocumentBase? SftpDoc => Document as SftpDocumentBase;

    private ColorRgba StatusDotColor
    {
        get
        {
            _ = ModelRevision;
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(MountedArena);
            SessionStatus status = SftpDoc?.Content.Status ?? SessionStatus.Disconnected;
            return VelaShellDesignTokens.StatusDotColor(status, tokens);
        }
    }

    private ColorRgba AccentColor
    {
        get { _ = ModelRevision; return SftpDoc?.ConnectionAccentBrush ?? VelaShellDesignTokens.Transparent; }
    }

    private bool HasTabIcon
    {
        get { _ = ModelRevision; return SftpDoc?.TabIcon is not null; }
    }

    private VectorPath? TabIconData
    {
        get { _ = ModelRevision; return SftpDoc?.TabIcon?.Path; }
    }

    private ColorGlyph? TabIconGlyph
    {
        get { _ = ModelRevision; return SftpDoc?.TabIcon?.Glyph; }
    }

    private double TabIconViewBox
    {
        get { _ = ModelRevision; return SftpDoc?.TabIcon?.ViewBoxSize ?? 24d; }
    }

    private ColorRgba? TabIconFill
    {
        get { _ = ModelRevision; return SftpDoc?.TabIcon?.Fill; }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        AttachBaseState(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        WireBaseAfterBuild(ref ctx, rootNode, ref disposables);
        disposables.Add(new ActionDisposable(DetachContent));
    }

    protected override void OnDocumentAttached(DockDocument document)
    {
        DetachContent();
        if (document is SftpDocumentBase sftp)
        {
            _observedContent = sftp.Content;
            _observedContent.PropertyChanged += OnContentPropertyChanged;
        }
    }

    protected override void OnDocumentDetached(DockDocument document) => DetachContent();

    private void DetachContent()
    {
        if (_observedContent is not null)
        {
            _observedContent.PropertyChanged -= OnContentPropertyChanged;
            _observedContent = null;
        }
    }

    private void OnContentPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpModelRevision();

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
