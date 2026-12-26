using VelaShell.Controls.Themes;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// <see cref="TimeSeriesChart" /> 中的一条曲线描述:按时间先后排列的采样序列、折线颜色、可选面积填充与镜像方向。
/// </summary>
public sealed class ChartSeries
{
    /// <summary>按时间先后排列的采样值;最后一个元素是"现在"。</summary>
    public IReadOnlyList<double>? Values { get; set; }

    /// <summary>折线颜色。</summary>
    public ColorRgba? Stroke { get; set; }

    /// <summary>折线下方的面积填充;为 <c>null</c> 时只画线。</summary>
    public ColorRgba? Fill { get; set; }

    /// <summary>折线粗细,默认 1.5(设计规范)。</summary>
    public double StrokeThickness { get; set; } = 1.5d;

    /// <summary>true = 从中线向下绘制(网络页的上行曲线)。</summary>
    public bool Mirror { get; set; }
}

/// <summary>
/// 资源监视窗口的时序图:固定长度的滚动窗口(默认 60 个采样点),
/// 使用 <see cref="ElementTag.Path" /> + <see cref="VectorPathTable" /> 一次绘制背景网格、可选镜像中线
/// 与多条"面积 + 折线"曲线(后声明的曲线压在先声明的上面)。
/// </summary>
public sealed class TimeSeriesChart : WowComponent
{
    /// <summary>默认画布宽度(像素)。</summary>
    public const double DefaultWidth = 320d;

    /// <summary>默认画布高度(像素)。</summary>
    public const double DefaultHeight = 120d;

    private IReadOnlyList<ChartSeries>? _series;
    private Signal<IReadOnlyList<ChartSeries>?>? _seriesSig;

    private int _capacity = 60;
    private Signal<int>? _capacitySig;

    private double _maximum = 100d;
    private Signal<double>? _maximumSig;

    private int _gridRows = 4;
    private Signal<int>? _gridRowsSig;

    private int _gridColumns = 6;
    private Signal<int>? _gridColumnsSig;

    private ColorRgba? _gridColor;
    private Signal<ColorRgba?>? _gridColorSig;

    private bool _mirrored;
    private Signal<bool>? _mirroredSig;

    private ColorRgba? _midlineColor;
    private Signal<ColorRgba?>? _midlineColorSig;

    private int _revision;
    private Signal<int>? _revisionSig;

    private double _width = DefaultWidth;
    private Signal<double>? _widthSig;

    private double _height = DefaultHeight;
    private Signal<double>? _heightSig;

    private bool _fillContainer;
    private Signal<bool>? _fillContainerSig;

    /// <summary>按绘制顺序叠加的曲线列表。</summary>
    public IReadOnlyList<ChartSeries>? Series
    {
        get => _seriesSig is not null ? _seriesSig.Value : _series;
        set
        {
            _seriesSig?.Value = value;
            _series = value;
        }
    }

    /// <summary>X 轴槽位数;曲线点数少于它时靠右对齐,右端即"现在"。</summary>
    public int Capacity
    {
        get => _capacitySig is not null ? _capacitySig.Value : _capacity;
        set
        {
            _capacitySig?.Value = value;
            _capacity = value;
        }
    }

    /// <summary>Y 轴上限;≤ 0 表示按当前全部曲线峰值自动取值并留 15% 余量。</summary>
    public double Maximum
    {
        get => _maximumSig is not null ? _maximumSig.Value : _maximum;
        set
        {
            _maximumSig?.Value = value;
            _maximum = value;
        }
    }

    /// <summary>水平网格的分格数(默认 4 格 = 3 条线);≤ 1 不画。</summary>
    public int GridRows
    {
        get => _gridRowsSig is not null ? _gridRowsSig.Value : _gridRows;
        set
        {
            _gridRowsSig?.Value = value;
            _gridRows = value;
        }
    }

    /// <summary>垂直网格的分格数(默认 6 格 = 5 条线);≤ 1 不画。</summary>
    public int GridColumns
    {
        get => _gridColumnsSig is not null ? _gridColumnsSig.Value : _gridColumns;
        set
        {
            _gridColumnsSig?.Value = value;
            _gridColumns = value;
        }
    }

    /// <summary>网格线颜色;未设时若 Arena 绑定了 <see cref="VelaThemeState" /> 则取 <c>BorderPrimary</c>。</summary>
    public ColorRgba? GridColor
    {
        get => _gridColorSig is not null ? _gridColorSig.Value : _gridColor;
        set
        {
            _gridColorSig?.Value = value;
            _gridColor = value;
        }
    }

    /// <summary>true = 以中线为零点上下镜像绘制(网络页的上下行)。</summary>
    public bool Mirrored
    {
        get => _mirroredSig is not null ? _mirroredSig.Value : _mirrored;
        set
        {
            _mirroredSig?.Value = value;
            _mirrored = value;
        }
    }

    /// <summary>中线颜色(仅 <see cref="Mirrored" /> 时绘制);未设时若 Arena 绑定了主题则取 <c>BorderSecondary</c>。</summary>
    public ColorRgba? MidlineColor
    {
        get => _midlineColorSig is not null ? _midlineColorSig.Value : _midlineColor;
        set
        {
            _midlineColorSig?.Value = value;
            _midlineColor = value;
        }
    }

    /// <summary>版本号:采样缓冲原地追加后自增以触发曲线路径重建。</summary>
    public int Revision
    {
        get => _revisionSig is not null ? _revisionSig.Value : _revision;
        set
        {
            _revisionSig?.Value = value;
            _revision = value;
        }
    }

    /// <summary>画布宽度(像素)。</summary>
    public double Width
    {
        get => _widthSig is not null ? _widthSig.Value : _width;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : DefaultWidth;
            _widthSig?.Value = safe;
            _width = safe;
        }
    }

    /// <summary>画布高度(像素)。</summary>
    public double Height
    {
        get => _heightSig is not null ? _heightSig.Value : _height;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : DefaultHeight;
            _heightSig?.Value = safe;
            _height = safe;
        }
    }

    /// <summary>
    /// 为 <see langword="true" /> 时铺满父容器(100% × 100%)并优先按实际布局框尺寸构建网格与曲线，
    /// 窗口缩放时避免固定像素宽高造成的裁切或留白。
    /// </summary>
    public bool FillContainer
    {
        get => _fillContainerSig is not null ? _fillContainerSig.Value : _fillContainer;
        set
        {
            _fillContainerSig?.Value = value;
            _fillContainer = value;
        }
    }

    /// <summary>
    /// 实际使用的 Y 轴上限:<see cref="Maximum" /> 为正时直接用它,否则取全部曲线峰值并留 15% 余量。
    /// </summary>
    public double EffectiveMaximum()
    {
        if (Maximum > 0d && double.IsFinite(Maximum))
        {
            return Maximum;
        }
        double max = 0d;
        IReadOnlyList<ChartSeries>? seriesList = Series;
        if (seriesList is not null)
        {
            for (int s = 0; s < seriesList.Count; s++)
            {
                IReadOnlyList<double>? values = seriesList[s]?.Values;
                if (values is not { Count: > 0 })
                {
                    continue;
                }
                for (int i = 0; i < values.Count; i++)
                {
                    double v = values[i];
                    if (double.IsFinite(v) && v > max)
                    {
                        max = v;
                    }
                }
            }
        }
        return max > 0d ? max * 1.15 : 1d;
    }

    /// <summary>根据当前配置与采样数据构建完整的矢量图层(网格 → 中线 → 各曲线面积与折线)。</summary>
    public NodeVectorPathSpec BuildVectorPathSpec(float width, float height, VelaThemeTokens? fallbackTheme = null)
    {
        if (width <= 1f || height <= 1f || !float.IsFinite(width) || !float.IsFinite(height))
        {
            return new NodeVectorPathSpec([]);
        }

        IReadOnlyList<ChartSeries>? seriesList = Series;
        var layers = new List<VectorPathLayer>((seriesList?.Count ?? 0) * 2 + 2);

        // 1. 水平 / 垂直网格线
        ColorRgba? gridColor = GridColor ?? fallbackTheme?.BorderPrimary;
        if (gridColor.HasValue && (GridRows > 1 || GridColumns > 1))
        {
            var gridBuilder = new VectorPathBuilder(Math.Max(8, (GridRows + GridColumns) * 2));
            for (int i = 1; i < GridRows; i++)
            {
                float y = MathF.Round(height * i / GridRows) + 0.5f;
                gridBuilder.MoveTo(0f, y).LineTo(width, y);
            }
            for (int i = 1; i < GridColumns; i++)
            {
                float x = MathF.Round(width * i / GridColumns) + 0.5f;
                gridBuilder.MoveTo(x, 0f).LineTo(x, height);
            }
            VectorPath gridPath = gridBuilder.Build();
            if (gridPath.VerbCount > 0)
            {
                layers.Add(new VectorPathLayer(
                    Path: gridPath,
                    ViewBoxWidth: width,
                    ViewBoxHeight: height,
                    FillRgba: 0u,
                    UseCurrentColorForFill: false,
                    StrokeRgba: gridColor.Value.Packed,
                    UseCurrentColorForStroke: false,
                    StrokeWidth: 1f,
                    StrokeCap: VectorStrokeCap.Butt,
                    StrokeJoin: VectorStrokeJoin.Miter));
            }
        }

        // 2. 镜像中线
        if (Mirrored)
        {
            ColorRgba? midColor = MidlineColor ?? fallbackTheme?.BorderSecondary;
            if (midColor.HasValue)
            {
                float midY = MathF.Round(height * 0.5f) + 0.5f;
                var midBuilder = new VectorPathBuilder(2);
                midBuilder.MoveTo(0f, midY).LineTo(width, midY);
                layers.Add(new VectorPathLayer(
                    Path: midBuilder.Build(),
                    ViewBoxWidth: width,
                    ViewBoxHeight: height,
                    FillRgba: 0u,
                    UseCurrentColorForFill: false,
                    StrokeRgba: midColor.Value.Packed,
                    UseCurrentColorForStroke: false,
                    StrokeWidth: 1f,
                    StrokeCap: VectorStrokeCap.Butt,
                    StrokeJoin: VectorStrokeJoin.Miter));
            }
        }

        // 3. 逐曲线叠加面积填充与折线
        if (seriesList is { Count: > 0 })
        {
            double max = EffectiveMaximum();
            if (max > 0d)
            {
                int capacity = Math.Max(2, Capacity);
                bool mirrored = Mirrored;
                float baseline = mirrored ? height * 0.5f : height;
                float span = mirrored ? height * 0.5f : height;
                float step = width / (capacity - 1);

                for (int s = 0; s < seriesList.Count; s++)
                {
                    ChartSeries? series = seriesList[s];
                    if (series?.Values is not { Count: > 1 } values)
                    {
                        continue;
                    }
                    int count = Math.Min(values.Count, capacity);
                    int skip = values.Count - count;
                    // 点数不足一屏时靠右对齐:新数据从右侧进入。
                    float left = width - ((count - 1) * step);
                    float direction = series.Mirror ? 1f : -1f;

                    if (series.Fill is { } fillColor)
                    {
                        var areaBuilder = new VectorPathBuilder(count + 3);
                        areaBuilder.MoveTo(left, baseline);
                        for (int i = 0; i < count; i++)
                        {
                            double raw = double.IsFinite(values[skip + i]) ? values[skip + i] : 0d;
                            float ratio = (float)Math.Clamp(raw / max, 0d, 1d);
                            areaBuilder.LineTo(left + (i * step), baseline + (direction * ratio * span));
                        }
                        areaBuilder.LineTo(left + ((count - 1) * step), baseline).Close();
                        layers.Add(new VectorPathLayer(
                            Path: areaBuilder.Build(),
                            ViewBoxWidth: width,
                            ViewBoxHeight: height,
                            FillRgba: fillColor.Packed,
                            UseCurrentColorForFill: false,
                            StrokeRgba: 0u,
                            UseCurrentColorForStroke: false,
                            StrokeWidth: 0f));
                    }

                    if (series.Stroke is { } strokeColor)
                    {
                        var lineBuilder = new VectorPathBuilder(count);
                        for (int i = 0; i < count; i++)
                        {
                            double raw = double.IsFinite(values[skip + i]) ? values[skip + i] : 0d;
                            float ratio = (float)Math.Clamp(raw / max, 0d, 1d);
                            float px = left + (i * step);
                            float py = baseline + (direction * ratio * span);
                            if (i == 0)
                            {
                                lineBuilder.MoveTo(px, py);
                            }
                            else
                            {
                                lineBuilder.LineTo(px, py);
                            }
                        }
                        float strokeW = double.IsFinite(series.StrokeThickness) && series.StrokeThickness > 0d
                            ? (float)series.StrokeThickness
                            : 1.5f;
                        layers.Add(new VectorPathLayer(
                            Path: lineBuilder.Build(),
                            ViewBoxWidth: width,
                            ViewBoxHeight: height,
                            FillRgba: 0u,
                            UseCurrentColorForFill: false,
                            StrokeRgba: strokeColor.Packed,
                            UseCurrentColorForStroke: false,
                            StrokeWidth: strokeW,
                            StrokeCap: VectorStrokeCap.Round,
                            StrokeJoin: VectorStrokeJoin.Round));
                    }
                }
            }
        }

        return new NodeVectorPathSpec(layers.ToArray());
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        NodeId node = ctx.CreateElement(ElementTag.Path, "TimeSeriesChart");

        disposables.Add(new ActionDisposable(ClearSignals));
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(node))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, node);
            }
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }
            _ = Revision;
            bool fill = FillContainer;
            float w = (float)Width;
            float h = (float)Height;
            if (fill)
            {
                StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration
                {
                    WidthLength = CssLength.Percent(100f),
                    HeightLength = CssLength.Percent(100f),
                });
                LayoutRect box = arena.GetBoxModel(node).BorderBox;
                if (box.Width > 1f) w = box.Width;
                if (box.Height > 1f) h = box.Height;
            }
            else
            {
                StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration
                {
                    Width = w,
                    Height = h,
                });
            }

            VelaThemeTokens? theme = VelaThemeState.TryGet(arena)?.Tokens.Value;
            NodeVectorPathSpec spec = BuildVectorPathSpec(w, h, theme);
            if (spec.Layers.Length > 0)
            {
                VectorPathTable.For(arena).Set(arena, node, spec);
            }
            else
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, node);
            }
        }, scheduler));

        return node;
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
        _seriesSig = new Signal<IReadOnlyList<ChartSeries>?>(_series, scheduler);
        _capacitySig = new Signal<int>(_capacity, scheduler);
        _maximumSig = new Signal<double>(_maximum, scheduler);
        _gridRowsSig = new Signal<int>(_gridRows, scheduler);
        _gridColumnsSig = new Signal<int>(_gridColumns, scheduler);
        _gridColorSig = new Signal<ColorRgba?>(_gridColor, scheduler);
        _mirroredSig = new Signal<bool>(_mirrored, scheduler);
        _midlineColorSig = new Signal<ColorRgba?>(_midlineColor, scheduler);
        _revisionSig = new Signal<int>(_revision, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
        _heightSig = new Signal<double>(_height, scheduler);
        _fillContainerSig = new Signal<bool>(_fillContainer, scheduler);
    }

    private void ClearSignals()
    {
        _seriesSig = null;
        _capacitySig = null;
        _maximumSig = null;
        _gridRowsSig = null;
        _gridColumnsSig = null;
        _gridColorSig = null;
        _mirroredSig = null;
        _midlineColorSig = null;
        _revisionSig = null;
        _widthSig = null;
        _heightSig = null;
        _fillContainerSig = null;
    }
}
