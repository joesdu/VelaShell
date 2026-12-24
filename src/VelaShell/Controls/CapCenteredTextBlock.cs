using VelaShell.Controls.Themes;
using VelaShell.Services;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 单行居中基线文本控件：通过 <see cref="TextBaselineAlignment.Middle" /> 把文字垂直居中在布局框中线，
/// 使状态栏等混排中英文的紧邻文字块始终落在同一条视觉中线上。
/// </summary>
public sealed class CapCenteredTextBlock : WowComponent
{
    private string _text = string.Empty;
    private Signal<string>? _textSig;

    private ColorRgba? _foreground;
    private Signal<ColorRgba?>? _foregroundSig;

    private float _fontSize = 11f;
    private Signal<float>? _fontSizeSig;

    private int _fontWeight = 400;
    private Signal<int>? _fontWeightSig;

    private string? _fontFamily;
    private Signal<string?>? _fontFamilySig;

    private TextAlignment _alignment = TextAlignment.Left;
    private Signal<TextAlignment>? _alignmentSig;

    private string? _className;
    private Signal<string?>? _classNameSig;

    private RenderFramePipeline? _pipeline;
    private Signal<RenderFramePipeline?>? _pipelineSig;

    /// <summary>显示的文本内容。</summary>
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

    /// <summary>文字前景色；为 null 时继承父级 CSS <c>color</c> 或主题主色。</summary>
    public ColorRgba? Foreground
    {
        get => _foregroundSig is not null ? _foregroundSig.Value : _foreground;
        set
        {
            if (_foregroundSig is not null) _foregroundSig.Value = value;
            _foreground = value;
        }
    }

    /// <summary>字号（像素），默认 11。</summary>
    public float FontSize
    {
        get => _fontSizeSig is not null ? _fontSizeSig.Value : _fontSize;
        set
        {
            float safe = float.IsFinite(value) && value > 0f ? value : 11f;
            if (_fontSizeSig is not null) _fontSizeSig.Value = safe;
            _fontSize = safe;
        }
    }

    /// <summary>字重（100..900），默认 400。</summary>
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

    /// <summary>字体族；为 null 时使用当前 <see cref="VelaThemeState.UiFontFamily" />。</summary>
    public string? FontFamily
    {
        get => _fontFamilySig is not null ? _fontFamilySig.Value : _fontFamily;
        set
        {
            if (_fontFamilySig is not null) _fontFamilySig.Value = value;
            _fontFamily = value;
        }
    }

    /// <summary>水平对齐方式。</summary>
    public TextAlignment Alignment
    {
        get => _alignmentSig is not null ? _alignmentSig.Value : _alignment;
        set
        {
            if (_alignmentSig is not null) _alignmentSig.Value = value;
            _alignment = value;
        }
    }

    /// <summary>可选附加到文本节点的空格分隔 CSS 类名。</summary>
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

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        InitializeSignals(scheduler);

        NodeId node = ctx.CreateElement(ElementTag.Text, "CapCenteredTextBlock");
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

            VelaThemeState? themeState = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
            string? family = FontFamily ?? themeState?.UiFontFamily.Value;
            float size = FontSize;
            int weight = FontWeight;
            ColorRgba? fg = Foreground;

            var decl = new StyleDeclaration
            {
                FontSize = size,
                FontWeight = weight,
            };
            if (!string.IsNullOrWhiteSpace(family))
            {
                decl.FontFamily = family;
            }
            if (fg.HasValue)
            {
                decl.Color = fg.Value;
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
                TextParagraphStyle style = new TextParagraphStyle
                {
                    FontWeight = weight,
                    FontFamily = family,
                    Alignment = Alignment,
                    BaselineAlignment = TextBaselineAlignment.Middle,
                    MaxLines = 1u,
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
        _foregroundSig = new Signal<ColorRgba?>(_foreground, scheduler);
        _fontSizeSig = new Signal<float>(_fontSize, scheduler);
        _fontWeightSig = new Signal<int>(_fontWeight, scheduler);
        _fontFamilySig = new Signal<string?>(_fontFamily, scheduler);
        _alignmentSig = new Signal<TextAlignment>(_alignment, scheduler);
        _classNameSig = new Signal<string?>(_className, scheduler);
        _pipelineSig = new Signal<RenderFramePipeline?>(_pipeline, scheduler);
    }

    private void ClearSignals()
    {
        _textSig = null;
        _foregroundSig = null;
        _fontSizeSig = null;
        _fontWeightSig = null;
        _fontFamilySig = null;
        _alignmentSig = null;
        _classNameSig = null;
        _pipelineSig = null;
    }
}
