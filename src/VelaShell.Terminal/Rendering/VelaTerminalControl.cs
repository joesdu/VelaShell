using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.OutputRules;
using VelaShell.Core.Ssh;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Input;
using VelaShell.Terminal.Semantics;
using WowUI.Core;
using WowUI.Hosting;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Terminal.Rendering;

/// <summary>
/// 基于 WowUI（<see cref="NodeArena" /> + <see cref="RenderFramePipeline" />）的 GPU 终端组件。
/// 持有 <see cref="TerminalEmulator" />，按行使用 <see cref="TextSpanRun" /> 与矢量路径渲染屏幕缓冲，
/// 光标/幽灵/IME 预编辑落在独立叠加层上并走合成层零重绘闪烁，同时处理键盘、鼠标、剪贴板、IME 与无障碍语义。
/// 实现 <see cref="ITerminalEmulator" />，可直接接入 <see cref="SshTerminalBridge" /> 与宿主标签视图。
/// </summary>
public sealed partial class VelaTerminalControl : WowComponent, ITerminalEmulator
{
    private static readonly ILogger Log = AppLog.For("VelaTerminalControl");

    private const int WheelScrollLines = 3;
    private const int FastWheelScrollMultiplier = 5;

    /// <summary>与 <c>WowUIDesktopInputRouter</c> 对齐的单格滚轮像素量。</summary>
    public const float PixelsPerWheelNotch = 64f;

    // 客户端语义着色与用户输出规则共享的行级高亮缓存（命中路径经 span 零分配查表）。
    private readonly Dictionary<string, LineHighlights> _semanticSpanCache = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, LineHighlights>.AlternateLookup<ReadOnlySpan<char>> _semanticSpanCacheBySpan;

    private sealed record LineHighlights(IReadOnlyList<SemanticSpan> Semantic, OutputHighlightSpan[] User)
    {
        public static LineHighlights None { get; } = new([], []);
    }

    // ComputeHighlightColumns 的复用缓冲。
    private char[] _semanticLineChars = new char[256];
    private readonly List<int> _semanticColByChar = [];
    private SemanticKind?[] _semanticByColumn = [];
    private short[] _userRuleByColumn = [];
    private readonly List<OutputHighlightSpan> _userSpanScratch = [];

    // 平台服务与管线绑定。
    private RenderFramePipeline? _pipeline;
    private WowUIContext? _context;
    private IUiDispatcher? _dispatcher;
    private IClipboard? _clipboard;
    private IImeBridge? _imeBridge;
    private FocusManager? _focusManager;
    private Func<double>? _scalingProvider;
    private ITextMeasurer _textMeasurer = EstimatedTextMeasurer.Instance;
    private bool _metricsMeasuredNative;
    private readonly TerminalAutomationPeer _automationPeer;

    // 定时器（无 Avalonia DispatcherTimer 依赖）。
    private DateTime _bellFlashUntil = DateTime.MinValue;
    private ITimer? _bellFlashTimer;
    private ITimer? _cursorBlinkTimer;
    private bool _cursorBlinkTimerRunning;
    private bool _cursorBlinkVisible = true;
    private bool _hasFocus;
    private bool _disposed;

    // 鼠标上报与滚动。
    private (int Col, int Row) _lastMouseReportCell = (-1, -1);
    private int _lastScrollbackCount;
    private int _appliedColumns;
    private int _appliedRows;
    private TerminalMouseButton? _mouseButtonDown;
    private int _mouseScreenGeneration;
    private int _scrollOffset;
    private bool _lastPointerDownWasDoubleClick;

    // 搜索与选区匹配。
    private Dictionary<int, List<(int Start, int End, bool Current)>>? _searchHighlights;
    private string? _selectionMatchQuery;
    private Dictionary<int, List<BufferSearchHit>>? _selectionMatchRows;
    private bool _selectionMatchesDirty;
    private int _selectionMatchScreenGeneration;
    private bool _selectionMatchWholeWord;

    internal IReadOnlyList<BufferSearchHit> SelectionMatchesForTest { get; private set; } = [];
    internal int SelectionMatchRefreshCountForTest { get; private set; }

    // 选区状态（线性 / 矩形块选 / 多段不连续选区）。
    private bool _selecting;
    private bool _blockSelection;
    private (int Row, int Col)? _selectionAnchor;
    private (int Row, int Col)? _selectionCaret;
    private readonly List<SelectionSpan> _extraSelections = [];
    private readonly List<SelectionSpan> _spanBuffer = [];
    private (int From, int To)[] _rowSpanBuffer = new (int From, int To)[4];

    // 选区变化事件去重指纹。
    private (int Extra, (int, int)? Anchor, (int, int)? Caret, bool Block) _selectionFingerprint = (-1, null, null, false);
    private int _reportedSelectionLength = -1;

    /// <summary>创建一个使用默认 120×32 网格的终端控件。</summary>
    public VelaTerminalControl()
        : this(new(120, 32)) { }

    /// <summary>创建一个指定初始行列数的终端控件。</summary>
    public VelaTerminalControl(int columns, int rows)
        : this(new(columns, rows)) { }

    private VelaTerminalControl(TerminalEmulator emulator)
    {
        _semanticSpanCacheBySpan = _semanticSpanCache.GetAlternateLookup<ReadOnlySpan<char>>();
        _automationPeer = new TerminalAutomationPeer(this);
        Emulator = emulator;
        ParseFontFamily(FontFamily);
        ApplyDesignPalette(Emulator.Palette);
        NormalizeSelectionColors();
        RecomputeMetrics();

        Emulator.Updated += OnEmulatorUpdated;
        Emulator.Response += OnEmulatorResponse;
        Emulator.Bell += OnBell;
        Emulator.ClipboardWriteRequested += OnRemoteClipboardWrite;
        Emulator.HostGeometryChanged += OnHostGeometryChanged;
    }

    private void OnEmulatorResponse(byte[] bytes) => UserInput?.Invoke(bytes);

    // ---- WowComponent 生命周期与管线绑定 ------------------------------------

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BuildVisualTree(ref ctx);

    /// <inheritdoc />
    protected override void OnMounted()
    {
        base.OnMounted();
        ApplyThemePalette();
        RaisePtySizeChangedIfPixelsMoved();
        if (_pipeline is not null)
        {
            TerminalPipelineHooks.Attach(_pipeline, this);
            _pipeline.RequestFrame();
        }
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        ResetMouseReport();
        StopCursorBlinkTimer();
        DisposeBellFlashTimer();
        if (_pipeline is not null)
        {
            TerminalPipelineHooks.Detach(_pipeline, this);
        }
        if (_arena is not null)
        {
            DestroyAlternateBands(_arena, _pipeline);
        }
        ClearVisualTreeHandles();
        base.OnUnmounting();
    }

    /// <summary>
    /// 把终端挂接到 WowUI <see cref="RenderFramePipeline" /> 与可选平台服务（调度器、剪贴板、IME、焦点管理器、缩放查询）。
    /// 支持无头模式：未传的服务保持 null 或自动使用默认估算实现。
    /// </summary>
    public void AttachPipeline(
        RenderFramePipeline pipeline,
        IUiDispatcher? dispatcher = null,
        IClipboard? clipboard = null,
        IImeBridge? imeBridge = null,
        FocusManager? focusManager = null,
        Func<double>? scalingProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (_pipeline is not null && !ReferenceEquals(_pipeline, pipeline))
        {
            TerminalPipelineHooks.Detach(_pipeline, this);
        }
        _pipeline = pipeline;
        if (dispatcher is not null)
        {
            _dispatcher = dispatcher;
        }
        if (clipboard is not null)
        {
            _clipboard = clipboard;
        }
        if (imeBridge is not null)
        {
            ImeBridge = imeBridge;
        }
        if (focusManager is not null)
        {
            _focusManager = focusManager;
        }
        if (scalingProvider is not null)
        {
            _scalingProvider = scalingProvider;
        }

        _textMeasurer = pipeline.TextMeasurer;
        RecomputeMetrics();
        TerminalPipelineHooks.Attach(pipeline, this);
        InvalidateTerminal();
        RaisePtySizeChangedIfPixelsMoved();
    }

    /// <summary>通过 <see cref="WowUIContext" /> 与 <see cref="RenderFramePipeline" /> 一次性完成挂接。</summary>
    public void AttachContext(
        WowUIContext context,
        RenderFramePipeline pipeline,
        IUiDispatcher? dispatcher = null,
        IClipboard? clipboard = null,
        IImeBridge? imeBridge = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pipeline);
        _context = context;
        IUiDispatcher? effectiveDispatcher = dispatcher ?? context.Services.GetService(typeof(IUiDispatcher)) as IUiDispatcher;
        IClipboard? effectiveClipboard = clipboard ?? context.Services.GetService(typeof(IClipboard)) as IClipboard;
        IImeBridge? effectiveIme = imeBridge ?? context.Services.GetService(typeof(IImeBridge)) as IImeBridge;
        AttachPipeline(
            pipeline,
            effectiveDispatcher,
            effectiveClipboard,
            effectiveIme,
            context.Focus,
            () => context.ScaleFactor > 0f ? context.ScaleFactor : 1.0);
    }

    /// <summary>解除与当前 <see cref="RenderFramePipeline" /> 的挂接。</summary>
    public void DetachPipeline()
    {
        if (_pipeline is not null)
        {
            TerminalPipelineHooks.Detach(_pipeline, this);
            _pipeline = null;
        }
        _context = null;
        _textMeasurer = EstimatedTextMeasurer.Instance;
        _metricsMeasuredNative = false;
    }

    /// <summary>关联的 UI 线程调度器；为空时在无头模式下同步内联执行。</summary>
    public IUiDispatcher? UiDispatcher
    {
        get => _dispatcher;
        set => _dispatcher = value;
    }

    /// <summary>平台剪贴板服务（用于复制、粘贴、OSC 52 写入）。</summary>
    public IClipboard? Clipboard
    {
        get => _clipboard;
        set => _clipboard = value;
    }

    /// <summary>平台 IME 桥接（管理预编辑文本、提交与候选窗定位矩形）。</summary>
    public IImeBridge? ImeBridge
    {
        get => _imeBridge;
        set
        {
            if (ReferenceEquals(_imeBridge, value))
            {
                return;
            }
            if (_imeBridge is not null)
            {
                _imeBridge.CompositionUpdated -= OnImeBridgeCompositionUpdated;
                _imeBridge.CompositionCommitted -= OnImeBridgeCompositionCommitted;
                _imeBridge.CompositionEnded -= OnImeBridgeCompositionEnded;
            }
            _imeBridge = value;
            if (_imeBridge is not null)
            {
                _imeBridge.CompositionUpdated += OnImeBridgeCompositionUpdated;
                _imeBridge.CompositionCommitted += OnImeBridgeCompositionCommitted;
                _imeBridge.CompositionEnded += OnImeBridgeCompositionEnded;
                if (_hasFocus && ImeEnabled)
                {
                    _imeBridge.BeginTextInput(GetImeCompositionRectInWindow());
                }
            }
        }
    }

    /// <summary>关联的焦点管理器。</summary>
    public FocusManager? FocusManager
    {
        get => _focusManager;
        set => _focusManager = value;
    }

    /// <summary>打开外部超链接的宿主回调；为空时回退系统默认浏览器。</summary>
    public Action<Uri>? LinkLauncher { get; set; }

    /// <summary>指针光标形状变化回调（如 Ctrl 悬停链接时切为 <see cref="CursorKind.Hand" />）。</summary>
    public Action<CursorKind>? CursorChanged { get; set; }

    /// <summary>当前期望的指针光标形状。</summary>
    public CursorKind CurrentCursor { get; private set; } = CursorKind.Default;

    /// <summary>当前 Ctrl 悬停命中的完整链接提示文本（未命中时为 null）。</summary>
    public string? HoveredLinkTooltip => _hoveredLink;

    /// <summary>悬停链接提示变化时触发（非空表示显示完整 URL，null 表示撤掉）。</summary>
    public event Action<string?>? HoveredLinkChanged;

    /// <summary>侧栏右键请求弹出上下文菜单时触发（框架无关模型，供宿主以 ArcContextMenu 渲染）。</summary>
    public event Action<GutterContextMenuModel>? GutterContextMenuRequested;

    /// <summary>当前界面主题是否为亮色变体（切换时自动重算三层终端配色）。</summary>
    public bool IsLightTheme
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }
            field = value;
            ApplyThemePalette();
        }
    }

    /// <summary>控件当前是否持有键盘焦点。</summary>
    public bool IsFocused => _hasFocus;

    /// <summary>控件获得焦点时触发。</summary>
    public event Action? GotFocus;

    /// <summary>控件失去焦点时触发。</summary>
    public event Action? LostFocus;

    /// <summary>控件最近一次排布后的逻辑边界。</summary>
    public LayoutRect Bounds => _lastArrangedBounds;

    /// <summary>显式设定终端布局尺寸并立刻重算网格。</summary>
    public void SetSize(float width, float height) => Arrange(new(0f, 0f, width, height));

    /// <summary>按给定逻辑矩形排布终端控件并 reflow 网格。</summary>
    public void Arrange(LayoutRect bounds)
    {
        _lastArrangedBounds = bounds;
        _explicitArrangeWidth = bounds.Width > 0f ? bounds.Width : null;
        _explicitArrangeHeight = bounds.Height > 0f ? bounds.Height : null;
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            SyncRootInlineStyle(arena, RootNode, force: true);
            arena.MarkDirty(RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
        }
        ApplyLayoutSize(bounds.Width, bounds.Height);
        InvalidateTerminal();
    }

    /// <summary>通知控件显示缩放已变化（拖动窗口到不同 DPI 显示器或测试注入缩放）。</summary>
    public void NotifyScalingChanged()
    {
        RaisePtySizeChangedIfPixelsMoved();
        InvalidateTerminal();
    }

    /// <summary>将焦点设置到终端控件。</summary>
    public bool Focus()
    {
        if (_focusManager is { } fm && _arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            return fm.Focus(RootNode, FocusOrigin.Programmatic);
        }
        if (!_hasFocus)
        {
            OnFocusEntered();
        }
        return true;
    }

    /// <summary>主动释放焦点。</summary>
    public void Blur()
    {
        if (_focusManager is { } fm && !RootNode.IsNone && fm.FocusedNode == RootNode)
        {
            fm.ClearFocus();
            return;
        }
        if (_hasFocus)
        {
            OnFocusExited();
        }
    }

    private bool CheckUiAccess() => _dispatcher is null || _dispatcher.CheckAccess();

    private void PostToUi(Action action)
    {
        if (_dispatcher is { } dispatcher)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>失效整个终端（正文 + 光标/幽灵/组字叠加层）。</summary>
    public void InvalidateTerminal() => InvalidateLayers(forceBands: true);

    private void InvalidateOverlayOnly()
    {
        _overlayDirty = true;
        _overlayBlinkOnly = false;
        if (_arena is { } arena && !_cursorOverlayNode.IsNone && arena.IsAlive(_cursorOverlayNode))
        {
            arena.MarkDirty(_cursorOverlayNode, DirtyFlags.Paint);
        }
        _pipeline?.RequestFrame();
    }

    private void InvalidateLayers(bool forceBands)
    {
        _bodyDirty = true;
        _overlayDirty = true;
        _overlayBlinkOnly = false;
        _forceBands |= forceBands;
        if (_arena is { } arena)
        {
            if (forceBands && !_bodyHostNode.IsNone && arena.IsAlive(_bodyHostNode))
            {
                arena.MarkDirty(_bodyHostNode, DirtyFlags.Paint);
            }
            if (!_cursorOverlayNode.IsNone && arena.IsAlive(_cursorOverlayNode))
            {
                arena.MarkDirty(_cursorOverlayNode, DirtyFlags.Paint);
            }
        }
        _pipeline?.RequestFrame();
        RaiseSelectionChangedIfNeeded();
    }

    /// <summary>选区发生变化时触发，携带选中的字符数（0 = 没有选区）。</summary>
    public event Action<int>? SelectionChanged;

    private void RaiseSelectionChangedIfNeeded()
    {
        if (SelectionChanged is null)
        {
            return;
        }
        (int, (int, int)?, (int, int)?, bool) fingerprint =
            (_extraSelections.Count, _selectionAnchor, _selectionCaret, _blockSelection);
        if (fingerprint == _selectionFingerprint)
        {
            return;
        }
        _selectionFingerprint = fingerprint;
        int length = HasSelectionAnchor ? GetSelectedText().Length : 0;
        if (length == _reportedSelectionLength)
        {
            return;
        }
        _reportedSelectionLength = length;
        SelectionChanged(length);
    }

    // ---- 选区匹配 ------------------------------------------------------------

    private void ClearSelectionMatches()
    {
        _selectionMatchQuery = null;
        _selectionMatchWholeWord = false;
        SelectionMatchesForTest = [];
        _selectionMatchRows = null;
        _selectionMatchesDirty = false;
        _selectionMatchScreenGeneration = 0;
    }

    private void CommitSelectionMatches()
    {
        ClearSelectionMatches();
        List<SelectionSpan> spans = SelectionSpans();
        if (spans.Count != 1 || spans[0] is not { Block: false } span)
        {
            return;
        }
        TerminalScreen screen = Emulator.Screen;
        var text = new StringBuilder();
        for (int row = span.Start.Row; row <= span.End.Row; row++)
        {
            TerminalRow line = screen.ViewLine(row);
            if (row < span.End.Row && !line.Wrapped)
            {
                return;
            }
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), false, row, line.Columns);
            to = Math.Min(to, line.LastNonBlank() + 1);
            for (int col = from; col < to; col++)
            {
                line[col].AppendText(text);
            }
        }
        string query = text.ToString();
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }
        if (new StringInfo(query).LengthInTextElements < 2)
        {
            TerminalRow line = screen.ViewLine(span.Start.Row);
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), false, span.Start.Row, line.Columns);
            to = Math.Min(to, line.LastNonBlank() + 1);
            while (line[to].IsWideTrailing)
            {
                to++;
            }
            if (span.Start.Row != span.End.Row || to <= from || !IsWordCell(line, from)
                || IsWordCell(line, from - 1) || IsWordCell(line, to))
            {
                return;
            }
            _selectionMatchWholeWord = true;
        }
        _selectionMatchQuery = query;
        _selectionMatchScreenGeneration = Emulator.ScreenGeneration;
        _selectionMatchesDirty = true;
    }

    private void RefreshSelectionMatches(TerminalScreen screen)
    {
        if (!_selectionMatchesDirty || _selectionMatchQuery is null)
        {
            return;
        }
        _selectionMatchesDirty = false;
        SelectionMatchRefreshCountForTest++;
        SelectionMatchesForTest = BufferSearch.FindVisible(screen, _selectionMatchQuery, _screenToAbs);
        if (_selectionMatchWholeWord)
        {
            SelectionMatchesForTest = [.. SelectionMatchesForTest.Where(hit =>
            {
                TerminalRow line = screen.ViewLine(hit.Row);
                return !IsWordCell(line, hit.StartCol - 1) && !IsWordCell(line, hit.StartCol + hit.Length);
            })];
        }
        _selectionMatchRows = [];
        foreach (BufferSearchHit hit in SelectionMatchesForTest)
        {
            if (!_selectionMatchRows.TryGetValue(hit.Row, out List<BufferSearchHit>? row))
            {
                _selectionMatchRows[hit.Row] = row = [];
            }
            row.Add(hit);
        }
    }

    // ---- 语义高亮与用户输出规则 ----------------------------------------------

    private bool SemanticHighlightingEnabled { get; } = true;
    private readonly OutputTriggerScanner _triggerScanner = new();
    private ITimer? _triggerTimer;
    private bool _triggerTimerPending;

    /// <summary>这个终端生效的用户输出规则（高亮 + 自动应答）。</summary>
    public OutputRuleSet OutputRules
    {
        get;
        set
        {
            value ??= OutputRuleSet.Empty;
            if (ReferenceEquals(field, value) || field.Fingerprint == value.Fingerprint)
            {
                return;
            }
            bool highlightsChanged = field.HasHighlights || value.HasHighlights;
            field = value;
            _triggerScanner.Rules = value;
            if (!value.HasTriggers)
            {
                StopTriggerTimer();
            }
            if (highlightsChanged)
            {
                _semanticSpanCache.Clear();
                InvalidateTerminal();
            }
        }
    } = OutputRuleSet.Empty;

    /// <inheritdoc />
    public event Action<OutputTriggerHit>? OutputTriggerFired;

    /// <summary>触发器判定用的时钟（冷却、每分钟上限）；测试换成可拨的。</summary>
    internal TimeProvider TriggerClock { get; set; } = TimeProvider.System;

    /// <summary>命中之后等对端安静多久再应答；测试置零。</summary>
    internal TimeSpan TriggerQuietDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>喂入远端输出并按需判定输出触发器。</summary>
    public void FeedRemote(ReadOnlySpan<byte> data)
    {
        Emulator.Feed(data);
        if (OutputRules.HasTriggers)
        {
            EvaluateTriggers();
        }
    }

    private void EvaluateTriggers()
    {
        StopTriggerTimer();
        if (_triggerScanner.FindCandidate(Emulator) is not { } candidate)
        {
            return;
        }
        TimeSpan wait = _triggerScanner.WaitBeforeFiring(candidate, TriggerClock.GetUtcNow());
        if (wait < TriggerQuietDelay)
        {
            wait = TriggerQuietDelay;
        }
        if (wait <= TimeSpan.Zero)
        {
            FirePendingTrigger();
            return;
        }
        _triggerTimerPending = true;
        _triggerTimer = TriggerClock.CreateTimer(
            static state => ((VelaTerminalControl)state!).OnTriggerTimerElapsed(),
            this,
            wait,
            Timeout.InfiniteTimeSpan);
    }

    private void OnTriggerTimerElapsed()
    {
        PostToUi(() =>
        {
            if (_disposed || !_triggerTimerPending)
            {
                return;
            }
            StopTriggerTimer();
            FirePendingTrigger();
        });
    }

    private void StopTriggerTimer()
    {
        _triggerTimerPending = false;
        ITimer? timer = Interlocked.Exchange(ref _triggerTimer, null);
        timer?.Dispose();
    }

    private void FirePendingTrigger()
    {
        if (_triggerScanner.FindCandidate(Emulator) is not { } candidate)
        {
            return;
        }
        DateTimeOffset now = TriggerClock.GetUtcNow();
        if (_triggerScanner.TryFire(candidate, now) is { } hit)
        {
            OutputTriggerFired?.Invoke(hit);
            return;
        }
        if (_triggerScanner.WaitBeforeFiring(candidate, now) > TimeSpan.Zero)
        {
            EvaluateTriggers();
        }
    }

    /// <summary>记一笔不经本控件键入、但同样是本地发出去的输入（同步输入频道转发）。</summary>
    public void NoteForwardedInput(ReadOnlySpan<byte> data) => _triggerScanner.NoteTypedInput(data);

    /// <summary>测试用：立刻判一次到点的触发器。</summary>
    internal void FirePendingTriggerForTest()
    {
        StopTriggerTimer();
        FirePendingTrigger();
    }

    /// <summary>测试用：是否有一次应答正在等对端安静 / 冷却。</summary>
    internal bool HasPendingTriggerForTest => _triggerTimerPending;

    // ---- 终端行为与外观配置属性 ----------------------------------------------

    /// <summary>为 true 时，松开选区会自动将其复制到剪贴板。</summary>
    public bool CopyOnSelect { get; set; } = true;

    /// <summary>光标形状：“bar”（竖线）、“block”（实心单元）或“underline”（下划线）。</summary>
    public string CursorStyle
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                InvalidateTerminal();
            }
        }
    } = "bar";

    /// <summary>聚焦光标是否闪烁。</summary>
    public bool CursorBlink
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }
            field = value;
            UpdateCursorBlinkTimer();
        }
    } = true;

    /// <summary>行高倍数（1.0 = 字体自然高度）。</summary>
    public double LineHeight
    {
        get;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) && value > 0 ? value : 1.0, 0.8, 2.0);
            if (Math.Abs(clamped - field) < 0.001)
            {
                return;
            }
            field = clamped;
            RecomputeMetrics();
            RelayoutFromBounds();
            InvalidateTerminal();
        }
    } = 1.0;

    /// <summary>右键粘贴剪贴板（关闭 = 右键无动作）。</summary>
    public bool RightClickPaste { get; set; } = true;

    /// <summary>复制每行时去除行尾空白。</summary>
    public bool TrimTrailingWhitespaceOnCopy { get; set; } = true;

    /// <summary>双击选中指针下的单词。</summary>
    public bool DoubleClickSelectsWord { get; set; } = true;

    /// <summary>粘贴含换行符的文本前先询问。</summary>
    public bool ConfirmMultilinePaste { get; set; } = true;

    /// <summary>由宿主提供的多行粘贴确认回调。</summary>
    public Func<string, Task<bool>>? MultilinePasteConfirmation { get; set; }

    /// <summary>由宿主提供的「重跑多行命令」确认回调。</summary>
    public Func<string, Task<bool>>? CommandRerunConfirmation { get; set; }

    /// <summary>侧栏菜单的「重跑」通过全部检查后请求宿主发送命令。</summary>
    public event Action<string>? CommandRerunRequested;

    /// <summary>侧栏菜单中插件登记的命令块动作提供器。</summary>
    public Func<IReadOnlyList<CommandBlockMenuAction>>? CommandBlockActions { get; set; }

    /// <summary>用户点了某个插件命令块动作时触发。</summary>
    public event Action<string, CommandBlockSnapshot>? CommandBlockActionInvoked;

    internal const int CommandBlockActionOutputMaxLines = 200;
    internal const int CommandBlockActionOutputMaxChars = 16_000;

    /// <summary>选中时 Ctrl+C 复制而非发送中断。</summary>
    public bool CtrlCCopiesWhenSelected { get; set; }

    /// <summary>macOS 上哪只 Option 键作 Meta 键。</summary>
    public MacOptionKeyMode MacOptionKeyMode { get; set; } = MacOptionKey.Default;

    /// <summary>打字时把视图拉回实时底部。</summary>
    public bool ScrollOnKeystroke { get; set; } = true;

    /// <summary>本地回显开关。</summary>
    public bool LocalEchoEnabled { get; set; }

    /// <summary>对端是否自己回显键入。</summary>
    public bool PeerEchoesInput { get; set; } = true;

    /// <summary>新输出是否把历史滚动视图拉回底部。</summary>
    public bool ScrollOnOutput { get; set; }

    /// <summary>BEL 处理：“system”、“none”或“visual”。</summary>
    public string BellMode { get; set; } = "system";

    /// <summary>允许远端通过 OSC 52 写入本机剪贴板。</summary>
    public bool AllowRemoteClipboardWrite
    {
        get => Emulator.AllowOsc52ClipboardWrite;
        set => Emulator.AllowOsc52ClipboardWrite = value;
    }

    /// <summary>左侧栏显示每行的收行时间。</summary>
    public bool ShowLineTimestamp
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>行时间戳是否显示毫秒。</summary>
    public bool ShowLineTimestampMillis
    {
        get;
        set => SetGutterOption(ref field, value);
    } = true;

    /// <summary>左侧栏显示缓冲区行号。</summary>
    public bool ShowLineNumber
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>左侧栏显示折叠标记列。</summary>
    public bool ShowFoldMarker
    {
        get;
        set
        {
            SetGutterOption(ref field, value);
            if (value)
            {
                return;
            }
            _foldHoverAbs = -1;
            if (_foldModel.HasFolds)
            {
                ClearFolds();
                AfterFoldChange();
            }
        }
    }

    /// <summary>折叠列里显示竖直分隔线。</summary>
    public bool ShowFoldGuideLine
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>在侧栏与命令输出之间插入约 5px 的空白间隔。</summary>
    public bool GutterBlank
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>正文右侧默认留白（px）。</summary>
    public const double DefaultRightPadding = 12;

    /// <summary>正文右侧保留的空白带宽度（px）。</summary>
    public double RightPadding
    {
        get;
        set
        {
            double sanitized = Math.Max(0, value);
            if (Math.Abs(field - sanitized) < 0.01)
            {
                return;
            }
            field = sanitized;
            RelayoutFromBounds();
            InvalidateTerminal();
            LayoutPaddingChanged?.Invoke();
        }
    } = DefaultRightPadding;

    /// <summary>内边距上限（px）。</summary>
    public const double MaxContentPadding = 40;

    /// <summary>用户可调的正文四周内边距（px）。</summary>
    public double ContentPadding
    {
        get;
        set
        {
            double sanitized = Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, MaxContentPadding));
            if (Math.Abs(field - sanitized) < 0.01)
            {
                return;
            }
            field = sanitized;
            RelayoutFromBounds();
            InvalidateTerminal();
            LayoutPaddingChanged?.Invoke();
        }
    }

    /// <summary>内边距变化后触发。</summary>
    public event Action? LayoutPaddingChanged;

    private (double X, double Y) ToContent(double x, double y) => (x - ContentPadding, y - ContentPadding);

    private void SetGutterOption(ref bool field, bool value)
    {
        if (field == value)
        {
            return;
        }
        field = value;
        RelayoutFromBounds();
        InvalidateTerminal();
    }

    /// <summary>侧栏右键菜单改动部件开关后上报。</summary>
    public event Action<bool, bool, bool, bool, bool>? GutterOptionsChanged;

    /// <summary>侧栏右键菜单的本地化标签。</summary>
    public GutterMenuLabels GutterMenu { get; set; } =
        new("行号", "时间戳", "折叠标记", "空白", "分隔线", "复制这条命令", "重跑这条命令");

    /// <summary>启用操作系统输入法。</summary>
    public bool ImeEnabled
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }
            field = value;
            if (!value)
            {
                SetPreedit(null, null);
                _imeBridge?.EndTextInput();
            }
            else if (_hasFocus)
            {
                _imeBridge?.BeginTextInput(GetImeCompositionRectInWindow());
            }
        }
    } = true;

    /// <summary>可向上滚动的最大行数。</summary>
    public int MaxScrollOffset => Emulator.Screen.ScrollbackCount;

    /// <summary>当前从实时底部向上滚动的行数（0 = 跟随输出）。</summary>
    public int ScrollOffset
    {
        get => _scrollOffset;
        set
        {
            int clamped = Math.Clamp(value, 0, MaxScrollOffset);
            if (clamped == _scrollOffset)
            {
                return;
            }
            _scrollOffset = clamped;
            _selectionMatchesDirty = true;
            InvalidateTerminal();
            ScrollChanged?.Invoke();
        }
    }

    /// <summary>当前界面主题配套的整套终端配色。</summary>
    public TerminalPaletteOverrides? ThemePalette
    {
        get;
        set
        {
            field = value;
            ApplyThemePalette();
        }
    }

    /// <summary>用户自定义终端配色（叠加在主题调色板之上）。</summary>
    public TerminalPaletteOverrides? PaletteOverrides
    {
        get;
        set
        {
            field = value;
            ApplyThemePalette();
        }
    }

    private TerminalEmulator Emulator { get; }

    /// <summary>底层仿真器的终端类型。</summary>
    public TerminalType TerminalType
    {
        get => Emulator.Type;
        set => Emulator.SetTerminalType(value);
    }

    /// <summary>等宽终端字体族（逗号分隔的字体回退链）。</summary>
    public string FontFamily
    {
        get;
        set
        {
            string next = string.IsNullOrWhiteSpace(value)
                ? "Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace"
                : value;
            if (string.Equals(field, next, StringComparison.Ordinal))
            {
                return;
            }
            field = next;
            ParseFontFamily(next);
            RecomputeMetrics();
            RelayoutFromBounds();
            InvalidateTerminal();
        }
    } = "Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace";

    private bool _hasBaseFontSize;

    /// <summary>设置页配置的基准字号（磅）。</summary>
    public double BaseFontSize { get; private set; } = 14;

    /// <summary>下发来自设置的基准字号；基准未变时保留当前标签临时缩放。</summary>
    public void SetBaseFontSize(double size)
    {
        double next = Math.Clamp(size, MinFontSize, MaxFontSize);
        if (_hasBaseFontSize && Math.Abs(next - BaseFontSize) < 0.001)
        {
            return;
        }
        _hasBaseFontSize = true;
        BaseFontSize = next;
        FontSize = next;
    }

    /// <summary>终端字号（磅）。</summary>
    public double FontSize
    {
        get;
        set
        {
            if (Math.Abs(field - value) < 0.001)
            {
                return;
            }
            field = value;
            RecomputeMetrics();
            RelayoutFromBounds();
            InvalidateTerminal();
        }
    } = 14;

    // ---- ITerminalEmulator --------------------------------------------------

    /// <inheritdoc />
    public event Action<byte[]>? UserInput;

    /// <inheritdoc />
    public event Action<PtySize>? PtySizeChanged;

    /// <inheritdoc />
    public PtySize CurrentPtySize => PtySizeFor(Emulator.Columns, Emulator.Rows);

    /// <inheritdoc />
    public void Feed(byte[] data) => Emulator.Feed(data);

    /// <inheritdoc />
    public void BeginNewSession(string? separator)
    {
        ClearFolds();
        ClearSelection();
        Emulator.BeginNewSession(separator);
    }

    /// <summary>Feed 的 span 重载。</summary>
    public void Feed(ReadOnlySpan<byte> data) => Emulator.Feed(data);

    /// <inheritdoc />
    public void Resize(int cols, int rows)
    {
        Emulator.Resize(cols, rows);
        _appliedColumns = Emulator.Columns;
        _appliedRows = Emulator.Rows;
        _scrollOffset = 0;
        _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
        ClearFolds();
        ClearSelection();
        InvalidateTerminal();
        ScrollChanged?.Invoke();
    }

    /// <inheritdoc />
    public void WriteInput(byte[] data)
    {
        SendTypedInput(data);
        AfterProgrammaticInput();
    }

    /// <inheritdoc />
    public void WriteTextInput(string text)
    {
        byte[] encoded = InputEncoder.EncodeText(text, SessionEncoding);
        if (encoded.Length == 0)
        {
            return;
        }
        SendTypedInput(encoded);
        AfterProgrammaticInput();
    }

    /// <inheritdoc />
    public bool WriteKeyInput(TerminalKey key, KeyModifiers modifiers, string? text = null)
    {
        if (key == TerminalKey.ImeProcessed)
        {
            return false;
        }
        if (key is TerminalKey.Home or TerminalKey.End && modifiers == KeyModifiers.Shift)
        {
            modifiers = KeyModifiers.None;
        }
        KeyChordText chord = string.IsNullOrEmpty(text) ? default : new(text, text, null);
        byte[]? encoded = InputEncoder.Encode(key, modifiers, Emulator.Modes, Emulator.Type, chord, encoding: SessionEncoding);
        if (encoded is not { Length: > 0 })
        {
            return false;
        }
        SendTypedInput(encoded);
        AfterProgrammaticInput();
        return true;
    }

    /// <summary>此刻按一下 Enter 会发出的字节，只编码不发送。</summary>
    public byte[] EncodeEnterKey() =>
        InputEncoder.Encode(TerminalKey.Enter, KeyModifiers.None, Emulator.Modes, Emulator.Type) ?? "\r"u8.ToArray();

    /// <inheritdoc />
    public void WritePasteInput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        byte[] body = InputEncoder.EncodeText(
            text.Replace("\r\n", "\r").Replace('\n', '\r'), SessionEncoding);
        SendTypedInput(
            Emulator.Modes.BracketedPaste
                ? [.. Encoding.ASCII.GetBytes("\e[200~"), .. body, .. Encoding.ASCII.GetBytes("\e[201~")]
                : body);
        AfterProgrammaticInput();
    }

    /// <inheritdoc />
    public void WriteBackgroundInput(byte[] data, bool submit)
    {
        if (data.Length > 0)
        {
            SendTypedInput(data);
        }
        if (submit && InputEncoder.Encode(TerminalKey.Enter, KeyModifiers.None, Emulator.Modes, Emulator.Type) is { Length: > 0 } enter)
        {
            SendTypedInput(enter);
        }
    }

    /// <inheritdoc />
    public bool IsBracketedPasteEnabled => Emulator.Modes.BracketedPaste;

    /// <inheritdoc />
    public event Action<byte[]>? TypedInput;

    private void SendTypedInput(byte[] data)
    {
        _triggerScanner.NoteTypedInput(data);
        TypedInput?.Invoke(data);
        UserInput?.Invoke(data);
        EchoLocally(data);
    }

    private void EchoLocally(byte[] data)
    {
        if (!LocalEcho.IsEnabled(LocalEchoEnabled, Emulator.Modes.SendReceive, PeerEchoesInput))
        {
            return;
        }
        byte[] echo = LocalEcho.Compute(data, Emulator.Modes.NewLineMode);
        if (echo.Length > 0)
        {
            Emulator.Feed(echo);
        }
    }

    private void AfterProgrammaticInput()
    {
        if (ScrollOnKeystroke)
        {
            _scrollOffset = 0;
        }
        ClearSelection();
        ResetCursorBlink();
        InvalidateTerminal();
    }

    /// <inheritdoc />
    public string GetBufferLine(int row) => Emulator.Screen.ActiveLine(row).GetText();

    /// <summary>返回以给定活动屏幕行收尾的逻辑行（合并软换行）。</summary>
    public string GetLogicalLineEndingAt(int row)
    {
        TerminalScreen screen = Emulator.Screen;
        row = Math.Clamp(row, 0, screen.Rows - 1);
        int start = row;
        while (start > 0 && screen.ActiveLine(start - 1).Wrapped)
        {
            start--;
        }
        if (start == row)
        {
            return screen.ActiveLine(row).GetText();
        }
        var sb = new StringBuilder();
        for (int r = start; r <= row; r++)
        {
            sb.Append(screen.ActiveLine(r).GetText());
        }
        return sb.ToString();
    }

    /// <inheritdoc />
    public int CursorRow => Emulator.CursorY;

    /// <inheritdoc />
    public int CursorCol => Emulator.CursorX;

    /// <inheritdoc />
    public int ScrollbackLines
    {
        get => Emulator.ScrollbackLines;
        set
        {
            int retiredBefore = Emulator.Screen.ScrollbackCount;
            Emulator.ScrollbackLines = value;
            if (Emulator.Screen.ScrollbackCount == retiredBefore)
            {
                return;
            }
            _scrollOffset = Math.Clamp(_scrollOffset, 0, Emulator.Screen.ScrollbackCount);
            _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
            ClearFolds();
            ClearSelection();
            InvalidateTerminal();
            ScrollChanged?.Invoke();
        }
    }

    /// <inheritdoc />
    public WowComponent Control => this;

    /// <inheritdoc />
    public int Columns => Emulator.Columns;

    /// <inheritdoc />
    public int Rows => Emulator.Rows;

    /// <inheritdoc />
    public int TotalLines => Emulator.Screen.TotalRows;

    /// <inheritdoc />
    public int ViewportRow =>
        Math.Max(0, Emulator.Screen.TotalRows - Emulator.Rows - _scrollOffset);

    /// <summary>当前真正显示在视口第 0 行的绝对缓冲行（折叠感知）。</summary>
    public int ViewportTopRow
    {
        get
        {
            (int first, _) = GetVisibleRowRange();
            return first >= 0 ? first : ViewportRow;
        }
    }

    /// <summary>回滚区头部累计淘汰的行数。</summary>
    public long EvictedScrollbackLines => Emulator.Screen.EvictedScrollbackCount;

    /// <summary>返回当前视口中可见的最小与最大绝对缓冲行号（折叠感知）。</summary>
    public (int FirstRow, int LastRow) GetVisibleRowRange()
    {
        TerminalScreen screen = Emulator.Screen;
        int rows = Math.Max(1, Emulator.Rows);
        List<int>? visible = _foldModel.VisibleRowsOrNull(screen);
        int offset = _scrollOffset;
        int[] map = new int[rows];
        GutterFoldModel.FillScreenRowMap(map, visible, screen.TotalRows, rows, ref offset);
        int first = -1;
        int last = -1;
        for (int i = 0; i < map.Length; i++)
        {
            if (map[i] >= 0)
            {
                if (first < 0)
                {
                    first = map[i];
                }
                last = map[i];
            }
        }
        return (first, last);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            ClearSelectionMatches();
            Emulator.Updated -= OnEmulatorUpdated;
            Emulator.Response -= OnEmulatorResponse;
            Emulator.Bell -= OnBell;
            Emulator.ClipboardWriteRequested -= OnRemoteClipboardWrite;
            Emulator.HostGeometryChanged -= OnHostGeometryChanged;
            ImeBridge = null;
            DetachPipeline();
            StopCursorBlinkTimer();
            StopTriggerTimer();
            DisposeBellFlashTimer();
        }
        base.Dispose(disposing);
    }

    /// <summary>远端发送 BEL 时触发。</summary>
    public event Action? BellRang;

    /// <summary>滚动位置或可滚动范围变化时触发。</summary>
    public event Action? ScrollChanged;

    internal static int PinScrollOffset(int currentOffset, int lastScrollback, int newScrollback)
    {
        if (currentOffset <= 0)
        {
            return 0;
        }
        int growth = newScrollback - lastScrollback;
        int pinned = growth > 0 ? currentOffset + growth : currentOffset;
        return Math.Clamp(pinned, 0, Math.Max(0, newScrollback));
    }

    // ---- 配色与对比度 --------------------------------------------------------

    private double _selectionFillBrightness;
    private readonly Dictionary<uint, Rgba> _selectionForegroundCache = [];
    private const int SelectionForegroundCacheLimit = 256;

    private void ApplyThemePalette()
    {
        ApplyDesignPalette(Emulator.Palette, IsLightTheme);
        ApplyPaletteOverrides(Emulator.Palette, ThemePalette);
        ApplyPaletteOverrides(Emulator.Palette, PaletteOverrides);
        NormalizeSelectionColors();
        InvalidateTerminal();
    }

    private void NormalizeSelectionColors()
    {
        TerminalPalette palette = Emulator.Palette;
        palette.SelectionBackground = SelectionContrast.Fill(palette.SelectionBackground, palette.DefaultBackground);
        _selectionFillBrightness = SelectionContrast.Brightness(palette.SelectionBackground);
        _selectionForegroundCache.Clear();
    }

    private Rgba SelectionForeground(Rgba foreground)
    {
        if (_selectionForegroundCache.TryGetValue(foreground.Packed, out Rgba cached))
        {
            return cached;
        }
        if (_selectionForegroundCache.Count >= SelectionForegroundCacheLimit)
        {
            _selectionForegroundCache.Clear();
        }
        Rgba readable = SelectionContrast.ReadableOnSelection(foreground, Emulator.Palette.SelectionBackground);
        _selectionForegroundCache[foreground.Packed] = readable;
        return readable;
    }

    private static void ApplyPaletteOverrides(TerminalPalette palette, TerminalPaletteOverrides? overrides)
    {
        if (overrides is not { } o)
        {
            return;
        }
        if (o.Foreground is { } fg)
        {
            palette.DefaultForeground = fg;
        }
        if (o.Background is { } bg)
        {
            palette.DefaultBackground = bg;
        }
        if (o.Cursor is { } cur)
        {
            palette.CursorColor = cur;
        }
        if (o.Selection is { } sel)
        {
            palette.SelectionBackground = sel;
        }
        for (int i = 0; i < TerminalPaletteOverrides.AnsiCount; i++)
        {
            if (o.Ansi[i] is { } c)
            {
                palette.SetAnsi(i, c);
            }
        }
    }

    /// <summary>远端设置窗口/标签标题时触发。</summary>
    public event Action<string>? TitleChanged
    {
        add => Emulator.TitleChanged += value;
        remove => Emulator.TitleChanged -= value;
    }

    /// <inheritdoc />
    public event Action<string>? WorkingDirectoryChanged
    {
        add => Emulator.WorkingDirectoryChanged += value;
        remove => Emulator.WorkingDirectoryChanged -= value;
    }

    /// <inheritdoc />
    public string? WorkingDirectoryHost => Emulator.WorkingDirectoryHost;

    /// <inheritdoc />
    public event Action? CommandStarted
    {
        add => Emulator.CommandStarted += value;
        remove => Emulator.CommandStarted -= value;
    }

    /// <inheritdoc />
    public event Action<int?>? CommandFinished
    {
        add => Emulator.CommandFinished += value;
        remove => Emulator.CommandFinished -= value;
    }

    /// <summary>设置会话字符集（输入与输出同时切换）。</summary>
    public void SetEncoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        SessionEncoding = encoding;
        Emulator.SetEncoding(encoding);
    }

    /// <inheritdoc />
    public Encoding SessionEncoding { get; private set; } = Encoding.UTF8;

    private void OnRemoteClipboardWrite(string text)
    {
        PostToUi(() => _ = WriteRemoteClipboardAsync(text));
    }

    private async Task WriteRemoteClipboardAsync(string text)
    {
        try
        {
            if (_clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("远端剪贴板写入失败:{Error}", ex.Message);
        }
    }

    // ---- Bell ----------------------------------------------------------------

    private void OnBell()
    {
        if (!CheckUiAccess())
        {
            PostToUi(OnBell);
            return;
        }
        BellRang?.Invoke();
        if (BellMode == "visual")
        {
            _bellFlashUntil = DateTime.UtcNow.AddMilliseconds(120);
            InvalidateTerminal();
            DisposeBellFlashTimer();
            _bellFlashTimer = TimeProvider.System.CreateTimer(
                static state => ((VelaTerminalControl)state!).PostToUi(((VelaTerminalControl)state!).InvalidateTerminal),
                this,
                TimeSpan.FromMilliseconds(140),
                Timeout.InfiniteTimeSpan);
        }
        else if (BellMode == "system" && OperatingSystem.IsWindows())
        {
            NativeMethods.MessageBeep(0);
        }
    }

    private void DisposeBellFlashTimer()
    {
        ITimer? timer = Interlocked.Exchange(ref _bellFlashTimer, null);
        timer?.Dispose();
    }

    // ---- 光标闪烁（纯 Compositor 零正文重绘）---------------------------------

    private void UpdateCursorBlinkTimer()
    {
        bool shouldRun = !_disposed && _hasFocus && (CursorBlink || Emulator.Modes.CursorBlink) && _dispatcher is not null;
        if (shouldRun)
        {
            if (!_cursorBlinkTimerRunning)
            {
                _cursorBlinkTimerRunning = true;
                _cursorBlinkTimer?.Dispose();
                _cursorBlinkTimer = TimeProvider.System.CreateTimer(
                    static state => ((VelaTerminalControl)state!).OnCursorBlinkTimerTick(),
                    this,
                    TimeSpan.FromMilliseconds(530),
                    TimeSpan.FromMilliseconds(530));
            }
        }
        else
        {
            StopCursorBlinkTimer();
            if (!_cursorBlinkVisible)
            {
                _cursorBlinkVisible = true;
                if (_arena is { } arena)
                {
                    ApplyCursorBlinkCompositorTransform(arena);
                }
                _overlayDirty = true;
                _overlayBlinkOnly = true;
                _pipeline?.RequestFrame();
            }
        }
    }

    private void StopCursorBlinkTimer()
    {
        _cursorBlinkTimerRunning = false;
        ITimer? timer = Interlocked.Exchange(ref _cursorBlinkTimer, null);
        timer?.Dispose();
    }

    private void OnCursorBlinkTimerTick()
    {
        if (_disposed || !_cursorBlinkTimerRunning)
        {
            return;
        }
        PostToUi(() =>
        {
            if (!_disposed && _cursorBlinkTimerRunning)
            {
                BlinkTick();
            }
        });
    }

    /// <summary>
    /// 翻转闪烁相位并<b>只</b>经合成层更新光标叠加层，正文 <see cref="NodeBoundaryFlags.RepaintBoundary" /> 完全不动。
    /// </summary>
    internal void BlinkTick()
    {
        _cursorBlinkVisible = !_cursorBlinkVisible;
        if (_arena is { } arena)
        {
            ApplyCursorBlinkCompositorTransform(arena);
        }
        _overlayDirty = true;
        _overlayBlinkOnly = true;
        _pipeline?.RequestFrame();
    }

    internal TerminalPalette PaletteForTest => Emulator.Palette;

    private void ResetCursorBlink()
    {
        if (_cursorBlinkTimerRunning && _cursorBlinkTimer is not null)
        {
            _cursorBlinkTimer.Change(TimeSpan.FromMilliseconds(530), TimeSpan.FromMilliseconds(530));
        }
        if (!_cursorBlinkVisible)
        {
            _cursorBlinkVisible = true;
            if (_arena is { } arena)
            {
                ApplyCursorBlinkCompositorTransform(arena);
            }
            _overlayDirty = true;
            _overlayBlinkOnly = true;
            _pipeline?.RequestFrame();
        }
    }

    // ---- 模拟器输出更新 ------------------------------------------------------

    private int _outputUpdateQueued;

    private void OnEmulatorUpdated()
    {
        if (CheckUiAccess())
        {
            ApplyOutputUpdate();
        }
        else if (Interlocked.CompareExchange(ref _outputUpdateQueued, 1, 0) == 0)
        {
            PostToUi(() =>
            {
                Interlocked.Exchange(ref _outputUpdateQueued, 0);
                if (!_disposed)
                {
                    ApplyOutputUpdate();
                }
            });
        }
    }

    private void ApplyOutputUpdate()
    {
        // 即使同一批输出中又开启了鼠标，也不能把旧屏幕的拖动和松开交给新程序。
        if (_mouseScreenGeneration != Emulator.ScreenGeneration || Emulator.Modes.Mouse == MouseTracking.None)
        {
            _mouseScreenGeneration = Emulator.ScreenGeneration;
            ResetMouseReport();
        }
        if (_selectionMatchQuery is not null && _selectionMatchScreenGeneration != Emulator.ScreenGeneration)
        {
            ClearSelection();
        }
        _selectionMatchesDirty = true;
        ReconcileGridWithLayout();

        int scrollback = Emulator.Screen.ScrollbackCount;
        int offsetBefore = _scrollOffset;
        if (ScrollOnOutput && _scrollOffset > 0 && scrollback > _lastScrollbackCount)
        {
            _scrollOffset = 0;
        }
        else
        {
            _scrollOffset = PinScrollOffset(_scrollOffset, _lastScrollbackCount, scrollback);
        }
        bool scrollStateChanged = scrollback != _lastScrollbackCount || _scrollOffset != offsetBefore;
        _lastScrollbackCount = scrollback;
        InvalidateLayers(forceBands: false);
        if (scrollStateChanged)
        {
            ScrollChanged?.Invoke();
        }
        NotifyImeCursorMoved();
        OutputUpdated?.Invoke();
    }

    /// <summary>输出已在 UI 线程合批应用。</summary>
    public event Action? OutputUpdated;

    /// <summary>当前主/备用屏切换代次。</summary>
    public int ScreenGeneration => Emulator.ScreenGeneration;

    // ---- 光标矩形与幽灵文本 --------------------------------------------------

    /// <summary>光标单元格在控件坐标系中的矩形。</summary>
    public LayoutRect GetCursorRect() => GetImeCursorRect();

    /// <summary>光标单元格左移 <paramref name="columnsBack" /> 列后的矩形。</summary>
    public LayoutRect GetCursorRect(int columnsBack)
    {
        LayoutRect rect = GetImeCursorRect();
        float x = MathF.Max(
            (float)(ContentPadding + GutterWidth()),
            rect.X - (float)(columnsBack * CellWidthForTest));
        return new(x, rect.Y, rect.Width, rect.Height);
    }

    /// <summary>备用屏（DECSET 1047/1049）是否激活。</summary>
    public bool IsAlternateScreenActive => Emulator.IsAlternateScreen;

    /// <summary>shell 集成（OSC 133）报告对端 shell 此刻是否停在提示符上。</summary>
    public bool IsAtShellPrompt => CommandBlocks.IsAtShellPrompt(Emulator);

    private string? _ghostFull;

    /// <summary>当前是否有生效的幽灵候选。</summary>
    public bool HasGhost => _ghostFull is not null;

    /// <summary>设置完整补全候选。</summary>
    public void SetGhostSuggestion(string full)
    {
        if (_ghostFull == full)
        {
            return;
        }
        _ghostFull = full;
        InvalidateTerminal();
    }

    /// <summary>清除幽灵候选。</summary>
    public void ClearGhostSuggestion()
    {
        if (_ghostFull is null)
        {
            return;
        }
        _ghostFull = null;
        InvalidateTerminal();
    }

    /// <summary>按屏上真实状态现算当前应显示的幽灵剩余文本。</summary>
    public string? CurrentGhostRemainder()
    {
        if (_ghostFull is not { Length: > 0 } full)
        {
            return null;
        }
        int col = Emulator.CursorX;
        if (col <= 0)
        {
            return null;
        }
        string line = Emulator.Screen.ActiveLine(Emulator.CursorY).GetText();
        if (line.Length > col && !string.IsNullOrWhiteSpace(line[col..]))
        {
            return null;
        }
        int before = Math.Min(col, line.Length);
        int max = Math.Min(full.Length, before);
        for (int k = max; k >= 1; k--)
        {
            if (string.CompareOrdinal(line, before - k, full, 0, k) == 0)
            {
                return k < full.Length ? full[k..] : null;
            }
        }
        return null;
    }

    private LayoutRect GetImeCursorRect()
    {
        TerminalScreen screen = Emulator.Screen;
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            screenRow = Math.Max(0, screen.Rows - 1 - _scrollOffset);
        }
        return new(
            (float)(ContentPadding + GutterWidth() + screen.CursorX * CellWidthForTest),
            (float)(ContentPadding + screenRow * CellHeightForTest),
            (float)CellWidthForTest,
            (float)CellHeightForTest);
    }

    // ---- IME 预编辑（组字串）-------------------------------------------------

    private int _preeditCaretIndex;
    private int _preeditColumns;
    private (string Text, int Column)[]? _preeditRuns;

    /// <summary>当前组字串（输入法未提交的文本），未在组字时为 null。</summary>
    internal string? PreeditTextForTest { get; private set; }

    /// <summary>输入法当前是否处于组字状态。</summary>
    public bool IsImeComposing => PreeditTextForTest is { Length: > 0 };

    /// <summary>组字串内插入点所在的列偏移（自光标列起算）。</summary>
    internal int PreeditCaretColumnForTest { get; private set; }

    /// <summary>接收输入法尚未提交的组字串并原地显示在光标处。</summary>
    public void SetPreedit(string? text, int? caret)
    {
        string? next = string.IsNullOrEmpty(text) ? null : text;
        int caretIndex = next is null ? 0 : Math.Clamp(caret ?? next.Length, 0, next.Length);
        if (PreeditTextForTest == next && _preeditCaretIndex == caretIndex)
        {
            return;
        }
        bool wasComposing = PreeditTextForTest is not null;
        if (!wasComposing && next is not null)
        {
            ClearSelection();
            InvalidateTerminal();
        }
        PreeditTextForTest = next;
        _preeditCaretIndex = caretIndex;
        MeasurePreedit();

        if (!wasComposing && next is not null && ScrollOnKeystroke && _scrollOffset != 0)
        {
            _scrollOffset = 0;
            ScrollChanged?.Invoke();
            InvalidateTerminal();
        }
        else
        {
            _overlayDirty = true;
            _overlayBlinkOnly = false;
            if (_arena is { } arena && !_cursorOverlayNode.IsNone && arena.IsAlive(_cursorOverlayNode))
            {
                arena.MarkDirty(_cursorOverlayNode, DirtyFlags.Paint);
            }
            _pipeline?.RequestFrame();
        }

        NotifyImeCursorMoved();
    }

    private void MeasurePreedit()
    {
        if (PreeditTextForTest is not { Length: > 0 } text)
        {
            _preeditRuns = null;
            _preeditColumns = 0;
            PreeditCaretColumnForTest = 0;
            return;
        }
        var runs = new List<(string, int)>(text.Length);
        int column = 0;
        int caretColumn = -1;
        for (int i = 0; i < text.Length;)
        {
            if (caretColumn < 0 && i >= _preeditCaretIndex)
            {
                caretColumn = column;
            }
            _ = Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed);
            runs.Add((rune.ToString(), column));
            column += Math.Max(0, CharWidth.Of(rune.Value));
            i += consumed;
        }
        _preeditRuns = [.. runs];
        _preeditColumns = column;
        PreeditCaretColumnForTest = caretColumn < 0 ? column : caretColumn;
    }

    /// <summary>报给输入法的光标矩形：组字期间横跨整条组字串。</summary>
    public LayoutRect GetImeCompositionRect()
    {
        LayoutRect cell = GetImeCursorRect();
        return _preeditColumns > 1
            ? new(cell.X, cell.Y, (float)(_preeditColumns * CellWidthForTest), cell.Height)
            : cell;
    }

    private LayoutRect GetImeCompositionRectInWindow()
    {
        LayoutRect local = GetImeCompositionRect();
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            LayoutRect box = arena.GetBoxModel(RootNode).BorderBox;
            return new(box.X + local.X, box.Y + local.Y, local.Width, local.Height);
        }
        return local;
    }

    private void NotifyImeCursorMoved()
    {
        if (_imeBridge is { IsTextInputActive: true } bridge && _hasFocus && ImeEnabled)
        {
            bridge.UpdateCaretRect(GetImeCompositionRectInWindow());
        }
    }

    private void OnImeBridgeCompositionUpdated(ImeCompositionUpdate update)
    {
        if (!_hasFocus || !ImeEnabled)
        {
            return;
        }
        SetPreedit(update.Text, update.CaretIndex);
    }

    private void OnImeBridgeCompositionCommitted(string committed)
    {
        if (!_hasFocus || !ImeEnabled)
        {
            return;
        }
        SetPreedit(null, null);
        if (!string.IsNullOrEmpty(committed))
        {
            WriteTextInput(committed);
        }
    }

    private void OnImeBridgeCompositionEnded()
    {
        SetPreedit(null, null);
    }

    // ---- 默认明暗调色板 ------------------------------------------------------

    private static void ApplyDesignPalette(TerminalPalette palette, bool light = false)
    {
        if (light)
        {
            palette.DefaultForeground = Rgba.FromRgb(0x65, 0x7B, 0x83);
            palette.DefaultBackground = Rgba.FromRgb(0xFD, 0xF6, 0xE3);
            palette.CursorColor = Rgba.FromRgb(0x65, 0x7B, 0x83);
            palette.SelectionBackground = Rgba.FromRgb(0xEE, 0xE8, 0xD5);
            palette.SearchMatchBackground = new(0x66, 0xB5, 0x89, 0x00);
            palette.SearchCurrentBackground = new(0x80, 0x2A, 0xA1, 0x98);
            palette.SetAnsi(0, Rgba.FromRgb(0x07, 0x36, 0x42));
            palette.SetAnsi(1, Rgba.FromRgb(0xDC, 0x32, 0x2F));
            palette.SetAnsi(2, Rgba.FromRgb(0x85, 0x99, 0x00));
            palette.SetAnsi(3, Rgba.FromRgb(0xB5, 0x89, 0x00));
            palette.SetAnsi(4, Rgba.FromRgb(0x26, 0x8B, 0xD2));
            palette.SetAnsi(5, Rgba.FromRgb(0xD3, 0x36, 0x82));
            palette.SetAnsi(6, Rgba.FromRgb(0x2A, 0xA1, 0x98));
            palette.SetAnsi(7, Rgba.FromRgb(0xEE, 0xE8, 0xD5));
            palette.SetAnsi(8, Rgba.FromRgb(0x58, 0x6E, 0x75));
            palette.SetAnsi(9, Rgba.FromRgb(0xCB, 0x4B, 0x16));
            palette.SetAnsi(10, Rgba.FromRgb(0x85, 0x99, 0x00));
            palette.SetAnsi(11, Rgba.FromRgb(0xB5, 0x89, 0x00));
            palette.SetAnsi(12, Rgba.FromRgb(0x26, 0x8B, 0xD2));
            palette.SetAnsi(13, Rgba.FromRgb(0x6C, 0x71, 0xC4));
            palette.SetAnsi(14, Rgba.FromRgb(0x93, 0xA1, 0xA1));
            palette.SetAnsi(15, Rgba.FromRgb(0xFD, 0xF6, 0xE3));
            return;
        }
        palette.DefaultForeground = Rgba.FromRgb(0xF8, 0xF8, 0xF2);
        palette.DefaultBackground = Rgba.FromRgb(0x28, 0x2A, 0x36);
        palette.CursorColor = Rgba.FromRgb(0xF8, 0xF8, 0xF2);
        palette.SelectionBackground = Rgba.FromRgb(0x44, 0x47, 0x5A);
        palette.SearchMatchBackground = new(0x59, 0xF1, 0xFA, 0x8C);
        palette.SearchCurrentBackground = new(0x73, 0x8B, 0xE9, 0xFD);
        palette.SetAnsi(0, Rgba.FromRgb(0x21, 0x22, 0x2C));
        palette.SetAnsi(1, Rgba.FromRgb(0xFF, 0x55, 0x55));
        palette.SetAnsi(2, Rgba.FromRgb(0x50, 0xFA, 0x7B));
        palette.SetAnsi(3, Rgba.FromRgb(0xF1, 0xFA, 0x8C));
        palette.SetAnsi(4, Rgba.FromRgb(0xBD, 0x93, 0xF9));
        palette.SetAnsi(5, Rgba.FromRgb(0xFF, 0x79, 0xC6));
        palette.SetAnsi(6, Rgba.FromRgb(0x8B, 0xE9, 0xFD));
        palette.SetAnsi(7, Rgba.FromRgb(0xF8, 0xF8, 0xF2));
        palette.SetAnsi(8, Rgba.FromRgb(0x62, 0x72, 0xA4));
        palette.SetAnsi(9, Rgba.FromRgb(0xFF, 0x6E, 0x6E));
        palette.SetAnsi(10, Rgba.FromRgb(0x69, 0xFF, 0x94));
        palette.SetAnsi(11, Rgba.FromRgb(0xFF, 0xFF, 0xA5));
        palette.SetAnsi(12, Rgba.FromRgb(0xD6, 0xAC, 0xFF));
        palette.SetAnsi(13, Rgba.FromRgb(0xFF, 0x92, 0xDF));
        palette.SetAnsi(14, Rgba.FromRgb(0xA4, 0xFF, 0xFF));
        palette.SetAnsi(15, Rgba.FromRgb(0xFF, 0xFF, 0xFF));
    }

    /// <summary>终端默认背景整屏填充的不透明度（0..1）。</summary>
    public double BackgroundOpacity
    {
        get;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - field) < 0.001)
            {
                return;
            }
            field = clamped;
            InvalidateTerminal();
        }
    } = 1.0;

    // ---- 单元格度量与网格排布 ------------------------------------------------

    // 用 64 个等宽 ASCII 字符均摊段落测量精度，避免单字或短串带来的取整误差在长命令行上放大。
    private const string CellWidthProbe =
        "0000000000000000000000000000000000000000000000000000000000000000";

    private void RecomputeMetrics()
    {
        float fontSize = (float)Math.Max(MinFontSize, FontSize);
        var req = new TextMeasureRequest(CellWidthProbe, fontSize, float.PositiveInfinity, 400, 0f, _measureFontFamily);
        TextMetrics metrics = _textMeasurer.Measure(in req);
        _metricsMeasuredNative = _textMeasurer.IsNativeBacked;
        double charWidth = metrics.Width > 0f ? metrics.Width / (double)CellWidthProbe.Length : fontSize * 0.6;
        // 内置 Cascadia Mono 的 hhea 为 1900 / -480 / 0，unitsPerEm 为 2048。
        // 段落测量包含平台行距；PTY 的格高只按字体本身和用户行高计算，避免不同后端的行数漂移。
        double naturalHeight = _primaryFontFamily.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
            ? fontSize * (2380d / 2048d)
            : metrics.Height > 0f ? metrics.Height : fontSize * 1.4;
        // WowUI 文本段落按字体真实浮点步进排版，不能把格宽取整（否则 14px Cascadia Mono 的 8.203px
        // 被截断为 8px，长命令行上光标会持续左漂到文字中间）。背景/光标矩形仍由 DevicePixelGrid 吸附无缝拼接。
        CellWidthForTest = Math.Max(1.0, charWidth);
        CellHeightForTest = Math.Max(1, Math.Ceiling(naturalHeight * LineHeight));
        InvalidateCachedTextStyles();
    }

    private void RelayoutFromBounds() => ApplyLayoutSize(_lastArrangedBounds.Width, _lastArrangedBounds.Height);

    private void ReconcileGridWithLayout()
    {
        if (_appliedColumns <= 0)
        {
            return;
        }
        if (Emulator.Columns == _appliedColumns && Emulator.Rows == _appliedRows)
        {
            return;
        }
        RelayoutFromBounds();
    }

    private void ApplyLayoutSize(double width, double height)
    {
        if (CellWidthForTest <= 0 || CellHeightForTest <= 0)
        {
            return;
        }
        double pad = ContentPadding;
        int cols = (int)((width - pad * 2 - GutterWidth() - RightPadding) / CellWidthForTest);
        int rows = (int)((height - pad * 2) / CellHeightForTest);
        if (cols < 2 || rows < 2)
        {
            return;
        }
        if (cols == Emulator.Columns && rows == Emulator.Rows)
        {
            _appliedColumns = cols;
            _appliedRows = rows;
            RaisePtySizeChangedIfPixelsMoved();
            return;
        }

        Emulator.Resize(cols, rows);
        _appliedColumns = cols;
        _appliedRows = rows;
        _scrollOffset = Math.Clamp(_scrollOffset, 0, Emulator.Screen.ScrollbackCount);
        _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
        ClearFolds();
        ClearSelection();
        InvalidateTerminal();
        ScrollChanged?.Invoke();
        RaisePtySizeChanged(cols, rows);
    }

    private void OnHostGeometryChanged(int cols, int rows)
    {
        if (CheckUiAccess())
        {
            AdoptHostGeometry(cols, rows);
        }
        else
        {
            PostToUi(() => AdoptHostGeometry(cols, rows));
        }
    }

    private void AdoptHostGeometry(int cols, int rows)
    {
        if (cols == _appliedColumns && rows == _appliedRows)
        {
            return;
        }
        _appliedColumns = cols;
        _appliedRows = rows;
        _scrollOffset = Math.Clamp(_scrollOffset, 0, Emulator.Screen.ScrollbackCount);
        _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
        ClearFolds();
        ClearSelection();
        InvalidateTerminal();
        ScrollChanged?.Invoke();
        RaisePtySizeChanged(cols, rows);
    }

    // ---- PTY 尺寸与设备像素栅格 ----------------------------------------------

    private double _ptyScaling = 1;
    private PtySize _reportedPtySize;
    private DevicePixelGrid _pixels = new(0, 0, 1);

    private PtySize PtySizeFor(int cols, int rows) =>
        new(
            cols,
            rows,
            (int)Math.Round(cols * CellWidthForTest * _ptyScaling),
            (int)Math.Round(rows * CellHeightForTest * _ptyScaling));

    private double CurrentRenderScaling() =>
        RenderScalingOverrideForTest > 0
            ? RenderScalingOverrideForTest
            : _scalingProvider?.Invoke() ?? (_context is { ScaleFactor: > 0f } ctx ? ctx.ScaleFactor : 1.0);

    private void RaisePtySizeChanged(int cols, int rows)
    {
        _ptyScaling = CurrentRenderScaling();
        _reportedPtySize = PtySizeFor(cols, rows);
        PtySizeChanged?.Invoke(_reportedPtySize);
    }

    private void RaisePtySizeChangedIfPixelsMoved()
    {
        if (_appliedColumns <= 0)
        {
            return;
        }
        _ptyScaling = CurrentRenderScaling();
        if (PtySizeFor(_appliedColumns, _appliedRows) != _reportedPtySize)
        {
            RaisePtySizeChanged(_appliedColumns, _appliedRows);
        }
    }

    private void RefreshPixelGrid()
    {
        double scale = CurrentRenderScaling();
        double rootX = 0;
        double rootY = 0;
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            LayoutRect box = arena.GetBoxModel(RootNode).BorderBox;
            rootX = box.X;
            rootY = box.Y;
        }
        _pixels = new(rootX + ContentPadding + GutterWidth(), rootY + ContentPadding, scale);
    }

    private LayoutRect CellRect(int col, int width, double y) =>
        _pixels.Snap(new((float)(col * CellWidthForTest), (float)y, (float)(CellWidthForTest * width), (float)CellHeightForTest));

    // ---- 侧栏度量、折叠与测试探针 -------------------------------------------

    private const string GutterTimeFormat = "HH:mm:ss.fff";
    private const string GutterTimeFormatSeconds = "HH:mm:ss";

    private GutterLayout Gutter =>
        new(CellWidthForTest, ShowLineTimestamp, ShowLineNumber, ShowFoldMarker, GutterBlank, Emulator.HasPromptMarks, ShowLineTimestampMillis, ShowFoldGuideLine);

    private bool GutterEnabled => Gutter.Enabled;
    private double GutterWidth() => Gutter.TotalWidth;

    internal int FoldCountForTest => _foldModel.Count;
    internal double CellWidthForTest { get; private set; } = 8;
    internal double CellHeightForTest { get; private set; } = 20;
    internal GutterLayout GutterForTest => Gutter;
    internal double RenderScalingOverrideForTest { get; set; }
    internal void DesyncGridForTest(int cols, int rows) => Emulator.Resize(cols, rows);

    internal LayoutRect CellRectForTest(int col, int screenRow, int width = 1)
    {
        RefreshPixelGrid();
        return CellRect(col, width, screenRow * CellHeightForTest);
    }

    internal static bool ShowsGutterFor(TerminalRow line, int absoluteRow, int cursorAbsoluteRow) =>
        line.LastNonBlank() >= 0 || (line.Timestamp is not null && absoluteRow <= cursorAbsoluteRow);

    internal static ReadOnlySpan<char> FormatGutterTimestamp(DateTime timestamp, Span<char> buffer, bool showMillis)
    {
        buffer[0] = '[';
        string format = showMillis ? GutterTimeFormat : GutterTimeFormatSeconds;
        timestamp.TryFormat(buffer[1..], out int length, format, CultureInfo.InvariantCulture);
        buffer[++length] = ']';
        buffer[++length] = ' ';
        return buffer[..++length];
    }

    internal static ReadOnlySpan<char> FormatGutterLineNumber(int absoluteRow, Span<char> buffer)
    {
        buffer.Fill(' ');
        (absoluteRow + 1).TryFormat(buffer, out int digits, provider: CultureInfo.InvariantCulture);
        int width = Math.Max(digits, GutterLayout.NumberDigits);
        if (digits < width)
        {
            buffer[..digits].CopyTo(buffer[(width - digits)..]);
            buffer[..(width - digits)].Fill(' ');
        }
        buffer[width] = ' ';
        return buffer[..(width + 1)];
    }

    private readonly GutterFoldModel _foldModel = new();
    private int[] _screenToAbs = [];
    private int _foldHoverAbs = -1;

    private void BuildScreenRowMap(TerminalScreen screen, int rows)
    {
        if (_screenToAbs.Length != rows)
        {
            _screenToAbs = new int[rows];
        }
        List<int>? visible = _foldModel.VisibleRowsOrNull(screen);
        GutterFoldModel.FillScreenRowMap(_screenToAbs, visible, screen.TotalRows, rows, ref _scrollOffset);
    }

    private void ClearFolds() => _foldModel.Clear();

    internal bool IsFoldTargetRow(int abs)
    {
        TerminalScreen screen = Emulator.Screen;
        if (abs < 0 || abs >= screen.TotalRows)
        {
            return false;
        }
        if (_foldModel.IsAnchor(screen, abs))
        {
            return true;
        }
        return ShowsGutterFor(screen.ViewLine(abs), abs, screen.ScrollbackCount + screen.CursorY);
    }

    private void ToggleFoldAt(int screenRow)
    {
        int abs = AbsoluteForScreenRow(screenRow);
        if (!IsFoldTargetRow(abs))
        {
            return;
        }
        if (_foldModel.IsAnchor(Emulator.Screen, abs))
        {
            if (_foldModel.Toggle(Emulator.Screen, abs))
            {
                AfterFoldChange();
            }
            return;
        }
        if (Emulator.HasPromptMarks
            && CommandBlocks.BlockAt(Emulator.Screen, abs) is { HasOutput: true } block
            && _foldModel.FoldRegion(Emulator.Screen, block.PromptRow, block.PromptRow, block.LastRow))
        {
            AfterFoldChange();
            return;
        }
        if (_foldModel.Toggle(Emulator.Screen, abs))
        {
            AfterFoldChange();
        }
    }

    private void JumpToPrompt(int direction)
    {
        TerminalScreen screen = Emulator.Screen;
        int from = AbsoluteForScreenRow(0);
        if (from < 0)
        {
            from = Math.Max(0, screen.TotalRows - screen.Rows);
        }
        int target = direction > 0
            ? CommandBlocks.PreviousPrompt(screen, from)
            : CommandBlocks.NextPrompt(screen, from);
        if (target < 0)
        {
            return;
        }
        ScrollOffset = screen.TotalRows - screen.Rows - target;
    }

    private bool SelectCommandOutputAt(int screenRow)
    {
        int abs = AbsoluteForScreenRow(screenRow);
        if (CommandBlocks.BlockAt(Emulator.Screen, abs) is not { HasOutput: true } block)
        {
            return false;
        }
        ClearSelectionMatches();
        _extraSelections.Clear();
        _selectionAnchor = (block.OutputStart, 0);
        _selectionCaret = (block.LastRow, Emulator.Screen.Columns);
        _selecting = false;
        _blockSelection = false;
        InvalidateLayers(forceBands: false);
        if (CopyOnSelect)
        {
            _ = CopyAsync();
        }
        return true;
    }

    private void AfterFoldChange()
    {
        _selectionMatchesDirty = true;
        InvalidateTerminal();
        ScrollChanged?.Invoke();
    }

    // ---- 侧栏上下文菜单（框架无关模型）--------------------------------------

    private void ShowGutterContextMenu(int screenRow, float localX, float localY)
    {
        int absRow = AbsoluteForScreenRow(screenRow);
        GutterContextMenuModel model = BuildGutterContextMenu(absRow, screenRow, localX, localY);
        GutterContextMenuRequested?.Invoke(model);
    }

    /// <summary>构建侧栏右键菜单模型（不弹出）。供宿主渲染 <c>ArcContextMenu</c> 与测试直接检视。</summary>
    public GutterContextMenuModel BuildGutterContextMenu(int absRow = -1, int screenRow = -1, float x = 0f, float y = 0f)
    {
        GutterMenuLabels labels = GutterMenu;
        var items = new List<GutterMenuItem>(10);
        if (absRow >= 0 && Emulator.HasPromptMarks && CommandBlocks.BlockAt(Emulator.Screen, absRow) is { } block)
        {
            CommandInput? input = CommandBlocks.CommandInputOf(Emulator.Screen, block);
            AddCommandBlockItems(items, labels, input);
            AddCommandBlockActionItems(items, block, input);
            items.Add(GutterMenuItem.CreateSeparator());
        }
        AddGutterMenuItem(items, labels.LineNumber, ShowLineNumber, v => ShowLineNumber = v);
        AddGutterMenuItem(items, labels.Timestamp, ShowLineTimestamp, v => ShowLineTimestamp = v);
        AddGutterMenuItem(items, labels.GuideLine, ShowFoldGuideLine, v => ShowFoldGuideLine = v);
        AddGutterMenuItem(items, labels.FoldMarker, ShowFoldMarker, v => ShowFoldMarker = v);
        AddGutterMenuItem(items, labels.Blank, GutterBlank, v => GutterBlank = v);
        return new GutterContextMenuModel(items, screenRow, absRow, new LayoutRect(x, y, 0f, 0f));
    }

    private void AddGutterMenuItem(List<GutterMenuItem> items, string label, bool on, Action<bool> set)
    {
        items.Add(GutterMenuItem.CreateToggle(label, on, staysOpenOnClick: true, next =>
        {
            set(next);
            GutterOptionsChanged?.Invoke(ShowLineTimestamp, ShowLineNumber, ShowFoldMarker, GutterBlank, ShowFoldGuideLine);
        }));
    }

    private void AddCommandBlockItems(List<GutterMenuItem> items, GutterMenuLabels labels, CommandInput? input)
    {
        items.Add(GutterMenuItem.CreateAction(
            labels.CopyCommand,
            isEnabled: input is { CanCopy: true },
            onClick: () =>
            {
                if (input is { CanCopy: true })
                {
                    _ = CopyCommandAsync(input.Text);
                }
            }));

        items.Add(GutterMenuItem.CreateAction(
            labels.RerunCommand,
            isEnabled: input is { CanRerun: true } && CommandBlocks.IsIdleAtPrompt(Emulator),
            onClick: () =>
            {
                if (input is not null)
                {
                    _ = RerunCommandAsync(input);
                }
            }));
    }

    private void AddCommandBlockActionItems(List<GutterMenuItem> items, CommandBlock block, CommandInput? input)
    {
        if (CommandBlockActions?.Invoke() is not { Count: > 0 } actions)
        {
            return;
        }
        int cursorAbs = Emulator.Screen.ScrollbackCount + Emulator.Screen.CursorY;
        bool running = Emulator.IsCommandRunning && cursorAbs >= block.PromptRow && cursorAbs <= block.LastRow;
        bool usable = !running && (input is null ? block.HasOutput : input.CanCopy);
        CommandBlockSnapshot? snapshot = usable
            ? new CommandBlockSnapshot(
                input?.Text,
                CommandBlocks.OutputOf(Emulator.Screen, block, CommandBlockActionOutputMaxLines, CommandBlockActionOutputMaxChars),
                block.ExitCode)
            : null;
        foreach (CommandBlockMenuAction action in actions)
        {
            string title = block.Failed && !string.IsNullOrWhiteSpace(action.FailedTitle) ? action.FailedTitle : action.Title;
            string id = action.Id;
            items.Add(GutterMenuItem.CreateAction(
                title,
                isEnabled: snapshot is not null,
                onClick: () =>
                {
                    if (snapshot is not null)
                    {
                        CommandBlockActionInvoked?.Invoke(id, snapshot);
                    }
                }));
        }
    }

    private async Task CopyCommandAsync(string text)
    {
        if (_clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    internal async Task<bool> RerunCommandAsync(CommandInput input)
    {
        if (!input.CanRerun || !CommandBlocks.IsIdleAtPrompt(Emulator))
        {
            return false;
        }
        if (input.IsMultiline
            && !Emulator.Modes.BracketedPaste
            && ConfirmMultilinePaste
            && CommandRerunConfirmation is { } confirm)
        {
            bool approved = await confirm(input.Text);
            PostToUi(() => Focus());
            if (!approved || !CommandBlocks.IsIdleAtPrompt(Emulator))
            {
                return false;
            }
        }
        if (CommandRerunRequested is { } host)
        {
            host(input.Text);
        }
        else
        {
            if (input.IsMultiline)
            {
                WritePasteInput(input.Text);
            }
            else
            {
                WriteTextInput(input.Text);
            }
            WriteKeyInput(TerminalKey.Enter, KeyModifiers.None);
        }
        Focus();
        return true;
    }

    /// <summary>侧栏右键菜单各部件的本地化标签。</summary>
    public sealed record GutterMenuLabels(
        string LineNumber,
        string Timestamp,
        string FoldMarker,
        string Blank,
        string GuideLine,
        string CopyCommand,
        string RerunCommand);

    private int ScreenRowForAbsolute(int abs)
    {
        for (int sr = 0; sr < _screenToAbs.Length; sr++)
        {
            if (_screenToAbs[sr] == abs)
            {
                return sr;
            }
        }
        return -1;
    }

    private int AbsoluteForScreenRow(int screenRow) =>
        screenRow >= 0 && screenRow < _screenToAbs.Length ? _screenToAbs[screenRow] : -1;

    private static Rgba Blend(Rgba a, Rgba b, double t)
    {
        static byte Lerp(byte x, byte y, double f) => (byte)Math.Round(x + (y - x) * f);
        return new Rgba(0xFF, Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t));
    }

    // ---- 语义与用户规则逐列计算 ----------------------------------------------

    private void ComputeHighlightColumns(TerminalRow line, int cols, out SemanticKind?[]? semantic, out short[]? user)
    {
        semantic = null;
        user = null;
        int lastNonBlank = -1;
        for (int i = 0; i < cols; i++)
        {
            if (line[i].Rune != 0)
            {
                lastNonBlank = i;
            }
        }
        if (lastNonBlank < 0)
        {
            return;
        }
        List<int> colByChar = _semanticColByChar;
        colByChar.Clear();
        int length = 0;
        for (int i = 0; i <= lastNonBlank; i++)
        {
            TerminalCell cell = line[i];
            if (cell.IsWideTrailing)
            {
                continue;
            }
            int written = cell.AppendTo(_semanticLineChars.AsSpan(length));
            if (written < 0)
            {
                Array.Resize(ref _semanticLineChars, Math.Max(_semanticLineChars.Length * 2, length + 64));
                i--;
                continue;
            }
            for (int k = 0; k < written; k++)
            {
                colByChar.Add(i);
            }
            length += written;
        }
        LineHighlights matches = HighlightsFor(_semanticLineChars.AsSpan(0, length));

        if (matches.Semantic.Count > 0)
        {
            if (_semanticByColumn.Length < cols)
            {
                _semanticByColumn = new SemanticKind?[cols];
            }
            SemanticKind?[] byColumn = _semanticByColumn;
            Array.Clear(byColumn, 0, cols);
            foreach (SemanticSpan span in matches.Semantic)
            {
                int end = Math.Min(span.End, colByChar.Count);
                for (int ci = span.Start; ci < end; ci++)
                {
                    int c = colByChar[ci];
                    if (c >= 0 && c < cols)
                    {
                        byColumn[c] = span.Kind;
                    }
                }
            }
            semantic = byColumn;
        }
        if (matches.User.Length > 0)
        {
            if (_userRuleByColumn.Length < cols)
            {
                _userRuleByColumn = new short[cols];
            }
            short[] byColumn = _userRuleByColumn;
            Array.Clear(byColumn, 0, cols);
            foreach (OutputHighlightSpan span in matches.User)
            {
                int end = Math.Min(span.Start + span.Length, colByChar.Count);
                for (int ci = span.Start; ci < end; ci++)
                {
                    int c = colByChar[ci];
                    if (c >= 0 && c < cols && byColumn[c] == 0)
                    {
                        byColumn[c] = (short)(span.RuleIndex + 1);
                    }
                }
            }
            user = byColumn;
        }
    }

    private LineHighlights HighlightsFor(ReadOnlySpan<char> text)
    {
        if (_semanticSpanCacheBySpan.TryGetValue(text, out LineHighlights? cached))
        {
            return cached;
        }
        if (_semanticSpanCache.Count > 1024)
        {
            _semanticSpanCache.Clear();
        }
        IReadOnlyList<SemanticSpan> semantic = SemanticMatcher.Match(text);
        OutputHighlightSpan[] user = [];
        bool complete = true;
        if (OutputRules.HasHighlights)
        {
            _userSpanScratch.Clear();
            complete = OutputRules.CollectHighlights(text, _userSpanScratch);
            user = [.. _userSpanScratch];
        }
        LineHighlights matches = semantic.Count == 0 && user.Length == 0 ? LineHighlights.None : new(semantic, user);
        if (complete)
        {
            _semanticSpanCache[new(text)] = matches;
        }
        HighlightMissCountForTest++;
        return matches;
    }

    internal int HighlightMissCountForTest { get; private set; }

    internal OutputHighlightStyle? UserHighlightAtForTest(int screenRow, int col)
    {
        TerminalRow line = Emulator.Screen.ActiveLine(screenRow);
        ComputeHighlightColumns(line, Emulator.Columns, out _, out short[]? user);
        return user is not null && col < user.Length && user[col] > 0
            ? OutputRules.Highlights[user[col] - 1].Style
            : null;
    }

    private static Rgba SemanticColor(TerminalPalette palette, SemanticKind kind) =>
        kind switch
        {
            SemanticKind.Error => palette[9],
            SemanticKind.Warning => palette[11],
            SemanticKind.Success => palette[10],
            SemanticKind.Url => palette[12],
            SemanticKind.IpAddress => palette[14],
            SemanticKind.Option => palette[13],
            SemanticKind.Number => palette[6],
            _ => palette.DefaultForeground,
        };

    // ---- 选区与缓冲区搜索 ---------------------------------------------------

    private ((int Row, int Col) Start, (int Row, int Col) End)? NormalizedSelection() =>
        _selectionAnchor is { } a && _selectionCaret is { } c
            ? TerminalSelectionMath.Normalize(a, c, _blockSelection)
            : null;

    /// <summary>当前（或最近一次）选区是否为 Alt+拖拽矩形块选。</summary>
    public bool IsBlockSelection => _blockSelection && NormalizedSelection() is not null;

    private SelectionSpan? LiveSelection() =>
        _selectionAnchor is { } a && _selectionCaret is { } c
            ? SelectionSpan.FromDrag(a, c, _blockSelection)
            : null;

    private List<SelectionSpan> SelectionSpans()
    {
        _spanBuffer.Clear();
        foreach (SelectionSpan span in _extraSelections)
        {
            if (!span.IsEmpty)
            {
                _spanBuffer.Add(span);
            }
        }
        if (LiveSelection() is { IsEmpty: false } live)
        {
            _spanBuffer.Add(live);
        }
        _spanBuffer.Sort(static (x, y) =>
            x.Start.Row != y.Start.Row ? x.Start.Row - y.Start.Row : x.Start.Col - y.Start.Col);
        return _spanBuffer;
    }

    private void CommitLiveSelection()
    {
        if (LiveSelection() is { IsEmpty: false } live)
        {
            _extraSelections.Add(live);
        }
    }

    private bool HasSelectionAnchor =>
        _extraSelections.Count > 0 || NormalizedSelection() is not null;

    private int CollectRowSpans(List<SelectionSpan> spans, int absoluteRow, int columns)
    {
        int count = 0;
        foreach (SelectionSpan span in spans)
        {
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), span.Block, absoluteRow, columns);
            if (to <= from)
            {
                continue;
            }
            if (count == _rowSpanBuffer.Length)
            {
                Array.Resize(ref _rowSpanBuffer, count * 2);
            }
            _rowSpanBuffer[count++] = (from, to);
        }
        return count;
    }

    private bool IsSelectedColumn(int count, int col)
    {
        for (int i = 0; i < count; i++)
        {
            if (col >= _rowSpanBuffer[i].From && col < _rowSpanBuffer[i].To)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>搜索整个缓冲区（不区分大小写）。</summary>
    public IReadOnlyList<BufferSearchHit> SearchBuffer(string query) =>
        BufferSearch.FindAll(Emulator.Screen, query);

    /// <summary>按逻辑行搜索整个缓冲区。</summary>
    public BufferSearchResult SearchBuffer(string query, BufferSearchOptions options) =>
        BufferSearch.FindMatches(Emulator.Screen, query, options);

    /// <summary>提取当前单行选区用于 Ctrl+F 搜索框预填。</summary>
    public string? GetSingleLineSelectionForSearch()
    {
        string selected = GetSelectedText();
        if (string.IsNullOrWhiteSpace(selected) || selected.Length > 256)
        {
            return null;
        }
        if (selected.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            return null;
        }
        return selected;
    }

    /// <summary>导出整个缓冲区为纯文本（按逻辑行拼接软换行）。</summary>
    public string GetBufferText()
    {
        TerminalScreen screen = Emulator.Screen;
        var sb = new StringBuilder();
        int lastNonEmpty = -1;
        int lineStart = 0;
        for (int row = 0; row < screen.TotalRows; row++)
        {
            TerminalRow line = screen.ViewLine(row);
            sb.Append(line.GetText());
            if (line.Wrapped && row + 1 < screen.TotalRows)
            {
                continue;
            }
            while (sb.Length > lineStart && char.IsWhiteSpace(sb[^1]))
            {
                sb.Length--;
            }
            bool empty = sb.Length == lineStart;
            sb.AppendLine();
            if (!empty)
            {
                lastNonEmpty = sb.Length;
            }
            lineStart = sb.Length;
        }
        if (lastNonEmpty < 0)
        {
            return string.Empty;
        }
        sb.Length = lastNonEmpty;
        return sb.ToString();
    }

    /// <summary>设置搜索命中高亮。</summary>
    public void SetSearchHighlights(IReadOnlyList<BufferSearchHit> hits, int currentIndex)
    {
        if (hits.Count == 0)
        {
            ClearSearchHighlights();
            return;
        }
        var map = new Dictionary<int, List<(int, int, bool)>>();
        for (int i = 0; i < hits.Count; i++)
        {
            BufferSearchHit hit = hits[i];
            if (!map.TryGetValue(hit.Row, out List<(int, int, bool)>? spans))
            {
                map[hit.Row] = spans = [];
            }
            spans.Add((hit.StartCol, hit.StartCol + hit.Length, i == currentIndex));
        }
        _searchHighlights = map;
        InvalidateTerminal();
    }

    /// <summary>设置逻辑行搜索命中高亮。</summary>
    public void SetSearchMatchHighlights(IReadOnlyList<BufferSearchMatch> matches, int currentIndex)
    {
        if (matches.Count == 0)
        {
            ClearSearchHighlights();
            return;
        }
        var map = new Dictionary<int, List<(int, int, bool)>>();
        for (int i = 0; i < matches.Count; i++)
        {
            bool isCurrent = i == currentIndex;
            foreach (BufferSearchHit hit in matches[i].Segments)
            {
                if (!map.TryGetValue(hit.Row, out List<(int, int, bool)>? spans))
                {
                    map[hit.Row] = spans = [];
                }
                spans.Add((hit.StartCol, hit.StartCol + hit.Length, isCurrent));
            }
        }
        _searchHighlights = map;
        InvalidateTerminal();
    }

    /// <summary>清除所有搜索命中高亮。</summary>
    public void ClearSearchHighlights()
    {
        if (_searchHighlights is null)
        {
            return;
        }
        _searchHighlights = null;
        InvalidateTerminal();
    }

    /// <summary>滚动并选中指定搜索命中。</summary>
    public void ShowHit(BufferSearchHit hit) =>
        ShowMatch(new BufferSearchMatch([hit]), scrollIfVisible: true);

    /// <summary>滚动（按需）并选中逻辑搜索命中。</summary>
    public void ShowMatch(BufferSearchMatch match, bool scrollIfVisible = false)
    {
        ArgumentNullException.ThrowIfNull(match);
        TerminalScreen screen = Emulator.Screen;

        bool unfolded = false;
        foreach (BufferSearchHit seg in match.Segments)
        {
            if (_foldModel.UnfoldContaining(screen, seg.Row))
            {
                unfolded = true;
            }
        }
        if (unfolded)
        {
            AfterFoldChange();
        }

        ClearSelectionMatches();
        _extraSelections.Clear();
        BufferSearchHit first = match.Primary;
        BufferSearchHit last = match.Last;
        _selectionAnchor = (first.Row, first.StartCol);
        _selectionCaret = (last.Row, last.StartCol + last.Length);
        _blockSelection = false;

        int rows = Math.Max(1, Emulator.Rows);
        List<int>? visible = _foldModel.VisibleRowsOrNull(screen);
        int totalVisible = visible?.Count ?? screen.TotalRows;
        int maxTop = Math.Max(0, totalVisible - rows);

        int firstVisIdx = visible is null ? first.Row : visible.BinarySearch(first.Row);
        int lastVisIdx = visible is null ? last.Row : visible.BinarySearch(last.Row);
        if (firstVisIdx < 0)
        {
            firstVisIdx = Math.Clamp(first.Row, 0, Math.Max(0, totalVisible - 1));
        }
        if (lastVisIdx < 0)
        {
            lastVisIdx = firstVisIdx;
        }

        int currentTop = Math.Max(0, totalVisible - rows - _scrollOffset);
        int currentBottom = currentTop + rows - 1;
        bool alreadyVisible = firstVisIdx >= currentTop && lastVisIdx <= currentBottom;

        if (scrollIfVisible || !alreadyVisible)
        {
            int desiredTop = Math.Max(0, firstVisIdx - rows / 2);
            ScrollOffset = maxTop - Math.Min(desiredTop, maxTop);
        }
        InvalidateTerminal();
    }

    /// <summary>返回当前选中的文本。</summary>
    public string GetSelectedText()
    {
        List<SelectionSpan> spans = SelectionSpans();
        if (spans.Count == 0)
        {
            return string.Empty;
        }
        TerminalScreen screen = Emulator.Screen;
        var sb = new StringBuilder();
        for (int i = 0; i < spans.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }
            AppendSpanText(sb, screen, spans[i]);
        }
        return TrimTrailingWhitespaceOnCopy ? sb.ToString().TrimEnd() : sb.ToString();
    }

    private void AppendSpanText(StringBuilder sb, TerminalScreen screen, SelectionSpan span)
    {
        int lineStart = sb.Length;
        for (int row = span.Start.Row; row <= span.End.Row && row < screen.TotalRows; row++)
        {
            TerminalRow line = screen.ViewLine(row);
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), span.Block, row, line.Columns);
            bool continues = !span.Block && row != span.End.Row && line.Wrapped;
            if (continues)
            {
                while (to > from && line[to - 1] is { Rune: 0, IsWideTrailing: false })
                {
                    to--;
                }
            }
            for (int col = from; col < to; col++)
            {
                TerminalCell cell = line[col];
                if (!cell.IsWideTrailing)
                {
                    sb.Append(cell.Rune == 0 ? " " : char.ConvertFromUtf32(cell.Rune));
                }
            }
            if (continues)
            {
                continue;
            }
            if (TrimTrailingWhitespaceOnCopy)
            {
                while (sb.Length > lineStart && sb[^1] == ' ')
                {
                    sb.Length--;
                }
            }
            if (row != span.End.Row)
            {
                sb.Append('\n');
                lineStart = sb.Length;
            }
        }
    }

    private (int Row, int Col) PointToCell(double localX, double localY)
    {
        (double cx, double cy) = ToContent(localX, localY);
        int col = (int)((cx - GutterWidth()) / CellWidthForTest);
        if (_screenToAbs.Length != Emulator.Rows)
        {
            BuildScreenRowMap(Emulator.Screen, Emulator.Rows);
        }
        int maxRow = Math.Max(0, _screenToAbs.Length - 1);
        int screenRow = Math.Clamp((int)(cy / CellHeightForTest), 0, maxRow);
        int row = AbsoluteForScreenRow(screenRow);
        if (row < 0)
        {
            row = Math.Max(0, Emulator.Screen.TotalRows - 1);
        }
        return (row, Math.Clamp(col, 0, Emulator.Columns));
    }

    private (double LocalX, double LocalY) ToLocal(RoutedEvent e)
    {
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            LayoutRect box = arena.GetBoxModel(RootNode).BorderBox;
            return (e.PointerX - box.X, e.PointerY - box.Y);
        }
        return (e.PointerX, e.PointerY);
    }

    // ---- WowUI 事件注册与分发 ------------------------------------------------

    private void RegisterNodeEvents(NodeArena arena, NodeId root)
    {
        arena.AddEventListener(root, EventKind.Focus, OnFocusEvent);
        arena.AddEventListener(root, EventKind.Blur, OnBlurEvent);
        arena.AddEventListener(root, EventKind.KeyDown, OnKeyDown);
        arena.AddEventListener(root, EventKind.KeyUp, OnKeyUp);
        arena.AddEventListener(root, EventKind.TextInput, OnTextInput);
        arena.AddEventListener(root, EventKind.PointerDown, OnPointerDown);
        arena.AddEventListener(root, EventKind.DoubleClick, OnDoubleClick);
        arena.AddEventListener(root, EventKind.PointerMove, OnPointerMove);
        arena.AddEventListener(root, EventKind.PointerUp, OnPointerUp);
        arena.AddEventListener(root, EventKind.PointerLeave, OnPointerLeave);
        arena.AddEventListener(root, EventKind.Scroll, OnScroll);
        arena.AddEventListener(root, EventKind.CompositionUpdate, OnCompositionUpdate);
        arena.AddEventListener(root, EventKind.CompositionEnd, OnCompositionEnd);
    }

    private void OnFocusEvent(RoutedEvent e) => OnFocusEntered();

    private void OnBlurEvent(RoutedEvent e) => OnFocusExited();

    private void OnFocusEntered()
    {
        _hasFocus = true;
        UpdateCursorBlinkTimer();
        if (ImeEnabled)
        {
            _imeBridge?.BeginTextInput(GetImeCompositionRectInWindow());
        }
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            _automationPeer.SyncTo(arena, RootNode);
        }
        InvalidateOverlayOnly();
        GotFocus?.Invoke();
    }

    private void OnFocusExited()
    {
        _hasFocus = false;
        _ctrlHeld = false;
        ClearLinkHover();
        SetPreedit(null, null);
        _imeBridge?.EndTextInput();
        UpdateCursorBlinkTimer();
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            _automationPeer.SyncTo(arena, RootNode);
        }
        InvalidateOverlayOnly();
        LostFocus?.Invoke();
    }

    private void OnCompositionUpdate(RoutedEvent e)
    {
        if (ImeEnabled)
        {
            SetPreedit(e.Text, e.Text?.Length);
        }
    }

    private void OnCompositionEnd(RoutedEvent e) => SetPreedit(null, null);

    private void OnTextInput(RoutedEvent e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }
        byte[] bytes = InputEncoder.EncodeText(e.Text, SessionEncoding);
        if (bytes.Length == 0)
        {
            return;
        }
        SendTypedInput(bytes);
        if (ScrollOnKeystroke)
        {
            _scrollOffset = 0;
        }
        ClearSelection();
        ResetCursorBlink();
        InvalidateLayers(forceBands: false);
        e.StopPropagation();
        e.PreventDefault();
    }

    /// <summary>
    /// 同步按键处理器（严禁写成 <c>async</c>，确保 <c>StopPropagation</c> / <c>PreventDefault</c>
    /// 在返回前立即可见，避免 #265 类重复粘贴冒泡）。
    /// </summary>
    private void OnKeyDown(RoutedEvent e)
    {
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key.IsCtrlKey())
        {
            UpdateLinkHoverOnCtrlDown();
        }
        KeyChordText text = KeyChordText.From(e);
        bool altSendsEscape = true;
        if (OperatingSystem.IsMacOS())
        {
            altSendsEscape = MacOptionKey.SendsEscape(MacOptionKeyMode, null);
            if (altSendsEscape)
            {
                text = text with { ConsumedModifiers = text.ConsumedModifiers & ~KeyModifiers.Alt };
            }
        }

        TerminalKeyAction action = TerminalKeyRouter.Classify(
            key,
            e.Modifiers,
            Emulator.Modes,
            Emulator.Type,
            canScrollHistory: Emulator.Screen.MaxScrollback > 0,
            ctrlCCopiesSelection: CtrlCCopiesWhenSelected && HasSelectionAnchor,
            hasPromptMarks: Emulator.HasPromptMarks,
            text: text,
            altSendsEscape: altSendsEscape,
            encoding: SessionEncoding);

        switch (action.Kind)
        {
            case TerminalKeyActionKind.ImePassthrough:
                break;

            case TerminalKeyActionKind.CopySelection:
                e.StopPropagation();
                e.PreventDefault();
                if (e.Modifiers == KeyModifiers.Control)
                {
                    TryCopyOnCtrlC();
                }
                else
                {
                    _ = CopyAsync();
                }
                return;

            case TerminalKeyActionKind.PasteClipboard:
                e.StopPropagation();
                e.PreventDefault();
                _ = PasteAsync();
                return;

            case TerminalKeyActionKind.ScrollHistory:
                ScrollOffset += action.ScrollPageDirection * Math.Max(1, Emulator.Rows - 1);
                e.StopPropagation();
                e.PreventDefault();
                return;

            case TerminalKeyActionKind.JumpPrompt:
                JumpToPrompt(action.ScrollPageDirection);
                e.StopPropagation();
                e.PreventDefault();
                return;

            case TerminalKeyActionKind.SendBytes:
                SendTypedInput(action.Bytes!);
                if (ScrollOnKeystroke)
                {
                    _scrollOffset = 0;
                }
                ClearSelection();
                ResetCursorBlink();
                InvalidateLayers(forceBands: false);
                e.StopPropagation();
                e.PreventDefault();
                break;
        }
    }

    private void OnKeyUp(RoutedEvent e)
    {
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key.IsCtrlKey())
        {
            _ctrlHeld = false;
            ClearLinkHover();
        }
    }

    private void OnPointerDown(RoutedEvent e)
    {
        Focus();
        (double lx, double ly) = ToLocal(e);
        bool isLeft = e.PointerButton == 0;
        bool isMiddle = e.PointerButton == 1;
        bool isRight = e.PointerButton == 2;
        _lastPointerDownWasDoubleClick = false;

        if (_screenToAbs.Length != Emulator.Rows)
        {
            BuildScreenRowMap(Emulator.Screen, Emulator.Rows);
        }

        // 侧栏区域交互。
        (double cx, double cy) = ToContent(lx, ly);
        GutterLayout gutter = Gutter;
        if (cx >= 0 && gutter.ContainsX(cx))
        {
            int screenRow = (int)(cy / CellHeightForTest);
            if (isRight)
            {
                ShowGutterContextMenu(screenRow, (float)lx, (float)ly);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
            if (isLeft && gutter.IsCommandMarkHit(cx))
            {
                SelectCommandOutputAt(screenRow);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
            if (isLeft && gutter.IsFoldColumnHit(cx))
            {
                ToggleFoldAt(screenRow);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
            if (isLeft)
            {
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
        }

        // Ctrl+点击 URL 打开浏览器。
        if (isLeft
            && e.Modifiers.HasFlag(KeyModifiers.Control)
            && !e.Modifiers.HasFlag(KeyModifiers.Shift))
        {
            (int row, int col) = PointToCell(lx, ly);
            string? url = LinkAtCell(row, col);
            if (url is not null)
            {
                OpenLink(url);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
        }

        // 应用鼠标追踪上报。
        if (Emulator.Modes.Mouse != MouseTracking.None
            && _scrollOffset == 0
            && !e.Modifiers.HasFlag(KeyModifiers.Shift))
        {
            TerminalMouseButton? button =
                isLeft ? TerminalMouseButton.Left
                : isRight ? TerminalMouseButton.Right
                : isMiddle ? TerminalMouseButton.Middle
                : null;
            if (button is { } b && SendMouse(TerminalMouseEventType.Press, b, lx, ly, e.Modifiers))
            {
                _mouseButtonDown = b;
                _lastMouseReportCell = ScreenCell(lx, ly);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
        }

        if (isLeft)
        {
            ClearSelectionMatches();
            InvalidateLayers(forceBands: false);

            if (e.ClickCount == 2 && DoubleClickSelectsWord)
            {
                _lastPointerDownWasDoubleClick = true;
                SelectWordAt(
                    PointToCell(lx, ly),
                    append: e.Modifiers.HasFlag(KeyModifiers.Control) && e.Modifiers.HasFlag(KeyModifiers.Shift));
                e.StopPropagation();
                e.PreventDefault();
                return;
            }

            if (e.Modifiers.HasFlag(KeyModifiers.Control) && e.Modifiers.HasFlag(KeyModifiers.Shift))
            {
                CommitLiveSelection();
                _blockSelection = e.Modifiers.HasFlag(KeyModifiers.Alt);
                _selecting = true;
                _selectionAnchor = PointToCell(lx, ly);
                _selectionCaret = _selectionAnchor;
                CapturePointer(e.PointerId);
                InvalidateLayers(forceBands: false);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }

            if (e.Modifiers.HasFlag(KeyModifiers.Shift) && _selectionAnchor is not null)
            {
                _selectionCaret = PointToCell(lx, ly);
                _selecting = true;
                CapturePointer(e.PointerId);
                InvalidateLayers(forceBands: false);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }

            _extraSelections.Clear();
            _blockSelection = e.Modifiers.HasFlag(KeyModifiers.Alt);
            _selecting = true;
            _selectionAnchor = PointToCell(lx, ly);
            _selectionCaret = _selectionAnchor;
            CapturePointer(e.PointerId);
            InvalidateLayers(forceBands: false);
        }
        else if (isRight && RightClickPaste)
        {
            _ = PasteAsync();
        }

        e.StopPropagation();
        e.PreventDefault();
    }

    private void OnDoubleClick(RoutedEvent e)
    {
        if (_lastPointerDownWasDoubleClick || !DoubleClickSelectsWord)
        {
            _lastPointerDownWasDoubleClick = false;
            return;
        }
        (double lx, double ly) = ToLocal(e);
        (double cx, _) = ToContent(lx, ly);
        if (cx >= 0 && Gutter.ContainsX(cx))
        {
            return;
        }
        SelectWordAt(
            PointToCell(lx, ly),
            append: e.Modifiers.HasFlag(KeyModifiers.Control) && e.Modifiers.HasFlag(KeyModifiers.Shift));
        e.StopPropagation();
        e.PreventDefault();
    }

    private void CapturePointer(int pointerId)
    {
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.SetPointerCapture(RootNode, pointerId);
        }
    }

    private void ReleasePointer(int pointerId)
    {
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            arena.ReleasePointerCapture(RootNode, pointerId);
        }
    }

    private void SelectWordAt((int Row, int Col) cell, bool append = false)
    {
        TerminalScreen screen = Emulator.Screen;
        if (cell.Row >= screen.TotalRows)
        {
            return;
        }
        TerminalRow line = screen.ViewLine(cell.Row);
        if (line.Columns <= 0)
        {
            return;
        }
        int col = Math.Clamp(cell.Col, 0, line.Columns - 1);
        if (!IsWordCell(line, col))
        {
            return;
        }

        int startRow = cell.Row;
        int start = col;
        while (start > 0 && IsWordCell(line, start - 1))
        {
            start--;
        }
        while (start == 0
            && startRow > 0
            && screen.ViewLine(startRow - 1) is { Wrapped: true, Columns: > 0 } above
            && IsWordCell(above, above.Columns - 1))
        {
            startRow--;
            start = above.Columns - 1;
            while (start > 0 && IsWordCell(above, start - 1))
            {
                start--;
            }
        }

        int endRow = cell.Row;
        int end = col + 1;
        while (end < line.Columns && IsWordCell(line, end))
        {
            end++;
        }
        while (end == line.Columns
            && line.Wrapped
            && endRow + 1 < screen.TotalRows
            && screen.ViewLine(endRow + 1) is { Columns: > 0 } below
            && IsWordCell(below, 0))
        {
            endRow++;
            line = below;
            end = 1;
            while (end < line.Columns && IsWordCell(line, end))
            {
                end++;
            }
        }

        if (append)
        {
            CommitLiveSelection();
        }
        else
        {
            _extraSelections.Clear();
        }
        _selectionAnchor = (startRow, start);
        _selectionCaret = (endRow, end);
        _selecting = false;
        _blockSelection = false;
        CommitSelectionMatches();
        InvalidateLayers(forceBands: false);
        if (CopyOnSelect)
        {
            _ = CopyAsync();
        }
    }

    private static bool IsWordCell(TerminalRow line, int col)
    {
        TerminalCell cell = line[col];
        if (cell.IsWideTrailing)
        {
            return true;
        }
        if (cell.Rune is 0 or ' ')
        {
            return false;
        }
        return (Rune.TryCreate(cell.Rune, out Rune rune) && Rune.IsLetterOrDigit(rune))
            || cell.Rune is '_' or '-' or '.' or '/' or '~' or '+' or '@' or ':';
    }

    private void OnPointerMove(RoutedEvent e)
    {
        (double lx, double ly) = ToLocal(e);
        _lastPointerPosition = (lx, ly);
        UpdateLinkHover(lx, ly, e.Modifiers.HasFlag(KeyModifiers.Control));

        if (ShowFoldMarker && !_selecting)
        {
            (double gx, double gy) = ToContent(lx, ly);
            int hover = gx >= 0 && Gutter.IsFoldColumnHit(gx)
                ? AbsoluteForScreenRow((int)(Math.Max(0, gy) / CellHeightForTest))
                : -1;
            if (hover != -1 && !IsFoldTargetRow(hover))
            {
                hover = -1;
            }
            if (hover != _foldHoverAbs)
            {
                _foldHoverAbs = hover;
                InvalidateLayers(forceBands: false);
            }
        }

        MouseTracking tracking = Emulator.Modes.Mouse;
        switch (_selecting)
        {
            case false
                when _scrollOffset == 0
                    && tracking is MouseTracking.ButtonEvent or MouseTracking.AnyEvent:
                {
                    bool held = _mouseButtonDown is not null;
                    if (tracking != MouseTracking.AnyEvent && !held)
                    {
                        return;
                    }
                    (int Col, int Row) cell = ScreenCell(lx, ly);
                    if (cell == _lastMouseReportCell)
                    {
                        return;
                    }
                    _lastMouseReportCell = cell;
                    TerminalMouseButton button = _mouseButtonDown ?? TerminalMouseButton.None;
                    SendMouse(TerminalMouseEventType.Move, button, lx, ly, e.Modifiers);
                    return;
                }
            case true:
                (int Row, int Col) nextCaret = PointToCell(lx, ly);
                if (_selectionCaret != nextCaret)
                {
                    _selectionCaret = nextCaret;
                    InvalidateLayers(forceBands: false);
                }
                break;
        }
    }

    // ---- 链接悬停反馈 --------------------------------------------------------

    private string? _hoveredLink;
    private (double X, double Y)? _lastPointerPosition;
    private bool _ctrlHeld;

    private string? LinkAtCell(int row, int col)
    {
        if (row < 0 || row >= Emulator.Screen.TotalRows || col < 0)
        {
            return null;
        }
        TerminalRow line = Emulator.Screen.ViewLine(row);
        if (line.HasLinks && Emulator.Hyperlinks.UriOf(line.LinkAt(col)) is { } explicitUri)
        {
            return explicitUri;
        }
        return SemanticMatcher.UrlAt(line.GetText(), col);
    }

    private void UpdateLinkHover(double lx, double ly, bool ctrl)
    {
        if (_selecting || !ctrl)
        {
            ClearLinkHover();
            return;
        }
        (int row, int col) = PointToCell(lx, ly);
        string? url = LinkAtCell(row, col);
        if (url == _hoveredLink)
        {
            return;
        }
        if (url is null)
        {
            ClearLinkHover();
            return;
        }
        _hoveredLink = url;
        SetCursor(CursorKind.Hand);
        HoveredLinkChanged?.Invoke(url);
    }

    private void ClearLinkHover()
    {
        if (_hoveredLink is null)
        {
            return;
        }
        _hoveredLink = null;
        SetCursor(CursorKind.Default);
        HoveredLinkChanged?.Invoke(null);
    }

    private void SetCursor(CursorKind kind)
    {
        if (CurrentCursor == kind)
        {
            return;
        }
        CurrentCursor = kind;
        if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            SyncRootInlineStyle(arena, RootNode, force: true);
        }
        CursorChanged?.Invoke(kind);
    }

    private void UpdateLinkHoverOnCtrlDown()
    {
        if (_ctrlHeld)
        {
            return;
        }
        _ctrlHeld = true;
        if (_lastPointerPosition is { } pos)
        {
            UpdateLinkHover(pos.X, pos.Y, ctrl: true);
        }
    }

    private void OnPointerLeave(RoutedEvent e)
    {
        _lastPointerPosition = null;
        ClearLinkHover();
        if (_foldHoverAbs != -1)
        {
            _foldHoverAbs = -1;
            InvalidateLayers(forceBands: false);
        }
    }

    private void ResetMouseReport()
    {
        _mouseButtonDown = null;
        _lastMouseReportCell = (-1, -1);
    }

    private void OnPointerUp(RoutedEvent e)
    {
        ReleasePointer(e.PointerId);
        (double lx, double ly) = ToLocal(e);

        if (_mouseButtonDown is { } down)
        {
            ResetMouseReport();
            SendMouse(TerminalMouseEventType.Release, down, lx, ly, e.Modifiers);
            e.StopPropagation();
            e.PreventDefault();
            return;
        }
        if (!_selecting)
        {
            return;
        }
        _selecting = false;
        CommitSelectionMatches();
        InvalidateLayers(forceBands: false);
        if (CopyOnSelect)
        {
            _ = CopyAsync();
        }
    }

    // ---- 字号缩放、无障碍名称与滚轮 ------------------------------------------

    /// <summary>字体大小经临时缩放或重置改变时触发。</summary>
    public event Action<double>? FontSizeChanged;

    /// <summary>备用屏滚轮转方向键总开关。</summary>
    public bool AlternateScrollEnabled { get; set; } = true;

    /// <summary>读屏器读到的控件名称。</summary>
    public string? AccessibleName
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }
            field = value;
            if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
            {
                _automationPeer.SyncTo(arena, RootNode);
            }
        }
    }

    /// <summary>无障碍语义同步器。</summary>
    public TerminalAutomationPeer AutomationPeer => _automationPeer;

    /// <summary>字号可调范围的下限。</summary>
    public const double MinFontSize = 6;

    /// <summary>字号可调范围的上限。</summary>
    public const double MaxFontSize = 40;

    /// <summary>按步长临时调整字号并触发 <see cref="FontSizeChanged" />。</summary>
    public void AdjustFontSize(int delta) => ApplyFontSize(FontSize + delta);

    /// <summary>把字号重置到 <see cref="BaseFontSize" />。</summary>
    public void ResetFontSize() => ApplyFontSize(BaseFontSize);

    /// <summary>把字号重置到给定值。</summary>
    public void ResetFontSize(double size) => ApplyFontSize(size);

    private void ApplyFontSize(double size)
    {
        double next = Math.Clamp(size, MinFontSize, MaxFontSize);
        if (Math.Abs(next - FontSize) <= 0.01)
        {
            return;
        }
        FontSize = next;
        FontSizeChanged?.Invoke(next);
    }

    private void OnScroll(RoutedEvent e)
    {
        // WowUI EventKind.Scroll 遵循 W3C / WowUIDesktopInputRouter 约定：
        // DeltaY < 0 表示向上滚（朝历史顶部），DeltaY > 0 表示向下滚（朝实时底部），
        // 单格滚轮幅度为 PixelsPerWheelNotch (64px)。
        if (e.DeltaY == 0f)
        {
            return;
        }
        double wheelUpNotches = -e.DeltaY / PixelsPerWheelNotch;

        if (e.Modifiers.HasFlag(KeyModifiers.Control))
        {
            AdjustFontSize(wheelUpNotches > 0 ? 1 : -1);
            e.StopPropagation();
            e.PreventDefault();
            return;
        }

        (double lx, double ly) = ToLocal(e);

        if (Emulator.Modes.Mouse != MouseTracking.None && _scrollOffset == 0)
        {
            TerminalMouseButton button =
                wheelUpNotches > 0 ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown;
            if (SendMouse(TerminalMouseEventType.Press, button, lx, ly, e.Modifiers))
            {
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
        }

        if (AlternateScrollEnabled
            && Emulator.Modes.AlternateScroll
            && Emulator.IsAlternateScreen
            && Emulator.Modes.Mouse == MouseTracking.None)
        {
            int lines = Math.Max(1, (int)Math.Round(Math.Abs(wheelUpNotches) * WheelScrollLines));
            byte[]? one = InputEncoder.Encode(
                wheelUpNotches > 0 ? TerminalKey.Up : TerminalKey.Down,
                KeyModifiers.None,
                Emulator.Modes,
                Emulator.Type);
            if (one is { Length: > 0 })
            {
                byte[] payload = new byte[one.Length * lines];
                for (int i = 0; i < lines; i++)
                {
                    one.CopyTo(payload, i * one.Length);
                }
                SendTypedInput(payload);
                e.StopPropagation();
                e.PreventDefault();
                return;
            }
        }

        int multiplier = e.Modifiers.HasFlag(KeyModifiers.Alt) ? FastWheelScrollMultiplier : 1;
        int delta = (int)Math.Round(wheelUpNotches * WheelScrollLines * multiplier);
        if (delta == 0)
        {
            delta = wheelUpNotches > 0 ? 1 : -1;
        }
        int maxOffset = Emulator.Screen.ScrollbackCount;
        int nextOffset = Math.Clamp(_scrollOffset + delta, 0, maxOffset);
        if (nextOffset == _scrollOffset)
        {
            e.StopPropagation();
            e.PreventDefault();
            return;
        }
        _scrollOffset = nextOffset;
        _selectionMatchesDirty = true;
        InvalidateLayers(forceBands: false);
        ScrollChanged?.Invoke();
        e.StopPropagation();
        e.PreventDefault();
    }

    private (int Col, int Row) ScreenCell(double lx, double ly)
    {
        (double cx, double cy) = ToContent(lx, ly);
        int col = Math.Clamp(
            (int)((cx - GutterWidth()) / CellWidthForTest),
            0,
            Math.Max(0, Emulator.Columns - 1));
        int row = Math.Clamp((int)(cy / CellHeightForTest), 0, Math.Max(0, Emulator.Rows - 1));
        return (col, row);
    }

    private bool SendMouse(
        TerminalMouseEventType type,
        TerminalMouseButton button,
        double lx,
        double ly,
        KeyModifiers mods)
    {
        (int col, int row) = ScreenCell(lx, ly);
        byte[]? bytes = MouseEncoder.Encode(
            type,
            button,
            col,
            row,
            mods.HasFlag(KeyModifiers.Shift),
            mods.HasFlag(KeyModifiers.Alt),
            mods.HasFlag(KeyModifiers.Control),
            Emulator.Modes);
        if (bytes is null || bytes.Length == 0)
        {
            return false;
        }
        SendTypedInput(bytes);
        return true;
    }

    private void ClearSelection()
    {
        ClearSelectionMatches();
        _extraSelections.Clear();
        _selectionAnchor = null;
        _selectionCaret = null;
        _blockSelection = false;
    }

    private void OpenLink(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                return;
            }
            if (LinkLauncher is { } launcher)
            {
                launcher(uri);
                return;
            }
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "打开链接失败 {Url}", url);
        }
    }

    /// <summary>Ctrl+C 的复制分支。</summary>
    public bool TryCopyOnCtrlC()
    {
        if (!CtrlCCopiesWhenSelected || !HasSelectionAnchor)
        {
            return false;
        }
        _ = CopyAsync();
        ClearSelection();
        InvalidateLayers(forceBands: false);
        return true;
    }

    /// <summary>将当前选区复制到剪贴板（为空时无操作）。</summary>
    public async Task CopyAsync()
    {
        string text = GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        if (_clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    /// <summary>将剪贴板文本粘贴进终端，遵循括号粘贴与多行确认。</summary>
    public async Task PasteAsync()
    {
        if (_clipboard is not { } clipboard)
        {
            return;
        }
        string? text = await clipboard.GetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (ConfirmMultilinePaste
            && MultilinePasteConfirmation is { } confirm
            && text.IndexOfAny(['\r', '\n']) >= 0
            && text.TrimEnd('\r', '\n').IndexOfAny(['\r', '\n']) >= 0)
        {
            bool approved = await confirm(text);
            PostToUi(() => Focus());
            if (!approved)
            {
                return;
            }
        }
        WritePasteInput(text);
    }

    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll", EntryPoint = "MessageBeep")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool MessageBeep(uint type);
    }
}
