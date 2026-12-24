using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Ui;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Lucide.Icons;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.PluginHost;

/// <summary>
/// 隔离插件独立窗口的 WowUI + ArcDesign 卡片壳(<c>PluginHostShellWindow.wowui</c> 代码后置):
/// 复用 <see cref="ArcWindow" /> 的无边框跨平台标题栏(拖拽移动、双击最大化、最小化/最大化/关闭按钮)、
/// 标题栏插件图标与自定义 <see cref="PanelTitleAction" /> 按钮,以及 Escape 键关闭。
/// </summary>
public sealed partial class PluginHostShellWindow
{
    private ArcWindow? _arcWindow;
    private NodeId _bodyHostNode = NodeId.None;
    private IReadOnlyList<PanelTitleAction>? _cachedActionsSource;
    private ShellTitleActionItem[] _cachedActions = [];

    /// <summary>要在壳体内容区挂载的插件主组件(由 <see cref="PluginHostUi" /> 注入)。</summary>
    public WowComponent? BodyContent { get; set; }

    /// <summary>标题栏动作回调抛出异常时的错误接收器。</summary>
    public Action<string, Exception>? ActionErrorHandler { get; set; }

    /// <summary>内部承载的 <see cref="ArcWindow" /> 实例。</summary>
    internal ArcWindow? WindowFrame => _arcWindow;

    /// <summary>把原生窗口控制器桥接到内层 <see cref="ArcWindow" />。</summary>
    internal void AttachWindowController(IWindowChromeController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        WindowController = controller;
        if (_arcWindow is not null)
        {
            _arcWindow.WindowController = controller;
        }
    }

    private bool HasCustomIcon => Icon is { PathData: { Length: > 0 } path } && !string.IsNullOrWhiteSpace(path);

    private string IconPathData => Icon?.PathData ?? string.Empty;

    private float IconViewBoxSize
    {
        get
        {
            double raw = Icon?.ViewBoxSize ?? 24d;
            return raw is > 0d and < double.PositiveInfinity ? (float)raw : 24f;
        }
    }

    private bool IconIsFilled => Icon?.IsFilled == true;

    private IReadOnlyList<ShellTitleActionItem> ActionItems
    {
        get
        {
            IReadOnlyList<PanelTitleAction>? source = TitleActions;
            if (source is null || source.Count == 0)
            {
                _cachedActionsSource = source;
                _cachedActions = [];
                return _cachedActions;
            }
            if (ReferenceEquals(_cachedActionsSource, source))
            {
                return _cachedActions;
            }

            var items = new ShellTitleActionItem[source.Count];
            for (int i = 0; i < source.Count; i++)
            {
                PanelTitleAction action = source[i];
                items[i] = new ShellTitleActionItem(
                    i,
                    action.ToolTip ?? string.Empty,
                    action.IconPathData ?? string.Empty,
                    action);
            }
            _cachedActionsSource = source;
            _cachedActions = items;
            return items;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (_arcWindow is not null)
        {
            if (!string.IsNullOrEmpty(Title))
            {
                _arcWindow.AriaLabel = Title;
            }
            if (WindowController is { } controller)
            {
                _arcWindow.WindowController = controller;
            }
        }

        if (BodyContent is { } body && !_bodyHostNode.IsNone)
        {
            MountChild(body, ctx.Arena, _bodyHostNode);
        }

        ApplyRootSemantics(
            ctx.Arena,
            rootNode,
            role: SemanticsRole.Window,
            name: !string.IsNullOrEmpty(Title) ? Title : "Plugin Window");
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void HandleCloseRequested()
    {
        if (OnRequestClose is not null)
        {
            OnRequestClose();
            return;
        }
        WindowController?.RequestClose();
    }

    private void HandleRootKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCloseRequested();
        }
    }

    private void HandleActionClick(RoutedEvent evt, PanelTitleAction action)
    {
        evt.StopPropagation();
        try
        {
            action.OnClick();
        }
        catch (Exception ex)
        {
            ActionErrorHandler?.Invoke(action.ToolTip ?? string.Empty, ex);
        }
    }

    private readonly record struct ShellTitleActionItem(
        int Index,
        string ToolTip,
        string IconPathData,
        PanelTitleAction Action);
}

/// <summary>
/// 渲染来自插件契约(<see cref="PluginIcon" /> 或 <see cref="PanelTitleAction.IconPathData" />)的 SVG 路径图标。
/// 路径为空或格式无效时静默降级,不抛出异常。
/// </summary>
public sealed class PluginVectorIcon : WowComponent
{
    /// <summary>SVG 路径数据(<c>d="..."</c>)。</summary>
    public string PathData { get; set; } = string.Empty;

    /// <summary>图标视框边长(默认 24)。</summary>
    public float ViewBoxSize { get; set; } = 24f;

    /// <summary>为 <see langword="true" /> 时使用填充绘制,否则按 Lucide 风格描边绘制。</summary>
    public bool IsFilled { get; set; }

    /// <summary>渲染尺寸(逻辑像素,正方形)。</summary>
    public float Size { get; set; } = 14f;

    /// <summary>显式描边粗细(为空或非正数时按 <c>2 * ViewBoxSize / 24</c> 推导)。</summary>
    public float StrokeWidth { get; set; }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        NodeId node = ctx.CreateElement(ElementTag.Path, "PluginVectorIcon");

        float size = float.IsFinite(Size) && Size > 0f ? Size : 14f;
        StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration
        {
            Width = size,
            Height = size
        });

        VectorPath path = ParseSafe(PathData);
        if (path.VerbCount > 0)
        {
            float box = float.IsFinite(ViewBoxSize) && ViewBoxSize > 0f ? ViewBoxSize : 24f;
            VectorPathLayer layer;
            if (IsFilled)
            {
                layer = VectorPathLayer.FilledIcon(path, box);
            }
            else
            {
                float stroke = float.IsFinite(StrokeWidth) && StrokeWidth > 0f
                    ? StrokeWidth
                    : 2f * box / 24f;
                layer = VectorPathLayer.Stroked(
                    path,
                    box,
                    strokeRgba: 0u,
                    strokeWidth: stroke,
                    strokeCap: VectorStrokeCap.Round,
                    strokeJoin: VectorStrokeJoin.Round,
                    useCurrentColor: true);
            }

            VectorPathTable.For(arena).Set(arena, node, NodeVectorPathSpec.FromLayer(in layer));
            disposables.Add(new ActionDisposable(() =>
            {
                if (arena.IsAlive(node))
                {
                    VectorPathTable.TryGetFor(arena)?.Clear(arena, node);
                }
            }));
        }

        return node;
    }

    private static VectorPath ParseSafe(string? pathData)
    {
        if (string.IsNullOrWhiteSpace(pathData))
        {
            return VectorPath.Empty;
        }
        try
        {
            return VectorPath.ParseSvg(pathData);
        }
        catch (Exception)
        {
            return VectorPath.Empty;
        }
    }
}

/// <summary>
/// 当插件的 <c>contentFactory</c> 返回非 <see cref="WowComponent" /> 对象时的优雅兜底视图:
/// 展示标题、说明文字与对象文本表示,避免整个面板窗口崩溃。
/// </summary>
internal sealed class PluginFallbackContentComponent : ArcComponentBase
{
    /// <summary>主标题。</summary>
    public string Heading { get; set; } = string.Empty;

    /// <summary>说明详情。</summary>
    public string Details { get; set; } = string.Empty;

    /// <summary>原始返回对象的文本表示。</summary>
    public string Message { get; set; } = string.Empty;

    private NodeId _containerNode = NodeId.None;
    private NodeId _headingNode = NodeId.None;
    private NodeId _detailsNode = NodeId.None;
    private NodeId _messageNode = NodeId.None;

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        NodeArena arena = ctx.Arena;

        _containerNode = ctx.CreateElement(ElementTag.Div, "PluginFallbackContent");
        var icon = new LucideIcon
        {
            Name = "puzzle",
            Size = 24f
        };
        ctx.MountChild(icon, _containerNode, ref disposables);

        if (!string.IsNullOrWhiteSpace(Heading))
        {
            _headingNode = ctx.CreateText(_containerNode, Heading, "FallbackHeading");
        }
        if (!string.IsNullOrWhiteSpace(Details))
        {
            _detailsNode = ctx.CreateText(_containerNode, Details, "FallbackDetails");
        }
        if (!string.IsNullOrWhiteSpace(Message))
        {
            _messageNode = ctx.CreateText(_containerNode, Message, "FallbackMessage");
        }

        BindConfigThemeIfPresent(arena, _containerNode, ref disposables);
        return _containerNode;
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
        if (!_containerNode.IsNone && arena.IsAlive(_containerNode))
        {
            StyleResolver.SetInlineStyle(arena, _containerNode, new StyleDeclaration
            {
                IsFlexRow = false,
                AlignItems = (byte)AlignItems.Center,
                JustifyContent = (byte)JustifyContent.Center,
                FlexGrow = 1f,
                Gap = token.Space2,
                Padding = EdgeInsets.All(token.Space6),
                Background = token.Background,
                Color = token.TextMuted
            });
        }
        if (!_headingNode.IsNone && arena.IsAlive(_headingNode))
        {
            StyleResolver.SetInlineStyle(arena, _headingNode, new StyleDeclaration
            {
                FontSize = token.TypeBase,
                FontWeight = token.WeightSemibold,
                Color = token.Foreground
            });
        }
        if (!_detailsNode.IsNone && arena.IsAlive(_detailsNode))
        {
            StyleResolver.SetInlineStyle(arena, _detailsNode, new StyleDeclaration
            {
                FontSize = token.TypeSM,
                Color = token.TextSecondary
            });
        }
        if (!_messageNode.IsNone && arena.IsAlive(_messageNode))
        {
            StyleResolver.SetInlineStyle(arena, _messageNode, new StyleDeclaration
            {
                FontSize = token.TypeXS,
                Color = token.TextMuted
            });
        }
    }
}
