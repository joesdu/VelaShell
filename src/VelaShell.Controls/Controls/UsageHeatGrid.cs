using System.Globalization;
using VelaShell.Controls.Themes;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>逻辑处理器网格的呈现方式。</summary>
public enum CoreGridMode
{
    /// <summary>热力图:一格一色,核心数多时唯一读得过来的形态。</summary>
    HeatMap,

    /// <summary>迷你折线:每格一条该核心的 60 秒趋势(核心数少时更有信息量)。</summary>
    Sparkline,
}

/// <summary>
/// 逻辑处理器网格:一格一个核心,支持热力图与迷你折线两种呈现。
/// 所有格子的色块、迷你折线、面积填充、选中描边与标注底片批量合并为少量 <see cref="VectorPathLayer" />,
/// 避免 128 核以上逐格建控件造成卡顿;文字标签节点按容量池化复用,刷新时零节点重建。
/// </summary>
public sealed class UsageHeatGrid : WowComponent
{
    /// <summary>默认宽度(像素)。</summary>
    public const double DefaultWidth = 480d;

    private const float CellCornerRadius = 3f;
    private const float Kappa = 0.55228475f;

    /// <summary>一次布局计算的结果:列数、行数与单元格尺寸。</summary>
    public readonly record struct CellLayout(int Columns, int Rows, double CellWidth, double CellHeight);

    private IReadOnlyList<double>? _values;
    private Signal<IReadOnlyList<double>?>? _valuesSig;

    private CoreGridMode _mode = CoreGridMode.HeatMap;
    private Signal<CoreGridMode>? _modeSig;

    private IReadOnlyList<IReadOnlyList<double>>? _histories;
    private Signal<IReadOnlyList<IReadOnlyList<double>>?>? _historiesSig;

    private IReadOnlyList<string>? _labels;
    private Signal<IReadOnlyList<string>?>? _labelsSig;

    private ColorRgba? _lineColor;
    private Signal<ColorRgba?>? _lineColorSig;

    private ColorRgba? _areaColor;
    private Signal<ColorRgba?>? _areaColorSig;

    private ColorRgba? _cellBackground;
    private Signal<ColorRgba?>? _cellBackgroundSig;

    private ColorRgba? _labelBackground;
    private Signal<ColorRgba?>? _labelBackgroundSig;

    private int _revision;
    private Signal<int>? _revisionSig;

    private int _columns;
    private Signal<int>? _columnsSig;

    private double _minCellHeight = 34d;
    private Signal<double>? _minCellHeightSig;

    private double _maxCellHeight = 120d;
    private Signal<double>? _maxCellHeightSig;

    private double _viewportHeight;
    private Signal<double>? _viewportHeightSig;

    private double _minCellWidth = 52d;
    private Signal<double>? _minCellWidthSig;

    private double _maxCellWidth = 320d;
    private Signal<double>? _maxCellWidthSig;

    private double _cellGap = 4d;
    private Signal<double>? _cellGapSig;

    private string _labelPrefix = "CPU";
    private Signal<string>? _labelPrefixSig;

    private int _selectedIndex = -1;
    private Signal<int>? _selectedIndexSig;

    private ColorRgba? _selectionColor;
    private Signal<ColorRgba?>? _selectionColorSig;

    private ColorRgba? _labelColor;
    private Signal<ColorRgba?>? _labelColorSig;

    private ColorRgba? _level1Color;
    private Signal<ColorRgba?>? _level1ColorSig;

    private ColorRgba? _level2Color;
    private Signal<ColorRgba?>? _level2ColorSig;

    private ColorRgba? _level3Color;
    private Signal<ColorRgba?>? _level3ColorSig;

    private ColorRgba? _level4Color;
    private Signal<ColorRgba?>? _level4ColorSig;

    private ColorRgba? _level5Color;
    private Signal<ColorRgba?>? _level5ColorSig;

    private string? _fontFamily;
    private Signal<string?>? _fontFamilySig;

    private double _width = DefaultWidth;
    private Signal<double>? _widthSig;

    private readonly List<NodeId> _labelNodes = [];
    private readonly List<NodeId> _valueNodes = [];
    private NodeArena? _mountedArena;

    /// <summary>绘制网格色块与迷你折线的矢量画布节点。</summary>
    public NodeId CanvasNode { get; private set; } = NodeId.None;

    /// <summary>承载核心读数与标签文本的叠加层节点。</summary>
    public NodeId OverlayNode { get; private set; } = NodeId.None;

    /// <summary>最近一次布局算出的列数(测试与排障用)。</summary>
    public int EffectiveColumns { get; private set; }

    /// <summary>最近一次布局算出的单元格尺寸(宽, 高)。</summary>
    public (double Width, double Height) EffectiveCellSize { get; private set; }

    /// <summary>最近一次布局算出的整体内容高度。</summary>
    public double EffectiveHeight { get; private set; }

    /// <summary>点选核心导致 <see cref="SelectedIndex" /> 改变时触发。</summary>
    public event EventHandler<int>? SelectionChanged;

    /// <summary>各核心占用率(0–100)。</summary>
    public IReadOnlyList<double>? Values
    {
        get => _valuesSig is not null ? _valuesSig.Value : _values;
        set
        {
            if (_valuesSig is not null) _valuesSig.Value = value;
            _values = value;
        }
    }

    /// <summary>呈现方式(热力图 / 迷你折线)。</summary>
    public CoreGridMode Mode
    {
        get => _modeSig is not null ? _modeSig.Value : _mode;
        set
        {
            if (_modeSig is not null) _modeSig.Value = value;
            _mode = value;
        }
    }

    /// <summary>各核心的历史序列,与 <see cref="Values" /> 同序;迷你折线模式下使用。</summary>
    public IReadOnlyList<IReadOnlyList<double>>? Histories
    {
        get => _historiesSig is not null ? _historiesSig.Value : _histories;
        set
        {
            if (_historiesSig is not null) _historiesSig.Value = value;
            _histories = value;
        }
    }

    /// <summary>各格标签,与 <see cref="Values" /> 同序;为空时用 <see cref="LabelPrefix" /> + 下标。</summary>
    public IReadOnlyList<string>? Labels
    {
        get => _labelsSig is not null ? _labelsSig.Value : _labels;
        set
        {
            if (_labelsSig is not null) _labelsSig.Value = value;
            _labels = value;
        }
    }

    /// <summary>迷你折线的线色。</summary>
    public ColorRgba? LineColor
    {
        get => _lineColorSig is not null ? _lineColorSig.Value : _lineColor;
        set
        {
            if (_lineColorSig is not null) _lineColorSig.Value = value;
            _lineColor = value;
        }
    }

    /// <summary>迷你折线的面积填充色。</summary>
    public ColorRgba? AreaColor
    {
        get => _areaColorSig is not null ? _areaColorSig.Value : _areaColor;
        set
        {
            if (_areaColorSig is not null) _areaColorSig.Value = value;
            _areaColor = value;
        }
    }

    /// <summary>迷你折线模式下的单元格底色。</summary>
    public ColorRgba? CellBackground
    {
        get => _cellBackgroundSig is not null ? _cellBackgroundSig.Value : _cellBackground;
        set
        {
            if (_cellBackgroundSig is not null) _cellBackgroundSig.Value = value;
            _cellBackground = value;
        }
    }

    /// <summary>迷你折线模式下压在曲线上的文字底片色。</summary>
    public ColorRgba? LabelBackground
    {
        get => _labelBackgroundSig is not null ? _labelBackgroundSig.Value : _labelBackground;
        set
        {
            if (_labelBackgroundSig is not null) _labelBackgroundSig.Value = value;
            _labelBackground = value;
        }
    }

    /// <summary>版本号:数据原地更新后自增以触发重绘。</summary>
    public int Revision
    {
        get => _revisionSig is not null ? _revisionSig.Value : _revision;
        set
        {
            if (_revisionSig is not null) _revisionSig.Value = value;
            _revision = value;
        }
    }

    /// <summary>列数;≤ 0 表示按可用宽度与 <see cref="MinCellWidth" /> 自动决定。</summary>
    public int Columns
    {
        get => _columnsSig is not null ? _columnsSig.Value : _columns;
        set
        {
            if (_columnsSig is not null) _columnsSig.Value = value;
            _columns = value;
        }
    }

    /// <summary>单元格最小高度。</summary>
    public double MinCellHeight
    {
        get => _minCellHeightSig is not null ? _minCellHeightSig.Value : _minCellHeight;
        set
        {
            if (_minCellHeightSig is not null) _minCellHeightSig.Value = value;
            _minCellHeight = value;
        }
    }

    /// <summary>单元格最大高度。</summary>
    public double MaxCellHeight
    {
        get => _maxCellHeightSig is not null ? _maxCellHeightSig.Value : _maxCellHeight;
        set
        {
            if (_maxCellHeightSig is not null) _maxCellHeightSig.Value = value;
            _maxCellHeight = value;
        }
    }

    /// <summary>外层视口高度(用于核心较少时自适应拉高格子铺满容器)。</summary>
    public double ViewportHeight
    {
        get => _viewportHeightSig is not null ? _viewportHeightSig.Value : _viewportHeight;
        set
        {
            if (_viewportHeightSig is not null) _viewportHeightSig.Value = value;
            _viewportHeight = value;
        }
    }

    /// <summary>单元格最小宽度,决定自动列数上限。</summary>
    public double MinCellWidth
    {
        get => _minCellWidthSig is not null ? _minCellWidthSig.Value : _minCellWidth;
        set
        {
            if (_minCellWidthSig is not null) _minCellWidthSig.Value = value;
            _minCellWidth = value;
        }
    }

    /// <summary>单元格最大宽度。</summary>
    public double MaxCellWidth
    {
        get => _maxCellWidthSig is not null ? _maxCellWidthSig.Value : _maxCellWidth;
        set
        {
            if (_maxCellWidthSig is not null) _maxCellWidthSig.Value = value;
            _maxCellWidth = value;
        }
    }

    /// <summary>单元格间距。</summary>
    public double CellGap
    {
        get => _cellGapSig is not null ? _cellGapSig.Value : _cellGap;
        set
        {
            if (_cellGapSig is not null) _cellGapSig.Value = value;
            _cellGap = value;
        }
    }

    /// <summary>核心号前缀(默认 <c>"CPU"</c>)。</summary>
    public string LabelPrefix
    {
        get => _labelPrefixSig is not null ? _labelPrefixSig.Value : _labelPrefix;
        set
        {
            string safe = value ?? string.Empty;
            if (_labelPrefixSig is not null) _labelPrefixSig.Value = safe;
            _labelPrefix = safe;
        }
    }

    /// <summary>当前选中的核心下标;-1 = 未选中。</summary>
    public int SelectedIndex
    {
        get => _selectedIndexSig is not null ? _selectedIndexSig.Value : _selectedIndex;
        set
        {
            bool changed = value != _selectedIndex;
            if (_selectedIndexSig is not null) _selectedIndexSig.Value = value;
            _selectedIndex = value;
            if (changed) SelectionChanged?.Invoke(this, value);
        }
    }

    /// <summary>选中格的描边色。</summary>
    public ColorRgba? SelectionColor
    {
        get => _selectionColorSig is not null ? _selectionColorSig.Value : _selectionColor;
        set
        {
            if (_selectionColorSig is not null) _selectionColorSig.Value = value;
            _selectionColor = value;
        }
    }

    /// <summary>核心号与百分比文字颜色。</summary>
    public ColorRgba? LabelColor
    {
        get => _labelColorSig is not null ? _labelColorSig.Value : _labelColor;
        set
        {
            if (_labelColorSig is not null) _labelColorSig.Value = value;
            _labelColor = value;
        }
    }

    /// <summary>色阶第 1 级(&lt;10%)。</summary>
    public ColorRgba? Level1Color
    {
        get => _level1ColorSig is not null ? _level1ColorSig.Value : _level1Color;
        set
        {
            if (_level1ColorSig is not null) _level1ColorSig.Value = value;
            _level1Color = value;
        }
    }

    /// <summary>色阶第 2 级(10–30%)。</summary>
    public ColorRgba? Level2Color
    {
        get => _level2ColorSig is not null ? _level2ColorSig.Value : _level2Color;
        set
        {
            if (_level2ColorSig is not null) _level2ColorSig.Value = value;
            _level2Color = value;
        }
    }

    /// <summary>色阶第 3 级(30–60%)。</summary>
    public ColorRgba? Level3Color
    {
        get => _level3ColorSig is not null ? _level3ColorSig.Value : _level3Color;
        set
        {
            if (_level3ColorSig is not null) _level3ColorSig.Value = value;
            _level3Color = value;
        }
    }

    /// <summary>色阶第 4 级(60–85%)。</summary>
    public ColorRgba? Level4Color
    {
        get => _level4ColorSig is not null ? _level4ColorSig.Value : _level4Color;
        set
        {
            if (_level4ColorSig is not null) _level4ColorSig.Value = value;
            _level4Color = value;
        }
    }

    /// <summary>色阶第 5 级(&gt;=85%)。</summary>
    public ColorRgba? Level5Color
    {
        get => _level5ColorSig is not null ? _level5ColorSig.Value : _level5Color;
        set
        {
            if (_level5ColorSig is not null) _level5ColorSig.Value = value;
            _level5Color = value;
        }
    }

    /// <summary>字体族(与界面字体设置一致,为空时跟随环境主题的等宽字体)。</summary>
    public string? FontFamily
    {
        get => _fontFamilySig is not null ? _fontFamilySig.Value : _fontFamily;
        set
        {
            if (_fontFamilySig is not null) _fontFamilySig.Value = value;
            _fontFamily = value;
        }
    }

    /// <summary>容器可用宽度(像素)。</summary>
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

    /// <summary>
    /// 按给定宽度与核心数计算最佳网格排布:在不低于最小尺寸的前提下让单个格子面积最大,
    /// 并轻微偏好接近 2:1 的宽高比;全都放不下时退回最密排布 + 最小格高。
    /// </summary>
    public CellLayout ResolveLayout(double width, int count)
    {
        if (count <= 0)
        {
            EffectiveColumns = 0;
            EffectiveCellSize = (0d, 0d);
            EffectiveHeight = 0d;
            return default;
        }

        double gap = Math.Max(0d, CellGap);
        double minWidth = Math.Max(8d, MinCellWidth);
        int maxColumns = Columns > 0
            ? Math.Min(Columns, count)
            : Math.Clamp((int)Math.Floor((width + gap) / (minWidth + gap)), 1, count);
        double viewport = ViewportHeight;

        CellLayout best = default;
        double bestScore = -1d;
        for (int columns = 1; columns <= maxColumns; columns++)
        {
            if (Columns > 0 && columns != maxColumns)
            {
                continue;
            }
            int rows = (int)Math.Ceiling(count / (double)columns);
            double cellWidth = (width - ((columns - 1) * gap)) / columns;
            if (cellWidth < minWidth)
            {
                continue;
            }
            cellWidth = Math.Min(cellWidth, MaxCellWidth > 0d ? MaxCellWidth : cellWidth);

            double cellHeight = MinCellHeight;
            if (viewport > 0d)
            {
                cellHeight = (viewport - ((rows - 1) * gap)) / rows;
                if (cellHeight < MinCellHeight)
                {
                    continue;
                }
                cellHeight = Math.Min(cellHeight, MaxCellHeight > 0d ? MaxCellHeight : cellHeight);
            }
            double aspectPenalty = 1d / (1d + (Math.Abs((cellWidth / cellHeight) - 2d) * 0.15));
            double score = cellWidth * cellHeight * aspectPenalty;
            if (score > bestScore * 1.0001 || (score >= bestScore * 0.9999 && columns > best.Columns))
            {
                bestScore = Math.Max(bestScore, score);
                best = new CellLayout(columns, rows, cellWidth, cellHeight);
            }
        }

        if (bestScore < 0d)
        {
            int fallbackRows = (int)Math.Ceiling(count / (double)maxColumns);
            double fallbackWidth = Math.Max(1d, (width - ((maxColumns - 1) * gap)) / maxColumns);
            best = new CellLayout(
                maxColumns,
                fallbackRows,
                Math.Min(fallbackWidth, MaxCellWidth > 0d ? MaxCellWidth : fallbackWidth),
                MinCellHeight);
        }

        double contentHeight = (best.Rows * best.CellHeight) + ((best.Rows - 1) * gap);
        EffectiveColumns = best.Columns;
        EffectiveCellSize = (best.CellWidth, best.CellHeight);
        EffectiveHeight = Math.Max(contentHeight, viewport);
        return best;
    }

    /// <summary>按局部坐标命中测试单元格索引;未命中时返回 -1。</summary>
    public int HitTestCell(double localX, double localY, double containerWidth, double containerHeight)
    {
        int count = Values?.Count ?? 0;
        if (count == 0 || containerWidth <= 0d || containerHeight <= 0d)
        {
            return -1;
        }
        CellLayout layout = ResolveLayout(containerWidth, count);
        if (layout.CellWidth <= 0d || layout.CellHeight <= 0d || layout.Columns <= 0)
        {
            return -1;
        }
        double gap = Math.Max(0d, CellGap);
        (double offsetX, double offsetY) = ComputeGridOffset(layout, gap, containerWidth, containerHeight);
        double px = localX - offsetX;
        double py = localY - offsetY;
        if (px < 0d || py < 0d)
        {
            return -1;
        }
        int column = (int)(px / (layout.CellWidth + gap));
        int row = (int)(py / (layout.CellHeight + gap));
        if (column >= layout.Columns || row >= layout.Rows)
        {
            return -1;
        }
        int index = (row * layout.Columns) + column;
        return index >= 0 && index < count ? index : -1;
    }

    /// <summary>按占用率(0–100)映射 5 级热力色。</summary>
    public ColorRgba? ResolveLevelColor(double value, VelaThemeTokens? fallbackTheme = null) =>
        value switch
        {
            < 10d => Level1Color ?? fallbackTheme?.Heat1,
            < 30d => Level2Color ?? fallbackTheme?.Heat2,
            < 60d => Level3Color ?? fallbackTheme?.Heat3,
            < 85d => Level4Color ?? fallbackTheme?.Heat4,
            _ => Level5Color ?? fallbackTheme?.Heat5,
        };

    /// <summary>批量构建全部核心单元格、迷你折线与选中框的矢量图层。</summary>
    public NodeVectorPathSpec BuildVectorPathSpec(float width, float height, VelaThemeTokens? fallbackTheme = null)
    {
        IReadOnlyList<double>? values = Values;
        if (values is not { Count: > 0 } || width <= 1f || height <= 1f)
        {
            return new NodeVectorPathSpec([]);
        }

        int count = values.Count;
        CellLayout layout = ResolveLayout(width, count);
        if (layout.CellWidth <= 1d || layout.CellHeight <= 1d)
        {
            return new NodeVectorPathSpec([]);
        }

        double gap = Math.Max(0d, CellGap);
        (double offsetX, double offsetY) = ComputeGridOffset(layout, gap, width, height);
        bool sparkline = Mode == CoreGridMode.Sparkline;
        var layers = new List<VectorPathLayer>(10);

        if (sparkline)
        {
            // 1. 迷你折线模式:全部单元格底色合批为一个路径层
            ColorRgba? cellBg = CellBackground ?? fallbackTheme?.BgSurface;
            if (cellBg.HasValue)
            {
                var bgBuilder = new VectorPathBuilder(count * 8);
                for (int i = 0; i < count; i++)
                {
                    (float x, float y) = CellOrigin(i, layout, gap, offsetX, offsetY);
                    AppendRoundedRect(bgBuilder, x, y, (float)layout.CellWidth, (float)layout.CellHeight, CellCornerRadius);
                }
                layers.Add(CreateFillLayer(bgBuilder.Build(), width, height, cellBg.Value));
            }

            // 2. 迷你折线面积 + 折线合批
            IReadOnlyList<IReadOnlyList<double>>? histories = Histories;
            ColorRgba? areaColor = AreaColor ?? fallbackTheme?.ShellCyanDim;
            ColorRgba? lineColor = LineColor ?? fallbackTheme?.ShellCyan;
            if (histories is not null && (areaColor.HasValue || lineColor.HasValue))
            {
                var areaBuilder = areaColor.HasValue ? new VectorPathBuilder(count * 16) : null;
                var lineBuilder = lineColor.HasValue ? new VectorPathBuilder(count * 16) : null;

                for (int i = 0; i < count && i < histories.Count; i++)
                {
                    IReadOnlyList<double>? history = histories[i];
                    if (history is not { Count: >= 2 })
                    {
                        continue;
                    }
                    (float rx, float ry) = CellOrigin(i, layout, gap, offsetX, offsetY);
                    float rw = (float)layout.CellWidth;
                    float rh = (float)layout.CellHeight;
                    float bottom = ry + rh;
                    float step = rw / (history.Count - 1);

                    areaBuilder?.MoveTo(rx, bottom);
                    for (int k = 0; k < history.Count; k++)
                    {
                        double sample = double.IsFinite(history[k]) ? Math.Clamp(history[k], 0d, 100d) : 0d;
                        float px = rx + (k * step);
                        float py = bottom - (float)(sample / 100d * rh);
                        if (k == 0)
                        {
                            lineBuilder?.MoveTo(px, py);
                        }
                        else
                        {
                            lineBuilder?.LineTo(px, py);
                        }
                        areaBuilder?.LineTo(px, py);
                    }
                    areaBuilder?.LineTo(rx + rw, bottom).Close();
                }

                if (areaBuilder is not null && areaColor.HasValue)
                {
                    VectorPath areaPath = areaBuilder.Build();
                    if (areaPath.VerbCount > 0)
                    {
                        layers.Add(CreateFillLayer(areaPath, width, height, areaColor.Value));
                    }
                }
                if (lineBuilder is not null && lineColor.HasValue)
                {
                    VectorPath linePath = lineBuilder.Build();
                    if (linePath.VerbCount > 0)
                    {
                        layers.Add(new VectorPathLayer(
                            Path: linePath,
                            ViewBoxWidth: width,
                            ViewBoxHeight: height,
                            FillRgba: 0u,
                            UseCurrentColorForFill: false,
                            StrokeRgba: lineColor.Value.Packed,
                            UseCurrentColorForStroke: false,
                            StrokeWidth: 1.2f,
                            StrokeCap: VectorStrokeCap.Butt,
                            StrokeJoin: VectorStrokeJoin.Round));
                    }
                }
            }
        }
        else
        {
            // 热力图模式:按 5 级色阶分桶,最多 5 次 GPU DrawPath 画完全部核心!
            var levelBuilders = new VectorPathBuilder[5];
            var levelColors = new ColorRgba?[]
            {
                Level1Color ?? fallbackTheme?.Heat1,
                Level2Color ?? fallbackTheme?.Heat2,
                Level3Color ?? fallbackTheme?.Heat3,
                Level4Color ?? fallbackTheme?.Heat4,
                Level5Color ?? fallbackTheme?.Heat5,
            };

            for (int i = 0; i < count; i++)
            {
                double val = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0d, 100d) : 0d;
                int bucket = val switch
                {
                    < 10d => 0,
                    < 30d => 1,
                    < 60d => 2,
                    < 85d => 3,
                    _ => 4,
                };
                if (!levelColors[bucket].HasValue)
                {
                    continue;
                }
                levelBuilders[bucket] ??= new VectorPathBuilder(Math.Max(16, count * 2));
                (float x, float y) = CellOrigin(i, layout, gap, offsetX, offsetY);
                AppendRoundedRect(levelBuilders[bucket], x, y, (float)layout.CellWidth, (float)layout.CellHeight, CellCornerRadius);
            }

            for (int b = 0; b < 5; b++)
            {
                if (levelBuilders[b] is null || !levelColors[b].HasValue)
                {
                    continue;
                }
                VectorPath path = levelBuilders[b].Build();
                if (path.VerbCount > 0)
                {
                    layers.Add(CreateFillLayer(path, width, height, levelColors[b]!.Value));
                }
            }
        }

        // 3. 选中格描边
        int selected = SelectedIndex;
        ColorRgba? selColor = SelectionColor ?? fallbackTheme?.Accent;
        if (selected >= 0 && selected < count && selColor.HasValue)
        {
            (float sx, float sy) = CellOrigin(selected, layout, gap, offsetX, offsetY);
            var selBuilder = new VectorPathBuilder(12);
            AppendRoundedRect(
                selBuilder,
                sx + 0.5f,
                sy + 0.5f,
                MathF.Max(1f, (float)layout.CellWidth - 1f),
                MathF.Max(1f, (float)layout.CellHeight - 1f),
                CellCornerRadius);
            layers.Add(new VectorPathLayer(
                Path: selBuilder.Build(),
                ViewBoxWidth: width,
                ViewBoxHeight: height,
                FillRgba: 0u,
                UseCurrentColorForFill: false,
                StrokeRgba: selColor.Value.Packed,
                UseCurrentColorForStroke: false,
                StrokeWidth: 1f,
                StrokeCap: VectorStrokeCap.Round,
                StrokeJoin: VectorStrokeJoin.Round));
        }

        return new NodeVectorPathSpec(layers.ToArray());
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "UsageHeatGrid");
        NodeId canvas = ctx.CreateElement(ElementTag.Path, "UsageHeatGrid.Canvas");
        NodeId overlay = ctx.CreateElement(ElementTag.Div, "UsageHeatGrid.Labels");

        ctx.AttachChild(root, canvas);
        ctx.AttachChild(root, overlay);

        CanvasNode = canvas;
        OverlayNode = overlay;

        arena.SetBoundaries(canvas, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(overlay, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;

        ConfigureAbsoluteFill(arena, canvas);
        ConfigureAbsoluteFill(arena, overlay);

        disposables.Add(new ActionDisposable(() =>
        {
            _mountedArena = null;
            _labelNodes.Clear();
            _valueNodes.Clear();
            CanvasNode = NodeId.None;
            OverlayNode = NodeId.None;
            ClearSignals();
        }));
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(canvas))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, canvas);
            }
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root) || !arena.IsAlive(canvas) || !arena.IsAlive(overlay))
            {
                return;
            }
            _ = Revision;
            IReadOnlyList<double>? values = Values;
            int count = values?.Count ?? 0;
            float w = (float)Width;
            CellLayout layout = ResolveLayout(w, count);
            float h = (float)EffectiveHeight;

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = w, Height = h });
            StyleResolver.SetInlineStyle(arena, canvas, new StyleDeclaration { Width = w, Height = h });
            StyleResolver.SetInlineStyle(arena, overlay, new StyleDeclaration { Width = w, Height = h });

            VelaThemeState? themeState = VelaThemeState.TryGet(arena);
            VelaThemeTokens? theme = themeState?.Tokens.Value;
            NodeVectorPathSpec spec = BuildVectorPathSpec(w, h, theme);
            if (spec.Layers.Length > 0)
            {
                VectorPathTable.For(arena).Set(arena, canvas, spec);
            }
            else
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, canvas);
            }

            SyncOverlayLabels(arena, overlay, values, layout, w, h, themeState, theme);
        }, scheduler));

        Action<RoutedEvent> onDown = HandlePointerDown;
        arena.AddEventListener(root, EventKind.PointerDown, onDown);
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(root))
            {
                arena.RemoveEventListener(root, EventKind.PointerDown, onDown);
            }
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

    private void SyncOverlayLabels(
        NodeArena arena,
        NodeId overlay,
        IReadOnlyList<double>? values,
        CellLayout layout,
        float width,
        float height,
        VelaThemeState? themeState,
        VelaThemeTokens? theme)
    {
        int count = values?.Count ?? 0;
        bool sparkline = Mode == CoreGridMode.Sparkline;
        bool showValue = count > 0 && layout.CellWidth >= 28d;
        bool showIndex = showValue && (sparkline || (layout.CellWidth >= 44d && layout.CellHeight >= 30d));

        int visibleValues = showValue ? count : 0;
        int visibleLabels = showIndex ? count : 0;
        EnsurePoolSize(arena, overlay, _valueNodes, visibleValues, "UsageHeatGrid.Value");
        EnsurePoolSize(arena, overlay, _labelNodes, visibleLabels, "UsageHeatGrid.Label");

        if (!showValue || values is null)
        {
            return;
        }

        double gap = Math.Max(0d, CellGap);
        (double offsetX, double offsetY) = ComputeGridOffset(layout, gap, width, height);
        float valueFontSize = sparkline
            ? 9f
            : (float)Math.Clamp(Math.Min(layout.CellWidth * 0.22, layout.CellHeight * 0.26), 11d, 26d);
        float labelFontSize = sparkline
            ? 8f
            : (float)Math.Clamp(valueFontSize * 0.72, 8d, 15d);
        ColorRgba? textColor = LabelColor ?? theme?.TextPrimary;
        ColorRgba? backdropColor = sparkline ? (LabelBackground ?? theme?.ChartLabelBg) : null;
        string? fontFamily = FontFamily ?? themeState?.UiMonoFontFamily.Value;
        IReadOnlyList<string>? customLabels = Labels;
        string prefix = LabelPrefix;

        for (int i = 0; i < count; i++)
        {
            (float cx, float cy) = CellOrigin(i, layout, gap, offsetX, offsetY);
            float cw = (float)layout.CellWidth;
            float ch = (float)layout.CellHeight;
            double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0d, 100d) : 0d;

            NodeId valNode = _valueNodes[i];
            arena.SetText(valNode, v.ToString("F0", CultureInfo.InvariantCulture) + "%");
            ref ExtendedLayoutStyle vExt = ref LayoutStyleTable.Edit(arena, valNode);
            vExt.Position = PositionType.Absolute;
            if (sparkline)
            {
                vExt.InsetLeft = LayoutLength.Auto;
                vExt.InsetTop = LayoutLength.Auto;
                vExt.InsetRight = LayoutLength.Px(MathF.Max(0f, width - (cx + cw) + 3f));
                vExt.InsetBottom = LayoutLength.Px(MathF.Max(0f, height - (cy + ch) + 2f));
            }
            else
            {
                vExt.InsetRight = LayoutLength.Auto;
                vExt.InsetBottom = LayoutLength.Auto;
                vExt.InsetLeft = LayoutLength.Px(cx + 2f);
                vExt.InsetTop = LayoutLength.Px(showIndex ? cy + (ch * 0.5f) - 1f : cy + ((ch - valueFontSize) * 0.5f));
            }
            var valDecl = new StyleDeclaration
            {
                FontSize = valueFontSize,
                FontFamily = fontFamily,
            };
            if (textColor.HasValue) valDecl.Color = textColor.Value;
            if (backdropColor.HasValue)
            {
                valDecl.Background = backdropColor.Value;
                valDecl.BorderRadius = 3f;
                valDecl.Padding = EdgeInsets.Symmetric(1f, 3f);
            }
            StyleResolver.SetInlineStyle(arena, valNode, valDecl);

            if (showIndex)
            {
                string labelText = customLabels is not null && i < customLabels.Count
                    ? customLabels[i]
                    : prefix + i.ToString(CultureInfo.InvariantCulture);
                NodeId lblNode = _labelNodes[i];
                arena.SetText(lblNode, labelText);
                ref ExtendedLayoutStyle lExt = ref LayoutStyleTable.Edit(arena, lblNode);
                lExt.Position = PositionType.Absolute;
                lExt.InsetRight = LayoutLength.Auto;
                lExt.InsetBottom = LayoutLength.Auto;
                if (sparkline)
                {
                    lExt.InsetLeft = LayoutLength.Px(cx + 3f);
                    lExt.InsetTop = LayoutLength.Px(cy + 2f);
                }
                else
                {
                    lExt.InsetLeft = LayoutLength.Px(cx + 2f);
                    lExt.InsetTop = LayoutLength.Px(MathF.Max(cy + 1f, cy + (ch * 0.5f) - labelFontSize - 2f));
                }
                var lblDecl = new StyleDeclaration
                {
                    FontSize = labelFontSize,
                    FontFamily = fontFamily,
                };
                if (textColor.HasValue) lblDecl.Color = textColor.Value;
                if (backdropColor.HasValue)
                {
                    lblDecl.Background = backdropColor.Value;
                    lblDecl.BorderRadius = 3f;
                    lblDecl.Padding = EdgeInsets.Symmetric(1f, 3f);
                }
                StyleResolver.SetInlineStyle(arena, lblNode, lblDecl);
            }
        }
    }

    private static void EnsurePoolSize(NodeArena arena, NodeId parent, List<NodeId> pool, int targetCount, string debugName)
    {
        while (pool.Count > targetCount)
        {
            int last = pool.Count - 1;
            NodeId node = pool[last];
            pool.RemoveAt(last);
            if (arena.IsAlive(node))
            {
                arena.DestroySubtree(node);
            }
        }
        while (pool.Count < targetCount)
        {
            NodeId node = arena.CreateNode(ElementTag.Text, debugName);
            arena.SetBoundaries(node, NodeBoundaryFlags.IgnoreHitTest);
            arena.AppendChild(parent, node);
            pool.Add(node);
        }
    }

    private void HandlePointerDown(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || _mountedArena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }
        LayoutRect box = OverlayPositioner.ComputeNodeViewportRect(arena, RootNode);
        double w = box.Width > 0f ? box.Width : Width;
        double h = box.Height > 0f ? box.Height : EffectiveHeight;
        int hit = HitTestCell(evt.PointerX - box.X, evt.PointerY - box.Y, w, h);
        if (hit >= 0)
        {
            SelectedIndex = SelectedIndex == hit ? -1 : hit;
            evt.StopPropagation();
        }
    }

    private static (double OffsetX, double OffsetY) ComputeGridOffset(
        CellLayout layout,
        double gap,
        double containerWidth,
        double containerHeight)
    {
        double gridWidth = (layout.Columns * layout.CellWidth) + ((layout.Columns - 1) * gap);
        double gridHeight = (layout.Rows * layout.CellHeight) + ((layout.Rows - 1) * gap);
        return (Math.Max(0d, (containerWidth - gridWidth) * 0.5),
                Math.Max(0d, (containerHeight - gridHeight) * 0.5));
    }

    private static (float X, float Y) CellOrigin(int index, CellLayout layout, double gap, double offsetX, double offsetY)
    {
        int row = index / layout.Columns;
        int col = index % layout.Columns;
        return ((float)(offsetX + (col * (layout.CellWidth + gap))),
                (float)(offsetY + (row * (layout.CellHeight + gap))));
    }

    private static VectorPathLayer CreateFillLayer(VectorPath path, float viewBoxW, float viewBoxH, ColorRgba fill) =>
        new(
            Path: path,
            ViewBoxWidth: viewBoxW,
            ViewBoxHeight: viewBoxH,
            FillRgba: fill.Packed,
            UseCurrentColorForFill: false,
            StrokeRgba: 0u,
            UseCurrentColorForStroke: false,
            StrokeWidth: 0f);

    private static void AppendRoundedRect(VectorPathBuilder builder, float x, float y, float width, float height, float radius)
    {
        if (width <= 0.01f || height <= 0.01f)
        {
            return;
        }
        float r = Math.Clamp(radius, 0f, MathF.Min(width, height) * 0.5f);
        float x2 = x + width;
        float y2 = y + height;
        if (r <= 0.05f)
        {
            builder.MoveTo(x, y).LineTo(x2, y).LineTo(x2, y2).LineTo(x, y2).Close();
            return;
        }
        float k = r * Kappa;
        builder.MoveTo(x + r, y)
            .LineTo(x2 - r, y)
            .CubicTo(x2 - r + k, y, x2, y + r - k, x2, y + r)
            .LineTo(x2, y2 - r)
            .CubicTo(x2, y2 - r + k, x2 - r + k, y2, x2 - r, y2)
            .LineTo(x + r, y2)
            .CubicTo(x + r - k, y2, x, y2 - r + k, x, y2 - r)
            .LineTo(x, y + r)
            .CubicTo(x, y + r - k, x + r - k, y, x + r, y)
            .Close();
    }

    private static void ConfigureAbsoluteFill(NodeArena arena, NodeId node)
    {
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, node);
        ext.Position = PositionType.Absolute;
        ext.SetInset(LayoutLength.Px(0f));
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _valuesSig = new Signal<IReadOnlyList<double>?>(_values, scheduler);
        _modeSig = new Signal<CoreGridMode>(_mode, scheduler);
        _historiesSig = new Signal<IReadOnlyList<IReadOnlyList<double>>?>(_histories, scheduler);
        _labelsSig = new Signal<IReadOnlyList<string>?>(_labels, scheduler);
        _lineColorSig = new Signal<ColorRgba?>(_lineColor, scheduler);
        _areaColorSig = new Signal<ColorRgba?>(_areaColor, scheduler);
        _cellBackgroundSig = new Signal<ColorRgba?>(_cellBackground, scheduler);
        _labelBackgroundSig = new Signal<ColorRgba?>(_labelBackground, scheduler);
        _revisionSig = new Signal<int>(_revision, scheduler);
        _columnsSig = new Signal<int>(_columns, scheduler);
        _minCellHeightSig = new Signal<double>(_minCellHeight, scheduler);
        _maxCellHeightSig = new Signal<double>(_maxCellHeight, scheduler);
        _viewportHeightSig = new Signal<double>(_viewportHeight, scheduler);
        _minCellWidthSig = new Signal<double>(_minCellWidth, scheduler);
        _maxCellWidthSig = new Signal<double>(_maxCellWidth, scheduler);
        _cellGapSig = new Signal<double>(_cellGap, scheduler);
        _labelPrefixSig = new Signal<string>(_labelPrefix, scheduler);
        _selectedIndexSig = new Signal<int>(_selectedIndex, scheduler);
        _selectionColorSig = new Signal<ColorRgba?>(_selectionColor, scheduler);
        _labelColorSig = new Signal<ColorRgba?>(_labelColor, scheduler);
        _level1ColorSig = new Signal<ColorRgba?>(_level1Color, scheduler);
        _level2ColorSig = new Signal<ColorRgba?>(_level2Color, scheduler);
        _level3ColorSig = new Signal<ColorRgba?>(_level3Color, scheduler);
        _level4ColorSig = new Signal<ColorRgba?>(_level4Color, scheduler);
        _level5ColorSig = new Signal<ColorRgba?>(_level5Color, scheduler);
        _fontFamilySig = new Signal<string?>(_fontFamily, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
    }

    private void ClearSignals()
    {
        _valuesSig = null;
        _modeSig = null;
        _historiesSig = null;
        _labelsSig = null;
        _lineColorSig = null;
        _areaColorSig = null;
        _cellBackgroundSig = null;
        _labelBackgroundSig = null;
        _revisionSig = null;
        _columnsSig = null;
        _minCellHeightSig = null;
        _maxCellHeightSig = null;
        _viewportHeightSig = null;
        _minCellWidthSig = null;
        _maxCellWidthSig = null;
        _cellGapSig = null;
        _labelPrefixSig = null;
        _selectedIndexSig = null;
        _selectionColorSig = null;
        _labelColorSig = null;
        _level1ColorSig = null;
        _level2ColorSig = null;
        _level3ColorSig = null;
        _level4ColorSig = null;
        _level5ColorSig = null;
        _fontFamilySig = null;
        _widthSig = null;
    }
}
