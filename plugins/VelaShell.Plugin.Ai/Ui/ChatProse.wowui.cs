using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

// Inline code, emphasis and ordinary prose share a paragraph: the text engine, not a row of
// independent flex items, must decide where words wrap in a narrow chat pane.
public sealed partial class ChatProse
{
    private string PlainText => Block is { } block ? string.Concat(block.Runs.Select(run => run.Text)) : "";
    private RenderFramePipeline? _pipeline;
    private ArcGlobalToken _palette;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _pipeline = NodeImageBinding.TryGetPipeline(ctx.Arena);
        disposables.Add(new ActionDisposable(() =>
        {
            _pipeline?.SetNodeTextStyle(rootNode, null);
            _pipeline = null;
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        disposables.Add(new ReactiveEffect(() => ApplyRuns(rootNode, Block), ReactiveScheduler.Current));
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
    {
        _palette = ResolveArcToken(in theme, config, out uint hash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in _palette, cache, hash);
        ApplyRuns(RootNode, Block);
    }

    private void ApplyRuns(NodeId node, ArcMarkdownBlock? block)
    {
        if (_pipeline is null || node.IsNone || block is null) return;
        var spans = new TextSpanRun[block.Runs.Count];
        for (int i = 0; i < spans.Length; i++)
        {
            ArcMarkdownInlineRun run = block.Runs[i];
            spans[i] = run.Kind switch
            {
                ArcMarkdownInlineKind.Code => new(run.Text, _palette.Accent.Packed, FontSize: _palette.TypeSM,
                    FontFamily: "Cascadia Mono", BackgroundRgba: _palette.Surface.Packed),
                ArcMarkdownInlineKind.Bold => new(run.Text, _palette.Foreground.Packed, FontWeight: 700),
                ArcMarkdownInlineKind.Italic => new(run.Text, _palette.Foreground.Packed, FontStyle: TextFontStyle.Italic),
                ArcMarkdownInlineKind.Link => new(run.Text, _palette.Accent.Packed),
                _ => new(run.Text, _palette.Foreground.Packed)
            };
        }
        _pipeline.SetNodeTextStyle(node, new TextParagraphStyle { Spans = spans, MaxLines = 0, LineHeight = 1.5f });
    }
}
