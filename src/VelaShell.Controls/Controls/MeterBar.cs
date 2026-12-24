using VelaShell.Controls.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 容量 / 占用条:一条圆角轨道加一段填充,按阈值自动转警告色与危险色(规范 §11:&gt;70% 警告、&gt;90% 危险)。
/// </summary>
public sealed class MeterBar : WowComponent
{
    /// <summary>默认高度(6px,与设计规范一致)。</summary>
    public const double DefaultHeight = 6d;

    private double _value;
    private Signal<double>? _valueSig;

    private double _maximum = 100d;
    private Signal<double>? _maximumSig;

    private ColorRgba? _trackColor;
    private Signal<ColorRgba?>? _trackColorSig;

    private ColorRgba? _fillColor;
    private Signal<ColorRgba?>? _fillColorSig;

    private ColorRgba? _warnColor;
    private Signal<ColorRgba?>? _warnColorSig;

    private ColorRgba? _critColor;
    private Signal<ColorRgba?>? _critColorSig;

    private double _warnThreshold = 70d;
    private Signal<double>? _warnThresholdSig;

    private double _critThreshold = 90d;
    private Signal<double>? _critThresholdSig;

    private double _radius = -1d;
    private Signal<double>? _radiusSig;

    private double _height = DefaultHeight;
    private Signal<double>? _heightSig;

    private double? _width;
    private Signal<double?>? _widthSig;

    /// <summary>内部填充条节点。</summary>
    public NodeId FillNode { get; private set; } = NodeId.None;

    /// <summary>当前值。</summary>
    public double Value
    {
        get => _valueSig is not null ? _valueSig.Value : _value;
        set
        {
            if (_valueSig is not null) _valueSig.Value = value;
            _value = value;
        }
    }

    /// <summary>满量程,默认 100。</summary>
    public double Maximum
    {
        get => _maximumSig is not null ? _maximumSig.Value : _maximum;
        set
        {
            if (_maximumSig is not null) _maximumSig.Value = value;
            _maximum = value;
        }
    }

    /// <summary>轨道颜色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>GaugeTrack</c>。</summary>
    public ColorRgba? TrackColor
    {
        get => _trackColorSig is not null ? _trackColorSig.Value : _trackColor;
        set
        {
            if (_trackColorSig is not null) _trackColorSig.Value = value;
            _trackColor = value;
        }
    }

    /// <summary>正常区间的填充色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>GaugeCpu</c>。</summary>
    public ColorRgba? FillColor
    {
        get => _fillColorSig is not null ? _fillColorSig.Value : _fillColor;
        set
        {
            if (_fillColorSig is not null) _fillColorSig.Value = value;
            _fillColor = value;
        }
    }

    /// <summary>警告区间的填充色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>GaugeWarn</c>。</summary>
    public ColorRgba? WarnColor
    {
        get => _warnColorSig is not null ? _warnColorSig.Value : _warnColor;
        set
        {
            if (_warnColorSig is not null) _warnColorSig.Value = value;
            _warnColor = value;
        }
    }

    /// <summary>危险区间的填充色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>GaugeCritical</c>。</summary>
    public ColorRgba? CritColor
    {
        get => _critColorSig is not null ? _critColorSig.Value : _critColor;
        set
        {
            if (_critColorSig is not null) _critColorSig.Value = value;
            _critColor = value;
        }
    }

    /// <summary>转为警告色的百分比阈值,默认 70。</summary>
    public double WarnThreshold
    {
        get => _warnThresholdSig is not null ? _warnThresholdSig.Value : _warnThreshold;
        set
        {
            if (_warnThresholdSig is not null) _warnThresholdSig.Value = value;
            _warnThreshold = value;
        }
    }

    /// <summary>转为危险色的百分比阈值,默认 90。</summary>
    public double CritThreshold
    {
        get => _critThresholdSig is not null ? _critThresholdSig.Value : _critThreshold;
        set
        {
            if (_critThresholdSig is not null) _critThresholdSig.Value = value;
            _critThreshold = value;
        }
    }

    /// <summary>圆角半径;负值时默认取高度的一半(全圆头)。</summary>
    public double Radius
    {
        get => _radiusSig is not null ? _radiusSig.Value : _radius;
        set
        {
            if (_radiusSig is not null) _radiusSig.Value = value;
            _radius = value;
        }
    }

    /// <summary>条高(像素),默认 6px。</summary>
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

    /// <summary>可选显式宽度(像素);为 <c>null</c> 时铺满父容器(100%)。</summary>
    public double? Width
    {
        get => _widthSig is not null ? _widthSig.Value : _width;
        set
        {
            if (_widthSig is not null) _widthSig.Value = value;
            _width = value;
        }
    }

    /// <summary>当前归一化占用百分比(0–100)。</summary>
    public double Percent
    {
        get
        {
            double max = Maximum > 0d && double.IsFinite(Maximum) ? Maximum : 100d;
            double v = double.IsFinite(Value) ? Value : 0d;
            return Math.Clamp(v / max * 100d, 0d, 100d);
        }
    }

    /// <summary>按当前百分比与阈值解析应使用的填充色。</summary>
    public ColorRgba? ResolveActiveFillColor(VelaThemeTokens? fallbackTheme = null)
    {
        double percent = Percent;
        if (percent <= 0d)
        {
            return null;
        }
        ColorRgba? normal = FillColor ?? fallbackTheme?.GaugeCpu;
        ColorRgba? warn = WarnColor ?? fallbackTheme?.GaugeWarn;
        ColorRgba? crit = CritColor ?? fallbackTheme?.GaugeCritical;
        return percent > CritThreshold ? crit ?? normal
            : percent > WarnThreshold ? warn ?? normal
            : normal;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "MeterBar");
        NodeId fillNode = ctx.CreateElement(ElementTag.Div, "MeterBar.Fill");
        ctx.AttachChild(root, fillNode);
        FillNode = fillNode;

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.SetOverflow(OverflowMode.Hidden);

        ref ExtendedLayoutStyle fillExt = ref LayoutStyleTable.Edit(arena, fillNode);
        fillExt.Position = PositionType.Absolute;
        fillExt.InsetLeft = LayoutLength.Px(0f);
        fillExt.InsetTop = LayoutLength.Px(0f);
        fillExt.InsetBottom = LayoutLength.Px(0f);

        disposables.Add(new ActionDisposable(() =>
        {
            FillNode = NodeId.None;
            ClearSignals();
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root) || !arena.IsAlive(fillNode))
            {
                return;
            }

            float h = (float)(double.IsFinite(Height) && Height > 0d ? Height : DefaultHeight);
            float radius = Radius >= 0d && double.IsFinite(Radius) ? (float)Radius : h * 0.5f;
            VelaThemeTokens? theme = VelaThemeState.TryGet(arena)?.Tokens.Value;
            ColorRgba? track = TrackColor ?? theme?.GaugeTrack;

            var rootDecl = new StyleDeclaration
            {
                Height = h,
                BorderRadius = radius,
            };
            if (Width is { } explicitW && double.IsFinite(explicitW) && explicitW >= 0d)
            {
                rootDecl.Width = (float)explicitW;
            }
            else
            {
                rootDecl.WidthLength = CssLength.Percent(100f);
            }
            if (track.HasValue)
            {
                rootDecl.Background = track.Value;
            }
            StyleResolver.SetInlineStyle(arena, root, rootDecl);

            double percent = Percent;
            ColorRgba? activeFill = ResolveActiveFillColor(theme);
            var fillDecl = new StyleDeclaration
            {
                Height = h,
                BorderRadius = radius,
            };

            if (percent <= 0d || !activeFill.HasValue)
            {
                fillDecl.Width = 0f;
                fillDecl.Opacity = 0f;
            }
            else
            {
                fillDecl.Background = activeFill.Value;
                fillDecl.Opacity = 1f;
                if (Width is { } wVal && double.IsFinite(wVal) && wVal > 0d)
                {
                    // 极小值也要看得见一小截,否则 0.4% 的磁盘看起来像空条。
                    float minCapsule = MathF.Min((float)wVal, radius * 2f);
                    fillDecl.Width = MathF.Max(minCapsule, (float)(wVal * percent / 100d));
                }
                else
                {
                    fillDecl.WidthLength = CssLength.Percent((float)percent);
                    ref ExtendedLayoutStyle fExt = ref LayoutStyleTable.Edit(arena, fillNode);
                    fExt.MinWidth = LayoutLength.Px(radius * 2f);
                }
            }
            StyleResolver.SetInlineStyle(arena, fillNode, fillDecl);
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

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _valueSig = new Signal<double>(_value, scheduler);
        _maximumSig = new Signal<double>(_maximum, scheduler);
        _trackColorSig = new Signal<ColorRgba?>(_trackColor, scheduler);
        _fillColorSig = new Signal<ColorRgba?>(_fillColor, scheduler);
        _warnColorSig = new Signal<ColorRgba?>(_warnColor, scheduler);
        _critColorSig = new Signal<ColorRgba?>(_critColor, scheduler);
        _warnThresholdSig = new Signal<double>(_warnThreshold, scheduler);
        _critThresholdSig = new Signal<double>(_critThreshold, scheduler);
        _radiusSig = new Signal<double>(_radius, scheduler);
        _heightSig = new Signal<double>(_height, scheduler);
        _widthSig = new Signal<double?>(_width, scheduler);
    }

    private void ClearSignals()
    {
        _valueSig = null;
        _maximumSig = null;
        _trackColorSig = null;
        _fillColorSig = null;
        _warnColorSig = null;
        _critColorSig = null;
        _warnThresholdSig = null;
        _critThresholdSig = null;
        _radiusSig = null;
        _heightSig = null;
        _widthSig = null;
    }
}
