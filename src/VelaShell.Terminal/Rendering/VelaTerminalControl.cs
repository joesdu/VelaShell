using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.OutputRules;
using VelaShell.Core.Ssh;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Input;
using VelaShell.Terminal.Semantics;

// ReSharper disable AsyncVoidMethod
// ReSharper disable AsyncVoidEventHandlerMethod
// ReSharper disable UnusedMember.Global

namespace VelaShell.Terminal.Rendering;

/// <summary>
/// 完全自绘的终端控件。它持有一个 <see cref="TerminalEmulator" />,用缓存的字形运行
/// 渲染屏幕缓冲,并把键盘 / 鼠标 / 剪贴板输入翻译成主机字节。实现 <see cref="ITerminalEmulator" />,
/// 因此能直接嵌入现有的 <c>SshTerminalBridge</c> 与各个视图,无需改动任何接线。
/// </summary>
public sealed partial class VelaTerminalControl : Control, ITerminalEmulator
{
    private static readonly ILogger Log = AppLog.For("VelaTerminalControl");

    private const int WheelScrollLines = 3;
    private const int FastWheelScrollMultiplier = 5;

    private static readonly ImmutableSolidColorBrush BellFlashBrush = new(
        Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)
    );

    // 搜索命中项的底色见 TerminalPalette.SearchMatchBackground / SearchCurrentBackground
    // (spec §5.3):它们是界面交互色,跟主题走,不再是这里的两个固定常量。

    private readonly Dictionary<uint, ImmutableSolidColorBrush> _brushCache = [];
    private readonly Dictionary<uint, ImmutablePen> _penCache = [];

    // 已塑形、着色的字形缓存,键为 (rune, combining, foreground, style)。终端
    // 输出只从很小的字符集绘制,因此命中率约 100%,每帧文本塑形 ——
    // 这一主要渲染开销 —— 实际上消失了。字体/字号变化时清空。
    private readonly Dictionary<GlyphKey, FormattedText> _glyphCache = [];
    // 待发出的 GlyphRun 内容。两者都跨 run、跨帧复用(见 FlushGlyphRun 对所有权的说明):
    // 字符缓冲手工扩容以便按精确长度切 ReadOnlyMemory;字形表直接以 List 交出去 ——
    // List<T> 本身就是长度精确的 IReadOnlyList<T>,不必再 ToArray 一份。
    private char[] _runChars = new char[256];
    private int _runCharCount;
    private readonly List<GlyphInfo> _runGlyphs = [];

    // 客户端语义着色(URL、IP、错误/警告/成功词、选项标志、数字),针对
    // 远端程序留在默认颜色下的文本,使普通日志/MOTD 也能被高亮,
    // 且绝不破坏显式 SGR 颜色(ls --color、git 等)。正则结果按行文本缓存,
    // 因为可见行每一帧都会被重新扫描(光标闪烁、输出)。
    // 用 StringComparer.Ordinal 建表是为了能取到 span 备用查找(GetAlternateLookup):
    // 缓存命中路径因此不必先把行文本物化成 string 才查得了表 —— 只有 miss 时才建键。
    // 用户的输出规则(设置 → 输出规则)与内置语义高亮共用这张缓存:一次查表拿到两样,
    // 规则只在新到 / 变了的行上跑一遍(miss),帧间不变的行一个正则都不跑。换规则集时整表清掉。
    private readonly Dictionary<string, LineHighlights> _semanticSpanCache = [with(StringComparer.Ordinal)];

    private readonly Dictionary<string, LineHighlights>.AlternateLookup<ReadOnlySpan<char>> _semanticSpanCacheBySpan;

    /// <summary>一行文本的高亮命中:内置语义(互不重叠)与用户规则(未去重叠,逐列先到先得)。</summary>
    private sealed record LineHighlights(IReadOnlyList<SemanticSpan> Semantic, OutputHighlightSpan[] User)
    {
        public static LineHighlights None { get; } = new([], []);
    }

    // 侧栏文本(时间戳/行号/折叠标记)的 FormattedText 缓存:这些文本帧间高度重复
    // (行号在滚动稳定时完全不变),不缓存则每行每帧做一次文本塑形。
    // 键为文本本身;暗色画刷随主题变化时整体失效(见 GutterText)。
    private readonly Dictionary<string, FormattedText> _gutterTextCache = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, FormattedText>.AlternateLookup<ReadOnlySpan<char>> _gutterTextCacheBySpan;
    private ImmutableSolidColorBrush? _gutterTextCacheBrush;

    // ComputeSemanticColumns 的复用缓冲:该方法对每个可见行、每一帧都会执行,
    // 若每次都 new StringBuilder/List/数组,全屏 TUI 下就是每帧几百次堆分配直喂 GC。
    // 三者都只在 UI 线程的渲染路径内短暂使用,跨行复用安全。
    // 行文本用裸 char[] 而非 StringBuilder:语义匹配与缓存查表全程走 span,
    // 命中路径因此一个字符串都不产生(见 SemanticSpansFor)。
    private char[] _semanticLineChars = new char[256];
    private readonly List<int> _semanticColByChar = [];
    private SemanticKind?[] _semanticByColumn = [];

    // 用户高亮的逐列映射:0 = 没有,否则是 OutputRules.Highlights 的下标 + 1。与 _semanticByColumn 同一套复用规矩。
    private short[] _userRuleByColumn = [];
    private readonly List<OutputHighlightSpan> _userSpanScratch = [];

    // ---- Glyph-run batching -------------------------------------------------
    // 每个可见行被绘制为少数几个 GlyphRun —— 每个连续且共享同一字体风格与前景色的
    // 单元格运行对应一个 —— 而不是每格一次 DrawText。全屏 TUI(htop/vim/nano)有成千上万个
    // 单元格;每一格一次绘制操作,正是过去光标卡顿的元凶,因为每帧会在 UI 线程
    // 记录成千上万次绘制操作。步进被钉在单元格宽度上,因此等宽对齐精确,空格被
    // 并入步进(从不绘制),而主字体缺失的任何字形(CJK、符号)或任何
    // 组合序列,会回退到逐单元 FormattedText 路径,从而保证回退依旧可用。
    private readonly GlyphTypeface?[] _styleTypefaces = new GlyphTypeface?[4];
    private double _baselineOffset;

    private DateTime _bellFlashUntil = DateTime.MinValue;
    private DispatcherTimer? _cursorBlinkTimer;
    private bool _cursorBlinkVisible = true;

    // 一旦批量化 GlyphRun 路径在运行时首次抛异常(意外的平台行为),
    // 就永久回退到久经考验的逐单元 FormattedText 路径,使渲染 API 的意外
    // 绝不会让文本缺失 —— 只是放弃了批处理带来的加速。
    private bool _glyphRunUnsupported;
    private double _glyphYOffset;
    private bool _hasFocus;

    // ---- IME ------------------------------------------------------------------

    private TerminalImeClient? _imeClient;
    private (int Col, int Row) _lastMouseReportCell = (-1, -1);
    private int _lastScrollbackCount; // 上一次输出更新时的回滚大小

    // 宿主认定的当前网格尺寸:布局下发、公开 Resize、或宿主主动接纳的主机端几何改动都会更新它。
    // 0 = 尚未下发过任何网格(控件还没拿到真实布局)。模拟器几何一旦与它对不上,就说明有人
    // 绕过宿主改了网格,ApplyOutputUpdate 的自愈闸会把网格拉回当前布局(见 issue #253)。
    private int _appliedColumns;
    private int _appliedRows;

    // 向应用上报鼠标(htop/btop/vim/tmux):记录上报按下后保持的按钮,以及
    // 最近上报的单元格,使得拖拽/移动仅在单元格真正变化时才发送。
    private TerminalMouseButton? _mouseButtonDown;
    private ImmutableSolidColorBrush? _runBrush;
    private uint _runFg;
    private int _runPrevCol;
    private int _runPrevWidth;
    private int _runStartCol;
    private int _runStyle = -1; // -1 = 无活动运行;否则 (bold?1) | (italic?2)

    private int _scrollOffset; // 从底部向上滚动的行数(0 = 实时)

    /// <summary>每个绝对缓冲行的搜索区间;当前命中项以不同色调着色。</summary>
    private Dictionary<int, List<(int Start, int End, bool Current)>>? _searchHighlights;

    // 选区匹配只是一层视觉标记,不能变成真实多选区或覆盖 Ctrl+F 的命中状态。
    private string? _selectionMatchQuery;
    private Dictionary<int, List<BufferSearchHit>>? _selectionMatchRows;
    private bool _selectionMatchesDirty;
    private int _selectionMatchScreenGeneration;

    internal IReadOnlyList<BufferSearchHit> SelectionMatchesForTest { get; private set; } = [];
    internal int SelectionMatchRefreshCountForTest { get; private set; }

    // 查询只有一个字(双击选中的变量 i 一类整词):命中也只认整词,否则屏上每个词里的 i 都会亮。
    private bool _selectionMatchWholeWord;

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
            // 跨行只认自动换行折开的同一逻辑行(双击折行的长 URL,#517);跨了硬换行就是多行选区,不做匹配。
            if (row < span.End.Row && !line.Wrapped)
            {
                return;
            }
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), false, row, line.Columns);
            // 拖过行尾时选区会盖住从没写过的格(PointToCell 允许列一直到 Columns),拼出来是一串尾随空格;
            // 而 BufferSearch 走 CopyTextTo,行文本恰恰裁掉了这些格 —— 查询对不上,连选中的这一行自己都不亮。
            // 照 CopyTextTo 的口径收到最后一个写过的格;程序真打印出来的空格(Rune 0x20)不受影响。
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
        // 误拖一格就把满屏同一个字母点亮是噪音:至少两个字(按字素算,e + 组合音标算一个);
        // 单个字只在它自己就是一个整词时才算(左右都不是词字符)。
        if (new StringInfo(query).LengthInTextElements < 2)
        {
            TerminalRow line = screen.ViewLine(span.Start.Row);
            (int from, int to) = TerminalSelectionMath.RowSpan((span.Start, span.End), false, span.Start.Row, line.Columns);
            to = Math.Min(to, line.LastNonBlank() + 1);
            while (line[to].IsWideTrailing)
            {
                to++; // 只拖到宽字符前半格时,右邻是它自己的尾格,不是下一个字。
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

    private bool _selecting;

    // 本次选区是否为 Alt+拖拽的矩形块选(#128)。与 Windows Terminal 一致:按下鼠标那一刻由 Alt
    // 决定,拖拽途中改变 Alt 不切换模式。
    private bool _blockSelection;

    // 选区(线性或矩形块选),位于绝对行空间。
    private (int Row, int Col)? _selectionAnchor;
    private (int Row, int Col)? _selectionCaret;

    // 已定稿的附加选区段:Ctrl+Shift+拖拽会把进行中那段定稿到这里,再另起一段,
    // 于是"第 1 行 + 第 3 行"这种不连续选区可以一次复制。进行中那段始终在
    // _selectionAnchor/_selectionCaret 里,只在渲染与复制时才与这些段合到一起。
    private readonly List<SelectionSpan> _extraSelections = [];

    // 渲染/复制时重建的合并段列表,以及逐行列区间缓冲 —— 两者都是复用的,热路径上不分配。
    private readonly List<SelectionSpan> _spanBuffer = [];
    private (int From, int To)[] _rowSpanBuffer = new (int From, int To)[4];
    private bool _styleTypefacesReady;

    /// <summary>创建一个使用默认 120×32 网格的终端控件。</summary>
    public VelaTerminalControl()
        : this(new(120, 32)) { }

    /// <summary>
    /// 光标/幽灵叠加层。挂在 <c>VisualChildren</c> 上(而非仅 LogicalChildren):只有可视子元素
    /// 才会被渲染器访问并拿到自己的绘制记录 —— 这正是它能独立于正文失效的前提。
    /// 排在正文之后加入,因此恒画在正文之上。
    /// </summary>
    private readonly CursorOverlay _overlay;

    /// <summary>
    /// 失效整个终端(正文 + 光标/幽灵/组字叠加层)。
    /// </summary>
    /// <remarks>
    /// <b>本类内部一律用它,不要直接写 <c>InvalidateVisual()</c></b>:光标与幽灵住在独立的
    /// <see cref="CursorOverlay" /> 里,只失效正文会让光标停在旧位置(输入时光标不跟手)。
    /// 例外只有两处 —— 光标闪烁计时器与 IME 组字串更新(<see cref="SetPreedit" />):
    /// 两者都不改变正文一个像素,只失效叠加层,这正是拆层的意义。
    /// 外部宿主强制重绘时同样应当调本方法(见 <c>TerminalTabView.ForceFullRepaint</c>)。
    /// </remarks>
    public void InvalidateTerminal() => InvalidateLayers(forceBands: true);

    private void InvalidateLayers(bool forceBands)
    {
        UpdateAlternateBands(Bounds.Size, forceBands);
        InvalidateVisual();
        _overlay.InvalidateVisual();
        RaiseSelectionChangedIfNeeded();
    }

    /// <summary>选区发生变化时触发,携带选中的字符数(0 = 没有选区)。</summary>
    /// <remarks>状态栏据此显示"已选 N 字符"。</remarks>
    public event Action<int>? SelectionChanged;

    // 上一次上报过的选区指纹与字符数。指纹是三个廉价字段的组合;只有它变了才去
    // 真的把选中文本materialise 一遍 —— 否则输出洪流下每帧算一次选区文本会很贵。
    private (int Extra, (int, int)? Anchor, (int, int)? Caret, bool Block) _selectionFingerprint = (-1, null, null, false);
    private int _reportedSelectionLength = -1;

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

    private VelaTerminalControl(TerminalEmulator emulator)
    {
        // span 备用查找必须在字典建好之后取一次并留住:它是个包住底层桶的结构体视图,
        // 每次现取虽然也对,但在每行每帧的热路径上白白多做一次比较器类型检查。
        _semanticSpanCacheBySpan = _semanticSpanCache.GetAlternateLookup<ReadOnlySpan<char>>();
        _gutterTextCacheBySpan = _gutterTextCache.GetAlternateLookup<ReadOnlySpan<char>>();
        _overlay = new(this);
        VisualChildren.Add(_overlay);
        Emulator = emulator;
        Focusable = true;
        ClipToBounds = true;
        ApplyDesignPalette(Emulator.Palette);
        NormalizeSelectionColors();
        RecomputeMetrics();
        Emulator.Updated += OnEmulatorUpdated;
        Emulator.Response += bytes => UserInput?.Invoke(bytes); // 协议自动应答:发往 PTY 但不算用户键入(不进 TypedInput)。
        Emulator.Bell += OnBell;
        Emulator.ClipboardWriteRequested += OnRemoteClipboardWrite;
        Emulator.HostGeometryChanged += OnHostGeometryChanged;

        // 终端配色跟随应用主题(暗=Dracula,亮=Solarized Light);切换主题时重灌调色板并重绘。
        ActualThemeVariantChanged += (_, _) => ApplyThemePalette();
        AddHandler(TextInputMethodClientRequestedEvent, OnTextInputMethodClientRequested);
    }

    /// <summary>切换对默认颜色输出的客户端语义高亮。</summary>
    private bool SemanticHighlightingEnabled { get; } = true;

    // ---- 用户输出规则:高亮 + 触发器(设置 → 输出规则) ----------------------

    private readonly OutputTriggerScanner _triggerScanner = new();
    private DispatcherTimer? _triggerTimer;

    /// <summary>
    /// 这个终端生效的用户输出规则(由宿主按全局 + 连接 / 分组挑好、编译好再下发)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 内容没变(指纹相同)时什么都不做:每次保存设置、每次换主题宿主都会对每个标签重设一遍,
    /// 每次都清高亮缓存就等于每次都让全屏的行重跑一遍全部正则。
    /// </para>
    /// <para>
    /// <b>与内置语义高亮的合成</b>:用户规则固定压在内置之上,逐项合成 —— 用户规则设了前景就用它的前景
    /// (连程序显式设的 SGR 颜色一起盖掉:那是用户点名要标出来的字),没设前景时内置的语义着色照旧;
    /// 背景、粗体同理只改规则设了的那几项。选区、搜索命中的底色仍压在最上面,否则选中之后看不出选了什么。
    /// 用户规则之间按表里的顺序,排前面的赢。与内置一样只在主屏生效(全屏程序自带配色)。
    /// </para>
    /// </remarks>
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
                _triggerTimer?.Stop();
            }
            if (highlightsChanged)
            {
                _semanticSpanCache.Clear();
                InvalidateTerminal();
            }
        }
    } = OutputRuleSet.Empty;

    /// <summary>
    /// 一条自动应答规则命中了一条等着输入的提示(UI 线程)。宿主照它发送应答并在终端上方提示;
    /// <see cref="OutputTriggerHit.RateLimited" /> 为 true 时只提示、不发送。
    /// </summary>
    public event Action<OutputTriggerHit>? OutputTriggerFired;

    /// <summary>触发器判定用的时钟(冷却、每分钟上限);测试换成可拨的。</summary>
    internal TimeProvider TriggerClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// 命中之后等对端安静多久再应答。一批输出恰好断在一行中间时,光标会短暂停在一行「像提示」的字上 ——
    /// 等一小会儿,后面的字(多半是换行)到了,光标就离开了这一行,不会误答。测试置零。
    /// </summary>
    internal TimeSpan TriggerQuietDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// 喂入<b>远端</b>输出(SSH / 本地 shell / 插件协议的对端)。与 <see cref="Feed(ReadOnlySpan{byte})" /> 的区别只有一处:
    /// 喂完之后判一次输出触发器。宿主自己写进终端的提示语、本地回显、录制回放走 <see cref="Feed(byte[])" />,
    /// 不会让触发器应答。
    /// </summary>
    /// <param name="data">远端发来的字节。</param>
    public void FeedRemote(ReadOnlySpan<byte> data)
    {
        Emulator.Feed(data);
        if (OutputRules.HasTriggers)
        {
            EvaluateTriggers();
        }
    }

    /// <summary>
    /// 判一次触发器:光标行上有命中就等对端安静(与冷却)之后再应答;新的输出一到,计时重来。
    /// </summary>
    private void EvaluateTriggers()
    {
        _triggerTimer?.Stop();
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
        if (_triggerTimer is null)
        {
            _triggerTimer = new();
            _triggerTimer.Tick += (_, _) =>
            {
                _triggerTimer.Stop();
                FirePendingTrigger();
            };
        }
        _triggerTimer.Interval = wait;
        _triggerTimer.Start();
    }

    /// <summary>
    /// 到点了:重新判一遍(这期间用户可能开始敲字、提示可能被擦掉),还命中就应答;冷却还没过就再约一次。
    /// </summary>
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

    /// <summary>
    /// 记一笔<b>不经本控件键入</b>、但同样是本地发出去的输入(同步输入频道里别的标签转来的)。
    /// </summary>
    /// <remarks>
    /// 它直写 PTY,不走 <see cref="TypedInput" />,触发器本来看不见 —— 而对端会把这些字回显到光标行上:
    /// 在频道里敲一句 <c>echo "(yes/no)"</c>,别的标签的触发器就会把自己的回显当成一次提问来答。
    /// </remarks>
    /// <param name="data">转来的字节。</param>
    public void NoteForwardedInput(ReadOnlySpan<byte> data) => _triggerScanner.NoteTypedInput(data);

    /// <summary>测试用:立刻判一次到点的触发器(不等计时器)。</summary>
    internal void FirePendingTriggerForTest()
    {
        _triggerTimer?.Stop();
        FirePendingTrigger();
    }

    /// <summary>测试用:是否有一次应答正在等对端安静 / 冷却。</summary>
    internal bool HasPendingTriggerForTest => _triggerTimer?.IsEnabled == true;

    /// <summary>为 true 时,松开选区会自动将其复制到剪贴板。</summary>
    public bool CopyOnSelect { get; set; } = true;

    // ---- 设置 → 终端(行为选项,由 ApplyLiveTerminalSettings 下发) ----------

    /// <summary>光标形状:"bar"(竖线)、"block"(实心单元)或 "underline"(下划线)。</summary>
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
        // 默认值与设置模型(TerminalBehaviorOptions.CursorStyle)一致;运行时由
        // ApplyLiveTerminalSettings 下发,这里不声明独立的业务默认值(设置审计 C-07)。
    } = "bar";

    /// <summary>聚焦光标是否闪烁(设置 → 终端 → 光标闪烁)。</summary>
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

    /// <summary>
    /// 行高倍数(1.0 = 字体自然高度)。多余空间在字形上下均匀分配。
    /// </summary>
    public double LineHeight
    {
        get;
        set
        {
            double clamped = Math.Clamp(
                double.IsFinite(value) && value > 0 ? value : 1.0,
                0.8,
                2.0
            );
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

    /// <summary>右键粘贴剪贴板(关闭 = 右键无动作)。</summary>
    public bool RightClickPaste { get; set; } = true;

    /// <summary>复制每行时去除行尾空白。</summary>
    public bool TrimTrailingWhitespaceOnCopy { get; set; } = true;

    /// <summary>双击选中指针下的单词。</summary>
    public bool DoubleClickSelectsWord { get; set; } = true;

    /// <summary>粘贴含换行符的文本前先询问(避免误执行多行内容)。</summary>
    public bool ConfirmMultilinePaste { get; set; } = true;

    /// <summary>
    /// 由宿主提供的多行粘贴确认(返回 false 则中止)。
    /// null = 从不询问,控件本身无法弹出对话框。
    /// </summary>
    public Func<string, Task<bool>>? MultilinePasteConfirmation { get; set; }

    /// <summary>
    /// 由宿主提供的「重跑多行命令」确认(返回 false 则中止);只在对端没开括号粘贴、
    /// 且 <see cref="ConfirmMultilinePaste" /> 开着时才问。null = 从不询问。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="MultilinePasteConfirmation" /> 分开:那边的文案说的是「剪贴板里有几行」,
    /// 这里要说的是「这条命令有几行、对端会逐行执行」—— 同一个框套两种事,用户读不懂为什么弹。
    /// </remarks>
    public Func<string, Task<bool>>? CommandRerunConfirmation { get; set; }

    /// <summary>
    /// 侧栏菜单的「重跑」通过了全部检查,请宿主把这条命令(不含回车)发进本终端并按一次回车。
    /// </summary>
    /// <remarks>
    /// 交给宿主发而不是控件自己发:宿主要在发的那一刻关掉同步输入的转发(重跑只发给这一个终端)、
    /// 并把它标成程序注入(命令补全不该把它当用户键入弹出来)—— 那两个开关都在标签的视图模型上。
    /// 没人订阅时(独立使用控件、测试)控件按键入自己发。
    /// </remarks>
    public event Action<string>? CommandRerunRequested;

    /// <summary>
    /// 侧栏菜单里排在「复制」「重跑」之后的命令块动作(插件经 SDK 登记的,比如 AI 助手的「交给 AI 分析」)。
    /// 每次弹菜单时问一次;null 或空表时菜单与原来一样。
    /// </summary>
    /// <remarks>
    /// 控件不认识插件,也不该认识:谁登记了什么、交给谁,都是宿主的事。控件只管灰不灰、快照怎么切。
    /// </remarks>
    public Func<IReadOnlyList<CommandBlockMenuAction>>? CommandBlockActions { get; set; }

    /// <summary>
    /// 用户点了 <see cref="CommandBlockActions" /> 里的某一项:动作 id 与那一块的快照(命令、输出、退出码)。
    /// </summary>
    /// <remarks>
    /// 输出只取块尾的 <see cref="CommandBlockActionOutputMaxLines" /> 行 / <see cref="CommandBlockActionOutputMaxChars" /> 字
    /// (<see cref="CommandBlocks.OutputOf" />),看不见的字已剔掉。
    /// </remarks>
    public event Action<string, CommandBlockSnapshot>? CommandBlockActionInvoked;

    /// <summary>交给命令块动作的输出最多保留的逻辑行数(从块尾往前数)。</summary>
    internal const int CommandBlockActionOutputMaxLines = 200;

    /// <summary>交给命令块动作的输出最多保留的字符数。</summary>
    internal const int CommandBlockActionOutputMaxChars = 16_000;

    /// <summary>
    /// 选中时 Ctrl+C 复制:开 = 有选区时 Ctrl+C 复制选中内容而不发送中断(无选区
    /// 仍发送中断);关 = Ctrl+C 始终作为中断信号 ^C 发往 PTY。
    /// </summary>
    public bool CtrlCCopiesWhenSelected { get; set; }

    /// <summary>
    /// macOS 上哪只 Option 键作 Meta 键(设置 → 终端 → 输入)。Windows / Linux 上 Alt 一律作 Meta,本项不起作用。
    /// </summary>
    public MacOptionKeyMode MacOptionKeyMode { get; set; } = MacOptionKey.Default;

    /// <summary>打字时把视图拉回实时底部。</summary>
    public bool ScrollOnKeystroke { get; set; } = true;

    /// <summary>
    /// 本地回显(设置 → 终端):对端不回显的链路(Telnet 半双工、串口设备)需要开启,
    /// 否则打字看不见。默认关 —— SSH 下远端 shell 自己回显,再本地回显会出现双字符。
    /// 主机以 <c>CSI 12 l</c> 复位 SRM 时即便本项为关也会生效(见 <see cref="LocalEcho.IsEnabled" />)。
    /// </summary>
    public bool LocalEchoEnabled { get; set; }

    /// <summary>
    /// 对端是否自己回显键入。SSH(远端 PTY)与本地终端(ConPTY 里的 shell)都会,故均置 true——
    /// 此时 <see cref="LocalEchoEnabled" /> 被忽略,避免用户为串口开了开关后 SSH/本地标签全部双字符。
    /// 将来的 Telnet 半双工 / 串口置 false,走正常逻辑。
    /// 默认 true:新传输接入时若忘了设,宁可不回显(看得见但要按两下),也好过满屏重影。
    /// </summary>
    public bool PeerEchoesInput { get; set; } = true;

    /// <summary>
    /// 新输出会把历史滚动视图拉回底部;关闭则保持
    /// 用户的历史视图固定不动(#15 行为)。
    /// </summary>
    public bool ScrollOnOutput { get; set; }

    /// <summary>BEL 处理:"system"(蜂鸣)、"none"(静默)或 "visual"(屏幕闪烁)。</summary>
    public string BellMode { get; set; } = "system";

    /// <summary>允许远端通过 OSC 52 写入本机剪贴板;默认关闭。</summary>
    public bool AllowRemoteClipboardWrite
    {
        get => Emulator.AllowOsc52ClipboardWrite;
        set => Emulator.AllowOsc52ClipboardWrite = value;
    }

    /// <summary>
    /// 左侧栏显示每行的收行时间 <c>[HH:mm:ss.fff]</c>(设置 → 终端 / 侧栏右键)。与 <see cref="ShowLineNumber" />
    /// 等相互独立。任一侧栏部件开启都会占用左侧宽度(减少可用列数,PTY 随之改列宽)。
    /// </summary>
    public bool ShowLineTimestamp
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>行时间戳是否显示毫秒(设置 → 终端,默认开)。关 = 秒级 <c>[HH:mm:ss]</c>,侧栏窄 4 列。</summary>
    public bool ShowLineTimestampMillis
    {
        get;
        set => SetGutterOption(ref field, value);
    } = true;

    /// <summary>左侧栏显示每行的缓冲区行号。与其他侧栏部件相互独立。</summary>
    public bool ShowLineNumber
    {
        get;
        set => SetGutterOption(ref field, value);
    }

    /// <summary>左侧栏显示折叠标记列:可折叠标记之前的历史内容(WindTerm 式)。与 <see cref="ShowFoldGuideLine" /> 相互独立。</summary>
    /// <remarks>
    /// 关掉时顺手展开已有的折叠:关了以后折叠头不再画、也点不动,留着的话那段输出就再也展不开了。
    /// </remarks>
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

    /// <summary>
    /// 折叠列里显示竖直分隔线(#586 从折叠里拆出来)。只开它不开 <see cref="ShowFoldMarker" /> 时,
    /// 侧栏与正文之间只有这条线,点上去什么都不会发生。
    /// </summary>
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

    /// <summary>
    /// 正文右侧默认留白(px)。取值同时满足两件事(参照 Windows Terminal):
    /// 容得下覆盖式滚动条,且让最右一列离开窗口边缘 5px 的缩放抓取区。
    /// </summary>
    public const double DefaultRightPadding = 12;

    /// <summary>
    /// 正文右侧保留的空白带宽度(px)。这条带子不参与列数计算,于是:覆盖式滚动条落在带内
    /// 而不再盖住文字,最右一列也不再压在窗口边缘的缩放抓取区下(那会让末列字符选不中、
    /// 指针变成缩放光标)。写入即重排网格(可用列数 → PTY)。
    /// </summary>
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

    /// <summary>内边距上限(px);再大就只剩不了几列,且滚动条留白带会被挤没。</summary>
    public const double MaxContentPadding = 40;

    /// <summary>
    /// 用户可调的正文四周内边距(px,设置 → 终端 → 内边距;0 = 历史行为)。
    /// <para>
    /// 语义与 <see cref="RightPadding" /> 一致 —— 留白先从可用宽高里扣掉,再算列/行数,
    /// 因此加大内边距只会减少格子数,绝不会让文字被裁掉。右侧是两段叠加:
    /// 用户内边距 + 滚动条留白带。
    /// </para>
    /// <para>
    /// 取整数像素:侧栏的 1px 导引线/折叠方框按 <c>floor(x)+0.5</c> 做像素对齐,
    /// 平移量若带小数会把这些笔画糊成 2px 灰线。
    /// </para>
    /// </summary>
    public double ContentPadding
    {
        get;
        set
        {
            double sanitized = Math.Round(
                Math.Clamp(double.IsFinite(value) ? value : 0, 0, MaxContentPadding)
            );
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

    /// <summary>
    /// 内边距(<see cref="ContentPadding" /> / <see cref="RightPadding" />)变化后触发,
    /// 供宿主重新摆放覆盖在控件上的部件(当前是回滚滚动条,它必须落在右侧留白带内)。
    /// </summary>
    public event Action? LayoutPaddingChanged;

    /// <summary>把控件坐标换算到正文坐标系(扣掉左/上内边距),供指针命中测试使用。</summary>
    private Point ToContent(Point p) => new(p.X - ContentPadding, p.Y - ContentPadding);

    /// <summary>
    /// 侧栏部件开关的公共写入:变化时重排布局(侧栏宽度→可用列数→PTY)并重绘。
    /// 不在此上报持久化——由设置应用与右键菜单区分来源,菜单侧显式触发,避免「应用设置→上报→再存」死循环。
    /// </summary>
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

    /// <summary>侧栏右键菜单改动部件开关后上报(时间戳, 行号, 折叠标记, 空白, 分隔线),供上层持久化。</summary>
    public event Action<bool, bool, bool, bool, bool>? GutterOptionsChanged;

    /// <summary>侧栏右键菜单的本地化标签(行号 / 时间戳 / 折叠标记 / 空白 / 分隔线 / 复制这条命令 / 重跑),由上层按当前语言注入。</summary>
    public GutterMenuLabels GutterMenu { get; set; } =
        new("行号", "时间戳", "折叠标记", "空白", "分隔线", "复制这条命令", "重跑这条命令");

    /// <summary>
    /// 启用操作系统输入法(中文/日文/韩文组字)。关闭 = 终端从不提供 IME 客户端。
    /// </summary>
    public bool ImeEnabled
    {
        get;
        set
        {
            field = value;
            // 关掉输入法时若正卡在组字中,平台不会再回调 SetPreeditText 来收尾 ——
            // 不在这里清,那段拼音就永远停在光标上。
            if (!value)
            {
                SetPreedit(null, null);
            }
        }
    } = true;

    /// <summary>可向上滚动的最大行数(回滚历史的大小)。</summary>
    public int MaxScrollOffset => Emulator.Screen.ScrollbackCount;

    /// <summary>当前从实时底部向上滚动的行数(0 = 跟随输出)。</summary>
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

    /// <summary>
    /// 当前界面主题配套的**整套**终端配色(前景/背景/光标/选区 + ANSI 16 色),由宿主随
    /// 主题切换下发。null = 用控件自带的明暗缺省。
    /// <para>
    /// 为什么不能只看 <see cref="ThemeVariant" />:具名主题里有五套暗色、
    /// 四套亮色,VelaDark 换到 Tokyo Night 时变体根本没变,控件无从得知该换配色。
    /// </para>
    /// </summary>
    public TerminalPaletteOverrides? ThemePalette
    {
        get;
        set
        {
            field = value;
            ApplyThemePalette();
        }
    }

    /// <summary>
    /// 用户自定义终端配色(设置 → 外观 → 终端颜色/ANSI 调色板):只包含用户实际
    /// 改过的颜色,叠加在主题调色板之上;null 或空对象 = 完全跟随主题。
    /// </summary>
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

    /// <summary>底层仿真器的终端类型(xterm/vt100 等);写入即切换仿真行为。</summary>
    public TerminalType TerminalType
    {
        get => Emulator.Type;
        set => Emulator.SetTerminalType(value);
    }

    /// <summary>等宽终端字体族;修改后重算单元格度量、重排网格并重绘。</summary>
    public FontFamily FontFamily
    {
        get;
        set
        {
            // 同名即什么都不做:重算度量会连字形缓存一起丢,下一帧整屏重新塑形,
            // 再加一次全网格重排 —— 实测比一次普通重绘多出 2~7ms/标签。
            // 宿主的"把当前设置刷到所有终端"是一条通用路径(保存设置、换主题、插件面板都会走),
            // 字体多半根本没变,这个判断是它们不掉帧的前提。
            if (field == value)
            {
                return;
            }
            field = value;
            RecomputeMetrics();
            RelayoutFromBounds();
            InvalidateTerminal();
        }
    } = new("fonts:VelaShell#Cascadia Mono, Cascadia Mono, JetBrains Mono, Consolas, Microsoft YaHei, Segoe UI, monospace");

    private bool _hasBaseFontSize;

    /// <summary>设置页配置的基准字号(磅);临时缩放不改它,<see cref="ResetFontSize()" /> 回到这里。</summary>
    public double BaseFontSize { get; private set; } = 14;

    /// <summary>
    /// 下发来自设置的基准字号:首次设置或基准字号确实变化时同步更新 <see cref="FontSize" />;
    /// 基准字号未变时保留当前标签的临时缩放,避免保存其他设置(主题、侧栏开关等)把缩放冲回基准(#926)。
    /// </summary>
    /// <param name="size">设置中的终端字号。</param>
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

    /// <summary>终端字号(磅);修改后重算单元格度量、重排网格并重绘。</summary>
    public double FontSize
    {
        get;
        set
        {
            // 同 FontFamily:值没变就别丢字形缓存、别重排网格。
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

    /// <summary>需要发往 PTY 的字节(用户键入、鼠标上报、粘贴及协议自动应答)。</summary>
    public event Action<byte[]>? UserInput;

    /// <summary>网格 reflow 后新的 PTY 尺寸(行列 + 物理像素),供上层同步调整 PTY。</summary>
    public event Action<PtySize>? PtySizeChanged;

    /// <summary>当前网格的 PTY 尺寸。只读字段,不碰可视树,挂流时从哪个线程读都行。</summary>
    public PtySize CurrentPtySize => PtySizeFor(Emulator.Columns, Emulator.Rows);

    /// <summary>将原始主机输出字节喂入模拟器以解析并显示。</summary>
    public void Feed(byte[] data) => Emulator.Feed(data);

    /// <inheritdoc />
    public void BeginNewSession(string? separator)
    {
        ClearFolds();
        ClearSelection();
        Emulator.BeginNewSession(separator);
    }

    /// <summary>Feed 的 span 重载:桥的合批热路径直喂复用缓冲,避免物化精确尺寸数组。</summary>
    public void Feed(ReadOnlySpan<byte> data) => Emulator.Feed(data);

    /// <summary>将模拟器网格调整为给定行列数,重置滚动、折叠与选区。</summary>
    public void Resize(int cols, int rows)
    {
        Emulator.Resize(cols, rows);
        _appliedColumns = Emulator.Columns; // 宿主自己下发的网格,自愈闸不该把它当成"分家"。
        _appliedRows = Emulator.Rows;
        _scrollOffset = 0;
        _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
        ClearFolds(); // reflow 会重建行对象,折叠引用失效。
        // 选区的行索引是绝对的,会在调整大小时偏移;与其让陈旧的范围
        // 标记(或复制)错误的文本,不如直接丢弃它。
        ClearSelection();
        InvalidateTerminal();
        ScrollChanged?.Invoke();
    }

    /// <summary>把程序生成的字节当作用户输入发送往 PTY。</summary>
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
    public bool WriteKeyInput(Key key, KeyModifiers modifiers)
    {
        if (key == Key.ImeProcessed)
        {
            return false;
        }
        if (key is Key.Home or Key.End && modifiers == KeyModifiers.Shift)
        {
            modifiers = KeyModifiers.None;
        }
        byte[]? encoded = InputEncoder.Encode(key, modifiers, Emulator.Modes, Emulator.Type);
        if (encoded is not { Length: > 0 })
        {
            return false;
        }
        SendTypedInput(encoded);
        AfterProgrammaticInput();
        return true;
    }

    /// <summary>此刻按一下 Enter 会发出的字节(远端开了换行模式 LNM 时是 CR LF),只编码、不发送。</summary>
    /// <remarks>给要在正文后面替用户「按回车」的入口用(共享密码填入),免得各自写死一个 <c>\r</c>。</remarks>
    public byte[] EncodeEnterKey() =>
        InputEncoder.Encode(Key.Enter, KeyModifiers.None, Emulator.Modes, Emulator.Type) ?? "\r"u8.ToArray();

    /// <inheritdoc />
    public void WritePasteInput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        // 括号粘贴标记与正文分开编:标记是协议序列,必须逐字节是 ASCII;
        // 正文是文本,按会话字符集走。两者拼成一串再整体编码看似等价
        // (这 7 种字符集的 ASCII 区确实都不变),但那是在赌下一个加进来的字符集
        // 也这么老实 —— 标记被改写一个字节,远端就收不到粘贴括号了。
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
        // 与 WriteInput + WriteKeyInput 同样分两次过 SendTypedInput(行跟踪先看见正文、再看见回车),
        // 唯独不跟 AfterProgrammaticInput:这不是用户的键入,不该替他把视图拉回底部、把选区清掉。
        if (data.Length > 0)
        {
            SendTypedInput(data);
        }
        if (submit && InputEncoder.Encode(Key.Enter, KeyModifiers.None, Emulator.Modes, Emulator.Type) is { Length: > 0 } enter)
        {
            SendTypedInput(enter);
        }
    }

    /// <inheritdoc />
    public bool IsBracketedPasteEnabled => Emulator.Modes.BracketedPaste;

    /// <summary>用户产生的输入字节(不含协议自动应答),供命令补全等跟踪键入。</summary>
    public event Action<byte[]>? TypedInput;

    /// <summary>
    /// 用户产生的输入(键盘/IME/鼠标上报/粘贴/程序化写入)统一出口:发往 PTY
    /// (<see cref="UserInput" />)并同步通知补全跟踪(<see cref="TypedInput" />)。
    /// 终端协议自动应答不走这里(见构造函数 Response 挂接)。
    /// </summary>
    private void SendTypedInput(byte[] data)
    {
        // 先记再发:发出去的字(含触发器自己的应答)被回显回来时,触发器要已经知道「这一行有人在敲」。
        _triggerScanner.NoteTypedInput(data);
        TypedInput?.Invoke(data);
        UserInput?.Invoke(data);
        EchoLocally(data);
    }

    /// <summary>
    /// 本地回显:对端不回显时(Telnet 半双工、串口设备,或主机以 <c>CSI 12 l</c> 复位 SRM),
    /// 把键入的可见部分喂回终端自己显示。默认关闭 —— SSH 下远端 shell 自己回显,再回显会出双字符。
    /// </summary>
    /// <remarks>
    /// 放在发送**之后**:回显只是显示层的补偿,不该影响或延后真正的发送。
    /// </remarks>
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
    }

    /// <summary>返回给定活动屏幕行的纯文本。</summary>
    public string GetBufferLine(int row) => Emulator.Screen.ActiveLine(row).GetText();

    /// <summary>
    /// 返回以给定活动屏幕行收尾的逻辑行:往上把自动换行折出来的物理行(<see cref="TerminalRow.Wrapped" />)接回去。
    /// 窄窗格里带 URL 的长提示会折成几行,光标行只是它的尾巴。
    /// </summary>
    /// <remarks>只在活动屏幕内回溯:开头已滚进回滚区的逻辑行,拿到的是残段。</remarks>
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
            // 折行处写过的空格是行中间的内容,GetText 只裁从没写过的空格,接起来不丢字。
            sb.Append(screen.ActiveLine(r).GetText());
        }
        return sb.ToString();
    }

    /// <summary>活动屏幕中的当前光标行。</summary>
    public int CursorRow => Emulator.CursorY;

    /// <summary>活动屏幕中的当前光标列。</summary>
    public int CursorCol => Emulator.CursorX;

    /// <summary>缓冲区保留的最大回滚行数(恒作用于主屏,见 <see cref="TerminalEmulator.ScrollbackLines" />)。</summary>
    /// <remarks>
    /// 调小会当场裁掉超出的历史,于是滚动位置可能正停在一行已经不存在的历史上、滚动条的量程
    /// 也变了 —— 这里立刻把两者收回新量程内。等下一次输出再收是不行的:一个已经跑完、
    /// 不再有输出的标签页,「下一次」可能永远不来。
    /// </remarks>
    public int ScrollbackLines
    {
        get => Emulator.ScrollbackLines;
        set
        {
            int retiredBefore = Emulator.Screen.ScrollbackCount;
            Emulator.ScrollbackLines = value;
            if (Emulator.Screen.ScrollbackCount == retiredBefore)
            {
                return; // 没裁到东西(调大、或本就没到上限)。每次保存设置都会对所有标签重设一遍,别白惊动订阅者。
            }
            _scrollOffset = Math.Clamp(_scrollOffset, 0, Emulator.Screen.ScrollbackCount);
            _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
            ClearFolds(); // 折叠头可能刚被裁掉。
            ClearSelection(); // 选区按绝对行寻址,裁剪把绝对行整体前移了 —— 留着只会复制到错的文本。
            InvalidateTerminal();
            ScrollChanged?.Invoke();
        }
    }

    /// <summary>渲染此终端的 Avalonia 控件(即本实例)。</summary>
    public Control Control => this;

    /// <summary>当前网格的列数。</summary>
    public int Columns => Emulator.Columns;

    /// <summary>当前网格的行数。</summary>
    public int Rows => Emulator.Rows;

    /// <summary>缓冲行总数(回滚区 + 可见屏幕)。</summary>
    public int TotalLines => Emulator.Screen.TotalRows;

    /// <summary>当前显示在视口顶部的绝对缓冲行(无折叠时的连续计算值)。</summary>
    public int ViewportRow =>
        Math.Max(0, Emulator.Screen.TotalRows - Emulator.Rows - _scrollOffset);

    /// <summary>
    /// 当前真正显示在视口第 0 行的绝对缓冲行(折叠感知,用于终端搜索锚定起点)。
    /// </summary>
    public int ViewportTopRow
    {
        get
        {
            (int first, _) = GetVisibleRowRange();
            return first >= 0 ? first : ViewportRow;
        }
    }

    /// <summary>回滚区头部累计淘汰的行数(供终端搜索在实时输出下对账行号偏移)。</summary>
    public long EvictedScrollbackLines => Emulator.Screen.EvictedScrollbackCount;

    /// <summary>返回当前视口中可见的最小与最大绝对缓冲行号(折叠感知;空视口返回 (-1, -1))。</summary>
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

    /// <summary>解除模拟器事件订阅并停止光标闪烁计时器。</summary>
    public void Dispose()
    {
        ClearSelectionMatches();
        Emulator.Updated -= OnEmulatorUpdated;
        Emulator.Bell -= OnBell;
        Emulator.ClipboardWriteRequested -= OnRemoteClipboardWrite;
        Emulator.HostGeometryChanged -= OnHostGeometryChanged;
        _cursorBlinkTimer?.Stop();
        _cursorBlinkTimer = null;
        _triggerTimer?.Stop(); // 等着应答的那一次不能在标签关掉之后才发出去。
    }

    /// <summary>
    /// 每当远端发送 BEL 时触发(在 UI 线程上)—— 宿主用它做标签闪烁提醒。
    /// </summary>
    public event Action? BellRang;

    /// <summary>每当滚动位置或可滚动范围变化时触发。</summary>
    public event Action? ScrollChanged;

    /// <summary>
    /// 计算滚动偏移,使新行被推入回滚区后,相同的历史内容仍保持可见。在实时底部
    /// (偏移 0)时视图跟随输出;当用户向上滚动后,偏移随回滚区增长,
    /// 使视图保持固定不动。
    /// </summary>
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

    /// <summary>挂载后、实际主题变体确定时重新应用主题调色板。</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // ActualThemeVariant 在挂树后才最终确定,构造时灌的是暗色缺省。
        ApplyThemePalette();

        // 拖到缩放不同的显示器上,行列不变而像素变了:远端的像素认知也得跟上。
        _scalingSource = TopLevel.GetTopLevel(this);
        _scalingSource?.ScalingChanged += OnScalingChanged;
        RaisePtySizeChangedIfPixelsMoved();
    }

    /// <summary>离开可视树时退订缩放事件:控件会被重新挂到别的窗口(拆分、停靠)。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _scalingSource?.ScalingChanged -= OnScalingChanged;
        _scalingSource = null;
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        RaisePtySizeChangedIfPixelsMoved();
        InvalidateTerminal();
    }

    private void ApplyThemePalette()
    {
        // 三层叠加,后者盖前者:
        //   ① 控件自带的明暗缺省(宿主没下发主题配色时的兜底,也是 headless 测试看到的那套)
        //   ② 当前界面主题配套的整套终端配色(宿主按具名主题下发)
        //   ③ 用户在设置里改过的单色(稀疏覆盖)
        ApplyDesignPalette(Emulator.Palette, ActualThemeVariant == ThemeVariant.Light);
        ApplyPaletteOverrides(Emulator.Palette, ThemePalette);
        ApplyPaletteOverrides(Emulator.Palette, PaletteOverrides);
        NormalizeSelectionColors();
        InvalidateTerminal();
    }

    /// <summary>选区填充色的感知亮度;渲染热路径上逐个选中格与前景比对,故预先算好。</summary>
    private double _selectionFillBrightness;

    /// <summary>
    /// 撞上选区底的前景 → 保色相推开明度之后的颜色(<see cref="SelectionContrast.ReadableOnSelection" />)。
    /// </summary>
    /// <remarks>
    /// 那一步要走相对亮度的 <c>Math.Pow</c> 与二分,不能逐格算;而撞色的前景就那么几种(调色板里与选区底
    /// 明度相近的那几个,外加偶尔的真彩色),按前景色记下来即可。选区色一变就整表作废;
    /// 真彩色输出可能撞出很多种,超过上限也整表清掉重来,不让它跟着输出一直长。
    /// </remarks>
    private readonly Dictionary<uint, Rgba> _selectionForegroundCache = [];

    /// <summary><see cref="_selectionForegroundCache" /> 的上限。</summary>
    private const int SelectionForegroundCacheLimit = 256;

    /// <summary>
    /// 三层调色板叠完之后,把选区色整定成实际绘制用的填充色。它取决于**最终**的背景色 ——
    /// 选区色与背景色可能分别来自不同层,所以必须等三层都落定才能算。
    /// <see cref="ApplyDesignPalette" /> 每次都把整套颜色重置一遍,因此重复调用不会层层叠加。
    /// </summary>
    private void NormalizeSelectionColors()
    {
        TerminalPalette palette = Emulator.Palette;
        palette.SelectionBackground = SelectionContrast.Fill(palette.SelectionBackground, palette.DefaultBackground);
        _selectionFillBrightness = SelectionContrast.Brightness(palette.SelectionBackground);
        _selectionForegroundCache.Clear();
    }

    /// <summary>撞上选区底的前景该画成什么颜色(按前景色缓存,见 <see cref="_selectionForegroundCache" />)。</summary>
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
            // 原样收下,不在这里兑透明度也不在这里比对比度:选区色与背景色可能来自不同层,
            // 整定要等三层叠完(见 NormalizeSelectionColors)。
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

    // ReSharper disable once EventNeverSubscribedTo.Global
    /// <summary>远端设置窗口/标签标题时触发;转发底层模拟器事件。</summary>
    public event Action<string>? TitleChanged
    {
        add => Emulator.TitleChanged += value;
        remove => Emulator.TitleChanged -= value;
    }

    /// <summary>OSC 7 当前工作目录变更(直通仿真器)。</summary>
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

    /// <summary>
    /// 设置会话字符集(默认 UTF-8;支持 GBK/Big5 等)。**输入与输出同时换**。
    /// </summary>
    /// <remarks>
    /// 两个方向必须同一刻切换:只换解码那一侧的话,用户接着键入的字节仍是上一套编码,
    /// 远端的行编辑会按新 <c>LANG</c> 去数字符,退格与光标移动当场错位。
    /// </remarks>
    public void SetEncoding(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        SessionEncoding = encoding;
        Emulator.SetEncoding(encoding);
    }

    /// <inheritdoc />
    public Encoding SessionEncoding { get; private set; } = Encoding.UTF8;

    /// <summary>OSC 52:远端 yank(tmux/vim)写入系统剪贴板;事件来自 feed 线程,落板走 UI 线程。</summary>
    private void OnRemoteClipboardWrite(string text)
    {
        // ReSharper disable once AsyncVoidMethod
        Dispatcher.UIThread.Post(async void () =>
        {
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(text);
                }
            }
            catch (Exception ex)
            {
                // 剪贴板被别的进程独占是常事(Windows 上尤其)。这里是 async void:
                // 不兜住就是进程级未处理异常 —— 远端一次 yank 把整个应用带走。
                Log.LogWarning("远端剪贴板写入失败:{Error}", ex.Message);
            }
        });
    }

    // ---- Bell (设置 → 终端 → 提示音与通知) ----------------------------------

    /// <summary>
    /// 在喂入线程上触发;编组到 UI 线程后,按 <see cref="BellMode" /> 闪烁 / 蜂鸣,
    /// 并通知宿主(标签闪烁)。
    /// </summary>
    private void OnBell()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnBell);
            return;
        }
        BellRang?.Invoke();
        if (BellMode == "visual")
        {
            _bellFlashUntil = DateTime.UtcNow.AddMilliseconds(120);
            InvalidateTerminal();
            DispatcherTimer.RunOnce(InvalidateTerminal, TimeSpan.FromMilliseconds(140));
        }
        else if (BellMode == "system" && OperatingSystem.IsWindows())
        {
            NativeMethods.MessageBeep(0);
        }
    }

    // ---- Cursor blink --------------------------------------------------------

    /// <summary>
    /// 仅在聚焦且启用闪烁时运行闪烁计时器;否则光标保持实心,
    /// 不会发生每 500ms 一次的重新绘制。
    /// </summary>
    private void UpdateCursorBlinkTimer()
    {
        bool shouldRun = _hasFocus && (CursorBlink || Emulator.Modes.CursorBlink);
        if (shouldRun)
        {
            _cursorBlinkTimer ??= new(
                TimeSpan.FromMilliseconds(530),
                DispatcherPriority.Background,
                (_, _) => BlinkTick()
            );
            if (!_cursorBlinkTimer.IsEnabled)
            {
                _cursorBlinkTimer.Start();
            }
        }
        else
        {
            _cursorBlinkTimer?.Stop();
            if (_cursorBlinkVisible)
            {
                return;
            }
            _cursorBlinkVisible = true;
            InvalidateTerminal();
        }
    }

    /// <summary>
    /// 翻转闪烁相位并<b>只</b>失效光标叠加层。
    /// </summary>
    /// <remarks>
    /// 这是拆出 <see cref="CursorOverlay" /> 的全部意义所在:闪烁不改变正文一个像素,
    /// 却曾经每 530ms 逼着整屏(1 万格的解析色 + 逐行语义扫描 + 全部 GlyphRun)重记录一遍。
    /// 本方法是本类里唯一允许绕过 <see cref="InvalidateTerminal" /> 的地方。
    /// internal 供 <c>CursorOverlayUiTests</c> 免去等待真实计时器。
    /// </remarks>
    internal void BlinkTick()
    {
        _cursorBlinkVisible = !_cursorBlinkVisible;
        _overlay.InvalidateVisual();
    }

    /// <summary>本控件正文(不含叠加层)的累计渲染次数,仅供 headless 测试断言重绘范围。</summary>
    /// <summary>当前生效的调色板(主题底 + 用户覆盖叠加后的结果),供叠加顺序的用例断言。</summary>
    internal TerminalPalette PaletteForTest => Emulator.Palette;

    internal int BodyRenderCountForTest { get; private set; }

    /// <summary>光标/幽灵叠加层的累计渲染次数,仅供 headless 测试断言重绘范围。</summary>
    internal int OverlayRenderCountForTest { get; private set; }

    /// <summary>输入会重置闪烁相位,使光标在输入落点处立即可见。</summary>
    private void ResetCursorBlink()
    {
        if (_cursorBlinkTimer is { IsEnabled: true } timer)
        {
            timer.Stop();
            timer.Start();
        }
        if (!_cursorBlinkVisible)
        {
            _cursorBlinkVisible = true;
            InvalidateTerminal();
        }
    }

    // 跨线程输出更新的合批标志:同一帧内多次 Feed 只排一次 UI 回调,后续搭便车。
    private int _outputUpdateQueued;

    private void OnEmulatorUpdated()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyOutputUpdate();
        }
        else if (Interlocked.CompareExchange(ref _outputUpdateQueued, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _outputUpdateQueued, 0);
                ApplyOutputUpdate();
            });
        }
    }

    private void ApplyOutputUpdate()
    {
        if (_selectionMatchQuery is not null && _selectionMatchScreenGeneration != Emulator.ScreenGeneration)
        {
            ClearSelection();
        }
        _selectionMatchesDirty = true;
        ReconcileGridWithLayout();
        // 仅在已处于底部时才跟随输出;否则保持用户的历史
        // 视图固定不动,以免后台输出把其拽回下方(修复 #15)—— 除非
        // 设置 → 终端 → 有输出时自动滚动已开启,此时会把视图拉回实时底部。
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
        // 滚动几何没变(如 htop 原地重绘、进度条刷新)就不惊动滚动条等订阅者:
        // 稳态输出下这是每次 Feed 一趟的下游刷新,省掉是纯赚。
        if (scrollStateChanged)
        {
            ScrollChanged?.Invoke();
        }
        _imeClient?.NotifyCursorMoved();
        OutputUpdated?.Invoke();
    }

    /// <summary>输出已在 UI 线程合批应用;订阅者可读取当前光标行,不必解析原始字节。</summary>
    public event Action? OutputUpdated;

    /// <summary>当前主/备用屏切换代次,包含一次输出批次内的往返。</summary>
    public int ScreenGeneration => Emulator.ScreenGeneration;

    /// <summary>
    /// 为操作系统输入法提供一个锚定在终端光标处的客户端,使 IME
    /// 候选窗口(中文/日文/韩文组字)在文本将要落下的位置旁打开,
    /// 而非窗口角落(#14b)。
    /// </summary>
    private void OnTextInputMethodClientRequested(
        object? sender,
        TextInputMethodClientRequestedEventArgs e
    )
    {
        if (!ImeEnabled)
        {
            return;
        }
        _imeClient ??= new(this);
        e.Client = _imeClient;
    }

    /// <summary>光标单元格在控件坐标系中的矩形(命令补全弹层锚点,与 IME 光标同一套计算)。</summary>
    public Rect GetCursorRect() => GetImeCursorRect();

    /// <summary>
    /// 光标单元格左移 <paramref name="columnsBack" /> 列后的矩形(不越过行首/装订线)。
    /// 补全弹层锚定在输入起点而非光标处,避免面板随键入逐列漂移。列数按字符数近似,
    /// CJK 宽字符会略有偏差——锚点仅供定位,可接受。
    /// </summary>
    public Rect GetCursorRect(int columnsBack)
    {
        Rect rect = GetImeCursorRect();
        double x = Math.Max(
            ContentPadding + GutterWidth(),
            rect.X - columnsBack * CellWidthForTest
        );
        return new(x, rect.Y, rect.Width, rect.Height);
    }

    /// <summary>备用屏(DECSET 1047/1049)是否激活。全屏程序(vim/htop)内宿主不启用命令补全。</summary>
    public bool IsAlternateScreenActive => Emulator.IsAlternateScreen;

    /// <summary>
    /// shell 集成(OSC 133)报告对端 shell 此刻停在它自己的提示符上(没有命令在跑),见 <see cref="CommandBlocks.IsAtShellPrompt" />。
    /// 宿主的共享密码填入据此不替用户按回车。
    /// </summary>
    public bool IsAtShellPrompt => CommandBlocks.IsAtShellPrompt(Emulator);

    // ---- 幽灵文本(fish/Warp 式补全叠画)---------------------------------------
    //
    // 纯视觉覆盖层,不进屏幕缓冲;宿主(补全逻辑)只负责设置/清除"完整候选",
    // 剩余部分不由宿主逐键推送,而是在每次重绘时按屏上"光标左侧已回显文本"现算。
    //
    // 为何这样做:若逐键推送剩余文本,内容(键入时钟,按键即刻)与位置(回显时钟,
    // 需 PTY 往返)各走一套时钟——键入领先回显时,缩短/增长后的幽灵先画到尚未随回显
    // 前移的旧光标处、回显到达再 snap 回来,连打即成抖动,退格同理反向抖动,SSH 高延迟
    // 下尤甚。这里改为:取完整候选中"其前缀恰是光标左侧已回显文本之后缀"的最长重叠,
    // 剩余部分即候选去掉该重叠。此值纯由屏幕真实状态(已回显文本 + 光标)决定,与回显
    // 延迟完全无关,故键入/空格/退格都恒贴光标、永不失步(fish/zsh 把建议写进缓冲与
    // 光标原子刷新,本质相同的不变式:所见即缓冲)。

    private string? _ghostFull;

    /// <summary>当前是否有生效的幽灵候选。</summary>
    public bool HasGhost => _ghostFull is not null;

    /// <summary>设置完整补全候选(fish 语义:必为当前输入的严格更长同前缀候选)。</summary>
    public void SetGhostSuggestion(string full)
    {
        if (_ghostFull == full)
        {
            return;
        }
        _ghostFull = full;
        InvalidateTerminal();
    }

    /// <summary>清除幽灵候选(立即重绘;移除叠画不会引发位置抖动)。</summary>
    public void ClearGhostSuggestion()
    {
        if (_ghostFull is null)
        {
            return;
        }
        _ghostFull = null;
        InvalidateTerminal();
    }

    /// <summary>
    /// 按屏上真实状态现算当前应显示的幽灵剩余文本:取候选中其前缀恰为光标左侧已回显
    /// 文本之后缀的最长重叠,剩余即候选去掉该重叠;无候选/无重叠/已键满时为 null。
    /// 完全由已回显文本与光标决定,与回显延迟无关。供渲染与"→/End 接受"共用,
    /// 确保接受写入的正是屏上所见。
    /// </summary>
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

        // 光标右侧同一行还有非空白内容时一律不显示:幽灵是叠画层,画上去会与既有文字
        // 重影,且"补全在行尾"的语义此时并不成立。典型场景是 zsh-autosuggestions ——
        // shell 自己把建议写进了光标右侧的缓冲(#115),还有行中编辑与右提示符 RPROMPT。
        // 判定必须落在渲染时钟上:宿主侧只在输入变化那一刻判过一次(HasTextRightOfCursor),
        // 而 shell 自带的建议要等 PTY 往返之后才回显,那时幽灵早已设好、宿主不会再复核,
        // 只有每帧按屏上真实状态现判才拦得住。GetText 已裁掉尾部空格,故行尾留白不误判。
        if (line.Length > col && !string.IsNullOrWhiteSpace(line[col..]))
        {
            return null;
        }

        // 光标左侧已回显文本(1 单元格≈1 字符,与 HasTextRightOfCursor 等既有假设一致)。
        int before = Math.Min(col, line.Length);
        // 最长 k:line 的末 k 字符 == full 的前 k 字符。先求最长(含 k==full.Length),
        // 再判定:k==full.Length 表示候选已被完整键入 → 无剩余(返回 null),绝不回退到
        // 更短的偶合后缀(否则 "abcabc" 键满后会误显 "abc")。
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

    /// <summary>光标单元在控件坐标系中的矩形(与 RenderCursor 同一套计算)。</summary>
    private Rect GetImeCursorRect()
    {
        TerminalScreen screen = Emulator.Screen;
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            screenRow = Math.Max(0, screen.Rows - 1 - _scrollOffset);
        }
        return new(
            ContentPadding + GutterWidth() + screen.CursorX * CellWidthForTest,
            ContentPadding + screenRow * CellHeightForTest,
            CellWidthForTest,
            CellHeightForTest
        );
    }

    // ---- IME 预编辑(组字串)----------------------------------------------------
    //
    // 输入法尚未提交的那一段(拼音 / 罗马字 / 谚文字母)不进屏幕缓冲、一个字节都不发往 PTY ——
    // 它还没定下来。和幽灵文本一样是纯视觉叠画,因此同住 CursorOverlay:每敲一个拼音字母只重
    // 记录叠加层,正文的绘制记录原样复用。
    //
    // 列布局用的是正文那套 CharWidth,不是 FormattedText 的比例排版:组字串一旦提交就变成屏幕
    // 缓冲里的单元格,两套度量对不齐的话,候选一上屏文字就横向跳一下。

    private int _preeditCaretIndex;
    private int _preeditColumns;
    private (string Text, int Column)[]? _preeditRuns;
    private FormattedText[]? _preeditGlyphs;
    private uint _preeditGlyphColor;

    /// <summary>
    /// 走一遍平台索要 IME 客户端的那条路,拿到的正是输入法后端会拿到的那个对象。
    /// 仅供测试:经它喂组字串,才能连 <c>SupportsPreedit</c> 一起锁住 —— 报 false 时
    /// 平台(<c>Imm32InputMethod.CompositionChanged</c>)会把组字串静默丢掉,而这正是本来的故障。
    /// </summary>
    internal TextInputMethodClient? ImeClientForTest
    {
        get
        {
            var args = new TextInputMethodClientRequestedEventArgs
            {
                RoutedEvent = TextInputMethodClientRequestedEvent,
            };
            RaiseEvent(args);
            return args.Client;
        }
    }

    /// <summary>当前组字串(输入法未提交的文本),未在组字时为 null。</summary>
    internal string? PreeditTextForTest { get; private set; }

    /// <summary>输入法当前是否处于组字(存在未提交预编辑文本)状态。</summary>
    public bool IsImeComposing => PreeditTextForTest is { Length: > 0 };

    /// <summary>组字串内插入点所在的列偏移(自光标列起算)。</summary>
    internal int PreeditCaretColumnForTest { get; private set; }

    /// <summary>
    /// 接收输入法尚未提交的组字串并原地显示在光标处。
    /// </summary>
    /// <param name="text">组字串;null 或空表示组字结束(提交或取消)。</param>
    /// <param name="caret">
    /// 组字串内的插入点,UTF-16 索引(Win32 取自 IMM32 的 <c>GCS_CURSORPOS</c>);
    /// 后端不提供时为 null,按"插在末尾"处理。
    /// </param>
    private void SetPreedit(string? text, int? caret)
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
        _preeditGlyphs = null; // 文本变了,缓存的逐字形塑形随之作废。
        MeasurePreedit();

        // 组字开始时把视口拉回底部:叠加层在回滚态整层不画(与光标同一可见性条件),
        // 不拉回来的话,用户翻着历史打中文就是在对着一片空白敲。
        if (!wasComposing && next is not null && ScrollOnKeystroke && _scrollOffset != 0)
        {
            _scrollOffset = 0;
            ScrollChanged?.Invoke();
            InvalidateTerminal();
        }
        else
        {
            _overlay.InvalidateVisual();
        }

        // 候选窗的排除矩形要盖住整条组字串才不会压在拼音上,而它取自 CursorRectangle ——
        // 组字串一长一短,都得重新报一次。见 GetImeCompositionRect。
        _imeClient?.NotifyCursorMoved();
    }

    /// <summary>
    /// 把组字串切成"每个标量值一个起始列"的布局,并算出插入点落在第几列。
    /// 零宽字符(组合标记)不占列,叠画在前一格上,与正文的宽度约定一致。
    /// </summary>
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
            // 解码失败时 DecodeFromUtf16 已把 rune 置为 U+FFFD,状态码无须再判。
            _ = Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed);
            runs.Add((rune.ToString(), column));
            column += Math.Max(0, CharWidth.Of(rune.Value));
            i += consumed;
        }
        _preeditRuns = [.. runs];
        _preeditColumns = column;
        PreeditCaretColumnForTest = caretColumn < 0 ? column : caretColumn;
    }

    /// <summary>
    /// 报给输入法的光标矩形:组字期间<b>横跨整条组字串</b>。
    /// </summary>
    /// <remarks>
    /// Avalonia 把这个矩形直接当作候选窗的 <c>CFS_EXCLUDE</c> 排除区
    /// (<c>Imm32InputMethod</c> 里 <c>CANDIDATEFORM.rcArea</c> 就取自它)。只报光标那一格的话,
    /// 候选窗只躲开一个格子 —— 拼音一长就被它压在下面,等于白显示。
    /// 命令补全弹层用的 <see cref="GetCursorRect()" /> 仍取单格,不受影响。
    /// </remarks>
    private Rect GetImeCompositionRect()
    {
        Rect cell = GetImeCursorRect();
        return _preeditColumns > 1 ? cell.WithWidth(_preeditColumns * CellWidthForTest) : cell;
    }

    // ---- Palette ------------------------------------------------------------

    /// <summary>
    /// 为给定主题变体初始化调色板(跟随应用主题的默认配色):
    /// dark = Dracula(官方 Windows Terminal 方案),
    /// light = Solarized Light(与设置 → 外观 内置方案同一套色值)。
    /// </summary>
    private static void ApplyDesignPalette(TerminalPalette palette, bool light = false)
    {
        if (light)
        {
            palette.DefaultForeground = Rgba.FromRgb(0x65, 0x7B, 0x83); // base00
            palette.DefaultBackground = Rgba.FromRgb(0xFD, 0xF6, 0xE3); // base3
            palette.CursorColor = Rgba.FromRgb(0x65, 0x7B, 0x83);
            palette.SelectionBackground = Rgba.FromRgb(0xEE, 0xE8, 0xD5); // base2(方案原生选区色;与背景过近的那点由 SelectionContrast 推开)
            // 搜索高亮:亮底上要压得住又不能盖住字形。暗色那套(半透明琥珀 / 青)贴到
            // Solarized Light 的米色底上几乎看不出来,所以两个变体各给一套。
            palette.SearchMatchBackground = new(0x66, 0xB5, 0x89, 0x00); // yellow @40%
            palette.SearchCurrentBackground = new(0x80, 0x2A, 0xA1, 0x98); // cyan @50%
            palette.SetAnsi(0, Rgba.FromRgb(0x07, 0x36, 0x42)); // black  = base02
            palette.SetAnsi(1, Rgba.FromRgb(0xDC, 0x32, 0x2F)); // red
            palette.SetAnsi(2, Rgba.FromRgb(0x85, 0x99, 0x00)); // green
            palette.SetAnsi(3, Rgba.FromRgb(0xB5, 0x89, 0x00)); // yellow
            palette.SetAnsi(4, Rgba.FromRgb(0x26, 0x8B, 0xD2)); // blue
            palette.SetAnsi(5, Rgba.FromRgb(0xD3, 0x36, 0x82)); // magenta
            palette.SetAnsi(6, Rgba.FromRgb(0x2A, 0xA1, 0x98)); // cyan
            palette.SetAnsi(7, Rgba.FromRgb(0xEE, 0xE8, 0xD5)); // white  = base2
            palette.SetAnsi(8, Rgba.FromRgb(0x58, 0x6E, 0x75)); // bright black = base01
            palette.SetAnsi(9, Rgba.FromRgb(0xCB, 0x4B, 0x16)); // bright red (orange)
            palette.SetAnsi(10, Rgba.FromRgb(0x85, 0x99, 0x00));
            palette.SetAnsi(11, Rgba.FromRgb(0xB5, 0x89, 0x00));
            palette.SetAnsi(12, Rgba.FromRgb(0x26, 0x8B, 0xD2));
            palette.SetAnsi(13, Rgba.FromRgb(0x6C, 0x71, 0xC4)); // bright magenta (violet)
            palette.SetAnsi(14, Rgba.FromRgb(0x93, 0xA1, 0xA1)); // bright cyan = base1
            palette.SetAnsi(15, Rgba.FromRgb(0xFD, 0xF6, 0xE3)); // bright white = base3
            return;
        }
        palette.DefaultForeground = Rgba.FromRgb(0xF8, 0xF8, 0xF2);
        palette.DefaultBackground = Rgba.FromRgb(0x28, 0x2A, 0x36);
        palette.CursorColor = Rgba.FromRgb(0xF8, 0xF8, 0xF2);
        palette.SelectionBackground = Rgba.FromRgb(0x44, 0x47, 0x5A); // dracula selection
        palette.SearchMatchBackground = new(0x59, 0xF1, 0xFA, 0x8C); // dracula yellow @35%
        palette.SearchCurrentBackground = new(0x73, 0x8B, 0xE9, 0xFD); // dracula cyan @45%
        palette.SetAnsi(0, Rgba.FromRgb(0x21, 0x22, 0x2C)); // black
        palette.SetAnsi(1, Rgba.FromRgb(0xFF, 0x55, 0x55)); // red
        palette.SetAnsi(2, Rgba.FromRgb(0x50, 0xFA, 0x7B)); // green
        palette.SetAnsi(3, Rgba.FromRgb(0xF1, 0xFA, 0x8C)); // yellow
        palette.SetAnsi(4, Rgba.FromRgb(0xBD, 0x93, 0xF9)); // blue (dracula purple)
        palette.SetAnsi(5, Rgba.FromRgb(0xFF, 0x79, 0xC6)); // magenta (dracula pink)
        palette.SetAnsi(6, Rgba.FromRgb(0x8B, 0xE9, 0xFD)); // cyan
        palette.SetAnsi(7, Rgba.FromRgb(0xF8, 0xF8, 0xF2)); // white
        palette.SetAnsi(8, Rgba.FromRgb(0x62, 0x72, 0xA4)); // bright black (comment)
        palette.SetAnsi(9, Rgba.FromRgb(0xFF, 0x6E, 0x6E));
        palette.SetAnsi(10, Rgba.FromRgb(0x69, 0xFF, 0x94));
        palette.SetAnsi(11, Rgba.FromRgb(0xFF, 0xFF, 0xA5));
        palette.SetAnsi(12, Rgba.FromRgb(0xD6, 0xAC, 0xFF));
        palette.SetAnsi(13, Rgba.FromRgb(0xFF, 0x92, 0xDF));
        palette.SetAnsi(14, Rgba.FromRgb(0xA4, 0xFF, 0xFF));
        palette.SetAnsi(15, Rgba.FromRgb(0xFF, 0xFF, 0xFF));
    }

    /// <summary>
    /// 终端「默认背景」整屏填充的不透明度(0..1,默认 1=不透明,行为不变)。低于 1 时整屏默认背景变半透明,
    /// 透出其后的应用背景图(设置→外观→背景图片)。只作用于整屏默认背景填充,不影响单元格自身着色的背景
    /// (选区、彩色底等仍不透明),因此不牺牲文本可读性。仅在设置了背景图时由 MainWindowViewModel 下调。
    /// </summary>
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

    private ImmutableSolidColorBrush? _bgFillBrush;
    private uint _bgFillPacked;
    private int _bgFillOp = -1;

    /// <summary>整屏默认背景填充画刷:不透明时走共享缓存,半透明时按(颜色×不透明度)缓存一支专用画刷。</summary>
    private ImmutableSolidColorBrush DefaultBackgroundBrush(Rgba bg)
    {
        if (BackgroundOpacity >= 0.999)
        {
            return BrushFor(bg);
        }
        int op = (int)Math.Round(BackgroundOpacity * 1000);
        if (_bgFillBrush is null || _bgFillPacked != bg.Packed || _bgFillOp != op)
        {
            byte a = (byte)Math.Round(bg.A * BackgroundOpacity);
            _bgFillBrush = new(Color.FromArgb(a, bg.R, bg.G, bg.B));
            _bgFillPacked = bg.Packed;
            _bgFillOp = op;
        }
        return _bgFillBrush;
    }

    private ImmutableSolidColorBrush BrushFor(Rgba c)
    {
        if (_brushCache.TryGetValue(c.Packed, out ImmutableSolidColorBrush? brush))
        {
            return brush;
        }
        // 同 PenFor:truecolor 下颜色空间无界,封顶防止字典长期膨胀。
        if (_brushCache.Count > 4096)
        {
            _brushCache.Clear();
        }
        brush = new(Color.FromArgb(c.A, c.R, c.G, c.B));
        _brushCache[c.Packed] = brush;
        return brush;
    }

    /// <summary>
    /// 按颜色缓存的 1px 画笔:下划线/删除线/语义下划线每个 cell 画一次线,
    /// 逐格 new Pen 在满行 URL/下划线文本时是每帧 O(cols) 的堆分配。
    /// 缓存上界 = 用过的前景色数,与 <see cref="_brushCache" /> 同量级。
    /// </summary>
    private ImmutablePen PenFor(Rgba c)
    {
        if (_penCache.TryGetValue(c.Packed, out ImmutablePen? pen))
        {
            return pen;
        }
        // Truecolor 输出(渐变进度条等)每 cell 一色,不设上界会无限增长;
        // 全清后一两帧内按需回填,成本可忽略。
        if (_penCache.Count > 4096)
        {
            _penCache.Clear();
        }
        pen = new(BrushFor(c));
        _penCache[c.Packed] = pen;
        return pen;
    }

    /// <summary>
    /// 返回单个单元字形对应的缓存 <see cref="FormattedText" />。每个字形仍由调用方
    /// 绘制在各自的网格位置,因此宽字符(CJK)单元与等宽对齐被精确保留;
    /// 只是把昂贵的塑形开销摊薄了。
    /// </summary>
    private FormattedText GlyphFor(in TerminalCell cell, Rgba fg, bool bold, bool italic)
    {
        int style = (bold ? 1 : 0) | (italic ? 2 : 0);
        var key = new GlyphKey(cell.Rune, cell.Combining, fg.Packed, style);
        if (_glyphCache.TryGetValue(key, out FormattedText? cached))
        {
            return cached;
        }

        // 限制缓存大小;整体清空也无妨,因为它会在一两帧内重新填满。
        if (_glyphCache.Count > 8192)
        {
            _glyphCache.Clear();
        }
        var typeface = new Typeface(
            FontFamily,
            italic ? FontStyle.Italic : FontStyle.Normal,
            bold ? FontWeight.Bold : FontWeight.Normal
        );
        var ft = new FormattedText(
            cell.GetText(),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            FontSize,
            BrushFor(fg)
        );
        _glyphCache[key] = ft;
        return ft;
    }

    // ---- Metrics & layout ---------------------------------------------------

    private void RecomputeMetrics()
    {
        var typeface = new Typeface(FontFamily);
        var probe = new FormattedText(
            "0",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            FontSize,
            Brushes.White
        );
        CellWidthForTest = Math.Max(1, Math.Round(probe.WidthIncludingTrailingWhitespace));
        // 行高倍数(设置 → 终端 → 行高):多出的空间上下均分,字形垂直居中。
        CellHeightForTest = Math.Max(1, Math.Ceiling(probe.Height * LineHeight));
        _glyphYOffset = Math.Max(0, (CellHeightForTest - probe.Height) / 2);
        _baselineOffset = probe.Baseline + _glyphYOffset;

        // 缓存的字形绑定在旧的字体/字号上;任何度量变化都应丢弃它们。
        _glyphCache.Clear();
        _gutterTextCache.Clear();
        _gutterTextCacheBrush = null;
        _ghostFormatted = null;
        _preeditGlyphs = null;
        _styleTypefacesReady = false;
    }

    /// <summary>
    /// 解析(并缓存)加粗/斜体风格组合下的主 <see cref="GlyphTypeface" />,
    /// 供批量化字形运行路径使用。平台无法提供时为 null,此时调用方回退到逐单元
    /// FormattedText 路径。
    /// </summary>
    private GlyphTypeface? StyleTypeface(int style)
    {
        if (!_styleTypefacesReady)
        {
            for (int s = 0; s < 4; s++)
            {
                var tf = new Typeface(
                    FontFamily,
                    (s & 2) != 0 ? FontStyle.Italic : FontStyle.Normal,
                    (s & 1) != 0 ? FontWeight.Bold : FontWeight.Normal
                );
                try
                {
                    _styleTypefaces[s] = tf.GlyphTypeface;
                }
                catch
                {
                    _styleTypefaces[s] = null;
                }
            }
            _styleTypefacesReady = true;
        }
        return _styleTypefaces[style];
    }

    /// <summary>
    /// 向待处理运行追加一个字形;每当风格或前景色变化时,先冲刷当前运行再开启新运行。
    /// 自上一字形起跳过的列(空格、空白)被并入上一字形的步进中,以保持对齐精确。
    /// </summary>
    // ---- 背景矩形合批 ----
    // 与字形合批同构的状态机:相邻同色的非默认背景合成一个 FillRectangle。
    // 全屏 TUI(htop 的占用条、带主题的 vim)与大段选区原先是 O(行 × 列) 个矩形指令,
    // 200×50 的窗口最坏一万次;合批后大片同色区域只发一次。
    // -1 表示当前没有待发的 run。
    private int _bgRunStart = -1;
    private int _bgRunEnd;
    private uint _bgRunPacked;
    private IBrush? _bgRunBrush;

    /// <summary>整帧发出的背景矩形数量(合批守门用例读它)。</summary>
    internal int BackgroundRectCountForTest { get; private set; }

    /// <summary>
    /// 把一格的背景并入当前 run:颜色变了、列不连续、或退回默认背景,就先把上一段发出去。
    /// 默认背景不画(那是画布本身的颜色)。
    /// </summary>
    private void AppendBackground(DrawingContext context, double y, Rgba bg, int col, int width, Rgba defaultBackground)
    {
        if (bg.Equals(defaultBackground))
        {
            FlushBackgroundRun(context, y);
            return;
        }
        if (_bgRunStart >= 0 && (bg.Packed != _bgRunPacked || col != _bgRunEnd))
        {
            FlushBackgroundRun(context, y);
        }
        if (_bgRunStart < 0)
        {
            _bgRunStart = col;
            _bgRunPacked = bg.Packed;
            _bgRunBrush = BrushFor(bg);
        }
        _bgRunEnd = col + width;
    }

    /// <summary>
    /// 发出当前背景 run(若有)。
    /// </summary>
    /// <remarks>
    /// **不变量:背景必须画在同一格的任何前景之前。** 字形是攒批后延迟画的,而下划线、
    /// 删除线、以及主字体覆盖不到时的 <c>FormattedText</c> 回退都是即时画的;背景一旦
    /// 也变成延迟画,就必须在这些绘制发生之前冲刷,否则「A 红底样式 X,B 红底样式 Y」
    /// 这种序列会在 B 处先画出 A 的字形、再画整段红底把它盖掉。
    /// 因此 <see cref="FlushGlyphRun" /> 在真的要画字形时先调用本方法,而下划线、删除线、
    /// <c>FormattedText</c> 回退三处即时绘制各自显式再调一次 —— 光靠 <c>FlushGlyphRun</c>
    /// 挡不住:批次为空时它直接返回,背景就留到行尾才发,反过来盖住刚画的字
    /// (整行 CJK 走的正是这条空批次 + 即时绘制的路径)。
    /// <para>
    /// 代价:背景 run 会在每处字形 run 断裂点(样式或前景色变化)被迫断开。所以合并收益
    /// 集中在**大片同色区域**(选区、搜索高亮、占用条、彩色分隔行),而同底色但前景色频繁
    /// 变化的行(vim 状态行)仍接近逐格 —— 这是次序正确性的必然代价,不是缺陷。
    /// </para>
    /// </remarks>
    private void FlushBackgroundRun(DrawingContext context, double y)
    {
        if (_bgRunStart < 0)
        {
            return;
        }
        context.FillRectangle(_bgRunBrush!, CellRect(_bgRunStart, _bgRunEnd - _bgRunStart, y));
        BackgroundRectCountForTest++;
        _bgRunStart = -1;
        _bgRunBrush = null;
    }

    private void AppendGlyph(
        DrawingContext context,
        double y,
        int style,
        Rgba fg,
        int col,
        int width,
        ushort glyphId,
        char ch
    )
    {
        if (_runGlyphs.Count > 0 && (style != _runStyle || fg.Packed != _runFg))
        {
            FlushGlyphRun(context, y);
        }
        if (_runGlyphs.Count == 0)
        {
            _runStyle = style;
            _runFg = fg.Packed;
            _runBrush = BrushFor(fg);
            _runStartCol = col;
        }
        else
        {
            int gapCells = col - (_runPrevCol + _runPrevWidth);
            if (gapCells > 0)
            {
                GlyphInfo last = _runGlyphs[^1];
                _runGlyphs[^1] = new(
                    last.GlyphIndex,
                    last.GlyphCluster,
                    last.GlyphAdvance + gapCells * CellWidthForTest,
                    last.GlyphOffset
                );
            }
        }
        _runGlyphs.Add(new(glyphId, _runCharCount, width * CellWidthForTest));
        if (_runCharCount == _runChars.Length)
        {
            Array.Resize(ref _runChars, _runChars.Length * 2);
        }
        _runChars[_runCharCount++] = ch;
        _runPrevCol = col;
        _runPrevWidth = width;
    }

    /// <summary>将待处理的字形运行(若有)作为单次 DrawGlyphRun 发出,并重置缓冲区。</summary>
    /// <remarks>
    /// <b>为什么可以把复用缓冲直接交给 GlyphRun</b>:此处原先是
    /// <c>_runChars.ToArray().AsMemory()</c> + <c>_runGlyphs.ToArray()</c> —— 每个 run、每帧两个
    /// 定长数组,而彩色输出(ls --color、提示符)一行会拆成好几个 run,是正文重绘里最大的一笔分配。
    /// <para>
    /// 之所以能安全复用:Avalonia 的延迟渲染在 <c>DrawGlyphRun</c> 里就地取用
    /// <c>GlyphRun.PlatformImpl</c>(把字形塑形成平台的不可变文本 blob),而落进渲染数据的
    /// <c>DrawGlyphRunPayload</c> 只存一个 <c>Int32</c> 资源索引 —— 不持有任何托管数组。
    /// 也就是说 <c>DrawGlyphRun</c> 返回之后,这两个缓冲就与已记录的绘制无关了。
    /// </para>
    /// <para>
    /// <b>GlyphRun 必须释放</b>:它实现 <see cref="IDisposable" />,内部持有引用计数的原生
    /// 文本 blob(<c>IRef&lt;IGlyphRunImpl&gt;</c>),而 <c>GlyphRun</c> 自身<b>没有终结器</b> ——
    /// 兜底只剩 <c>RefCountable.Ref&lt;T&gt;</c> 的终结器。原生内存不计入 GC 压力,GC 因此没有
    /// 理由及时跑,漏掉的引用会一路堆到某次 gen2 才释放:每帧每个 run 泄漏一个文本 blob。
    /// 释放是安全的 —— 上面说的 <c>Clone()</c> 已经让渲染数据自持一份引用,这里放掉的只是我们自己那份。
    /// </para>
    /// <para>
    /// 以上两点(缓冲复用、画完即释放)都只有真实光栅化才验得到,由
    /// <c>VelaShell.Terminal.RenderTests.GlyphRenderingTests</c> 按像素把守。
    /// </para>
    /// </remarks>
    private void FlushGlyphRun(DrawingContext context, double y)
    {
        if (_runGlyphs.Count == 0)
        {
            return;
        }
        // 字形要画在背景之上:先把待发的背景 run 落地,否则它会盖掉这批字形。
        FlushBackgroundRun(context, y);
        GlyphTypeface? gtf = _runStyle >= 0 ? _styleTypefaces[_runStyle] : null;
        if (gtf is not null && _runBrush is not null)
        {
            try
            {
                // List<GlyphInfo> 已经是长度精确的 IReadOnlyList<GlyphInfo>,直接交出去;
                // 字符缓冲按实际长度切片。两者都不再复制。
                using var run = new GlyphRun(
                    gtf,
                    FontSize,
                    _runChars.AsMemory(0, _runCharCount),
                    _runGlyphs,
                    new Point(_runStartCol * CellWidthForTest, y + _baselineOffset)
                );
                context.DrawGlyphRun(_runBrush, run);
            }
            catch
            {
                // 本不应发生,但若平台拒绝我们的字形运行,就停止批处理,
                // 并在会话余下时间改为重绘,使一切经由逐单元 FormattedText 路径重新渲染
                // (结果正确,只是更慢)。
                _glyphRunUnsupported = true;
                Dispatcher.UIThread.Post(InvalidateTerminal);
            }
        }
        _runGlyphs.Clear();
        _runCharCount = 0;
        _runStyle = -1;
    }

    /// <summary>布局控件并把网格 reflow 到最终布局尺寸。</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        Size result = base.ArrangeOverride(finalSize);

        // 叠加层铺满整个控件:它内部再套与正文相同的平移,坐标系因此完全一致。
        // 手工挂在 VisualChildren 上的子元素不参与默认的测量/排布,必须自己走这两步,
        // 否则它拿不到 Bounds、渲染器直接跳过 —— 表现为光标彻底消失。
        _overlay.Measure(finalSize);
        _overlay.Arrange(new Rect(finalSize));
        ApplyLayoutSize(finalSize);
        UpdateAlternateBands(finalSize, force: true);
        return result;
    }

    private void RelayoutFromBounds() => ApplyLayoutSize(Bounds.Size);

    /// <summary>
    /// 自愈闸:模拟器网格若与宿主最后下发的尺寸对不上,说明有东西绕过布局改了几何。
    /// 此时按当前布局重新下发一次网格,顺带把新尺寸通知 PTY。
    /// <para>
    /// 为什么需要:<see cref="ApplyLayoutSize" /> 只在 arrange 时跑,而 arrange 只在布局失效时发生。
    /// 网格被悄悄改小后控件尺寸并没变,于是没有任何 arrange 会来纠正 —— 用户看到的就是
    /// 「打开 screen 后可选中的区域变小,切一次标签才恢复」(issue #253:切标签重挂控件才触发了 arrange)。
    /// 这里每次输出更新做两次整型比较,代价可忽略,却让这一类「悄悄分家」自己收敛。
    /// </para>
    /// <para>
    /// <c>_appliedColumns == 0</c> 表示还没拿到真实布局(单测里的裸控件即如此),此时不介入,
    /// 免得在退化尺寸上空转。
    /// </para>
    /// </summary>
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

    private void ApplyLayoutSize(Size size)
    {
        if (CellWidthForTest <= 0 || CellHeightForTest <= 0)
        {
            return;
        }
        // 用户内边距在四边各扣一份(右侧再叠加滚动条留白带),剩下的才是网格可用区。
        double pad = ContentPadding;
        int cols = (int)(
            (size.Width - pad * 2 - GutterWidth() - RightPadding) / CellWidthForTest
        );
        int rows = (int)((size.Height - pad * 2) / CellHeightForTest);

        // 忽略过早/退化的布局过程(尺寸为零或不足一格)。在这里把网格压缩成
        // 单列,正是过去登录横幅每行只渲染一个字符的元凶:后续每个字符都自动换行。
        // 在真实尺寸到来之前,保持当前(或默认 120x32)网格。
        if (cols < 2 || rows < 2)
        {
            return;
        }
        if (cols == Emulator.Columns && rows == Emulator.Rows)
        {
            // 已经是这个网格了,但仍要记账:自愈闸靠 _applied* 判断"模拟器是否被绕过宿主改过",
            // 首帧若不记账,它会把每次输出都当成分家、反复空跑重排。
            _appliedColumns = cols;
            _appliedRows = rows;
            // 改了字号但行列恰好没变时,像素变了。
            RaisePtySizeChangedIfPixelsMoved();
            return;
        }

        // 本地网格立即 reflow,使拖拽感觉实时,并且也立刻通知 PTY —— 这是主流做法。
        // 本地与远端必须保持同步:早期带防抖的通知让远端的认知(readline 的提示符行数学)
        // 落后许多次 reflow,导致其相对光标移动与擦除落在错误的行上,逐步破坏缓冲内容。
        // 传输层按顺序串行化发送,将突发合并为最新尺寸。
        Emulator.Resize(cols, rows);
        _appliedColumns = cols;
        _appliedRows = rows;
        _scrollOffset = Math.Clamp(_scrollOffset, 0, Emulator.Screen.ScrollbackCount);
        _lastScrollbackCount = Emulator.Screen.ScrollbackCount;
        ClearFolds(); // reflow 会重建行对象,折叠引用失效。
        // reflow 会移动绝对行;陈旧的选区会标记(并复制)错误的文本。
        ClearSelection();
        InvalidateTerminal();
        ScrollChanged?.Invoke();
        RaisePtySizeChanged(cols, rows);
    }

    /// <summary>
    /// 主机流(转义序列)改变了模拟器网格。事件来自 feed 线程,先编组回 UI 线程再接纳。
    /// </summary>
    private void OnHostGeometryChanged(int cols, int rows)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            AdoptHostGeometry(cols, rows);
        }
        else
        {
            Dispatcher.UIThread.Post(() => AdoptHostGeometry(cols, rows));
        }
    }

    /// <summary>
    /// 接纳一次主机端发起的网格改动:把宿主的记账、滚动/折叠/选区状态与新几何对齐,并把新尺寸
    /// 转告 PTY。关键在最后一步 —— 远端若不知道宽度变了,它的换行与光标数学会继续按旧宽度算,
    /// 缓冲区会被一点点写花。
    /// </summary>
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

    // ---- PTY 尺寸 -----------------------------------------------------------

    /// <summary>
    /// 算像素用的显示缩放。只在 UI 线程上刷新,<see cref="CurrentPtySize" /> 读的是这份缓存 ——
    /// 挂流可能发生在别的线程上,而那里不能去碰可视树。
    /// </summary>
    private double _ptyScaling = 1;

    /// <summary>最近一次报出去的尺寸,用来判断「只有像素变了」时要不要再报一次。</summary>
    private PtySize _reportedPtySize;

    /// <summary>当前订阅着 <see cref="TopLevel.ScalingChanged" /> 的那个顶层。</summary>
    private TopLevel? _scalingSource;

    /// <summary>
    /// 给定行列的 PTY 尺寸。像素 = 单元格尺寸(DIP)× 行列 × 显示缩放,即网格本身的物理像素;
    /// 不含内边距、侧栏与滚动条留白 —— 远端拿它除以行列得出单元格尺寸,多算进去的边就成了误差。
    /// </summary>
    private PtySize PtySizeFor(int cols, int rows) =>
        new(
            cols,
            rows,
            (int)Math.Round(cols * CellWidthForTest * _ptyScaling),
            (int)Math.Round(rows * CellHeightForTest * _ptyScaling)
        );

    private double CurrentRenderScaling() =>
        RenderScalingOverrideForTest > 0 ? RenderScalingOverrideForTest : TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private void RaisePtySizeChanged(int cols, int rows)
    {
        _ptyScaling = CurrentRenderScaling();
        _reportedPtySize = PtySizeFor(cols, rows);
        PtySizeChanged?.Invoke(_reportedPtySize);
    }

    /// <summary>
    /// 网格没变、像素变了(改了字号而行列恰好不变、换到缩放不同的显示器)时补报一次。
    /// 还没拿到真实布局(<c>_appliedColumns == 0</c>)时不报:那时的网格是缺省的 120×32。
    /// </summary>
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

    // ---- Rendering ----------------------------------------------------------

    // 本帧的设备像素栅格。整数 DIP 的格子尺寸在 125%/150% 这类分数缩放下不落在整数设备像素上,
    // 相邻格子的背景各自抗锯齿、叠加后凑不回满覆盖,于是每条格线上留下一道浅缝(issue #245)。
    private DevicePixelGrid _pixels = new(0, 0, 1);

    /// <summary>
    /// 刷新本帧的设备像素栅格。原点取「控件在渲染根中的位置 + 正文平移(内边距 + 侧栏)」:
    /// 吸附必须以渲染根的像素格为准,控件本身若停在半个像素上,只按控件内坐标取整照样错位。
    /// </summary>
    private void RefreshPixelGrid()
    {
        var top = TopLevel.GetTopLevel(this);
        double scale = CurrentRenderScaling();
        Point offset = top is null ? default : this.TranslatePoint(default, top) ?? default;
        _pixels = new(offset.X + ContentPadding + GutterWidth(), offset.Y + ContentPadding, scale);
    }

    /// <summary>
    /// 单元格背景矩形(正文坐标系),四边已吸附到设备像素 —— 相邻格子因此严丝合缝。
    /// 字形位置<b>不</b>吸附:那会让字距忽宽忽窄,而背景带宽度浮动 ±1 设备像素肉眼不可见。
    /// </summary>
    private Rect CellRect(int col, int width, double y) =>
        _pixels.Snap(
            new(col * CellWidthForTest, y, CellWidthForTest * width, CellHeightForTest)
        );

    /// <summary>
    /// 视觉 BEL:整个终端上的一次短暂半透明闪烁(§终端 → 视觉闪烁)
    /// </summary>
    /// <param name="context"></param>
    public override void Render(DrawingContext context)
    {
        BodyRenderCountForTest++;
        BackgroundRectCountForTest = 0;
        TerminalScreen screen = Emulator.Screen;
        TerminalPalette palette = Emulator.Palette;
        RefreshPixelGrid();
        context.FillRectangle(DefaultBackgroundBrush(palette.DefaultBackground), new(Bounds.Size));
        int rows = screen.Rows;
        int cols = screen.Columns;

        // 计算本帧「屏幕行 → 绝对缓冲行」映射(_screenToAbs):无折叠时即连续 topAbsolute+sr(与原行为一致),
        // 有折叠时跳过被隐藏的行。侧栏、正文、光标、命中测试全部复用该映射,确保三者对齐。
        BuildScreenRowMap(screen, rows);
        RefreshSelectionMatches(screen);
        List<SelectionSpan> spans = SelectionSpans();

        // 行号/时间侧栏在正文左侧:先画侧栏,再把正文(含光标、选区)整体右移一个侧栏宽度绘制,
        // 这样所有 col*_cellWidth 的坐标计算保持不变,只在命中测试处减去侧栏宽度即可。
        // 用户内边距是整体平移:底色已铺满全控件,平移只挪侧栏与正文,故留白处自然是终端底色。
        double pad = ContentPadding;
        if (GutterEnabled)
        {
            using (context.PushTransform(Matrix.CreateTranslation(pad, pad)))
            {
                RenderGutter(context, screen, palette, rows);
            }
        }
        if (_alternateBands.Count == 0)
        {
            using DrawingContext.PushedState transform = context.PushTransform(Matrix.CreateTranslation(pad + GutterWidth(), pad));
            for (int screenRow = 0; screenRow < rows; screenRow++)
            {
                int absoluteRow = _screenToAbs[screenRow];
                if (absoluteRow < 0)
                {
                    continue;
                }
                TerminalRow line = screen.ViewLine(absoluteRow);
                double y = screenRow * CellHeightForTest;
                RenderLine(context, palette, line, cols, y, absoluteRow, spans);
            }
        }

        // 视觉 BEL:整个终端上的一次短暂半透明闪烁(§终端 → 视觉闪烁)。
        if (_bellFlashUntil > DateTime.UtcNow)
        {
            context.FillRectangle(BellFlashBrush, new(Bounds.Size));
        }

        // 光标与幽灵文本不在这里画,由 _overlay 这个独立可视子元素承担 —— 见 CursorOverlay。
    }

    /// <summary>
    /// 光标 + 幽灵文本 + IME 组字串的叠加层:一个独立的可视子元素,画在正文之上。
    /// </summary>
    /// <remarks>
    /// <b>为什么要单独一层</b>:光标闪烁每 530ms 翻一次相位,而 Avalonia 没有"局部失效"——
    /// 在同一个控件里就意味着为了一个格子重新记录整屏(200×50 = 1 万格的解析色 + 逐行语义扫描
    /// + 全部 GlyphRun)。拆成子元素后,闪烁只失效这一层,正文的绘制记录原样复用。
    /// <para>
    /// 顺序上光标先画、幽灵后画(与拆分前一致):块状光标落在 CursorX 上,幽灵文本正是从 CursorX
    /// 起向右铺,幽灵必须压在光标块之上,否则补全的第一个字符会被光标盖住。两者同层才能保住这个次序,
    /// 所以幽灵一并搬了过来。
    /// </para>
    /// <para>
    /// <b>失效必须成对</b>:本层的内容(光标位置、幽灵剩余)由屏幕状态现算,正文一变它就过期。
    /// 因此正文的每一次失效都要连带失效本层 —— 全走 <see cref="InvalidateTerminal" />,
    /// 不要在本类里直接写 <c>InvalidateVisual()</c>(例外只有闪烁计时器与组字串更新,
    /// 两者都只改本层)。
    /// </para>
    /// <para>
    /// <b>组字期间本层换一套内容</b>:IME 的组字串(未提交的拼音/假名)同样是不进屏幕缓冲的
    /// 纯叠画,于是也住这里。它在时,光标与幽灵都让位 —— 光标移进组字串里(仍是用户配的那种
    /// 长相),幽灵藏起来,因为它按"光标左侧已回显文本"现算,和未提交的组字串叠在一起就是重影。
    /// </para>
    /// </remarks>
    private sealed class CursorOverlay(VelaTerminalControl owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            owner.OverlayRenderCountForTest++;
            if (owner._scrollOffset != 0)
            {
                return; // 回滚查看历史时不画光标/幽灵(与拆分前的可见性条件一致)。
            }
            TerminalScreen screen = owner.Emulator.Screen;
            TerminalPalette palette = owner.Emulator.Palette;

            // 与正文同一套平移,使 col*_cellWidth 的坐标计算保持不变。
            using (context.PushTransform(
                       Matrix.CreateTranslation(owner.ContentPadding + owner.GutterWidth(), owner.ContentPadding)))
            {
                if (owner._preeditRuns is { Length: > 0 })
                {
                    // 组字期间块状光标与幽灵都让位:前者落在组字串底下,只会把第一个拼音字母涂没;
                    // 后者是按"光标左侧已回显文本"现算的,与尚未提交的组字串叠在一起就是重影。
                    // 光标的职责改由组字插入符承担(见 RenderPreedit)。
                    owner.RenderPreedit(context, screen, palette, screen.Columns);
                }
                else
                {
                    owner.RenderCursor(context, screen, palette);
                    owner.RenderGhostText(context, screen, palette, screen.Columns);
                }
            }
        }
    }

    /// <summary>
    /// 在光标处以约 40% 透明度的前景色绘制幽灵文本,裁剪到当前行行尾。
    /// 只在未回滚(_scrollOffset==0)时绘制,与光标同一可见性条件。
    /// </summary>
    private void RenderGhostText(
        DrawingContext context,
        TerminalScreen screen,
        TerminalPalette palette,
        int cols
    )
    {
        // 剩余部分按真实光标现切(而非宿主逐键推送),与已回显文本同源于本帧光标,恒不失步。
        string? ghost = CurrentGhostRemainder();
        if (string.IsNullOrEmpty(ghost) || screen.CursorX >= cols)
        {
            return;
        }
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            return;
        }
        double x = screen.CursorX * CellWidthForTest;
        double y = screenRow * CellHeightForTest;

        // 幽灵可见期间光标闪烁每 ~530ms 重绘一帧;FormattedText 塑形较贵,
        // 按 (文本, 颜色) 缓存,仅在幽灵内容/主题/字体度量变化时重建。
        Rgba fg = palette.DefaultForeground with { A = 0x66 };
        if (_ghostFormatted is null || _ghostFormattedText != ghost || _ghostFormattedColor != fg.Packed)
        {
            _ghostFormatted = new(
                ghost,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily),
                FontSize,
                BrushFor(fg)
            );
            _ghostFormattedText = ghost;
            _ghostFormattedColor = fg.Packed;
        }
        using (
            context.PushClip(
                new Rect(x, y, (cols - screen.CursorX) * CellWidthForTest, CellHeightForTest)
            )
        )
        {
            context.DrawText(_ghostFormatted, new(x, y + _glyphYOffset));
        }
    }

    private FormattedText? _ghostFormatted;
    private string? _ghostFormattedText;
    private uint _ghostFormattedColor;

    /// <summary>
    /// 在光标处绘制输入法尚未提交的组字串:逐字形按终端列网格摆放(与提交后的回显同一套度量,
    /// 因此上屏那一刻不会横向跳位),下方一条下划线标出"这段还没定",插入点处一根竖插入符
    /// 代替此时不画的块状光标。只在未回滚时绘制,与光标同一可见性条件。
    /// </summary>
    private void RenderPreedit(
        DrawingContext context,
        TerminalScreen screen,
        TerminalPalette palette,
        int cols
    )
    {
        if (_preeditRuns is not { Length: > 0 } runs || screen.CursorX >= cols)
        {
            return;
        }
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            return;
        }
        double x = screen.CursorX * CellWidthForTest;
        double y = screenRow * CellHeightForTest;
        // 行尾放不下的部分裁掉(与幽灵同样的处理)。组字串只有几个字母,极少撞到行尾。
        int visibleCols = Math.Min(_preeditColumns, cols - screen.CursorX);

        // 组字期间光标闪烁每 ~530ms 重绘一帧本层;逐字形塑形按前景色缓存,
        // 只在组字内容 / 主题 / 字体度量变化时重建。
        Rgba fg = palette.DefaultForeground;
        if (_preeditGlyphs is null || _preeditGlyphColor != fg.Packed)
        {
            var typeface = new Typeface(FontFamily);
            ImmutableSolidColorBrush brush = BrushFor(fg);
            var glyphs = new FormattedText[runs.Length];
            for (int i = 0; i < runs.Length; i++)
            {
                glyphs[i] = new(
                    runs[i].Text,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    FontSize,
                    brush
                );
            }
            _preeditGlyphs = glyphs;
            _preeditGlyphColor = fg.Packed;
        }

        using (
            context.PushClip(
                new Rect(x, y, (cols - screen.CursorX) * CellWidthForTest, CellHeightForTest)
            )
        )
        {
            // 组字底不透明(不走 DefaultBackgroundBrush 的整屏不透明度):本层压在正文之上,
            // 行中改词时光标右侧还留着旧文字,让它透出来就是一片重影。半透明终端下这几格会比周围
            // 实一点,但组字只持续一瞬,读不清才是真问题。语义上它等同于"这几格有显式背景色",
            // 正文里那样的格子同样是照 BrushFor 不透明地填。
            context.FillRectangle(
                BrushFor(palette.DefaultBackground),
                CellRect(screen.CursorX, Math.Max(1, visibleCols), y)
            );
            for (int i = 0; i < runs.Length; i++)
            {
                context.DrawText(
                    _preeditGlyphs[i],
                    new(x + runs[i].Column * CellWidthForTest, y + _glyphYOffset)
                );
            }
            // 下划线 = "这段还没提交":这是各家编辑器与 Windows 终端一致的组字标记,
            // 取前景色(而非光标色)—— 它属于文字,不属于光标。
            context.FillRectangle(
                BrushFor(fg),
                _pixels.Snap(
                    new(
                        x,
                        y + CellHeightForTest - 2,
                        Math.Max(1, visibleCols) * CellWidthForTest,
                        2
                    )
                )
            );

            // 光标移进组字串里,停在输入法报的插入点上(IMM32 的 GCS_CURSORPOS),
            // 长相仍是用户配的那一种 —— 见 DrawCursorShape。程序自己隐了光标(DECTCEM)就不画。
            if (!Emulator.Modes.CursorVisible || screen.CursorX + PreeditCaretColumnForTest >= cols)
            {
                return;
            }
            double caretX = x + PreeditCaretColumnForTest * CellWidthForTest;
            bool block = DrawCursorShape(
                context,
                CellRect(screen.CursorX + PreeditCaretColumnForTest, 1, y),
                palette.CursorColor
            );
            if (!block)
            {
                return;
            }
            // 块状光标压住的那个组字字符用背景色重绘,否则正在敲的这个字母被涂没。
            foreach ((string text, int column) in runs)
            {
                if (column == PreeditCaretColumnForTest)
                {
                    context.DrawText(
                        new FormattedText(
                            text,
                            CultureInfo.CurrentCulture,
                            FlowDirection.LeftToRight,
                            new Typeface(FontFamily),
                            FontSize,
                            BrushFor(palette.DefaultBackground)
                        ),
                        new(caretX, y + _glyphYOffset)
                    );
                    break;
                }
            }
        }
    }

    // ---- Line gutter(时间/行号/折叠侧栏,WindTerm 式) ---------------------

    private const string GutterTimeFormat = "HH:mm:ss.fff";
    private const string GutterTimeFormatSeconds = "HH:mm:ss";

    /// <summary>当前侧栏几何(各部件宽度/偏移/命中区间,见 <see cref="GutterLayout" />)。按当前单元格宽与开关计算。</summary>
    /// <remarks>
    /// 命令标记列没有对应的开关,由「对端装没装 shell 集成」自动决定(<see cref="TerminalEmulator.HasPromptMarks" />)——
    /// 没装的会话它一个像素都不占,装了的会话整段一直在,不随滚动位置抖动。
    /// </remarks>
    private GutterLayout Gutter =>
        new(CellWidthForTest, ShowLineTimestamp, ShowLineNumber, ShowFoldMarker, GutterBlank, Emulator.HasPromptMarks, ShowLineTimestampMillis, ShowFoldGuideLine);

    /// <summary>任一侧栏部件开启即绘制侧栏。</summary>
    private bool GutterEnabled => Gutter.Enabled;

    /// <summary>侧栏总像素宽度(全部部件关时为 0)。</summary>
    private double GutterWidth() => Gutter.TotalWidth;

    // ---- 测试专用只读探针(headless UI 测试用,见 GutterFoldUiTests)----------
    internal int FoldCountForTest => _foldModel.Count;
    internal double CellWidthForTest { get; private set; } = 8;
    internal double CellHeightForTest { get; private set; } = 16;
    internal GutterLayout GutterForTest => Gutter;

    /// <summary>
    /// 测试用的 <c>RenderScaling</c> 覆盖(&gt;0 生效)。headless 平台的窗口恒为 1.0 缩放,
    /// 而"方块网格"只在分数缩放下出现,故只能由测试注入(见 TerminalSeamSnapUiTests)。
    /// </summary>
    internal double RenderScalingOverrideForTest { get; set; }

    /// <summary>
    /// 测试钩子(唯一一个会写状态的):绕过宿主直接改模拟器网格,<b>不</b>更新 <c>_applied*</c> 记账 ——
    /// 也就是造出「有东西改了几何却没通知任何人」的分家状态,用来验证 <see cref="ReconcileGridWithLayout" />
    /// 的自愈闸(issue #253)。生产代码一律走 <see cref="Resize" /> 或 <see cref="AdoptHostGeometry" />。
    /// </summary>
    internal void DesyncGridForTest(int cols, int rows) => Emulator.Resize(cols, rows);

    /// <summary>
    /// 按当前设备像素栅格算出某个单元格的背景矩形(坐标系与正文绘制一致:已减去内边距与侧栏平移)。
    /// 与 <see cref="RenderLine" /> 走同一个 <see cref="CellRect" />,测试因此锁住的是真实绘制路径。
    /// </summary>
    internal Rect CellRectForTest(int col, int screenRow, int width = 1)
    {
        RefreshPixelGrid();
        return CellRect(col, width, screenRow * CellHeightForTest);
    }

    /// <summary>
    /// 该行是否显示侧栏(行号/时间戳),并计入折叠导引线的下端。
    /// </summary>
    /// <remarks>
    /// 两条规矩:
    /// · 有真实内容的行一律显示 —— 满屏重绘型程序(vim 等)光标下方也有内容,不能按光标位置砍掉。
    /// · 只有时间戳、没有内容的空行,仅在光标位置及之上显示。换行会给经过的行盖上时间戳(哪怕
    ///   没写入任何字符,见 LineTimestampTests),重绘型 shell 又常把提示符下方来回涂改;若不设
    ///   这道界,时间线会一直拖到提示符下方的空白区,折叠导引线随之画过光标把光标盖住
    ///   (PowerShell + oh-my-posh + PSReadLine 的历史列表撤销后)。
    /// internal 供测试直接验证这条判定,不必去驱动整个渲染。
    /// </remarks>
    internal static bool ShowsGutterFor(TerminalRow line, int absoluteRow, int cursorAbsoluteRow) =>
        line.LastNonBlank() >= 0 || (line.Timestamp is not null && absoluteRow <= cursorAbsoluteRow);

    /// <summary>
    /// 侧栏文本的缓存取用:命中直接复用已塑形的 <see cref="FormattedText" />。
    /// 画刷实例变化(主题切换/画刷缓存重建)时整体失效;字体/字号变化时随
    /// <c>_glyphCache</c> 一起清空。上限防长会话滚动把历史行号无界积累。
    /// </summary>
    /// <remarks>
    /// 取 span 而非 string:调用方在栈上拼好 "[HH:mm:ss.fff] " / 右对齐行号,命中缓存时
    /// (滚动稳定期几乎恒命中)连缓存键都不必物化。只有 miss 才 <c>ToString()</c> 建键。
    /// </remarks>
    private FormattedText GutterText(ReadOnlySpan<char> text, Typeface typeface, ImmutableSolidColorBrush brush)
    {
        if (!ReferenceEquals(_gutterTextCacheBrush, brush))
        {
            _gutterTextCache.Clear();
            _gutterTextCacheBrush = brush;
        }
        if (_gutterTextCacheBySpan.TryGetValue(text, out FormattedText? cached))
        {
            return cached;
        }
        if (_gutterTextCache.Count > 512)
        {
            _gutterTextCache.Clear();
        }
        string key = new(text);
        var formatted = new FormattedText(
            key, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, FontSize, brush);
        _gutterTextCache[key] = formatted;
        return formatted;
    }

    /// <summary>
    /// 把行时间戳写成 <c>"[HH:mm:ss.fff] "</c>(毫秒开)或 <c>"[HH:mm:ss] "</c>(毫秒关),
    /// 返回 <paramref name="buffer" /> 中写好的那一段。
    /// 缓冲至少需要 <c>GutterTimeFormat.Length + 3</c> 个字符(毫秒格式最长,秒级一定装得下)。
    /// </summary>
    /// <remarks>
    /// 这些文本只是 <see cref="GutterText" /> 的缓存键,却在每个可见行、每一帧上重算
    /// (光标闪烁也会重绘)。写进调用方的栈缓冲,把原先每行 2 个中间 string 降为零。
    /// internal 是为了让 <c>GutterTextFormattingTests</c> 直接锁住与原 <c>PadLeft</c> 写法的逐字等价。
    /// </remarks>
    internal static ReadOnlySpan<char> FormatGutterTimestamp(DateTime timestamp, Span<char> buffer, bool showMillis)
    {
        buffer[0] = '[';
        string format = showMillis ? GutterTimeFormat : GutterTimeFormatSeconds;
        timestamp.TryFormat(buffer[1..], out int length, format, CultureInfo.InvariantCulture);
        buffer[++length] = ']';
        buffer[++length] = ' ';
        return buffer[..++length];
    }

    /// <summary>
    /// 把绝对缓冲行号写成右对齐到 <see cref="GutterLayout.NumberDigits" /> 位、尾随一个空格的形式
    /// (与原先的 <c>(row + 1).ToString().PadLeft(NumberDigits) + " "</c> 逐字等价),
    /// 返回 <paramref name="buffer" /> 中写好的那一段。位数超出时不截断,自然变宽。
    /// </summary>
    /// <inheritdoc cref="FormatGutterTimestamp" path="/remarks" />
    internal static ReadOnlySpan<char> FormatGutterLineNumber(int absoluteRow, Span<char> buffer)
    {
        buffer.Fill(' '); // 缓冲跨行复用,先抹掉上一行的残留。
        (absoluteRow + 1).TryFormat(buffer, out int digits, provider: CultureInfo.InvariantCulture);
        int width = Math.Max(digits, GutterLayout.NumberDigits);
        if (digits < width)
        {
            // TryFormat 从头写起,右移到该宽度的末尾;CopyTo 是 memmove 语义,区间重叠安全。
            buffer[..digits].CopyTo(buffer[(width - digits)..]);
            buffer[..(width - digits)].Fill(' ');
        }
        buffer[width] = ' ';
        return buffer[..(width + 1)];
    }

    private void RenderGutter(DrawingContext context, TerminalScreen screen, TerminalPalette palette, int rows)
    {
        // 侧栏底色刻意保持与终端背景一致(不再叠色):正文区域整体右移,侧栏落在开头那次全局底色填充上,
        // 因此无需单独填底 —— 空白处与终端浑然一体(WindTerm 观感),仅靠暗色文本/分隔线区分。
        Rgba dim = Blend(palette.DefaultForeground, palette.DefaultBackground, 0.45);
        ImmutableSolidColorBrush dimBrush = BrushFor(dim);
        var typeface = new Typeface(FontFamily);
        double numberLeft = Gutter.NumberLeft;
        int lastContentRow = -1; // 最后一行有内容的屏幕行:分隔线/折叠线只画到这里,空屏不画侧栏。
        int cursorAbsoluteRow = screen.ScrollbackCount + screen.CursorY;

        // 时间戳/行号的栈缓冲在循环外开一次(stackalloc 不随迭代释放,CA2014):
        // 逐行复用即可,内容每行现写。
        Span<char> stampBuffer = stackalloc char[GutterTimeFormat.Length + 3];
        Span<char> numberBuffer = stackalloc char[GutterLayout.NumberDigits + 16];
        for (int screenRow = 0; screenRow < rows; screenRow++)
        {
            int absoluteRow = _screenToAbs[screenRow];
            if (absoluteRow < 0)
            {
                continue;
            }
            if (!ShowsGutterFor(screen.ViewLine(absoluteRow), absoluteRow, cursorAbsoluteRow))
            {
                continue;
            }
            TerminalRow line = screen.ViewLine(absoluteRow);
            lastContentRow = screenRow;
            double y = screenRow * CellHeightForTest + _glyphYOffset;
            // 时间戳与行号都在栈上拼:两者原先各拼 2~3 个中间 string,而它们只是缓存键 ——
            // 每个可见行、每一帧(光标闪烁也算)白扔一轮。栈缓冲足够容下最长形态。
            if (ShowLineTimestamp && line.Timestamp is { } ts)
            {
                context.DrawText(GutterText(FormatGutterTimestamp(ts, stampBuffer, ShowLineTimestampMillis), typeface, dimBrush), new Point(0, y));
            }
            if (ShowLineNumber)
            {
                context.DrawText(
                    GutterText(FormatGutterLineNumber(absoluteRow, numberBuffer), typeface, dimBrush),
                    new Point(numberLeft, y));
            }
        }
        if (lastContentRow < 0)
        {
            return; // 空屏:不画分隔线/折叠列,侧栏完全隐形。
        }
        double contentBottom = (lastContentRow + 1) * CellHeightForTest;
        if (Emulator.HasPromptMarks)
        {
            RenderCommandMarks(context, screen, palette, rows, dim);
        }
        // 唯一的竖线由折叠列绘制;线与折叠方框各有开关,任一开着就画这一列。
        if (ShowFoldMarker || ShowFoldGuideLine)
        {
            RenderFoldColumn(context, screen, palette, rows, dim, contentBottom);
        }
    }

    /// <summary>
    /// 命令标记列:每条 OSC 133 提示符行画一个指向正文的小三角,失败的命令标红。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与折叠列同样用<b>矢量线条</b>绘制而非字体字形:任何字体 / 字号 / DPI 下形状一致、边缘锐利,
    /// 也不必担心用户的等宽字体缺这个字符。
    /// </para>
    /// <para>
    /// <b>只有三种状态,刻意不做更细。</b>失败(退出码非 0)标红是这一列的全部价值 ——
    /// 滚一屏日志一眼就能找到炸掉的那条;成功与「还在跑 / 对端没报退出码」都用暗色,
    /// 因为把"没报"单独配一种颜色只会让人以为出了什么事。
    /// </para>
    /// </remarks>
    private void RenderCommandMarks(
        DrawingContext context,
        TerminalScreen screen,
        TerminalPalette palette,
        int rows,
        Rgba dim
    )
    {
        GutterLayout g = Gutter;
        // 三角的水平跨度:留出左右各一点余白,免得贴着行号列。
        double left = Math.Floor(g.CommandMarkLeft + g.CommandMarkWidth * 0.25) + 0.5;
        double right = Math.Floor(g.CommandMarkLeft + g.CommandMarkWidth * 0.75) + 0.5;
        double halfHeight = Math.Max(3, Math.Floor(CellHeightForTest * 0.28));

        for (int screenRow = 0; screenRow < rows; screenRow++)
        {
            int absoluteRow = _screenToAbs[screenRow];
            if (absoluteRow < 0)
            {
                continue;
            }
            TerminalRow line = screen.ViewLine(absoluteRow);
            if (line.Mark != PromptMark.Prompt)
            {
                continue;
            }
            double cy = Math.Floor(screenRow * CellHeightForTest + CellHeightForTest / 2) + 0.5;
            // 退出码非 0 = 失败 → bright red;成功与「还在跑」一律暗色。
            Rgba tint = line.ExitCode is not null and not 0 ? palette[9] : dim;
            var triangle = new StreamGeometry();
            using (StreamGeometryContext geo = triangle.Open())
            {
                geo.BeginFigure(new Point(left, cy - halfHeight), true);
                geo.LineTo(new Point(right, cy));
                geo.LineTo(new Point(left, cy + halfHeight));
                geo.EndFigure(true);
            }
            context.DrawGeometry(BrushFor(tint), null, triangle);
        }
    }

    /// <summary>
    /// 折叠列(Notepad++ 风格):竖直导引线 + 方框标记 + 底部 └ 转角收尾。
    /// ⊞(方框内 +)= 已折叠区域的锚点,点击展开;⊟(方框内 −)= 悬停在可折叠行,
    /// 点击把上方内容折叠到该行。标记用矢量线条绘制而非字体字形——任何字体/字号/DPI 下
    /// 形状一致且边缘锐利;方框以终端底色填充,天然打断背后的导引线(N++ 的断线观感)。
    /// 交互不变,折叠点击经指针命中 <see cref="GutterLayout" /> 折叠列区域触发。
    /// 导引线(<see cref="ShowFoldGuideLine" />)与方框(<see cref="ShowFoldMarker" />)各画各的,互不依赖。
    /// </summary>
    private void RenderFoldColumn(
        DrawingContext context,
        TerminalScreen screen,
        TerminalPalette palette,
        int rows,
        Rgba dim,
        double contentBottom
    )
    {
        GutterLayout g = Gutter;
        // 像素对齐:1px 笔画的中心必须落在 x.5/y.5 上,否则反锯齿会把它糊成 2px 灰线。
        double cx = Math.Floor(g.FoldLeft + g.FoldWidth / 2) + 0.5;

        if (ShowFoldGuideLine)
        {
            // 导引线通到最后内容行,并以 └ 转角收尾(指向正文,暗示"折叠作用于上方内容")。
            ImmutablePen linePen = PenFor(Blend(dim, palette.DefaultBackground, 0.4));
            double bottomY = Math.Floor(contentBottom - CellHeightForTest / 2) + 0.5;
            context.DrawLine(linePen, new Point(cx, 0), new Point(cx, bottomY));
            context.DrawLine(linePen, new Point(cx, bottomY), new Point(cx + Math.Floor(g.FoldWidth / 2) - 1, bottomY));
        }
        if (!ShowFoldMarker)
        {
            return;
        }

        ImmutablePen markPen = PenFor(dim);
        ImmutableSolidColorBrush boxFill = BrushFor(palette.DefaultBackground);
        int box = g.FoldBoxSize(CellHeightForTest);
        int half = (box - 1) / 2;

        for (int screenRow = 0; screenRow < rows; screenRow++)
        {
            int absoluteRow = _screenToAbs[screenRow];
            if (absoluteRow < 0)
            {
                continue;
            }
            bool anchor = _foldModel.IsAnchor(screen, absoluteRow);
            bool hover = !anchor && absoluteRow == _foldHoverAbs;
            if (!anchor && !hover)
            {
                continue;
            }

            double cy = Math.Floor(screenRow * CellHeightForTest + CellHeightForTest / 2) + 0.5;
            var rect = new Rect(cx - half, cy - half, box - 1, box - 1);

            // 底色填充盖住背后的导引线段,再描方框边。
            context.DrawRectangle(boxFill, markPen, rect);

            // −:两种标记都有的水平笔画;+:锚点(已折叠)再加竖直笔画。
            context.DrawLine(markPen, new Point(rect.Left + 2, cy), new Point(rect.Right - 2, cy));
            if (anchor)
            {
                context.DrawLine(markPen, new Point(cx, rect.Top + 2), new Point(cx, rect.Bottom - 2));
            }
        }
    }

    // ---- Folding(折叠区域)-------------------------------------------------
    // 折叠逻辑抽到 UI 无关的 GutterFoldModel(可单测,见 GutterFoldTests);默认无折叠时渲染/滚动
    // 走连续快路径,零影响。列宽 reflow 会重建行对象使引用失效,由 ClearFolds() 在 resize 时清空。

    private readonly GutterFoldModel _foldModel = new();
    private int[] _screenToAbs = []; // 本帧 screenRow → 绝对缓冲行(-1=空),侧栏/正文/光标/命中测试共用
    private int _foldHoverAbs = -1; // 折叠列上鼠标悬停的绝对行(显示 ▾ 折叠提示),-1=无

    /// <summary>构建本帧屏幕行映射;无折叠走连续快路径,有折叠跳过隐藏行。同时把 _scrollOffset 夹到可见范围。</summary>
    private void BuildScreenRowMap(TerminalScreen screen, int rows)
    {
        if (_screenToAbs.Length != rows)
        {
            _screenToAbs = new int[rows];
        }
        List<int>? visible = _foldModel.VisibleRowsOrNull(screen);
        GutterFoldModel.FillScreenRowMap(
            _screenToAbs,
            visible,
            screen.TotalRows,
            rows,
            ref _scrollOffset
        );
    }

    /// <summary>清空所有折叠(列宽 reflow 会重建行对象使引用失效,resize 时调用)。</summary>
    private void ClearFolds() => _foldModel.Clear();

    /// <summary>
    /// 该绝对行是否可作为折叠交互目标(悬停显示 ▾、点击折叠)。
    /// 只放行"有内容的行"与既有折叠头:最后一行输出之下的空白屏幕行也是合法的活动屏行,
    /// 若不拦截,悬停会在空白区凭空冒出 ▾,误点一下就把上方内容整段折叠——
    /// 看起来就是"终端内容凭空消失"(2026-07-23 实证,用户误点空白区折叠所致)。
    /// 折叠头无条件放行,保证已折叠的区域永远能展开。
    /// </summary>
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

    /// <summary>折叠交互:点击折叠列某屏幕行 —— 折叠头则展开,否则把上方内容折叠到该行(见 <see cref="GutterFoldModel" />)。</summary>
    /// <remarks>
    /// 对端装了 shell 集成(OSC 133)时,折叠<b>按命令块对齐</b>:收起整段输出、把提示符行留在
    /// 屏幕上。没有标记时原样退回既有的 Notepad++ 式「折叠到点击行」—— 没装集成的会话
    /// 一点行为变化都感觉不到。
    /// </remarks>
    private void ToggleFoldAt(int screenRow)
    {
        int abs = AbsoluteForScreenRow(screenRow);
        if (!IsFoldTargetRow(abs))
        {
            return;
        }
        // 已折叠 → 展开。这条必须排在按块折叠之前:折叠头就是提示符行,
        // 否则点第二下会撞上"该区间已有折叠"而一动不动。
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

    /// <summary>
    /// 跳到上(<paramref name="direction" /> = +1)或下(-1)一条 OSC 133 提示符,
    /// 把它滚到视口顶端;那个方向上没有提示符了就原地不动。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>参照点取视口顶行而非光标行。</b>这是个"读历史"的动作:用户正滚在半屏日志里想
    /// 一条条往回翻,而光标在实时屏的最底下 —— 拿光标当参照,每次都会从最后一条重新数起,
    /// 按第二下就跳不动了。
    /// </para>
    /// <para>
    /// 折叠状态下按绝对行算偏移会有几行误差(折叠会缩短可滚动范围),但
    /// <see cref="ScrollOffset" /> 自带夹取,最差也只是落点差几行 —— 为一个导航便利去
    /// 反解折叠映射不值得。
    /// </para>
    /// </remarks>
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

    /// <summary>
    /// 选中 <paramref name="screenRow" /> 所属命令块的<b>输出</b>(点侧栏那个小三角触发);
    /// 该行不属于任何块、或块还没有输出时什么都不做,返回是否真的选中了。
    /// </summary>
    /// <remarks>
    /// 选的是输出而不是整块:提示符和命令本身几乎从不是你想粘走的东西,
    /// 而「把这条命令的输出发给同事 / 喂给 AI」正是命令块最常用的一件事。
    /// 命令块没有 <c>C</c> 标记(对端只发了 A/B,或命令还没回车)时不选 —— 见
    /// <see cref="CommandBlock.HasOutput" />,免得选中一片空气。
    /// </remarks>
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
        // 终点取末行的行尾:选区按 (行, 列) 定界,给足列宽才能把最后一行整行圈进去。
        _selectionCaret = (block.LastRow, Emulator.Screen.Columns);
        _selecting = false;
        _blockSelection = false;
        InvalidateTerminal();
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

    /// <summary>上一次弹出的侧栏菜单。每次右键都新建实例,旧实例必须显式关闭,否则会叠着不消失。</summary>
    private ContextMenu? _gutterMenu;

    /// <summary>
    /// 侧栏右键菜单:点在某条命令块上时先给「复制这条命令」「重跑」,下面是五个部件
    /// (行号/时间戳/分隔线/折叠标记/空白)的可勾选开关。
    /// </summary>
    private void ShowGutterContextMenu(int screenRow)
    {
        _gutterMenu?.Close();
        _gutterMenu = BuildGutterContextMenu(AbsoluteForScreenRow(screenRow));
        _gutterMenu.Open(this);
    }

    /// <summary>构建侧栏右键菜单(不弹出)。internal 供 headless 测试直接检视内容与开关接线,避免打开弹层。</summary>
    /// <param name="absRow">右键落在的绝对行;-1 = 不指向任何行(只给部件开关)。</param>
    internal ContextMenu BuildGutterContextMenu(int absRow = -1)
    {
        GutterMenuLabels labels = GutterMenu;
        var menu = new ContextMenu();
        if (absRow >= 0 && Emulator.HasPromptMarks && CommandBlocks.BlockAt(Emulator.Screen, absRow) is { } block)
        {
            CommandInput? input = CommandBlocks.CommandInputOf(Emulator.Screen, block);
            AddCommandBlockItems(menu, labels, input);
            AddCommandBlockActionItems(menu, block, input);
            menu.Items.Add(new Separator());
        }
        AddGutterMenuItem(menu, labels.LineNumber, ShowLineNumber, v => ShowLineNumber = v);
        AddGutterMenuItem(menu, labels.Timestamp, ShowLineTimestamp, v => ShowLineTimestamp = v);
        AddGutterMenuItem(menu, labels.GuideLine, ShowFoldGuideLine, v => ShowFoldGuideLine = v);
        AddGutterMenuItem(menu, labels.FoldMarker, ShowFoldMarker, v => ShowFoldMarker = v);
        AddGutterMenuItem(menu, labels.Blank, GutterBlank, v => GutterBlank = v);
        return menu;
    }

    /// <summary>
    /// 用 <see cref="MenuItemToggleType.CheckBox" /> 而非在 Header 里拼勾号字符:勾号交给模板
    /// 固定宽度的勾选列渲染,开关时文字不再左右跳,且勾号是矢量图形、跟随主题前景色 —— 拼字符
    /// 时 JB Mono 没有 U+2714,回退字体的字宽与颜色都不受控。与文件浏览器的列开关菜单同款。
    /// </summary>
    private void AddGutterMenuItem(ContextMenu menu, string label, bool on, Action<bool> set)
    {
        var item = new MenuItem
        {
            Header = label,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = on,
            // 各部件可一次性调完,不必每改一个都重新右键。
            StaysOpenOnClick = true
        };
        // 读 item.IsChecked(点击时已由模板翻转)而非取反捕获的 on:菜单不关,同一项可被连点多次。
        item.Click += (_, _) =>
        {
            set(item.IsChecked);
            GutterOptionsChanged?.Invoke(ShowLineTimestamp, ShowLineNumber, ShowFoldMarker, GutterBlank, ShowFoldGuideLine);
        };
        menu.Items.Add(item);
    }

    /// <summary>
    /// 命令块的两项:「复制这条命令」「重跑」。命令切不出来时两项都在、只是灰掉 ——
    /// 让人知道有这回事,也看得出是这一块不行(还在敲、按 Ctrl+C 取消了、老集成脚本不发 B)。
    /// 命令里夹着屏幕上看不见的字(SGR 8 隐藏、控制字符)时两项同样灰掉:多半是输出里伪造的标记,
    /// 用户看见的和要复制 / 重跑的不是同一条(<see cref="CommandInput.CanCopy" />)。
    /// </summary>
    /// <remarks>
    /// 菜单弹出时就把命令文本切好、把「能不能重跑」判定一次:用户点的是他此刻在菜单里看见的那一条。
    /// 点下去时 <see cref="RerunCommandAsync" /> 再核一遍终端状态 —— 菜单开着的这几秒里远端可能已经
    /// 换了状态(另一个窗口粘进去一条命令、定时输出刷了屏)。
    /// </remarks>
    private void AddCommandBlockItems(ContextMenu menu, GutterMenuLabels labels, CommandInput? input)
    {
        var copy = new MenuItem { Header = labels.CopyCommand, IsEnabled = input is { CanCopy: true } };
        copy.Click += (_, _) =>
        {
            if (input is { CanCopy: true })
            {
                _ = CopyCommandAsync(input.Text);
            }
        };
        var rerun = new MenuItem
        {
            Header = labels.RerunCommand,
            IsEnabled = input is { CanRerun: true } && CommandBlocks.IsIdleAtPrompt(Emulator)
        };
        rerun.Click += (_, _) =>
        {
            if (input is not null)
            {
                _ = RerunCommandAsync(input);
            }
        };
        menu.Items.Add(copy);
        menu.Items.Add(rerun);
    }

    /// <summary>
    /// 插件登记的命令块动作(<see cref="CommandBlockActions" />),一项一行;已知失败的块上用 <see cref="CommandBlockMenuAction.FailedTitle" />。
    /// 没有登记时什么都不加。
    /// </summary>
    /// <remarks>
    /// <para>灰掉的几种情形(每一项同一口径):</para>
    /// <list type="bullet">
    /// <item><b>这条命令还在跑</b>(块里有光标且 <see cref="TerminalEmulator.IsCommandRunning" />):输出还没完,
    /// 交出去的是半截,退出码也还没有。</item>
    /// <item><b>命令里夹着看不见的字</b>(<see cref="CommandInput.CanCopy" /> 为 false):多半是输出里伪造的标记,
    /// 与「复制」「重跑」同一条口径。</item>
    /// <item><b>命令切不出来、也没有输出</b>:没有东西可交。命令切不出来(老集成脚本不发 B)但有输出时照样能交,
    /// 只是不带命令。</item>
    /// </list>
    /// <para>快照在菜单弹出时就切好:用户交出去的是他此刻在菜单里点的那一块。</para>
    /// </remarks>
    private void AddCommandBlockActionItems(ContextMenu menu, CommandBlock block, CommandInput? input)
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
            var item = new MenuItem
            {
                Header = block.Failed && !string.IsNullOrWhiteSpace(action.FailedTitle) ? action.FailedTitle : action.Title,
                IsEnabled = snapshot is not null
            };
            string id = action.Id;
            item.Click += (_, _) =>
            {
                if (snapshot is not null)
                {
                    CommandBlockActionInvoked?.Invoke(id, snapshot);
                }
            };
            menu.Items.Add(item);
        }
    }

    /// <summary>把命令文本写进系统剪贴板(「复制这条命令」)。</summary>
    private async Task CopyCommandAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    /// <summary>
    /// 「重跑」:把命令文本连同一次回车发进本终端;没通过检查或用户在确认框里取消时什么都不发,返回 false。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>只在对端停在一条空的新提示符上时才发</b>(<see cref="CommandBlocks.IsIdleAtPrompt" />):
    /// 上一条命令还在跑(没收到 D)、在全屏程序里、命令行上已经敲了半截,都不发 ——
    /// 那时打进去的字会变成别的程序的输入,或者和半截命令拼成一条谁也没想执行过的命令。
    /// 续行没带 B 的多行命令、夹着屏幕上看不见的字的命令也不发(<see cref="CommandInput.CanRerun" />)。
    /// </para>
    /// <para>
    /// <b>多行命令照快捷命令的口径</b>:整段走括号粘贴,shell 收齐了再执行;对端没开括号粘贴时
    /// 每一行都会当场执行(前一行要是 sudo / ssh,后面的行就成了它的输入),先问一句,
    /// 开关沿用「粘贴时确认多行内容」。命令文本里有控制字符的,切出来时就已判为不能重跑。
    /// </para>
    /// </remarks>
    internal async Task<bool> RerunCommandAsync(CommandInput input)
    {
        if (!input.CanRerun || !CommandBlocks.IsIdleAtPrompt(Emulator))
        {
            return false;
        }
        if (
            input.IsMultiline
            && !Emulator.Modes.BracketedPaste
            && ConfirmMultilinePaste
            && CommandRerunConfirmation is { } confirm
        )
        {
            bool approved = await confirm(input.Text);
            // 确认框是模态窗口,关掉后焦点回不到终端(同 PasteAsync 的处理)。
            Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
            // 框开着的时候对端状态可能变了:再核一遍。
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
            WriteKeyInput(Key.Enter, KeyModifiers.None);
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
        string RerunCommand
    );

    /// <summary>本帧「绝对行 → 屏幕行」反查(命中测试/光标定位用),未在可见窗口内返回 -1。</summary>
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

    /// <summary>本帧屏幕行 <paramref name="screenRow" /> 对应的绝对缓冲行(越界/空行返回 -1)。</summary>
    private int AbsoluteForScreenRow(int screenRow) =>
        screenRow >= 0 && screenRow < _screenToAbs.Length ? _screenToAbs[screenRow] : -1;

    /// <summary>按比例 <paramref name="t" /> 在两色间线性插值(0=a,1=b),用于混出侧栏暗色。</summary>
    private static Rgba Blend(Rgba a, Rgba b, double t)
    {
        static byte Lerp(byte x, byte y, double f) => (byte)Math.Round(x + (y - x) * f);
        return new Rgba(0xFF, Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t));
    }

    private void RenderLine(
        DrawingContext context,
        TerminalPalette palette,
        TerminalRow line,
        int cols,
        double y,
        int absoluteRow,
        List<SelectionSpan> spans
    )
    {
        // 备用屏(vim/htop/less 等全屏程序)自带配色且行内容每帧都在变:语义扫描
        // 既无视觉价值又必然缓存 MISS(整行文本为键),是全屏 TUI 卡顿的头号来源,直接跳过。
        // 用户输出规则与内置语义高亮同一条判据、同一张缓存(见 OutputRules 的说明)。
        SemanticKind?[]? semantic = null;
        short[]? userRules = null;
        if (SemanticHighlightingEnabled && !Emulator.IsAlternateScreen)
        {
            ComputeHighlightColumns(line, cols, out semantic, out userRules);
        }
        IReadOnlyList<CompiledOutputRule> userHighlights = OutputRules.Highlights;
        // 本行落在各选区段内的列区间:逐行算一次,格子循环里只做区间比较 ——
        // 多段选区不会把渲染热路径变成 O(格 × 段)。
        int rowSpans = CollectRowSpans(spans, absoluteRow, cols);
        // 本行的搜索命中区间同样逐行取一次:原先每一格都要在字典里 TryGetValue 一遍。
        List<(int start, int end, bool current)>? rowSearchSpans = null;
        _ = _searchHighlights?.TryGetValue(absoluteRow, out rowSearchSpans);
        List<BufferSearchHit>? rowSelectionMatches = null;
        _ = _selectionMatchRows?.TryGetValue(absoluteRow, out rowSelectionMatches);
        // 整行有没有 OSC 8 链接逐行问一次:绝大多数行没有,格子循环里连数组都不必碰。
        bool hasLinks = line.HasLinks;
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
            Rgba fg = palette.Resolve(cell.Foreground, false, bold);
            Rgba bg = palette.Resolve(cell.Background, true, false);
            if (inverse)
            {
                (fg, bg) = (bg, fg);
            }

            // SGR 2 降低文字与实际底色的对比,不改底色;选区和用户高亮仍可覆盖它。
            if ((cell.Flags & CellFlags.Dim) != 0)
            {
                fg = Blend(fg, bg, 0.5);
            }

            // 用户高亮压在单元格自身颜色之上(显式 SGR 也盖),只改规则设了的那几项;
            // 下面的选区 / 搜索底色再压在它上面。颜色只取调色板下标,跟着配色方案走。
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

                // 选区底是不透明的,原本压在终端底上读得清的前景可能正好贴在明度相近的选区底上
                // (Solarized Dark 的 ansi black #073642 落在自家选区上就是这么消失的)。撞上了才推,
                // 而且保色相、只推明度:ls --color / git 的显式配色选中之后仍分得出谁是谁。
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

            // 只对程序留在默认颜色下的文本重新着色,因此显式 SGR 颜色
            // (ls --color、git、提示符)绝不会被覆盖。URL 与 IP 还会加下划线,
            // 表示它们可 Ctrl+ 点击。
            bool semanticUnderline = false;
            if (
                semantic is not null
                && !inverse
                && cell.Foreground.IsDefault
                && semantic[col] is { } kind
            )
            {
                // 用户规则设了前景的格不再套内置配色;URL / IP 的下划线照画 —— 它仍然能 Ctrl+点击。
                if (!userForeground)
                {
                    fg = SemanticColor(palette, kind);
                }
                semanticUnderline = kind is SemanticKind.Url or SemanticKind.IpAddress;
            }

            // OSC 8 显式超链接:远端明说了"这段是链接",不受语义高亮开关约束 ——
            // 那个开关管的是本地猜出来的高亮,而这条是协议事实。下划线无条件画(它是"能点"的
            // 唯一提示),着色仍守与语义高亮同一条规矩:只染程序留在默认前景色下的文本,
            // 绝不覆盖 ls --color / git 显式设的颜色。
            if (hasLinks && line.LinkAt(col) != 0)
            {
                semanticUnderline = true;
                if (!inverse && cell.Foreground.IsDefault && !userForeground)
                {
                    fg = SemanticColor(palette, SemanticKind.Url);
                }
            }
            AppendBackground(context, y, bg, col, width, palette.DefaultBackground);

            // 空白/空格/不可见单元不绘制字形;它只留出一段空隙由下一运行的
            // 步进吸收。制表符与方块元素(U+2500–U+259F)直接按单元格像素边界几何绘制,
            // 消除不同字体、行高与缩放下的接缝;其余内容在主要字体能覆盖时批量并入 GlyphRun,
            // 否则回退到逐单元 FormattedText 绘制(CJK、符号、组合字符)。
            if (cell.Rune != 0 && cell.Rune != ' ' && (cell.Flags & CellFlags.Invisible) == 0)
            {
                bool italic = (cell.Flags & CellFlags.Italic) != 0;
                int style = (bold ? 1 : 0) | (italic ? 2 : 0);
                if (cell.Combining is null && TerminalGeometryGlyphs.IsSupported(cell.Rune))
                {
                    FlushGlyphRun(context, y);
                    FlushBackgroundRun(context, y);
                    TerminalGeometryGlyphs.Draw(
                        context,
                        CellRect(col, width, y),
                        _pixels,
                        cell.Rune,
                        fg,
                        BrushFor
                    );
                }
                else if (
                    !_glyphRunUnsupported
                    && cell.Combining is null
                    && cell.Rune <= 0xFFFF
                    && StyleTypeface(style) is { } gtf
                    && gtf.CharacterToGlyphMap.TryGetGlyph(cell.Rune, out ushort glyphId)
                )
                {
                    AppendGlyph(context, y, style, fg, col, width, glyphId, (char)cell.Rune);
                }
                else
                {
                    // 逐单元 FormattedText 回退(CJK、组合字符、主字体缺字形)是**即时**绘制。
                    // 只调 FlushGlyphRun 不够:批次为空时它直接返回,背景 run 就留到行尾才发,
                    // 结果是背景矩形盖住已经画好的字 —— 整行 CJK 必然触发。显式冲一次背景。
                    FlushGlyphRun(context, y);
                    FlushBackgroundRun(context, y);
                    FormattedText ft = GlyphFor(cell, fg, bold, italic);
                    context.DrawText(ft, new(col * CellWidthForTest, y + _glyphYOffset));
                }
            }
            if (
                (cell.Flags & (CellFlags.Underline | CellFlags.DoubleUnderline)) != 0
                || semanticUnderline
            )
            {
                // 下划线/删除线是**即时**绘制,不像字形那样攒批;后发的背景矩形会把它盖掉,
                // 所以画之前必须先把待发的背景 run 冲出去(见 FlushBackgroundRun 的不变量说明)。
                FlushBackgroundRun(context, y);
                double uy = y + CellHeightForTest - 1.5;
                context.DrawLine(
                    PenFor(fg),
                    new(col * CellWidthForTest, uy),
                    new((col + width) * CellWidthForTest, uy)
                );
            }
            if ((cell.Flags & CellFlags.Strikethrough) != 0)
            {
                FlushBackgroundRun(context, y);
                double sy = y + CellHeightForTest / 2;
                context.DrawLine(
                    PenFor(fg),
                    new(col * CellWidthForTest, sy),
                    new((col + width) * CellWidthForTest, sy)
                );
            }
            col += width;
        }

        // 把本行中仍被批量缓存的剩余字形全部发出(运行从不跨越行边界)。
        // FlushGlyphRun 会先冲背景 run,所以行尾的最后一段背景也在这里落地。
        FlushGlyphRun(context, y);
        FlushBackgroundRun(context, y);
    }

    /// <summary>
    /// 为一行构建逐列的高亮映射:重建行文本(把每个字符映射回其源列,使宽字符对齐),
    /// 对其进行匹配(内置语义 + 用户规则,按行文本缓存),并标记每个区间覆盖的列。
    /// 某一样一处都没命中时那一样给 null。
    /// </summary>
    /// <param name="line">要画的行。</param>
    /// <param name="cols">屏幕列数。</param>
    /// <param name="semantic">内置语义的逐列类别。</param>
    /// <param name="user">用户规则的逐列下标(0 = 无,否则 <c>OutputRules.Highlights</c> 下标 + 1)。</param>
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

            // 缓冲不足时扩容重试同一格。单元格最多贡献 2(代理对)+ 组合标记长度个字符,
            // 上界无法预先精确算出,故按"写失败即翻倍"处理。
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

        // 复用成员缓冲(按需扩容):调用方只在渲染完当前行前读取,下一行覆写安全。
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
            // 命中按规则顺序收集,逐列先到先得 = 表里排前面的规则赢。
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

    /// <remarks>
    /// 查表走 span 备用查找:命中时(可见行帧间基本不变,这是绝大多数情况)一个字符串都不分配。
    /// 只有 miss 才 <c>ToString()</c> 建缓存键 —— 从"每行每帧一个 string"降到"每行内容变化一次"。
    /// 用户规则跟着内置语义一起只在 miss 时跑,这正是「别拖慢逐格渲染」的那一半:规则再多,
    /// 帧间不变的行一条都不跑(另一半是线性时间引擎,见 <c>OutputRuleCompiler</c>)。
    /// </remarks>
    private LineHighlights HighlightsFor(ReadOnlySpan<char> text)
    {
        if (_semanticSpanCacheBySpan.TryGetValue(text, out LineHighlights? cached))
        {
            return cached;
        }

        // 限制缓存大小;终端输出行的变化极多,因此增长时直接重置即可。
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
        // 超时的那一行不缓存:超时按墙钟算,GC 暂停或线程被抢走都会让一次本来很快的匹配超时;
        // 缓存下来等于这一行的高亮永久消失(规则集不变就再也不会重算),下一帧重试通常就好了。
        if (complete)
        {
            _semanticSpanCache[new(text)] = matches;
        }
        HighlightMissCountForTest++;
        return matches;
    }

    /// <summary>测试用:高亮缓存 miss(真的跑了一遍正则)的次数。</summary>
    internal int HighlightMissCountForTest { get; private set; }

    /// <summary>测试用:某一可见行某一列的用户高亮样式(按渲染同一条路径算);没有时为 null。</summary>
    internal OutputHighlightStyle? UserHighlightAtForTest(int screenRow, int col)
    {
        TerminalRow line = Emulator.Screen.ActiveLine(screenRow);
        ComputeHighlightColumns(line, Emulator.Columns, out _, out short[]? user);
        return user is not null && col < user.Length && user[col] > 0
            ? OutputRules.Highlights[user[col] - 1].Style
            : null;
    }

    /// <summary>将语义类别映射到可主题化的 ANSI 颜色(遵循当前 .pen 调色板)。</summary>
    private static Rgba SemanticColor(TerminalPalette palette, SemanticKind kind) =>
        kind switch
        {
            SemanticKind.Error => palette[9], // bright red
            SemanticKind.Warning => palette[11], // bright yellow
            SemanticKind.Success => palette[10], // bright green
            SemanticKind.Url => palette[12], // bright blue
            SemanticKind.IpAddress => palette[14], // bright cyan
            SemanticKind.Option => palette[13], // bright magenta
            SemanticKind.Number => palette[6], // cyan
            _ => palette.DefaultForeground,
        };

    private void RenderCursor(
        DrawingContext context,
        TerminalScreen screen,
        TerminalPalette palette
    )
    {
        if (!Emulator.Modes.CursorVisible)
        {
            return;
        }
        int cursorAbsolute = screen.TotalRows - screen.Rows + screen.CursorY;
        int screenRow = ScreenRowForAbsolute(cursorAbsolute);
        if (screenRow < 0)
        {
            return;
        }
        double x = screen.CursorX * CellWidthForTest;
        double y = screenRow * CellHeightForTest;
        // 光标块与格子背景共用吸附后的矩形,否则分数缩放下它会比背景带错开半个像素。
        Rect rect = CellRect(screen.CursorX, 1, y);
        if (!DrawCursorShape(context, rect, palette.CursorColor))
        {
            return;
        }
        // 块状光标压住的字形用背景色重绘一遍以增强对比。
        TerminalCell cell = screen.GetCell(screen.CursorX, screen.CursorY);
        if (cell.Rune != 0)
        {
            if (cell.Combining is null && TerminalGeometryGlyphs.IsSupported(cell.Rune))
            {
                TerminalGeometryGlyphs.Draw(context, rect, _pixels, cell.Rune, palette.DefaultBackground, BrushFor);
            }
            else
            {
                FormattedText ft = GlyphFor(cell, palette.DefaultBackground, false, false);
                context.DrawText(ft, new(x, y + _glyphYOffset));
            }
        }
    }

    /// <summary>
    /// 按当前 <see cref="CursorStyle" />(与聚焦/闪烁相位)在 <paramref name="rect" /> 处画一次光标。
    /// 返回 true 表示画的是<b>实心块</b>,调用方应把压在它下面的字形用背景色重绘一遍。
    /// </summary>
    /// <remarks>
    /// 正文与 IME 组字串共用本方法:组字期间光标只是移进了组字串里,不该换一种长相 ——
    /// 用户配的是块就仍是块,配了不闪就仍不闪。
    /// </remarks>
    private bool DrawCursorShape(
        DrawingContext context,
        Rect rect,
        Rgba cursorColor
    )
    {
        // 闪烁相位:"熄灭"的那半周期直接跳过绘制(仅聚焦时;未聚焦态从不闪烁)。
        if (_hasFocus && (CursorBlink || Emulator.Modes.CursorBlink) && !_cursorBlinkVisible)
        {
            return false;
        }

        if (!_hasFocus && CursorStyle is not ("bar" or "underline"))
        {
            // 未聚焦的块状光标画空心轮廓,使光标位置保持可见且不遮挡文字。
            context.DrawRectangle(PenFor(cursorColor), rect);
            return false;
        }

        Rgba color = _hasFocus
            ? cursorColor
            : new((byte)((cursorColor.A * 115 + 127) / 255), cursorColor.R, cursorColor.G, cursorColor.B);
        ImmutableSolidColorBrush cursorBrush = BrushFor(color);
        switch (CursorStyle)
        {
            case "bar":
                context.FillRectangle(
                    cursorBrush,
                    _pixels.Snap(rect.WithWidth(Math.Max(1.5, CellWidthForTest * 0.15)))
                );
                return false;
            case "underline":
                context.FillRectangle(
                    cursorBrush,
                    _pixels.Snap(new(rect.X, rect.Bottom - 2, rect.Width, 2))
                );
                return false;
            default: // block
                context.FillRectangle(cursorBrush, rect);
                return true;
        }
    }

    // ---- Selection ----------------------------------------------------------

    private ((int Row, int Col) Start, (int Row, int Col) End)? NormalizedSelection() =>
        _selectionAnchor is { } a && _selectionCaret is { } c
            ? TerminalSelectionMath.Normalize(a, c, _blockSelection)
            : null;

    /// <summary>进行中(或最近一次)那段选区是否为 Alt+拖拽的矩形块选(测试与宿主诊断用)。</summary>
    public bool IsBlockSelection => _blockSelection && NormalizedSelection() is not null;

    /// <summary>进行中(或最近一次)拖拽出的那一段选区;没有锚点时为 null。</summary>
    private SelectionSpan? LiveSelection() =>
        _selectionAnchor is { } a && _selectionCaret is { } c
            ? SelectionSpan.FromDrag(a, c, _blockSelection)
            : null;

    /// <summary>
    /// 当前所有<b>非空</b>选区段(已定稿的附加段 + 进行中那段),按文档顺序(行、列)排好。
    /// 返回的是复用的缓冲列表:调用方用完即弃,下一次调用会就地重建它。
    /// </summary>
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
        // 复制出来的文本必须自上而下读,与用户选取各段的先后无关。
        _spanBuffer.Sort(static (x, y) =>
            x.Start.Row != y.Start.Row ? x.Start.Row - y.Start.Row : x.Start.Col - y.Start.Col);
        return _spanBuffer;
    }

    /// <summary>把进行中那段定稿进附加段列表(空段丢弃),之后锚点可以另起一段。</summary>
    private void CommitLiveSelection()
    {
        if (LiveSelection() is { IsEmpty: false } live)
        {
            _extraSelections.Add(live);
        }
    }

    /// <summary>
    /// 是否存在选区(含"单击不拖"的空段)。Ctrl+C 的复制闸门只看有没有锚点 ——
    /// 与多段选区之前的行为保持一致,不在这里顺手改语义。
    /// </summary>
    private bool HasSelectionAnchor =>
        _extraSelections.Count > 0 || NormalizedSelection() is not null;

    /// <summary>把各选区段在某一绝对行上的列区间收进 _rowSpanBuffer,返回收到的段数。</summary>
    private int CollectRowSpans(List<SelectionSpan> spans, int absoluteRow, int columns)
    {
        int count = 0;
        foreach (SelectionSpan span in spans)
        {
            (int from, int to) = TerminalSelectionMath.RowSpan(
                (span.Start, span.End),
                span.Block,
                absoluteRow,
                columns
            );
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

    /// <summary>列 <paramref name="col" /> 是否落在本行任一选中区间内。</summary>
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

    /// <summary>搜索整个缓冲区(回滚区 + 屏幕),不区分大小写(规范 §5.3)。</summary>
    public IReadOnlyList<BufferSearchHit> SearchBuffer(string query) =>
        BufferSearch.FindAll(Emulator.Screen, query);

    /// <summary>按逻辑行(支持自动换行跨行、大小写、整词与正则)搜索整个缓冲区。</summary>
    public BufferSearchResult SearchBuffer(string query, BufferSearchOptions options) =>
        BufferSearch.FindMatches(Emulator.Screen, query, options);

    /// <summary>
    /// 提取当前终端选区用于 Ctrl+F 搜索框预填:仅当存在非空单行选区(不含硬换行且 ≤256 字符)时返回。
    /// </summary>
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

    /// <summary>
    /// 导出整个缓冲区(scrollback + 当前屏幕)为纯文本:逐逻辑行去尾空格,
    /// 末尾的空白行不输出(“保存输出到文件”,§12.4)。
    /// </summary>
    /// <remarks>
    /// 与复制选区同一规矩(#517):自动换行折出来的物理行与下一行同属一条逻辑行,导出时接着拼。
    /// </remarks>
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
                // 逻辑行还没完:折行处的空格是行中间的内容,不去。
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

    /// <summary>
    /// 把所有搜索命中(琥珀色)绘制出来,当前命中项用强调色。行为绝对缓冲行,
    /// 因此高亮在滚动时始终跟随。
    /// </summary>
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

    /// <summary>
    /// 把所有逻辑搜索命中(琥珀色)绘制出来,当前命中项(含跨折行的全部段)用强调色。
    /// </summary>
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

    /// <summary>移除所有搜索命中高亮并重新绘制。</summary>
    public void ClearSearchHighlights()
    {
        if (_searchHighlights is null)
        {
            return;
        }
        _searchHighlights = null;
        InvalidateTerminal();
    }

    /// <summary>
    /// 将搜索命中滚动到可见区域(大致居中)并选中它,
    /// 使既有选区高亮标记出匹配位置。
    /// </summary>
    public void ShowHit(BufferSearchHit hit) =>
        ShowMatch(new BufferSearchMatch([hit]), scrollIfVisible: true);

    /// <summary>
    /// 显示一处逻辑搜索命中:若命中藏在已折叠块内自动展开;
    /// 命中已完整落在当前视口内且 <paramref name="scrollIfVisible" /> 为 <see langword="false" /> 时保持视口稳定不乱滚,
    /// 否则滚动至大致居中并跨段选中该命中。
    /// </summary>
    public void ShowMatch(BufferSearchMatch match, bool scrollIfVisible = false)
    {
        ArgumentNullException.ThrowIfNull(match);
        TerminalScreen screen = Emulator.Screen;

        // 若命中的任意一段落在已折叠隐藏行内,先自动展开对应折叠块,避免跳到看不见的行。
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

    /// <summary>
    /// 以文本形式返回当前选区(可逐行去除行尾空白)。有多段不连续选区时,各段按文档顺序
    /// 自上而下拼接、段间断一行 —— 「选第 1 行、再 Ctrl+Shift 选第 3 行」复制出来就是两行。
    /// </summary>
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
                // 段与段本就不相连,粘贴时不能糊成一行。
                sb.Append('\n');
            }
            AppendSpanText(sb, screen, spans[i]);
        }
        return TrimTrailingWhitespaceOnCopy ? sb.ToString().TrimEnd() : sb.ToString();
    }

    /// <summary>把一段选区的文本追加进 <paramref name="sb" />(不含段与段之间的分隔)。</summary>
    /// <remarks>
    /// 线性选区按<b>逻辑行</b>断行:被自动换行折出来的物理行(<see cref="TerminalRow.Wrapped" />)
    /// 与下一行同属一行,复制时接着拼、不插换行 —— 否则 <c>cat</c> 出来的一行公钥复制出去就成了
    /// 好几行(#517)。块选是逐行取同一段列区间的矩形,行与行之间照旧断行。
    /// </remarks>
    private void AppendSpanText(StringBuilder sb, TerminalScreen screen, SelectionSpan span)
    {
        int lineStart = sb.Length;
        for (int row = span.Start.Row; row <= span.End.Row && row < screen.TotalRows; row++)
        {
            TerminalRow line = screen.ViewLine(row);
            // 块选时每行取同一段列区间(矩形),线性选区则首行从起点、末行到终点、中间整行。
            (int from, int to) = TerminalSelectionMath.RowSpan(
                (span.Start, span.End),
                span.Block,
                row,
                line.Columns
            );
            bool continues = !span.Block && row != span.End.Row && line.Wrapped;
            if (continues)
            {
                // 行尾没写过的格子(宽字符在末列放不下、挪到下一行后留下的空位)不是内容,
                // 接着拼时别当成空格带出去。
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
                // 逻辑行还没完:折行处的空格是行中间的内容,不受「去除尾部空格」影响。
                continue;
            }
            // 复制时去除每行尾部空格(设置 → 终端 → 选择与复制)。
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

    private (int Row, int Col) PointToCell(Point p)
    {
        // 传入的是控件坐标;正文被内边距整体平移过,先换算回正文坐标系再分格。
        p = ToContent(p);
        int col = (int)((p.X - GutterWidth()) / CellWidthForTest);
        // 夹取行号:捕获指针期间,拖拽可能把指针拖出控件(负 p.Y),
        // 而负的绝对行曾导致选区复制崩溃。
        // 通过本帧屏幕行映射解析绝对行,折叠时命中被折叠后实际可见的那一行。
        int maxRow = Math.Max(0, _screenToAbs.Length - 1);
        int screenRow = Math.Clamp((int)(p.Y / CellHeightForTest), 0, maxRow);
        int row = AbsoluteForScreenRow(screenRow);
        if (row < 0)
        {
            // 点在内容下方的空白/折叠占位处:退回缓冲区末行。
            row = Math.Max(0, Emulator.Screen.TotalRows - 1);
        }
        return (row, Math.Clamp(col, 0, Emulator.Columns));
    }

    // ---- Input --------------------------------------------------------------

    /// <summary>标记控件已聚焦并(重新)启动光标闪烁计时器。</summary>
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _hasFocus = true;
        UpdateCursorBlinkTimer();
        InvalidateTerminal();
    }

    /// <summary>标记控件未聚焦,停止闪烁并绘制空心光标。</summary>
    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _hasFocus = false;
        // 焦点走了,修饰键状态就不再可信 —— 撤掉链接悬停的手型与地址提示。
        // _ctrlHeld 一并复位:松开 Ctrl 的那次 KeyUp 会送给新的焦点控件,这里再不清就永远卡在按下态。
        _ctrlHeld = false;
        ClearLinkHover();
        // 焦点走了就没人在组字了。Win32 换客户端时会替我们清一次,但别的后端未必,
        // 漏掉就是一段拼音永久挂在光标上。
        SetPreedit(null, null);
        UpdateCursorBlinkTimer();
        InvalidateTerminal();
    }

    /// <summary>对提交的文本输入进行编码并发送往 PTY。</summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text))
        {
            byte[] bytes = InputEncoder.EncodeText(e.Text, SessionEncoding);
            if (bytes.Length > 0)
            {
                SendTypedInput(bytes);
                if (ScrollOnKeystroke)
                {
                    _scrollOffset = 0;
                }
                ClearSelection();
                ResetCursorBlink();
                e.Handled = true;
            }
        }
        base.OnTextInput(e);
    }

    /// <summary>
    /// 处理剪贴板/滚动快捷键,并把按键编码为主机字节序列。
    /// 分类决策(快捷键优先级、修饰键改写、编码)全在 <see cref="TerminalKeyRouter" />,
    /// 这里只执行动作 —— 改键位行为去改路由器,别在这里加分支。
    /// </summary>
    /// <remarks>
    /// <b>本方法必须保持同步,<c>e.Handled</c> 必须在任何 await 之前置位。</b>
    /// 路由事件的处理器一旦 <c>await</c> 就地返回,事件随即继续冒泡 —— 此后再置 Handled 已经晚了。
    /// 回归 #265:这里原本是 <c>async void</c> 且在 <c>await PasteAsync()</c> <b>之后</b>才置位,
    /// 于是 Ctrl+Shift+V 冒泡到 <c>TerminalTabView.OnKeyDown</c> 又粘贴一次 ——
    /// 用户看到两个多行确认框,点两次确定、粘贴两遍。
    /// </remarks>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 纯修饰键不会被路由器编码成任何动作(落到 TerminalKeyAction.None),
        // 在这里顺手补一次链接悬停判定不影响下面任何分支。
        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            UpdateLinkHoverOnCtrlDown();
        }
        KeyChordText text = KeyChordText.From(e);
        bool altSendsEscape = true;
        if (OperatingSystem.IsMacOS())
        {
            altSendsEscape = MacOptionKey.SendsEscape(
                MacOptionKeyMode,
                e.PlatformKeyInfo is { Format: KnownPlatformKeyInfoFormats.MacOS } info ? info.Modifiers : null);
            // macOS 只要 Option 改了字符就报它被布局用掉(Option+B = ∫),几乎每一按都是;
            // 用户既然让这只 Option 作 Meta,布局对它的使用就不算数,否则 Meta 永远发不出去。
            if (altSendsEscape)
            {
                text = text with { ConsumedModifiers = text.ConsumedModifiers & ~KeyModifiers.Alt };
            }
        }
        TerminalKeyAction action = TerminalKeyRouter.Classify(
            e.Key,
            e.KeyModifiers,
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
                break; // 已提交文本会经 OnTextInput 单独送达。

            case TerminalKeyActionKind.CopySelection:
                e.Handled = true;
                // Ctrl+C 变体带"复制后清选区"的既有语义;Ctrl+Shift+C 保留选区。
                if (e.KeyModifiers == KeyModifiers.Control)
                {
                    TryCopyOnCtrlC();
                }
                else
                {
                    _ = CopyAsync();
                }
                return;

            case TerminalKeyActionKind.PasteClipboard:
                _ = PasteAsync();
                e.Handled = true;
                return;

            case TerminalKeyActionKind.ScrollHistory:
                ScrollOffset += action.ScrollPageDirection * Math.Max(1, Emulator.Rows - 1);
                e.Handled = true;
                return;

            case TerminalKeyActionKind.JumpPrompt:
                JumpToPrompt(action.ScrollPageDirection);
                e.Handled = true;
                return;

            case TerminalKeyActionKind.SendBytes:
                SendTypedInput(action.Bytes!);
                if (ScrollOnKeystroke)
                {
                    _scrollOffset = 0;
                }
                ClearSelection();
                ResetCursorBlink();
                e.Handled = true;
                break;
        }
        base.OnKeyDown(e);
    }

    /// <summary>
    /// 处理侧栏点击、URL 的 Ctrl+点击、应用鼠标上报,以及文本选区的起点、Shift 扩展
    /// 与 Ctrl+Shift 追加(不连续多段选区)。
    /// </summary>

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        Point point = e.GetPosition(this);
        PointerPointProperties props = e.GetCurrentPoint(this).Properties;

        // 侧栏(时间/行号/折叠)区域的交互:右键弹设置菜单;折叠列左键折叠/展开;其余左键吞掉不选文本。
        // 侧栏几何以正文坐标系表达,故先扣掉内边距再命中。
        Point contentPoint = ToContent(point);
        GutterLayout gutter = Gutter;
        if (contentPoint.X >= 0 && gutter.ContainsX(contentPoint.X))
        {
            if (props.IsRightButtonPressed)
            {
                ShowGutterContextMenu((int)(contentPoint.Y / CellHeightForTest));
                e.Handled = true;
                return;
            }
            // 命令标记列(OSC 133 那个小三角):点它 = 选中这条命令的输出。
            // 排在折叠列判定之前 —— 两列相邻,先判窄的那个。
            if (props.IsLeftButtonPressed && gutter.IsCommandMarkHit(contentPoint.X))
            {
                SelectCommandOutputAt((int)(contentPoint.Y / CellHeightForTest));
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed && gutter.IsFoldColumnHit(contentPoint.X))
            {
                ToggleFoldAt((int)(contentPoint.Y / CellHeightForTest));
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed)
            {
                e.Handled = true;
                return;
            }
        }

        // 在检测到的 URL 上 Ctrl+点击会用默认浏览器打开它(#9)。
        // 排除 Ctrl+Shift:那是"追加一段不连续选区",落在 URL 上也不该跳浏览器。
        if (
            props.IsLeftButtonPressed
            && e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
        )
        {
            (int row, int col) = PointToCell(point);
            string? url = LinkAtCell(row, col);
            if (url is not null)
            {
                OpenLink(url);
                e.Handled = true;
                return;
            }
        }

        // 当应用启用了鼠标追踪时,把点击转发给它(htop 标签页/按钮、btop、vim、tmux)。
        // 按住 Shift 可绕过上报,以便用户仍能选择文本。上报只在实时屏幕上才有意义,
        // 滚动到历史区时则不然。
        if (
            Emulator.Modes.Mouse != MouseTracking.None
            && _scrollOffset == 0
            && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
        )
        {
            TerminalMouseButton? button =
                props.IsLeftButtonPressed ? TerminalMouseButton.Left
                : props.IsRightButtonPressed ? TerminalMouseButton.Right
                : props.IsMiddleButtonPressed ? TerminalMouseButton.Middle
                : null;
            if (
                button is { } b
                && SendMouse(TerminalMouseEventType.Press, b, point, e.KeyModifiers)
            )
            {
                _mouseButtonDown = b;
                _lastMouseReportCell = ScreenCell(point);
                e.Handled = true;
                return;
            }
        }
        if (props.IsLeftButtonPressed)
        {
            ClearSelectionMatches();
            InvalidateTerminal();
            // 双击选择整个单词(设置 → 终端 → 选择与复制)。
            // 按住 Ctrl+Shift 双击则是"再添一个词",已有各段留着。
            if (e.ClickCount == 2 && DoubleClickSelectsWord)
            {
                SelectWordAt(
                    PointToCell(point),
                    append: e.KeyModifiers.HasFlag(KeyModifiers.Control)
                        && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                );
                e.Handled = true;
                return;
            }
            // Ctrl+Shift+左键拖拽 = 再添一段不连续选区:把进行中那段定稿,然后另起一段。
            // 复制时各段按文档顺序拼接、段间断行,于是"选中第 1 行,再 Ctrl+Shift 选中第 3 行,
            // 一次复制得到这两行"成立。终端里没有先例(WT/iTerm2/xterm 都只有单段选区),
            // 键位因此自定:Shift 单独按仍是扩展、Alt 仍是块选,三者可叠加 ——
            // Ctrl+Shift+Alt+拖拽 = 追加一段矩形块选。
            if (
                e.KeyModifiers.HasFlag(KeyModifiers.Control)
                && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            )
            {
                CommitLiveSelection();
                _blockSelection = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                _selecting = true;
                _selectionAnchor = PointToCell(point);
                _selectionCaret = _selectionAnchor;
                InvalidateTerminal();
                e.Handled = true;
                return;
            }
            // Shift+左键 = 把已有选区从锚点扩展到点击处(#266,对齐 Windows Terminal / xterm):

            // 锚点不动、只挪游标,并照常置 _selecting,故按住不放还能继续拖拽微调,松手也照常触发选中即复制。
            // 块选与否沿用上次按下时定下的模式,Shift 不改写它。没有锚点时不走这里 ——
            // 退回"新建选区",保住"按 Shift 绕过应用鼠标上报以便选文本"的既有语义。
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _selectionAnchor is not null)
            {
                _selectionCaret = PointToCell(point);
                _selecting = true;
                InvalidateTerminal();
                e.Handled = true;
                return;
            }
            // Alt+左键拖拽 = 矩形块选(#128,对齐 Windows Terminal):模式在按下这一刻定下,
            // 拖拽途中松开 Alt 不会退回线性选区。应用开启鼠标追踪时,鼠标事件已在上面转发给应用,
            // 此时需按住 Shift 绕过上报,即 Shift+Alt+拖拽仍可块选。
            _extraSelections.Clear(); // 不带 Ctrl+Shift 的拖拽 = 从头选起
            _blockSelection = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            _selecting = true;
            _selectionAnchor = PointToCell(point);
            _selectionCaret = _selectionAnchor;
            InvalidateTerminal();
        }
        else if (props.IsRightButtonPressed && RightClickPaste)
        {
            // 右键粘贴,符合常见终端行为(可在设置中关闭)。
            _ = PasteAsync();
        }
        e.Handled = true;
    }

    /// <summary>
    /// 选中给定单元周围连续的单词(字母/数字及常见路径字符);
    /// 在开启「选中即复制」时,该单词会立即进入剪贴板。
    /// </summary>
    /// <param name="cell">双击命中的单元。</param>
    /// <param name="append">true = 作为新的一段追加(已有各段留着);false = 换掉整个选区。</param>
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
        // 词可以跨自动换行延续(被折成几行的长 URL、密钥仍是一个词,#517):
        // 找到行首时,只要上一行是软换行折过来的、末格仍是词字符,就接着往上找;行尾同理往下。
        int startRow = cell.Row;
        int start = col;
        while (start > 0 && IsWordCell(line, start - 1))
        {
            start--;
        }
        while (
            start == 0
            && startRow > 0
            && screen.ViewLine(startRow - 1) is { Wrapped: true, Columns: > 0 } above
            && IsWordCell(above, above.Columns - 1)
        )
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
        while (
            end == line.Columns
            && line.Wrapped
            && endRow + 1 < screen.TotalRows
            && screen.ViewLine(endRow + 1) is { Columns: > 0 } below
            && IsWordCell(below, 0)
        )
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
        InvalidateTerminal();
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
            return true; // 属于其前置宽字符的一部分
        }
        if (cell.Rune is 0 or ' ')
        {
            return false;
        }
        return (Rune.TryCreate(cell.Rune, out Rune rune) && Rune.IsLetterOrDigit(rune))
            || cell.Rune is '_' or '-' or '.' or '/' or '~' or '+' or '@' or ':';
    }

    /// <summary>跟踪折叠列悬停、应用移动上报以及选区拖拽。</summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _lastPointerPosition = e.GetPosition(this);
        UpdateLinkHover(_lastPointerPosition.Value, e.KeyModifiers.HasFlag(KeyModifiers.Control));

        // 折叠列悬停提示:指针在折叠列上时记住其绝对行(用于画 ▾ 折叠手柄),移出则清除。
        // 空白行(最后一行输出之下)不给提示——那里折叠无意义且极易误点(内容消失事故)。
        if (ShowFoldMarker && !_selecting)
        {
            Point gp = ToContent(e.GetPosition(this));
            int hover = gp.X >= 0 && Gutter.IsFoldColumnHit(gp.X)
                ? AbsoluteForScreenRow((int)(Math.Max(0, gp.Y) / CellHeightForTest))
                : -1;
            if (hover != -1 && !IsFoldTargetRow(hover))
            {
                hover = -1;
            }
            if (hover != _foldHoverAbs)
            {
                _foldHoverAbs = hover;
                InvalidateTerminal();
            }
        }

        // 在按钮事件模式(?1002,仅按住按钮时)与任意事件模式(?1003,始终)下向应用上报移动,
        // 但仅在跨越单元格边界时才上报。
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
                    Point position = e.GetPosition(this);
                    (int Col, int Row) cell = ScreenCell(position);
                    if (cell == _lastMouseReportCell)
                    {
                        return;
                    }
                    _lastMouseReportCell = cell;
                    TerminalMouseButton button = _mouseButtonDown ?? TerminalMouseButton.None;
                    SendMouse(TerminalMouseEventType.Move, button, position, e.KeyModifiers);
                    return;
                }
            case true:
                _selectionCaret = PointToCell(e.GetPosition(this));
                InvalidateTerminal();
                break;
        }
    }

    // ---- 链接悬停反馈 ----
    //
    // URL 与 IP 一直画着下划线,但"能不能点、点了去哪"全靠猜:Ctrl 按下时光标不变手型,
    // 也没有任何提示告诉你完整地址(终端里的长 URL 经常被折行截断)。
    // 只在 Ctrl 按下时才做匹配 —— 否则每一次鼠标移动都要跑一遍正则。

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    /// <summary>
    /// 缓冲行 <paramref name="row" />(绝对行号)第 <paramref name="col" /> 列上可打开的链接地址;
    /// 没有则返回 null。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>OSC 8 优先于文本猜测。</b>显式超链接是远端明确声明的目标,而 <see cref="SemanticMatcher" />
    /// 是对屏幕文本的猜测 —— OSC 8 的锚文本经常压根不像 URL(<c>点此查看报告</c>),
    /// 猜测在那里必然落空;反过来,链接文本恰好长得像另一个地址时,该跳的也是声明的那个。
    /// </para>
    /// <para>
    /// 悬停与点击共用本函数(与既有 <c>UrlAt</c> 的用法一致):
    /// "看起来能点"和"真的能点"因此永远是同一个判定。
    /// </para>
    /// </remarks>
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

    /// <summary>当前悬停命中的链接文本;没有命中时为 null。</summary>
    private string? _hoveredLink;

    /// <summary>
    /// 指针最后一次落在控件内的位置;指针移出控件后为 null。
    /// 判定要在"按下 Ctrl"这一刻也跑一遍,而那一刻没有任何指针事件可问位置(#397)。
    /// </summary>
    private Point? _lastPointerPosition;

    /// <summary>Ctrl 是否已被本控件记为按下 —— 用来只在按下那一瞬做判定,而非每次自动重复都做。</summary>
    private bool _ctrlHeld;

    /// <summary>
    /// 按住 Ctrl 悬停在 URL 上时把光标变成手型,并用提示气泡给出完整地址。
    /// </summary>
    /// <remarks>
    /// 复用 <see cref="SemanticMatcher.UrlAt" /> —— 与 Ctrl+点击是同一个判定函数,
    /// 于是"看起来能点"和"真的能点"永远一致,不会出现指了手型却点不开的情况。
    /// 取位置与修饰键而非指针事件:按下 Ctrl 时鼠标是静止的,没有事件可传。
    /// </remarks>
    private void UpdateLinkHover(Point position, bool ctrl)
    {
        if (_selecting || !ctrl)
        {
            ClearLinkHover();
            return;
        }
        (int row, int col) = PointToCell(position);
        string? url = LinkAtCell(row, col);
        if (url == _hoveredLink)
        {
            return;
        }
        if (url is null)
        {
            // 先清再置位:ClearLinkHover 以 _hoveredLink 判断"有没有东西要清",
            // 顺序反了它会当场早退,手型与提示就留在屏幕上撤不掉。
            ClearLinkHover();
            return;
        }
        _hoveredLink = url;
        Cursor = HandCursor;
        ToolTip.SetTip(this, url);
        ToolTip.SetIsOpen(this, true);
    }

    private void ClearLinkHover()
    {
        if (_hoveredLink is null)
        {
            return;
        }
        _hoveredLink = null;
        Cursor = Cursor.Default;
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, null);
    }

    /// <summary>松开 Ctrl 就撤掉手型与地址提示 —— 此刻已经点不开了,再指着手型是在骗人。</summary>
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            _ctrlHeld = false;
            ClearLinkHover();
        }
    }

    /// <summary>
    /// 按下 Ctrl 的那一刻就地重判一次悬停 —— 补上按下侧,与 <see cref="OnKeyUp" /> 的松开侧对称。
    /// </summary>
    /// <remarks>
    /// 回归 #397:判定原本只挂在 <see cref="OnPointerMoved" /> 上,而按 Ctrl 时鼠标是静止的,
    /// 不产生指针事件,于是必须抖一下鼠标手型才出来。松开侧一直是即时的,按下侧不是,前后不一致。
    /// 只在 false→true 这一次做:按住 Ctrl 会自动重复,每次重复都跑一遍正则没有意义。
    /// </remarks>
    private void UpdateLinkHoverOnCtrlDown()
    {
        if (_ctrlHeld)
        {
            return;
        }
        _ctrlHeld = true;
        if (_lastPointerPosition is { } position)
        {
            UpdateLinkHover(position, ctrl: true);
        }
    }

    /// <summary>指针离开控件时清除折叠列悬停标记。</summary>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        // 指针已不在控件上,记下的位置随即作废 —— 否则之后按 Ctrl 会照着一个旧位置亮手型。
        _lastPointerPosition = null;
        ClearLinkHover();
        if (_foldHoverAbs != -1)
        {
            _foldHoverAbs = -1;
            InvalidateTerminal();
        }
    }

    /// <summary>完成应用上报的拖拽,或结束一次选区;在「选中即复制」开启时复制该选区。</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        // 用一次释放事件结束应用上报的拖拽/点击。
        if (_mouseButtonDown is { } down)
        {
            SendMouse(TerminalMouseEventType.Release, down, e.GetPosition(this), e.KeyModifiers);
            _mouseButtonDown = null;
            _lastMouseReportCell = (-1, -1);
            e.Handled = true;
            return;
        }
        if (!_selecting)
        {
            return;
        }
        _selecting = false;
        CommitSelectionMatches();
        InvalidateTerminal();
        // 选中即复制:松开非空选区即复制它,因此用户永远不需要复制快捷键(设计 §8)。
        // 普通点击选区为空,相当于无操作。
        if (CopyOnSelect)
        {
            _ = CopyAsync();
        }
    }

    /// <summary>字体大小经临时缩放或重置改变时触发。</summary>
    public event Action<double>? FontSizeChanged;

    /// <summary>
    /// 用户设置里的「备用屏滚轮转方向键」总开关(设置 → 终端 → 滚动)。
    /// 与应用侧的 <c>DECSET ?1007</c> 是与的关系:两边都开才转。
    /// </summary>
    public bool AlternateScrollEnabled { get; set; } = true;

    /// <summary>
    /// 读屏器读到的控件名字,由宿主填成标签标题(<c>用户名@主机</c>)。
    /// </summary>
    /// <remarks>
    /// 终端完全自绘,屏幕上那一屏字对读屏器来说什么都不是 —— 没有这个名字,
    /// 用户只会听到一个匿名控件,连"我在哪台机器上"都无从得知。
    /// </remarks>
    public string? AccessibleName { get; set; }

    /// <inheritdoc />
    protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new TerminalAutomationPeer(this);

    /// <summary>字号可调范围的下限。</summary>
    public const double MinFontSize = 6;

    /// <summary>字号可调范围的上限。</summary>
    public const double MaxFontSize = 40;

    /// <summary>
    /// 按步长临时调整字号并触发 <see cref="FontSizeChanged" />(Ctrl+滚轮与 Ctrl+加/减 共用,不改 <see cref="BaseFontSize" />)。
    /// </summary>
    /// <remarks>
    /// 改变 FontSize 会重算单元格度量、reflow 网格并调整 PTY 尺寸,所以夹在
    /// [<see cref="MinFontSize" />, <see cref="MaxFontSize" />] 内;夹住不动时不发事件。
    /// </remarks>
    /// <param name="delta">步长(正数放大)。</param>
    public void AdjustFontSize(int delta) => ApplyFontSize(FontSize + delta);

    /// <summary>把字号重置到 <see cref="BaseFontSize" />(Ctrl+0:回到设置里的字号)。</summary>
    public void ResetFontSize() => ApplyFontSize(BaseFontSize);

    /// <summary>把字号重置到给定值(Ctrl+0:回到设置里的字号)。</summary>
    /// <param name="size">目标字号。</param>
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

    /// <summary>
    /// Ctrl+滚轮缩放字体;否则转发给应用鼠标追踪或滚动回滚区。
    /// 本地回滚区中按住 Alt 使用五倍步长快速滚动。
    /// </summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        // Ctrl+滚轮缩放字体而非滚动(#21)。改变 FontSize 会重算单元格度量、
        // reflow 网格并调整 PTY 尺寸。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            AdjustFontSize(e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }

        // 在启用鼠标追踪的实时屏幕上,滚轮滚动的是应用(htop/btop 列表、less、vim),
        // 而非本地回滚区。
        if (Emulator.Modes.Mouse != MouseTracking.None && _scrollOffset == 0 && e.Delta.Y != 0)
        {
            TerminalMouseButton button =
                e.Delta.Y > 0 ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown;
            if (
                SendMouse(TerminalMouseEventType.Press, button, e.GetPosition(this), e.KeyModifiers)
            )
            {
                e.Handled = true;
                return;
            }
        }
        // 备用屏滚轮转方向键(xterm alternateScroll / DECSET ?1007)。备用屏没有回滚区,
        // 所以未开鼠标追踪时滚轮原本什么都不做 —— less / man / 未开 mouse 的 vim 里
        // 滚轮"没反应"就是这么来的。转成光标上下键发给应用,与 xterm / Windows Terminal /
        // iTerm2 的默认行为一致。走 InputEncoder 而不是手写 ESC [ A:DECCKM 开着时
        // 应用要的是 SS3 A,编码器已经会判。
        if (
            AlternateScrollEnabled
            && Emulator.Modes.AlternateScroll
            && Emulator.IsAlternateScreen
            && Emulator.Modes.Mouse == MouseTracking.None
            && e.Delta.Y != 0
        )
        {
            int lines = Math.Max(1, (int)Math.Round(Math.Abs(e.Delta.Y) * WheelScrollLines));
            byte[]? one = InputEncoder.Encode(
                e.Delta.Y > 0 ? Key.Up : Key.Down,
                KeyModifiers.None,
                Emulator.Modes,
                Emulator.Type
            );
            if (one is { Length: > 0 })
            {
                byte[] payload = new byte[one.Length * lines];
                for (int i = 0; i < lines; i++)
                {
                    one.CopyTo(payload, i * one.Length);
                }
                SendTypedInput(payload);
                e.Handled = true;
                return;
            }
        }
        int multiplier = e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            ? FastWheelScrollMultiplier
            : 1;
        int delta = (int)(e.Delta.Y * WheelScrollLines * multiplier);
        int maxOffset = Emulator.Screen.ScrollbackCount;
        int nextOffset = Math.Clamp(_scrollOffset + delta, 0, maxOffset);
        if (nextOffset == _scrollOffset)
        {
            e.Handled = true;
            return;
        }
        _scrollOffset = nextOffset;
        _selectionMatchesDirty = true;
        InvalidateTerminal();
        ScrollChanged?.Invoke();
        e.Handled = true;
    }

    /// <summary>将指针位置映射到可见屏幕内从 0 起始的单元。</summary>
    private (int Col, int Row) ScreenCell(Point p)
    {
        p = ToContent(p);
        int col = Math.Clamp(
            (int)((p.X - GutterWidth()) / CellWidthForTest),
            0,
            Math.Max(0, Emulator.Columns - 1)
        );
        int row = Math.Clamp((int)(p.Y / CellHeightForTest), 0, Math.Max(0, Emulator.Rows - 1));
        return (col, row);
    }

    /// <summary>
    /// 在当前的追踪模式下编码一次鼠标事件并发送往 PTY。
    /// 当当前模式不报告此事件时返回 false。
    /// </summary>
    private bool SendMouse(
        TerminalMouseEventType type,
        TerminalMouseButton button,
        Point p,
        KeyModifiers mods
    )
    {
        (int col, int row) = ScreenCell(p);
        byte[]? bytes = MouseEncoder.Encode(
            type,
            button,
            col,
            row,
            mods.HasFlag(KeyModifiers.Shift),
            mods.HasFlag(KeyModifiers.Alt),
            mods.HasFlag(KeyModifiers.Control),
            Emulator.Modes
        );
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

    /// <summary>
    /// 在系统浏览器里打开一条链接(Ctrl+点击 URL)。
    /// </summary>
    /// <remarks>
    /// 这里的 <c>async void</c> 自带 try/catch 兜住全部异常。终端项目在宿主项目之下,
    /// 用不了 <c>VelaShell.Services.FireAndForget</c>;而没有这道兜底的话,一个打不开的
    /// 协议处理器(用户把 http 关联到一个已卸载的浏览器)就会以未处理异常掀翻整个进程。
    /// </remarks>
    private async void OpenLink(string url)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null)
            {
                return;
            }
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                await top.Launcher.LaunchUriAsync(uri);
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "打开链接失败 {Url}", url);
        }
    }

    /// <summary>
    /// Ctrl+C 的复制分支:仅当「选中时 Ctrl+C 复制」开启且当前有选区时,复制选中
    /// 内容并清除选区,返回 true(调用方不再发送 ^C);否则返回 false,Ctrl+C 照常作为中断
    /// 信号发往 PTY。TerminalTabView 的快捷键回退层也调用这里,保证两层行为一致跟随设置。
    /// </summary>
    public bool TryCopyOnCtrlC()
    {
        if (!CtrlCCopiesWhenSelected || !HasSelectionAnchor)
        {
            return false;
        }
        _ = CopyAsync();
        ClearSelection();
        InvalidateTerminal();
        return true;
    }

    /// <summary>将当前选区复制到系统剪贴板(为空时无操作)。</summary>
    public async Task CopyAsync()
    {
        string text = GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    /// <summary>将剪贴板文本粘贴进终端,遵循括号粘贴与多行确认。</summary>
    public async Task PasteAsync()
    {
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }
        string? text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // 粘贴多行内容前确认(设置 → 终端 → 输入),防止误执行整段脚本。
        if (
            ConfirmMultilinePaste
            && MultilinePasteConfirmation is { } confirm
            && text.IndexOfAny(['\r', '\n']) >= 0
            && text.TrimEnd('\r', '\n').IndexOfAny(['\r', '\n']) >= 0
        )
        {
            bool approved = await confirm(text);

            // 确认框是模态窗口:它关闭后 Avalonia 只把焦点还给宿主窗口,不会回到弹窗前的焦点
            // 控件,于是粘贴完终端是失焦的 —— 用户必须先点一下才能敲回车执行。这里主动把焦点
            // 收回来(取消粘贴时同样收回,否则一样敲不了键)。用 Post 而不是直接 Focus():
            // 关窗时的焦点还原发生在本延续之后,同步抢焦点会被它覆盖掉。
            Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
            if (!approved)
            {
                return;
            }
        }
        WritePasteInput(text);
    }

    private readonly record struct GlyphKey(
        int Rune,
        string? Combining,
        uint Foreground,
        int Style
    );

    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool MessageBeep(uint type);
    }

    /// <summary>
    /// 终端的 IME 客户端:承接组字串(预编辑)与光标矩形,不提供环绕文本 —— 终端并非可编辑
    /// 文档,光标左右的字节属于对端程序,输入法无从改写。已提交的文本仍通过 OnTextInput
    /// 作为主机字节到达;<b>未</b>提交的组字串只是叠画在光标处的一层视觉,一个字节都不下发。
    /// </summary>
    /// <remarks>
    /// <see cref="SupportsPreedit" /> 必须为 true:Avalonia 的 Win32 后端从不让输入法自己画
    /// 组字窗(<c>Imm32InputMethod.ShowCompositionWindow</c> 恒为 false,它只用
    /// <c>ImmSetCandidateWindow</c> 摆候选窗),组字串<b>唯一</b>的出口就是
    /// <see cref="SetPreeditText(string, int?)" />,而那一句被 <c>Client.SupportsPreedit</c>
    /// 挡着。报 false 等于让平台把拼音静默丢弃 —— 候选窗浮在那里,用户却看不见自己敲了什么,
    /// 打错了也不知道该退几下。
    /// </remarks>
    private sealed class TerminalImeClient(VelaTerminalControl owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;

        public override bool SupportsPreedit => true;

        public override bool SupportsSurroundingText => false;

        public override string SurroundingText => string.Empty;

        public override Rect CursorRectangle => owner.GetImeCompositionRect();

        public override TextSelection Selection
        {
            get => default;
            set { }
        }

        /// <summary>组字串更新(不带插入点的后端:X11 / 部分移动端)。</summary>
        public override void SetPreeditText(string? preeditText) =>
            owner.SetPreedit(preeditText, null);

        /// <summary>组字串更新(带串内插入点的后端:Win32 IMM 的 GCS_CURSORPOS)。</summary>
        public override void SetPreeditText(string? preeditText, int? cursorPosition) =>
            owner.SetPreedit(preeditText, cursorPosition);

        public void NotifyCursorMoved() => RaiseCursorRectangleChanged();
    }
}
