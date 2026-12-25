using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Controls.Themes;
using VelaShell.Docking.Model;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 终端工作区控件（<see cref="ArcComponentBase" />）：
/// 递归渲染 <see cref="DockWorkspace" /> 布局树（<see cref="DockSplit" /> → 水平 / 垂直弹性分栏 + 可拖拽 5px 分割条，
/// 拖动实时回写 <see cref="DockNode.Proportion" />，双击均分；<see cref="DockGroup" /> → <see cref="DockGroupControl" />）。
/// 按文档缓存 <see cref="WowComponent" />，切换标签或分屏重建仅重新收养而不重建底层终端控件。
/// </summary>
public sealed class DockWorkspaceControl : ArcComponentBase
{
    private readonly Dictionary<DockDocument, WowComponent> _views = [];
    private readonly List<DockSplit> _observedSplits = [];
    private readonly List<DockGroupControl> _groupControls = [];
    private readonly List<(DockNode Node, NodeId WrapperNode, bool Horizontal)> _observedTracks = [];
    private readonly List<IDisposable> _treeDisposables = [];

    private DockWorkspace? _workspace;
    private Action<DockGroup>? _newTabRequested;
    private Action<DockGroup, NodeId>? _newTabMenuRequested;
    private string? _newTabToolTip;
    private WowComponent? _emptyWorkspaceContent;
    private Func<WowComponent>? _emptyWorkspaceContentFactory;
    private NodeId _treeHostNode = NodeId.None;

    /// <summary>构造工作区控件，并初始化拖拽控制器与拖拽指示覆盖层。</summary>
    public DockWorkspaceControl()
    {
        DragController = new DockDragController(this);
        Overlay = new DockDropOverlay();
    }

    /// <summary>当前渲染的停靠布局树；更换后重新构建整棵布局树并清理旧视图缓存。</summary>
    public DockWorkspace? Workspace
    {
        get => _workspace;
        set
        {
            if (ReferenceEquals(_workspace, value))
            {
                return;
            }
            DetachWorkspace();
            _workspace = value;
            AttachWorkspace();
            Rebuild();
        }
    }

    /// <summary>某个窗格标签条上的「+」被按下时触发，参数为目标标签组。</summary>
    public event Action<DockGroup>? NewTabRequested
    {
        add
        {
            _newTabRequested += value;
            RefreshNewTabButtons();
        }
        remove
        {
            _newTabRequested -= value;
            RefreshNewTabButtons();
        }
    }

    /// <summary>某个窗格标签条上的「▾」新建菜单钮被按下时触发，参数为目标标签组与锚点 <see cref="NodeId" />。</summary>
    public event Action<DockGroup, NodeId>? NewTabMenuRequested
    {
        add
        {
            _newTabMenuRequested += value;
            RefreshNewTabButtons();
        }
        remove
        {
            _newTabMenuRequested -= value;
            RefreshNewTabButtons();
        }
    }

    /// <summary>右键菜单请求打开同步输入频道管理窗口时触发。</summary>
    public event Action? OpenChannelManagerRequested;

    /// <summary>标签就地重命名完成或取消后触发，供宿主恢复终端键盘焦点。</summary>
    public event Action? TabRenameCompleted;

    /// <summary>「+」按钮的悬停提示与无障碍名称；为 null 时使用本地化的「新建标签页」。</summary>
    public string? NewTabToolTip
    {
        get => _newTabToolTip;
        set
        {
            if (string.Equals(_newTabToolTip, value, StringComparison.Ordinal))
            {
                return;
            }
            _newTabToolTip = value;
            RefreshNewTabButtons();
        }
    }

    /// <summary>整个工作区为空时展示的自定义快捷入口组件（直接实例）。</summary>
    public WowComponent? EmptyWorkspaceContent
    {
        get => _emptyWorkspaceContent;
        set
        {
            if (ReferenceEquals(_emptyWorkspaceContent, value))
            {
                return;
            }
            _emptyWorkspaceContent = value;
            RefreshNoSessionActions();
        }
    }

    /// <summary>整个工作区为空时按需构造快捷入口组件的工厂委托。</summary>
    public Func<WowComponent>? EmptyWorkspaceContentFactory
    {
        get => _emptyWorkspaceContentFactory;
        set
        {
            if (ReferenceEquals(_emptyWorkspaceContentFactory, value))
            {
                return;
            }
            _emptyWorkspaceContentFactory = value;
            RefreshNoSessionActions();
        }
    }

    /// <summary>标签拖拽状态机。</summary>
    internal DockDragController DragController { get; }

    /// <summary>铺满工作区的拖拽放置区域 / 插入线指示覆盖层。</summary>
    internal DockDropOverlay Overlay { get; }

    /// <summary>当前可视树中的全部标签组控件（供拖拽命中测试）。</summary>
    internal IReadOnlyList<DockGroupControl> GroupControls => _groupControls;

    /// <summary>当前已挂载的 <see cref="NodeArena" />（供拖拽控制器使用）。</summary>
    internal NodeArena? ActiveArena => MountedArena;

    /// <summary>是否有订阅方处理新建标签请求。</summary>
    internal bool CanRequestNewTab => _newTabRequested is not null;

    /// <summary>是否有订阅方处理新建标签下拉菜单请求。</summary>
    internal bool CanRequestNewTabMenu => _newTabMenuRequested is not null;

    /// <summary>解析当前空工作区快捷入口组件。</summary>
    internal WowComponent? ResolveEmptyWorkspaceContent() =>
        _emptyWorkspaceContent ?? _emptyWorkspaceContentFactory?.Invoke();

    /// <summary>触发新建标签请求：先激活目标组中的活动文档，再通知宿主。</summary>
    internal void RequestNewTab(DockGroup group)
    {
        if (Workspace is { } workspace && group.ActiveDocument is { } active)
        {
            workspace.ActivateDocument(active);
        }
        _newTabRequested?.Invoke(group);
    }

    /// <summary>触发新建标签下拉菜单请求：先激活目标组中的活动文档，再通知宿主与锚点节点。</summary>
    internal void RequestNewTabMenu(DockGroup group, NodeId anchorNode)
    {
        if (Workspace is { } workspace && group.ActiveDocument is { } active)
        {
            workspace.ActivateDocument(active);
        }
        _newTabMenuRequested?.Invoke(group, anchorNode);
    }

    /// <summary>通知宿主打开同步频道管理器。</summary>
    internal void RequestOpenChannelManager() => OpenChannelManagerRequested?.Invoke();

    /// <summary>通知宿主标签就地重命名已结束。</summary>
    internal void NotifyTabRenameCompleted() => TabRenameCompleted?.Invoke();

    /// <summary>文档视图缓存：每个文档仅创建一次，文档离开工作区时才释放销毁。</summary>
    internal WowComponent? ViewFor(DockDocument document)
    {
        if (_views.TryGetValue(document, out WowComponent? view))
        {
            return view;
        }
        if (document is IDockViewProvider provider)
        {
            view = provider.CreateView();
            _views[document] = view;
            return view;
        }
        return null;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        AttachArena(arena);

        NodeId root = ctx.CreateElement(ElementTag.Div, "DockWorkspaceControl");
        NodeId treeHost = ctx.CreateElement(ElementTag.Div, "DockWorkspaceControl.TreeHost");
        ctx.AttachChild(root, treeHost);
        _treeHostNode = treeHost;

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.SetOverflow(OverflowMode.Hidden);

        ref ExtendedLayoutStyle hostExt = ref LayoutStyleTable.Edit(arena, treeHost);
        hostExt.SetOverflow(OverflowMode.Hidden);
        hostExt.MinWidth = LayoutLength.Px(0f);
        hostExt.MinHeight = LayoutLength.Px(0f);

        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
        {
            FlexGrow = 1f,
            WidthLength = CssLength.Percent(100f),
            HeightLength = CssLength.Percent(100f),
            Background = VelaShellDesignTokens.ResolveTokens(arena).BgPage,
        });
        StyleResolver.SetInlineStyle(arena, treeHost, new StyleDeclaration
        {
            FlexGrow = 1f,
            WidthLength = CssLength.Percent(100f),
            HeightLength = CssLength.Percent(100f),
        });

        ctx.MountChild(Overlay, root, ref disposables);

        disposables.Add(new ActionDisposable(() =>
        {
            DragController.Cancel();
            ClearRenderedTree(arena);
            DisposeAllCachedViews(arena);
            DetachWorkspace();
            _treeHostNode = NodeId.None;
        }));

        BindConfigThemeIfPresent(arena, root, ref disposables);
        Rebuild();
        return root;
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        if (!RootNode.IsNone && arena.IsAlive(RootNode))
        {
            StyleResolver.SetInlineStyle(arena, RootNode, new StyleDeclaration
            {
                FlexGrow = 1f,
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f),
                Background = VelaShellDesignTokens.ResolveTokens(arena).BgPage,
            });
        }
    }

    private void AttachWorkspace()
    {
        if (_workspace is null)
        {
            return;
        }
        _workspace.PropertyChanged += OnWorkspaceModelChanged;
        _workspace.DocumentRemoved += OnDocumentRemoved;
    }

    private void DetachWorkspace()
    {
        if (_workspace is null)
        {
            return;
        }
        _workspace.PropertyChanged -= OnWorkspaceModelChanged;
        _workspace.DocumentRemoved -= OnDocumentRemoved;
        DisposeAllCachedViews(MountedArena);
    }

    private void OnWorkspaceModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DockWorkspace.Root) or nameof(DockWorkspace.MaximizedGroup))
        {
            Rebuild();
        }
    }

    private void OnDocumentRemoved(DockDocument document)
    {
        if (!_views.Remove(document, out WowComponent? cached))
        {
            return;
        }
        if (MountedArena is { } arena && !cached.RootNode.IsNone && arena.IsAlive(cached.RootNode))
        {
            cached.Unmount(arena);
        }
        cached.Dispose();
    }

    private void OnSplitChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DockNode.Proportion)
            || sender is not DockNode node
            || MountedArena is not { } arena)
        {
            return;
        }
        for (int i = 0; i < _observedTracks.Count; i++)
        {
            (DockNode tracked, NodeId wrapperNode, _) = _observedTracks[i];
            if (!ReferenceEquals(tracked, node))
            {
                continue;
            }
            if (arena.IsAlive(wrapperNode))
            {
                ApplyTrackWeight(arena, wrapperNode, WeightOf(node));
            }
            return;
        }
    }

    private static float WeightOf(DockNode node) =>
        double.IsNaN(node.Proportion) ? 1f : MathF.Max((float)node.Proportion, 0.05f);

    private void Rebuild()
    {
        if (MountedArena is not { } arena || _treeHostNode.IsNone || !arena.IsAlive(_treeHostNode))
        {
            return;
        }

        ClearRenderedTree(arena);

        if (_workspace is not { } workspace)
        {
            return;
        }

        DockNode rootModel = workspace.MaximizedGroup ?? workspace.Root;
        BuildNode(arena, workspace, rootModel, _treeHostNode);
    }

    private void ClearRenderedTree(NodeArena arena)
    {
        for (int i = 0; i < _observedSplits.Count; i++)
        {
            _observedSplits[i].Children.CollectionChanged -= OnSplitChildrenChanged;
        }
        for (int i = 0; i < _observedTracks.Count; i++)
        {
            _observedTracks[i].Node.PropertyChanged -= OnNodeChanged;
        }
        _observedSplits.Clear();
        _observedTracks.Clear();

        for (int i = _treeDisposables.Count - 1; i >= 0; i--)
        {
            _treeDisposables[i].Dispose();
        }
        _treeDisposables.Clear();

        for (int i = _groupControls.Count - 1; i >= 0; i--)
        {
            _groupControls[i].Unmount(arena);
            _groupControls[i].Dispose();
        }
        _groupControls.Clear();

        if (!_treeHostNode.IsNone && arena.IsAlive(_treeHostNode))
        {
            NodeId child = arena.GetTopology(_treeHostNode).FirstChild;
            while (!child.IsNone)
            {
                NodeId next = arena.GetTopology(child).NextSibling;
                if (arena.IsAlive(child))
                {
                    arena.DestroySubtree(child);
                }
                child = next;
            }
        }
    }

    private void BuildNode(NodeArena arena, DockWorkspace workspace, DockNode node, NodeId parentNode)
    {
        switch (node)
        {
            case DockGroup group:
                BuildGroup(arena, workspace, group, parentNode);
                break;
            case DockSplit split:
                BuildSplit(arena, workspace, split, parentNode);
                break;
        }
    }

    private void BuildGroup(NodeArena arena, DockWorkspace workspace, DockGroup group, NodeId parentNode)
    {
        var control = new DockGroupControl();
        control.Initialize(group, workspace, this, ViewFor);
        control.Mount(arena, parentNode);
        _groupControls.Add(control);
    }

    private void BuildSplit(NodeArena arena, DockWorkspace workspace, DockSplit split, NodeId parentNode)
    {
        split.Children.CollectionChanged += OnSplitChildrenChanged;
        _observedSplits.Add(split);

        bool horizontal = split.Orientation == DockOrientation.Horizontal;
        NodeId splitNode = arena.CreateNode(ElementTag.Div, horizontal ? "DockSplit.H" : "DockSplit.V");
        arena.AppendChild(parentNode, splitNode);

        ref ExtendedLayoutStyle splitExt = ref LayoutStyleTable.Edit(arena, splitNode);
        splitExt.FlexDirection = horizontal ? FlexDirection.Row : FlexDirection.Column;
        splitExt.AlignItems = AlignItems.Stretch;
        splitExt.SetOverflow(OverflowMode.Hidden);
        splitExt.MinWidth = LayoutLength.Px(0f);
        splitExt.MinHeight = LayoutLength.Px(0f);

        StyleResolver.SetInlineStyle(arena, splitNode, new StyleDeclaration
        {
            IsFlexRow = horizontal,
            FlexGrow = 1f,
            WidthLength = CssLength.Percent(100f),
            HeightLength = CssLength.Percent(100f),
        });

        var tracks = new List<(DockNode Node, NodeId WrapperNode)>(split.Children.Count);

        for (int i = 0; i < split.Children.Count; i++)
        {
            if (i > 0)
            {
                AddSplitterHandle(arena, splitNode, horizontal, tracks, i - 1, i);
            }

            DockNode child = split.Children[i];
            NodeId wrapper = arena.CreateNode(ElementTag.Div, $"DockSplit.Cell[{i}]");
            arena.AppendChild(splitNode, wrapper);

            ref ExtendedLayoutStyle cellExt = ref LayoutStyleTable.Edit(arena, wrapper);
            cellExt.FlexBasis = LayoutLength.Px(0f);
            cellExt.MinWidth = horizontal ? LayoutLength.Px(VelaShellDesignTokens.PaneMinWidth) : LayoutLength.Px(0f);
            cellExt.MinHeight = horizontal ? LayoutLength.Px(0f) : LayoutLength.Px(VelaShellDesignTokens.PaneMinHeight);
            cellExt.SetOverflow(OverflowMode.Hidden);

            ApplyTrackWeight(arena, wrapper, WeightOf(child));

            child.PropertyChanged += OnNodeChanged;
            _observedTracks.Add((child, wrapper, horizontal));
            tracks.Add((child, wrapper));

            BuildNode(arena, workspace, child, wrapper);
        }
    }

    private void AddSplitterHandle(
        NodeArena arena,
        NodeId splitNode,
        bool horizontal,
        List<(DockNode Node, NodeId WrapperNode)> tracks,
        int leftIndex,
        int rightIndex)
    {
        NodeId handle = arena.CreateNode(ElementTag.Div, "DockSplit.Splitter");
        NodeId line = arena.CreateNode(ElementTag.Div, "DockSplit.SplitterLine");
        arena.AppendChild(handle, line);
        arena.AppendChild(splitNode, handle);
        arena.SetBoundaries(line, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle handleExt = ref LayoutStyleTable.Edit(arena, handle);
        handleExt.HasFlexShrink = true;
        handleExt.FlexShrink = 0f;
        handleExt.JustifyContent = JustifyContent.Center;
        handleExt.AlignItems = AlignItems.Stretch;

        VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
        CssCursor splitCursor = horizontal ? CssCursor.EwResize : CssCursor.NsResize;
        CursorKind dragCursor = horizontal ? CursorKind.ResizeEW : CursorKind.ResizeNS;

        if (horizontal)
        {
            StyleResolver.SetInlineStyle(arena, handle, new StyleDeclaration
            {
                IsFlexRow = true,
                Width = VelaShellDesignTokens.SplitterThickness,
                JustifyContent = (byte)JustifyContent.Center,
                AlignItems = (byte)AlignItems.Stretch,
                Cursor = splitCursor,
            });
            StyleResolver.SetInlineStyle(arena, line, new StyleDeclaration
            {
                Width = VelaShellDesignTokens.SplitterLineThickness,
                Background = tokens.BorderPrimary,
                PointerEvents = CssPointerEvents.None,
            });
        }
        else
        {
            StyleResolver.SetInlineStyle(arena, handle, new StyleDeclaration
            {
                IsFlexRow = false,
                Height = VelaShellDesignTokens.SplitterThickness,
                JustifyContent = (byte)JustifyContent.Center,
                AlignItems = (byte)AlignItems.Stretch,
                Cursor = splitCursor,
            });
            StyleResolver.SetInlineStyle(arena, line, new StyleDeclaration
            {
                Height = VelaShellDesignTokens.SplitterLineThickness,
                Background = tokens.BorderPrimary,
                PointerEvents = CssPointerEvents.None,
            });
        }

        bool dragging = false;
        int pointerId = 0;
        float startPos = 0f;
        float startLeftPx = 0f;
        float startRightPx = 0f;
        float totalPairWeight = 2f;
        IDisposable? dragEndHook = null;

        void FinishDrag()
        {
            IDisposable? hook = dragEndHook;
            dragEndHook = null;
            hook?.Dispose();
            if (!dragging)
            {
                return;
            }
            dragging = false;
            if (arena.IsAlive(handle) && arena.HasPointerCapture(handle, pointerId))
            {
                arena.ReleasePointerCapture(handle, pointerId);
            }
            VelaCursorDesignSystem.ClearDragCursor(arena);
        }

        void OnPointerDown(RoutedEvent evt)
        {
            if (evt.PointerButton != 0 || rightIndex >= tracks.Count)
            {
                return;
            }
            NodeId leftWrap = tracks[leftIndex].WrapperNode;
            NodeId rightWrap = tracks[rightIndex].WrapperNode;
            if (!arena.IsAlive(leftWrap) || !arena.IsAlive(rightWrap))
            {
                return;
            }
            LayoutRect leftBox = arena.GetBoxModel(leftWrap).BorderBox;
            LayoutRect rightBox = arena.GetBoxModel(rightWrap).BorderBox;
            startLeftPx = horizontal ? leftBox.Width : leftBox.Height;
            startRightPx = horizontal ? rightBox.Width : rightBox.Height;
            if (startLeftPx + startRightPx <= 1f)
            {
                return;
            }

            // 锁定整排的初始比例，避免其它兄弟在 NaN 与明确值之间跳变。
            for (int k = 0; k < tracks.Count; k++)
            {
                if (double.IsNaN(tracks[k].Node.Proportion))
                {
                    tracks[k].Node.Proportion = 1d;
                }
            }
            totalPairWeight = WeightOf(tracks[leftIndex].Node) + WeightOf(tracks[rightIndex].Node);
            startPos = horizontal ? evt.PointerX : evt.PointerY;
            pointerId = evt.PointerId;
            dragging = true;
            arena.SetPointerCapture(handle, pointerId);
            VelaCursorDesignSystem.SetDragCursor(arena, dragCursor);

            NodeId topRoot = handle;
            while (!topRoot.IsNone && arena.IsAlive(topRoot))
            {
                NodeId parent = arena.GetTopology(topRoot).Parent;
                if (parent.IsNone || !arena.IsAlive(parent))
                {
                    break;
                }
                topRoot = parent;
            }
            Action<RoutedEvent> onGlobalEnd = _ => FinishDrag();
            if (!topRoot.IsNone && arena.IsAlive(topRoot))
            {
                arena.AddEventListener(topRoot, EventKind.PointerUp, onGlobalEnd, useCapture: true);
                arena.AddEventListener(topRoot, EventKind.PointerCancel, onGlobalEnd, useCapture: true);
                dragEndHook = new ActionDisposable(() =>
                {
                    if (arena.IsAlive(topRoot))
                    {
                        arena.RemoveEventListener(topRoot, EventKind.PointerUp, onGlobalEnd, useCapture: true);
                        arena.RemoveEventListener(topRoot, EventKind.PointerCancel, onGlobalEnd, useCapture: true);
                    }
                });
            }
            evt.StopPropagation();
        }

        void OnPointerMove(RoutedEvent evt)
        {
            if (!dragging || evt.PointerId != pointerId || rightIndex >= tracks.Count)
            {
                return;
            }
            float delta = (horizontal ? evt.PointerX : evt.PointerY) - startPos;
            float minPane = horizontal ? VelaShellDesignTokens.PaneMinWidth : VelaShellDesignTokens.PaneMinHeight;
            float pairPx = startLeftPx + startRightPx;
            float nextLeftPx = Math.Clamp(startLeftPx + delta, minPane, MathF.Max(minPane, pairPx - minPane));
            float ratio = Math.Clamp(nextLeftPx / pairPx, 0.05f, 0.95f);

            tracks[leftIndex].Node.Proportion = totalPairWeight * ratio;
            tracks[rightIndex].Node.Proportion = totalPairWeight * (1f - ratio);
            evt.StopPropagation();
        }

        void EndDrag(RoutedEvent evt)
        {
            if (!dragging || evt.PointerId != pointerId)
            {
                return;
            }
            FinishDrag();
            evt.StopPropagation();
        }

        void OnLostCapture(RoutedEvent _) => FinishDrag();

        void OnDoubleClick(RoutedEvent evt)
        {
            for (int k = 0; k < tracks.Count; k++)
            {
                tracks[k].Node.Proportion = double.NaN;
            }
            evt.StopPropagation();
        }

        arena.AddEventListener(handle, EventKind.PointerDown, OnPointerDown);
        arena.AddEventListener(handle, EventKind.PointerMove, OnPointerMove);
        arena.AddEventListener(handle, EventKind.PointerUp, EndDrag);
        arena.AddEventListener(handle, EventKind.PointerCancel, EndDrag);
        arena.AddEventListener(handle, EventKind.LostPointerCapture, OnLostCapture);
        arena.AddEventListener(handle, EventKind.DoubleClick, OnDoubleClick);

        _treeDisposables.Add(new ActionDisposable(() =>
        {
            FinishDrag();
            if (!arena.IsAlive(handle)) return;
            arena.RemoveEventListener(handle, EventKind.PointerDown, OnPointerDown);
            arena.RemoveEventListener(handle, EventKind.PointerMove, OnPointerMove);
            arena.RemoveEventListener(handle, EventKind.PointerUp, EndDrag);
            arena.RemoveEventListener(handle, EventKind.PointerCancel, EndDrag);
            arena.RemoveEventListener(handle, EventKind.LostPointerCapture, OnLostCapture);
            arena.RemoveEventListener(handle, EventKind.DoubleClick, OnDoubleClick);
        }));
    }

    private static void ApplyTrackWeight(NodeArena arena, NodeId wrapperNode, float weight)
    {
        StyleResolver.SetInlineStyle(arena, wrapperNode, new StyleDeclaration
        {
            FlexGrow = weight,
        });
    }

    private void RefreshNewTabButtons()
    {
        for (int i = 0; i < _groupControls.Count; i++)
        {
            _groupControls[i].RefreshNewTabButton();
        }
    }

    private void RefreshNoSessionActions()
    {
        for (int i = 0; i < _groupControls.Count; i++)
        {
            _groupControls[i].RefreshNoSessionActions();
        }
    }

    private void DisposeAllCachedViews(NodeArena? arena)
    {
        foreach (WowComponent view in _views.Values)
        {
            if (arena is not null && !view.RootNode.IsNone && arena.IsAlive(view.RootNode))
            {
                view.Unmount(arena);
            }
            view.Dispose();
        }
        _views.Clear();
    }
}
