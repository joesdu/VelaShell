using System.Runtime.CompilerServices;
using WowUI.Core;
using WowUI.Hosting;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 将 WowUI CSS <c>cursor</c> 声明（如 <c>ew-resize</c>、<c>ns-resize</c>、<c>col-resize</c>、<c>row-resize</c>、
/// <c>pointer</c>、<c>default</c> 等）以及拖动分隔条期间的临时锁定光标映射为桌面平台 <see cref="CursorKind" />。
/// </summary>
internal sealed class VelaCursorDesignSystem : IWowUIDesignSystem
{
    private static readonly ConditionalWeakTable<NodeArena, DragCursorState> DragCursors = [];

    /// <inheritdoc />
    public string Name => "VelaCursor";

    /// <inheritdoc />
    public IDisposable Attach(WowUIContext context) => new ActionDisposable(static () => { });

    /// <inheritdoc />
    public void ApplyTheme(WowUIContext context, WowComponent? root) { }

    /// <summary>在分隔条等拖拽期间临时锁定光标形状，避免指针短暂越过细条时闪烁回默认光标。</summary>
    public static void SetDragCursor(NodeArena? arena, CursorKind cursor)
    {
        if (arena is null)
        {
            return;
        }
        DragCursors.GetOrCreateValue(arena).Active = cursor;
        if (VelaUiHost.MainSession is { IsClosed: false } session && ReferenceEquals(session.Arena, arena))
        {
            session.Window.SetCursor(cursor);
        }
    }

    /// <summary>结束拖拽时解除当前 <see cref="NodeArena" /> 的临时光标锁定并立即恢复悬停处光标。</summary>
    public static void ClearDragCursor(NodeArena? arena)
    {
        if (arena is null)
        {
            return;
        }
        bool cleared = false;
        if (DragCursors.TryGetValue(arena, out DragCursorState? state) && state.Active is not null)
        {
            state.Active = null;
            cleared = true;
        }
        if (cleared && VelaUiHost.MainSession is { IsClosed: false } session && ReferenceEquals(session.Arena, arena))
        {
            NodeId hovered = session.Input.HoveredNode;
            CursorKind next = !hovered.IsNone && arena.IsAlive(hovered)
                ? ResolveCssCursor(arena, hovered) ?? CursorKind.Default
                : CursorKind.Default;
            session.Window.SetCursor(next);
        }
    }

    /// <inheritdoc />
    public CursorKind? ResolveCursor(NodeArena arena, NodeId node)
    {
        if (DragCursors.TryGetValue(arena, out DragCursorState? drag) && drag.Active is { } locked)
        {
            return locked;
        }
        return ResolveCssCursor(arena, node);
    }

    private static CursorKind? ResolveCssCursor(NodeArena arena, NodeId node)
    {
        NodeId current = node;
        while (!current.IsNone && arena.IsAlive(current))
        {
            CssCursor css = StyleResolver.GetComputedCursor(arena, current);
            if (css != CssCursor.Auto)
            {
                return MapCssCursor(css);
            }
            current = arena.GetTopology(current).Parent;
        }
        return null;
    }

    /// <summary>将 CSS <see cref="CssCursor" /> 映射为平台 <see cref="CursorKind" />。</summary>
    internal static CursorKind MapCssCursor(CssCursor css) => css switch
    {
        CssCursor.Default => CursorKind.Default,
        CssCursor.Pointer or CssCursor.Grab or CssCursor.Grabbing => CursorKind.Hand,
        CssCursor.Text => CursorKind.Text,
        CssCursor.Crosshair => CursorKind.Crosshair,
        CssCursor.Wait or CssCursor.Progress => CursorKind.Wait,
        CssCursor.NotAllowed => CursorKind.NotAllowed,
        CssCursor.NsResize or CssCursor.RowResize => CursorKind.ResizeNS,
        CssCursor.EwResize or CssCursor.ColResize => CursorKind.ResizeEW,
        CssCursor.NeswResize => CursorKind.ResizeNESW,
        CssCursor.NwseResize => CursorKind.ResizeNWSE,
        CssCursor.Move => CursorKind.Move,
        _ => CursorKind.Default,
    };

    private sealed class DragCursorState
    {
        public CursorKind? Active { get; set; }
    }
}
