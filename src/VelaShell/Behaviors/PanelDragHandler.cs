using VelaShell.ViewModels;
using WowUI.Core;

namespace VelaShell.Behaviors;

/// <summary>
/// 给非模态浮层装上「拖表头挪位置」：把手柄上的指针位移写进
/// <see cref="IDraggablePanel" /> 的偏移量，松手时落盘，并在需要时把浮层夹回可视区。
/// 按在表头内的按钮（<see cref="ElementTag.Button" />）上不会触发拖拽。
/// </summary>
public sealed class PanelDragHandler : IDisposable
{
    private readonly NodeArena _arena;
    private readonly NodeId _panelNode;
    private readonly NodeId _handleNode;
    private readonly Func<IDraggablePanel?> _getTarget;

    private bool _isDragging;
    private int _dragPointerId;
    private float _dragOriginX;
    private float _dragOriginY;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;
    private bool _disposed;

    private PanelDragHandler(
        NodeArena arena,
        NodeId panelNode,
        NodeId handleNode,
        Func<IDraggablePanel?> getTarget)
    {
        _arena = arena;
        _panelNode = panelNode;
        _handleNode = handleNode;
        _getTarget = getTarget;
    }

    /// <summary>把 <paramref name="handleNode" /> 挂接为 <paramref name="panelNode" /> 的拖拽手柄。</summary>
    public static PanelDragHandler Attach(
        NodeArena arena,
        NodeId panelNode,
        NodeId handleNode,
        Func<IDraggablePanel?> getTarget)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(getTarget);

        var handler = new PanelDragHandler(arena, panelNode, handleNode, getTarget);
        if (!handleNode.IsNone && arena.IsAlive(handleNode))
        {
            arena.AddEventListener(handleNode, EventKind.PointerDown, handler.OnPointerDown);
            arena.AddEventListener(handleNode, EventKind.PointerMove, handler.OnPointerMove);
            arena.AddEventListener(handleNode, EventKind.PointerUp, handler.OnPointerUp);
            arena.AddEventListener(handleNode, EventKind.PointerCancel, handler.OnPointerCancel);
            arena.AddEventListener(handleNode, EventKind.LostPointerCapture, handler.OnLostCapture);
        }
        return handler;
    }

    /// <summary>把当前偏移夹回父容器可视区（窗口缩放后调用）。</summary>
    public void ClampIntoView()
    {
        if (!_isDragging && _getTarget() is { } vm)
        {
            ApplyOffset(vm, vm.PanelOffsetX, vm.PanelOffsetY);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _isDragging = false;
        if (!_handleNode.IsNone && _arena.IsAlive(_handleNode))
        {
            _arena.RemoveEventListener(_handleNode, EventKind.PointerDown, OnPointerDown);
            _arena.RemoveEventListener(_handleNode, EventKind.PointerMove, OnPointerMove);
            _arena.RemoveEventListener(_handleNode, EventKind.PointerUp, OnPointerUp);
            _arena.RemoveEventListener(_handleNode, EventKind.PointerCancel, OnPointerCancel);
            _arena.RemoveEventListener(_handleNode, EventKind.LostPointerCapture, OnLostCapture);
        }
    }

    private void OnPointerDown(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || IsInsideButton(evt.Target))
        {
            return;
        }
        if (_getTarget() is not { } vm)
        {
            return;
        }
        _isDragging = true;
        _dragPointerId = evt.PointerId;
        _dragOriginX = evt.PointerX;
        _dragOriginY = evt.PointerY;
        _dragStartOffsetX = vm.PanelOffsetX;
        _dragStartOffsetY = vm.PanelOffsetY;
        if (_arena.IsAlive(_handleNode))
        {
            _arena.SetPointerCapture(_handleNode, evt.PointerId);
        }
        evt.StopPropagation();
    }

    private void OnPointerMove(RoutedEvent evt)
    {
        if (!_isDragging || evt.PointerId != _dragPointerId || _getTarget() is not { } vm)
        {
            return;
        }
        ApplyOffset(
            vm,
            _dragStartOffsetX + (evt.PointerX - _dragOriginX),
            _dragStartOffsetY + (evt.PointerY - _dragOriginY));
        evt.StopPropagation();
    }

    private void OnPointerUp(RoutedEvent evt)
    {
        if (!_isDragging || evt.PointerId != _dragPointerId)
        {
            return;
        }
        _isDragging = false;
        if (_arena.IsAlive(_handleNode))
        {
            _arena.ReleasePointerCapture(_handleNode, evt.PointerId);
        }
        _getTarget()?.PersistPanelPosition();
        evt.StopPropagation();
    }

    private void OnPointerCancel(RoutedEvent evt)
    {
        if (!_isDragging)
        {
            return;
        }
        _isDragging = false;
        if (_arena.IsAlive(_handleNode))
        {
            _arena.ReleasePointerCapture(_handleNode, evt.PointerId);
        }
    }

    private void OnLostCapture(RoutedEvent _) => _isDragging = false;

    private bool IsInsideButton(NodeId target)
    {
        NodeId cur = target;
        while (!cur.IsNone && _arena.IsAlive(cur))
        {
            if (_arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            if (cur == _handleNode)
            {
                break;
            }
            cur = _arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void ApplyOffset(IDraggablePanel vm, double offsetX, double offsetY)
    {
        if (_panelNode.IsNone || !_arena.IsAlive(_panelNode))
        {
            return;
        }
        NodeId parent = _arena.GetTopology(_panelNode).Parent;
        if (parent.IsNone || !_arena.IsAlive(parent))
        {
            vm.PanelOffsetX = offsetX;
            vm.PanelOffsetY = offsetY;
            return;
        }

        LayoutRect panelBox = _arena.GetBoxModel(_panelNode).BorderBox;
        LayoutRect parentBox = _arena.GetBoxModel(parent).ContentBox;
        if (panelBox.Width <= 0f || parentBox.Width <= 0f)
        {
            vm.PanelOffsetX = offsetX;
            vm.PanelOffsetY = offsetY;
            return;
        }

        double relX = panelBox.X - parentBox.X;
        double relY = panelBox.Y - parentBox.Y;
        vm.PanelOffsetX = Clamp(offsetX, -relX, parentBox.Width - panelBox.Width - relX);
        vm.PanelOffsetY = Clamp(offsetY, -relY, parentBox.Height - panelBox.Height - relY);
    }

    private static double Clamp(double value, double min, double max) =>
        max < min ? min : Math.Clamp(value, min, max);
}
