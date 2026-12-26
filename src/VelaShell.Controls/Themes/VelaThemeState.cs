using System.Runtime.CompilerServices;
using VelaShell.Core.Models;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Themes;

/// <summary>
/// VelaShell 响应式主题与字体状态容器,供 <c>.wowui</c> 组件和 C# 控件在运行时直接订阅
/// <see cref="VelaThemeTokens" /> 与界面字体设置,并可选同步驱动 <see cref="ArcConfigProvider" />。
/// </summary>
public sealed class VelaThemeState
{
    /// <summary>设计稿基准界面字号(13pt,见 DESIGN.md §3)。</summary>
    public const float BaseDesignFontSize = 13f;

    /// <summary>字号阶梯下限(6pt,见 DESIGN.md §3)。</summary>
    public const float MinScaledFontSize = 6f;

    private static readonly ConditionalWeakTable<NodeArena, VelaThemeState> s_arenaStates = new();
    // 宿主侧临时兜底样式（对应上游 joesdu/wow-ui#20/#21/#22/#23），待上游发版修复后可移除。
    private static readonly ResolvedStyleSheet s_compatStyleSheet = BuildCompatStyleSheet();

    private sealed class SchedulerBucket(
        ReactiveScheduler scheduler,
        VelaThemeTokens tokens,
        float uiFontSize,
        string uiFontFamily,
        string uiMonoFontFamily)
    {
        public Signal<VelaThemeTokens> Tokens { get; } = new(tokens, scheduler);
        public Signal<float> UiFontSize { get; } = new(uiFontSize, scheduler);
        public Signal<string> UiFontFamily { get; } = new(uiFontFamily, scheduler);
        public Signal<string> UiMonoFontFamily { get; } = new(uiMonoFontFamily, scheduler);
    }

    private readonly ReactiveScheduler _primaryScheduler;
    private readonly ConditionalWeakTable<ReactiveScheduler, SchedulerBucket> _buckets = new();
    private readonly List<WeakReference<ReactiveScheduler>> _schedulers = [];
    private readonly Lock _gate = new();

    private VelaThemeTokens _currentTokens;
    private float _currentUiFontSize;
    private string _currentUiFontFamily;
    private string _currentUiMonoFontFamily;
    private ArcDensity _currentDensity = ArcDensity.Compact;
    private ArcMotionLevel _currentMotionLevel = ArcMotionLevel.Full;

    /// <summary>界面字号或字体栈发生变化后触发，供宿主刷新全窗口与推送插件令牌。</summary>
    public event Action? FontSettingsChanged;

    /// <summary>
    /// 创建响应式的 <see cref="VelaThemeState" />。
    /// </summary>
    /// <param name="initialTheme">初始主题;省略时使用 <see cref="UiThemeCatalog.DefaultDark" />。</param>
    /// <param name="customAccentHex">可选自定义强调色(<c>#RRGGBB</c> / <c>#RGB</c>)。</param>
    /// <param name="arcProvider">可选配对的 <see cref="ArcConfigProvider" />,切换主题时同步原子更新。</param>
    /// <param name="scheduler">绑定信号的调度器;省略时使用 <see cref="ReactiveScheduler.Current" />。</param>
    public VelaThemeState(
        UiTheme? initialTheme = null,
        string? customAccentHex = null,
        ArcConfigProvider? arcProvider = null,
        ReactiveScheduler? scheduler = null)
    {
        _primaryScheduler = scheduler ?? ReactiveScheduler.Current;
        ArcProvider = arcProvider;

        UiTheme resolved = initialTheme ?? UiThemeCatalog.DefaultDark;
        VelaArcTheme initial = VelaThemeBridge.BuildArcTheme(resolved, customAccentHex, BaseDesignFontSize);
        _currentTokens = initial.Tokens;
        _currentUiFontSize = BaseDesignFontSize;
        _currentUiFontFamily = VelaEmbeddedFonts.DefaultUiFontStack;
        _currentUiMonoFontFamily = VelaEmbeddedFonts.DefaultUiMonoFontStack;

        _ = GetOrCreateBucket(_primaryScheduler);
        arcProvider?.UpdateTheme(initial.ArcConfig, initial.GlobalPatch);
    }

    /// <summary>当前窗口调度器生效的完整 VelaShell 语义令牌信号（多窗口按调度器自动隔离）。</summary>
    public Signal<VelaThemeTokens> Tokens => GetOrCreateBucket(ReactiveScheduler.Current).Tokens;

    /// <summary>当前窗口调度器的界面基准字号信号(默认 13)。</summary>
    public Signal<float> UiFontSize => GetOrCreateBucket(ReactiveScheduler.Current).UiFontSize;

    /// <summary>当前窗口调度器的比例界面字体栈信号。</summary>
    public Signal<string> UiFontFamily => GetOrCreateBucket(ReactiveScheduler.Current).UiFontFamily;

    /// <summary>当前窗口调度器的等宽界面字体栈信号。</summary>
    public Signal<string> UiMonoFontFamily => GetOrCreateBucket(ReactiveScheduler.Current).UiMonoFontFamily;

    /// <summary>可选绑定的 ArcDesign 主题提供器。</summary>
    public ArcConfigProvider? ArcProvider { get; }

    private SchedulerBucket GetOrCreateBucket(ReactiveScheduler scheduler)
    {
        if (_buckets.TryGetValue(scheduler, out SchedulerBucket? existing))
        {
            return existing;
        }
        lock (_gate)
        {
            if (_buckets.TryGetValue(scheduler, out existing))
            {
                return existing;
            }
            var created = new SchedulerBucket(
                scheduler,
                _currentTokens,
                _currentUiFontSize,
                _currentUiFontFamily,
                _currentUiMonoFontFamily);
            _buckets.Add(scheduler, created);
            _schedulers.Add(new WeakReference<ReactiveScheduler>(scheduler));
            return created;
        }
    }

    private List<(ReactiveScheduler Scheduler, SchedulerBucket Bucket)> SnapshotBuckets()
    {
        var targets = new List<(ReactiveScheduler, SchedulerBucket)>();
        lock (_gate)
        {
            for (int i = _schedulers.Count - 1; i >= 0; i--)
            {
                if (_schedulers[i].TryGetTarget(out ReactiveScheduler? sched)
                    && _buckets.TryGetValue(sched, out SchedulerBucket? bucket))
                {
                    targets.Add((sched, bucket));
                }
                else
                {
                    _schedulers.RemoveAt(i);
                }
            }
        }
        return targets;
    }

    private static void DispatchToScheduler(ReactiveScheduler scheduler, Action update)
    {
        if (scheduler.CheckAccess() && ReferenceEquals(ReactiveScheduler.Current, scheduler))
        {
            scheduler.Batch(update);
            return;
        }
        if (scheduler.CheckAccess())
        {
            using (scheduler.EnterScope())
            {
                scheduler.Batch(update);
            }
            return;
        }
        scheduler.PostToFrame(() =>
        {
            using (scheduler.EnterScope())
            {
                scheduler.Batch(update);
            }
        });
    }

    /// <summary>按 <c>UiFontSize / 13</c> 等比缩放设计稿字号阶梯(四舍五入,下限 6)。</summary>
    public float ScaleFontSize(float designSize)
    {
        float baseSize = UiFontSize.Value;
        if (!float.IsFinite(baseSize) || baseSize <= 0f)
        {
            baseSize = BaseDesignFontSize;
        }
        return MathF.Max(MinScaledFontSize, MathF.Round(designSize * (baseSize / BaseDesignFontSize)));
    }

    /// <summary>按当前基准字号缩放后的 8pt 阶梯。</summary>
    public float FontSize8 => ScaleFontSize(8f);

    /// <summary>按当前基准字号缩放后的 9pt 阶梯。</summary>
    public float FontSize9 => ScaleFontSize(9f);

    /// <summary>按当前基准字号缩放后的 10pt 阶梯。</summary>
    public float FontSize10 => ScaleFontSize(10f);

    /// <summary>按当前基准字号缩放后的 11pt 阶梯。</summary>
    public float FontSize11 => ScaleFontSize(11f);

    /// <summary>按当前基准字号缩放后的 12pt 阶梯。</summary>
    public float FontSize12 => ScaleFontSize(12f);

    /// <summary>按当前基准字号缩放后的 13pt 阶梯。</summary>
    public float FontSize13 => ScaleFontSize(13f);

    /// <summary>按当前基准字号缩放后的 14pt 阶梯。</summary>
    public float FontSize14 => ScaleFontSize(14f);

    /// <summary>按当前基准字号缩放后的 15pt 阶梯。</summary>
    public float FontSize15 => ScaleFontSize(15f);

    /// <summary>按当前基准字号缩放后的 16pt 阶梯。</summary>
    public float FontSize16 => ScaleFontSize(16f);

    /// <summary>按当前基准字号缩放后的 18pt 阶梯。</summary>
    public float FontSize18 => ScaleFontSize(18f);

    /// <summary>按当前基准字号缩放后的 20pt 阶梯。</summary>
    public float FontSize20 => ScaleFontSize(20f);

    /// <summary>设置页说明文字字号(固定为界面基准字号的 85%,四舍五入,下限 6)。</summary>
    public float FontSizeDesc => MathF.Max(MinScaledFontSize, MathF.Round(UiFontSize.Value * 0.85f));

    /// <summary>
    /// 原子切换主题:在同一个 <see cref="ReactiveScheduler.Batch(Action)" /> 中更新
    /// <see cref="Tokens" /> 及配对的 <see cref="ArcProvider" />。
    /// </summary>
    public VelaArcTheme ApplyTheme(
        UiTheme theme,
        string? customAccentHex = null,
        ArcDensity density = ArcDensity.Compact,
        ArcMotionLevel motionLevel = ArcMotionLevel.Full)
    {
        ArgumentNullException.ThrowIfNull(theme);
        float fontSize;
        lock (_gate)
        {
            fontSize = _currentUiFontSize;
        }
        VelaArcTheme mapped = VelaThemeBridge.BuildArcTheme(
            theme,
            customAccentHex,
            fontSize,
            density,
            motionLevel);
        lock (_gate)
        {
            _currentTokens = mapped.Tokens;
            _currentDensity = density;
            _currentMotionLevel = motionLevel;
        }
        List<(ReactiveScheduler Scheduler, SchedulerBucket Bucket)> targets = SnapshotBuckets();
        bool updatedArc = false;
        ReactiveScheduler? arcScheduler = (ArcProvider?.Theme as Signal<ResolvedTheme>)?.Scheduler;
        foreach ((ReactiveScheduler sched, SchedulerBucket bucket) in targets)
        {
            bool updateArcHere = ArcProvider is not null && !updatedArc
                && (arcScheduler is null ? ReferenceEquals(sched, _primaryScheduler) : ReferenceEquals(sched, arcScheduler));
            if (updateArcHere)
            {
                updatedArc = true;
            }
            DispatchToScheduler(sched, () =>
            {
                bucket.Tokens.Value = mapped.Tokens;
                if (updateArcHere)
                {
                    ArcProvider?.UpdateTheme(mapped.ArcConfig, mapped.GlobalPatch);
                }
            });
        }
        if (ArcProvider is not null && !updatedArc)
        {
            DispatchToScheduler(arcScheduler ?? _primaryScheduler, () =>
                ArcProvider.UpdateTheme(mapped.ArcConfig, mapped.GlobalPatch));
        }
        return mapped;
    }

    /// <summary>按主题 Id(含 <c>"system"</c>)与系统明暗偏好切换主题。</summary>
    public VelaArcTheme ApplyTheme(
        string? themeId,
        bool systemPrefersDark,
        string? customAccentHex = null,
        ArcDensity density = ArcDensity.Compact,
        ArcMotionLevel motionLevel = ArcMotionLevel.Full)
    {
        UiTheme resolved = UiThemeCatalog.Resolve(themeId, systemPrefersDark);
        return ApplyTheme(resolved, customAccentHex, density, motionLevel);
    }

    /// <summary>原子更新界面字号与界面字体栈，并同步驱动配对的 <see cref="ArcProvider" /> 字号阶梯。</summary>
    public void ApplyFontSettings(
        float? uiFontSize = null,
        string? uiFontFamily = null,
        string? uiMonoFontFamily = null)
    {
        float? nextSize = uiFontSize.HasValue && float.IsFinite(uiFontSize.Value) && uiFontSize.Value >= MinScaledFontSize
            ? uiFontSize.Value
            : null;
        string? nextFamily = !string.IsNullOrWhiteSpace(uiFontFamily) ? uiFontFamily.Trim() : null;
        string? nextMono = !string.IsNullOrWhiteSpace(uiMonoFontFamily) ? uiMonoFontFamily.Trim() : null;

        bool sizeChanged = false;
        bool familyChanged = false;
        bool monoChanged = false;
        VelaThemeTokens tokens;
        float effectiveSize;
        ArcDensity density;
        ArcMotionLevel motionLevel;
        lock (_gate)
        {
            if (nextSize.HasValue && MathF.Abs(nextSize.Value - _currentUiFontSize) > 0.001f)
            {
                _currentUiFontSize = nextSize.Value;
                sizeChanged = true;
            }
            if (nextFamily is not null && !string.Equals(nextFamily, _currentUiFontFamily, StringComparison.Ordinal))
            {
                _currentUiFontFamily = nextFamily;
                familyChanged = true;
            }
            if (nextMono is not null && !string.Equals(nextMono, _currentUiMonoFontFamily, StringComparison.Ordinal))
            {
                _currentUiMonoFontFamily = nextMono;
                monoChanged = true;
            }
            tokens = _currentTokens;
            effectiveSize = _currentUiFontSize;
            density = _currentDensity;
            motionLevel = _currentMotionLevel;
        }

        bool needsArcUpdate = ArcProvider is not null
            && (sizeChanged
                || ArcProvider.CurrentConfig.FontSize is not { } curFs
                || MathF.Abs(curFs - effectiveSize) > 0.001f
                || !ArcProvider.GlobalTokenOverride.TypeBase.HasValue
                || MathF.Abs(ArcProvider.GlobalTokenOverride.TypeBase.Value - MathF.Max(MinScaledFontSize, MathF.Round(effectiveSize))) > 0.001f);

        ArcThemeConfig? nextArcConfig = needsArcUpdate
            ? VelaThemeBridge.BuildArcConfig(tokens, effectiveSize, density, motionLevel)
            : null;
        ArcGlobalTokenPatch nextArcPatch = needsArcUpdate
            ? VelaThemeBridge.BuildArcGlobalPatch(tokens, effectiveSize)
            : default;

        List<(ReactiveScheduler Scheduler, SchedulerBucket Bucket)> targets = SnapshotBuckets();
        bool updatedArc = false;
        ReactiveScheduler? arcScheduler = (ArcProvider?.Theme as Signal<ResolvedTheme>)?.Scheduler;

        foreach ((ReactiveScheduler sched, SchedulerBucket bucket) in targets)
        {
            bool updateArcHere = needsArcUpdate && ArcProvider is not null && !updatedArc
                && (arcScheduler is null ? ReferenceEquals(sched, _primaryScheduler) : ReferenceEquals(sched, arcScheduler));
            if (updateArcHere)
            {
                updatedArc = true;
            }
            DispatchToScheduler(sched, () =>
            {
                if (nextSize.HasValue) bucket.UiFontSize.Value = nextSize.Value;
                if (nextFamily is not null) bucket.UiFontFamily.Value = nextFamily;
                if (nextMono is not null) bucket.UiMonoFontFamily.Value = nextMono;
                if (updateArcHere && nextArcConfig is { } cfg)
                {
                    ArcProvider?.UpdateTheme(cfg, nextArcPatch);
                }
            });
        }

        if (needsArcUpdate && ArcProvider is not null && !updatedArc && nextArcConfig is { } fallbackCfg)
        {
            DispatchToScheduler(arcScheduler ?? _primaryScheduler, () =>
                ArcProvider.UpdateTheme(fallbackCfg, nextArcPatch));
        }

        if (sizeChanged || familyChanged || monoChanged)
        {
            FontSettingsChanged?.Invoke();
        }
    }

    /// <summary>将本主题状态关联到指定的 <see cref="NodeArena" />,供控件在未显式传色时按环境取色。</summary>
    public static void Attach(NodeArena arena, VelaThemeState state)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(state);
        bool firstAttach = !s_arenaStates.TryGetValue(arena, out _);
        s_arenaStates.AddOrUpdate(arena, state);
        if (firstAttach)
        {
            StyleResolver.AddGlobalStyleSheet(arena, s_compatStyleSheet);
        }
    }

    private static ResolvedStyleSheet BuildCompatStyleSheet()
    {
        var styles = new StyleSheetBuilder(scopeId: 0);
        styles.Rule(".arc-segmented .arc-segmented-label").WhiteSpaceNoWrap();
        styles.Rule(".arc-segmented-block .arc-segmented-label").FlexGrow(1f).TextAlign(CssTextAlign.Center).TextOverflowEllipsis();
        styles.Rule(".arc-metric-top .arc-metric-label").FlexGrow(1f).WhiteSpaceNoWrap().TextOverflowEllipsis();
        styles.Rule(".arc-diff .arc-diff-span").WhiteSpaceNoWrap();
        styles.Rule("div.arc-slider").Padding(4f, 8f);
        return styles.Build();
    }

    /// <summary>获取关联到 <paramref name="arena" /> 的 <see cref="VelaThemeState" />,未关联时返回 null。</summary>
    public static VelaThemeState? TryGet(NodeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        return s_arenaStates.TryGetValue(arena, out VelaThemeState? state) ? state : null;
    }
}
