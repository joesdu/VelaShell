using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Converters;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 会话树视图:摊平的两层分组会话树,支持展开折叠、Ctrl/Shift 多选、双击连接、
/// 单选/分组/多选右键上下文菜单与置顶/同步频道标识。
/// </summary>
public partial class SessionTreeView
{
    internal readonly record struct TreeRowItem(
        string Key,
        SessionTreeNodeViewModel Node,
        int Revision,
        EdgeInsets IndentPadding,
        ColorRgba FolderColor,
        ColorRgba StatusDotColor,
        ColorRgba SyncColor,
        ColorRgba TagFill,
        ColorRgba TagText);

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _contextOpen = new(false);
    private readonly ArcScopedState<float> _contextX = new(0f);
    private readonly ArcScopedState<float> _contextY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _contextItems = new([]);
    private readonly ArcScopedState<bool> _rootDropActive = new(false);
    private SessionTreeViewModel? _observed;

    private const string SessionDragFormat = "application/x-velashell-session";
    private const string GroupDragFormat = "application/x-velashell-group";
    // WowUI 按值比较 keyed list 的行。节点对象本身不变，按行计数才能让选中等状态刷新。
    private readonly Dictionary<SessionTreeNodeViewModel, int> _rowRevisions = [];

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public SessionTreeViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool HasNoFilterMatches { get { _ = _rev.Value; return ViewModel?.HasNoFilterMatches == true; } }
    internal static string NoFilterMatchesText => LocalizedStrings.Instance["Tree_FilterNoMatches"];

    internal bool IsContextMenuOpen => _contextOpen.Value;
    internal float ContextAnchorX => _contextX.Value;
    internal float ContextAnchorY => _contextY.Value;
    internal IReadOnlyList<ArcMenuItem> ActiveContextMenuItems => _contextItems.Value;
    internal bool RootDropActive => _rootDropActive.Value;

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    internal ColorRgba AccentColor => ChromeTheme.Tokens.Value.Accent;
    internal ColorRgba SecondaryColor => ChromeTheme.Tokens.Value.TextSecondary;
    internal ColorRgba TertiaryColor => ChromeTheme.Tokens.Value.TextTertiary;

    internal IReadOnlyList<TreeRowItem> TreeRows
    {
        get
        {
            _ = _rev.Value;
            VelaThemeTokens tokens = ChromeTheme.Tokens.Value;
            if (ViewModel is not { Rows.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<TreeRowItem>(vm.Rows.Count);
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                SessionTreeNodeViewModel node = vm.Rows[i];
                EdgeInsets padding = node.IsGroup
                    ? DepthToIndentConverter.ForGroup(node.Depth)
                    : DepthToIndentConverter.ForSession(node.ShowsAtRootIndent ? 0 : node.Depth);
                ColorRgba folderColor = node.IsFolderAccent
                    ? tokens.Accent
                    : node.IsFolderInfo
                        ? tokens.Info
                        : tokens.Warning;
                ColorRgba dotColor = node.IsConnected
                    ? tokens.StatusConnected
                    : node.IsConnecting
                        ? tokens.StatusConnecting
                        : tokens.StatusDisconnected;
                ColorRgba syncColor = ResolveSyncChannelColor(node.SyncChannelLetter, tokens);
                var (tagFill, tagText) = node.IsError
                    ? (tokens.DropTargetRemove, tokens.Error)
                    : node.IsConnecting
                        ? (tokens.DropTargetGroup, tokens.Warning)
                        : (tokens.AccentDim, tokens.Accent);

                list.Add(new TreeRowItem(
                    Key: $"{(node.IsGroup ? "g" : "s")}-{node.Id:N}-{i}",
                    Node: node,
                    Revision: _rowRevisions.GetValueOrDefault(node),
                    IndentPadding: padding,
                    FolderColor: folderColor,
                    StatusDotColor: dotColor,
                    SyncColor: syncColor,
                    TagFill: tagFill,
                    TagText: tagText));
            }
            return list;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _contextOpen.Attach(ref disposables);
        _contextX.Attach(ref disposables);
        _contextY.Attach(ref disposables);
        _contextItems.Attach(ref disposables);
        _rootDropActive.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash) with
        {
            ControlFill = ChromeTheme.Tokens.Value.BgActive
        };
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void BindViewModel(SessionTreeViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            _observed.Rows.CollectionChanged -= OnCollectionChanged;
            ClearRowSubscriptions();
            _observed.CopyToClipboard = null;
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            _observed.Rows.CollectionChanged += OnCollectionChanged;
            ObserveRows(_observed.Rows);
            _observed.CopyToClipboard = CopyToClipboardAsync;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SessionTreeNodeViewModel row) return;
        VelaUiDispatcher.Post(() =>
        {
            if (!_rowRevisions.TryGetValue(row, out int revision)) return;
            _rowRevisions[row] = revision + 1;
            _rev.Value++;
        });
    }

    private void ObserveRows(IEnumerable<SessionTreeNodeViewModel> rows)
    {
        foreach (SessionTreeNodeViewModel row in rows)
        {
            if (_rowRevisions.TryAdd(row, 0)) row.PropertyChanged += OnRowPropertyChanged;
        }
    }

    private void ClearRowSubscriptions()
    {
        foreach (SessionTreeNodeViewModel row in _rowRevisions.Keys) row.PropertyChanged -= OnRowPropertyChanged;
        _rowRevisions.Clear();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            ClearRowSubscriptions();
            if (_observed is not null) ObserveRows(_observed.Rows);
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (SessionTreeNodeViewModel row in e.OldItems)
                {
                    if (_rowRevisions.Remove(row)) row.PropertyChanged -= OnRowPropertyChanged;
                }
            }
            if (e.NewItems is not null) ObserveRows(e.NewItems.Cast<SessionTreeNodeViewModel>());
        }
        BumpRevision();
    }
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleDragStart(SessionTreeNodeViewModel node, RoutedEvent e)
    {
        if (ViewModel is not { } vm || e.DataTransfer is not { } data
            || (node.IsGroup && vm.IsFiltering))
        {
            e.PreventDefault();
            return;
        }

        data.SetData(node.IsGroup ? GroupDragFormat : SessionDragFormat, node.Id.ToString("D"));
        data.DragPreviewText = node.Name;
        data.DropEffect = DragDropEffect.Move;
        ClearDragFeedback();
    }

    private void HandleRootDragOver(RoutedEvent e)
    {
        if (e.DataTransfer is not { } data || ViewModel is not { } vm)
        {
            return;
        }

        if (TryGetDragId(data, GroupDragFormat) is { } groupId)
        {
            GroupDropTarget? target = vm.ResolveHierarchyGroupDrop(groupId, hovered: null, GroupDropPlacement.End);
            bool moves = target is { } resolved && vm.GroupDropWouldMove(groupId, resolved);
            data.DropEffect = moves ? DragDropEffect.Move : DragDropEffect.None;
            _rootDropActive.Value = moves;
            ClearGroupDropRows();
            if (moves)
            {
                e.PreventDefault();
            }
            e.StopPropagation();
            return;
        }

        if (TryGetDragId(data, SessionDragFormat) is { } sessionId)
        {
            Guid targetGroup = Guid.Empty;
            bool moves = vm.FindGroupIdOfSession(sessionId) != targetGroup;
            data.DropEffect = moves ? DragDropEffect.Move : DragDropEffect.None;
            _rootDropActive.Value = moves;
            ClearGroupDropRows();
            if (moves)
            {
                e.PreventDefault();
            }
            e.StopPropagation();
        }
    }

    private void HandleRowDragOver(SessionTreeNodeViewModel hovered, RoutedEvent e)
    {
        if (e.DataTransfer is not { } data || ViewModel is not { } vm)
        {
            return;
        }

        _rootDropActive.Value = false;
        if (TryGetDragId(data, SessionDragFormat) is { } sessionId)
        {
            Guid targetGroup = vm.ResolveDropTargetGroupId(hovered);
            bool moves = vm.FindGroupIdOfSession(sessionId) != targetGroup;
            data.DropEffect = moves ? DragDropEffect.Move : DragDropEffect.None;
            ClearGroupDropRows();
            if (moves && targetGroup != Guid.Empty)
            {
                SetDropTarget(targetGroup);
            }
            if (moves)
            {
                e.PreventDefault();
            }
            e.StopPropagation();
            return;
        }

        if (TryGetDragId(data, GroupDragFormat) is { } groupId)
        {
            GroupDropPlacement placement = ResolveGroupPlacement(hovered, e);
            GroupDropTarget? target = vm.ResolveHierarchyGroupDrop(groupId, hovered, placement);
            bool moves = target is { } resolved && vm.GroupDropWouldMove(groupId, resolved);
            data.DropEffect = moves ? DragDropEffect.Move : DragDropEffect.None;
            ClearGroupDropRows();
            if (moves && placement == GroupDropPlacement.Inside && target?.ParentGroupId is { } parentId)
            {
                SetDropTarget(parentId);
            }
            if (moves)
            {
                e.PreventDefault();
            }
            e.StopPropagation();
        }
    }

    private void HandleRootDrop(RoutedEvent e) => HandleDropCore(null, e);
    private void HandleRowDrop(SessionTreeNodeViewModel target, RoutedEvent e) => HandleDropCore(target, e);

    private void HandleDropCore(SessionTreeNodeViewModel? hovered, RoutedEvent e)
    {
        if (e.DataTransfer is not { } data || ViewModel is not { } vm)
        {
            return;
        }

        if (TryGetDragId(data, SessionDragFormat) is { } sessionId)
        {
            Guid targetGroup = hovered is null ? Guid.Empty : vm.ResolveDropTargetGroupId(hovered);
            if (vm.FindGroupIdOfSession(sessionId) == targetGroup)
            {
                ClearDragFeedback();
                e.StopPropagation();
                return;
            }
            data.DropEffect = DragDropEffect.Move;
            e.PreventDefault();
            e.StopPropagation();
            ClearDragFeedback();
            FireAndForget.Run(() => vm.MoveSessionToGroupAsync(sessionId, targetGroup));
            return;
        }

        if (TryGetDragId(data, GroupDragFormat) is { } groupId)
        {
            GroupDropPlacement placement = hovered is null
                ? GroupDropPlacement.End
                : ResolveGroupPlacement(hovered, e);
            GroupDropTarget? target = vm.ResolveHierarchyGroupDrop(groupId, hovered, placement);
            if (target is null || !vm.GroupDropWouldMove(groupId, target.Value))
            {
                ClearDragFeedback();
                e.StopPropagation();
                return;
            }
            data.DropEffect = DragDropEffect.Move;
            e.PreventDefault();
            e.StopPropagation();
            ClearDragFeedback();
            FireAndForget.Run(() => vm.MoveGroupToAsync(groupId, target.Value.ParentGroupId, target.Value.Index));
        }
    }

    private void HandleDragLeave(RoutedEvent e)
    {
        if (MountedArena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }
        LayoutRect root = arena.GetBoxModel(RootNode).BorderBox;
        if (e.PointerX < root.X || e.PointerX > root.X + root.Width
            || e.PointerY < root.Y || e.PointerY > root.Y + root.Height)
        {
            ClearDragFeedback();
        }
    }

    private void HandleDragEnd(RoutedEvent _) => ClearDragFeedback();

    private GroupDropPlacement ResolveGroupPlacement(SessionTreeNodeViewModel hovered, RoutedEvent e)
    {
        if (!hovered.IsGroup || MountedArena is not { } arena || e.CurrentTarget.IsNone || !arena.IsAlive(e.CurrentTarget))
        {
            return GroupDropPlacement.End;
        }
        LayoutRect row = arena.GetBoxModel(e.CurrentTarget).BorderBox;
        float relativeY = e.PointerY - row.Y;
        return relativeY < row.Height / 3f
            ? GroupDropPlacement.Before
            : relativeY > row.Height * 2f / 3f
                ? GroupDropPlacement.After
                : GroupDropPlacement.Inside;
    }

    private void SetDropTarget(Guid groupId)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        foreach (SessionTreeNodeViewModel row in vm.Rows)
        {
            row.IsDropTarget = row.IsGroup && row.Id == groupId;
        }
    }

    private void ClearGroupDropRows()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        foreach (SessionTreeNodeViewModel row in vm.Rows)
        {
            row.IsDropTarget = false;
        }
    }

    private void ClearDragFeedback()
    {
        _rootDropActive.Value = false;
        ClearGroupDropRows();
    }

    private static Guid? TryGetDragId(DragDataTransfer data, string format) =>
        data.TryGetData(format, out string text) && Guid.TryParse(text, out Guid id) ? id : null;

    private static async Task CopyToClipboardAsync(string text)
    {
        _ = await VelaUiHost.Clipboard.SetTextAsync(text);
    }

    private void ToggleGroup(SessionTreeNodeViewModel node)
    {
        node.IsExpanded = !node.IsExpanded;
        BumpRevision();
    }

    private void ConnectSession(SessionTreeNodeViewModel node)
    {
        if (ViewModel is { } vm)
        {
            vm.SelectedNode = node;
            vm.RequestConnect(node.Id);
        }
    }

    private void HandleGroupPointerDown(SessionTreeNodeViewModel node, RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (e.PointerButton == 2)
        {
            vm.SelectedNode = node;
            OpenContextMenu(BuildGroupMenu(vm, node), e.PointerX, e.PointerY);
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void HandleSessionPointerDown(SessionTreeNodeViewModel node, RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (e.PointerButton == 2)
        {
            vm.SelectedNode = node;
            IReadOnlyList<ArcMenuItem> menu = node.IsMultiMarked && vm.HasMultiSelection
                ? BuildMultiSelectionMenu(vm)
                : BuildSessionMenu(vm, node);
            OpenContextMenu(menu, e.PointerX, e.PointerY);
            e.PreventDefault();
            e.StopPropagation();
            return;
        }
        if (e.PointerButton != 0)
        {
            return;
        }
        bool toggleMod = (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        if ((e.Modifiers & KeyModifiers.Shift) != 0)
        {
            vm.ExtendSelectionTo(node, additive: toggleMod);
            BumpRevision();
            return;
        }
        if (toggleMod)
        {
            vm.ToggleMultiSelection(node);
            BumpRevision();
            return;
        }
        vm.StartSelectionAt(node);
        vm.SelectedNode = node;
        BumpRevision();
    }

    private void OpenContextMenu(IReadOnlyList<ArcMenuItem> items, float x, float y)
    {
        _contextItems.Value = items;
        _contextX.Value = x;
        _contextY.Value = y;
        _contextOpen.Value = true;
    }

    private void HandleContextOpenChange(bool open) => _contextOpen.Value = open;

    private static IReadOnlyList<ArcMenuItem> BuildGroupMenu(SessionTreeViewModel vm, SessionTreeNodeViewModel group)
    {
        return
        [
            new ArcMenuItem("grp-open", LocalizedStrings.Instance["Tree_OpenGroup"], ArcIconName.Play, OnSelect: () => Execute(vm.OpenGroupCommand, null)),
            new ArcMenuItem("grp-sync", LocalizedStrings.Instance["Tree_OpenGroupSynced"], ArcIconName.Link2, OnSelect: () => Execute(vm.OpenGroupInSyncChannelCommand, null)),
            new ArcMenuItem("grp-health", LocalizedStrings.Instance["Tree_HealthCheckGroup"], ArcIconName.Activity, OnSelect: () => Execute(vm.HealthCheckGroupCommand, null)),
            new ArcMenuItem("grp-rename", LocalizedStrings.Instance["Rename"], ArcIconName.Pencil, OnSelect: () => RenameGroup(vm, group)),
            new ArcMenuItem("grp-child", LocalizedStrings.Instance["Tree_NewChildGroup"], ArcIconName.FolderOpen, OnSelect: () => CreateChildGroup(vm, group)),
            ArcMenuItem.Separator("grp-sep1"),
            new ArcMenuItem("grp-up", LocalizedStrings.Instance["Tree_MoveGroupUp"], ArcIconName.ArrowUp, OnSelect: () => Execute(vm.MoveGroupUpCommand, null)),
            new ArcMenuItem("grp-down", LocalizedStrings.Instance["Tree_MoveGroupDown"], ArcIconName.ArrowDown, OnSelect: () => Execute(vm.MoveGroupDownCommand, null)),
            ArcMenuItem.Separator("grp-sep2"),
            new ArcMenuItem("grp-export", LocalizedStrings.Instance["Tree_ExportGroup"], ArcIconName.Download, OnSelect: () => Execute(vm.ExportGroupCommand, null)),
            new ArcMenuItem("grp-import", LocalizedStrings.Instance["Tree_ImportIntoGroup"], ArcIconName.Upload, OnSelect: () => Execute(vm.ImportIntoGroupCommand, null)),
            ArcMenuItem.Separator("grp-sep3"),
            new ArcMenuItem("grp-delete", LocalizedStrings.Instance["Tree_DeleteGroup"], ArcIconName.Trash2, Danger: true, OnSelect: () => Execute(vm.DeleteGroupCommand, null)),
        ];
    }

    private static List<ArcMenuItem> BuildSessionMenu(SessionTreeViewModel vm, SessionTreeNodeViewModel node)
    {
        var items = new List<ArcMenuItem>(20)
        {
            new ArcMenuItem("s-conn", LocalizedStrings.Instance["Connect"], ArcIconName.Play, OnSelect: () => Execute(vm.ConnectCommand, null)),
            new ArcMenuItem("s-newtab", LocalizedStrings.Instance["Tree_OpenInNewTab"], ArcIconName.Plus, OnSelect: () => Execute(vm.ConnectCommand, null)),
            ArcMenuItem.Separator("s-sep1"),
            new ArcMenuItem("s-edit", LocalizedStrings.Instance["Tree_EditConnection"], ArcIconName.Pencil, OnSelect: () => Execute(vm.EditSessionCommand, null)),
            new ArcMenuItem("s-dup", LocalizedStrings.Instance["Tree_DuplicateConnection"], ArcIconName.Copy, OnSelect: () => Execute(vm.DuplicateSessionCommand, null)),
        };
        if (node.HasHost)
        {
            items.Add(new ArcMenuItem("s-copyhost", LocalizedStrings.Instance["Tree_CopyHost"], ArcIconName.Copy, OnSelect: () => Execute(vm.CopyHostCommand, null)));
        }
        items.Add(new ArcMenuItem("s-export", LocalizedStrings.Instance["Tree_ExportSession"], ArcIconName.Download, OnSelect: () => Execute(vm.ExportSessionCommand, null)));
        items.Add(new ArcMenuItem("s-pin", node.PinToggleText, ArcIconName.Pin, OnSelect: () => Execute(vm.TogglePinCommand, null)));
        items.Add(ArcMenuItem.Separator("s-sep2"));
        if (node.CanOpenSftp)
        {
            items.Add(new ArcMenuItem("s-sftp", LocalizedStrings.Instance["Tree_OpenSftp"], ArcIconName.FolderOpen, OnSelect: () => Execute(vm.OpenSftpCommand, null)));
        }
        if (node.IsSshProfile)
        {
            items.Add(new ArcMenuItem("s-tunnel", LocalizedStrings.Instance["Tree_PortForwarding"], ArcIconName.ArrowUpDown, OnSelect: () => Execute(vm.PortForwardCommand, null)));
        }
        List<ArcMenuItem> moveTargets = BuildMoveToGroupChildren(vm, vm.MoveToGroupCommand, "s-move");
        items.Add(ArcMenuItem.Submenu(
            "s-move-group",
            LocalizedStrings.Instance["MoveToGroup"],
            moveTargets,
            icon: ArcIconName.FolderOpen,
            disabled: moveTargets.Count == 0));
        items.Add(new ArcMenuItem("s-diag", LocalizedStrings.Instance["Tree_Diagnostics"], ArcIconName.Activity, OnSelect: () => Execute(vm.DiagnoseCommand, null)));
        items.Add(ArcMenuItem.Separator("s-sep3"));
        items.Add(new ArcMenuItem("s-disc", LocalizedStrings.Instance["Disconnect"], ArcIconName.Unlink, Danger: true, OnSelect: () => Execute(vm.DisconnectCommand, null)));
        items.Add(ArcMenuItem.Separator("s-sep4"));
        items.Add(new ArcMenuItem("s-del", LocalizedStrings.Instance["Delete"], ArcIconName.Trash2, Danger: true, OnSelect: () => Execute(vm.DeleteSessionCommand, null)));
        return items;
    }

    private static List<ArcMenuItem> BuildMultiSelectionMenu(SessionTreeViewModel vm)
    {
        var items = new List<ArcMenuItem>(12)
        {
            new ArcMenuItem("m-open", vm.OpenSelectedText, ArcIconName.Play, OnSelect: () => Execute(vm.OpenSelectedCommand, null)),
            new ArcMenuItem("m-sync", vm.OpenSelectedInSyncChannelText, ArcIconName.Link2, OnSelect: () => Execute(vm.OpenSelectedInSyncChannelCommand, null)),
            new ArcMenuItem("m-health", vm.HealthCheckSelectedText, ArcIconName.Activity, OnSelect: () => Execute(vm.HealthCheckSelectedCommand, null)),
        };
        if (vm.IsPairSelected)
        {
            items.Add(new ArcMenuItem("m-dual", LocalizedStrings.Instance["Tree_OpenDualSftp"], ArcIconName.ArrowUpDown, OnSelect: () => Execute(vm.OpenDualSftpCommand, null)));
        }
        else if (vm.ShowDualSftpUnsupportedHint)
        {
            items.Add(new ArcMenuItem("m-dual-no", LocalizedStrings.Instance["Tree_OpenDualSftpUnsupported"], Disabled: true));
        }
        items.Add(ArcMenuItem.Separator("m-sep1"));
        List<ArcMenuItem> moveTargets = BuildMoveToGroupChildren(vm, vm.MoveSelectionToGroupCommand, "m-move");
        items.Add(ArcMenuItem.Submenu(
            "m-move-group",
            LocalizedStrings.Instance["MoveToGroup"],
            moveTargets,
            icon: ArcIconName.FolderOpen,
            disabled: moveTargets.Count == 0));
        items.Add(new ArcMenuItem("m-batch", LocalizedStrings.Instance["Tree_BatchEdit"], ArcIconName.SlidersHorizontal, OnSelect: () => Execute(vm.BatchEditCommand, null)));
        items.Add(new ArcMenuItem("m-export", LocalizedStrings.Instance["Tree_ExportSelected"], ArcIconName.Download, OnSelect: () => Execute(vm.ExportSelectedCommand, null)));
        items.Add(ArcMenuItem.Separator("m-sep2"));
        items.Add(new ArcMenuItem("m-del", vm.DeleteSelectedText, ArcIconName.Trash2, Danger: true, OnSelect: () => Execute(vm.DeleteSelectedCommand, null)));
        return items;
    }

    private static List<ArcMenuItem> BuildMoveToGroupChildren(
        SessionTreeViewModel vm,
        ICommand? moveCommand,
        string keyPrefix)
    {
        if (vm.GroupNodes is not { Count: > 0 } groups)
        {
            return [];
        }
        var children = new List<ArcMenuItem>(groups.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            SessionTreeNodeViewModel target = groups[i];
            children.Add(new ArcMenuItem(
                $"{keyPrefix}-{target.Id:N}-{i}",
                target.Name,
                OnSelect: () => Execute(moveCommand, target)));
        }
        return children;
    }

    private static void RenameGroup(SessionTreeViewModel vm, SessionTreeNodeViewModel group) => FireAndForget.Run(async () =>
    {
        string title = Strings.Get("Rename");
        string? name = await MessageDialog.PromptAsync(title, group.Name, Strings.Get("Tree_GroupNamePrompt"), owner: VelaUiHost.MainSession);
        if (name is null)
        {
            return;
        }
        bool renamed = await vm.RenameGroupAsync(group.Id, name);
        if (!renamed)
        {
            await MessageDialog.ShowMessageAsync(title, Strings.Get("Tree_RenameGroupFailed"), MessageDialogKind.Warning, owner: VelaUiHost.MainSession);
        }
    });

    private static void CreateChildGroup(SessionTreeViewModel vm, SessionTreeNodeViewModel group) => FireAndForget.Run(async () =>
    {
        string? name = await MessageDialog.PromptAsync(Strings.Get("Tree_GroupNamePrompt"), string.Empty, owner: VelaUiHost.MainSession);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await vm.CreateGroupAsync(name, group.Id);
        }
    });

    private static ColorRgba ResolveSyncChannelColor(string? letter, VelaThemeTokens tokens)
    {
        if (string.IsNullOrEmpty(letter))
        {
            return tokens.Accent;
        }
        int idx = char.ToUpperInvariant(letter[0]) - 'A';
        return idx >= 0 && idx < tokens.SyncChannels.Length ? tokens.SyncChannels[idx] : tokens.Accent;
    }

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
