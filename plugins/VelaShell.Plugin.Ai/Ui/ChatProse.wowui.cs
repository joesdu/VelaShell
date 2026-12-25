using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.LiveMarkdown;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>Live Markdown renderer used for assistant messages, including partial streaming documents.</summary>
public sealed partial class ChatProse
{
    private readonly ObservableStringBuilder _builder = new();
    private readonly MarkdownRenderer _renderer = new();
    private RenderFramePipeline? _pipeline;
    private ArcGlobalToken _palette;
    private string _renderedContent = string.Empty;

    internal MarkdownRenderer Renderer => _renderer;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _renderer.MarkdownBuilder = _builder;
        ctx.MountChild(_renderer, rootNode, ref disposables);

        _pipeline = NodeImageBinding.TryGetPipeline(ctx.Arena);
        _renderer.AttachRenderPipeline(_pipeline);
        disposables.Add(new ActionDisposable(() =>
        {
            _renderer.AttachRenderPipeline(null);
            _pipeline = null;
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        SyncContent();
    }

    public override void OnParametersUpdated()
    {
        base.OnParametersUpdated();
        SyncContent();
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
    {
        _palette = ResolveArcToken(in theme, config, out uint hash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in _palette, cache, hash);
        _renderer.ApplyTheme(arena, in theme, cache);
        _renderer.CodeBlockColorTheme = theme.Alias.Map.IsDark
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
