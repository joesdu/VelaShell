using VelaShell.Controls.Themes;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 带子串匹配高亮的文本控件：利用 <see cref="TextParagraphStyle" /> + <see cref="TextSpanRun" />
/// 将命中的字符区间以加粗及强调色（可选高亮底色）内联渲染，供命令面板等搜索列表标出命中文字。
/// </summary>
public sealed class HighlightTextBlock : WowComponent
{
    private string _text = string.Empty;
    private Signal<string>? _textSig;

    private IReadOnlyList<(int Start, int Length)>? _highlights;
    private Signal<IReadOnlyList<(int Start, int Length)>?>? _highlightsSig;

    private ColorRgba? _foreground;
    private Signal<ColorRgba?>? _foregroundSig;

    private ColorRgba? _highlightColor;
    private Signal<ColorRgba?>? _highlightColorSig;

    private ColorRgba? _highlightBackground;
    private Signal<ColorRgba?>? _highlightBackgroundSig;

    private float _fontSize = 12f;
    private Signal<float>? _fontSizeSig;

    private int _fontWeight = 400;
    private Signal<int>? _fontWeightSig;

    private string? _fontFamily;
    private Signal<string?>? _fontFamilySig;

    private uint _maxLines = 1u;
    private Signal<uint>? _maxLinesSig;

    private string? _ellipsis = "…";
    private Signal<string?>? _ellipsisSig;

    private string? _className;
    private Signal<string?>? _classNameSig;

    private RenderFramePipeline? _pipeline;
    private Signal<RenderFramePipeline?>? _pipelineSig;

    /// <summary>完整显示文本。</summary>
    public string Text
    {
        get => _textSig is not null ? _textSig.Value : _text;
        set
        {
            string safe = value ?? string.Empty;
            if (_textSig is not null) _textSig.Value = safe;
            _text = safe;
        }
    }

    /// <summary>需要高亮的字符区间（起始下标、长度）。</summary>
    public IReadOnlyList<(int Start, int Length)>? Highlights
    {
        get => _highlightsSig is not null ? _highlightsSig.Value : _highlights;
        set
        {
            if (_highlightsSig is not null) _highlightsSig.Value = value;
            _highlights = value;
        }
    }

    /// <summary>普通文字前景色；为 null 时使用当前主题 <see cref="VelaThemeTokens.TextPrimary" />。</summary>
    public ColorRgba? Foreground
    {
        get => _foregroundSig is not null ? _foregroundSig.Value : _foreground;
        set
        {
            if (_foregroundSig is not null) _foregroundSig.Value = value;
            _foreground = value;
        }
    }

    /// <summary>命中区间的前景色；为 null 时使用当前主题 <see cref="VelaThemeTokens.Accent" />。</summary>
    public ColorRgba? HighlightColor
    {
        get => _highlightColorSig is not null ? _highlightColorSig.Value : _highlightColor;
        set
        {
            if (_highlightColorSig is not null) _highlightColorSig.Value = value;
            _highlightColor = value;
        }
    }

    /// <summary><see cref="HighlightColor" /> 的兼容别名。</summary>
    public ColorRgba? HighlightBrush
    {
        get => HighlightColor;
        set => HighlightColor = value;
    }

    /// <summary>可选命中区间的背景高亮色。</summary>
    public ColorRgba? HighlightBackground
    {
        get => _highlightBackgroundSig is not null ? _highlightBackgroundSig.Value : _highlightBackground;
        set
        {
            if (_highlightBackgroundSig is not null) _highlightBackgroundSig.Value = value;
            _highlightBackground = value;
        }
    }

    /// <summary>字号（像素），默认 12。</summary>
    public float FontSize
    {
        get => _fontSizeSig is not null ? _fontSizeSig.Value : _fontSize;
        set
        {
            float safe = float.IsFinite(value) && value > 0f ? value : 12f;
            if (_fontSizeSig is not null) _fontSizeSig.Value = safe;
            _fontSize = safe;
        }
    }

    /// <summary>常规文字字重，默认 400。</summary>
    public int FontWeight
    {
        get => _fontWeightSig is not null ? _fontWeightSig.Value : _fontWeight;
        set
        {
            int safe = value > 0 ? value : 400;
            if (_fontWeightSig is not null) _fontWeightSig.Value = safe;
            _fontWeight = safe;
        }
    }

    /// <summary>字体族；为 null 时取当前主题界面字体。</summary>
    public string? FontFamily
    {
        get => _fontFamilySig is not null ? _fontFamilySig.Value : _fontFamily;
        set
        {
            if (_fontFamilySig is not null) _fontFamilySig.Value = value;
            _fontFamily = value;
        }
    }

    /// <summary>最大行数（0 表示不限，默认 1）。</summary>
    public uint MaxLines
    {
        get => _maxLinesSig is not null ? _maxLinesSig.Value : _maxLines;
        set
        {
            if (_maxLinesSig is not null) _maxLinesSig.Value = value;
            _maxLines = value;
        }
    }

    /// <summary>超出最大行时的省略符（默认 <c>"…"</c>）。</summary>
    public string? Ellipsis
    {
        get => _ellipsisSig is not null ? _ellipsisSig.Value : _ellipsis;
        set
        {
            if (_ellipsisSig is not null) _ellipsisSig.Value = value;
            _ellipsis = value;
        }
    }

    /// <summary>可选附加到文本节点的 CSS 类名。</summary>
    public string? ClassName
    {
        get => _classNameSig is not null ? _classNameSig.Value : _className;
        set
        {
            if (_classNameSig is not null) _classNameSig.Value = value;
            _className = value;
        }
    }

    /// <summary>可选渲染管线；省略时回退至 <see cref="VelaUiHost.MainPipeline" />。</summary>
    public RenderFramePipeline? Pipeline
    {
        get => _pipelineSig is not null ? _pipelineSig.Value : _pipeline;
        set
        {
            if (_pipelineSig is not null) _pipelineSig.Value = value;
            _pipeline = value;
        }
    }

    /// <summary>
    /// 将文本与命中区间拆分为零重叠的 <see cref="TextSpanRun" /> 列表（越界/重叠区间自动跳过）。
    /// </summary>
    public static IReadOnlyList<TextSpanRun> BuildSpans(
        string text,
        IReadOnlyList<(int Start, int Length)>? highlights,
        uint normalRgba,
        uint highlightRgba,
        uint highlightBgRgba = 0u,
        int normalWeight = 400,
        int highlightWeight = 700)
    {
        if (string.IsNullOrEmpty(text) || highlights is not { Count: > 0 })
        {
            return [];
        }

        (int Start, int Length)[] sorted = new (int Start, int Length)[highlights.Count];
        for (int i = 0; i < highlights.Count; i++)
        {
            sorted[i] = highlights[i];
        }
        Array.Sort(sorted, static (a, b) => a.Start.CompareTo(b.Start));

        var runs = new List<TextSpanRun>(sorted.Length * 2 + 1);
        int cursor = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            (int start, int length) = sorted[i];
            if (start < cursor || start >= text.Length || length <= 0)
            {
                continue;
            }
            int end = Math.Min(start + length, text.Length);
            if (start > cursor)
            {
                runs.Add(new TextSpanRun(
                    Text: text[cursor..start],
                    ColorRgba: normalRgba,
                    FontWeight: normalWeight));
            }
            runs.Add(new TextSpanRun(
                Text: text[start..end],
                ColorRgba: highlightRgba,
                FontWeight: highlightWeight,
                BackgroundRgba: highlightBgRgba));
            cursor = end;
        }
        if (cursor < text.Length)
        {
            runs.Add(new TextSpanRun(
                Text: text[cursor..],
                ColorRgba: normalRgba,
                FontWeight: normalWeight));
        }
        return runs;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        NodeId node = ctx.CreateElement(ElementTag.Text, "HighlightTextBlock");
        RenderFramePipeline? attachedPipeline = null;

        disposables.Add(new ActionDisposable(ClearSignals));
        disposables.Add(new ActionDisposable(() =>
        {
            if (attachedPipeline is not null)
            {
                attachedPipeline.SetNodeTextStyle(node, null);
                attachedPipeline = null;
            }
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(node))
            {
                return;
            }

            string text = Text;
            arena.SetText(node, text);

            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
            VelaThemeState? themeState = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
            ColorRgba normalColor = Foreground ?? tokens.TextPrimary;
            ColorRgba hlColor = HighlightColor ?? tokens.Accent;
            uint hlBg = HighlightBackground?.Packed ?? 0u;
            string? family = FontFamily ?? themeState?.UiFontFamily.Value;
            float size = FontSize;
            int weight = FontWeight;

            var decl = new StyleDeclaration
            {
                FontSize = size,
                FontWeight = weight,
                Color = normalColor,
            };
            if (!string.IsNullOrWhiteSpace(family))
            {
                decl.FontFamily = family;
            }
            StyleResolver.SetInlineStyle(arena, node, decl);

            RenderFramePipeline? pipeline = Pipeline ?? VelaUiHost.MainPipeline;
            if (attachedPipeline is not null && !ReferenceEquals(attachedPipeline, pipeline))
            {
                attachedPipeline.SetNodeTextStyle(node, null);
                attachedPipeline = null;
            }

            if (pipeline is not null)
            {
                IReadOnlyList<TextSpanRun> spans = BuildSpans(
                    text,
                    Highlights,
                    normalColor.Packed,
                    hlColor.Packed,
                    hlBg,
                    normalWeight: weight);

                TextParagraphStyle style = new TextParagraphStyle
                {
                    FontWeight = weight,
                    FontFamily = family,
                    MaxLines = MaxLines,
                    Ellipsis = Ellipsis,
                    Spans = spans.Count > 0 ? spans : null,
                }.CreateImmutableSnapshot();
                pipeline.SetNodeTextStyle(node, style);
                attachedPipeline = pipeline;
            }
        }, scheduler));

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
        _textSig = new Signal<string>(_text, scheduler);
        _highlightsSig = new Signal<IReadOnlyList<(int Start, int Length)>?>(_highlights, scheduler);
        _foregroundSig = new Signal<ColorRgba?>(_foreground, scheduler);
        _highlightColorSig = new Signal<ColorRgba?>(_highlightColor, scheduler);
        _highlightBackgroundSig = new Signal<ColorRgba?>(_highlightBackground, scheduler);
        _fontSizeSig = new Signal<float>(_fontSize, scheduler);
        _fontWeightSig = new Signal<int>(_fontWeight, scheduler);
        _fontFamilySig = new Signal<string?>(_fontFamily, scheduler);
        _maxLinesSig = new Signal<uint>(_maxLines, scheduler);
        _ellipsisSig = new Signal<string?>(_ellipsis, scheduler);
        _classNameSig = new Signal<string?>(_className, scheduler);
        _pipelineSig = new Signal<RenderFramePipeline?>(_pipeline, scheduler);
    }

    private void ClearSignals()
    {
        _textSig = null;
        _highlightsSig = null;
        _foregroundSig = null;
        _highlightColorSig = null;
        _highlightBackgroundSig = null;
        _fontSizeSig = null;
        _fontWeightSig = null;
        _fontFamilySig = null;
        _maxLinesSig = null;
        _ellipsisSig = null;
        _classNameSig = null;
        _pipelineSig = null;
    }
}
