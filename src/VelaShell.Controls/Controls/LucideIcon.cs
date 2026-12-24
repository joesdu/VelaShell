using VelaShell.Controls.Themes;
using WowUI.Core;
using WowUI.Lucide.Icons;
using WowUI.Lucide.Icons.Catalog;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 基于 WowUI <see cref="ElementTag.Path" /> + <see cref="VectorPathTable" /> 的矢量图标控件:
/// 默认按 lucide 24×24 视框 + 2px 圆头/圆角描边渲染;置了 <see cref="Fill" /> 则改为实心填充(品牌 / 插件图标);
/// 置了 <see cref="Glyph" />(或 <see cref="IconKey" /> 指向 <see cref="VelaTabLogos" />)则逐层绘制多色品牌 logo。
/// 同时兼容 <see cref="VelaIcons" /> 键名与 <see cref="WowUI.Lucide.Icons.LucideIconData" />。
/// </summary>
public class LucideIcon : WowComponent
{
    /// <summary>lucide 图标默认的原生视框边长(24×24)。</summary>
    public const double DefaultViewBoxSize = 24d;

    /// <summary>lucide 图标默认的描边线宽(2px / 24 视框)。</summary>
    public const double DefaultStrokeWidth = 2d;

    /// <summary>未显式指定尺寸时的默认边长(12px,与 DESIGN.md 一致)。</summary>
    public const double DefaultSize = 12d;

    private VectorPath? _data;
    private Signal<VectorPath?>? _dataSig;

    private string? _pathData;
    private Signal<string?>? _pathDataSig;
    private string? _cachedPathSource;
    private VectorPath? _cachedParsedPath;
    private VectorFillRule _cachedParsedFillRule = VectorFillRule.NonZero;

    private string? _iconKey;
    private Signal<string?>? _iconKeySig;

    private LucideIconData? _lucideData;
    private Signal<LucideIconData?>? _lucideDataSig;

    private ColorGlyph? _glyph;
    private Signal<ColorGlyph?>? _glyphSig;

    private ColorRgba? _foreground;
    private Signal<ColorRgba?>? _foregroundSig;

    private ColorRgba? _fill;
    private Signal<ColorRgba?>? _fillSig;

    private double _viewBoxSize = DefaultViewBoxSize;
    private Signal<double>? _viewBoxSizeSig;

    private double _strokeWidth = DefaultStrokeWidth;
    private Signal<double>? _strokeWidthSig;

    private double _size = DefaultSize;
    private Signal<double>? _sizeSig;

    private double? _width;
    private Signal<double?>? _widthSig;

    private double? _height;
    private Signal<double?>? _heightSig;

    private string? _className;
    private Signal<string?>? _classNameSig;

    private Action? _onClick;
    private Signal<Action?>? _onClickSig;

    /// <summary>要绘制的矢量路径几何(按 <see cref="ViewBoxSize" /> 缩放)。</summary>
    public VectorPath? Data
    {
        get => _dataSig is not null ? _dataSig.Value : _data;
        set
        {
            if (_dataSig is not null) _dataSig.Value = value;
            _data = value;
        }
    }

    /// <summary>SVG 路径文本(<c>d="..."</c>,兼容 <c>F0</c>/<c>F1</c> 前缀);未设 <see cref="Data" /> 时按需解析并缓存。</summary>
    public string? PathData
    {
        get => _pathDataSig is not null ? _pathDataSig.Value : _pathData;
        set
        {
            if (_pathDataSig is not null) _pathDataSig.Value = value;
            _pathData = value;
        }
    }

    /// <summary>
    /// 图标键名:支持 <see cref="VelaIcons" />(<c>"Icon.terminal"</c> / <c>"terminal"</c>)、
    /// <see cref="VelaTabLogos" />(<c>"Icon.logo-ubuntu"</c> / <c>"logo-ubuntu"</c>)及
    /// <see cref="LucideIconCatalog" /> 全部 lucide 名称。
    /// </summary>
    public string? IconKey
    {
        get => _iconKeySig is not null ? _iconKeySig.Value : _iconKey;
        set
        {
            if (_iconKeySig is not null) _iconKeySig.Value = value;
            _iconKey = value;
        }
    }

    /// <summary>直接引用 <c>WowUI.Lucide.Icons</c> 的强类型图标数据(零目录查找,原生 AOT 可裁剪)。</summary>
    public LucideIconData? LucideData
    {
        get => _lucideDataSig is not null ? _lucideDataSig.Value : _lucideData;
        set
        {
            if (_lucideDataSig is not null) _lucideDataSig.Value = value;
            _lucideData = value;
        }
    }

    /// <summary>
    /// 多色图形(品牌 / 系统 logo)。置了它就只画它:各层用自己的颜色,没给颜色的层用 <see cref="Foreground" /> 或继承 CSS <c>color</c>。
    /// </summary>
    public ColorGlyph? Glyph
    {
        get => _glyphSig is not null ? _glyphSig.Value : _glyph;
        set
        {
            if (_glyphSig is not null) _glyphSig.Value = value;
            _glyph = value;
        }
    }

    /// <summary>描边颜色(也是多色 logo 无色图层的回退色);为 <c>null</c> 时继承父级 CSS <c>color</c>。</summary>
    public ColorRgba? Foreground
    {
        get => _foregroundSig is not null ? _foregroundSig.Value : _foreground;
        set
        {
            if (_foregroundSig is not null) _foregroundSig.Value = value;
            _foreground = value;
        }
    }

    /// <summary>填充颜色;非空时改为实心填充而不描边(插件实心品牌图标与 <c>Icon.xorg</c> 用)。</summary>
    public ColorRgba? Fill
    {
        get => _fillSig is not null ? _fillSig.Value : _fill;
        set
        {
            if (_fillSig is not null) _fillSig.Value = value;
            _fill = value;
        }
    }

    /// <summary>几何数据的原生视图框边长,默认 24(非正数或非有限值自动回退到 24)。</summary>
    public double ViewBoxSize
    {
        get => _viewBoxSizeSig is not null ? _viewBoxSizeSig.Value : _viewBoxSize;
        set
        {
            if (_viewBoxSizeSig is not null) _viewBoxSizeSig.Value = value;
            _viewBoxSize = value;
        }
    }

    /// <summary>描边线宽(按 24×24 视框计,默认 2)。</summary>
    public double StrokeWidth
    {
        get => _strokeWidthSig is not null ? _strokeWidthSig.Value : _strokeWidth;
        set
        {
            if (_strokeWidthSig is not null) _strokeWidthSig.Value = value;
            _strokeWidth = value;
        }
    }

    /// <summary>未设 <see cref="Width" />/<see cref="Height" /> 时的默认正方形边长(默认 12)。</summary>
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

    /// <summary>可选附加到矢量节点的空格分隔 CSS 类名。</summary>
    public string? ClassName
    {
        get => _classNameSig is not null ? _classNameSig.Value : _className;
        set
        {
            if (_classNameSig is not null) _classNameSig.Value = value;
            _className = value;
        }
    }

    /// <summary>可选点击回调。</summary>
    public Action? OnClick
    {
        get => _onClickSig is not null ? _onClickSig.Value : _onClick;
        set
        {
            if (_onClickSig is not null) _onClickSig.Value = value;
            _onClick = value;
        }
    }

    /// <summary>按当前属性解析实际渲染用的 <see cref="NodeVectorPathSpec" />;无可绘制内容时返回 null。</summary>
    public NodeVectorPathSpec? ResolveVectorPathSpec()
    {
        ResolveDimensions(out float width, out float height);
        ColorRgba? foreground = Foreground;
        ColorRgba? fill = Fill;
        float viewBox = ResolveSafeViewBox(ViewBoxSize);
        float strokeWidth = ResolveSafeStrokeWidth(StrokeWidth);

        if (Glyph is { } explicitGlyph)
        {
            NodeVectorPathSpec glyphSpec = explicitGlyph.ToVectorPathSpec(foreground, width, height);
            return glyphSpec.Layers.Length > 0 ? glyphSpec : null;
        }

        if (Data is { VerbCount: > 0 } explicitPath)
        {
            return BuildSinglePathSpec(explicitPath, viewBox, width, height, foreground, fill, strokeWidth, VectorFillRule.NonZero);
        }

        string? pathData = PathData;
        if (!string.IsNullOrWhiteSpace(pathData))
        {
            VectorPath parsed = GetOrParsePathData(pathData, out VectorFillRule fillRule);
            return parsed.VerbCount > 0
                ? BuildSinglePathSpec(parsed, viewBox, width, height, foreground, fill, strokeWidth, fillRule)
                : null;
        }

        if (LucideData is { } lucide)
        {
            return BuildLucideDataSpec(lucide, width, height, foreground, fill, strokeWidth);
        }

        string? key = IconKey;
        if (!string.IsNullOrWhiteSpace(key))
        {
            if (VelaTabLogos.TryGet(key, out ColorGlyph? tabLogo))
            {
                NodeVectorPathSpec logoSpec = tabLogo.ToVectorPathSpec(foreground, width, height);
                return logoSpec.Layers.Length > 0 ? logoSpec : null;
            }

            if (VelaIcons.TryGetVectorPath(key, out VectorPath? builtIn) && builtIn.VerbCount > 0)
            {
                if (VelaIcons.IsFilledIcon(key))
                {
                    ColorRgba? solidFill = fill ?? foreground;
                    return BuildFilledPathSpec(builtIn, viewBox, width, height, solidFill, VectorFillRule.NonZero);
                }
                return BuildSinglePathSpec(builtIn, viewBox, width, height, foreground, fill, strokeWidth, VectorFillRule.NonZero);
            }

            string? shortName = VelaIcons.StripKeyPrefix(key);
            if (shortName is not null && LucideIconCatalog.TryGet(shortName, out LucideIconData? catalogIcon))
            {
                return BuildLucideDataSpec(catalogIcon, width, height, foreground, fill, strokeWidth);
            }
        }

        return null;
    }

    /// <summary>解析当前控件的有效渲染宽高(像素)。</summary>
    public void ResolveDimensions(out float width, out float height)
    {
        double? w = Width;
        double? h = Height;
        double fallback = double.IsFinite(Size) && Size >= 0d ? Size : DefaultSize;
        bool hasW = w.HasValue && double.IsFinite(w.Value) && w.Value >= 0d;
        bool hasH = h.HasValue && double.IsFinite(h.Value) && h.Value >= 0d;

        if (hasW && hasH)
        {
            width = (float)w!.Value;
            height = (float)h!.Value;
        }
        else if (hasW)
        {
            width = (float)w!.Value;
            height = width;
        }
        else if (hasH)
        {
            height = (float)h!.Value;
            width = height;
        }
        else
        {
            width = (float)fallback;
            height = (float)fallback;
        }
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        string debugName = !string.IsNullOrWhiteSpace(_iconKey) ? $"LucideIcon:{_iconKey}" : "LucideIcon";
        NodeId node = ctx.CreateElement(ElementTag.Path, debugName);

        // 先登记信号与矢量表清理(LIFO:析构时先停 Effect 再清空状态)。
        disposables.Add(new ActionDisposable(ClearSignals));
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(node))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, node);
            }
        }));

        // 响应式尺寸与前景色。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }
            ResolveDimensions(out float w, out float h);
            var decl = new StyleDeclaration
            {
                Width = w,
                Height = h,
            };
            ColorRgba? fg = Foreground;
            if (fg.HasValue)
            {
                decl.Color = fg.Value;
            }
            StyleResolver.SetInlineStyle(arena, node, decl);
        }, scheduler));

        // 响应式矢量路径同步。
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }
            NodeVectorPathSpec? spec = ResolveVectorPathSpec();
            if (spec is { Layers.Length: > 0 })
            {
                VectorPathTable.For(arena).Set(arena, node, spec);
            }
            else
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, node);
            }
        }, scheduler));

        // 响应式 CSS 类名同步。
        ushort[]? prevClasses = null;
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }
            if (prevClasses is not null)
            {
                for (int i = 0; i < prevClasses.Length; i++)
                {
                    arena.ToggleClass(node, prevClasses[i], false);
                }
                prevClasses = null;
            }
            string? cls = ClassName;
            if (string.IsNullOrWhiteSpace(cls))
            {
                return;
            }
            string[] parts = cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return;
            }
            prevClasses = new ushort[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                ushort atom = CssAtomRegistry.Intern(parts[i]);
                prevClasses[i] = atom;
                arena.ToggleClass(node, atom, true);
            }
        }, scheduler));

        // 响应式点击事件绑定。
        Action<RoutedEvent> clickHandler = _ => _onClick?.Invoke();
        bool clickAttached = false;
        disposables.Add(new ActionDisposable(() =>
        {
            if (clickAttached && arena.IsAlive(node))
            {
                arena.RemoveEventListener(node, EventKind.Click, clickHandler);
                clickAttached = false;
            }
        }));
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }
            bool hasClick = OnClick is not null;
            if (hasClick && !clickAttached)
            {
                arena.AddEventListener(node, EventKind.Click, clickHandler);
                clickAttached = true;
            }
            else if (!hasClick && clickAttached)
            {
                arena.RemoveEventListener(node, EventKind.Click, clickHandler);
                clickAttached = false;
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

    private VectorPath GetOrParsePathData(string pathData, out VectorFillRule fillRule)
    {
        if (string.Equals(_cachedPathSource, pathData, StringComparison.Ordinal) && _cachedParsedPath is not null)
        {
            fillRule = _cachedParsedFillRule;
            return _cachedParsedPath;
        }
        VectorPath parsed = VelaIcons.ParseSvgPath(pathData, out fillRule);
        _cachedPathSource = pathData;
        _cachedParsedPath = parsed;
        _cachedParsedFillRule = fillRule;
        return parsed;
    }

    private static NodeVectorPathSpec BuildSinglePathSpec(
        VectorPath path,
        float viewBoxSize,
        float targetWidth,
        float targetHeight,
        ColorRgba? foreground,
        ColorRgba? fill,
        float strokeWidth,
        VectorFillRule fillRule)
    {
        if (fill.HasValue)
        {
            // 置了 Fill 就只填充不描边(实心品牌图标)。
            return BuildFilledPathSpec(path, viewBoxSize, targetWidth, targetHeight, fill, fillRule);
        }

        ComputeFittedSquareViewBox(viewBoxSize, targetWidth, targetHeight, out float fittedW, out float fittedH, out float offsetX, out float offsetY);
        bool useCurrentColor = !foreground.HasValue;
        uint strokeRgba = foreground?.Packed ?? 0u;

        return new NodeVectorPathSpec(new VectorPathLayer(
            Path: path,
            ViewBoxWidth: fittedW,
            ViewBoxHeight: fittedH,
            FillRgba: 0u,
            UseCurrentColorForFill: false,
            StrokeRgba: strokeRgba,
            UseCurrentColorForStroke: useCurrentColor,
            StrokeWidth: strokeWidth,
            FillRule: fillRule,
            StrokeCap: VectorStrokeCap.Round,
            StrokeJoin: VectorStrokeJoin.Round,
            ViewBoxX: offsetX,
            ViewBoxY: offsetY));
    }

    private static NodeVectorPathSpec BuildFilledPathSpec(
        VectorPath path,
        float viewBoxSize,
        float targetWidth,
        float targetHeight,
        ColorRgba? fill,
        VectorFillRule fillRule)
    {
        ComputeFittedSquareViewBox(viewBoxSize, targetWidth, targetHeight, out float fittedW, out float fittedH, out float offsetX, out float offsetY);
        bool useCurrentColor = !fill.HasValue;
        uint fillRgba = fill?.Packed ?? 0u;

        return new NodeVectorPathSpec(new VectorPathLayer(
            Path: path,
            ViewBoxWidth: fittedW,
            ViewBoxHeight: fittedH,
            FillRgba: fillRgba,
            UseCurrentColorForFill: useCurrentColor,
            StrokeRgba: 0u,
            UseCurrentColorForStroke: false,
            StrokeWidth: 0f,
            FillRule: fillRule,
            ViewBoxX: offsetX,
            ViewBoxY: offsetY));
    }

    private static NodeVectorPathSpec? BuildLucideDataSpec(
        LucideIconData lucide,
        float targetWidth,
        float targetHeight,
        ColorRgba? foreground,
        ColorRgba? fill,
        float strokeWidth)
    {
        if (fill.HasValue)
        {
            VectorPath path = lucide.StrokePath;
            return path.VerbCount > 0
                ? BuildFilledPathSpec(path, LucideIconData.ViewBoxSize, targetWidth, targetHeight, fill, VectorFillRule.NonZero)
                : null;
        }

        NodeVectorPathSpec spec = lucide.BuildSpec(
            strokeWidth: strokeWidth,
            strokeColor: foreground,
            fillColor: null,
            strokeCap: VectorStrokeCap.Round,
            strokeJoin: VectorStrokeJoin.Round);
        return spec.Layers.Length > 0 ? spec : null;
    }

    private static void ComputeFittedSquareViewBox(
        float box,
        float targetWidth,
        float targetHeight,
        out float fittedW,
        out float fittedH,
        out float offsetX,
        out float offsetY)
    {
        if (targetWidth > 0f && targetHeight > 0f && MathF.Abs(targetWidth - targetHeight) > 0.01f)
        {
            float aspect = targetWidth / targetHeight;
            if (aspect >= 1f)
            {
                fittedH = box;
                fittedW = box * aspect;
            }
            else
            {
                fittedW = box;
                fittedH = box / aspect;
            }
            offsetX = -(fittedW - box) * 0.5f;
            offsetY = -(fittedH - box) * 0.5f;
            return;
        }
        fittedW = box;
        fittedH = box;
        offsetX = 0f;
        offsetY = 0f;
    }

    private static float ResolveSafeViewBox(double value) =>
        value is > 0d and < double.PositiveInfinity ? (float)value : (float)DefaultViewBoxSize;

    private static float ResolveSafeStrokeWidth(double value) =>
        double.IsFinite(value) && value >= 0d ? (float)value : (float)DefaultStrokeWidth;

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _dataSig = new Signal<VectorPath?>(_data, scheduler);
        _pathDataSig = new Signal<string?>(_pathData, scheduler);
        _iconKeySig = new Signal<string?>(_iconKey, scheduler);
        _lucideDataSig = new Signal<LucideIconData?>(_lucideData, scheduler);
        _glyphSig = new Signal<ColorGlyph?>(_glyph, scheduler);
        _foregroundSig = new Signal<ColorRgba?>(_foreground, scheduler);
        _fillSig = new Signal<ColorRgba?>(_fill, scheduler);
        _viewBoxSizeSig = new Signal<double>(_viewBoxSize, scheduler);
        _strokeWidthSig = new Signal<double>(_strokeWidth, scheduler);
        _sizeSig = new Signal<double>(_size, scheduler);
        _widthSig = new Signal<double?>(_width, scheduler);
        _heightSig = new Signal<double?>(_height, scheduler);
        _classNameSig = new Signal<string?>(_className, scheduler);
        _onClickSig = new Signal<Action?>(_onClick, scheduler);
    }

    private void ClearSignals()
    {
        _dataSig = null;
        _pathDataSig = null;
        _iconKeySig = null;
        _lucideDataSig = null;
        _glyphSig = null;
        _foregroundSig = null;
        _fillSig = null;
        _viewBoxSizeSig = null;
        _strokeWidthSig = null;
        _sizeSig = null;
        _widthSig = null;
        _heightSig = null;
        _classNameSig = null;
        _onClickSig = null;
    }
}
