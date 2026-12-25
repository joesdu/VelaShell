using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// A single composited light that travels across the composer while a response is active.
/// The gradient is cached and the motion is owned by WowUI's animation controller, so no
/// per-frame timer, path, brush, or delegate is allocated by the plugin.
/// </summary>
public sealed class StreamingFlowLight : WowComponent
{
    internal const float LightWidth = 96f;
    internal const float LightHeight = 1f;
    internal const float Travel = 420f;
    internal const float PeriodMs = 1700f;

    private static readonly KeyframeAnimation FlowKeyframes = new(
        "vela-ai-streaming-flow",
        [
            new KeyframeStop(0f) { TranslateX = 0f },
            new KeyframeStop(1f) { TranslateX = Travel },
        ]);

    private bool _active;
    private Signal<bool>? _activeSignal;

    private RenderFramePipeline? _pipeline;
    private AnimationController? _runningController;
    private GradientBrush? _gradient;
    private uint _gradientKey;

    /// <summary>Whether the light should be visible and, when motion is allowed, animated.</summary>
    public bool Active
    {
        get => _activeSignal is not null ? _activeSignal.Value : _active;
        set
        {
            if (_activeSignal is not null)
            {
                _activeSignal.Value = value;
            }
            _active = value;
        }
    }

    /// <summary>The node painted by the flow effect, exposed for headless render assertions.</summary>
    internal NodeId LightNode { get; private set; } = NodeId.None;

    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _activeSignal = new Signal<bool>(_active, scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "AiStreamingFlowLight");
        LightNode = root;

        ref ExtendedLayoutStyle layout = ref LayoutStyleTable.Edit(arena, root);
        layout.Position = PositionType.Absolute;
        layout.SetInset(LayoutLength.Auto, LayoutLength.Auto, LayoutLength.Px(0f), LayoutLength.Px(-LightWidth));
        layout.SetZIndex(2);

        _pipeline = NodeImageBinding.TryGetPipeline(arena);

        disposables.Add(new ActionDisposable(() =>
        {
            StopAnimation(arena, root);
            _pipeline = null;
            _gradient = null;
            _gradientKey = 0;
            _runningController = null;
            _activeSignal = null;
            LightNode = NodeId.None;
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }

            bool active = Active;
            ArcThemeContext? themeContext = ArcThemeContext.TryGetForNode(arena, root)
                ?? ArcThemeContext.TryGetCurrent(arena);
            bool motionAllowed = !StyleResolver.GetMediaEnvironment(arena).PrefersReducedMotion
                && themeContext?.MotionLevel is not ArcMotionLevel.Reduced
                and not ArcMotionLevel.Off;

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                Width = LightWidth,
                Height = LightHeight,
                Opacity = active ? 1f : 0f,
                BorderRadius = LightHeight,
                PointerEvents = CssPointerEvents.None,
            });

            if (themeContext is not null)
            {
                ResolvedTheme resolved = themeContext.Provider.Theme.Value;
                AliasToken alias = resolved.Alias;
                ArcGlobalTokenPatch patch = themeContext.Provider.GlobalTokenOverride;
                ArcGlobalToken token = ArcGlobalToken.FromAlias(in alias, in patch);
                uint gradientKey = HashGradient(token.BorderStrong, token.Accent, token.Info);
                if (_gradient is null || _gradientKey != gradientKey)
                {
                    _gradientKey = gradientKey;
                    _gradient = new LinearGradientBrush(
                        0f,
                        0f,
                        1f,
                        0f,
                        [
                            new GradientStop(0f, token.BorderStrong),
                            new GradientStop(0.32f, token.Info),
                            new GradientStop(0.52f, token.Accent),
                            new GradientStop(0.72f, token.Info),
                            new GradientStop(1f, token.BorderStrong),
                        ],
                        GradientTileMode.Clamp);
                    _pipeline?.SetNodeBackgroundGradient(root, _gradient);
                }
            }

            AnimationController? controller = StyleResolver.GetAnimationController(arena);
            if (active && motionAllowed && controller is { } activeController)
            {
                if (_runningController is not null && !ReferenceEquals(_runningController, activeController))
                {
                    _runningController.CancelAnimation(root, FlowKeyframes.Name);
                    _runningController = null;
                }

                if (!activeController.HasActiveKeyframeAnimation(root, FlowKeyframes.Name))
                {
                    activeController.StartAnimation(
                        arena,
                        root,
                        FlowKeyframes,
                        new AnimationSpec(
                            FlowKeyframes.Name,
                            PeriodMs,
                            0f,
                            CssEasing.Linear,
                            float.PositiveInfinity));
                }
                _runningController = activeController;
            }
            else
            {
                StopAnimation(arena, root);
            }
        }, scheduler));

        return root;
    }

    private void StopAnimation(NodeArena arena, NodeId root)
    {
        if (_runningController is not null)
        {
            _runningController.CancelAnimation(root, FlowKeyframes.Name);
            _runningController = null;
        }
    }

    private static uint HashGradient(ColorRgba rail, ColorRgba accent, ColorRgba info)
        => unchecked((uint)HashCode.Combine(rail.Packed, accent.Packed, info.Packed));
}
