using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using VelaShell.Core.OutputRules;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Semantics;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Terminal.Rendering;

public sealed partial class VelaTerminalControl
{
    // ---- WowUI NodeArena 节点句柄 --------------------------------------------
    private NodeArena? _arena;
    private NodeId _bodyHostNode = NodeId.None;
    private NodeId _gutterLayerNode = NodeId.None;
    private NodeId _gutterVectorNode = NodeId.None;
    private NodeId _mainContentNode = NodeId.None;
    private NodeId _alternateBandsHostNode = NodeId.None;
    private NodeId _bellFlashNode = NodeId.None;

    private NodeId _cursorOverlayNode = NodeId.None;
    private NodeId _cursorShapeNode = NodeId.None;
    private NodeId _cursorCharNode = NodeId.None;
    private NodeId _cursorGeoNode = NodeId.None;
    private NodeId _ghostTextNode = NodeId.None;
    private NodeId _preeditHostNode = NodeId.None;
    private NodeId _preeditBgNode = NodeId.None;
    private NodeId _preeditTextNode = NodeId.None;
    private NodeId _preeditUnderlineNode = NodeId.None;
    private NodeId _preeditCaretNode = NodeId.None;
    private NodeId _preeditCaretCharNode = NodeId.None;

    private readonly List<RowVisualSlot> _mainRowSlots = [];
    private readonly List<NodeId> _gutterTextPool = [];
    private readonly List<LayoutRect> _gutterTextRects = [];
    private readonly List<uint> _gutterTextColors = [];
    private readonly List<float> _gutterTextFontSizes = [];
    private readonly List<TextParagraphStyle?> _gutterTextStyles = [];
    private LayoutRect _lastMainContentRect;
    private LayoutRect _lastGutterLayerRect;
    private LayoutRect _lastGutterVectorRect;
    private bool _hasGutterVectorSpec;
    private ulong _lastGutterVectorHash;
    private bool _gutterWasHidden;
    private bool _preeditWasVisible;
    private TextParagraphStyle? _cursorCharAppliedStyle;
    private TextParagraphStyle? _ghostTextAppliedStyle;
    private TextParagraphStyle? _preeditTextAppliedStyle;
    private TextParagraphStyle? _preeditCaretCharAppliedStyle;
    private (NodeId Node, float Width, float Height, float BorderWidth, uint BgPacked, uint BorderPacked) _lastCursorShapeVisual;
    private (NodeId Node, float Width, float Height, float BorderWidth, uint BgPacked, uint BorderPacked) _lastPreeditCaretVisual;
    private int _rowRenderEpoch = 1;
    private MainBodyRenderConfig _lastMainBodyConfig;

    private readonly record struct MainBodyRenderConfig(
        double OriginX,
        double OriginY,
        double Scale,
        float ContentLeft,
        float ContentTop,
        float ContentWidth,
        int Cols,
        int Rows,
        double CellW,
        double CellH,
        double FontSize,
        bool ReverseVideo,
        bool IsAlternate,
        string OutputRulesFingerprint,
        uint DefaultFg,
        uint DefaultBg,
        uint SelectionBg);

    private bool _bodyDirty = true;
    private bool _overlayDirty = true;
    private bool _overlayBlinkOnly;
    private bool _forceBands = true;
    private LayoutRect _lastArrangedBounds;
    private float? _explicitArrangeWidth;
    private float? _explicitArrangeHeight;
    private bool _rootInlineApplied;
    private uint _lastRootBgPacked;
    private uint _lastRootFgPacked;
    private float _lastRootFontSize;
    private CssCursor _lastRootCursor;
    private uint _lastBellColor;

    // 缓存的光标合成层位移，供 BlinkTick 零重绘翻转不透明度。
    private float _cursorTx;
    private float _cursorTy;
    private bool _cursorShapeDrawn;
    private bool _cursorHasInvertedChar;
    private bool _cursorHasInvertedGeo;
    private float _preeditCaretTx;
    private float _preeditCaretTy;
    private bool _preeditCaretDrawn;
    private bool _preeditCaretHasInvertedChar;

    // 字体解析缓存（主字体 + 回退链；_measureFontFamily 与绘制回退链保持完全一致）。
    private string _primaryFontFamily = "Cascadia Mono";
    private string[] _fontFallbackChain = ["JetBrains Mono", "Consolas", "Microsoft YaHei", "Segoe UI", "monospace"];
    private string _measureFontFamily = "Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace";
    private TextParagraphStyle? _gutterTextStyle;
    private TextParagraphStyle? _plainTextStyle;

    // 行渲染复用缓冲，避免热路径分配。
    private readonly List<BgRun> _rowBgRuns = [];
    private readonly List<TextSpanRun> _rowTextSpans = [];
    private readonly List<RowTextSegment> _rowTextSegments = [];
    private readonly List<VectorPathLayer> _rowPathLayers = [];
    private readonly StringBuilder _spanTextScratch = new(128);
    private readonly StringBuilder _plainRowTextScratch = new(128);

    /// <summary>供测试断言光标叠加层节点拓扑与布局边界。</summary>
    internal NodeId CursorOverlayNodeForTest => _cursorOverlayNode;

    /// <summary>供测试断言正文 RepaintBoundary 节点。</summary>
    internal NodeId BodyHostNodeForTest => _bodyHostNode;

    /// <summary>整帧发出的背景矩形数量（合批守门用例读它）。</summary>
    internal int BackgroundRectCountForTest { get; private set; }

    /// <summary>本控件正文（不含叠加层）的累计同步/渲染次数。</summary>
    internal int BodyRenderCountForTest { get; private set; }

    /// <summary>主屏单行累计实际重建次数（用于回归测试验证未变化行被增量跳过）。</summary>
    internal int MainRowSyncCountForTest { get; private set; }

    /// <summary>光标/幽灵/组字叠加层的累计同步/渲染次数。</summary>
    internal int OverlayRenderCountForTest { get; private set; }

    private readonly record struct BgRun(int StartCol, int EndCol, Rgba Color);

    private readonly record struct RowTextSegment(int StartCol, int ColSpan, string PlainText, TextSpanRun[] Spans);

    // ---- 字体族解析 ----------------------------------------------------------

    private void ParseFontFamily(string familyList)
    {
        if (string.IsNullOrWhiteSpace(familyList))
        {
            _primaryFontFamily = "Cascadia Mono";
            _fontFallbackChain = ["JetBrains Mono", "Consolas", "Microsoft YaHei", "Segoe UI", "monospace"];
            _measureFontFamily = "Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace";
            InvalidateCachedTextStyles();
            return;
        }

        string[] parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var normalized = new List<string>(parts.Length);
        foreach (string raw in parts)
        {
            string name = raw;
            int hash = name.IndexOf('#');
            if (hash >= 0 && hash + 1 < name.Length)
            {
                name = name[(hash + 1)..].Trim();
            }
            if (name.Length > 0 && !normalized.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(name);
            }
        }

        if (normalized.Count == 0)
        {
            _primaryFontFamily = "Cascadia Mono";
            _fontFallbackChain = ["JetBrains Mono", "Consolas", "Microsoft YaHei", "Segoe UI", "monospace"];
            _measureFontFamily = "Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace";
        }
        else
        {
            _primaryFontFamily = normalized[0];
            _fontFallbackChain = normalized.Count > 1 ? [.. normalized.Skip(1)] : ["monospace"];
            _measureFontFamily = string.Join(", ", normalized);
        }
        InvalidateCachedTextStyles();
    }

    private void InvalidateCachedTextStyles()
    {
        _gutterTextStyle = null;
        _plainTextStyle = null;
    }

    private TextParagraphStyle GetPlainTextStyle()
    {
        if (_plainTextStyle is not null)
        {
            return _plainTextStyle;
        }
        float lineHeightRatio = FontSize > 0 ? (float)(CellHeightForTest / FontSize) : 1.4f;
        _plainTextStyle = new TextParagraphStyle
        {
            FontFamily = _primaryFontFamily,
            FontFallbackChain = _fontFallbackChain,
            FontWeight = 400,
            FontStyle = TextFontStyle.Normal,
            LineHeight = lineHeightRatio,
            MaxLines = 1,
            Alignment = TextAlignment.Left,
            BaselineAlignment = TextBaselineAlignment.Middle,
        }.CreateImmutableSnapshot();
        return _plainTextStyle;
    }

    // ---- 节点树搭建 ----------------------------------------------------------

    private NodeId BuildVisualTree(ref ComponentMountContext ctx)
    {
        NodeArena arena = ctx.Arena;
        _arena = arena;

        NodeId root = ctx.CreateElement(ElementTag.Div, "VelaTerminalRoot");
        arena.SetBoundaries(root, NodeBoundaryFlags.RelayoutBoundary);
        arena.SetTabIndex(root, 0);
        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Relative;
        rootExt.SetOverflow(OverflowMode.Hidden);
        rootExt.HasFlexShrink = true;
        rootExt.FlexShrink = 1f;
        arena.GetLayoutSpec(root).FlexShrink = 1f;
        if (_explicitArrangeWidth is null && _explicitArrangeHeight is null
            && _lastArrangedBounds.Width > 0f && _lastArrangedBounds.Height > 0f)
        {
            _explicitArrangeWidth = _lastArrangedBounds.Width;
            _explicitArrangeHeight = _lastArrangedBounds.Height;
        }
        SyncRootInlineStyle(arena, root, force: true);

        // 正文宿主层（RepaintBoundary + RelayoutBoundary）：光标闪烁走叠加层合成属性，绝不触发正文重录，且内部布局更新绝不冒泡到宿主窗口。
        // 必须通过 StyleResolver 声明 PointerEvents=None，避免全局样式表触发 ResolveTree 时清掉 IgnoreHitTest。
        _bodyHostNode = ctx.CreateElement(ElementTag.Div, "TerminalBodyHost");
        arena.SetBoundaries(_bodyHostNode, NodeBoundaryFlags.RepaintBoundary | NodeBoundaryFlags.RelayoutBoundary | NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle bodyExt = ref LayoutStyleTable.Edit(arena, _bodyHostNode);
        bodyExt.Position = PositionType.Absolute;
        bodyExt.SetInset(LayoutLength.Px(0f));
        ctx.AttachChild(root, _bodyHostNode);
        StyleResolver.SetInlineStyle(arena, _bodyHostNode, new StyleDeclaration { PointerEvents = CssPointerEvents.None });

        // 侧栏层（时间戳、行号、命令标记、折叠导引线与方框）。
        _gutterLayerNode = ctx.CreateElement(ElementTag.Div, "TerminalGutterLayer");
        arena.SetBoundaries(_gutterLayerNode, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle gutterExt = ref LayoutStyleTable.Edit(arena, _gutterLayerNode);
        gutterExt.Position = PositionType.Absolute;
        ctx.AttachChild(_bodyHostNode, _gutterLayerNode);

        _gutterVectorNode = ctx.CreateElement(ElementTag.Path, "TerminalGutterVector");
        arena.SetBoundaries(_gutterVectorNode, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle gutterVecExt = ref LayoutStyleTable.Edit(arena, _gutterVectorNode);
        gutterVecExt.Position = PositionType.Absolute;
        ctx.AttachChild(_gutterLayerNode, _gutterVectorNode);

        // 主屏 / 非分带正文行容器。
        _mainContentNode = ctx.CreateElement(ElementTag.Div, "TerminalContentLayer");
        arena.SetBoundaries(_mainContentNode, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle contentExt = ref LayoutStyleTable.Edit(arena, _mainContentNode);
        contentExt.Position = PositionType.Absolute;
        ctx.AttachChild(_bodyHostNode, _mainContentNode);

        // 备用屏 4 行独立 RepaintBoundary 分带容器。
        _alternateBandsHostNode = ctx.CreateElement(ElementTag.Div, "TerminalAlternateBandsHost");
        arena.SetBoundaries(_alternateBandsHostNode, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle bandsExt = ref LayoutStyleTable.Edit(arena, _alternateBandsHostNode);
        bandsExt.Position = PositionType.Absolute;
        bandsExt.SetInset(LayoutLength.Px(0f));
        ctx.AttachChild(_bodyHostNode, _alternateBandsHostNode);

        // 视觉 BEL 闪烁覆盖层。
        _bellFlashNode = ctx.CreateElement(ElementTag.Div, "TerminalBellFlash");
        arena.SetBoundaries(_bellFlashNode, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle bellExt = ref LayoutStyleTable.Edit(arena, _bellFlashNode);
        bellExt.Position = PositionType.Absolute;
        bellExt.SetInset(LayoutLength.Px(0f));
        ctx.AttachChild(_bodyHostNode, _bellFlashNode);

        // 光标 / 幽灵文本 / IME 预编辑独立叠加层（永远画在正文之上）。
        _cursorOverlayNode = ctx.CreateElement(ElementTag.Div, "TerminalCursorOverlay");
        arena.SetBoundaries(_cursorOverlayNode, NodeBoundaryFlags.RelayoutBoundary | NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle overlayExt = ref LayoutStyleTable.Edit(arena, _cursorOverlayNode);
        overlayExt.Position = PositionType.Absolute;
        overlayExt.SetInset(LayoutLength.Px(0f));
        overlayExt.SetZIndex(10);
        ctx.AttachChild(root, _cursorOverlayNode);
        StyleResolver.SetInlineStyle(arena, _cursorOverlayNode, new StyleDeclaration { PointerEvents = CssPointerEvents.None });

        _cursorShapeNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Div, "TerminalCursorShape", _cursorOverlayNode);
        _cursorCharNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Text, "TerminalCursorChar", _cursorOverlayNode);
        _cursorGeoNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Path, "TerminalCursorGeo", _cursorOverlayNode);
        _ghostTextNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Text, "TerminalGhostText", _cursorOverlayNode);

        _preeditHostNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Div, "TerminalPreeditHost", _cursorOverlayNode);
        LayoutStyleTable.Edit(arena, _preeditHostNode).SetOverflow(OverflowMode.Hidden);
        _preeditBgNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Div, "TerminalPreeditBg", _preeditHostNode);
        _preeditTextNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Text, "TerminalPreeditText", _preeditHostNode);
        _preeditUnderlineNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Div, "TerminalPreeditUnderline", _preeditHostNode);
        _preeditCaretNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Div, "TerminalPreeditCaret", _preeditHostNode);
        _preeditCaretCharNode = CreateAbsoluteOverlayNode(ref ctx, ElementTag.Text, "TerminalPreeditCaretChar", _preeditHostNode);

        RegisterNodeEvents(arena, root);
        ApplyRootBackgroundColor(arena, root);
        _automationPeer.SyncTo(arena, root);
        _bodyDirty = true;
        _overlayDirty = true;
        _forceBands = true;
        return root;
    }

    private static NodeId CreateAbsoluteOverlayNode(
        ref ComponentMountContext ctx,
        ElementTag tag,
        string debugName,
        NodeId parent)
    {
        NodeId node = ctx.CreateElement(tag, debugName);
        ctx.Arena.SetBoundaries(node, NodeBoundaryFlags.IgnoreHitTest);
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(ctx.Arena, node);
        ext.Position = PositionType.Absolute;
        ctx.AttachChild(parent, node);
        return node;
    }

    private void ClearVisualTreeHandles()
    {
        _mainRowSlots.Clear();
        _gutterTextPool.Clear();
        _gutterTextRects.Clear();
        _gutterTextColors.Clear();
        _gutterTextFontSizes.Clear();
        _gutterTextStyles.Clear();
        _lastMainContentRect = default;
        _lastGutterLayerRect = default;
        _lastGutterVectorRect = default;
        _hasGutterVectorSpec = false;
        _lastGutterVectorHash = 0UL;
        _gutterWasHidden = false;
        _preeditWasVisible = false;
        _cursorCharAppliedStyle = null;
        _ghostTextAppliedStyle = null;
        _preeditTextAppliedStyle = null;
        _preeditCaretCharAppliedStyle = null;
        _lastCursorShapeVisual = default;
        _lastPreeditCaretVisual = default;
        _lastMainBodyConfig = default;
        _alternateBands.Clear();
        _rootInlineApplied = false;
        _lastRootBgPacked = 0u;
        _lastRootFgPacked = 0u;
        _lastRootFontSize = 0f;
        _lastRootCursor = CssCursor.Auto;
        _lastBellColor = 0u;
        _bodyHostNode = NodeId.None;
        _gutterLayerNode = NodeId.None;
        _gutterVectorNode = NodeId.None;
        _mainContentNode = NodeId.None;
        _alternateBandsHostNode = NodeId.None;
        _bellFlashNode = NodeId.None;
        _cursorOverlayNode = NodeId.None;
        _cursorShapeNode = NodeId.None;
        _cursorCharNode = NodeId.None;
        _cursorGeoNode = NodeId.None;
        _ghostTextNode = NodeId.None;
        _preeditHostNode = NodeId.None;
        _preeditBgNode = NodeId.None;
        _preeditTextNode = NodeId.None;
        _preeditUnderlineNode = NodeId.None;
        _preeditCaretNode = NodeId.None;
        _preeditCaretCharNode = NodeId.None;
        _arena = null;
    }

    // ---- 帧管线钩子（由 TerminalPipelineHooks 在每帧调用）-------------------

    internal void OnBeforeFrameLayout()
    {
        if (_arena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }

        // 原生 GPU 字体排版上下文晚于 AttachPipeline 就绪时，立刻按真实字体重算单元格宽度与网格。
        if (_textMeasurer.IsNativeBacked != _metricsMeasuredNative)
        {
            RecomputeMetrics();
            RelayoutFromBounds();
            _bodyDirty = true;
            _overlayDirty = true;
            _forceBands = true;
        }

        // 先尝试从已有 BorderBox、显式尺寸或宿主上下文拿到当前视口尺寸，以便首帧即按正确网格排布。
        LayoutRect available = ResolveAvailableBounds(arena);
        if (available.Width > 0f && available.Height > 0f && available != _lastArrangedBounds)
        {
            _lastArrangedBounds = available;
            ApplyLayoutSize(available.Width, available.Height);
            _bodyDirty = true;
            _overlayDirty = true;
            _forceBands = true;
        }

        ApplyRootBackgroundColor(arena, RootNode);

        if (_bodyDirty)
        {
            bool forceBands = _forceBands;
            _bodyDirty = false;
            _forceBands = false;
            SyncBodyNodes(arena, _pipeline, _lastArrangedBounds, forceBands);
        }

        if (_overlayDirty)
        {
            bool blinkOnly = _overlayBlinkOnly;
            _overlayDirty = false;
            _overlayBlinkOnly = false;
            if (blinkOnly)
            {
                ApplyCursorBlinkCompositorTransform(arena);
                OverlayRenderCountForTest++;
            }
            else
            {
                SyncOverlayNodes(arena, _pipeline);
                OverlayRenderCountForTest++;
            }
        }
    }

    internal void OnAfterFramePaint()
    {
        if (_arena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }

        LayoutRect laidOut = arena.GetBoxModel(RootNode).BorderBox;
        if (laidOut.Width > 0f && laidOut.Height > 0f && laidOut != _lastArrangedBounds)
        {
            _lastArrangedBounds = laidOut;
            ApplyLayoutSize(laidOut.Width, laidOut.Height);
            _bodyDirty = true;
            _overlayDirty = true;
            _overlayBlinkOnly = false;
            _forceBands = true;
            arena.MarkDirty(_bodyHostNode, DirtyFlags.Paint);
            arena.MarkDirty(_cursorOverlayNode, DirtyFlags.Paint);
            _pipeline?.RequestFrame();
        }
    }

    private LayoutRect ResolveAvailableBounds(NodeArena arena)
    {
        LayoutRect box = arena.GetBoxModel(RootNode).BorderBox;
        if (box.Width > 0f && box.Height > 0f)
        {
            return box;
        }
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(RootNode);
        if (spec.HasExplicitWidth && spec.HasExplicitHeight && spec.Width > 0f && spec.Height > 0f)
        {
            return new(0f, 0f, spec.Width, spec.Height);
        }
        NodeId parent = arena.GetTopology(RootNode).Parent;
        if (!parent.IsNone && arena.IsAlive(parent))
        {
            LayoutRect parentBox = arena.GetBoxModel(parent).ContentBox;
            if (parentBox.Width > 0f && parentBox.Height > 0f)
            {
                return parentBox;
            }
            ref NodeLayoutSpec parentSpec = ref arena.GetLayoutSpec(parent);
            if (parentSpec.HasExplicitWidth && parentSpec.HasExplicitHeight && parentSpec.Width > 0f && parentSpec.Height > 0f)
            {
                return new(0f, 0f, parentSpec.Width, parentSpec.Height);
            }
        }
        if (_context is { ViewportWidth: > 0f, ViewportHeight: > 0f })
        {
            return new(0f, 0f, _context.ViewportWidth, _context.ViewportHeight);
        }
        return _lastArrangedBounds;
    }

    private void ApplyRootBackgroundColor(NodeArena arena, NodeId root) =>
        SyncRootInlineStyle(arena, root, force: false);

    private void SyncRootInlineStyle(NodeArena arena, NodeId root, bool force)
    {
        if (root.IsNone || !arena.IsAlive(root))
        {
            return;
        }
        Rgba bg = Emulator.Palette.DefaultBackground;
        uint bgPacked = BackgroundOpacity >= 0.999
            ? bg.Packed
            : new Rgba((byte)Math.Round(bg.A * BackgroundOpacity), bg.R, bg.G, bg.B).Packed;
        uint fgPacked = Emulator.Palette.DefaultForeground.Packed;
        float fontSize = (float)FontSize;
        CssCursor cursor = CurrentCursor == CursorKind.Hand ? CssCursor.Pointer : CssCursor.Default;

        ref NodeVisualStyle visual = ref arena.GetVisualStyle(root);
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(root);
        if (!force
            && _rootInlineApplied
            && _lastRootBgPacked == bgPacked
            && _lastRootFgPacked == fgPacked
            && _lastRootFontSize == fontSize
            && _lastRootCursor == cursor
            && visual.BackgroundRgba == bgPacked
            && spec.FlexGrow == 1f)
        {
            return;
        }

        _rootInlineApplied = true;
        _lastRootBgPacked = bgPacked;
        _lastRootFgPacked = fgPacked;
        _lastRootFontSize = fontSize;
        _lastRootCursor = cursor;

        var decl = new StyleDeclaration
        {
            FlexGrow = 1f,
            Background = ColorRgba.FromPacked(bgPacked),
            Color = ColorRgba.FromPacked(fgPacked),
            FontSize = fontSize,
            Cursor = cursor,
        };
        if (_explicitArrangeWidth is { } explicitW)
        {
            decl.Width = explicitW;
        }
        if (_explicitArrangeHeight is { } explicitH)
        {
            decl.Height = explicitH;
        }
        StyleResolver.SetInlineStyle(arena, root, decl);
    }

    // ---- 正文节点同步 --------------------------------------------------------

    private void SyncBodyNodes(NodeArena arena, RenderFramePipeline? pipeline, LayoutRect bounds, bool forceBands)
    {
        if (_bodyHostNode.IsNone || !arena.IsAlive(_bodyHostNode))
        {
            return;
        }

        BodyRenderCountForTest++;
        TerminalScreen screen = Emulator.Screen;
        TerminalPalette palette = Emulator.Palette;
        RefreshPixelGrid();

        int rows = screen.Rows;
        int cols = screen.Columns;
        BuildScreenRowMap(screen, rows);
        bool selectionMatchesWereDirty = _selectionMatchesDirty && _selectionMatchQuery is not null;
        RefreshSelectionMatches(screen);

        // 同步侧栏。
        bool bodyVisualChanged = forceBands;
        if (SyncGutterNodes(arena, pipeline, screen, palette, rows, forceBands))
        {
            bodyVisualChanged = true;
        }

        // 备用屏增量分带模式 vs 主屏逐行快照增量模式。
        if (SyncAlternateBands(arena, pipeline, bounds, forceBands))
        {
            bodyVisualChanged = true;
        }

        if (_alternateBands.Count > 0)
        {
            if (HideMainRows(arena, pipeline))
            {
                bodyVisualChanged = true;
            }
        }
        else
        {
            BackgroundRectCountForTest = 0;
            float contentLeft = (float)(ContentPadding + GutterWidth());
            float contentTop = (float)ContentPadding;
            float contentWidth = MathF.Max(0f, (float)(cols * CellWidthForTest));
            float contentHeight = MathF.Max(0f, (float)(rows * CellHeightForTest));
            var mainRect = new LayoutRect(contentLeft, contentTop, contentWidth, contentHeight);
            if (_lastMainContentRect != mainRect)
            {
                _lastMainContentRect = mainRect;
                SetAbsoluteNodeRect(arena, _mainContentNode, mainRect);
                bodyVisualChanged = true;
            }

            var currentConfig = new MainBodyRenderConfig(
                _pixels.OriginX,
                _pixels.OriginY,
                _pixels.Scale,
                contentLeft,
                contentTop,
                contentWidth,
                cols,
                rows,
                CellWidthForTest,
                CellHeightForTest,
                FontSize,
                Emulator.Modes.ReverseVideo,
                Emulator.IsAlternateScreen,
                OutputRules.Fingerprint,
                palette.DefaultForeground.Packed,
                palette.DefaultBackground.Packed,
                palette.SelectionBackground.Packed);
            if (forceBands || selectionMatchesWereDirty || currentConfig != _lastMainBodyConfig)
            {
                _lastMainBodyConfig = currentConfig;
                if (++_rowRenderEpoch == 0)
                {
                    _rowRenderEpoch = 1;
                }
            }

            List<SelectionSpan> spans = SelectionSpans();
            while (_mainRowSlots.Count < rows)
            {
                int slotIdx = _mainRowSlots.Count;
                var slot = new RowVisualSlot();
                slot.EnsureCreated(arena, _mainContentNode, $"TermRow_{slotIdx}", isolateRowLayout: true);
                _mainRowSlots.Add(slot);
                bodyVisualChanged = true;
            }

            for (int sr = rows; sr < _mainRowSlots.Count; sr++)
            {
                if (_mainRowSlots[sr].Hide(arena, pipeline))
                {
                    bodyVisualChanged = true;
                }
            }

            for (int sr = 0; sr < rows; sr++)
            {
                RowVisualSlot slot = _mainRowSlots[sr];
                int absRow = _screenToAbs[sr];
                if (absRow < 0)
                {
                    if (slot.Hide(arena, pipeline))
                    {
                        bodyVisualChanged = true;
                    }
                    continue;
                }

                TerminalRow line = screen.ViewLine(absRow);
                int rowSpanCount = CollectRowSpans(spans, absRow, cols);
                ReadOnlySpan<(int From, int To)> rowSelSpans = _rowSpanBuffer.AsSpan(0, rowSpanCount);
                bool hasSearch = _searchHighlights is not null && _searchHighlights.ContainsKey(absRow);
                bool hasSelMatch = _selectionMatchRows is not null && _selectionMatchRows.ContainsKey(absRow);

                if (!forceBands && slot.MatchesSnapshot(_rowRenderEpoch, line, cols, rowSelSpans, hasSearch, hasSelMatch))
                {
                    BackgroundRectCountForTest += slot.LastBackgroundRectCount;
                    continue;
                }

                double y = sr * CellHeightForTest;
                SyncRowSlot(arena, pipeline, slot, palette, line, cols, y, 0.0, absRow, spans, contentWidth);
                int postSpanCount = CollectRowSpans(spans, absRow, cols);
                slot.RecordSnapshot(_rowRenderEpoch, line, cols, _rowSpanBuffer.AsSpan(0, postSpanCount), hasSearch || hasSelMatch);
                MainRowSyncCountForTest++;
                bodyVisualChanged = true;
            }
        }

        // 视觉 BEL 闪烁覆盖层。
        uint bellColor = _bellFlashUntil > DateTime.UtcNow ? 0x30FFFFFFu : 0u;
        if (_lastBellColor != bellColor || arena.GetVisualStyle(_bellFlashNode).BackgroundRgba != bellColor)
        {
            _lastBellColor = bellColor;
            StyleResolver.SetInlineStyle(arena, _bellFlashNode, new StyleDeclaration
            {
                Background = ColorRgba.FromPacked(bellColor),
            });
            bodyVisualChanged = true;
        }

        if (bodyVisualChanged)
        {
            arena.MarkDirty(_bodyHostNode, DirtyFlags.Paint);
        }
        _automationPeer.SyncTo(arena, RootNode);
    }

    private bool HideMainRows(NodeArena arena, RenderFramePipeline? pipeline)
    {
        bool changed = false;
        for (int i = 0; i < _mainRowSlots.Count; i++)
        {
            if (_mainRowSlots[i].Hide(arena, pipeline))
            {
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// 同步单个可见行的背景矩形（合批且吸附设备像素）、文本 <see cref="TextSpanRun" /> 与制表符矢量路径。
    /// </summary>
    private void SyncRowSlot(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        RowVisualSlot slot,
        TerminalPalette palette,
        TerminalRow line,
        int cols,
        double contentY,
        double localOffsetY,
        int absoluteRow,
        List<SelectionSpan> spans,
        float contentWidth)
    {
        SemanticKind?[]? semantic = null;
        short[]? userRules = null;
        if (SemanticHighlightingEnabled && !Emulator.IsAlternateScreen)
        {
            ComputeHighlightColumns(line, cols, out semantic, out userRules);
        }
        IReadOnlyList<CompiledOutputRule> userHighlights = OutputRules.Highlights;
        int rowSpans = CollectRowSpans(spans, absoluteRow, cols);
        List<(int start, int end, bool current)>? rowSearchSpans = null;
        _ = _searchHighlights?.TryGetValue(absoluteRow, out rowSearchSpans);
        List<BufferSearchHit>? rowSelectionMatches = null;
        _ = _selectionMatchRows?.TryGetValue(absoluteRow, out rowSelectionMatches);
        bool hasLinks = line.HasLinks;

        _rowBgRuns.Clear();
        _rowTextSpans.Clear();
        _rowTextSegments.Clear();
        _rowPathLayers.Clear();
        _spanTextScratch.Clear();
        _plainRowTextScratch.Clear();

        LayoutRect rowSnapped = _pixels.Snap(new LayoutRect(0f, (float)contentY, contentWidth, (float)CellHeightForTest));
        float rowLocalY = (float)(rowSnapped.Y + localOffsetY);
        float rowHeight = MathF.Max(1f, rowSnapped.Height);
        slot.SetRowRect(arena, new(0f, rowLocalY, contentWidth, rowHeight));

        int bgRunStart = -1;
        int bgRunEnd = 0;
        Rgba bgRunColor = default;

        // 文本 run 合并状态（纯 ASCII 整行单段合批；遇到宽字符/非 ASCII/组合字形时按格重锚定防累计漂移）。
        int segStartCol = 0;
        bool segHasContent = false;
        bool hasOpenSpan = false;
        uint openFg = 0u;
        uint openBg = 0u;
        int openWeight = 400;
        TextFontStyle openFontStyle = TextFontStyle.Normal;
        TextDecorations openDecorations = TextDecorations.None;

        int selectionMatchIndex = 0;
        int col = 0;
        while (col < cols)
        {
            TerminalCell cell = line[col];
            if (cell.IsWideTrailing)
            {
                col++;
                continue;
            }
            int width = cell.Rune == 0 ? 1 : Math.Max(1, CharWidth.Of(cell.Rune));
            bool inverse = (cell.Flags & CellFlags.Inverse) != 0 ^ Emulator.Modes.ReverseVideo;
            bool bold = (cell.Flags & CellFlags.Bold) != 0;
            bool italic = (cell.Flags & CellFlags.Italic) != 0;
            Rgba fg = palette.Resolve(cell.Foreground, false, bold);
            Rgba bg = palette.Resolve(cell.Background, true, false);
            if (inverse)
            {
                (fg, bg) = (bg, fg);
            }

            // SGR 2 降低文字与实际底色的对比，不改底色；选区和用户高亮仍可覆盖它。
            if ((cell.Flags & CellFlags.Dim) != 0)
            {
                fg = Blend(fg, bg, 0.5);
            }

            bool userForeground = false;
            if (userRules is not null && userRules[col] > 0)
            {
                OutputHighlightStyle style = userHighlights[userRules[col] - 1].Style;
                if (style.HasForeground)
                {
                    fg = palette[style.Foreground];
                    userForeground = true;
                }
                if (style.HasBackground)
                {
                    bg = palette[style.Background];
                }
                bold |= style.Bold;
            }

            if (rowSelectionMatches is not null)
            {
                while (selectionMatchIndex < rowSelectionMatches.Count
                    && col >= rowSelectionMatches[selectionMatchIndex].StartCol + rowSelectionMatches[selectionMatchIndex].Length)
                {
                    selectionMatchIndex++;
                }
                if (selectionMatchIndex < rowSelectionMatches.Count
                    && col >= rowSelectionMatches[selectionMatchIndex].StartCol)
                {
                    bg = palette.SearchMatchBackground;
                }
            }

            if (IsSelectedColumn(rowSpans, col))
            {
                bg = palette.SelectionBackground;
                if (Math.Abs(SelectionContrast.Brightness(fg) - _selectionFillBrightness) < SelectionContrast.MinForegroundDelta)
                {
                    fg = SelectionForeground(fg);
                }
            }

            if (rowSearchSpans is not null)
            {
                foreach ((int start, int end, bool current) in rowSearchSpans)
                {
                    if (col >= start && col < end)
                    {
                        bg = current ? palette.SearchCurrentBackground : palette.SearchMatchBackground;
                        break;
                    }
                }
            }

            bool semanticUnderline = false;
            if (semantic is not null && !inverse && cell.Foreground.IsDefault && semantic[col] is { } kind)
            {
                if (!userForeground)
                {
                    fg = SemanticColor(palette, kind);
                }
                semanticUnderline = kind is SemanticKind.Url or SemanticKind.IpAddress;
            }

            if (hasLinks && line.LinkAt(col) != 0)
            {
                semanticUnderline = true;
                if (!inverse && cell.Foreground.IsDefault && !userForeground)
                {
                    fg = SemanticColor(palette, SemanticKind.Url);
                }
            }

            // ---- 1. 背景矩形合批 ----
            if (bg.Equals(palette.DefaultBackground))
            {
                if (bgRunStart >= 0)
                {
                    _rowBgRuns.Add(new(bgRunStart, bgRunEnd, bgRunColor));
                    bgRunStart = -1;
                }
            }
            else
            {
                if (bgRunStart >= 0 && (bg.Packed != bgRunColor.Packed || col != bgRunEnd))
                {
                    _rowBgRuns.Add(new(bgRunStart, bgRunEnd, bgRunColor));
                    bgRunStart = -1;
                }
                if (bgRunStart < 0)
                {
                    bgRunStart = col;
                    bgRunColor = bg;
                }
                bgRunEnd = col + width;
            }

            // ---- 2. 几何制表符 / 方块元素 vs 文本 SpanRun ----
            bool invisible = (cell.Flags & CellFlags.Invisible) != 0;
            bool isGeometry = !invisible && cell.Rune != 0 && cell.Combining is null && TerminalGeometryGlyphs.IsSupported(cell.Rune);
            if (isGeometry)
            {
                LayoutRect cellSnapped = CellRect(col, width, contentY);
                var localCell = new LayoutRect(
                    cellSnapped.X - rowSnapped.X,
                    cellSnapped.Y - rowSnapped.Y,
                    cellSnapped.Width,
                    cellSnapped.Height);
                TerminalGeometryGlyphs.AppendLayers(
                    _rowPathLayers,
                    localCell,
                    contentWidth,
                    rowHeight,
                    _pixels,
                    cell.Rune,
                    fg);
            }

            bool hasUnderline = !invisible && ((cell.Flags & (CellFlags.Underline | CellFlags.DoubleUnderline)) != 0 || semanticUnderline);
            bool hasStrike = !invisible && (cell.Flags & CellFlags.Strikethrough) != 0;
            TextDecorations decorations = TextDecorations.None;
            if (hasUnderline)
            {
                decorations |= TextDecorations.Underline;
            }
            if (hasStrike)
            {
                decorations |= TextDecorations.LineThrough;
            }

            bool isPrintableGlyph = !invisible && !isGeometry && cell.Rune != 0 && cell.Rune != ' ';
            uint spanBg = !bg.Equals(palette.DefaultBackground) && bg.A == 0xFF ? bg.Packed : 0u;
            uint spanFg = fg.Packed;
            int spanWeight = bold ? 700 : 400;
            TextFontStyle spanFontStyle = italic ? TextFontStyle.Italic : TextFontStyle.Normal;

            // 宽字符（如 CJK）、非 ASCII 回退字形与组合序列的实际步进通常不等于 width * CellWidth：
            // 切出独立按列锚定段，使后续 ASCII 字符立刻回到精确列边界，彻底消除混合文本行尾光标偏移。
            bool anchorSeparately = isPrintableGlyph && (width > 1 || cell.Rune > 0x7E || cell.Combining is not null);
            if (anchorSeparately)
            {
                if (hasOpenSpan)
                {
                    FlushTextSpan(openFg, openBg, openWeight, openFontStyle, openDecorations);
                    hasOpenSpan = false;
                }
                FlushRowTextSegment(segStartCol, col, segHasContent);

                _spanTextScratch.Clear();
                AppendCellText(_spanTextScratch, cell);
                string glyphText = _spanTextScratch.ToString();
                _spanTextScratch.Clear();
                _rowTextSegments.Add(new RowTextSegment(
                    col,
                    width,
                    glyphText,
                    [
                        new TextSpanRun(
                            Text: glyphText,
                            ColorRgba: spanFg,
                            FontSize: (float)FontSize,
                            FontWeight: spanWeight,
                            FontStyle: spanFontStyle,
                            FontFamily: _primaryFontFamily,
                            BackgroundRgba: spanBg,
                            Decorations: decorations,
                            DecorationColorRgba: decorations != TextDecorations.None ? spanFg : 0u),
                    ]));

                segStartCol = col + width;
                segHasContent = false;
                col += width;
                continue;
            }

            if (isPrintableGlyph || decorations != TextDecorations.None)
            {
                segHasContent = true;
            }

            if (hasOpenSpan
                && (openFg != spanFg || openBg != spanBg || openWeight != spanWeight || openFontStyle != spanFontStyle || openDecorations != decorations))
            {
                FlushTextSpan(openFg, openBg, openWeight, openFontStyle, openDecorations);
                hasOpenSpan = false;
            }

            if (!hasOpenSpan)
            {
                openFg = spanFg;
                openBg = spanBg;
                openWeight = spanWeight;
                openFontStyle = spanFontStyle;
                openDecorations = decorations;
                hasOpenSpan = true;
            }

            if (isPrintableGlyph)
            {
                AppendCellText(_spanTextScratch, cell);
            }
            else
            {
                // 保持等宽列位对齐（空格、不可见格与由矢量层绘制的制表符在文本行占同等宽度）。
                for (int w = 0; w < width; w++)
                {
                    _spanTextScratch.Append(' ');
                }
            }

            col += width;
        }

        if (bgRunStart >= 0)
        {
            _rowBgRuns.Add(new(bgRunStart, bgRunEnd, bgRunColor));
        }

        if (hasOpenSpan)
        {
            FlushTextSpan(openFg, openBg, openWeight, openFontStyle, openDecorations);
        }
        FlushRowTextSegment(segStartCol, cols, segHasContent);

        // ---- 落地背景矩形节点 ----
        slot.SyncBackgroundRects(arena, _rowBgRuns, rowSnapped, contentY, this);
        slot.LastBackgroundRectCount = _rowBgRuns.Count;
        BackgroundRectCountForTest += _rowBgRuns.Count;

        // ---- 落地文本节点（纯 ASCII 仍为单节点合批；含宽字符/非 ASCII 时按格锚定）----
        if (_rowTextSegments.Count > 0)
        {
            float lineHeightRatio = FontSize > 0 ? (float)(CellHeightForTest / FontSize) : 1.4f;
            slot.SyncTextSegments(
                arena,
                pipeline,
                _rowTextSegments,
                (float)FontSize,
                palette.DefaultForeground.Packed,
                _primaryFontFamily,
                _fontFallbackChain,
                lineHeightRatio,
                rowSnapped,
                contentWidth,
                rowHeight,
                this);
        }
        else
        {
            slot.ClearText(arena, pipeline);
        }

        // ---- 落地矢量路径节点（制表符与方块元素）----
        if (_rowPathLayers.Count > 0)
        {
            slot.SyncVectorPath(arena, new NodeVectorPathSpec([.. _rowPathLayers]), contentWidth, rowHeight);
        }
        else
        {
            slot.ClearVectorPath(arena);
        }
    }

    private void FlushRowTextSegment(int startCol, int endCol, bool hasContent)
    {
        if (!hasContent || _rowTextSpans.Count == 0)
        {
            _rowTextSpans.Clear();
            return;
        }
        TrimTrailingPlainSpaces(_rowTextSpans);
        if (_rowTextSpans.Count == 0)
        {
            return;
        }
        _plainRowTextScratch.Clear();
        for (int i = 0; i < _rowTextSpans.Count; i++)
        {
            _plainRowTextScratch.Append(_rowTextSpans[i].Text);
        }
        _rowTextSegments.Add(new RowTextSegment(
            startCol,
            Math.Max(1, endCol - startCol),
            _plainRowTextScratch.ToString(),
            _rowTextSpans.ToArray()));
        _rowTextSpans.Clear();
    }

    private void FlushTextSpan(uint fg, uint bg, int weight, TextFontStyle fontStyle, TextDecorations decorations)
    {
        if (_spanTextScratch.Length == 0)
        {
            return;
        }
        _rowTextSpans.Add(new TextSpanRun(
            Text: _spanTextScratch.ToString(),
            ColorRgba: fg,
            FontSize: (float)FontSize,
            FontWeight: weight,
            FontStyle: fontStyle,
            FontFamily: _primaryFontFamily,
            BackgroundRgba: bg,
            Decorations: decorations,
            DecorationColorRgba: decorations != TextDecorations.None ? fg : 0u));
        _spanTextScratch.Clear();
    }

    private static void TrimTrailingPlainSpaces(List<TextSpanRun> spans)
    {
        while (spans.Count > 0)
        {
            TextSpanRun last = spans[^1];
            if (last.Decorations != TextDecorations.None || last.BackgroundRgba != 0u)
            {
                break;
            }
            string trimmed = last.Text.TrimEnd(' ');
            if (trimmed.Length == 0)
            {
                spans.RemoveAt(spans.Count - 1);
            }
            else
            {
                if (trimmed.Length != last.Text.Length)
                {
                    spans[^1] = last with { Text = trimmed };
                }
                break;
            }
        }
    }

    private static void AppendCellText(StringBuilder sb, in TerminalCell cell)
    {
        if (cell.Rune <= 0xFFFF)
        {
            sb.Append((char)cell.Rune);
        }
        else
        {
            sb.Append(char.ConvertFromUtf32(cell.Rune));
        }
        if (cell.Combining is { Length: > 0 } combining)
        {
            sb.Append(combining);
        }
    }

    // ---- 侧栏同步（时间戳 / 行号 / OSC 133 命令标记 / 折叠列）----------------

    private bool SyncGutterNodes(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        TerminalScreen screen,
        TerminalPalette palette,
        int rows,
        bool force = false)
    {
        if (!GutterEnabled)
        {
            return HideGutterNodes(arena, pipeline);
        }
        bool changed = false;
        _gutterWasHidden = false;

        GutterLayout g = Gutter;
        float pad = (float)ContentPadding;
        float gutterW = (float)g.TotalWidth;
        float gutterH = MathF.Max(1f, (float)(rows * CellHeightForTest));
        var gutterRect = new LayoutRect(pad, pad, gutterW, gutterH);
        if (_lastGutterLayerRect != gutterRect)
        {
            _lastGutterLayerRect = gutterRect;
            SetAbsoluteNodeRect(arena, _gutterLayerNode, gutterRect);
            changed = true;
        }

        Rgba dim = Blend(palette.DefaultForeground, palette.DefaultBackground, 0.45);
        int cursorAbsoluteRow = screen.ScrollbackCount + screen.CursorY;
        int lastContentRow = -1;
        int usedTextNodes = 0;

        Span<char> stampBuffer = stackalloc char[GutterTimeFormat.Length + 3];
        Span<char> numberBuffer = stackalloc char[GutterLayout.NumberDigits + 16];
        TextParagraphStyle gutterStyle = _gutterTextStyle ??= GetPlainTextStyle();

        ulong vectorHash = 14695981039346656037UL;
        MixHash(ref vectorHash, BitConverter.SingleToUInt32Bits(gutterW));
        MixHash(ref vectorHash, BitConverter.SingleToUInt32Bits(gutterH));
        MixHash(ref vectorHash, BitConverter.DoubleToUInt64Bits(CellHeightForTest));
        MixHash(ref vectorHash, dim.Packed);
        MixHash(ref vectorHash, palette.DefaultBackground.Packed);
        MixHash(ref vectorHash, palette[9].Packed);
        MixHash(ref vectorHash, (ShowFoldMarker ? 1UL : 0UL) | (ShowFoldGuideLine ? 2UL : 0UL) | (Emulator.HasPromptMarks ? 4UL : 0UL));
        MixHash(ref vectorHash, unchecked((ulong)(uint)_foldHoverAbs));
        MixHash(ref vectorHash, unchecked((ulong)(uint)_foldModel.Count));

        for (int sr = 0; sr < rows; sr++)
        {
            int absRow = _screenToAbs[sr];
            if (absRow < 0)
            {
                continue;
            }
            TerminalRow line = screen.ViewLine(absRow);
            if (Emulator.HasPromptMarks && line.Mark == PromptMark.Prompt)
            {
                MixHash(ref vectorHash, (ulong)sr);
                MixHash(ref vectorHash, (ulong)(line.ExitCode is not null and not 0 ? 2 : 1));
            }
            if (ShowFoldMarker)
            {
                bool anchor = _foldModel.IsAnchor(screen, absRow);
                bool hover = !anchor && absRow == _foldHoverAbs;
                if (anchor || hover)
                {
                    MixHash(ref vectorHash, (ulong)(uint)sr | (anchor ? 0x10000UL : 0x20000UL));
                }
            }
            if (!ShowsGutterFor(line, absRow, cursorAbsoluteRow))
            {
                continue;
            }
            lastContentRow = sr;
            float y = (float)(sr * CellHeightForTest);

            if (ShowLineTimestamp && line.Timestamp is { } ts)
            {
                ReadOnlySpan<char> stampSpan = FormatGutterTimestamp(ts, stampBuffer, ShowLineTimestampMillis);
                if (SetGutterTextSlot(
                    arena,
                    pipeline,
                    usedTextNodes++,
                    stampSpan,
                    new(0f, y, (float)g.TimeWidth, (float)CellHeightForTest),
                    dim.Packed,
                    gutterStyle))
                {
                    changed = true;
                }
            }
            if (ShowLineNumber)
            {
                ReadOnlySpan<char> numSpan = FormatGutterLineNumber(absRow, numberBuffer);
                if (SetGutterTextSlot(
                    arena,
                    pipeline,
                    usedTextNodes++,
                    numSpan,
                    new((float)g.NumberLeft, y, (float)g.NumberWidth, (float)CellHeightForTest),
                    dim.Packed,
                    gutterStyle))
                {
                    changed = true;
                }
            }
        }
        MixHash(ref vectorHash, unchecked((ulong)lastContentRow));

        // 隐藏多余的侧栏文本槽位。
        for (int i = usedTextNodes; i < _gutterTextPool.Count; i++)
        {
            if (ClearGutterTextSlot(arena, pipeline, i))
            {
                changed = true;
            }
        }

        if (lastContentRow < 0)
        {
            if (_hasGutterVectorSpec)
            {
                _hasGutterVectorSpec = false;
                _lastGutterVectorHash = 0UL;
                VectorPathTable.For(arena).Set(arena, _gutterVectorNode, null);
                changed = true;
            }
            return changed;
        }

        if (!force && _hasGutterVectorSpec && _lastGutterVectorHash == vectorHash)
        {
            return changed;
        }

        var gutterLayers = new List<VectorPathLayer>(8);
        double contentBottom = (lastContentRow + 1) * CellHeightForTest;

        // OSC 133 命令标记小三角。
        if (Emulator.HasPromptMarks)
        {
            float left = (float)(Math.Floor(g.CommandMarkLeft + g.CommandMarkWidth * 0.25) + 0.5);
            float right = (float)(Math.Floor(g.CommandMarkLeft + g.CommandMarkWidth * 0.75) + 0.5);
            float halfHeight = (float)Math.Max(3, Math.Floor(CellHeightForTest * 0.28));

            for (int sr = 0; sr < rows; sr++)
            {
                int absRow = _screenToAbs[sr];
                if (absRow < 0)
                {
                    continue;
                }
                TerminalRow line = screen.ViewLine(absRow);
                if (line.Mark != PromptMark.Prompt)
                {
                    continue;
                }
                float cy = (float)(Math.Floor(sr * CellHeightForTest + CellHeightForTest / 2) + 0.5);
                Rgba tint = line.ExitCode is not null and not 0 ? palette[9] : dim;
                VectorPath triangle = VectorPath.CreateBuilder(4)
                    .MoveTo(left, cy - halfHeight)
                    .LineTo(right, cy)
                    .LineTo(left, cy + halfHeight)
                    .Close()
                    .Build();
                gutterLayers.Add(new VectorPathLayer(
                    triangle,
                    ViewBoxWidth: gutterW,
                    ViewBoxHeight: gutterH,
                    FillRgba: tint.Packed,
                    UseCurrentColorForFill: false));
            }
        }

        // 折叠列：导引线 + 折叠方框（⊞ / ⊟）。
        if (ShowFoldMarker || ShowFoldGuideLine)
        {
            float cx = (float)(Math.Floor(g.FoldLeft + g.FoldWidth / 2) + 0.5);
            if (ShowFoldGuideLine)
            {
                Rgba lineColor = Blend(dim, palette.DefaultBackground, 0.4);
                float bottomY = (float)(Math.Floor(contentBottom - CellHeightForTest / 2) + 0.5);
                float endX = cx + (float)Math.Floor(g.FoldWidth / 2) - 1f;
                VectorPath guide = VectorPath.CreateBuilder(4)
                    .MoveTo(cx, 0f)
                    .LineTo(cx, bottomY)
                    .LineTo(endX, bottomY)
                    .Build();
                gutterLayers.Add(new VectorPathLayer(
                    guide,
                    ViewBoxWidth: gutterW,
                    ViewBoxHeight: gutterH,
                    FillRgba: 0u,
                    UseCurrentColorForFill: false,
                    StrokeRgba: lineColor.Packed,
                    UseCurrentColorForStroke: false,
                    StrokeWidth: 1f));
            }

            if (ShowFoldMarker)
            {
                int box = g.FoldBoxSize(CellHeightForTest);
                int half = (box - 1) / 2;
                float boxSize = box - 1;
                for (int sr = 0; sr < rows; sr++)
                {
                    int absRow = _screenToAbs[sr];
                    if (absRow < 0)
                    {
                        continue;
                    }
                    bool anchor = _foldModel.IsAnchor(screen, absRow);
                    bool hover = !anchor && absRow == _foldHoverAbs;
                    if (!anchor && !hover)
                    {
                        continue;
                    }

                    float cy = (float)(Math.Floor(sr * CellHeightForTest + CellHeightForTest / 2) + 0.5);
                    float left = cx - half;
                    float top = cy - half;
                    float right = left + boxSize;
                    float bottom = top + boxSize;

                    VectorPath boxPath = VectorPath.CreateBuilder(5)
                        .MoveTo(left, top)
                        .LineTo(right, top)
                        .LineTo(right, bottom)
                        .LineTo(left, bottom)
                        .Close()
                        .Build();
                    gutterLayers.Add(new VectorPathLayer(
                        boxPath,
                        ViewBoxWidth: gutterW,
                        ViewBoxHeight: gutterH,
                        FillRgba: palette.DefaultBackground.Packed,
                        UseCurrentColorForFill: false,
                        StrokeRgba: dim.Packed,
                        UseCurrentColorForStroke: false,
                        StrokeWidth: 1f));

                    VectorPathBuilder sign = VectorPath.CreateBuilder(4)
                        .MoveTo(left + 2f, cy)
                        .LineTo(right - 2f, cy);
                    if (anchor)
                    {
                        sign.MoveTo(cx, top + 2f)
                            .LineTo(cx, bottom - 2f);
                    }
                    gutterLayers.Add(new VectorPathLayer(
                        sign.Build(),
                        ViewBoxWidth: gutterW,
                        ViewBoxHeight: gutterH,
                        FillRgba: 0u,
                        UseCurrentColorForFill: false,
                        StrokeRgba: dim.Packed,
                        UseCurrentColorForStroke: false,
                        StrokeWidth: 1f));
                }
            }
        }

        if (gutterLayers.Count > 0)
        {
            var vecRect = new LayoutRect(0f, 0f, gutterW, gutterH);
            if (_lastGutterVectorRect != vecRect)
            {
                _lastGutterVectorRect = vecRect;
                SetAbsoluteNodeRect(arena, _gutterVectorNode, vecRect);
            }
            VectorPathTable.For(arena).Set(arena, _gutterVectorNode, new NodeVectorPathSpec([.. gutterLayers]));
            _hasGutterVectorSpec = true;
            _lastGutterVectorHash = vectorHash;
            changed = true;
        }
        else if (_hasGutterVectorSpec)
        {
            _hasGutterVectorSpec = false;
            _lastGutterVectorHash = 0UL;
            VectorPathTable.For(arena).Set(arena, _gutterVectorNode, null);
            changed = true;
        }
        else
        {
            _lastGutterVectorHash = vectorHash;
        }
        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixHash(ref ulong hash, ulong value)
    {
        hash ^= value;
        hash *= 1099511628211UL;
    }

    private bool SetGutterTextSlot(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        int index,
        ReadOnlySpan<char> textSpan,
        LayoutRect rect,
        uint colorRgba,
        TextParagraphStyle style)
    {
        bool changed = false;
        while (_gutterTextPool.Count <= index)
        {
            NodeId node = arena.CreateNode(ElementTag.Text, $"GutterText_{_gutterTextPool.Count}");
            arena.SetBoundaries(node, NodeBoundaryFlags.IgnoreHitTest);
            LayoutStyleTable.Edit(arena, node).Position = PositionType.Absolute;
            arena.InsertBefore(_gutterLayerNode, node, _gutterVectorNode);
            _gutterTextPool.Add(node);
            _gutterTextRects.Add(default);
            _gutterTextColors.Add(0u);
            _gutterTextFontSizes.Add(0f);
            _gutterTextStyles.Add(null);
            changed = true;
        }
        NodeId target = _gutterTextPool[index];
        float fontSize = (float)FontSize;
        if (_gutterTextRects[index] != rect
            || _gutterTextColors[index] != colorRgba
            || _gutterTextFontSizes[index] != fontSize)
        {
            _gutterTextRects[index] = rect;
            _gutterTextColors[index] = colorRgba;
            _gutterTextFontSizes[index] = fontSize;
            SetAbsoluteBoxStyle(arena, target, rect, new StyleDeclaration
            {
                Color = ColorRgba.FromPacked(colorRgba),
                FontSize = fontSize,
            });
            changed = true;
        }
        string? existingText = arena.GetText(target);
        if (existingText is null || !existingText.AsSpan().SequenceEqual(textSpan))
        {
            arena.SetText(target, new string(textSpan));
            changed = true;
        }
        if (!ReferenceEquals(_gutterTextStyles[index], style))
        {
            _gutterTextStyles[index] = style;
            pipeline?.SetNodeTextStyle(target, style);
            changed = true;
        }
        return changed;
    }

    private bool ClearGutterTextSlot(NodeArena arena, RenderFramePipeline? pipeline, int index)
    {
        NodeId node = _gutterTextPool[index];
        if (node.IsNone || !arena.IsAlive(node))
        {
            return false;
        }
        bool changed = false;
        if (arena.GetText(node) is not null)
        {
            arena.SetText(node, null);
            changed = true;
        }
        if (_gutterTextStyles[index] is not null)
        {
            _gutterTextStyles[index] = null;
            pipeline?.SetNodeTextStyle(node, null);
            changed = true;
        }
        if (_gutterTextRects[index] != default)
        {
            _gutterTextRects[index] = default;
            _gutterTextColors[index] = 0u;
            _gutterTextFontSizes[index] = 0f;
            SetAbsoluteNodeRect(arena, node, default);
            changed = true;
        }
        return changed;
    }

    private bool HideGutterNodes(NodeArena arena, RenderFramePipeline? pipeline)
    {
        if (_gutterWasHidden)
        {
            return false;
        }
        _gutterWasHidden = true;
        bool changed = false;
        for (int i = 0; i < _gutterTextPool.Count; i++)
        {
            if (ClearGutterTextSlot(arena, pipeline, i))
            {
                changed = true;
            }
        }
        if (_hasGutterVectorSpec && !_gutterVectorNode.IsNone && arena.IsAlive(_gutterVectorNode))
        {
            _hasGutterVectorSpec = false;
            _lastGutterVectorHash = 0UL;
            VectorPathTable.For(arena).Set(arena, _gutterVectorNode, null);
            changed = true;
        }
        return changed;
    }

    // ---- 光标 / 幽灵文本 / IME 预编辑叠加层同步 -----------------------------

    private void SyncOverlayNodes(NodeArena arena, RenderFramePipeline? pipeline)
    {
        if (_cursorOverlayNode.IsNone || !arena.IsAlive(_cursorOverlayNode))
        {
            return;
        }

        _cursorShapeDrawn = false;
        _cursorHasInvertedChar = false;
        _cursorHasInvertedGeo = false;
        _preeditCaretDrawn = false;
        _preeditCaretHasInvertedChar = false;

        if (_scrollOffset != 0)
        {
            HideNormalCursorAndGhost(arena, pipeline);
            HidePreeditNodes(arena, pipeline);
            return;
        }

        TerminalScreen screen = Emulator.Screen;
        TerminalPalette palette = Emulator.Palette;
        RefreshPixelGrid();
        BuildScreenRowMap(screen, screen.Rows);

        float originX = (float)(ContentPadding + GutterWidth());
        float originY = (float)ContentPadding;

        if (_preeditRuns is { Length: > 0 })
        {
            HideNormalCursorAndGhost(arena, pipeline);
            SyncPreeditNodes(arena, pipeline, screen, palette, screen.Columns, originX, originY);
        }
        else
        {
            HidePreeditNodes(arena, pipeline);
            SyncCursorNodes(arena, pipeline, screen, palette, originX, originY);
            SyncGhostTextNode(arena, pipeline, screen, palette, screen.Columns, originX, originY);
        }
    }

    private void SyncCursorNodes(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        TerminalScreen screen,
        TerminalPalette palette,
        float originX,
        float originY)
    {
        if (!Emulator.Modes.CursorVisible)
        {
            HideNodeVisual(arena, pipeline, _cursorShapeNode);
            HideNodeVisual(arena, pipeline, _cursorCharNode);
            HidePathNode(arena, _cursorGeoNode);
            return;
        }

        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            HideNodeVisual(arena, pipeline, _cursorShapeNode);
            HideNodeVisual(arena, pipeline, _cursorCharNode);
            HidePathNode(arena, _cursorGeoNode);
            return;
        }

        double y = screenRow * CellHeightForTest;
        LayoutRect cellRect = CellRect(screen.CursorX, 1, y);
        bool blinkVisible = IsCursorCurrentlyVisible();
        bool solidBlock = ConfigureCursorShapeNode(
            arena,
            _cursorShapeNode,
            cellRect,
            originX,
            originY,
            palette.CursorColor,
            blinkVisible,
            out _cursorTx,
            out _cursorTy);
        _cursorShapeDrawn = true;

        if (!solidBlock)
        {
            HideNodeVisual(arena, pipeline, _cursorCharNode);
            HidePathNode(arena, _cursorGeoNode);
            return;
        }

        // 实心块状光标压住的字形用背景色重绘以保证对比度。
        TerminalCell cell = screen.GetCell(screen.CursorX, screen.CursorY);
        if (cell.Rune == 0 || cell.Rune == ' ' || (cell.Flags & CellFlags.Invisible) != 0)
        {
            HideNodeVisual(arena, pipeline, _cursorCharNode);
            HidePathNode(arena, _cursorGeoNode);
            return;
        }

        if (cell.Combining is null && TerminalGeometryGlyphs.IsSupported(cell.Rune))
        {
            HideNodeVisual(arena, pipeline, _cursorCharNode);
            var layers = new List<VectorPathLayer>(1);
            TerminalGeometryGlyphs.AppendLayers(
                layers,
                new(0f, 0f, cellRect.Width, cellRect.Height),
                cellRect.Width,
                cellRect.Height,
                _pixels,
                cell.Rune,
                palette.DefaultBackground);
            SetAbsoluteNodeRect(arena, _cursorGeoNode, new(0f, 0f, cellRect.Width, cellRect.Height));
            VectorPathTable.For(arena).Set(arena, _cursorGeoNode, new NodeVectorPathSpec([.. layers]));
            StyleResolver.SetInlineTransform(arena, _cursorGeoNode, originX + cellRect.X, originY + cellRect.Y, blinkVisible ? 1f : 0f);
            _cursorHasInvertedGeo = true;
        }
        else
        {
            HidePathNode(arena, _cursorGeoNode);
            SetAbsoluteBoxStyle(arena, _cursorCharNode, new(0f, 0f, cellRect.Width, cellRect.Height), new StyleDeclaration
            {
                Color = ColorRgba.FromPacked(palette.DefaultBackground.Packed),
                FontSize = (float)FontSize,
                TranslateX = originX + cellRect.X,
                TranslateY = originY + cellRect.Y,
                Opacity = blinkVisible ? 1f : 0f,
            });
            arena.SetText(_cursorCharNode, cell.GetText());
            TextParagraphStyle plainStyle = GetPlainTextStyle();
            if (!ReferenceEquals(_cursorCharAppliedStyle, plainStyle))
            {
                _cursorCharAppliedStyle = plainStyle;
                pipeline?.SetNodeTextStyle(_cursorCharNode, plainStyle);
            }
            _cursorHasInvertedChar = true;
        }
    }

    private bool ConfigureCursorShapeNode(
        NodeArena arena,
        NodeId node,
        LayoutRect cellRect,
        float originX,
        float originY,
        Rgba cursorColor,
        bool visible,
        out float tx,
        out float ty)
    {
        float opacity = visible ? 1f : 0f;

        if (!_hasFocus && CursorStyle is not ("bar" or "underline"))
        {
            // 未聚焦块状光标画空心轮廓，使光标位置保持可见且不遮挡文字。
            tx = originX + cellRect.X;
            ty = originY + cellRect.Y;
            ApplyCursorBoxOrTransform(arena, node, cellRect.Width, cellRect.Height, 1f, 0u, cursorColor.Packed, tx, ty, opacity);
            return false;
        }

        Rgba color = _hasFocus
            ? cursorColor
            : new((byte)((cursorColor.A * 115 + 127) / 255), cursorColor.R, cursorColor.G, cursorColor.B);

        switch (CursorStyle)
        {
            case "bar":
                {
                    LayoutRect bar = _pixels.Snap(new LayoutRect(
                        cellRect.X,
                        cellRect.Y,
                        (float)Math.Max(1.5, CellWidthForTest * 0.15),
                        cellRect.Height));
                    tx = originX + bar.X;
                    ty = originY + bar.Y;
                    ApplyCursorBoxOrTransform(arena, node, bar.Width, bar.Height, 0f, color.Packed, 0u, tx, ty, opacity);
                    return false;
                }
            case "underline":
                {
                    LayoutRect ul = _pixels.Snap(new LayoutRect(
                        cellRect.X,
                        cellRect.Bottom - 2f,
                        cellRect.Width,
                        2f));
                    tx = originX + ul.X;
                    ty = originY + ul.Y;
                    ApplyCursorBoxOrTransform(arena, node, ul.Width, ul.Height, 0f, color.Packed, 0u, tx, ty, opacity);
                    return false;
                }
            default: // block
                {
                    tx = originX + cellRect.X;
                    ty = originY + cellRect.Y;
                    ApplyCursorBoxOrTransform(arena, node, cellRect.Width, cellRect.Height, 0f, color.Packed, 0u, tx, ty, opacity);
                    return true;
                }
        }
    }

    private void ApplyCursorBoxOrTransform(
        NodeArena arena,
        NodeId node,
        float width,
        float height,
        float borderWidth,
        uint bgPacked,
        uint borderPacked,
        float tx,
        float ty,
        float opacity)
    {
        var key = (node, width, height, borderWidth, bgPacked, borderPacked);
        ref var cached = ref (node == _preeditCaretNode ? ref _lastPreeditCaretVisual : ref _lastCursorShapeVisual);
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        ref NodeVisualStyle vis = ref arena.GetVisualStyle(node);
        if (cached == key
            && spec.Width == width
            && spec.Height == height
            && vis.BackgroundRgba == bgPacked
            && vis.BorderColorRgba == borderPacked)
        {
            StyleResolver.SetInlineTransform(arena, node, tx, ty, opacity);
            return;
        }

        cached = key;
        SetAbsoluteBoxStyle(arena, node, new(0f, 0f, width, height), new StyleDeclaration
        {
            Border = borderWidth > 0f ? EdgeInsets.All(borderWidth) : EdgeInsets.Zero,
            Background = ColorRgba.FromPacked(bgPacked),
            BorderColor = ColorRgba.FromPacked(borderPacked),
            TranslateX = tx,
            TranslateY = ty,
            Opacity = opacity,
        });
    }

    private void ApplyCursorBlinkCompositorTransform(NodeArena arena)
    {
        float opacity = IsCursorCurrentlyVisible() ? 1f : 0f;
        if (_cursorShapeDrawn && !_cursorShapeNode.IsNone && arena.IsAlive(_cursorShapeNode))
        {
            StyleResolver.SetInlineTransform(arena, _cursorShapeNode, _cursorTx, _cursorTy, opacity);
            if (_cursorHasInvertedChar && !_cursorCharNode.IsNone && arena.IsAlive(_cursorCharNode))
            {
                StyleResolver.SetInlineTransform(arena, _cursorCharNode, _cursorTx, _cursorTy, opacity);
            }
            if (_cursorHasInvertedGeo && !_cursorGeoNode.IsNone && arena.IsAlive(_cursorGeoNode))
            {
                StyleResolver.SetInlineTransform(arena, _cursorGeoNode, _cursorTx, _cursorTy, opacity);
            }
        }
        if (_preeditCaretDrawn && !_preeditCaretNode.IsNone && arena.IsAlive(_preeditCaretNode))
        {
            StyleResolver.SetInlineTransform(arena, _preeditCaretNode, _preeditCaretTx, _preeditCaretTy, opacity);
            if (_preeditCaretHasInvertedChar && !_preeditCaretCharNode.IsNone && arena.IsAlive(_preeditCaretCharNode))
            {
                StyleResolver.SetInlineTransform(arena, _preeditCaretCharNode, _preeditCaretTx, _preeditCaretTy, opacity);
            }
        }
    }

    private bool IsCursorCurrentlyVisible() =>
        !(_hasFocus && (CursorBlink || Emulator.Modes.CursorBlink) && !_cursorBlinkVisible);

    private void SyncGhostTextNode(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        TerminalScreen screen,
        TerminalPalette palette,
        int cols,
        float originX,
        float originY)
    {
        string? ghost = CurrentGhostRemainder();
        if (string.IsNullOrEmpty(ghost) || screen.CursorX >= cols)
        {
            HideNodeVisual(arena, pipeline, _ghostTextNode);
            return;
        }
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            HideNodeVisual(arena, pipeline, _ghostTextNode);
            return;
        }
        float x = originX + (float)(screen.CursorX * CellWidthForTest);
        float y = originY + (float)(screenRow * CellHeightForTest);
        float maxW = MathF.Max(1f, (float)((cols - screen.CursorX) * CellWidthForTest));
        float h = (float)CellHeightForTest;

        Rgba fg = palette.DefaultForeground with { A = 0x66 };
        SetAbsoluteBoxStyle(arena, _ghostTextNode, new(x, y, maxW, h), new StyleDeclaration
        {
            Color = ColorRgba.FromPacked(fg.Packed),
            FontSize = (float)FontSize,
        });
        arena.SetText(_ghostTextNode, ghost);
        TextParagraphStyle plainStyle = GetPlainTextStyle();
        if (!ReferenceEquals(_ghostTextAppliedStyle, plainStyle))
        {
            _ghostTextAppliedStyle = plainStyle;
            pipeline?.SetNodeTextStyle(_ghostTextNode, plainStyle);
        }
        if (pipeline?.GetNodeClip(_ghostTextNode) is not { Enabled: true })
        {
            pipeline?.SetNodeClip(_ghostTextNode, true);
        }
    }

    private void SyncPreeditNodes(
        NodeArena arena,
        RenderFramePipeline? pipeline,
        TerminalScreen screen,
        TerminalPalette palette,
        int cols,
        float originX,
        float originY)
    {
        if (_preeditRuns is not { Length: > 0 } runs || screen.CursorX >= cols)
        {
            HidePreeditNodes(arena, pipeline);
            return;
        }
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            HidePreeditNodes(arena, pipeline);
            return;
        }
        _preeditWasVisible = true;

        double y = screenRow * CellHeightForTest;
        float x = (float)(screen.CursorX * CellWidthForTest);
        float clipWidth = MathF.Max(1f, (float)((cols - screen.CursorX) * CellWidthForTest));
        float cellHeight = (float)CellHeightForTest;
        int visibleCols = Math.Max(1, Math.Min(_preeditColumns, cols - screen.CursorX));

        SetAbsoluteNodeRect(arena, _preeditHostNode, new(originX + x, originY + (float)y, clipWidth, cellHeight));

        // 组字底不透明（压在正文之上防止重影）。
        LayoutRect bgCell = CellRect(screen.CursorX, visibleCols, y);
        SetAbsoluteBoxStyle(arena, _preeditBgNode, new(0f, 0f, bgCell.Width, bgCell.Height), new StyleDeclaration
        {
            Background = ColorRgba.FromPacked(palette.DefaultBackground.Packed),
        });

        // 组字串文本。
        Rgba fg = palette.DefaultForeground;
        SetAbsoluteBoxStyle(arena, _preeditTextNode, new(0f, 0f, bgCell.Width, cellHeight), new StyleDeclaration
        {
            Color = ColorRgba.FromPacked(fg.Packed),
            FontSize = (float)FontSize,
        });
        arena.SetText(_preeditTextNode, PreeditTextForTest);
        TextParagraphStyle plainPreeditStyle = GetPlainTextStyle();
        if (!ReferenceEquals(_preeditTextAppliedStyle, plainPreeditStyle))
        {
            _preeditTextAppliedStyle = plainPreeditStyle;
            pipeline?.SetNodeTextStyle(_preeditTextNode, plainPreeditStyle);
        }

        // 下方 2px 下划线。
        LayoutRect ulRect = _pixels.Snap(new LayoutRect(
            x,
            (float)(y + CellHeightForTest - 2.0),
            (float)(visibleCols * CellWidthForTest),
            2f));
        SetAbsoluteBoxStyle(arena, _preeditUnderlineNode, new(0f, ulRect.Y - (float)y, ulRect.Width, ulRect.Height), new StyleDeclaration
        {
            Background = ColorRgba.FromPacked(fg.Packed),
        });

        // 组字插入符。
        if (!Emulator.Modes.CursorVisible || screen.CursorX + PreeditCaretColumnForTest >= cols)
        {
            HideNodeVisual(arena, pipeline, _preeditCaretNode);
            HideNodeVisual(arena, pipeline, _preeditCaretCharNode);
            return;
        }

        LayoutRect caretCell = CellRect(screen.CursorX + PreeditCaretColumnForTest, 1, y);
        LayoutRect localCaretCell = new(caretCell.X - x, caretCell.Y - (float)y, caretCell.Width, caretCell.Height);
        bool visible = IsCursorCurrentlyVisible();
        bool isBlock = ConfigureCursorShapeNode(
            arena,
            _preeditCaretNode,
            localCaretCell,
            0f,
            0f,
            palette.CursorColor,
            visible,
            out _preeditCaretTx,
            out _preeditCaretTy);
        _preeditCaretDrawn = true;

        if (!isBlock)
        {
            HideNodeVisual(arena, pipeline, _preeditCaretCharNode);
            return;
        }

        foreach ((string text, int column) in runs)
        {
            if (column == PreeditCaretColumnForTest)
            {
                SetAbsoluteBoxStyle(arena, _preeditCaretCharNode, new(0f, 0f, localCaretCell.Width, localCaretCell.Height), new StyleDeclaration
                {
                    Color = ColorRgba.FromPacked(palette.DefaultBackground.Packed),
                    FontSize = (float)FontSize,
                    TranslateX = _preeditCaretTx,
                    TranslateY = _preeditCaretTy,
                    Opacity = visible ? 1f : 0f,
                });
                arena.SetText(_preeditCaretCharNode, text);
                if (!ReferenceEquals(_preeditCaretCharAppliedStyle, plainPreeditStyle))
                {
                    _preeditCaretCharAppliedStyle = plainPreeditStyle;
                    pipeline?.SetNodeTextStyle(_preeditCaretCharNode, plainPreeditStyle);
                }
                _preeditCaretHasInvertedChar = true;
                return;
            }
        }
        HideNodeVisual(arena, pipeline, _preeditCaretCharNode);
    }

    private void HideNormalCursorAndGhost(NodeArena arena, RenderFramePipeline? pipeline)
    {
        HideNodeVisual(arena, pipeline, _cursorShapeNode);
        HideNodeVisual(arena, pipeline, _cursorCharNode);
        HidePathNode(arena, _cursorGeoNode);
        HideNodeVisual(arena, pipeline, _ghostTextNode);
    }

    private void HidePreeditNodes(NodeArena arena, RenderFramePipeline? pipeline)
    {
        if (!_preeditWasVisible)
        {
            return;
        }
        _preeditWasVisible = false;
        SetAbsoluteNodeRect(arena, _preeditHostNode, default);
        HideNodeVisual(arena, pipeline, _preeditBgNode);
        HideNodeVisual(arena, pipeline, _preeditTextNode);
        HideNodeVisual(arena, pipeline, _preeditUnderlineNode);
        HideNodeVisual(arena, pipeline, _preeditCaretNode);
        HideNodeVisual(arena, pipeline, _preeditCaretCharNode);
    }

    private static readonly StyleDeclaration HiddenVisualStyle = new()
    {
        Width = 0f,
        Height = 0f,
        Border = EdgeInsets.Zero,
        Background = ColorRgba.FromPacked(0u),
        BorderColor = ColorRgba.FromPacked(0u),
        TranslateX = 0f,
        TranslateY = 0f,
        Opacity = 0f,
    };

    private void HideNodeVisual(NodeArena arena, RenderFramePipeline? pipeline, NodeId node)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        if (node == _cursorShapeNode)
        {
            _lastCursorShapeVisual = default;
        }
        else if (node == _preeditCaretNode)
        {
            _lastPreeditCaretVisual = default;
        }
        else if (node == _cursorCharNode)
        {
            _cursorCharAppliedStyle = null;
        }
        else if (node == _ghostTextNode)
        {
            _ghostTextAppliedStyle = null;
        }
        else if (node == _preeditTextNode)
        {
            _preeditTextAppliedStyle = null;
        }
        else if (node == _preeditCaretCharNode)
        {
            _preeditCaretCharAppliedStyle = null;
        }

        ref NodeVisualStyle vis = ref arena.GetVisualStyle(node);
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        bool changed = vis.BackgroundRgba != 0u
            || vis.BorderColorRgba != 0u
            || spec.Border != EdgeInsets.Zero
            || spec.Width != 0f
            || spec.Height != 0f
            || vis.Opacity != 0f;
        if (arena.GetText(node) is not null)
        {
            arena.SetText(node, null);
        }
        if (pipeline?.GetNodeTextStyle(node) is not null)
        {
            pipeline.SetNodeTextStyle(node, null);
        }
        if (changed)
        {
            SetAbsoluteLayoutBox(arena, node, default);
            StyleResolver.SetInlineStyle(arena, node, HiddenVisualStyle);
            arena.MarkDirty(node, DirtyFlags.Paint);
        }
    }

    private static void HidePathNode(NodeArena arena, NodeId node)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        if (table is not null && table.TryGet(arena, node, out _))
        {
            table.Set(arena, node, null);
        }
    }

    private static void SetAbsoluteLayoutBox(NodeArena arena, NodeId node, LayoutRect rect)
    {
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, node);
        ext.Position = PositionType.Absolute;
        ext.InsetLeft = LayoutLength.Px(rect.X);
        ext.InsetTop = LayoutLength.Px(rect.Y);
        ext.Width = LayoutLength.Px(MathF.Max(0f, rect.Width));
        ext.Height = LayoutLength.Px(MathF.Max(0f, rect.Height));
    }

    private static void SetAbsoluteBoxStyle(NodeArena arena, NodeId node, LayoutRect rect, StyleDeclaration style)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        float w = MathF.Max(0f, rect.Width);
        float h = MathF.Max(0f, rect.Height);
        SetAbsoluteLayoutBox(arena, node, rect);
        style.Width = w;
        style.Height = h;
        StyleResolver.SetInlineStyle(arena, node, style);
    }

    private static void SetAbsoluteNodeRect(NodeArena arena, NodeId node, LayoutRect rect)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        float w = MathF.Max(0f, rect.Width);
        float h = MathF.Max(0f, rect.Height);
        SetAbsoluteLayoutBox(arena, node, rect);
        StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration
        {
            Width = w,
            Height = h,
            PointerEvents = CssPointerEvents.None,
        });
    }

    // ---- 行节点池槽位（背景 Div 池 + 文本 Text + 制表符 Path）---------------

    private sealed class RowVisualSlot
    {
        private NodeId _rowNode = NodeId.None;
        private NodeId _bgHostNode = NodeId.None;
        private NodeId _pathNode = NodeId.None;
        private string _name = string.Empty;
        private readonly List<NodeId> _bgNodes = [];
        private readonly List<LayoutRect> _bgRects = [];
        private readonly List<uint> _bgColors = [];
        private readonly List<NodeId> _textNodes = [];
        private readonly List<LayoutRect> _textRects = [];
        private readonly List<float> _textFontSizes = [];
        private readonly List<uint> _textColors = [];
        private readonly List<TextParagraphStyle?> _textStyles = [];
        private LayoutRect _lastRowRect;
        private LayoutRect _lastPathRect;
        private bool _hidden;

        // 增量快照缓存：未变化行直接跳过正则/语义扫描、Span 分配与节点同步。
        private int _snapshotEpoch;
        private TerminalCell[] _cachedCells = [];
        private int _cachedCols;
        private int _cachedCellCount;
        private (int From, int To)[] _cachedSelSpans = [];
        private int _cachedSelSpanCount;
        private bool _hadLinks;
        private bool _hadSearchOrMatch;

        public int LastBackgroundRectCount { get; set; }

        public bool MatchesSnapshot(
            int epoch,
            TerminalRow line,
            int cols,
            ReadOnlySpan<(int From, int To)> rowSelectionSpans,
            bool hasSearch,
            bool hasSelectionMatch)
        {
            if (_hidden
                || _snapshotEpoch != epoch
                || _hadLinks
                || line.HasLinks
                || _hadSearchOrMatch
                || hasSearch
                || hasSelectionMatch
                || _cachedCols != cols
                || _cachedSelSpanCount != rowSelectionSpans.Length)
            {
                return false;
            }

            int cellCount = Math.Min(cols, line.Span.Length);
            if (_cachedCellCount != cellCount)
            {
                return false;
            }

            if (rowSelectionSpans.Length > 0
                && !_cachedSelSpans.AsSpan(0, rowSelectionSpans.Length).SequenceEqual(rowSelectionSpans))
            {
                return false;
            }

            return MemoryMarshal.AsBytes(line.Span[..cellCount])
                .SequenceEqual(MemoryMarshal.AsBytes(_cachedCells.AsSpan(0, cellCount)));
        }

        public void RecordSnapshot(
            int epoch,
            TerminalRow line,
            int cols,
            ReadOnlySpan<(int From, int To)> rowSelectionSpans,
            bool hasSearchOrMatch)
        {
            int cellCount = Math.Min(cols, line.Span.Length);
            if (_cachedCells.Length < cellCount)
            {
                _cachedCells = new TerminalCell[Math.Max(cols, cellCount)];
            }
            line.Span[..cellCount].CopyTo(_cachedCells);

            if (rowSelectionSpans.Length > 0)
            {
                if (_cachedSelSpans.Length < rowSelectionSpans.Length)
                {
                    _cachedSelSpans = new (int From, int To)[Math.Max(4, rowSelectionSpans.Length)];
                }
                rowSelectionSpans.CopyTo(_cachedSelSpans);
            }

            _snapshotEpoch = epoch;
            _cachedCols = cols;
            _cachedCellCount = cellCount;
            _cachedSelSpanCount = rowSelectionSpans.Length;
            _hadLinks = line.HasLinks;
            _hadSearchOrMatch = hasSearchOrMatch;
        }

        public void EnsureCreated(NodeArena arena, NodeId parent, string name, bool isolateRowLayout = false)
        {
            if (!_rowNode.IsNone && arena.IsAlive(_rowNode))
            {
                return;
            }
            _name = name;
            _rowNode = arena.CreateNode(ElementTag.Div, name);
            NodeBoundaryFlags rowFlags = isolateRowLayout
                ? (NodeBoundaryFlags.RelayoutBoundary | NodeBoundaryFlags.IgnoreHitTest)
                : NodeBoundaryFlags.IgnoreHitTest;
            arena.SetBoundaries(_rowNode, rowFlags);
            LayoutStyleTable.Edit(arena, _rowNode).Position = PositionType.Absolute;
            arena.AppendChild(parent, _rowNode);

            // 顺序决定绘制层序：背景矩形（底层） -> 文本段 -> 制表符矢量路径。
            _bgHostNode = arena.CreateNode(ElementTag.Div, name + "_Bg");
            arena.SetBoundaries(_bgHostNode, NodeBoundaryFlags.IgnoreHitTest);
            ref ExtendedLayoutStyle bgExt = ref LayoutStyleTable.Edit(arena, _bgHostNode);
            bgExt.Position = PositionType.Absolute;
            bgExt.SetInset(LayoutLength.Px(0f));
            arena.AppendChild(_rowNode, _bgHostNode);

            _textNodes.Clear();
            _textRects.Clear();
            _textFontSizes.Clear();
            _textColors.Clear();
            _textStyles.Clear();
            NodeId primaryText = arena.CreateNode(ElementTag.Text, name + "_Text");
            arena.SetBoundaries(primaryText, NodeBoundaryFlags.IgnoreHitTest);
            LayoutStyleTable.Edit(arena, primaryText).Position = PositionType.Absolute;
            arena.AppendChild(_rowNode, primaryText);
            _textNodes.Add(primaryText);
            _textRects.Add(default);
            _textFontSizes.Add(0f);
            _textColors.Add(0u);
            _textStyles.Add(null);

            _pathNode = arena.CreateNode(ElementTag.Path, name + "_Path");
            arena.SetBoundaries(_pathNode, NodeBoundaryFlags.IgnoreHitTest);
            LayoutStyleTable.Edit(arena, _pathNode).Position = PositionType.Absolute;
            arena.AppendChild(_rowNode, _pathNode);

            _lastRowRect = default;
            _lastPathRect = default;
            _hidden = false;
            _snapshotEpoch = 0;
        }

        public void SetRowRect(NodeArena arena, LayoutRect rect)
        {
            _hidden = false;
            if (_lastRowRect != rect)
            {
                _lastRowRect = rect;
                SetAbsoluteNodeRect(arena, _rowNode, rect);
            }
        }

        public void SyncBackgroundRects(
            NodeArena arena,
            List<BgRun> runs,
            LayoutRect rowSnapped,
            double contentY,
            VelaTerminalControl owner)
        {
            for (int i = 0; i < runs.Count; i++)
            {
                BgRun run = runs[i];
                LayoutRect snapped = owner.CellRect(run.StartCol, run.EndCol - run.StartCol, contentY);
                var localRect = new LayoutRect(
                    snapped.X - rowSnapped.X,
                    snapped.Y - rowSnapped.Y,
                    snapped.Width,
                    snapped.Height);

                while (_bgNodes.Count <= i)
                {
                    NodeId bgNode = arena.CreateNode(ElementTag.Div, "TermBgRun");
                    arena.SetBoundaries(bgNode, NodeBoundaryFlags.IgnoreHitTest);
                    LayoutStyleTable.Edit(arena, bgNode).Position = PositionType.Absolute;
                    arena.AppendChild(_bgHostNode, bgNode);
                    _bgNodes.Add(bgNode);
                    _bgRects.Add(default);
                    _bgColors.Add(0u);
                }

                NodeId target = _bgNodes[i];
                uint packed = run.Color.Packed;
                if (_bgRects[i] != localRect || _bgColors[i] != packed
                    || arena.GetVisualStyle(target).BackgroundRgba != packed)
                {
                    _bgRects[i] = localRect;
                    _bgColors[i] = packed;
                    SetAbsoluteBoxStyle(arena, target, localRect, new StyleDeclaration
                    {
                        Background = ColorRgba.FromPacked(packed),
                    });
                }
            }

            for (int i = runs.Count; i < _bgNodes.Count; i++)
            {
                NodeId unused = _bgNodes[i];
                if (_bgColors[i] != 0u || _bgRects[i] != default
                    || arena.GetVisualStyle(unused).BackgroundRgba != 0u)
                {
                    _bgColors[i] = 0u;
                    _bgRects[i] = default;
                    SetAbsoluteBoxStyle(arena, unused, default, new StyleDeclaration
                    {
                        Background = ColorRgba.FromPacked(0u),
                    });
                }
            }
        }

        public void SyncTextSegments(
            NodeArena arena,
            RenderFramePipeline? pipeline,
            List<RowTextSegment> segments,
            float fontSize,
            uint defaultFg,
            string primaryFontFamily,
            string[] fallbackChain,
            float lineHeightRatio,
            LayoutRect rowSnapped,
            float contentWidth,
            float height,
            VelaTerminalControl owner)
        {
            float headroom = (float)(owner.CellWidthForTest * 2.0);
            for (int i = 0; i < segments.Count; i++)
            {
                while (_textNodes.Count <= i)
                {
                    NodeId extra = arena.CreateNode(ElementTag.Text, $"{_name}_Text_{_textNodes.Count}");
                    arena.SetBoundaries(extra, NodeBoundaryFlags.IgnoreHitTest);
                    LayoutStyleTable.Edit(arena, extra).Position = PositionType.Absolute;
                    arena.InsertBefore(_rowNode, extra, _pathNode);
                    _textNodes.Add(extra);
                    _textRects.Add(default);
                    _textFontSizes.Add(0f);
                    _textColors.Add(0u);
                    _textStyles.Add(null);
                }

                RowTextSegment seg = segments[i];
                NodeId target = _textNodes[i];
                float x = seg.StartCol == 0
                    ? 0f
                    : (float)(owner._pixels.SnapX(seg.StartCol * owner.CellWidthForTest) - rowSnapped.X);
                float segWidth = segments.Count == 1 && seg.StartCol == 0
                    ? MathF.Max(1f, contentWidth + headroom)
                    : MathF.Max(1f, (float)(seg.ColSpan * owner.CellWidthForTest) + headroom);
                var rect = new LayoutRect(x, 0f, segWidth, height);

                ref NodeVisualStyle vis = ref arena.GetVisualStyle(target);
                if (_textRects[i] != rect
                    || _textFontSizes[i] != fontSize
                    || _textColors[i] != defaultFg
                    || vis.FontSize != fontSize
                    || vis.TextColorRgba != defaultFg)
                {
                    _textRects[i] = rect;
                    _textFontSizes[i] = fontSize;
                    _textColors[i] = defaultFg;
                    SetAbsoluteBoxStyle(arena, target, rect, new StyleDeclaration
                    {
                        FontSize = fontSize,
                        Color = ColorRgba.FromPacked(defaultFg),
                    });
                }

                arena.SetText(target, seg.PlainText);
                if (!MatchesAppliedParagraphStyle(_textStyles[i], primaryFontFamily, fallbackChain, lineHeightRatio, seg.Spans))
                {
                    var paragraphStyle = new TextParagraphStyle
                    {
                        FontFamily = primaryFontFamily,
                        FontFallbackChain = fallbackChain,
                        FontWeight = 400,
                        FontStyle = TextFontStyle.Normal,
                        LineHeight = lineHeightRatio,
                        MaxLines = 1,
                        Alignment = TextAlignment.Left,
                        BaselineAlignment = TextBaselineAlignment.Middle,
                        Spans = seg.Spans,
                    }.CreateImmutableSnapshot();
                    _textStyles[i] = paragraphStyle;
                    pipeline?.SetNodeTextStyle(target, paragraphStyle);
                }
                arena.MarkDirty(target, DirtyFlags.Paint);
            }

            for (int i = segments.Count; i < _textNodes.Count; i++)
            {
                ClearTextNode(arena, pipeline, i);
            }
        }

        private static bool MatchesAppliedParagraphStyle(
            TextParagraphStyle? existing,
            string primaryFontFamily,
            string[] fallbackChain,
            float lineHeightRatio,
            TextSpanRun[] spans)
        {
            if (existing is null
                || existing.LineHeight != lineHeightRatio
                || !string.Equals(existing.FontFamily, primaryFontFamily, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            IReadOnlyList<string>? existingFc = existing.FontFallbackChain;
            if (existingFc is null || existingFc.Count != fallbackChain.Length)
            {
                return false;
            }
            for (int i = 0; i < fallbackChain.Length; i++)
            {
                if (!string.Equals(existingFc[i], fallbackChain[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            IReadOnlyList<TextSpanRun>? existingSpans = existing.Spans;
            if (existingSpans is null || existingSpans.Count != spans.Length)
            {
                return false;
            }
            for (int i = 0; i < spans.Length; i++)
            {
                if (existingSpans[i] != spans[i])
                {
                    return false;
                }
            }

            return true;
        }

        public void ClearText(NodeArena arena, RenderFramePipeline? pipeline)
        {
            for (int i = 0; i < _textNodes.Count; i++)
            {
                ClearTextNode(arena, pipeline, i);
            }
        }

        private void ClearTextNode(NodeArena arena, RenderFramePipeline? pipeline, int index)
        {
            NodeId node = _textNodes[index];
            if (node.IsNone || !arena.IsAlive(node))
            {
                return;
            }
            if (arena.GetText(node) is not null)
            {
                arena.SetText(node, null);
            }
            if (_textStyles[index] is not null)
            {
                _textStyles[index] = null;
                pipeline?.SetNodeTextStyle(node, null);
            }
            if (_textRects[index] != default)
            {
                _textRects[index] = default;
                _textFontSizes[index] = 0f;
                _textColors[index] = 0u;
                SetAbsoluteNodeRect(arena, node, default);
            }
        }

        public void SyncVectorPath(NodeArena arena, NodeVectorPathSpec spec, float width, float height)
        {
            var rect = new LayoutRect(0f, 0f, width, height);
            if (_lastPathRect != rect)
            {
                _lastPathRect = rect;
                SetAbsoluteNodeRect(arena, _pathNode, rect);
            }
            VectorPathTable.For(arena).Set(arena, _pathNode, spec);
        }

        public void ClearVectorPath(NodeArena arena)
        {
            if (_pathNode.IsNone || !arena.IsAlive(_pathNode))
            {
                return;
            }
            VectorPathTable? table = VectorPathTable.TryGetFor(arena);
            if (table is not null && table.TryGet(arena, _pathNode, out _))
            {
                table.Set(arena, _pathNode, null);
            }
        }

        public bool Hide(NodeArena arena, RenderFramePipeline? pipeline)
        {
            if (_hidden || _rowNode.IsNone || !arena.IsAlive(_rowNode))
            {
                return false;
            }
            _hidden = true;
            _snapshotEpoch = 0;
            LastBackgroundRectCount = 0;
            ClearText(arena, pipeline);
            ClearVectorPath(arena);
            for (int i = 0; i < _bgNodes.Count; i++)
            {
                NodeId bgNode = _bgNodes[i];
                if (_bgColors[i] != 0u || _bgRects[i] != default
                    || arena.GetVisualStyle(bgNode).BackgroundRgba != 0u)
                {
                    _bgColors[i] = 0u;
                    _bgRects[i] = default;
                    SetAbsoluteBoxStyle(arena, bgNode, default, new StyleDeclaration
                    {
                        Background = ColorRgba.FromPacked(0u),
                    });
                }
            }
            return true;
        }

        public void ClearPipelineMetadata(RenderFramePipeline? pipeline)
        {
            if (pipeline is null)
            {
                return;
            }
            for (int i = 0; i < _textNodes.Count; i++)
            {
                _textStyles[i] = null;
                if (!_textNodes[i].IsNone)
                {
                    pipeline.SetNodeTextStyle(_textNodes[i], null);
                }
            }
        }
    }

    // ---- 每管线多终端钩子分发器（支持分屏里多个 VelaTerminalControl 共用同一管线）----

    private sealed class TerminalPipelineHooks
    {
        private static readonly ConditionalWeakTable<RenderFramePipeline, TerminalPipelineHooks> Table = new();

        private readonly RenderFramePipeline _pipeline;
        private readonly List<VelaTerminalControl> _controls = [];
        private readonly Action? _previousStyleHook;
        private readonly Action<DisplayList>? _previousOverlayHook;
        private bool _installed;

        private TerminalPipelineHooks(RenderFramePipeline pipeline)
        {
            _pipeline = pipeline;
            _previousStyleHook = pipeline.StyleRecalcHook;
            _previousOverlayHook = pipeline.OverlayPaintHook;
        }

        public static void Attach(RenderFramePipeline pipeline, VelaTerminalControl control)
        {
            TerminalPipelineHooks hooks = Table.GetValue(pipeline, static p => new TerminalPipelineHooks(p));
            if (!hooks._controls.Contains(control))
            {
                hooks._controls.Add(control);
            }
            hooks.EnsureInstalled();
        }

        public static void Detach(RenderFramePipeline pipeline, VelaTerminalControl control)
        {
            if (Table.TryGetValue(pipeline, out TerminalPipelineHooks? hooks))
            {
                hooks._controls.Remove(control);
            }
        }

        private void EnsureInstalled()
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            _pipeline.StyleRecalcHook = OnStyleRecalc;
            _pipeline.OverlayPaintHook = OnOverlayPaint;
        }

        private void OnStyleRecalc()
        {
            for (int i = 0; i < _controls.Count; i++)
            {
                _controls[i].OnBeforeFrameLayout();
            }
            _previousStyleHook?.Invoke();
        }

        private void OnOverlayPaint(DisplayList displayList)
        {
            _previousOverlayHook?.Invoke(displayList);
            for (int i = 0; i < _controls.Count; i++)
            {
                _controls[i].OnAfterFramePaint();
            }
        }
    }
}
