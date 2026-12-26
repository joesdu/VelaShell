using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Dual point-symmetric perimeter comets gliding clockwise around all four rounded-rectangle edges of
/// the composer border while a response is active, matching the Avalonia <c>BorderGlowOverlay</c> reference
/// (3400 ms perimeter cycle, 272 px soft color-blended comets: <c>Rail → Core → Halo → Rail</c>, uniform
/// arc-length speed on all four sides). All motion is driven by WowUI's compositor
/// <see cref="AnimationController"/> with cached brushes and keyframes so steady-state frames allocate 0 bytes.
/// </summary>
public sealed class StreamingFlowLight : WowComponent
{
    internal const float CometLength = 272f;
    internal const float StrokeWidth = 1.5f;
    internal const float CornerRadius = 4f;
    internal const float PeriodMs = 3400f;
    internal const float DefaultWidth = 360f;
    internal const float DefaultHeight = 120f;

    private static readonly string[] AnimNames =
    [
        "vela-ai-glow-top-a",
        "vela-ai-glow-top-b",
        "vela-ai-glow-right-a",
        "vela-ai-glow-right-b",
        "vela-ai-glow-bottom-a",
        "vela-ai-glow-bottom-b",
        "vela-ai-glow-left-a",
        "vela-ai-glow-left-b",
    ];

    private bool _active;
    private Signal<bool>? _activeSignal;
    private Signal<int>? _layoutVersion;

    private RenderFramePipeline? _pipeline;
    private AnimationController? _runningController;
    private NodeId _railNode = NodeId.None;
    private readonly NodeId[] _edgeTracks = new NodeId[4];
    private readonly NodeId[] _cometNodes = new NodeId[8];

    private float _measuredW = DefaultWidth;
    private float _measuredH = DefaultHeight;
    private float _animatedW;
    private float _animatedH;
    private float _effectiveCometLen;

    private uint _paletteKey;
    private LinearGradientBrush? _topBrush;
    private LinearGradientBrush? _rightBrush;
    private LinearGradientBrush? _bottomBrush;
    private LinearGradientBrush? _leftBrush;

    /// <summary>Whether the perimeter glow should be visible and, when motion is allowed, animated.</summary>
    public bool Active
    {
        get => _activeSignal is not null ? _activeSignal.Value : _active;
        set
        {
            _activeSignal?.Value = value;
            _active = value;
        }
    }

    /// <summary>The overlay root node painted by the perimeter glow effect, exposed for headless assertions.</summary>
    internal NodeId LightNode { get; private set; } = NodeId.None;

    /// <summary>The 8 animated comet segment nodes (2 point-symmetric comets × 4 edges), exposed for assertions.</summary>
    internal ReadOnlySpan<NodeId> CometNodes => _cometNodes;

    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _activeSignal = new Signal<bool>(_active, scheduler);
        _layoutVersion = new Signal<int>(0, scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "AiStreamingFlowLight");
        LightNode = root;

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Absolute;
        rootExt.SetInset(LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f));
        rootExt.SetOverflow(OverflowMode.Hidden);
        rootExt.SetZIndex(2);

        // Static 1px full-perimeter rail covering the underlying focus/hover border while active.
        _railNode = ctx.CreateElement(ElementTag.Div, "AiStreamingFlowRail");
        ctx.AttachChild(root, _railNode);
        ref ExtendedLayoutStyle railExt = ref LayoutStyleTable.Edit(arena, _railNode);
        railExt.Position = PositionType.Absolute;
        railExt.SetInset(LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f));
        railExt.SetZIndex(0);

        // 4 edge clip tracks (Top, Right, Bottom, Left), each containing 2 point-symmetric comet bars.
        CreateEdgeTrack(ref ctx, arena, root, edgeIndex: 0, "Top",
            LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Auto, LayoutLength.Px(0f),
            width: LayoutLength.Auto, height: LayoutLength.Px(StrokeWidth));
        CreateEdgeTrack(ref ctx, arena, root, edgeIndex: 1, "Right",
            LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Auto,
            width: LayoutLength.Px(StrokeWidth), height: LayoutLength.Auto);
        CreateEdgeTrack(ref ctx, arena, root, edgeIndex: 2, "Bottom",
            LayoutLength.Auto, LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f),
            width: LayoutLength.Auto, height: LayoutLength.Px(StrokeWidth));
        CreateEdgeTrack(ref ctx, arena, root, edgeIndex: 3, "Left",
            LayoutLength.Px(0f), LayoutLength.Auto, LayoutLength.Px(0f), LayoutLength.Px(0f),
            width: LayoutLength.Px(StrokeWidth), height: LayoutLength.Auto);

        _pipeline = NodeImageBinding.TryGetPipeline(arena);

        disposables.Add(StyleResolver.RegisterResponsiveLayoutCallback(arena, () =>
        {
            if (!arena.IsAlive(root)) return;
            LayoutRect box = arena.GetBoxModel(root).BorderBox;
            if (box.Width > 16f && box.Height > 16f
                && (MathF.Abs(box.Width - _measuredW) > 2f || MathF.Abs(box.Height - _measuredH) > 2f))
            {
                _measuredW = box.Width;
                _measuredH = box.Height;
                _layoutVersion?.Value = _layoutVersion.Peek() + 1;
            }
        }));

        disposables.Add(new ActionDisposable(() =>
        {
            StopAnimations(arena);
            if (_pipeline is not null)
            {
                for (int i = 0; i < _cometNodes.Length; i++)
                {
                    if (!_cometNodes[i].IsNone && arena.IsAlive(_cometNodes[i]))
                    {
                        _pipeline.SetNodeBackgroundGradient(_cometNodes[i], null);
                    }
                }
            }
            _pipeline = null;
            _topBrush = null;
            _rightBrush = null;
            _bottomBrush = null;
            _leftBrush = null;
            _paletteKey = 0;
            _runningController = null;
            _activeSignal = null;
            _layoutVersion = null;
            _railNode = NodeId.None;
            Array.Clear(_edgeTracks);
            Array.Clear(_cometNodes);
            LightNode = NodeId.None;
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }

            bool active = Active;
            _ = _layoutVersion?.Value;

            ArcThemeContext? themeContext = ArcThemeContext.TryGetForNode(arena, root)
                ?? ArcThemeContext.TryGetCurrent(arena);
            bool motionAllowed = !StyleResolver.GetMediaEnvironment(arena).PrefersReducedMotion
                && themeContext?.MotionLevel is not ArcMotionLevel.Reduced
                and not ArcMotionLevel.Off;

            ResolvePalette(themeContext, out ColorRgba rail, out ColorRgba core, out ColorRgba halo);

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                Opacity = active ? 1f : 0f,
                BorderRadius = CornerRadius,
                PointerEvents = CssPointerEvents.None,
            });

            // Under reduced/off motion keep a crisp static accent border; when animated, draw the subtle rail
            // so the two bright color-blended comets stand out cleanly against it.
            ColorRgba railBorderColor = active && !motionAllowed ? core : rail;
            StyleResolver.SetInlineStyle(arena, _railNode, new StyleDeclaration
            {
                Border = EdgeInsets.All(1f),
                BorderColor = railBorderColor,
                BorderRadius = CornerRadius,
                PointerEvents = CssPointerEvents.None,
            });

            EnsureBrushes(arena, rail, core, halo);

            LayoutRect liveBox = arena.GetBoxModel(root).BorderBox;
            if (liveBox.Width > 16f && liveBox.Height > 16f)
            {
                _measuredW = liveBox.Width;
                _measuredH = liveBox.Height;
            }
            float w = _measuredW > 16f ? _measuredW : DefaultWidth;
            float h = _measuredH > 16f ? _measuredH : DefaultHeight;
            float perimeter = 2f * (w + h);
            float maxComet = MathF.Max(24f, perimeter - MathF.Max(w, h) - 8f);
            float cometLen = MathF.Min(CometLength, MathF.Min(perimeter * 0.45f, maxComet));

            bool showComets = active && motionAllowed;
            if (!showComets || MathF.Abs(cometLen - _effectiveCometLen) > 0.5f)
            {
                _effectiveCometLen = cometLen;
                SyncCometNodeGeometry(arena, cometLen, showComets);
            }
            else
            {
                SyncCometVisibility(arena, visible: true);
            }

            AnimationController? controller = StyleResolver.GetAnimationController(arena);
            if (showComets && controller is { } activeController)
            {
                bool needsRestart = _runningController is null
                    || !ReferenceEquals(_runningController, activeController)
                    || MathF.Abs(w - _animatedW) > 2f
                    || MathF.Abs(h - _animatedH) > 2f
                    || !activeController.HasActiveKeyframeAnimation(_cometNodes[0], AnimNames[0]);

                if (needsRestart)
                {
                    StopAnimations(arena);
                    StartPerimeterComets(arena, activeController, w, h, cometLen);
                    _runningController = activeController;
                    _animatedW = w;
                    _animatedH = h;
                }
            }
            else
            {
                StopAnimations(arena);
            }
        }, scheduler));

        return root;
    }

    private void CreateEdgeTrack(
        ref ComponentMountContext ctx,
        NodeArena arena,
        NodeId root,
        int edgeIndex,
        string name,
        LayoutLength top,
        LayoutLength right,
        LayoutLength bottom,
        LayoutLength left,
        LayoutLength width,
        LayoutLength height)
    {
        NodeId track = ctx.CreateElement(ElementTag.Div, $"AiStreamingFlowTrack{name}");
        _edgeTracks[edgeIndex] = track;
        ctx.AttachChild(root, track);

        ref ExtendedLayoutStyle trackExt = ref LayoutStyleTable.Edit(arena, track);
        trackExt.Position = PositionType.Absolute;
        trackExt.SetInset(top, right, bottom, left);
        trackExt.Width = width;
        trackExt.Height = height;
        trackExt.SetOverflow(OverflowMode.Hidden);
        trackExt.SetZIndex(1);

        StyleResolver.SetInlineStyle(arena, track, new StyleDeclaration
        {
            PointerEvents = CssPointerEvents.None,
        });

        for (int c = 0; c < 2; c++)
        {
            int slot = (edgeIndex * 2) + c;
            NodeId comet = ctx.CreateElement(ElementTag.Div, $"AiStreamingFlowComet{name}{(c == 0 ? "A" : "B")}");
            _cometNodes[slot] = comet;
            ctx.AttachChild(track, comet);

            ref ExtendedLayoutStyle cometExt = ref LayoutStyleTable.Edit(arena, comet);
            cometExt.Position = PositionType.Absolute;
            cometExt.SetInset(LayoutLength.Px(0f), LayoutLength.Auto, LayoutLength.Auto, LayoutLength.Px(0f));
        }
    }

    private void SyncCometNodeGeometry(NodeArena arena, float cometLen, bool visible)
    {
        float opacity = visible ? 1f : 0f;
        for (int edge = 0; edge < 4; edge++)
        {
            bool horizontal = edge is 0 or 2;
            float cw = horizontal ? cometLen : StrokeWidth;
            float ch = horizontal ? StrokeWidth : cometLen;
            for (int c = 0; c < 2; c++)
            {
                NodeId node = _cometNodes[(edge * 2) + c];
                if (node.IsNone || !arena.IsAlive(node)) continue;
                StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration
                {
                    Width = cw,
                    Height = ch,
                    Opacity = opacity,
                    PointerEvents = CssPointerEvents.None,
                });
            }
        }
    }

    private void SyncCometVisibility(NodeArena arena, bool visible)
    {
        float opacity = visible ? 1f : 0f;
        for (int i = 0; i < _cometNodes.Length; i++)
        {
            NodeId node = _cometNodes[i];
            if (node.IsNone || !arena.IsAlive(node)) continue;
            if (StyleResolver.GetInlineStyle(arena, node) is { } existing)
            {
                if (!existing.Opacity.HasValue || MathF.Abs(existing.Opacity.Value - opacity) > 0.01f)
                {
                    existing.Opacity = opacity;
                    StyleResolver.SetInlineStyle(arena, node, existing);
                }
            }
        }
    }

    private void EnsureBrushes(NodeArena arena, ColorRgba rail, ColorRgba core, ColorRgba halo)
    {
        uint key = unchecked((uint)HashCode.Combine(rail.Packed, core.Packed, halo.Packed));
        if (_topBrush is not null && _paletteKey == key)
        {
            return;
        }

        _paletteKey = key;
        GradientStop[] forwardStops = BuildAvaloniaRampStops(rail, core, halo, headAtEnd: true);
        GradientStop[] reverseStops = BuildAvaloniaRampStops(rail, core, halo, headAtEnd: false);

        _topBrush = new LinearGradientBrush(0f, 0f, 1f, 0f, forwardStops, GradientTileMode.Clamp);
        _rightBrush = new LinearGradientBrush(0f, 0f, 0f, 1f, forwardStops, GradientTileMode.Clamp);
        _bottomBrush = new LinearGradientBrush(0f, 0f, 1f, 0f, reverseStops, GradientTileMode.Clamp);
        _leftBrush = new LinearGradientBrush(0f, 0f, 0f, 1f, reverseStops, GradientTileMode.Clamp);

        if (_pipeline is null) return;
        LinearGradientBrush[] perEdge = [_topBrush, _rightBrush, _bottomBrush, _leftBrush];
        for (int edge = 0; edge < 4; edge++)
        {
            for (int c = 0; c < 2; c++)
            {
                NodeId node = _cometNodes[(edge * 2) + c];
                if (!node.IsNone && arena.IsAlive(node))
                {
                    _pipeline.SetNodeBackgroundGradient(node, perEdge[edge]);
                }
            }
        }
    }

    private void StartPerimeterComets(
        NodeArena arena,
        AnimationController controller,
        float w,
        float h,
        float cometLen)
    {
        float perimeter = 2f * (w + h);
        float half = perimeter * 0.5f;

        // Clockwise perimeter offsets from top-left: Top(0) -> Right(w) -> Bottom(w+h) -> Left(2w+h).
        ReadOnlySpan<float> edgeStarts = [0f, w, w + h, (2f * w) + h];
        ReadOnlySpan<float> edgeLengths = [w, h, w, h];
        ReadOnlySpan<bool> edgeHorizontal = [true, false, true, false];
        ReadOnlySpan<bool> edgeReversed = [false, false, true, true];

        for (int edge = 0; edge < 4; edge++)
        {
            for (int c = 0; c < 2; c++)
            {
                int slot = (edge * 2) + c;
                NodeId node = _cometNodes[slot];
                if (node.IsNone || !arena.IsAlive(node)) continue;

                // Comet A starts at top-left (s = 0); Comet B is shifted by half-perimeter (bottom-right).
                float startDistance = (edgeStarts[edge] + (c == 0 ? 0f : half)) % perimeter;
                KeyframeAnimation anim = BuildEdgeKeyframes(
                    AnimNames[slot],
                    startDistance,
                    edgeLengths[edge],
                    cometLen,
                    perimeter,
                    edgeHorizontal[edge],
                    edgeReversed[edge]);

                controller.StartAnimation(
                    arena,
                    node,
                    anim,
                    new AnimationSpec(
                        AnimNames[slot],
                        PeriodMs,
                        0f,
                        CssEasing.Linear,
                        float.PositiveInfinity));
            }
        }
    }

    private static KeyframeAnimation BuildEdgeKeyframes(
        string name,
        float startDistance,
        float edgeLength,
        float cometLength,
        float perimeter,
        bool horizontal,
        bool reversed)
    {
        float tStart = Math.Clamp(startDistance / perimeter, 0f, 1f);
        float duration = Math.Clamp((edgeLength + cometLength) / perimeter, 0.01f, 0.999f);
        float posStart = reversed ? edgeLength : -cometLength;
        float posEnd = reversed ? -cometLength : edgeLength;

        static KeyframeStop MakeStop(float offset, float pos, bool horiz)
            => horiz
                ? new KeyframeStop(offset) { TranslateX = pos }
                : new KeyframeStop(offset) { TranslateY = pos };

        float tEnd = tStart + duration;
        if (tEnd <= 1f)
        {
            List<KeyframeStop> stops = new(4);
            if (tStart > 0.0001f)
            {
                stops.Add(MakeStop(0f, posStart, horizontal));
            }
            stops.Add(MakeStop(tStart, posStart, horizontal));
            stops.Add(MakeStop(tEnd, posEnd, horizontal));
            if (tEnd < 0.9999f)
            {
                stops.Add(MakeStop(1f, posEnd, horizontal));
            }
            return new KeyframeAnimation(name, stops);
        }

        // Edge traversal wraps across t = 1.0 -> t = 0.0 while remaining continuous at uniform speed.
        float tWrapEnd = tEnd - 1f;
        float fracAtWrap = (1f - tStart) / duration;
        float posAtWrap = posStart + ((posEnd - posStart) * fracAtWrap);
        float tJump = MathF.Min(tStart - 0.0001f, tWrapEnd + 0.0001f);

        List<KeyframeStop> wrapped = new(5)
        {
            MakeStop(0f, posAtWrap, horizontal),
            MakeStop(tWrapEnd, posEnd, horizontal),
        };
        if (tJump > tWrapEnd + 0.00001f && tJump < tStart - 0.00001f)
        {
            wrapped.Add(MakeStop(tJump, posStart, horizontal));
        }
        wrapped.Add(MakeStop(tStart, posStart, horizontal));
        wrapped.Add(MakeStop(1f, posAtWrap, horizontal));
        return new KeyframeAnimation(name, wrapped);
    }

    /// <summary>
    /// Exact Avalonia <c>BorderGlowOverlay.Ramp</c> curve:
    /// <c>Rail →(35%)→ Core (Accent) →(30%)→ Halo (Cyan) →(35%)→ Rail</c>,
    /// fading smoothly by color into the rail rather than alpha.
    /// </summary>
    private static GradientStop[] BuildAvaloniaRampStops(ColorRgba rail, ColorRgba core, ColorRgba halo, bool headAtEnd)
    {
        const int Samples = 9;
        var stops = new GradientStop[Samples];
        for (int i = 0; i < Samples; i++)
        {
            float pos = i / (float)(Samples - 1);
            float u = headAtEnd ? (1f - pos) : pos;
            stops[i] = new GradientStop(pos, Ramp(rail, core, halo, u));
        }
        return stops;
    }

    private static ColorRgba Ramp(ColorRgba rail, ColorRgba core, ColorRgba halo, float u) => u switch
    {
        < 0.35f => LerpColor(rail, core, u / 0.35f),
        < 0.65f => LerpColor(core, halo, (u - 0.35f) / 0.30f),
        _ => LerpColor(halo, rail, (u - 0.65f) / 0.35f)
    };

    private static ColorRgba LerpColor(ColorRgba from, ColorRgba to, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return new ColorRgba(
            (byte)MathF.Round(from.R + ((to.R - from.R) * k)),
            (byte)MathF.Round(from.G + ((to.G - from.G) * k)),
            (byte)MathF.Round(from.B + ((to.B - from.B) * k)),
            255);
    }

    private static void ResolvePalette(ArcThemeContext? themeContext, out ColorRgba rail, out ColorRgba core, out ColorRgba halo)
    {
        if (themeContext is not null)
        {
            ResolvedTheme resolved = themeContext.Provider.Theme.Value;
            AliasToken alias = resolved.Alias;
            ArcGlobalTokenPatch patch = themeContext.Provider.GlobalTokenOverride;
            ArcGlobalToken token = ArcGlobalToken.FromAlias(in alias, in patch);
            rail = token.BorderStrong;
            core = token.Accent;
            halo = token.Info;
            return;
        }

        rail = new ColorRgba(0x44, 0x47, 0x5A, 255);
        core = new ColorRgba(0xBD, 0x93, 0xF9, 255);
        halo = new ColorRgba(0x8B, 0xE9, 0xFD, 255);
    }

    private void StopAnimations(NodeArena arena)
    {
        if (_runningController is null) return;
        for (int i = 0; i < _cometNodes.Length; i++)
        {
            NodeId node = _cometNodes[i];
            if (!node.IsNone && arena.IsAlive(node))
            {
                _runningController.CancelAnimation(node, AnimNames[i]);
            }
        }
        _runningController = null;
        _animatedW = 0f;
        _animatedH = 0f;
    }
}
