using WowUI.Core;
using WowUI.Layout;

namespace VelaShell.Behaviors;

/// <summary>
/// 让只能横向滚动的容器（如资源监视的网卡 / 显卡卡片条）听懂普通鼠标滚轮：
/// 把纵向滚轮分量映射为横向滚动偏移，同时遵循三条自保规则（纵向有余量不抢、无横向溢出不吞、滚到尽头不吞）。
/// </summary>
public static class HorizontalWheelScroll
{
    /// <summary>一格滚轮走的像素数。</summary>
    public const float DefaultWheelStep = 64f;

    /// <summary>浮点布局容差。</summary>
    private const float Epsilon = 0.5f;

    /// <summary>
    /// 挂接到指定的滚动容器节点，拦截 <see cref="EventKind.Scroll" /> 并把纵向滚轮映射为横向滚动。
    /// </summary>
    public static IDisposable Attach(NodeArena arena, NodeId scrollNode, float wheelStep = DefaultWheelStep)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (scrollNode.IsNone || !arena.IsAlive(scrollNode))
        {
            return new ActionDisposable(static () => { });
        }

        void OnScroll(RoutedEvent evt) => HandleScroll(arena, scrollNode, evt, wheelStep);
        arena.AddEventListener(scrollNode, EventKind.Scroll, OnScroll);

        return new ActionDisposable(() =>
        {
            if (arena.IsAlive(scrollNode))
            {
                arena.RemoveEventListener(scrollNode, EventKind.Scroll, OnScroll);
            }
        });
    }

    /// <summary>
    /// 处理单次 <see cref="EventKind.Scroll" /> 事件；若实际消费并移动了横向偏移返回 true。
    /// </summary>
    public static bool HandleScroll(
        NodeArena arena,
        NodeId scrollNode,
        RoutedEvent evt,
        float wheelStep = DefaultWheelStep)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(evt);
        if (scrollNode.IsNone || !arena.IsAlive(scrollNode))
        {
            return false;
        }

        float delta = MathF.Abs(evt.DeltaX) > 0f ? evt.DeltaX : evt.DeltaY;
        if (delta == 0f)
        {
            return false;
        }

        NodeScrollState scroll = LayoutStyleTable.GetScrollState(arena, scrollNode);

        // 纵向还有余量时把滚轮还给纵向滚动（除非输入本身已带横向分量）。
        if (evt.DeltaX == 0f && scroll.MaxScrollY > Epsilon)
        {
            return false;
        }

        if (scroll.MaxScrollX <= Epsilon)
        {
            return false;
        }

        // WowUI 滚轮约定：正 DeltaY/DeltaX 向下/向右滚（或按步长换算）。
        float step = wheelStep > 0f ? wheelStep : DefaultWheelStep;
        float deltaPx = MathF.Abs(delta) <= 4f ? delta * step : delta;
        float target = Math.Clamp(scroll.ScrollOffsetX + deltaPx, 0f, scroll.MaxScrollX);
        if (MathF.Abs(target - scroll.ScrollOffsetX) < Epsilon)
        {
            return false;
        }

        LayoutStyleTable.SetScrollOffset(arena, scrollNode, target, scroll.ScrollOffsetY);
        evt.PreventDefault();
        evt.StopPropagation();
        return true;
    }
}
