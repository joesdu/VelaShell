using VelaShell.Controls.Themes;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 取色器的色相条:从左到右 0–360 度,滑块是一个填着当前色相纯色的圆。
/// </summary>
/// <remarks>
/// 与 <see cref="ColorSpectrumPad" /> 同一套交互约定:拖动过程中只改 <see cref="Hue" />,松手才发
/// <see cref="Committed" />;方向键左右每次 1 度、按住 Shift 每次 10 度,Home / End 跳到两端。
/// 色带由 <see cref="ColorHex.HsvToRgb" /> 现算,没有写死任何色值。
/// </remarks>
public sealed class HueStrip : WowComponent
{
    /// <summary>默认宽度(像素,与 DESIGN.md §5.2 浮层一致)。</summary>
    public const double DefaultWidth = 236d;

    /// <summary>默认高度(像素,与 DESIGN.md §5.2 一致)。</summary>
    public const double DefaultHeight = 14d;

    private const double KeyStep = 1d;
    private const double LargeKeyStep = 10d;
    private const float FallbackViewBoxWidth = 222f;
    private const float FallbackViewBoxHeight = 8f;

    // 滑块白圈与暗阴影属于 HSV 滑块对照色,压在任意色相上都可读。
    private static readonly ColorRgba ThumbRingColor = new(255, 255, 255, 255);
    private static readonly ColorRgba ThumbShadowColor = new(0, 0, 0, 115);

    /// <summary>0°–360° 全色相线性渐变画刷(由 <see cref="ColorHex.HsvToRgb" /> 计算)。</summary>
    public static LinearGradientBrush SpectrumGradient { get; } = BuildSpectrumGradient();

    private static readonly NodeVectorPathSpec SharedSpectrumFallbackSpec = BuildSpectrumFallbackSpec();

    private double _hue;
    private Signal<double>? _hueSig;

    private ColorRgba? _focusColor;
    private Signal<ColorRgba?>? _focusColorSig;

    private double _width = DefaultWidth;
    private Signal<double>? _widthSig;

    private double _height = DefaultHeight;
    private Signal<double>? _heightSig;

    private RenderFramePipeline? _pipeline;
    private Signal<RenderFramePipeline?>? _pipelineSig;

    private bool _dragging;
    private bool _focused;
    private Signal<bool>? _focusedSig;
    private NodeArena? _mountedArena;

    /// <summary>彩虹轨道节点。</summary>
    public NodeId TrackNode { get; private set; } = NodeId.None;

    /// <summary>色相滑块节点。</summary>
    public NodeId ThumbNode { get; private set; } = NodeId.None;

    /// <summary>拖拽松手或键盘调整一次后触发。</summary>
    public event EventHandler? Committed;

    /// <summary>色相变化时实时触发(含拖拽过程)。</summary>
    public event EventHandler? HueChanged;

    /// <summary>色相,0–360。</summary>
    public double Hue
    {
        get => _hueSig is not null ? _hueSig.Value : _hue;
        set
        {
            double coerced = double.IsNaN(value) ? 0d : Math.Clamp(value, 0d, 360d);
            bool changed = !coerced.Equals(_hue);
            if (_hueSig is not null) _hueSig.Value = coerced;
            _hue = coerced;
            if (changed) HueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>键盘聚焦时滑块外圈的颜色。</summary>
    public ColorRgba? FocusColor
    {
        get => _focusColorSig is not null ? _focusColorSig.Value : _focusColor;
        set
        {
            if (_focusColorSig is not null) _focusColorSig.Value = value;
            _focusColor = value;
        }
    }

    /// <summary>色相条宽度(像素)。</summary>
    public double Width
    {
        get => _widthSig is not null ? _widthSig.Value : _width;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : DefaultWidth;
            if (_widthSig is not null) _widthSig.Value = safe;
            _width = safe;
        }
    }

    /// <summary>色相条高度(像素)。</summary>
    public double Height
    {
        get => _heightSig is not null ? _heightSig.Value : _height;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : DefaultHeight;
            if (_heightSig is not null) _heightSig.Value = safe;
            _height = safe;
        }
    }

    /// <summary>可选渲染管线;提供后直接通过 <see cref="RenderFramePipeline.SetNodeBackgroundGradient" /> 绑定硬件彩虹渐变。</summary>
    public RenderFramePipeline? Pipeline
    {
        get => _pipelineSig is not null ? _pipelineSig.Value : _pipeline;
        set
        {
            if (_pipelineSig is not null) _pipelineSig.Value = value;
            _pipeline = value;
        }
    }

    /// <summary>
    /// 把色相条局部横坐标换算成色相。滑块圆心只在 <c>[半径, 宽 − 半径]</c> 之间走 ——
    /// 两端的滑块不会被裁掉一半,而且点在最左 / 最右那一小段上就是 0 / 360。
    /// </summary>
    /// <param name="x">局部横坐标。</param>
    /// <param name="width">色相条宽度。</param>
    /// <param name="height">色相条高度。</param>
    /// <returns>色相,0–360。</returns>
    public static double FromX(double x, double width, double height)
    {
        double radius = height / 2d;
        double track = width - (2d * radius);
        return track <= 0d ? 0d : Math.Clamp((x - radius) / track, 0d, 1d) * 360d;
    }

    /// <summary>把视口横坐标相对 <paramref name="bounds" /> 换算成色相(0–360)。</summary>
    public static double FromX(float pointerX, LayoutRect bounds) =>
        FromX(pointerX - bounds.X, bounds.Width, bounds.Height);

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "HueStrip");
        NodeId track = ctx.CreateElement(ElementTag.Path, "HueStrip.Track");
        NodeId thumb = ctx.CreateElement(ElementTag.Div, "HueStrip.Thumb");

        ctx.AttachChild(root, track);
        ctx.AttachChild(root, thumb);

        TrackNode = track;
        ThumbNode = thumb;

        arena.SetTabIndex(root, 0);
        arena.SetBoundaries(track, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(thumb, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;

        ref ExtendedLayoutStyle trackExt = ref LayoutStyleTable.Edit(arena, track);
        trackExt.Position = PositionType.Absolute;
        trackExt.SetOverflow(OverflowMode.Hidden);

        ref ExtendedLayoutStyle thumbExt = ref LayoutStyleTable.Edit(arena, thumb);
        thumbExt.Position = PositionType.Absolute;

        RenderFramePipeline? attachedPipeline = null;

        disposables.Add(new ActionDisposable(() =>
        {
            _dragging = false;
            _mountedArena = null;
            TrackNode = NodeId.None;
            ThumbNode = NodeId.None;
            ClearSignals();
        }));
        disposables.Add(new ActionDisposable(() =>
        {
            if (attachedPipeline is not null)
            {
                attachedPipeline.SetNodeBackgroundGradient(track, null);
                attachedPipeline = null;
            }
            if (arena.IsAlive(track))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, track);
            }
        }));

        // 同步彩虹轨道渐变。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(track))
            {
                return;
            }
            RenderFramePipeline? pipeline = Pipeline;
            if (attachedPipeline is not null && !ReferenceEquals(attachedPipeline, pipeline))
            {
                attachedPipeline.SetNodeBackgroundGradient(track, null);
                attachedPipeline = null;
            }

            if (pipeline is not null)
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, track);
                pipeline.SetNodeBackgroundGradient(track, SpectrumGradient);
                attachedPipeline = pipeline;
            }
            else
            {
                VectorPathTable.For(arena).Set(arena, track, SharedSpectrumFallbackSpec);
            }
        }, scheduler));

        // 同步轨道尺寸与滑块位置。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root) || !arena.IsAlive(track) || !arena.IsAlive(thumb))
            {
                return;
            }

            float w = (float)Width;
            float h = (float)Height;
            float radius = h * 0.5f;
            float barHeight = MathF.Max(4f, h - 6f);
            float barWidth = MathF.Max(0f, w - (2f * radius));
            float barTop = (h - barHeight) * 0.5f;
            double hue = Hue;
            bool isFocused = _focusedSig?.Value ?? _focused;

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                Width = w,
                Height = h,
            });

            ref ExtendedLayoutStyle trExt = ref LayoutStyleTable.Edit(arena, track);
            trExt.InsetLeft = LayoutLength.Px(radius);
            trExt.InsetTop = LayoutLength.Px(barTop);
            StyleResolver.SetInlineStyle(arena, track, new StyleDeclaration
            {
                Width = barWidth,
                Height = barHeight,
                BorderRadius = barHeight * 0.5f,
            });

            float thumbCenterX = radius + (float)(hue / 360d * barWidth);
            float thumbDiameter = MathF.Max(4f, h - 1f);
            float thumbRadius = thumbDiameter * 0.5f;

            ref ExtendedLayoutStyle thExt = ref LayoutStyleTable.Edit(arena, thumb);
            thExt.InsetLeft = LayoutLength.Px(thumbCenterX - thumbRadius);
            thExt.InsetTop = LayoutLength.Px(radius - thumbRadius);

            VelaThemeTokens? theme = VelaThemeState.TryGet(arena)?.Tokens.Value;
            ColorRgba? focus = FocusColor ?? theme?.Accent;
            ColorRgba ringShadow = isFocused && focus.HasValue ? focus.Value : ThumbShadowColor;
            float ringSpread = isFocused && focus.HasValue ? 2f : 1f;

            StyleResolver.SetInlineStyle(arena, thumb, new StyleDeclaration
            {
                Width = thumbDiameter,
                Height = thumbDiameter,
                BorderRadius = thumbRadius,
                Background = ColorHex.HsvToRgb(hue, 1d, 1d),
                Border = EdgeInsets.All(2f),
                BorderColor = ThumbRingColor,
                BoxShadow = new BoxShadowToken(
                    new BoxShadowLayer(0f, 0f, 0f, ringSpread, ringShadow),
                    LayerCount: 1),
            });
        }, scheduler));

        Action<RoutedEvent> onDown = HandlePointerDown;
        Action<RoutedEvent> onMove = HandlePointerMove;
        Action<RoutedEvent> onUp = HandlePointerUp;
        Action<RoutedEvent> onCancel = HandlePointerCancel;
        Action<RoutedEvent> onLostCapture = _ => EndDrag();
        Action<RoutedEvent> onKeyDown = HandleKeyDown;
        Action<RoutedEvent> onFocus = _ => SetFocused(true);
        Action<RoutedEvent> onBlur = _ => SetFocused(false);

        arena.AddEventListener(root, EventKind.PointerDown, onDown);
        arena.AddEventListener(root, EventKind.PointerMove, onMove);
        arena.AddEventListener(root, EventKind.PointerUp, onUp);
        arena.AddEventListener(root, EventKind.PointerCancel, onCancel);
        arena.AddEventListener(root, EventKind.LostPointerCapture, onLostCapture);
        arena.AddEventListener(root, EventKind.KeyDown, onKeyDown);
        arena.AddEventListener(root, EventKind.Focus, onFocus);
        arena.AddEventListener(root, EventKind.Blur, onBlur);

        disposables.Add(new ActionDisposable(() =>
        {
            if (!arena.IsAlive(root)) return;
            arena.RemoveEventListener(root, EventKind.PointerDown, onDown);
            arena.RemoveEventListener(root, EventKind.PointerMove, onMove);
            arena.RemoveEventListener(root, EventKind.PointerUp, onUp);
            arena.RemoveEventListener(root, EventKind.PointerCancel, onCancel);
            arena.RemoveEventListener(root, EventKind.LostPointerCapture, onLostCapture);
            arena.RemoveEventListener(root, EventKind.KeyDown, onKeyDown);
            arena.RemoveEventListener(root, EventKind.Focus, onFocus);
            arena.RemoveEventListener(root, EventKind.Blur, onBlur);
        }));

        return root;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                ClearSignals();
            }
        }
    }

    private void HandlePointerDown(RoutedEvent evt)
    {
        if (evt.PointerButton != 0)
        {
            return;
        }
        _dragging = true;
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.SetPointerCapture(RootNode, evt.PointerId);
        }
        Hue = FromX(evt.PointerX, ResolveBounds());
        evt.StopPropagation();
    }

    private void HandlePointerMove(RoutedEvent evt)
    {
        if (!_dragging)
        {
            return;
        }
        Hue = FromX(evt.PointerX, ResolveBounds());
        evt.StopPropagation();
    }

    private void HandlePointerUp(RoutedEvent evt)
    {
        if (!_dragging)
        {
            return;
        }
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.ReleasePointerCapture(RootNode, evt.PointerId);
        }
        EndDrag();
        evt.StopPropagation();
    }

    private void HandlePointerCancel(RoutedEvent evt)
    {
        if (!_dragging)
        {
            return;
        }
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.ReleasePointerCapture(RootNode, evt.PointerId);
        }
        EndDrag();
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        double step = evt.Modifiers.HasFlag(KeyModifiers.Shift) ? LargeKeyStep : KeyStep;
        double? nextHue = (VirtualKey)evt.KeyCode switch
        {
            VirtualKey.Left or VirtualKey.Down => Hue - step,
            VirtualKey.Right or VirtualKey.Up => Hue + step,
            VirtualKey.Home => 0d,
            VirtualKey.End => 360d,
            _ => null,
        };
        if (nextHue is not { } hue)
        {
            return;
        }
        Hue = hue;
        Committed?.Invoke(this, EventArgs.Empty);
        evt.PreventDefault();
        evt.StopPropagation();
    }

    private LayoutRect ResolveBounds()
    {
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            LayoutRect box = OverlayPositioner.ComputeNodeViewportRect(arena, RootNode);
            if (box.Width > 0f && box.Height > 0f)
            {
                return box;
            }
        }
        return new LayoutRect(0f, 0f, (float)Width, (float)Height);
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }
        _dragging = false;
        Committed?.Invoke(this, EventArgs.Empty);
    }

    private void SetFocused(bool focused)
    {
        _focused = focused;
        if (_focusedSig is not null)
        {
            _focusedSig.Value = focused;
        }
    }

    private static LinearGradientBrush BuildSpectrumGradient()
    {
        var stops = new GradientStop[7];
        for (int stop = 0; stop <= 6; stop++)
        {
            stops[stop] = new GradientStop(stop / 6f, ColorHex.HsvToRgb(stop * 60d, 1d, 1d));
        }
        return LinearGradientBrush.FromPoints(0f, 0f, 1f, 0f, stops);
    }

    private static NodeVectorPathSpec BuildSpectrumFallbackSpec()
    {
        const int segments = 36;
        var layers = new VectorPathLayer[segments];
        float segW = FallbackViewBoxWidth / segments;
        for (int i = 0; i < segments; i++)
        {
            float x0 = i * segW;
            float x1 = x0 + segW + 0.5f;
            var builder = new VectorPathBuilder(5);
            builder.MoveTo(x0, 0f).LineTo(x1, 0f).LineTo(x1, FallbackViewBoxHeight).LineTo(x0, FallbackViewBoxHeight).Close();
            ColorRgba color = ColorHex.HsvToRgb(i / (double)segments * 360d, 1d, 1d);
            layers[i] = new VectorPathLayer(
                builder.Build(),
                ViewBoxWidth: FallbackViewBoxWidth,
                ViewBoxHeight: FallbackViewBoxHeight,
                FillRgba: color.Packed,
                UseCurrentColorForFill: false);
        }
        return new NodeVectorPathSpec(layers);
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _hueSig = new Signal<double>(_hue, scheduler);
        _focusColorSig = new Signal<ColorRgba?>(_focusColor, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
        _heightSig = new Signal<double>(_height, scheduler);
        _pipelineSig = new Signal<RenderFramePipeline?>(_pipeline, scheduler);
        _focusedSig = new Signal<bool>(_focused, scheduler);
    }

    private void ClearSignals()
    {
        _hueSig = null;
        _focusColorSig = null;
        _widthSig = null;
        _heightSig = null;
        _pipelineSig = null;
        _focusedSig = null;
    }
}
