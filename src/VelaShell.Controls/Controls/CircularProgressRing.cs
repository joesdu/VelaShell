using VelaShell.Controls.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 状态栏与加载卡片用的环形进度指示器(JetBrains / DESIGN.md §5.2 风格):一圈淡色轨道 + 一段主题色圆弧。
/// <para>
/// <see cref="IsIndeterminate" /> 为真时通过 <see cref="AnimationController" /> 在合成层以 1100ms 周期连续旋转
/// 100° 圆弧,零每帧路径重建;为假时圆弧从 12 点方向顺时针铺开到 <see cref="Value" /> 的比例。
/// </para>
/// </summary>
public sealed class CircularProgressRing : WowComponent
{
    /// <summary>不确定模式下旋转弧的张角(度)。</summary>
    public const float IndeterminateSweepDegrees = 100f;

    /// <summary>不确定模式下转满一圈的耗时(毫秒)。</summary>
    public const float IndeterminatePeriodMs = 1100f;

    /// <summary>未显式指定尺寸时的默认直径(14px,状态栏默认)。</summary>
    public const double DefaultSize = 14d;

    private const float ViewBoxSize = 100f;

    private static readonly KeyframeAnimation SpinKeyframes = new(
        "vela-progress-ring-spin",
        [
            new KeyframeStop(0f) { RotationDeg = 0f },
            new KeyframeStop(1f) { RotationDeg = 360f },
        ]);

    private double _value;
    private Signal<double>? _valueSig;

    private bool _isIndeterminate = true;
    private Signal<bool>? _isIndeterminateSig;

    private ColorRgba? _trackColor;
    private Signal<ColorRgba?>? _trackColorSig;

    private ColorRgba? _arcColor;
    private Signal<ColorRgba?>? _arcColorSig;

    private double _strokeThickness = 2d;
    private Signal<double>? _strokeThicknessSig;

    private double _size = DefaultSize;
    private Signal<double>? _sizeSig;

    private double? _width;
    private Signal<double?>? _widthSig;

    private double? _height;
    private Signal<double?>? _heightSig;

    private bool _isVisible = true;
    private Signal<bool>? _isVisibleSig;

    private AnimationController? _animations;
    private Signal<AnimationController?>? _animationsSig;

    /// <summary>底圈轨道矢量节点。</summary>
    public NodeId TrackNode { get; private set; } = NodeId.None;

    /// <summary>进度弧矢量节点(不确定态下由合成层旋转动画驱动)。</summary>
    public NodeId ArcNode { get; private set; } = NodeId.None;

    /// <summary>当前进度,取值 0–1(超出范围自动夹紧)。</summary>
    public double Value
    {
        get => _valueSig is not null ? _valueSig.Value : _value;
        set
        {
            double clamped = double.IsNaN(value) ? 0d : Math.Clamp(value, 0d, 1d);
            if (_valueSig is not null) _valueSig.Value = clamped;
            _value = clamped;
        }
    }

    /// <summary>是否为不确定进度(圆弧绕圈,忽略 <see cref="Value" />)。</summary>
    public bool IsIndeterminate
    {
        get => _isIndeterminateSig is not null ? _isIndeterminateSig.Value : _isIndeterminate;
        set
        {
            if (_isIndeterminateSig is not null) _isIndeterminateSig.Value = value;
            _isIndeterminate = value;
        }
    }

    /// <summary>底圈轨道颜色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>BorderSecondary</c>。</summary>
    public ColorRgba? TrackColor
    {
        get => _trackColorSig is not null ? _trackColorSig.Value : _trackColor;
        set
        {
            if (_trackColorSig is not null) _trackColorSig.Value = value;
            _trackColor = value;
        }
    }

    /// <summary>进度圆弧颜色;未设时优先取环境主题的 <c>Accent</c>,否则继承 CSS <c>color</c>。</summary>
    public ColorRgba? ArcColor
    {
        get => _arcColorSig is not null ? _arcColorSig.Value : _arcColor;
        set
        {
            if (_arcColorSig is not null) _arcColorSig.Value = value;
            _arcColor = value;
        }
    }

    /// <summary>圆环线宽(像素),默认 2px。</summary>
    public double StrokeThickness
    {
        get => _strokeThicknessSig is not null ? _strokeThicknessSig.Value : _strokeThickness;
        set
        {
            if (_strokeThicknessSig is not null) _strokeThicknessSig.Value = value;
            _strokeThickness = value;
        }
    }

    /// <summary>默认直径(像素),默认 14px。</summary>
    public double Size
    {
        get => _sizeSig is not null ? _sizeSig.Value : _size;
        set
        {
            if (_sizeSig is not null) _sizeSig.Value = value;
            _size = value;
        }
    }

    /// <summary>可选显式宽度(像素)。</summary>
    public double? Width
    {
        get => _widthSig is not null ? _widthSig.Value : _width;
        set
        {
            if (_widthSig is not null) _widthSig.Value = value;
            _width = value;
        }
    }

    /// <summary>可选显式高度(像素)。</summary>
    public double? Height
    {
        get => _heightSig is not null ? _heightSig.Value : _height;
        set
        {
            if (_heightSig is not null) _heightSig.Value = value;
            _height = value;
        }
    }

    /// <summary>是否可见;为 <c>false</c> 时自动暂停不确定态旋转动画。</summary>
    public bool IsVisible
    {
        get => _isVisibleSig is not null ? _isVisibleSig.Value : _isVisible;
        set
        {
            if (_isVisibleSig is not null) _isVisibleSig.Value = value;
            _isVisible = value;
        }
    }

    /// <summary>可选显式 <see cref="AnimationController" />(未设时回退到 Arena 关联的控制器)。</summary>
    public AnimationController? Animations
    {
        get => _animationsSig is not null ? _animationsSig.Value : _animations;
        set
        {
            if (_animationsSig is not null) _animationsSig.Value = value;
            _animations = value;
        }
    }

    /// <summary>计算有效渲染直径(像素)。</summary>
    public float ResolveDiameter()
    {
        double w = Width is { } ew && double.IsFinite(ew) && ew > 0d ? ew : (double.IsFinite(Size) && Size > 0d ? Size : DefaultSize);
        double h = Height is { } eh && double.IsFinite(eh) && eh > 0d ? eh : (double.IsFinite(Size) && Size > 0d ? Size : DefaultSize);
        return (float)Math.Min(w, h);
    }

    /// <summary>构造轨道圆环的矢量规格;无轨道色或尺寸过小时返回 null。</summary>
    public NodeVectorPathSpec? BuildTrackSpec(VelaThemeTokens? fallbackTheme = null)
    {
        float diameter = ResolveDiameter();
        float thickness = (float)Math.Max(1d, double.IsFinite(StrokeThickness) ? StrokeThickness : 2d);
        if (diameter <= thickness * 2f)
        {
            return null;
        }

        ColorRgba? track = TrackColor ?? fallbackTheme?.BorderSecondary;
        if (!track.HasValue)
        {
            return null;
        }

        float vbStroke = thickness * (ViewBoxSize / diameter);
        float radius = MathF.Max(1f, (ViewBoxSize - vbStroke) * 0.5f);
        VectorPath trackPath = VectorPath.CreateCircleArc(50f, 50f, radius, -90f, 360f);
        return NodeVectorPathSpec.FromLayer(VectorPathLayer.Stroked(
            trackPath,
            viewBoxSize: ViewBoxSize,
            strokeRgba: track.Value.Packed,
            strokeWidth: vbStroke,
            strokeCap: VectorStrokeCap.Butt));
    }

    /// <summary>构造进度弧(确定态按 <see cref="Value" /> 扫角,不确定态为 100° 圆弧)的矢量规格。</summary>
    public NodeVectorPathSpec? BuildArcSpec(VelaThemeTokens? fallbackTheme = null)
    {
        float diameter = ResolveDiameter();
        float thickness = (float)Math.Max(1d, double.IsFinite(StrokeThickness) ? StrokeThickness : 2d);
        if (diameter <= thickness * 2f)
        {
            return null;
        }

        float sweepDegrees = IsIndeterminate
            ? IndeterminateSweepDegrees
            : (float)(Math.Clamp(Value, 0d, 1d) * 360d);
        if (sweepDegrees <= 0.001f)
        {
            return null;
        }

        ColorRgba? arc = ArcColor ?? fallbackTheme?.Accent;
        float vbStroke = thickness * (ViewBoxSize / diameter);
        float radius = MathF.Max(1f, (ViewBoxSize - vbStroke) * 0.5f);
        VectorPath arcPath = VectorPath.CreateCircleArc(50f, 50f, radius, -90f, sweepDegrees);
        return NodeVectorPathSpec.FromLayer(VectorPathLayer.Stroked(
            arcPath,
            viewBoxSize: ViewBoxSize,
            strokeRgba: arc?.Packed ?? 0u,
            strokeWidth: vbStroke,
            strokeCap: VectorStrokeCap.Round,
            useCurrentColor: !arc.HasValue));
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "CircularProgressRing");
        NodeId trackNode = ctx.CreateElement(ElementTag.Path, "CircularProgressRing.Track");
        NodeId arcNode = ctx.CreateElement(ElementTag.Path, "CircularProgressRing.Arc");
        ctx.AttachChild(root, trackNode);
        ctx.AttachChild(root, arcNode);

        TrackNode = trackNode;
        ArcNode = arcNode;

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.HasFlexShrink = true;
        rootExt.FlexShrink = 0f;

        ConfigureAbsoluteFill(arena, trackNode);
        ConfigureAbsoluteFill(arena, arcNode);

        AnimationController? activeSpinController = null;

        disposables.Add(new ActionDisposable(() =>
        {
            ClearSignals();
            TrackNode = NodeId.None;
            ArcNode = NodeId.None;
        }));
        disposables.Add(new ActionDisposable(() =>
        {
            if (activeSpinController is not null)
            {
                activeSpinController.CancelAnimation(arcNode, SpinKeyframes.Name);
                activeSpinController = null;
            }
            VectorPathTable? table = VectorPathTable.TryGetFor(arena);
            if (table is not null)
            {
                if (arena.IsAlive(trackNode)) table.Clear(arena, trackNode);
                if (arena.IsAlive(arcNode)) table.Clear(arena, arcNode);
            }
        }));

        // 响应式尺寸、可见性与矢量路径同步。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }

            float w = Width is { } ew && double.IsFinite(ew) && ew > 0d ? (float)ew : (float)(double.IsFinite(Size) && Size > 0d ? Size : DefaultSize);
            float h = Height is { } eh && double.IsFinite(eh) && eh > 0d ? (float)eh : (float)(double.IsFinite(Size) && Size > 0d ? Size : DefaultSize);
            bool visible = IsVisible;

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                Width = w,
                Height = h,
                Opacity = visible ? 1f : 0f,
            });
            StyleResolver.SetInlineStyle(arena, trackNode, new StyleDeclaration { Width = w, Height = h });
            StyleResolver.SetInlineStyle(arena, arcNode, new StyleDeclaration { Width = w, Height = h });

            VelaThemeTokens? theme = VelaThemeState.TryGet(arena)?.Tokens.Value;
            NodeVectorPathSpec? trackSpec = BuildTrackSpec(theme);
            if (trackSpec is not null)
            {
                VectorPathTable.For(arena).Set(arena, trackNode, trackSpec);
            }
            else
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, trackNode);
            }

            NodeVectorPathSpec? arcSpec = BuildArcSpec(theme);
            if (arcSpec is not null)
            {
                VectorPathTable.For(arena).Set(arena, arcNode, arcSpec);
            }
            else
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, arcNode);
            }
        }, scheduler));

        // 响应式不确定态旋转动画:仅在 IsIndeterminate && IsVisible 时运行。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(arcNode))
            {
                return;
            }
            AnimationController? controller = Animations ?? StyleResolver.GetAnimationController(arena);
            if (activeSpinController is not null && !ReferenceEquals(activeSpinController, controller))
            {
                activeSpinController.CancelAnimation(arcNode, SpinKeyframes.Name);
                activeSpinController = null;
            }

            if (IsIndeterminate && IsVisible && controller is not null)
            {
                var spec = new AnimationSpec(
                    SpinKeyframes.Name,
                    durationMs: IndeterminatePeriodMs,
                    delayMs: 0f,
                    easing: CssEasing.Linear,
                    iterationCount: float.PositiveInfinity);
                controller.StartAnimation(arena, arcNode, SpinKeyframes, spec);
                activeSpinController = controller;
                return;
            }

            if (controller is not null)
            {
                controller.CancelAnimation(arcNode, SpinKeyframes.Name);
                if (ReferenceEquals(activeSpinController, controller))
                {
                    activeSpinController = null;
                }
            }
        }, scheduler));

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

    private static void ConfigureAbsoluteFill(NodeArena arena, NodeId node)
    {
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, node);
        ext.Position = PositionType.Absolute;
        ext.SetInset(LayoutLength.Px(0f));
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _valueSig = new Signal<double>(_value, scheduler);
        _isIndeterminateSig = new Signal<bool>(_isIndeterminate, scheduler);
        _trackColorSig = new Signal<ColorRgba?>(_trackColor, scheduler);
        _arcColorSig = new Signal<ColorRgba?>(_arcColor, scheduler);
        _strokeThicknessSig = new Signal<double>(_strokeThickness, scheduler);
        _sizeSig = new Signal<double>(_size, scheduler);
        _widthSig = new Signal<double?>(_width, scheduler);
        _heightSig = new Signal<double?>(_height, scheduler);
        _isVisibleSig = new Signal<bool>(_isVisible, scheduler);
        _animationsSig = new Signal<AnimationController?>(_animations, scheduler);
    }

    private void ClearSignals()
    {
        _valueSig = null;
        _isIndeterminateSig = null;
        _trackColorSig = null;
        _arcColorSig = null;
        _strokeThicknessSig = null;
        _sizeSig = null;
        _widthSig = null;
        _heightSig = null;
        _isVisibleSig = null;
        _animationsSig = null;
    }
}
