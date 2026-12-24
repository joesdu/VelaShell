using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Controls;
using VelaShell.Converters;
using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 停靠标签组控件：渲染标签条（支持顶 / 底 / 左 / 右四向停靠、单排滚动与多排换行、
/// 溢出三连钮、新建「+」与「▾」菜单钮、活动标签指示线）与通过 <see cref="ReparentingHost" />
/// 复用缓存视图的内容区。
/// </summary>
public partial class DockGroupControl
{
    private const float WheelStep = 80f;
    private const float ScrollButtonStep = 120f;

    private readonly ArcScopedState<int> _layoutRevision = new(0);
    private readonly ArcScopedState<bool> _isActivePane = new(false);
    private readonly ArcScopedState<bool> _showOverflow = new(false);
    private readonly ArcScopedState<bool> _canScrollBack = new(false);
    private readonly ArcScopedState<bool> _canScrollForward = new(false);
    private readonly ArcScopedState<bool> _canRequestNewTab = new(false);
    private readonly ArcScopedState<bool> _canRequestNewTabMenu = new(false);
    private readonly ArcScopedState<bool> _hasCustomEmptyContent = new(false);

    private readonly Dictionary<DockDocument, DockTabItemBase> _tabItems = [];
    private readonly List<DockDocument> _orderedDocs = [];
    private readonly ReparentingHost _contentHost = new();

    private NodeId _tabStripNode = NodeId.None;
    private NodeId _tabScrollNode = NodeId.None;
    private NodeId _tabsHostNode = NodeId.None;
    private NodeId _indicatorNode = NodeId.None;
    private NodeId _newTabGroupNode = NodeId.None;
    private NodeId _newTabBtnNode = NodeId.None;
    private NodeId _newTabMenuBtnNode = NodeId.None;
    private NodeId _tabListBtnNode = NodeId.None;
    private NodeId _contentSlotNode = NodeId.None;
    private NodeId _emptyActionsNode = NodeId.None;

    private Func<DockDocument, WowComponent?>? _viewResolver;
    private ArcContextMenu? _tabListMenu;
    private WowComponent? _mountedEmptyContent;
    private bool _revealActiveTab;
    private (LayoutRect Bounds, float Opacity) _indicatorGeometry;

    /// <summary>本控件承载的标签组模型。</summary>
    public DockGroup? Group { get; private set; }

    /// <summary>所属停靠工作区模型。</summary>
    public DockWorkspace? Workspace { get; private set; }

    /// <summary>所属停靠工作区控件。</summary>
    public DockWorkspaceControl? WorkspaceControl { get; private set; }

    /// <summary>标签条容器节点（供拖拽控制器命中测试）。</summary>
    internal NodeId TabStripNode => _tabStripNode;

    private DockTabsPosition StripPosition
    {
        get { _ = _layoutRevision.Value; return Group?.TabsPosition ?? DockTabsPosition.Top; }
    }

    private bool IsVerticalStrip => StripPosition.IsVertical();
    private bool IsBottomStrip => StripPosition == DockTabsPosition.Bottom;
    private bool IsLeftStrip => StripPosition == DockTabsPosition.Left;
    private bool IsRightStrip => StripPosition == DockTabsPosition.Right;

    private bool IsMultiRowTabs => !IsVerticalStrip && Workspace?.MultiRowTabs == true;

    private bool IsActivePane => _isActivePane.Value;
    private bool ShowOverflowControls => _showOverflow.Value;
    private bool CanScrollBack => _canScrollBack.Value;
    private bool CanScrollForward => _canScrollForward.Value;
    private bool CanRequestNewTab => _canRequestNewTab.Value;
    private bool CanRequestNewTabMenu => _canRequestNewTabMenu.Value;
    private bool HasCustomEmptyContent => _hasCustomEmptyContent.Value;

    private bool IsGroupEmpty
    {
        get { _ = _layoutRevision.Value; return Group is { Documents.Count: 0 }; }
    }

    private bool IsRemovableEmptyPane
    {
        get { _ = _layoutRevision.Value; return Group is { Documents.Count: 0, Parent: not null }; }
    }

    private string ScrollBackIconKey => IsVerticalStrip ? "Icon.chevron-up" : "Icon.chevron-left";
    private string ScrollForwardIconKey => IsVerticalStrip ? "Icon.chevron-down" : "Icon.chevron-right";

    private string TabListIconKey
    {
        get
        {
            if (IsLeftStrip) return "Icon.chevron-right";
            if (IsRightStrip) return "Icon.chevron-left";
            if (IsBottomStrip) return "Icon.chevron-up";
            return "Icon.chevron-down";
        }
    }

    /// <summary>注入组、工作区、工作区控件与视图解析器。</summary>
    public void Initialize(
        DockGroup group,
        DockWorkspace workspace,
        DockWorkspaceControl workspaceControl,
        Func<DockDocument, WowComponent?> viewResolver)
    {
        DetachSubscriptions();
        Group = group ?? throw new ArgumentNullException(nameof(group));
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        WorkspaceControl = workspaceControl ?? throw new ArgumentNullException(nameof(workspaceControl));
        _viewResolver = viewResolver ?? throw new ArgumentNullException(nameof(viewResolver));

        AttachSubscriptions();
        RefreshNewTabButton();
        UpdateActivePaneState();
        SyncTabs();
        UpdateContent();
        RefreshNoSessionActions();
        BumpLayoutRevision();
    }

    /// <summary>返回指定索引标签项的根节点（供拖拽控制器计算插入位置线）。</summary>
    internal NodeId GetTabNodeAt(int index)
    {
        if (index < 0 || index >= _orderedDocs.Count)
        {
            return NodeId.None;
        }
        return _tabItems.TryGetValue(_orderedDocs[index], out DockTabItemBase? tab) ? tab.RootNode : NodeId.None;
    }

    /// <summary>当工作区控件上的「+」/「▾」订阅或提示改变时刷新按钮状态。</summary>
    internal void RefreshNewTabButton()
    {
        bool available = Group is not null && WorkspaceControl?.CanRequestNewTab == true;
        bool menu = available && WorkspaceControl?.CanRequestNewTabMenu == true;
        _canRequestNewTab.Value = available;
        _canRequestNewTabMenu.Value = menu;

        if (MountedArena is { } arena)
        {
            if (available && !_newTabBtnNode.IsNone && arena.IsAlive(_newTabBtnNode))
            {
                string tip = WorkspaceControl?.NewTabToolTip ?? Strings.Get("Dock_NewTab");
                SemanticsTree.SetSemantics(arena, _newTabBtnNode, role: SemanticsRole.Button, name: tip, helpText: tip);
            }
            if (menu && !_newTabMenuBtnNode.IsNone && arena.IsAlive(_newTabMenuBtnNode))
            {
                string menuTip = Strings.Get("Dock_NewTabMenu");
                SemanticsTree.SetSemantics(arena, _newTabMenuBtnNode, role: SemanticsRole.Button, name: menuTip, helpText: menuTip);
            }
        }
    }

    /// <summary>当工作区空态快捷入口改变时重新挂载。</summary>
    internal void RefreshNoSessionActions()
    {
        bool showNoSession = Group is { Documents.Count: 0, Parent: null };
        WowComponent? custom = showNoSession ? WorkspaceControl?.ResolveEmptyWorkspaceContent() : null;
        _hasCustomEmptyContent.Value = custom is not null;

        if (MountedArena is not { } arena)
        {
            return;
        }

        if (_mountedEmptyContent is not null && !ReferenceEquals(_mountedEmptyContent, custom))
        {
            if (!_mountedEmptyContent.RootNode.IsNone && arena.IsAlive(_mountedEmptyContent.RootNode))
            {
                arena.DetachFromParent(_mountedEmptyContent.RootNode);
            }
            _mountedEmptyContent = null;
        }

        if (custom is not null && !_emptyActionsNode.IsNone && arena.IsAlive(_emptyActionsNode))
        {
            if (custom.RootNode.IsNone || !arena.IsAlive(custom.RootNode))
            {
                custom.Mount(arena, _emptyActionsNode);
            }
            else if (arena.GetTopology(custom.RootNode).Parent != _emptyActionsNode)
            {
                if (!arena.GetTopology(custom.RootNode).Parent.IsNone)
                {
                    arena.DetachFromParent(custom.RootNode);
                }
                arena.AppendChild(_emptyActionsNode, custom.RootNode);
            }
            _mountedEmptyContent = custom;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _layoutRevision.Attach(ref disposables);
        _isActivePane.Attach(ref disposables);
        _showOverflow.Attach(ref disposables);
        _canScrollBack.Attach(ref disposables);
        _canScrollForward.Attach(ref disposables);
        _canRequestNewTab.Attach(ref disposables);
        _canRequestNewTabMenu.Attach(ref disposables);
        _hasCustomEmptyContent.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;

        // 捕获阶段监听点击：点击本窗格内任意位置（含终端控件）立即将该窗格设为全局活动窗格。
        Action<RoutedEvent> onCaptureDown = HandleAnyPointerDown;
        arena.AddEventListener(rootNode, EventKind.PointerDown, onCaptureDown, useCapture: true);

        // 挂载内容宿主 ReparentingHost。
        if (!_contentSlotNode.IsNone && arena.IsAlive(_contentSlotNode))
        {
            ctx.MountChild(_contentHost, _contentSlotNode, ref disposables);
        }

        // 挂载全部标签下拉菜单。
        var listMenu = new ArcContextMenu();
        ctx.MountChild(listMenu, rootNode, ref disposables);
        _tabListMenu = listMenu;

        // 标签指示线不参与命中测试。
        if (!_indicatorNode.IsNone && arena.IsAlive(_indicatorNode))
        {
            arena.SetBoundaries(_indicatorNode, NodeBoundaryFlags.IgnoreHitTest);
        }

        // 响应式模板更新时拿到的仍是上一帧的尺寸。等布局完成再读，窗口和分屏拖动也走同一路径。
        _indicatorGeometry = default;
        if (VelaUiHost.MainSession is { } session && ReferenceEquals(session.Arena, arena))
        {
            session.FrameRendered += OnFrameRendered;
            disposables.Add(new ActionDisposable(() => session.FrameRendered -= OnFrameRendered));
        }

        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(rootNode))
            {
                arena.RemoveEventListener(rootNode, EventKind.PointerDown, onCaptureDown, useCapture: true);
            }
            DetachSubscriptions();
            _contentHost.Target = null;
            UnmountAllTabs(arena);
            if (_mountedEmptyContent is not null
                && !_mountedEmptyContent.RootNode.IsNone
                && arena.IsAlive(_mountedEmptyContent.RootNode))
            {
                arena.DetachFromParent(_mountedEmptyContent.RootNode);
                _mountedEmptyContent = null;
            }
            _tabListMenu = null;
        }));

        if (Group is not null)
        {
            SyncTabs();
            UpdateContent();
            UpdateActivePaneState();
            RefreshNewTabButton();
            RefreshNoSessionActions();
        }

        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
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

    private void HandleAnyPointerDown(RoutedEvent _)
    {
        if (Workspace is { } workspace
            && Group is { ActiveDocument: { } active }
            && !ReferenceEquals(workspace.ActiveDocument, active))
        {
            workspace.ActivateDocument(active);
        }
    }

    private void HandleTabsScroll(RoutedEvent evt)
    {
        if (MountedArena is not { } arena || _tabScrollNode.IsNone || !arena.IsAlive(_tabScrollNode))
        {
            return;
        }
        float delta = MathF.Abs(evt.DeltaY) > 0f ? evt.DeltaY : evt.DeltaX;
        if (delta == 0f)
        {
            return;
        }
        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, _tabScrollNode);
        bool vertical = IsVerticalStrip;
        float maxScroll = vertical ? state.MaxScrollY : state.MaxScrollX;
        if (maxScroll <= TabStripOverflowConverter.Epsilon)
        {
            return;
        }

        float step = MathF.Abs(delta) <= 4f ? delta * WheelStep : delta;
        ScrollTabsBy(step);
        evt.PreventDefault();
        evt.StopPropagation();
    }

    private void HandleNewTabClick()
    {
        if (Group is { } group)
        {
            WorkspaceControl?.RequestNewTab(group);
        }
    }

    private void HandleNewTabMenuClick()
    {
        if (Group is { } group)
        {
            WorkspaceControl?.RequestNewTabMenu(group, _newTabMenuBtnNode);
        }
    }

    private void HandleScrollBackClick() => ScrollTabsBy(-ScrollButtonStep);

    private void HandleScrollForwardClick() => ScrollTabsBy(ScrollButtonStep);

    private void HandleClosePaneClick()
    {
        if (Workspace is { } workspace && Group is { } group)
        {
            workspace.ClosePane(group);
        }
    }

    private void HandleTabListDropClick()
    {
        if (MountedArena is not { } arena
            || _tabListMenu is not { } menu
            || Group is not { Documents.Count: > 0 } group
            || Workspace is not { } workspace)
        {
            return;
        }

        var items = new List<ArcMenuItem>(group.Documents.Count);
        for (int i = 0; i < group.Documents.Count; i++)
        {
            DockDocument doc = group.Documents[i];
            bool isActive = ReferenceEquals(group.ActiveDocument, doc);
            DockDocument captured = doc;
            items.Add(new ArcMenuItem(
                Key: doc.Id.Length > 0 ? doc.Id : $"tab-{i}",
                Label: doc.Title,
                Icon: isActive ? ArcIconName.Check : ArcIconName.None,
                OnSelect: () => workspace.ActivateDocument(captured)));
        }

        menu.Items = items;
        LayoutRect anchor = !_tabListBtnNode.IsNone && arena.IsAlive(_tabListBtnNode)
            ? OverlayPositioner.ComputeNodeViewportRect(arena, _tabListBtnNode)
            : new LayoutRect(0f, 0f, 24f, 24f);
        menu.OpenAt(anchor.X, anchor.Bottom);
        if (menu.ActiveOverlay is { AnchorPlacement: { } request } entry
            && PortalOverlayManager.TryGetForArena(arena) is { } overlays)
        {
            OverlayPlacement placement = StripPosition switch
            {
                DockTabsPosition.Bottom => OverlayPlacement.TopRight,
                DockTabsPosition.Left => OverlayPlacement.RightBottom,
                DockTabsPosition.Right => OverlayPlacement.LeftBottom,
                _ => OverlayPlacement.BottomRight,
            };
            float available = MathF.Max(0f, request.ViewportRect.Height - 2f * request.ViewportPadding);
            if (available > 0f && request.PopupHeight > available)
            {
                request = request with { PopupHeight = available };
                LayoutStyleTable.Edit(arena, entry.ContentNode).OverflowY = OverflowMode.Scroll;
            }
            overlays.Reposition(entry, request with { AnchorRect = anchor, Placement = placement, Offset = 4f });
        }
    }

    private void ScrollTabsBy(float delta)
    {
        if (MountedArena is not { } arena || _tabScrollNode.IsNone || !arena.IsAlive(_tabScrollNode))
        {
            return;
        }
        _revealActiveTab = false;
        bool vertical = IsVerticalStrip;
        LayoutStyleTable.ScrollBy(arena, _tabScrollNode, vertical ? 0f : delta, vertical ? delta : 0f);
    }

    private void OnFrameRendered(FrameMetrics _)
    {
        if (MountedArena is not { } arena || !arena.IsAlive(_tabScrollNode))
        {
            return;
        }

        LayoutRect strip = arena.GetBoxModel(_tabStripNode).BorderBox;
        LayoutRect viewport = arena.GetBoxModel(_tabScrollNode).BorderBox;
        LayoutRect host = arena.GetBoxModel(_tabsHostNode).BorderBox;
        LayoutRect actions = CanRequestNewTab && arena.IsAlive(_newTabGroupNode)
            ? arena.GetBoxModel(_newTabGroupNode).BorderBox : default;
        bool vertical = IsVerticalStrip;
        // 用未扣除三连钮的预算判断，否则缩短标签或扩大窗格后，按钮本身会让标签始终溢出。
        bool overflow = !IsMultiRowTabs && _orderedDocs.Count > 0 && TabStripOverflowConverter.IsOverflowing(
            host.Width, host.Height, strip.Width - actions.Width, strip.Height - actions.Height, vertical);
        if (overflow != ShowOverflowControls)
        {
            _showOverflow.Value = overflow;
            _revealActiveTab = true;
        }

        LayoutRect active = Group?.ActiveDocument is { } doc && _tabItems.TryGetValue(doc, out var tab)
            ? arena.GetBoxModel(tab.RootNode).BorderBox : default;
        UpdateActiveTabIndicator(arena, viewport, active);
        if (actions.Width > 0f)
        {
            PositionNewTabButtons(arena, viewport, actions, vertical);
        }

        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, _tabScrollNode);
        float maxScroll = vertical ? state.MaxScrollY : state.MaxScrollX;
        float offset = vertical ? state.ScrollOffsetY : state.ScrollOffsetX;
        // 换边或激活时只滚到刚好可见，不干扰用户主动滚动。三连钮挂载后视口还会再缩小一次。
        if (_revealActiveTab && active.Width > 0f && active.Height > 0f)
        {
            float start = vertical ? active.Y - viewport.Y : active.X - viewport.X;
            float end = vertical ? active.Bottom - viewport.Bottom : active.Right - viewport.Right;
            offset = Math.Clamp(offset, MathF.Min(start, end), start);
            offset = Math.Clamp(offset, 0f, maxScroll);
            LayoutStyleTable.SetScrollOffset(arena, _tabScrollNode, vertical ? 0f : offset, vertical ? offset : 0f);
            _revealActiveTab = overflow && !arena.IsAlive(_tabListBtnNode);
        }
        _canScrollBack.Value = overflow && offset > TabStripOverflowConverter.Epsilon;
        _canScrollForward.Value = overflow && maxScroll - offset > TabStripOverflowConverter.Epsilon;
    }

    private void PositionNewTabButtons(NodeArena arena, LayoutRect viewport, LayoutRect actions, bool vertical)
    {
        // 按钮在视口外占位。放得下时将它移回最后一项旁，多排时跟到最后一排。
        LayoutRect last = _orderedDocs.Count == 0
            ? new LayoutRect(viewport.X, viewport.Y, 0f, vertical ? 0f : viewport.Height)
            : arena.GetBoxModel(GetTabNodeAt(_orderedDocs.Count - 1)).BorderBox;
        float dx = vertical ? 0f : MathF.Min(last.Right, viewport.Right) - actions.X;
        float dy = vertical ? MathF.Min(last.Bottom, viewport.Bottom) - actions.Y
                            : last.Y + (last.Height - actions.Height) / 2f - actions.Y;
        ref var visual = ref arena.GetVisualStyle(_newTabGroupNode);
        if (visual.TranslateX != dx || visual.TranslateY != dy)
        {
            StyleResolver.SetInlineStyle(arena, _newTabGroupNode, new StyleDeclaration { TranslateX = dx, TranslateY = dy });
        }
    }

    private void UpdateActiveTabIndicator(NodeArena arena, LayoutRect viewport, LayoutRect active)
    {
        const float thickness = VelaShellDesignTokens.TabIndicatorThickness;
        bool visible = active.Width > 0f && active.Height > 0f;
        LayoutRect line = !visible ? default : IsVerticalStrip
            ? new LayoutRect(IsLeftStrip ? viewport.Width - thickness : 0f, active.Y - viewport.Y, thickness, active.Height)
            : new LayoutRect(active.X - viewport.X, active.Y - viewport.Y, active.Width, thickness);
        float opacity = !visible ? 0f : IsActivePane ? 1f : 0.3f;
        if (_indicatorGeometry == (line, opacity))
        {
            return;
        }
        _indicatorGeometry = (line, opacity);
        StyleResolver.SetInlineStyle(arena, _indicatorNode, new StyleDeclaration
        {
            Width = line.Width,
            Height = line.Height,
            TranslateX = line.X,
            TranslateY = line.Y,
            Opacity = opacity,
        });
    }

    private void SyncTabs()
    {
        if (MountedArena is not { } arena || _tabsHostNode.IsNone || !arena.IsAlive(_tabsHostNode))
        {
            return;
        }

        IList<DockDocument> docs = Group is { } g ? g.Documents : Array.Empty<DockDocument>();

        // 1) 移除已不在本组的标签项。
        HashSet<DockDocument> live = new(docs);
        List<DockDocument>? toRemove = null;
        foreach (DockDocument existing in _tabItems.Keys)
        {
            if (!live.Contains(existing))
            {
                toRemove ??= [];
                toRemove.Add(existing);
            }
        }
        if (toRemove is not null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                DockDocument dead = toRemove[i];
                if (_tabItems.Remove(dead, out DockTabItemBase? tab))
                {
                    tab.OwnerGroupControl = null;
                    tab.Unmount(arena);
                    tab.Dispose();
                }
            }
        }

        // 2) 创建新增文档的标签项并按集合顺序排列。
        _orderedDocs.Clear();
        for (int i = 0; i < docs.Count; i++)
        {
            DockDocument doc = docs[i];
            _orderedDocs.Add(doc);
            if (!_tabItems.TryGetValue(doc, out DockTabItemBase? tab))
            {
                tab = CreateTabItem(doc);
                tab.Document = doc;
                tab.OwnerGroupControl = this;
                tab.Mount(arena, _tabsHostNode);
                _tabItems[doc] = tab;
            }
            else if (!tab.RootNode.IsNone && arena.IsAlive(tab.RootNode))
            {
                arena.MoveBefore(_tabsHostNode, tab.RootNode, NodeId.None);
            }
        }
    }

    private static DockTabItemBase CreateTabItem(DockDocument document) => document switch
    {
        TerminalDocument => new DockTabItem(),
        SftpDocumentBase => new SftpDockTabItem(),
        PluginDocument => new PluginDockTabItem(),
        PluginWorkspaceDocument => new WorkspaceDockTabItem(),
        ConnectingDocument => new ConnectingDockTabItem(),
        _ => new PluginDockTabItem()
    };

    private void UnmountAllTabs(NodeArena arena)
    {
        foreach (DockTabItemBase tab in _tabItems.Values)
        {
            tab.OwnerGroupControl = null;
            tab.Unmount(arena);
            tab.Dispose();
        }
        _tabItems.Clear();
        _orderedDocs.Clear();
    }

    private void UpdateContent()
    {
        DockDocument? active = Group?.ActiveDocument;
        WowComponent? view = active is null ? null : _viewResolver?.Invoke(active);
        _contentHost.Target = view;
        RefreshNoSessionActions();
        _revealActiveTab = true;
    }

    private void UpdateActivePaneState()
    {
        bool active = Workspace?.ActiveDocument is { } activeDoc
            && Group is { } group
            && group.Documents.Contains(activeDoc);
        _isActivePane.Value = active;
    }

    private void AttachSubscriptions()
    {
        if (Workspace is { } ws)
        {
            ws.ActiveDocumentChanged += OnWorkspaceActiveDocumentChanged;
            ws.PropertyChanged += OnWorkspacePropertyChanged;
        }
        if (Group is { } g)
        {
            g.PropertyChanged += OnGroupPropertyChanged;
            g.Documents.CollectionChanged += OnDocumentsChanged;
        }
    }

    private void DetachSubscriptions()
    {
        if (Workspace is { } ws)
        {
            ws.ActiveDocumentChanged -= OnWorkspaceActiveDocumentChanged;
            ws.PropertyChanged -= OnWorkspacePropertyChanged;
        }
        if (Group is { } g)
        {
            g.PropertyChanged -= OnGroupPropertyChanged;
            g.Documents.CollectionChanged -= OnDocumentsChanged;
        }
    }

    private void OnDocumentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncTabs();
        UpdateContent();
        UpdateActivePaneState();
        BumpLayoutRevision();
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnGroupPropertyChanged(sender, e));
            return;
        }
        if (e.PropertyName == nameof(DockGroup.ActiveDocument))
        {
            UpdateContent();
        }
        else if (e.PropertyName == nameof(DockGroup.TabsPosition))
        {
            BumpLayoutRevision();
        }
    }

    private void OnWorkspaceActiveDocumentChanged(DockDocument? document)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnWorkspaceActiveDocumentChanged(document));
            return;
        }
        UpdateActivePaneState();
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnWorkspacePropertyChanged(sender, e));
            return;
        }
        if (e.PropertyName == nameof(DockWorkspace.MultiRowTabs))
        {
            BumpLayoutRevision();
        }
    }

    private void BumpLayoutRevision()
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(BumpLayoutRevision);
            return;
        }
        _revealActiveTab = true;
        _layoutRevision.Value = _layoutRevision.Peek() + 1;
    }
}
