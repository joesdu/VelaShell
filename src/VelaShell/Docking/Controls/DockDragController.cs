using VelaShell.Docking.Model;
using WowUI.Controls;
using WowUI.Core;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 标签拖拽状态机：按下记录 → 位移超过阈值进入拖拽 →
/// 悬停标签条显示 2px 插入线（同组重排 / 跨组并入），悬停窗格内容区显示五区高亮（中心并入 / 四边拆分）→
/// 松手提交 <see cref="DockWorkspace.DockTo" />，按 <c>Esc</c> 或丢失指针捕获自动取消。
/// </summary>
internal sealed class DockDragController(DockWorkspaceControl owner)
{
    private const float DragThreshold = 4f;
    private const float EdgeRatio = 0.25f;

    private NodeArena? _arena;
    private DockTabItemBase? _tab;
    private NodeId _tabNode = NodeId.None;
    private NodeId _escapeRootNode = NodeId.None;
    private DockDocument? _document;
    private int _pointerId;
    private float _originX;
    private float _originY;
    private bool _dragging;
    private (DockGroup Group, DockPosition Position, int Index)? _pending;

    /// <summary>在标签被左键按下时启动拖拽跟踪。</summary>
    public void OnTabPressed(DockTabItemBase tab, RoutedEvent evt)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(evt);
        if (tab.Document is not { } document
            || owner.Workspace is null
            || owner.ActiveArena is not { } arena
            || tab.RootNode.IsNone
            || !arena.IsAlive(tab.RootNode))
        {
            return;
        }

        Cleanup();

        _arena = arena;
        _tab = tab;
        _tabNode = tab.RootNode;
        _document = document;
        _pointerId = evt.PointerId;
        _originX = evt.PointerX;
        _originY = evt.PointerY;
        _dragging = false;
        _pending = null;

        arena.AddEventListener(_tabNode, EventKind.PointerMove, OnPointerMove);
        arena.AddEventListener(_tabNode, EventKind.PointerUp, OnPointerUp);
        arena.AddEventListener(_tabNode, EventKind.PointerCancel, OnPointerCancel);
        arena.AddEventListener(_tabNode, EventKind.LostPointerCapture, OnLostCapture);
    }

    /// <summary>取消当前进行中的拖拽并清理所有监听器与覆盖层。</summary>
    public void Cancel() => Cleanup();

    private void OnPointerMove(RoutedEvent evt)
    {
        if (_arena is not { } arena
            || _tab is null
            || _document is null
            || evt.PointerId != _pointerId)
        {
            return;
        }

        if (!_dragging)
        {
            float dx = MathF.Abs(evt.PointerX - _originX);
            float dy = MathF.Abs(evt.PointerY - _originY);
            if (dx < DragThreshold && dy < DragThreshold)
            {
                return;
            }
            _dragging = true;
            _tab.SetDragging(true);
            if (arena.IsAlive(_tabNode))
            {
                arena.SetPointerCapture(_tabNode, _pointerId);
            }
            HookEscape(arena);
        }

        UpdateDrag(arena, evt.PointerX, evt.PointerY);
        evt.StopPropagation();
    }

    private void UpdateDrag(NodeArena arena, float viewportX, float viewportY)
    {
        if (owner.Workspace is null || _document is null || owner.RootNode.IsNone || !arena.IsAlive(owner.RootNode))
        {
            return;
        }

        LayoutRect ownerRect = OverlayPositioner.ComputeNodeViewportRect(arena, owner.RootNode);
        float localX = viewportX - ownerRect.X;
        float localY = viewportY - ownerRect.Y;

        // 1) 标签条命中：插入线（同组重排 / 跨组并入到指定索引）。
        IReadOnlyList<DockGroupControl> groups = owner.GroupControls;
        for (int g = 0; g < groups.Count; g++)
        {
            DockGroupControl groupControl = groups[g];
            if (groupControl.Group is not { } group)
            {
                continue;
            }
            if (LocalBoundsOf(arena, groupControl.TabStripNode, ownerRect) is { } stripBounds
                && stripBounds.Contains(localX, localY))
            {
                int rawIndex = ComputeInsertIndex(arena, groupControl, group, ownerRect, localX, localY);
                int index = DockWorkspace.ClampInsertIndex(group, _document, rawIndex);
                _pending = (group, DockPosition.Center, index);
                owner.Overlay.ShowInsertion(InsertionLine(arena, groupControl, group, index, stripBounds, ownerRect, localY));
                return;
            }
        }

        // 2) 窗格内容区命中：五区高亮（Center / Left / Right / Top / Bottom）。
        for (int g = 0; g < groups.Count; g++)
        {
            DockGroupControl groupControl = groups[g];
            if (groupControl.Group is not { } group)
            {
                continue;
            }
            if (LocalBoundsOf(arena, groupControl.RootNode, ownerRect) is { } paneBounds
                && paneBounds.Contains(localX, localY))
            {
                DockPosition dockPosition = RegionAt(paneBounds, localX, localY);
                _pending = (group, dockPosition, -1);
                owner.Overlay.ShowRegion(RegionRect(paneBounds, dockPosition));
                return;
            }
        }

        // 3) 无有效落点。
        _pending = null;
        owner.Overlay.Hide();
    }

    /// <summary>按四边归一化距离取最近者，都不够近（≥ 25%）则为中心并入。</summary>
    internal static DockPosition RegionAt(LayoutRect bounds, float x, float y)
    {
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return DockPosition.Center;
        }
        float nx = (x - bounds.X) / bounds.Width;
        float ny = (y - bounds.Y) / bounds.Height;

        DockPosition nearest = DockPosition.Left;
        float minDist = nx;
        if (1f - nx < minDist) { minDist = 1f - nx; nearest = DockPosition.Right; }
        if (ny < minDist) { minDist = ny; nearest = DockPosition.Top; }
        if (1f - ny < minDist) { minDist = 1f - ny; nearest = DockPosition.Bottom; }

        return minDist < EdgeRatio ? nearest : DockPosition.Center;
    }

    internal static LayoutRect RegionRect(LayoutRect bounds, DockPosition position) => position switch
    {
        DockPosition.Left => new LayoutRect(bounds.X, bounds.Y, bounds.Width * 0.5f, bounds.Height),
        DockPosition.Right => new LayoutRect(bounds.X + (bounds.Width * 0.5f), bounds.Y, bounds.Width * 0.5f, bounds.Height),
        DockPosition.Top => new LayoutRect(bounds.X, bounds.Y, bounds.Width, bounds.Height * 0.5f),
        DockPosition.Bottom => new LayoutRect(bounds.X, bounds.Y + (bounds.Height * 0.5f), bounds.Width, bounds.Height * 0.5f),
        _ => new LayoutRect(bounds.X + 4f, bounds.Y + 4f, MathF.Max(0f, bounds.Width - 8f), MathF.Max(0f, bounds.Height - 8f)),
    };

    private int ComputeInsertIndex(
        NodeArena arena,
        DockGroupControl groupControl,
        DockGroup group,
        LayoutRect ownerRect,
        float localX,
        float localY)
    {
        bool verticalStrip = group.TabsPosition.IsVertical();
        bool rows = IsMultiRow(group);
        for (int i = 0; i < group.Documents.Count; i++)
        {
            if (TabBounds(arena, groupControl, i, ownerRect) is not { } rect)
            {
                continue;
            }
            if (rows)
            {
                if (localY >= rect.Bottom)
                {
                    continue;
                }
                if (localY < rect.Y)
                {
                    return i;
                }
            }
            float middle = verticalStrip ? rect.Y + (rect.Height * 0.5f) : rect.X + (rect.Width * 0.5f);
            float pointer = verticalStrip ? localY : localX;
            if (pointer < middle)
            {
                return i;
            }
        }
        return group.Documents.Count;
    }

    private LayoutRect InsertionLine(
        NodeArena arena,
        DockGroupControl groupControl,
        DockGroup group,
        int index,
        LayoutRect stripBounds,
        LayoutRect ownerRect,
        float localY)
    {
        bool verticalStrip = group.TabsPosition.IsVertical();
        bool rows = IsMultiRow(group);
        int count = group.Documents.Count;
        if (count == 0)
        {
            return verticalStrip
                ? new LayoutRect(stripBounds.X, stripBounds.Y - 1f, stripBounds.Width, 2f)
                : new LayoutRect(stripBounds.X - 1f, stripBounds.Y, 2f, stripBounds.Height);
        }

        bool atRowEnd = rows
            && index > 0
            && index < count
            && TabBounds(arena, groupControl, index - 1, ownerRect) is { } previous
            && TabBounds(arena, groupControl, index, ownerRect) is { } next
            && next.Y >= previous.Bottom - 0.5f
            && localY >= previous.Y
            && localY < previous.Bottom;

        bool trailing = index >= count || atRowEnd;
        int anchor = trailing ? Math.Min(index, count) - 1 : index;
        LayoutRect rect = TabBounds(arena, groupControl, anchor, ownerRect) ?? stripBounds;
        float edge = verticalStrip
            ? (trailing ? rect.Bottom : rect.Y)
            : (trailing ? rect.Right : rect.X);

        if (verticalStrip)
        {
            return new LayoutRect(stripBounds.X, edge - 1f, stripBounds.Width, 2f);
        }
        return rows
            ? new LayoutRect(edge - 1f, rect.Y, 2f, rect.Height)
            : new LayoutRect(edge - 1f, stripBounds.Y, 2f, stripBounds.Height);
    }

    private bool IsMultiRow(DockGroup group) =>
        !group.TabsPosition.IsVertical() && owner.Workspace?.MultiRowTabs == true;

    private static LayoutRect? TabBounds(NodeArena arena, DockGroupControl groupControl, int index, LayoutRect ownerRect)
    {
        NodeId tabNode = groupControl.GetTabNodeAt(index);
        return LocalBoundsOf(arena, tabNode, ownerRect);
    }

    private void OnPointerUp(RoutedEvent evt)
    {
        if (evt.PointerId != _pointerId)
        {
            return;
        }
        if (_dragging && _pending is { } pending && _document is { } document && owner.Workspace is { } workspace)
        {
            int index = pending.Index;
            if (pending.Position == DockPosition.Center
                && index >= 0
                && workspace.FindGroup(document) is { } current
                && ReferenceEquals(current, pending.Group))
            {
                int from = current.Documents.IndexOf(document);
                if (index > from)
                {
                    index--;
                }
            }
            workspace.DockTo(document, pending.Group, pending.Position, index);
            evt.StopPropagation();
        }
        Cleanup();
    }

    private void OnPointerCancel(RoutedEvent _) => Cleanup();

    private void OnLostCapture(RoutedEvent _) => Cleanup();

    private void HookEscape(NodeArena arena)
    {
        NodeId root = owner.RootNode;
        while (!root.IsNone && arena.IsAlive(root))
        {
            NodeId parent = arena.GetTopology(root).Parent;
            if (parent.IsNone || !arena.IsAlive(parent))
            {
                break;
            }
            root = parent;
        }
        if (!root.IsNone && arena.IsAlive(root))
        {
            _escapeRootNode = root;
            arena.AddEventListener(root, EventKind.KeyDown, OnEscapeKeyDown, useCapture: true);
        }
    }

    private void OnEscapeKeyDown(RoutedEvent evt)
    {
        if ((VirtualKey)evt.KeyCode != VirtualKey.Escape)
        {
            return;
        }
        evt.PreventDefault();
        evt.StopPropagation();
        Cleanup();
    }

    private void Cleanup()
    {
        if (_arena is { } arena)
        {
            if (!_tabNode.IsNone && arena.IsAlive(_tabNode))
            {
                arena.RemoveEventListener(_tabNode, EventKind.PointerMove, OnPointerMove);
                arena.RemoveEventListener(_tabNode, EventKind.PointerUp, OnPointerUp);
                arena.RemoveEventListener(_tabNode, EventKind.PointerCancel, OnPointerCancel);
                arena.RemoveEventListener(_tabNode, EventKind.LostPointerCapture, OnLostCapture);
                if (arena.HasPointerCapture(_tabNode, _pointerId))
                {
                    arena.ReleasePointerCapture(_tabNode, _pointerId);
                }
            }
            if (!_escapeRootNode.IsNone && arena.IsAlive(_escapeRootNode))
            {
                arena.RemoveEventListener(_escapeRootNode, EventKind.KeyDown, OnEscapeKeyDown, useCapture: true);
            }
        }
        _tab?.SetDragging(false);
        _arena = null;
        _tab = null;
        _tabNode = NodeId.None;
        _escapeRootNode = NodeId.None;
        _document = null;
        _pending = null;
        _dragging = false;
        owner.Overlay.Hide();
    }

    private static LayoutRect? LocalBoundsOf(NodeArena arena, NodeId node, LayoutRect ownerRect)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return null;
        }
        LayoutRect vp = OverlayPositioner.ComputeNodeViewportRect(arena, node);
        if (vp.Width <= 0f || vp.Height <= 0f)
        {
            return null;
        }
        return new LayoutRect(vp.X - ownerRect.X, vp.Y - ownerRect.Y, vp.Width, vp.Height);
    }
}
