using System.Collections;
using System.Globalization;
using System.Reflection;
using VelaShell.Controls.Themes;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.Themes;
using VelaShell.ViewModels;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 链路追踪的点阵地球仪：基于 WowUI <see cref="ElementTag.Path" /> + <see cref="VectorPath" />
/// 与 <see cref="VelaThemeTokens" />（<c>TraceLand</c> / <c>TraceBorder</c> / <c>TraceLine</c> / <c>TraceLineDim</c> / <c>TraceLabelBg</c>）
/// 绘制 3D 投影球体、陆地点阵、抬升弧线、脉冲圈与跃点标注，支持指针惯性拖拽与滚轮旋转。
/// </summary>
public sealed class TraceWorldMap : WowComponent
{
    /// <summary>默认画布宽度（像素）。</summary>
    public const double DefaultWidth = 480d;

    /// <summary>默认画布高度（像素）。</summary>
    public const double DefaultHeight = 320d;

    private static readonly Lazy<IReadOnlyList<double[]>> CountryRings = new(LoadRings);
    private static readonly Lazy<SurfaceDot[]> Surface = new(() => BuildSurface(CountryRings.Value));

    private readonly List<Point2D>[] _dotBuckets = [.. Enumerable.Range(0, 16).Select(_ => new List<Point2D>())];
    private readonly Dictionary<(int From, int To), RouteArc> _arcs = [];
    private readonly List<(NodeId PillNode, NodeId TextNode)> _labelPool = [];
    private readonly TimeProvider _clock;

    private IEnumerable? _hops;
    private Signal<IEnumerable?>? _hopsSig;

    private int _revision;
    private Signal<int>? _revisionSig;

    private bool _autoRotate = true;
    private Signal<bool>? _autoRotateSig;

    private double _width = DefaultWidth;
    private Signal<double>? _widthSig;

    private double _height = DefaultHeight;
    private Signal<double>? _heightSig;

    private long _lastFrameTicks;
    private double _yaw;
    private double _pitch = 0.28d;
    private double _yawVelocity;
    private double _pitchVelocity;
    private bool _dragging;
    private int _dragPointerId;
    private float _lastPointerX;
    private float _lastPointerY;
    private long _lastMoveTicks;

    private NodeArena? _mountedArena;
    private NodeId _pathNode = NodeId.None;
    private NodeId _labelsHostNode = NodeId.None;
    private NodeId _emptyHintNode = NodeId.None;
    private IDisposable? _animationTimer;

    /// <summary>创建带有连续动画刷新的点阵地球仪。</summary>
    public TraceWorldMap() : this(TimeProvider.System) { }

    internal TraceWorldMap(TimeProvider clock) => _clock = clock;

    /// <summary>当前链路中的跃点集合（元素为 <see cref="TraceHopViewModel" />）。</summary>
    public IEnumerable? Hops
    {
        get => _hopsSig is not null ? _hopsSig.Value : _hops;
        set
        {
            if (_hopsSig is not null) _hopsSig.Value = value;
            _hops = value;
        }
    }

    /// <summary>是否自动旋转地球仪。</summary>
    public bool AutoRotate
    {
        get => _autoRotateSig is not null ? _autoRotateSig.Value : _autoRotate;
        set
        {
            if (_autoRotateSig is not null) _autoRotateSig.Value = value;
            _autoRotate = value;
        }
    }

    /// <summary>每轮追踪结果的版本号。</summary>
    public int Revision
    {
        get => _revisionSig is not null ? _revisionSig.Value : _revision;
        set
        {
            if (_revisionSig is not null) _revisionSig.Value = value;
            _revision = value;
        }
    }

    /// <summary>画布逻辑宽度（未撑满父容器时的回退宽度）。</summary>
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

    /// <summary>画布逻辑高度（未撑满父容器时的回退高度）。</summary>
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

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "TraceWorldMap");
        NodeId pathNode = ctx.CreateElement(ElementTag.Path, "TraceWorldMap.Canvas");
        NodeId labelsHost = ctx.CreateElement(ElementTag.Div, "TraceWorldMap.Labels");
        NodeId emptyHint = ctx.CreateText(root, string.Empty, "TraceWorldMap.EmptyHint");

        ctx.AttachChild(root, pathNode);
        ctx.AttachChild(root, labelsHost);

        _pathNode = pathNode;
        _labelsHostNode = labelsHost;
        _emptyHintNode = emptyHint;

        arena.SetBoundaries(pathNode, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(labelsHost, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(emptyHint, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.SetOverflow(OverflowMode.Hidden);

        ConfigureAbsoluteFill(arena, pathNode);
        ConfigureAbsoluteFill(arena, labelsHost);

        ref ExtendedLayoutStyle hintExt = ref LayoutStyleTable.Edit(arena, emptyHint);
        hintExt.Position = PositionType.Absolute;
        hintExt.InsetLeft = LayoutLength.Px(12f);
        hintExt.InsetBottom = LayoutLength.Px(8f);

        Action<RoutedEvent> onDown = HandlePointerDown;
        Action<RoutedEvent> onMove = HandlePointerMove;
        Action<RoutedEvent> onUp = HandlePointerUp;
        Action<RoutedEvent> onCancel = HandlePointerCancel;
        Action<RoutedEvent> onLostCapture = _ => _dragging = false;
        Action<RoutedEvent> onScroll = HandleScroll;

        arena.AddEventListener(root, EventKind.PointerDown, onDown);
        arena.AddEventListener(root, EventKind.PointerMove, onMove);
        arena.AddEventListener(root, EventKind.PointerUp, onUp);
        arena.AddEventListener(root, EventKind.PointerCancel, onCancel);
        arena.AddEventListener(root, EventKind.LostPointerCapture, onLostCapture);
        arena.AddEventListener(root, EventKind.Scroll, onScroll);

        disposables.Add(new ActionDisposable(() =>
        {
            _animationTimer?.Dispose();
            _animationTimer = null;
            _dragging = false;
            if (arena.IsAlive(root))
            {
                arena.RemoveEventListener(root, EventKind.PointerDown, onDown);
                arena.RemoveEventListener(root, EventKind.PointerMove, onMove);
                arena.RemoveEventListener(root, EventKind.PointerUp, onUp);
                arena.RemoveEventListener(root, EventKind.PointerCancel, onCancel);
                arena.RemoveEventListener(root, EventKind.LostPointerCapture, onLostCapture);
                arena.RemoveEventListener(root, EventKind.Scroll, onScroll);
            }
            if (arena.IsAlive(pathNode))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, pathNode);
            }
            _labelPool.Clear();
            _pathNode = NodeId.None;
            _labelsHostNode = NodeId.None;
            _emptyHintNode = NodeId.None;
            _mountedArena = null;
            ClearSignals();
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }
            _ = Hops;
            _ = Revision;
            _ = AutoRotate;
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                FlexGrow = 1f,
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f),
                Background = tokens.BgPage,
            });
            RenderFrame();
        }, scheduler));

        _lastFrameTicks = _clock.GetTimestamp();
        _animationTimer = VelaUiDispatcher.StartPeriodic(TimeSpan.FromMilliseconds(33), AnimationTick, _clock);

        return root;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                _animationTimer?.Dispose();
                _animationTimer = null;
            }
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

    private void AnimationTick()
    {
        long now = _clock.GetTimestamp();
        double delta = Math.Min(0.12d, _clock.GetElapsedTime(_lastFrameTicks, now).TotalSeconds);
        _lastFrameTicks = now;
        if (!AutoRotate)
        {
            _yawVelocity = 0d;
            _pitchVelocity = 0d;
        }
        else if (!_dragging)
        {
            Rotate(delta * (0.12d + _yawVelocity), delta * _pitchVelocity);
            double damping = Math.Exp(-delta * 5d);
            _yawVelocity *= damping;
            _pitchVelocity *= damping;
        }
        RenderFrame();
    }

    private void Rotate(double yaw, double pitch)
    {
        _yaw = Math.IEEERemainder(_yaw + yaw, Math.Tau);
        _pitch = Math.Clamp(_pitch + pitch, -Math.PI / 2d, Math.PI / 2d);
    }

    private void HandlePointerDown(RoutedEvent evt)
    {
        if (_dragging || evt.PointerButton != 0)
        {
            return;
        }
        _dragging = true;
        _dragPointerId = evt.PointerId;
        _lastPointerX = evt.PointerX;
        _lastPointerY = evt.PointerY;
        _lastMoveTicks = _clock.GetTimestamp();
        _yawVelocity = 0d;
        _pitchVelocity = 0d;
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.SetPointerCapture(RootNode, evt.PointerId);
        }
        evt.StopPropagation();
    }

    private void HandlePointerMove(RoutedEvent evt)
    {
        if (!_dragging || evt.PointerId != _dragPointerId)
        {
            return;
        }
        float dx = evt.PointerX - _lastPointerX;
        float dy = evt.PointerY - _lastPointerY;
        ResolveSize(out float w, out float h);
        double radius = GlobeRadius(w, h);
        long now = _clock.GetTimestamp();
        double seconds = Math.Max(0.016d, _clock.GetElapsedTime(_lastMoveTicks, now).TotalSeconds);
        Rotate(-dx / radius, dy / radius);
        _yawVelocity = Math.Clamp(-dx / radius / seconds, -4d, 4d);
        _pitchVelocity = Math.Clamp(dy / radius / seconds, -4d, 4d);
        _lastPointerX = evt.PointerX;
        _lastPointerY = evt.PointerY;
        _lastMoveTicks = now;
        RenderFrame();
        evt.StopPropagation();
    }

    private void HandlePointerUp(RoutedEvent evt)
    {
        if (!_dragging || evt.PointerId != _dragPointerId)
        {
            return;
        }
        if (_clock.GetElapsedTime(_lastMoveTicks).TotalSeconds > 0.12d)
        {
            _yawVelocity = 0d;
            _pitchVelocity = 0d;
        }
        _dragging = false;
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.ReleasePointerCapture(RootNode, evt.PointerId);
        }
        evt.StopPropagation();
    }

    private void HandlePointerCancel(RoutedEvent evt)
    {
        if (!_dragging)
        {
            return;
        }
        _dragging = false;
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.ReleasePointerCapture(RootNode, evt.PointerId);
        }
    }

    private void HandleScroll(RoutedEvent evt)
    {
        double sx = MathF.Abs(evt.DeltaX) > 4f ? MathF.Sign(evt.DeltaX) : evt.DeltaX;
        double sy = MathF.Abs(evt.DeltaY) > 4f ? MathF.Sign(evt.DeltaY) : evt.DeltaY;
        Rotate(-0.14d * sx, -0.14d * sy);
        _yawVelocity = 0d;
        _pitchVelocity = 0d;
        RenderFrame();
        evt.PreventDefault();
        evt.StopPropagation();
    }

    private void RenderFrame()
    {
        if (_mountedArena is not { } arena
            || _pathNode.IsNone
            || !arena.IsAlive(_pathNode))
        {
            return;
        }

        ResolveSize(out float width, out float height);
        if (width <= 1f || height <= 1f)
        {
            return;
        }

        VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
        var layers = new List<VectorPathLayer>(32);

        float cx = width * 0.5f;
        float cy = height * 0.5f;
        float radius = (float)GlobeRadius(width, height);
        var camera = new Projection(_yaw, _pitch, new Point2D(cx, cy), radius);

        // 1) 球体底影与边界圆环
        VectorPath globeCircle = VectorPath.CreateCircleArc(cx, cy, radius, 0f, 360f);
        layers.Add(new VectorPathLayer(
            Path: globeCircle,
            ViewBoxWidth: width,
            ViewBoxHeight: height,
            FillRgba: tokens.TraceLand.WithAlpha(0.18f).Packed,
            UseCurrentColorForFill: false,
            StrokeRgba: tokens.TraceBorder.WithAlpha(0.48f).Packed,
            UseCurrentColorForStroke: false,
            StrokeWidth: 1f));

        // 2) 海洋 + 陆地点阵（按深度分 8 级批处理）
        AppendSurfaceLayers(layers, camera, width, height, radius, tokens.TextSecondary, tokens.TextMuted);

        List<TraceHopViewModel> located = LocatedHops();
        if (located.Count == 0)
        {
            _arcs.Clear();
            VectorPathTable.For(arena).Set(arena, _pathNode, new NodeVectorPathSpec(layers.ToArray()));
            UpdateEmptyHint(arena, tokens, Strings.Get("Trace_MapNoData"));
            HideAllLabels(arena);
            return;
        }

        UpdateEmptyHint(arena, tokens, string.Empty);

        List<ProjectedHop> projected = new(located.Count);
        for (int i = 0; i < located.Count; i++)
        {
            TraceHopViewModel hop = located[i];
            SphereVector location = ToVector(new GeoPoint(hop.Latitude, hop.Longitude));
            projected.Add(new ProjectedHop(camera.Project(location), hop, location));
        }

        // 3) 跃点弧线 + 飞行光点 + 脉冲圈
        AppendRouteLayers(layers, projected, camera, width, height, tokens.TraceLine, tokens.TraceLineDim);

        // 4) 跃点圆点标记
        AppendHopLayers(layers, projected, width, height, tokens.TraceLine, tokens.BgPage, tokens.Error);

        VectorPathTable.For(arena).Set(arena, _pathNode, new NodeVectorPathSpec(layers.ToArray()));

        // 5) 跃点标注文本（带碰撞避让）
        UpdateHopLabels(arena, width, height, projected, tokens);
    }

    private void AppendSurfaceLayers(
        List<VectorPathLayer> layers,
        Projection camera,
        float width,
        float height,
        float radius,
        ColorRgba land,
        ColorRgba sea)
    {
        for (int i = 0; i < _dotBuckets.Length; i++)
        {
            _dotBuckets[i].Clear();
        }
        SurfaceDot[] dots = Surface.Value;
        for (int i = 0; i < dots.Length; i++)
        {
            SurfaceDot dot = dots[i];
            SpherePoint pt = camera.Project(dot.Location);
            if (pt.Depth > 0d)
            {
                int level = Math.Min(7, (int)(pt.Depth * 8d));
                _dotBuckets[(level * 2) + (dot.IsLand ? 1 : 0)].Add(pt.Position);
            }
        }

        float scale = radius / 195f;
        for (int level = 0; level < 8; level++)
        {
            List<Point2D> seaDots = _dotBuckets[level * 2];
            if (seaDots.Count > 0)
            {
                float half = 0.62f * scale;
                var builder = new VectorPathBuilder(seaDots.Count * 5);
                for (int i = 0; i < seaDots.Count; i++)
                {
                    float x = (float)seaDots[i].X;
                    float y = (float)seaDots[i].Y;
                    builder.MoveTo(x - half, y - half)
                           .LineTo(x + half, y - half)
                           .LineTo(x + half, y + half)
                           .LineTo(x - half, y + half)
                           .Close();
                }
                layers.Add(new VectorPathLayer(
                    Path: builder.Build(),
                    ViewBoxWidth: width,
                    ViewBoxHeight: height,
                    FillRgba: sea.WithAlpha((float)(0.025d + (level * 0.026d))).Packed,
                    UseCurrentColorForFill: false));
            }

            List<Point2D> landDots = _dotBuckets[(level * 2) + 1];
            if (landDots.Count > 0)
            {
                float size = (float)((0.76d + (level * 0.045d)) * scale);
                var builder = new VectorPathBuilder(landDots.Count * 5);
                for (int i = 0; i < landDots.Count; i++)
                {
                    float x = (float)landDots[i].X;
                    float y = (float)landDots[i].Y;
                    AddDiamondOrSquare(builder, x, y, size);
                }
                layers.Add(new VectorPathLayer(
                    Path: builder.Build(),
                    ViewBoxWidth: width,
                    ViewBoxHeight: height,
                    FillRgba: land.WithAlpha((float)(0.06d + (level * 0.075d))).Packed,
                    UseCurrentColorForFill: false));
            }
        }
    }

    private void AppendRouteLayers(
        List<VectorPathLayer> layers,
        List<ProjectedHop> hops,
        Projection camera,
        float width,
        float height,
        ColorRgba lineColor,
        ColorRgba dimColor)
    {
        var active = new HashSet<(int, int)>();
        var frontArc = new VectorPathBuilder(64);
        var midArc = new VectorPathBuilder(32);
        var backArc = new VectorPathBuilder(32);
        var headHalo = new VectorPathBuilder(16);
        var headCore = new VectorPathBuilder(16);
        long now = _clock.GetTimestamp();

        for (int i = 1; i < hops.Count; i++)
        {
            ProjectedHop from = hops[i - 1];
            ProjectedHop to = hops[i];
            if (SphereVector.Dot(from.Location, to.Location) >= 1d - 1e-12d)
            {
                continue;
            }
            (int, int) key = (from.Hop.Ttl, to.Hop.Ttl);
            active.Add(key);
            if (!_arcs.TryGetValue(key, out RouteArc? arc) || arc.From != from.Location || arc.To != to.Location)
            {
                _arcs[key] = arc = new RouteArc(from.Location, to.Location, now);
            }

            double time = _clock.GetElapsedTime(arc.StartTicks, now).TotalSeconds % (arc.FlightSeconds + 1.5d);
            double head = Math.Clamp(time / arc.FlightSeconds, 0d, 1d);
            head *= head * (3d - (2d * head));
            double tail = Math.Clamp((time - arc.FlightSeconds - 0.28d) / 0.55d, 0d, 1d);

            SpherePoint lifted = from.Sphere;
            int segments = arc.Lifted.Length - 1;
            double headIndex = head * segments;
            double tailIndex = tail * segments;
            for (int j = 1; j <= segments; j++)
            {
                SpherePoint nextLifted = camera.Project(arc.Lifted[j]);
                double start = Math.Max(0d, tailIndex - j + 1d);
                double end = Math.Min(1d, headIndex - j + 1d);
                if (start < end)
                {
                    float sx = (float)(lifted.Position.X + ((nextLifted.Position.X - lifted.Position.X) * start));
                    float sy = (float)(lifted.Position.Y + ((nextLifted.Position.Y - lifted.Position.Y) * start));
                    float ex = (float)(lifted.Position.X + ((nextLifted.Position.X - lifted.Position.X) * end));
                    float ey = (float)(lifted.Position.Y + ((nextLifted.Position.Y - lifted.Position.Y) * end));

                    VectorPathBuilder bucket = nextLifted.Depth >= 0d
                        ? frontArc
                        : nextLifted.Depth >= -0.15d ? midArc : backArc;
                    bucket.MoveTo(sx, sy).LineTo(ex, ey);
                }
                lifted = nextLifted;
            }

            if (time < arc.FlightSeconds)
            {
                int j = Math.Min((int)headIndex, segments - 1);
                SphereVector a = arc.Lifted[j];
                SphereVector b = arc.Lifted[j + 1];
                SpherePoint point = camera.Project(a + ((b - a) * (headIndex - j)));
                AddOctagon(headHalo, (float)point.Position.X, (float)point.Position.Y, 4.5f);
                AddOctagon(headCore, (float)point.Position.X, (float)point.Position.Y, 2.3f);
            }

            AppendPulseRing(layers, from.Sphere, width, height, lineColor, time / 0.72d);
            AppendPulseRing(layers, to.Sphere, width, height, lineColor, (time - arc.FlightSeconds) / 0.95d);
        }

        foreach ((int From, int To) key in _arcs.Keys.Where(k => !active.Contains(k)).ToArray())
        {
            _arcs.Remove(key);
        }

        AddStrokedIfNotEmpty(layers, backArc.Build(), width, height, dimColor.WithAlpha(0.28f), 1.4f);
        AddStrokedIfNotEmpty(layers, midArc.Build(), width, height, dimColor.WithAlpha(0.6f), 1.55f);
        AddStrokedIfNotEmpty(layers, frontArc.Build(), width, height, lineColor.WithAlpha(0.92f), 1.65f);
        AddFilledIfNotEmpty(layers, headHalo.Build(), width, height, lineColor.WithAlpha(0.18f));
        AddFilledIfNotEmpty(layers, headCore.Build(), width, height, lineColor.WithAlpha(0.95f));
    }

    private static void AppendPulseRing(
        List<VectorPathLayer> layers,
        SpherePoint point,
        float width,
        float height,
        ColorRgba color,
        double phase)
    {
        if (point.Depth <= 0d || phase is < 0d or >= 1d)
        {
            return;
        }
        float r = (float)(3d + (8d * (1d - Math.Pow(1d - phase, 3d))));
        float alpha = (float)((1d - phase) * (0.3d + (0.55d * point.Depth)));
        VectorPath ring = VectorPath.CreateCircleArc((float)point.Position.X, (float)point.Position.Y, r, 0f, 360f);
        layers.Add(new VectorPathLayer(
            Path: ring,
            ViewBoxWidth: width,
            ViewBoxHeight: height,
            FillRgba: 0u,
            UseCurrentColorForFill: false,
            StrokeRgba: color.WithAlpha(alpha).Packed,
            UseCurrentColorForStroke: false,
            StrokeWidth: 1.5f));
    }

    private static void AppendHopLayers(
        List<VectorPathLayer> layers,
        IReadOnlyList<ProjectedHop> hops,
        float width,
        float height,
        ColorRgba routeColor,
        ColorRgba background,
        ColorRgba errorColor)
    {
        for (int i = 0; i < hops.Count; i++)
        {
            ProjectedHop hop = hops[i];
            if (hop.Sphere.Depth <= 0d)
            {
                continue;
            }
            ColorRgba color = hop.Hop.IsSuspect ? errorColor : routeColor;
            float alpha = (float)(0.38d + (0.62d * hop.Sphere.Depth));
            bool endpoint = i == 0 || hop.Hop.IsTarget;
            float x = (float)hop.Sphere.Position.X;
            float y = (float)hop.Sphere.Position.Y;

            if (endpoint)
            {
                VectorPath halo = VectorPath.CreateCircleArc(x, y, 4.8f, 0f, 360f);
                layers.Add(new VectorPathLayer(
                    Path: halo,
                    ViewBoxWidth: width,
                    ViewBoxHeight: height,
                    FillRgba: background.WithAlpha(alpha).Packed,
                    UseCurrentColorForFill: false,
                    StrokeRgba: color.WithAlpha(alpha).Packed,
                    UseCurrentColorForStroke: false,
                    StrokeWidth: 1f));
            }

            VectorPath core = VectorPath.CreateCircleArc(x, y, 2.6f, 0f, 360f);
            layers.Add(new VectorPathLayer(
                Path: core,
                ViewBoxWidth: width,
                ViewBoxHeight: height,
                FillRgba: color.WithAlpha(alpha).Packed,
                UseCurrentColorForFill: false));
        }
    }

    private void UpdateHopLabels(
        NodeArena arena,
        float width,
        float height,
        IReadOnlyList<ProjectedHop> hops,
        VelaThemeTokens tokens)
    {
        if (_labelsHostNode.IsNone || !arena.IsAlive(_labelsHostNode))
        {
            return;
        }

        List<LayoutRect> taken = [];
        int used = 0;
        VelaThemeState? themeState = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
        string? fontFamily = themeState?.UiFontFamily.Value;

        for (int index = 0; index < hops.Count; index++)
        {
            ProjectedHop projected = hops[index];
            if (projected.Sphere.Depth < 0.04d)
            {
                continue;
            }

            int last = index;
            while (last + 1 < hops.Count
                && hops[last + 1].Sphere.Depth >= 0.04d
                && Distance(hops[last + 1].Sphere.Position, projected.Sphere.Position) < 10d)
            {
                last++;
            }

            string place = projected.Hop.LocationText.Length > 0 ? projected.Hop.LocationText : projected.Hop.Host;
            string number = last > index
                ? string.Create(CultureInfo.CurrentCulture, $"{projected.Hop.Ttl}-{hops[last].Hop.Ttl}")
                : projected.Hop.Ttl.ToString(CultureInfo.CurrentCulture);
            string latency = hops[last].Hop.Average is { Length: > 0 } and not "-"
                ? $"  {hops[last].Hop.Average}ms"
                : string.Empty;
            string labelText = $"{number}  {place}{latency}";

            float estW = MathF.Min(220f, (labelText.Length * 6.2f) + 10f);
            float estH = 16f;
            float gap = (projected.Hop.IsTarget || index == 0 ? 4.8f : 3.2f) + 5f;
            float ax = (float)projected.Sphere.Position.X;
            float ay = (float)projected.Sphere.Position.Y;

            LayoutRect[] candidates =
            [
                new(ax + gap, ay - (estH * 0.5f), estW, estH),
                new(ax - gap - estW, ay - (estH * 0.5f), estW, estH),
                new(ax - (estW * 0.5f), ay - gap - estH, estW, estH),
                new(ax - (estW * 0.5f), ay + gap, estW, estH)
            ];

            for (int c = 0; c < candidates.Length; c++)
            {
                LayoutRect box = candidates[c];
                if (box.X < 2f || box.Right > width - 2f || box.Y < 2f || box.Bottom > height - 2f)
                {
                    continue;
                }
                bool overlaps = false;
                for (int t = 0; t < taken.Count; t++)
                {
                    if (Intersects(taken[t], box))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps)
                {
                    continue;
                }

                PlaceLabel(arena, used++, box, labelText, tokens, fontFamily);
                taken.Add(new LayoutRect(box.X - 2f, box.Y - 2f, box.Width + 4f, box.Height + 4f));
                break;
            }

            index = last;
        }

        for (int i = used; i < _labelPool.Count; i++)
        {
            NodeId pill = _labelPool[i].PillNode;
            if (arena.IsAlive(pill))
            {
                StyleResolver.SetInlineStyle(arena, pill, new StyleDeclaration { Opacity = 0f });
            }
        }
    }

    private void PlaceLabel(
        NodeArena arena,
        int slotIndex,
        LayoutRect box,
        string text,
        VelaThemeTokens tokens,
        string? fontFamily)
    {
        while (_labelPool.Count <= slotIndex)
        {
            NodeId pill = arena.CreateNode(ElementTag.Div, "TraceWorldMap.LabelPill");
            NodeId textNode = arena.CreateNode(ElementTag.Text, "TraceWorldMap.LabelText");
            arena.SetBoundaries(pill, NodeBoundaryFlags.IgnoreHitTest);
            arena.SetBoundaries(textNode, NodeBoundaryFlags.IgnoreHitTest);
            ref ExtendedLayoutStyle pExt = ref LayoutStyleTable.Edit(arena, pill);
            pExt.Position = PositionType.Absolute;
            arena.AppendChild(pill, textNode);
            arena.AppendChild(_labelsHostNode, pill);
            _labelPool.Add((pill, textNode));
        }

        (NodeId pillNode, NodeId txtNode) = _labelPool[slotIndex];
        if (!arena.IsAlive(pillNode) || !arena.IsAlive(txtNode))
        {
            return;
        }

        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, pillNode);
        ext.InsetLeft = LayoutLength.Px(MathF.Round(box.X));
        ext.InsetTop = LayoutLength.Px(MathF.Round(box.Y));

        StyleResolver.SetInlineStyle(arena, pillNode, new StyleDeclaration
        {
            Background = tokens.TraceLabelBg,
            BorderRadius = 3f,
            Padding = EdgeInsets.Symmetric(1f, 4f),
            Opacity = 1f,
        });

        arena.SetText(txtNode, text);
        var txtDecl = new StyleDeclaration
        {
            FontSize = 10f,
            Color = tokens.TextSecondary,
        };
        if (!string.IsNullOrWhiteSpace(fontFamily))
        {
            txtDecl.FontFamily = fontFamily;
        }
        StyleResolver.SetInlineStyle(arena, txtNode, txtDecl);
    }

    private void HideAllLabels(NodeArena arena)
    {
        for (int i = 0; i < _labelPool.Count; i++)
        {
            NodeId pill = _labelPool[i].PillNode;
            if (arena.IsAlive(pill))
            {
                StyleResolver.SetInlineStyle(arena, pill, new StyleDeclaration { Opacity = 0f });
            }
        }
    }

    private void UpdateEmptyHint(NodeArena arena, VelaThemeTokens tokens, string text)
    {
        if (_emptyHintNode.IsNone || !arena.IsAlive(_emptyHintNode))
        {
            return;
        }
        arena.SetText(_emptyHintNode, text);
        StyleResolver.SetInlineStyle(arena, _emptyHintNode, new StyleDeclaration
        {
            FontSize = 11f,
            Color = tokens.TextMuted,
            Opacity = string.IsNullOrEmpty(text) ? 0f : 1f,
        });
    }

    private void ResolveSize(out float width, out float height)
    {
        if (_mountedArena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            LayoutRect box = arena.GetBoxModel(RootNode).BorderBox;
            if (box.Width > 1f && box.Height > 1f)
            {
                width = box.Width;
                height = box.Height;
                return;
            }
        }
        width = (float)Width;
        height = (float)Height;
    }

    private List<TraceHopViewModel> LocatedHops()
    {
        List<TraceHopViewModel> result = [];
        if (Hops is null)
        {
            return result;
        }
        foreach (object? item in Hops)
        {
            if (item is TraceHopViewModel { HasLocation: true } hop)
            {
                result.Add(hop);
            }
        }
        return result;
    }

    private static void ConfigureAbsoluteFill(NodeArena arena, NodeId node)
    {
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, node);
        ext.Position = PositionType.Absolute;
        ext.SetInset(LayoutLength.Px(0f));
    }

    private static double GlobeRadius(double width, double height) =>
        Math.Max(1d, Math.Min(width, height) * 0.445d);

    private static void AddDiamondOrSquare(VectorPathBuilder builder, float x, float y, float r)
    {
        builder.MoveTo(x, y - r)
               .LineTo(x + r, y)
               .LineTo(x, y + r)
               .LineTo(x - r, y)
               .Close();
    }

    private static void AddOctagon(VectorPathBuilder builder, float cx, float cy, float r)
    {
        float d = r * 0.7071f;
        builder.MoveTo(cx + r, cy)
               .LineTo(cx + d, cy + d)
               .LineTo(cx, cy + r)
               .LineTo(cx - d, cy + d)
               .LineTo(cx - r, cy)
               .LineTo(cx - d, cy - d)
               .LineTo(cx, cy - r)
               .LineTo(cx + d, cy - d)
               .Close();
    }

    private static void AddStrokedIfNotEmpty(
        List<VectorPathLayer> layers,
        VectorPath path,
        float width,
        float height,
        ColorRgba stroke,
        float strokeWidth)
    {
        if (path.VerbCount == 0) return;
        layers.Add(new VectorPathLayer(
            Path: path,
            ViewBoxWidth: width,
            ViewBoxHeight: height,
            FillRgba: 0u,
            UseCurrentColorForFill: false,
            StrokeRgba: stroke.Packed,
            UseCurrentColorForStroke: false,
            StrokeWidth: strokeWidth,
            StrokeCap: VectorStrokeCap.Round,
            StrokeJoin: VectorStrokeJoin.Round));
    }

    private static void AddFilledIfNotEmpty(
        List<VectorPathLayer> layers,
        VectorPath path,
        float width,
        float height,
        ColorRgba fill)
    {
        if (path.VerbCount == 0) return;
        layers.Add(new VectorPathLayer(
            Path: path,
            ViewBoxWidth: width,
            ViewBoxHeight: height,
            FillRgba: fill.Packed,
            UseCurrentColorForFill: false));
    }

    private static bool Intersects(LayoutRect a, LayoutRect b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;

    private static double Distance(Point2D first, Point2D second)
    {
        double x = first.X - second.X;
        double y = first.Y - second.Y;
        return Math.Sqrt((x * x) + (y * y));
    }

    private static SurfaceDot[] BuildSurface(IReadOnlyList<double[]> rings)
    {
        List<SurfaceDot> points = [];
        const double step = 2d;
        for (double latitude = -90d + (step / 2d); latitude < 90d; latitude += step)
        {
            List<double> intersections = [];
            foreach (double[] ring in rings)
            {
                int count = ring.Length / 2;
                for (int index = 0; index < count; index++)
                {
                    int next = (index + 1) % count;
                    double lon1 = ring[index * 2];
                    double lat1 = ring[(index * 2) + 1];
                    double lon2 = ring[next * 2];
                    double lat2 = ring[(next * 2) + 1];
                    if (Math.Abs(lat2 - lat1) < 0.000001d || latitude < Math.Min(lat1, lat2) || latitude >= Math.Max(lat1, lat2))
                    {
                        continue;
                    }
                    double delta = NormalizeLongitude(lon2 - lon1);
                    double crossing = lon1 + (delta * ((latitude - lat1) / (lat2 - lat1)));
                    intersections.Add(crossing);
                }
            }

            intersections.Sort();
            int columns = Math.Max(1, (int)Math.Round(360d / step * Math.Cos(latitude * Math.PI / 180d)));
            int crossingIndex = 0;
            for (int column = 0; column < columns; column++)
            {
                double longitude = -180d + ((column + 0.5d) * 360d / columns);
                while (crossingIndex < intersections.Count && intersections[crossingIndex] <= longitude)
                {
                    crossingIndex++;
                }
                points.Add(new SurfaceDot(ToVector(new GeoPoint(latitude, longitude)), (crossingIndex & 1) != 0));
            }
        }
        return [.. points];
    }

    private static double NormalizeLongitude(double longitude)
    {
        double value = (longitude + 180d) % 360d;
        return (value < 0d ? value + 360d : value) - 180d;
    }

    private static List<double[]> LoadRings()
    {
        try
        {
            using Stream? stream = OpenWorldCountriesStream();
            if (stream is null)
            {
                return [];
            }
            using var reader = new StreamReader(stream);
            List<double[]> rings = [];
            while (reader.ReadLine() is { } line)
            {
                string[] pairs = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pairs.Length < 4)
                {
                    continue;
                }
                double[] flat = new double[pairs.Length * 2];
                int count = 0;
                foreach (string pair in pairs)
                {
                    int comma = pair.IndexOf(',', StringComparison.Ordinal);
                    if (comma <= 0
                        || !double.TryParse(pair[..comma], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
                        || !double.TryParse(pair[(comma + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat))
                    {
                        continue;
                    }
                    flat[count++] = lon;
                    flat[count++] = lat;
                }
                if (count >= 8)
                {
                    Array.Resize(ref flat, count);
                    rings.Add(flat);
                }
            }
            return rings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Stream? OpenWorldCountriesStream()
    {
        Assembly asm = typeof(TraceWorldMap).Assembly;
        foreach (string name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith("world-countries.txt", StringComparison.OrdinalIgnoreCase))
            {
                return asm.GetManifestResourceStream(name);
            }
        }
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Assets", "world-countries.txt"),
            Path.Combine(AppContext.BaseDirectory, "world-countries.txt"),
        ];
        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                return File.OpenRead(path);
            }
        }
        return null;
    }

    private static SphereVector ToVector(GeoPoint point)
    {
        double latitude = point.Latitude * Math.PI / 180d;
        double longitude = point.Longitude * Math.PI / 180d;
        double cosLatitude = Math.Cos(latitude);
        return new SphereVector(-cosLatitude * Math.Cos(longitude), Math.Sin(latitude), cosLatitude * Math.Sin(longitude));
    }

    private static SphereVector Slerp(SphereVector start, SphereVector end, double amount)
    {
        double dot = Math.Clamp(SphereVector.Dot(start, end), -1d, 1d);
        if (dot > 0.9995d)
        {
            return SphereVector.Normalize(start + ((end - start) * amount));
        }
        double angle = Math.Acos(dot);
        double sine = Math.Sin(angle);
        if (Math.Abs(sine) < 0.0001d)
        {
            return SphereVector.Normalize(start + ((end - start) * amount));
        }
        double first = Math.Sin((1d - amount) * angle) / sine;
        double second = Math.Sin(amount * angle) / sine;
        return SphereVector.Normalize((start * first) + (end * second));
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _hopsSig = new Signal<IEnumerable?>(_hops, scheduler);
        _revisionSig = new Signal<int>(_revision, scheduler);
        _autoRotateSig = new Signal<bool>(_autoRotate, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
        _heightSig = new Signal<double>(_height, scheduler);
    }

    private void ClearSignals()
    {
        _hopsSig = null;
        _revisionSig = null;
        _autoRotateSig = null;
        _widthSig = null;
        _heightSig = null;
    }

    private sealed class RouteArc
    {
        public RouteArc(SphereVector from, SphereVector to, long now)
        {
            From = from;
            To = to;
            StartTicks = now;
            double angle = Math.Acos(Math.Clamp(SphereVector.Dot(from, to), -1d, 1d));
            FlightSeconds = 1d + (angle * 0.34d);
            double height = Math.Min(0.04d + (angle * 0.08d), angle * 0.24d);
            for (int i = 0; i < Lifted.Length; i++)
            {
                double t = i / (double)(Lifted.Length - 1);
                Lifted[i] = Slerp(from, to, t) * (1d + (height * Math.Sin(Math.PI * t)));
            }
        }

        public SphereVector From { get; }
        public SphereVector To { get; }
        public long StartTicks { get; }
        public double FlightSeconds { get; }
        public SphereVector[] Lifted { get; } = new SphereVector[57];
    }

    private readonly struct Projection(double yaw, double pitch, Point2D center, double radius)
    {
        private readonly (double Sin, double Cos) _yaw = Math.SinCos(yaw);
        private readonly (double Sin, double Cos) _pitch = Math.SinCos(pitch);

        public SpherePoint Project(SphereVector v)
        {
            double x = (v.X * _yaw.Cos) - (v.Z * _yaw.Sin);
            double z = (v.X * _yaw.Sin) + (v.Z * _yaw.Cos);
            double y = (v.Y * _pitch.Cos) - (z * _pitch.Sin);
            return new SpherePoint(
                new Point2D(center.X + (radius * x), center.Y - (radius * y)),
                (z * _pitch.Cos) + (v.Y * _pitch.Sin));
        }
    }

    private readonly record struct Point2D(double X, double Y);
    private readonly record struct SurfaceDot(SphereVector Location, bool IsLand);
    private readonly record struct GeoPoint(double Latitude, double Longitude);
    private readonly record struct ProjectedHop(SpherePoint Sphere, TraceHopViewModel Hop, SphereVector Location);
    private readonly record struct SpherePoint(Point2D Position, double Depth);

    private readonly record struct SphereVector(double X, double Y, double Z)
    {
        public static double Dot(SphereVector left, SphereVector right) =>
            (left.X * right.X) + (left.Y * right.Y) + (left.Z * right.Z);

        public static SphereVector Normalize(SphereVector value)
        {
            double length = Math.Sqrt(Dot(value, value));
            return length < 0.000001d ? new SphereVector(0d, 0d, 1d) : value * (1d / length);
        }

        public static SphereVector operator +(SphereVector left, SphereVector right) => new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);
        public static SphereVector operator -(SphereVector left, SphereVector right) => new(left.X - right.X, left.Y - right.Y, left.Z - right.Z);
        public static SphereVector operator *(SphereVector value, double scale) => new(value.X * scale, value.Y * scale, value.Z * scale);
    }
}
