using VelaShell.Controls.Themes;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>侧栏分区填满剩余空间，浮层按内容限高。</summary>
public enum SidebarScrollHost { Section, Rail, Targets }

/// <summary>侧栏列表共用滚动区。ArcScrollArea 的装饰滑块在无溢出时也会显示，且不接受拖动。</summary>
public partial class SidebarScrollArea
{
    private readonly record struct Thumb(float Top, float Height);
    private readonly ArcScopedState<Thumb> _thumb = new(default);
    private readonly ArcScopedState<bool> _hover = new(false);
    private readonly ArcScopedState<bool> _dragging = new(false);
    private NodeId _viewport = NodeId.None;
    private float _grabOffset;

    private bool Expanded => _hover.Value || _dragging.Value;
    private float ThumbWidth => Expanded ? VelaShellDesignTokens.ScrollBarThumbExpanded : VelaShellDesignTokens.ScrollBarThumbCollapsed;
    private ColorRgba ThumbColor
    {
        get
        {
            var theme = MountedArena is { } arena ? VelaThemeState.TryGet(arena) : null;
            var tokens = (theme ?? VelaUiHost.ThemeState).Tokens.Value;
            return _dragging.Value ? tokens.ScrollBarThumbFillPressed
                : _hover.Value ? tokens.ScrollBarThumbFillPointerOver : tokens.ScrollBarThumbFill;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _thumb.Attach(ref disposables);
        _hover.Attach(ref disposables);
        _dragging.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (VelaUiHost.MainSession is { } session && ReferenceEquals(session.Arena, arena))
        {
            session.FrameRendered += SyncThumb;
            disposables.Add(new ActionDisposable(() => session.FrameRendered -= SyncThumb));
        }
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    // 布局完成后再读实际滚动范围，覆盖过滤、折叠、分隔条拖动和窗口缩放。
    private void SyncThumb(FrameMetrics _)
    {
        if (MountedArena is not { } arena || !arena.IsAlive(_viewport)) return;
        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, _viewport);
        float height = state.ViewportHeight;
        // 小数行高相加后可能残留不足半像素的滚动范围。
        if (state.MaxScrollY <= 0.5f || height <= 0f)
        {
            if (_thumb.Value.Height > 0f)
            {
                _thumb.Value = default;
                _hover.Value = _dragging.Value = false;
            }
            return;
        }
        float minThumb = MathF.Min(24f, height / 2f);
        float size = MathF.Max(minThumb, height * height / state.ScrollContentHeight);
        _thumb.Value = new Thumb((height - size) * state.ScrollOffsetY / state.MaxScrollY, size);
    }

    private void Scroll(RoutedEvent e)
    {
        if (MountedArena is { } arena && LayoutStyleTable.ScrollBy(arena, _viewport, 0f, e.DeltaY))
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void EnterTrack(RoutedEvent _) => _hover.Value = true;
    private void LeaveTrack(RoutedEvent _) => _hover.Value = false;

    private void StartDrag(RoutedEvent e)
    {
        if (e.PointerButton != 0 || MountedArena is not { } arena) return;
        float y = e.PointerY - OverlayPositioner.ComputeNodeViewportRect(arena, _viewport).Y;
        Thumb thumb = _thumb.Value;
        _grabOffset = y - thumb.Top;
        _dragging.Value = true;
        arena.SetPointerCapture(e.CurrentTarget, e.PointerId);
        if (_grabOffset < 0f || _grabOffset > thumb.Height)
        {
            _grabOffset = thumb.Height / 2f;
            Drag(e);
        }
        e.StopPropagation();
    }

    private void Drag(RoutedEvent e)
    {
        if (MountedArena is not { } arena || !arena.HasPointerCapture(e.CurrentTarget, e.PointerId)) return;
        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, _viewport);
        float travel = state.ViewportHeight - _thumb.Value.Height;
        if (travel <= 0f) return;
        float top = e.PointerY - OverlayPositioner.ComputeNodeViewportRect(arena, _viewport).Y - _grabOffset;
        LayoutStyleTable.SetScrollOffset(arena, _viewport, 0f, state.MaxScrollY * Math.Clamp(top / travel, 0f, 1f));
        e.StopPropagation();
    }

    private void EndDrag(RoutedEvent e)
    {
        MountedArena?.ReleasePointerCapture(e.CurrentTarget, e.PointerId);
        _dragging.Value = false;
    }
}
