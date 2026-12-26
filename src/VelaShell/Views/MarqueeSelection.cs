using VelaShell.Services;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 给 WowUI 文件列表加上资源管理器式的矩形框选:按住左键拖出矩形,划过的行成片选中。
/// 几何计算委托给 <see cref="MarqueeSelectionMath" /> 与 <see cref="TileGridMath" />。
/// </summary>
internal sealed class MarqueeSelection : IDisposable
{
    private const float Threshold = 4f;
    private const double FallbackRowHeight = 28d;

    private static readonly ushort ClsDndSurface = CssAtomRegistry.Intern("dnd-surface");

    private readonly NodeArena _arena;
    private readonly NodeId _listNode;
    private readonly NodeId _overlayNode;
    private readonly Func<int> _itemCount;
    private readonly Func<double> _rowHeight;
    private readonly Func<double> _scrollOffsetY;
    private readonly Action<double>? _setScrollOffsetY;
    private readonly Func<double>? _maxScrollOffsetY;
    private readonly Func<IReadOnlyList<int>, bool, IReadOnlyList<int>>? _customSweep;
    private readonly Action<IReadOnlyList<int>, bool> _applySelection;
    private readonly Func<RoutedEvent, bool> _canStart;

    private NodeId _pressTarget = NodeId.None;
    private int _pointerId;
    private bool _active;
    private bool _additive;
    private float _originX;
    private float _originY;
    private double _originScrollY;
    private float _lastPointerX;
    private float _lastPointerY;
    private double _autoScrollDelta;
    private IDisposable? _autoScrollTimer;
    private bool _disposed;

    private MarqueeSelection(
        NodeArena arena,
        NodeId listNode,
        NodeId overlayNode,
        Func<int> itemCount,
        Func<double> rowHeight,
        Func<double> scrollOffsetY,
        Action<double>? setScrollOffsetY,
        Func<double>? maxScrollOffsetY,
        Action<IReadOnlyList<int>, bool> applySelection,
        Func<RoutedEvent, bool> canStart,
        Func<IReadOnlyList<int>, bool, IReadOnlyList<int>>? customSweep = null)
    {
        _arena = arena;
        _listNode = listNode;
        _overlayNode = overlayNode;
        _itemCount = itemCount;
        _rowHeight = rowHeight;
        _scrollOffsetY = scrollOffsetY;
        _setScrollOffsetY = setScrollOffsetY;
        _maxScrollOffsetY = maxScrollOffsetY;
        _applySelection = applySelection;
        _canStart = canStart;
        _customSweep = customSweep;
    }

    /// <summary>当前是否处于激活的框选拖动状态。</summary>
    public bool IsActive => _active;

    /// <summary>将框选控制器挂接到指定的 WowUI 列表节点和矩形覆盖层节点上。</summary>
    public static MarqueeSelection Attach(
        NodeArena arena,
        NodeId listNode,
        NodeId overlayNode,
        Func<int> itemCount,
        Func<double> rowHeight,
        Func<double> scrollOffsetY,
        Action<IReadOnlyList<int>, bool> applySelection,
        Func<RoutedEvent, bool> canStart,
        Action<double>? setScrollOffsetY = null,
        Func<double>? maxScrollOffsetY = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(itemCount);
        ArgumentNullException.ThrowIfNull(rowHeight);
        ArgumentNullException.ThrowIfNull(scrollOffsetY);
        ArgumentNullException.ThrowIfNull(applySelection);
        ArgumentNullException.ThrowIfNull(canStart);

        var marquee = new MarqueeSelection(
            arena,
            listNode,
            overlayNode,
            itemCount,
            rowHeight,
            scrollOffsetY,
            setScrollOffsetY,
            maxScrollOffsetY,
            applySelection,
            canStart);

        arena.AddEventListener(listNode, EventKind.PointerDown, marquee.OnPointerDown);
        arena.AddEventListener(listNode, EventKind.PointerMove, marquee.OnPointerMove);
        arena.AddEventListener(listNode, EventKind.PointerUp, marquee.OnPointerUp);
        arena.AddEventListener(listNode, EventKind.PointerCancel, marquee.OnPointerCancel);
        arena.AddEventListener(listNode, EventKind.LostPointerCapture, marquee.OnPointerCancel);
        arena.AddEventListener(listNode, EventKind.Blur, marquee.OnBlur, useCapture: true);
        marquee.HideOverlay();
        return marquee;
    }

    /// <summary>判断目标节点或其祖先是否标记了 <c>dnd-surface</c> 类(用于区分跨栏拖放与空白框选)。</summary>
    internal static bool IsDndSurface(NodeArena? arena, NodeId target)
    {
        if (arena is null || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.HasClass(cur, ClsDndSurface))
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    /// <summary>收起框选:停自动滚动、隐藏矩形。</summary>
    public void End()
    {
        if (_pressTarget.IsNone)
        {
            return;
        }
        _pressTarget = NodeId.None;
        _active = false;
        StopAutoScroll();
        HideOverlay();
        if (_arena.IsAlive(_listNode) && _arena.HasPointerCapture(_listNode, _pointerId))
        {
            _arena.ReleasePointerCapture(_listNode, _pointerId);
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
        End();
        if (_arena.IsAlive(_listNode))
        {
            _arena.RemoveEventListener(_listNode, EventKind.PointerDown, OnPointerDown);
            _arena.RemoveEventListener(_listNode, EventKind.PointerMove, OnPointerMove);
            _arena.RemoveEventListener(_listNode, EventKind.PointerUp, OnPointerUp);
            _arena.RemoveEventListener(_listNode, EventKind.PointerCancel, OnPointerCancel);
            _arena.RemoveEventListener(_listNode, EventKind.LostPointerCapture, OnPointerCancel);
            _arena.RemoveEventListener(_listNode, EventKind.Blur, OnBlur, useCapture: true);
        }
    }

    // WowUI 的 PointerMove 在悬停和拖动时 PointerButton 都是 0。桌面路由只在左键按住时
    // 给最近的可聚焦节点（两栏均为列表）置 Active，松开时在分发 PointerUp 之前就清掉。
    private bool IsListPressed => _arena.IsAlive(_listNode)
        && (_arena.GetState(_listNode) & ElementStateFlags.Active) != 0;

    private bool HasLivePress => IsListPressed && _arena.IsAlive(_pressTarget)
        && (!_active || _arena.HasPointerCapture(_listNode, _pointerId));

    private void OnPointerDown(RoutedEvent e)
    {
        End();
        if (e.PointerButton != 0 || !IsListPressed || !_canStart(e) || !_arena.GetPointerCapture(e.PointerId).IsNone)
        {
            return;
        }
        LayoutRect box = _arena.GetBoxModel(_listNode).BorderBox;
        _pressTarget = e.Target;
        _pointerId = e.PointerId;
        _additive = (e.Modifiers & KeyModifiers.Control) != 0;
        _originX = e.PointerX - box.X;
        _originY = e.PointerY - box.Y;
        _originScrollY = _scrollOffsetY();
        _lastPointerX = _originX;
        _lastPointerY = _originY;
        // 延迟到越过拖动阈值后再 SetPointerCapture(_listNode)：
        // Win32 WM_LBUTTONDBLCLK 会连续触发 PointerDown -> PointerDoubleClick，
        // 提前在父容器捕获指针会导致 WowUI.Core 把 DoubleClick 重定向到 _listNode 而吞掉行双击（见 joesdu/wow-ui#26）。
    }

    private void OnPointerMove(RoutedEvent e)
    {
        if (_pressTarget.IsNone || e.PointerId != _pointerId)
        {
            return;
        }
        if (!HasLivePress)
        {
            End();
            return;
        }
        LayoutRect box = _arena.GetBoxModel(_listNode).BorderBox;
        float curX = e.PointerX - box.X;
        float curY = e.PointerY - box.Y;
        if (!_active)
        {
            if (MathF.Abs(curX - _originX) < Threshold && MathF.Abs(curY - _originY) < Threshold)
            {
                return;
            }
            if (!_arena.GetPointerCapture(_pointerId).IsNone)
            {
                End();
                return;
            }
            _active = true;
            _arena.SetPointerCapture(_listNode, _pointerId);
        }
        _lastPointerX = curX;
        _lastPointerY = curY;
        UpdateSelection(box, curX, curY);

        double overshoot = curY < 0f
            ? curY
            : curY > box.Height ? curY - box.Height : 0d;
        UpdateAutoScroll(overshoot);
    }

    private void OnPointerUp(RoutedEvent e)
    {
        if (e.PointerButton != 0 || e.PointerId != _pointerId)
        {
            return;
        }
        bool wasActive = _active;
        End();
        if (wasActive)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnPointerCancel(RoutedEvent e)
    {
        if (e.PointerId == _pointerId)
        {
            End();
        }
    }

    private void OnBlur(RoutedEvent _) => End();

    private void UpdateSelection(LayoutRect box, float curX, float curY)
    {
        double currentScroll = _scrollOffsetY();
        double originY = _originY + _originScrollY - currentScroll;
        float left = MathF.Max(MathF.Min(_originX, curX), 0f);
        float top = MathF.Max(MathF.Min((float)originY, curY), 0f);
        float right = MathF.Min(MathF.Max(_originX, curX), box.Width);
        float bottom = MathF.Min(MathF.Max((float)originY, curY), box.Height);

        if (!_overlayNode.IsNone && _arena.IsAlive(_overlayNode))
        {
            StyleResolver.SetInlineStyle(_arena, _overlayNode, new StyleDeclaration
            {
                Width = MathF.Max(0f, right - left),
                Height = MathF.Max(0f, bottom - top),
                TranslateX = left,
                TranslateY = top,
                Opacity = 0.22f,
            });
        }

        double rh = _rowHeight();
        if (rh <= 0)
        {
            rh = FallbackRowHeight;
        }
        (int first, int last) = MarqueeSelectionMath.RowsInBand(
            _originY + _originScrollY,
            curY + currentScroll,
            rh,
            _itemCount());

        int[] indices = first < 0 ? [] : [.. Enumerable.Range(first, last - first + 1)];
        IReadOnlyList<int> resolved = _customSweep is not null ? _customSweep(indices, _additive) : indices;
        _applySelection(resolved, _additive);
    }

    private void UpdateAutoScroll(double overshoot)
    {
        if (!_active || overshoot == 0d || _setScrollOffsetY is null || _maxScrollOffsetY is null)
        {
            StopAutoScroll();
            return;
        }
        double rh = Math.Max(FallbackRowHeight, _rowHeight());
        _autoScrollDelta = Math.Clamp(overshoot / 2d, -rh, rh);
        _autoScrollTimer ??= VelaUiDispatcher.StartPeriodic(TimeSpan.FromMilliseconds(30), () =>
        {
            if (!_active || !HasLivePress)
            {
                End();
                return;
            }
            double next = Math.Clamp(_scrollOffsetY() + _autoScrollDelta, 0d, Math.Max(0d, _maxScrollOffsetY()));
            _setScrollOffsetY(next);
            UpdateSelection(_arena.GetBoxModel(_listNode).BorderBox, _lastPointerX, _lastPointerY);
        });
    }

    private void StopAutoScroll()
    {
        _autoScrollTimer?.Dispose();
        _autoScrollTimer = null;
    }

    private void HideOverlay()
    {
        if (!_overlayNode.IsNone && _arena.IsAlive(_overlayNode))
        {
            StyleResolver.SetInlineStyle(_arena, _overlayNode, new StyleDeclaration
            {
                Width = 0f,
                Height = 0f,
                Opacity = 0f,
            });
        }
    }
}
