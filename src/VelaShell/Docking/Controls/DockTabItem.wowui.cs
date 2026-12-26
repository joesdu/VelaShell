using System.ComponentModel;
using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Services;
using VelaShell.Themes;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>终端专用停靠标签项（含同步输入频道徽章、连接状态点、强调色条、协议图标与管理员盾牌）。</summary>
public partial class DockTabItem
{
    private NodeId _editorNode = NodeId.None;
    private TerminalTabViewModel? _observedTerminal;

    private TerminalTabViewModel? Terminal => (Document as TerminalDocument)?.Terminal;

    private bool IsInSyncChannel
    {
        get { _ = ModelRevision; return Terminal?.IsInSyncChannel == true; }
    }

    private string SyncChannelLetter
    {
        get { _ = ModelRevision; return Terminal?.SyncChannelLetter ?? string.Empty; }
    }

    private ColorRgba SyncChannelColor
    {
        get
        {
            _ = ModelRevision;
            return Terminal?.SyncChannel is { } ch
                ? SyncInputChannels.ColorFor(ch)
                : VelaShellDesignTokens.Transparent;
        }
    }

    private ColorRgba StatusDotColor
    {
        get
        {
            _ = ModelRevision;
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(MountedArena);
            SessionStatus status = Terminal?.ConnectionStatus ?? SessionStatus.Disconnected;
            return VelaShellDesignTokens.StatusDotColor(status, tokens);
        }
    }

    private bool HasAccentBar
    {
        get { _ = ModelRevision; return Terminal?.Profile is not null; }
    }

    private ColorRgba AccentColor
    {
        get
        {
            _ = ModelRevision;
            return Terminal?.Profile is { } profile
                ? ConnectionAccent.ColorForProfile(profile)
                : VelaShellDesignTokens.Transparent;
        }
    }

    private bool HasTabIcon
    {
        get { _ = ModelRevision; return Terminal?.TabIcon is not null; }
    }

    private VectorPath? TabIconData
    {
        get { _ = ModelRevision; return Terminal?.TabIcon?.Path; }
    }

    private ColorGlyph? TabIconGlyph
    {
        get { _ = ModelRevision; return Terminal?.TabIcon?.Glyph; }
    }

    private double TabIconViewBox
    {
        get { _ = ModelRevision; return Terminal?.TabIcon?.ViewBoxSize ?? 24d; }
    }

    private ColorRgba? TabIconFill
    {
        get { _ = ModelRevision; return Terminal?.TabIcon?.Fill; }
    }

    private bool IsElevatedLocalShell
    {
        get { _ = ModelRevision; return Terminal?.IsElevatedLocalShell == true; }
    }

    private ColorRgba WarningColor => VelaShellDesignTokens.ResolveTokens(MountedArena).Warning;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        AttachBaseState(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        WireBaseAfterBuild(ref ctx, rootNode, ref disposables);
        BindMonitorHover(ref disposables);
        disposables.Add(new ActionDisposable(DetachTerminal));
    }

    protected override void OnDocumentAttached(DockDocument document)
    {
        DetachTerminal();
        if (document is TerminalDocument termDoc)
        {
            _observedTerminal = termDoc.Terminal;
            _observedTerminal.PropertyChanged += OnTerminalPropertyChanged;
        }
    }

    protected override void OnDocumentDetached(DockDocument document) => DetachTerminal();

    private void DetachTerminal()
    {
        DismissMonitor();
        _observedTerminal?.PropertyChanged -= OnTerminalPropertyChanged;
        _observedTerminal = null;
    }

    private void OnTerminalPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpModelRevision();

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

    protected override IReadOnlyList<ArcMenuItem> BuildContextMenuItems()
    {
        var items = new List<ArcMenuItem>(24);
        TerminalTabViewModel? term = Terminal;

        if (term is { IsSshTerminal: true })
        {
            items.Add(new ArcMenuItem(
                "ssh-info",
                Strings.Get("SshInfo_Menu"),
                ArcIconName.Info,
                Disabled: !term.IsConnected,
                OnSelect: () => term.RequestConnectionInfo()));
            items.Add(ArcMenuItem.Separator("sep-ssh"));
        }

        if (term is { CanJoinSyncChannel: true })
        {
            ArcMenuItem ChannelItem(string key, string labelKey, SyncInputChannel ch) => new(
                key,
                Strings.Get(labelKey),
                LeadingColor: SyncInputChannels.ColorFor(ch),
                Checked: term.SyncChannel == ch,
                OnSelect: () => term.JoinSyncChannel(ch));

            IReadOnlyList<ArcMenuItem> syncChildren =
            [
                ChannelItem("sync-a", "SyncInput_JoinChannelA", SyncInputChannel.A),
                ChannelItem("sync-b", "SyncInput_JoinChannelB", SyncInputChannel.B),
                ChannelItem("sync-c", "SyncInput_JoinChannelC", SyncInputChannel.C),
                ChannelItem("sync-d", "SyncInput_JoinChannelD", SyncInputChannel.D),
                ChannelItem("sync-e", "SyncInput_JoinChannelE", SyncInputChannel.E),
                ChannelItem("sync-f", "SyncInput_JoinChannelF", SyncInputChannel.F),
                ArcMenuItem.Separator("sep-sync-mgr"),
                new ArcMenuItem("sync-mgr", Strings.Get("ChannelManager_Title"), ArcIconName.Link2, OnSelect: () => OwnerGroupControl?.WorkspaceControl?.RequestOpenChannelManager()),
                new ArcMenuItem("sync-leave", Strings.Get("SyncInput_LeaveAll"), ArcIconName.Unlink, OnSelect: () => term.LeaveSyncChannel()),
            ];
            items.Add(ArcMenuItem.Submenu("sync-menu", Strings.Get("SyncInput_Menu"), syncChildren, icon: ArcIconName.Link2));
            items.Add(ArcMenuItem.Separator("sep-sync"));
        }

        AppendCloseMenuItems(items);
        items.Add(ArcMenuItem.Separator("sep-rename"));
        items.Add(new ArcMenuItem("rename", Strings.Get("Dock_RenameTab"), ArcIconName.Pencil, OnSelect: RenameTab));
        if (HasCustomTitle)
        {
            items.Add(new ArcMenuItem("reset-title", Strings.Get("Dock_ResetTabTitle"), ArcIconName.Undo2, OnSelect: ResetTabTitle));
        }
        AppendPinMenuItem(items, includeLeadingSeparator: false);
        AppendSplitAndMaximizeMenuItems(items);
        AppendTabsPositionAndMultiRowItems(items, includePositionItems: true);
        return items;
    }
}
