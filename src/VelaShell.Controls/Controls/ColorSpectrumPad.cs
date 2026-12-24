using VelaShell.Controls.Themes;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 取色器的饱和度 / 明度面板:横轴是饱和度(左 0 右 1),纵轴是明度(上 1 下 0),底色是当前色相的纯色。
/// </summary>
/// <remarks>
/// <para>
/// 拖动过程中只改 <see cref="Saturation" /> / <see cref="Value" />,松手时才发 <see cref="Committed" /> ——
/// 强调色一改就要重派生全套主题令牌,松手写回避免拖拽期间频繁重算。方向键左右调饱和度、上下调明度,
/// 每次 1%,按住 Shift 每次 10%;每按一次触发一次 <see cref="Committed" />。
/// </para>
/// <para>
/// 面板里的白与黑、滑块白圈与暗阴影属于 HSV 色彩空间本身(饱和度 0 = 白,明度 0 = 黑),与主题无关。
/// </para>
/// </remarks>
public sealed class ColorSpectrumPad : WowComponent
{
    /// <summary>默认面板宽度(与 DESIGN.md §5.2 浮层一致)。</summary>
    public const double DefaultWidth = 236d;

    /// <summary>默认面板高度(与 DESIGN.md §5.2 一致)。</summary>
    public const double DefaultHeight = 148d;

    private const float ThumbRadius = 7f;
    private const double KeyStep = 0.01;
    private const double LargeKeyStep = 0.1;
    private const float OverlayViewBoxWidth = 236f;
    private const float OverlayViewBoxHeight = 148f;

    // HSV 色彩空间固有渐变:左白→右透(饱和度轴),上透→下黑(明度轴)。
    private static readonly ColorRgba HsvWhite = new(255, 255, 255, 255);
    private static readonly ColorRgba HsvWhiteClear = new(255, 255, 255, 0);
    private static readonly ColorRgba HsvBlackClear = new(0, 0, 0, 0);
    private static readonly ColorRgba HsvBlack = new(0, 0, 0, 255);
    private static readonly ColorRgba ThumbShadowColor = new(0, 0, 0, 115);

    /// <summary>横向饱和度线性渐变画刷(左白→右透明)。</summary>
    public static LinearGradientBrush WhiteToClearGradient { get; } = LinearGradientBrush.FromPoints(
        0f, 0f, 1f, 0f,
        [new GradientStop(0f, HsvWhite), new GradientStop(1f, HsvWhiteClear)]);

    /// <summary>纵向明度线性渐变画刷(上透明→下黑)。</summary>
    public static LinearGradientBrush ClearToBlackGradient { get; } = LinearGradientBrush.FromPoints(
        0f, 0f, 0f, 1f,
        [new GradientStop(0f, HsvBlackClear), new GradientStop(1f, HsvBlack)]);

    private static readonly NodeVectorPathSpec SharedWhiteFallbackSpec = BuildWhiteFallbackSpec();
    private static readonly NodeVectorPathSpec SharedBlackFallbackSpec = BuildBlackFallbackSpec();

    private double _hue;
    private Signal<double>? _hueSig;

    private double _saturation = 1d;
    private Signal<double>? _saturationSig;

    private double _value = 1d;
    private Signal<double>? _valueSig;

    private ColorRgba? _borderColor;
    private Signal<ColorRgba?>? _borderColorSig;

    private ColorRgba? _focusColor;
    private Signal<ColorRgba?>? _focusColorSig;

    private double _cornerRadius = 4d;
    private Signal<double>? _cornerRadiusSig;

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

    /// <summary>横向白→透明叠加层节点。</summary>
    public NodeId WhiteOverlayNode { get; private set; } = NodeId.None;

    /// <summary>纵向透明→黑叠加层节点。</summary>
    public NodeId BlackOverlayNode { get; private set; } = NodeId.None;

    /// <summary>当前色点滑块节点。</summary>
    public NodeId ThumbNode { get; private set; } = NodeId.None;

    /// <summary>拖拽松手或键盘调整一次后触发:此时颜色可写回宿主设置。</summary>
    public event EventHandler? Committed;

    /// <summary>饱和度或明度变化时实时触发(含拖拽过程)。</summary>
    public event EventHandler? ValueChanged;

    /// <summary>色相,0–360。决定面板纯色基底。</summary>
    public double Hue
    {
        get => _hueSig is not null ? _hueSig.Value : _hue;
        set
        {
            double coerced = CoerceHue(value);
            if (_hueSig is not null) _hueSig.Value = coerced;
            _hue = coerced;
        }
    }

    /// <summary>饱和度,0–1(横轴)。</summary>
    public double Saturation
    {
        get => _saturationSig is not null ? _saturationSig.Value : _saturation;
        set
        {
            double coerced = CoerceUnit(value);
            bool changed = !coerced.Equals(_saturation);
            if (_saturationSig is not null) _saturationSig.Value = coerced;
            _saturation = coerced;
            if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>明度,0–1(纵轴,上为 1)。</summary>
    public double Value
    {
        get => _valueSig is not null ? _valueSig.Value : _value;
        set
        {
            double coerced = CoerceUnit(value);
            bool changed = !coerced.Equals(_value);
            if (_valueSig is not null) _valueSig.Value = coerced;
            _value = coerced;
            if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>面板常态边框色。</summary>
    public ColorRgba? BorderColor
    {
        get => _borderColorSig is not null ? _borderColorSig.Value : _borderColor;
        set
        {
            if (_borderColorSig is not null) _borderColorSig.Value = value;
            _borderColor = value;
        }
    }

    /// <summary>键盘聚焦时的描边色。</summary>
    public ColorRgba? FocusColor
    {
        get => _focusColorSig is not null ? _focusColorSig.Value : _focusColor;
        set
        {
            if (_focusColorSig is not null) _focusColorSig.Value = value;
            _focusColor = value;
        }
    }

    /// <summary>圆角半径(像素),默认 4。</summary>
    public double CornerRadius
    {
        get => _cornerRadiusSig is not null ? _cornerRadiusSig.Value : _cornerRadius;
        set
        {
            double safe = double.IsFinite(value) && value >= 0d ? value : 0d;
            if (_cornerRadiusSig is not null) _cornerRadiusSig.Value = safe;
            _cornerRadius = safe;
        }
    }

    /// <summary>面板宽度(像素)。</summary>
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

    /// <summary>面板高度(像素)。</summary>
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

    /// <summary>可选渲染管线;提供后直接通过 <see cref="RenderFramePipeline.SetNodeBackgroundGradient" /> 绑定硬件线性渐变。</summary>
    public RenderFramePipeline? Pipeline
    {
        get => _pipelineSig is not null ? _pipelineSig.Value : _pipeline;
        set
        {
            if (_pipelineSig is not null) _pipelineSig.Value = value;
            _pipeline = value;
        }
    }

    /// <summary>当前 HSV 坐标对应的 RGB 颜色。</summary>
    public ColorRgba CurrentColor => ColorHex.HsvToRgb(Hue, Saturation, Value);

    /// <summary>把面板局部坐标换算成饱和度与明度(越界坐标夹紧到 [0, 1])。</summary>
    /// <param name="x">局部 X 坐标。</param>
    /// <param name="y">局部 Y 坐标。</param>
    /// <param name="width">面板宽度。</param>
    /// <param name="height">面板高度。</param>
    /// <returns>饱和度与明度,各 0–1。</returns>
    public static (double Saturation, double Value) FromPoint(double x, double y, double width, double height) =>
        (width <= 0d ? 0d : Math.Clamp(x / width, 0d, 1d),
         height <= 0d ? 0d : 1d - Math.Clamp(y / height, 0d, 1d));

    /// <summary>把视口坐标相对 <paramref name="bounds" /> 换算成饱和度与明度。</summary>
    public static (double Saturation, double Value) FromPoint(float pointerX, float pointerY, LayoutRect bounds) =>
        FromPoint(pointerX - bounds.X, pointerY - bounds.Y, bounds.Width, bounds.Height);

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "ColorSpectrumPad");
        NodeId whiteLayer = ctx.CreateElement(ElementTag.Path, "ColorSpectrumPad.WhiteGradient");
        NodeId blackLayer = ctx.CreateElement(ElementTag.Path, "ColorSpectrumPad.BlackGradient");
        NodeId thumb = ctx.CreateElement(ElementTag.Div, "ColorSpectrumPad.Thumb");

        ctx.AttachChild(root, whiteLayer);
        ctx.AttachChild(root, blackLayer);
        ctx.AttachChild(root, thumb);

        WhiteOverlayNode = whiteLayer;
        BlackOverlayNode = blackLayer;
        ThumbNode = thumb;

        arena.SetTabIndex(root, 0);
        arena.SetBoundaries(whiteLayer, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(blackLayer, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(thumb, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.SetOverflow(OverflowMode.Hidden);

        ConfigureOverlay(arena, whiteLayer);
        ConfigureOverlay(arena, blackLayer);

        ref ExtendedLayoutStyle thumbExt = ref LayoutStyleTable.Edit(arena, thumb);
        thumbExt.Position = PositionType.Absolute;

        RenderFramePipeline? attachedPipeline = null;

        disposables.Add(new ActionDisposable(() =>
        {
            _dragging = false;
            _mountedArena = null;
            WhiteOverlayNode = NodeId.None;
            BlackOverlayNode = NodeId.None;
            ThumbNode = NodeId.None;
            ClearSignals();
        }));
        disposables.Add(new ActionDisposable(() =>
        {
            if (attachedPipeline is not null)
            {
                attachedPipeline.SetNodeBackgroundGradient(whiteLayer, null);
                attachedPipeline.SetNodeBackgroundGradient(blackLayer, null);
                attachedPipeline = null;
            }
            VectorPathTable? table = VectorPathTable.TryGetFor(arena);
            if (table is not null)
            {
                if (arena.IsAlive(whiteLayer)) table.Clear(arena, whiteLayer);
                if (arena.IsAlive(blackLayer)) table.Clear(arena, blackLayer);
            }
        }));

        // 同步渐变画刷(有 Pipeline 走 GPU 硬件线性渐变,无 Pipeline 走 VectorPath 渐变回退)。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(whiteLayer) || !arena.IsAlive(blackLayer))
            {
                return;
            }
            RenderFramePipeline? pipeline = Pipeline;
            if (attachedPipeline is not null && !ReferenceEquals(attachedPipeline, pipeline))
            {
                attachedPipeline.SetNodeBackgroundGradient(whiteLayer, null);
                attachedPipeline.SetNodeBackgroundGradient(blackLayer, null);
                attachedPipeline = null;
            }

            if (pipeline is not null)
            {
                VectorPathTable? table = VectorPathTable.TryGetFor(arena);
                table?.Clear(arena, whiteLayer);
                table?.Clear(arena, blackLayer);
                pipeline.SetNodeBackgroundGradient(whiteLayer, WhiteToClearGradient);
                pipeline.SetNodeBackgroundGradient(blackLayer, ClearToBlackGradient);
                attachedPipeline = pipeline;
            }
            else
            {
                VectorPathTable table = VectorPathTable.For(arena);
                table.Set(arena, whiteLayer, SharedWhiteFallbackSpec);
                table.Set(arena, blackLayer, SharedBlackFallbackSpec);
            }
        }, scheduler));

        // 同步基底纯色、边框、圆角、尺寸与滑块位置。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root) || !arena.IsAlive(thumb))
            {
                return;
            }

            float w = (float)Width;
            float h = (float)Height;
            float radius = (float)CornerRadius;
            double hue = Hue;
            double sat = Saturation;
            double val = Value;
            bool isFocused = _focusedSig?.Value ?? _focused;

            VelaThemeTokens? theme = VelaThemeState.TryGet(arena)?.Tokens.Value;
            ColorRgba? border = BorderColor ?? theme?.BorderPrimary;
            ColorRgba? focus = FocusColor ?? theme?.Accent;
            ColorRgba? frameColor = isFocused ? (focus ?? border) : border;
            float borderWidth = frameColor.HasValue ? (isFocused ? 2f : 1f) : 0f;

            var rootDecl = new StyleDeclaration
            {
                Width = w,
                Height = h,
                Background = ColorHex.HsvToRgb(hue, 1d, 1d),
                BorderRadius = radius,
            };
            if (frameColor.HasValue)
            {
                rootDecl.Border = EdgeInsets.All(borderWidth);
                rootDecl.BorderColor = frameColor.Value;
            }
            StyleResolver.SetInlineStyle(arena, root, rootDecl);

            var overlayDecl = new StyleDeclaration
            {
                Width = w,
                Height = h,
                BorderRadius = radius,
            };
            StyleResolver.SetInlineStyle(arena, whiteLayer, overlayDecl);
            StyleResolver.SetInlineStyle(arena, blackLayer, overlayDecl);

            float thumbDiameter = ThumbRadius * 2f;
            float thumbLeft = (float)(sat * w) - ThumbRadius;
            float thumbTop = (float)((1d - val) * h) - ThumbRadius;

            ref ExtendedLayoutStyle tExt = ref LayoutStyleTable.Edit(arena, thumb);
            tExt.InsetLeft = LayoutLength.Px(thumbLeft);
            tExt.InsetTop = LayoutLength.Px(thumbTop);

            StyleResolver.SetInlineStyle(arena, thumb, new StyleDeclaration
            {
                Width = thumbDiameter,
                Height = thumbDiameter,
                BorderRadius = ThumbRadius,
                Background = ColorHex.HsvToRgb(hue, sat, val),
                Border = EdgeInsets.All(2f),
                BorderColor = HsvWhite,
                BoxShadow = new BoxShadowToken(
                    new BoxShadowLayer(0f, 0f, 0f, 1.5f, ThumbShadowColor),
                    LayerCount: 1),
            });
        }, scheduler));

        // 交互事件:指针拖拽 + 捕获 + 键盘微调。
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
        MoveToPointer(evt);
        evt.StopPropagation();
    }

    private void HandlePointerMove(RoutedEvent evt)
    {
        if (!_dragging)
        {
            return;
        }
        MoveToPointer(evt);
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
        (double ds, double dv) = (VirtualKey)evt.KeyCode switch
        {
            VirtualKey.Left => (-step, 0d),
            VirtualKey.Right => (step, 0d),
            VirtualKey.Up => (0d, step),
            VirtualKey.Down => (0d, -step),
            _ => (0d, 0d),
        };
        if (ds == 0d && dv == 0d)
        {
            return;
        }
        Saturation += ds;
        Value += dv;
        Committed?.Invoke(this, EventArgs.Empty);
        evt.PreventDefault();
        evt.StopPropagation();
    }

    private void MoveToPointer(RoutedEvent evt)
    {
        LayoutRect bounds = ResolveBounds();
        (double saturation, double value) = FromPoint(evt.PointerX, evt.PointerY, bounds);
        Saturation = saturation;
        Value = value;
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

    private static void ConfigureOverlay(NodeArena arena, NodeId node)
    {
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, node);
        ext.Position = PositionType.Absolute;
        ext.SetInset(LayoutLength.Px(0f));
    }

    private static double CoerceUnit(double value) => double.IsNaN(value) ? 0d : Math.Clamp(value, 0d, 1d);

    private static double CoerceHue(double value) => double.IsNaN(value) ? 0d : Math.Clamp(value, 0d, 360d);

    private static NodeVectorPathSpec BuildWhiteFallbackSpec()
    {
        const int steps = 32;
        var layers = new VectorPathLayer[steps];
        float stepW = OverlayViewBoxWidth / steps;
        for (int i = 0; i < steps; i++)
        {
            float x0 = i * stepW;
            float x1 = x0 + stepW + 0.5f;
            var builder = new VectorPathBuilder(5);
            builder.MoveTo(x0, 0f).LineTo(x1, 0f).LineTo(x1, OverlayViewBoxHeight).LineTo(x0, OverlayViewBoxHeight).Close();
            float t = (i + 0.5f) / steps;
            byte alpha = (byte)Math.Clamp(MathF.Round((1f - t) * 255f), 0f, 255f);
            layers[i] = new VectorPathLayer(
                builder.Build(),
                ViewBoxWidth: OverlayViewBoxWidth,
                ViewBoxHeight: OverlayViewBoxHeight,
                FillRgba: new ColorRgba(255, 255, 255, alpha).Packed,
                UseCurrentColorForFill: false);
        }
        return new NodeVectorPathSpec(layers);
    }

    private static NodeVectorPathSpec BuildBlackFallbackSpec()
    {
        const int steps = 28;
        var layers = new VectorPathLayer[steps];
        float stepH = OverlayViewBoxHeight / steps;
        for (int i = 0; i < steps; i++)
        {
            float y0 = i * stepH;
            float y1 = y0 + stepH + 0.5f;
            var builder = new VectorPathBuilder(5);
            builder.MoveTo(0f, y0).LineTo(OverlayViewBoxWidth, y0).LineTo(OverlayViewBoxWidth, y1).LineTo(0f, y1).Close();
            float t = (i + 0.5f) / steps;
            byte alpha = (byte)Math.Clamp(MathF.Round(t * 255f), 0f, 255f);
            layers[i] = new VectorPathLayer(
                builder.Build(),
                ViewBoxWidth: OverlayViewBoxWidth,
                ViewBoxHeight: OverlayViewBoxHeight,
                FillRgba: new ColorRgba(0, 0, 0, alpha).Packed,
                UseCurrentColorForFill: false);
        }
        return new NodeVectorPathSpec(layers);
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _hueSig = new Signal<double>(_hue, scheduler);
        _saturationSig = new Signal<double>(_saturation, scheduler);
        _valueSig = new Signal<double>(_value, scheduler);
        _borderColorSig = new Signal<ColorRgba?>(_borderColor, scheduler);
        _focusColorSig = new Signal<ColorRgba?>(_focusColor, scheduler);
        _cornerRadiusSig = new Signal<double>(_cornerRadius, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
        _heightSig = new Signal<double>(_height, scheduler);
        _pipelineSig = new Signal<RenderFramePipeline?>(_pipeline, scheduler);
        _focusedSig = new Signal<bool>(_focused, scheduler);
    }

    private void ClearSignals()
    {
        _hueSig = null;
        _saturationSig = null;
        _valueSig = null;
        _borderColorSig = null;
        _focusColorSig = null;
        _cornerRadiusSig = null;
        _widthSig = null;
        _heightSig = null;
        _pipelineSig = null;
        _focusedSig = null;
    }
}
