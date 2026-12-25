using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.LiveMarkdown;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Live Markdown renderer used for chat messages, including partial streaming documents.
/// Delegates layout measurement, persistent node styling, and unordered bullet alignment directly to
/// <see cref="MarkdownRenderer"/> (WowUI 0.1.12+) while mapping VelaShell's <see cref="ArcGlobalToken"/>
/// palette onto <see cref="MarkdownTheme"/>.
/// </summary>
public sealed partial class ChatProse
{
    private const float ProseLineHeight = 1.45f;
    private const string DefaultMonoFont = "Cascadia Mono, Consolas, monospace";

    private readonly ObservableStringBuilder _builder = new();
    private readonly MarkdownRenderer _renderer = new();
    private ArcGlobalToken _palette;
    private bool _hasPalette;
    private string _renderedContent = string.Empty;
    private IDisposable? _themeSub;

    internal MarkdownRenderer Renderer => _renderer;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _renderer.MarkdownBuilder = _builder;
        _renderer.CopyingToClipboard += HandleCopyingToClipboard;
        ctx.MountChild(_renderer, rootNode, ref disposables);

        RenderFramePipeline? pipeline = NodeImageBinding.TryGetPipeline(ctx.Arena);
        _renderer.AttachRenderPipeline(pipeline);
        disposables.Add(new ActionDisposable(() =>
        {
            _renderer.CopyingToClipboard -= HandleCopyingToClipboard;
            _renderer.AttachRenderPipeline(null);
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        SyncContent();
    }

    public override void OnParametersUpdated()
    {
        base.OnParametersUpdated();
        SyncContent();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _themeSub?.Dispose();
            _themeSub = null;
        }
        base.Dispose(disposing);
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
    {
        _palette = ResolveArcToken(in theme, config, out uint hash);
        _hasPalette = true;
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in _palette, cache, hash);
        _renderer.ApplyTheme(arena, in theme, cache);
        ApplyMarkdownSkin(in theme);
    }

    private void HandleCopyingToClipboard(object? sender, CodeBlockCopyEventArgs e)
    {
        if (OnCopyCode is { } copy && !string.IsNullOrEmpty(e.Text))
        {
            copy(e.Text);
            e.Handled = true;
        }
    }

    private void ApplyMarkdownSkin(in ResolvedTheme theme)
    {
        if (!_hasPalette) return;
        MarkdownTheme baseTheme = MarkdownTheme.FromResolvedTheme(theme);
        ColorRgba inlineBg = _palette.IsDark ? _palette.Surface : _palette.SurfaceMuted;
        _renderer.Theme = baseTheme with
        {
            IsDark = _palette.IsDark,
            Foreground = _palette.Foreground,
            MutedForeground = _palette.TextSecondary,
            LinkColor = _palette.Accent,
            LinkHoverColor = _palette.AccentStrong,
            InlineCodeBackground = inlineBg,
            InlineCodeForeground = _palette.Accent,
            InlineCodeBorder = _palette.Border,
            QuoteBarColor = _palette.Accent,
            QuoteBackground = _palette.SurfaceMuted,
            DividerColor = _palette.Border,
            TableBorderColor = _palette.Border,
            TableHeaderBackground = _palette.SurfaceMuted,
            TableStripeBackground = _palette.Surface,
            SelectionBackground = _palette.AccentSubtle,
            CheckboxCheckedBackground = _palette.Accent,
            CheckboxBorderColor = _palette.BorderStrong,
            AlertNoteAccent = _palette.Info,
            AlertTipAccent = _palette.Success,
            AlertImportantAccent = _palette.Series2,
            AlertWarningAccent = _palette.Warning,
            AlertCautionAccent = _palette.Danger,
            BaseFontSize = _palette.TypeBase,
            BaseLineHeight = ProseLineHeight,
            MonospaceFontFamily = DefaultMonoFont
        };
        _renderer.CodeBlockColorTheme = _palette.IsDark
            ? CodeBlockThemeName.DarkPlus
            : CodeBlockThemeName.LightPlus;
    }

    private void SyncContent()
    {
        string next = Content ?? string.Empty;
        if (!string.Equals(next, _renderedContent, StringComparison.Ordinal))
        {
            if (next.StartsWith(_renderedContent, StringComparison.Ordinal))
            {
                _builder.Append(next.AsSpan(_renderedContent.Length));
            }
            else
            {
                _builder.SetText(next);
            }
            _renderedContent = next;
        }

        if (!Streaming)
        {
            _renderer.Parser.Complete();
        }
    }
}
