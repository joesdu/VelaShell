using ReactiveUI.Primitives;
using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;
using ShortcutKeyModifiers = VelaShell.Services.KeyModifiers;

namespace VelaShell.Views;

/// <summary>
/// 单个终端标签页的视图：承载 <see cref="VelaTerminalControl" />，并叠加同步频道横条、
/// 行内搜索、命令/目录补全弹层、共享密码填充弹层、侧栏右键菜单、滚动条同步与连接/断开覆盖层。
/// </summary>
public partial class TerminalTabView
{
    private static readonly ILogger PasswordFillLog = AppLog.For("PasswordFill");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    private static readonly List<TerminalTabView> MountedViews = [];

    private const float CursorPopupGap = 2f;
    private const int SuggestDebounceMs = 90;
    private const int MaxDirectoryItems = 200;
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan SearchOutputRefreshDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SearchWrapNoticeDuration = TimeSpan.FromMilliseconds(1800);

    /// <summary>共享凭据仓储工厂；测试中可替换。</summary>
    internal static Func<ISharedCredentialRepository?> RepositoryFactory { get; set; } =
        static () => VelaUiHost.Services?.GetService<ISharedCredentialRepository>();

    internal sealed record SuggestionRow(int Index, CommandSuggestion Suggestion);

    private readonly IKeyboardShortcutService _shortcutService;

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _gutterMenuOpen = new(false);
    private readonly ArcScopedState<float> _gutterMenuX = new(0f);
    private readonly ArcScopedState<float> _gutterMenuY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _gutterMenuItems = new(Array.Empty<ArcMenuItem>());

    private readonly ArcScopedState<bool> _passwordPopupOpen = new(false);
    private readonly ArcScopedState<(float X, float Y, bool Above)?> _passwordPosition = new(null);
    private readonly ArcScopedState<string> _passwordWarning = new(string.Empty);
    private readonly ArcScopedState<string> _passwordStatus = new(string.Empty);
    private readonly ArcScopedState<IReadOnlyList<SharedCredentialMetadata>> _passwordItems = new(Array.Empty<SharedCredentialMetadata>());
    private readonly ArcScopedState<int> _passwordHighlight = new(-1);

    private readonly ArcScopedState<bool> _suggestPopupOpen = new(false);
    private readonly ArcScopedState<float> _suggestPopupX = new(0f);
    private readonly ArcScopedState<float> _suggestPopupY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<SuggestionRow>> _suggestionRows = new(Array.Empty<SuggestionRow>());
    private readonly ArcScopedState<int> _suggestSelectedIndex = new(0);

    private readonly ArcScopedState<bool> _searchBarVisible = new(false);
    private readonly ArcScopedState<string> _searchQuery = new(string.Empty);
    private readonly ArcScopedState<bool> _searchMatchCase = new(false);
    private readonly ArcScopedState<bool> _searchWholeWord = new(false);
    private readonly ArcScopedState<bool> _searchUseRegex = new(false);
    private readonly ArcScopedState<string> _searchCountText = new(string.Empty);
    private readonly ArcScopedState<bool> _searchCountError = new(false);
    private readonly ArcScopedState<string> _searchWrapNotice = new(string.Empty);

    private readonly ArcScopedState<bool> _scrollBarVisible = new(false);
    private readonly ArcScopedState<float> _scrollBarWidth = new(10f);
    private readonly ArcScopedState<float> _scrollThumbTop = new(0f);
    private readonly ArcScopedState<float> _scrollThumbHeight = new(24f);

    private NodeId _rootNode = NodeId.None;
    private NodeId _stageNode = NodeId.None;
    private NodeId _passwordPopupNode = NodeId.None;
    private NodeId _terminalHostNode = NodeId.None;
    private NodeId _scrollTrackNode = NodeId.None;
    private NodeId _searchInputWrapNode = NodeId.None;
    private bool _mounted;

    private TerminalTabViewModel? _observedVm;
    private VelaTerminalControl? _termControl;
    private MainWindowViewModel? _passwordHost;

    // 共享密码状态
    private SharedPasswordFillRequest? _passwordRequest;
    private string? _suppressedPasswordPrompt;
    private bool _passwordBusy;
    private WowUIDesktopSession? _passwordSession;

    // 补全状态
    private IReadOnlyList<CommandSuggestion> _suggestions = [];
    private string? _suppressedInput;
    private int _suggestSeq;
    private CancellationTokenSource? _suggestCancellation;
    private IDisposable? _suggestDebounce;
    private string? _ghostFull;
    private CommandSuggestion? _ghostSuggestion;
    private bool _directoryMode;
    private bool _suggestNavigated;
    private string? _directoryListParent;

    // 搜索状态
    private IReadOnlyList<BufferSearchMatch> _searchMatches = [];
    private int _searchIndex = -1;
    private int _searchAnchorRow;
    private long _searchEvictedBaseline;
    private bool _navigatingSearchHit;
    private IDisposable? _searchDebounce;
    private IDisposable? _searchOutputRefreshDebounce;
    private IDisposable? _searchWrapNoticeTimer;

    // 滚动条拖动
    private bool _draggingScrollThumb;
    private int _scrollPointerId;

    /// <summary>无参构造：使用默认快捷键服务。</summary>
    public TerminalTabView()
        : this(new KeyboardShortcutService()) { }

    /// <summary>使用指定视图模型与默认快捷键服务初始化视图。</summary>
    public TerminalTabView(TerminalTabViewModel viewModel)
        : this(new KeyboardShortcutService()) => ViewModel = viewModel;

    /// <summary>使用指定的快捷键服务初始化终端标签页视图。</summary>
    public TerminalTabView(IKeyboardShortcutService shortcutService) =>
        _shortcutService = shortcutService ?? throw new ArgumentNullException(nameof(shortcutService));

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public TerminalTabViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    /// <summary>查找已挂载的、绑定到指定视图模型的终端视图。</summary>
    internal static TerminalTabView? FindMounted(TerminalTabViewModel? tab)
    {
        if (tab is null)
        {
            return MountedViews.FirstOrDefault(v => v._mounted);
        }
        return MountedViews.FirstOrDefault(v => v._mounted && ReferenceEquals(v.ViewModel, tab));
    }

    // ── 供测试读取的状态钩子 ──────────────────────────────────────────────────

    internal Task PasswordFillForTest { get; private set; } = Task.CompletedTask;
    internal bool PasswordPopupOpenForTest => _passwordPopupOpen.Peek();
    internal IReadOnlyList<SharedCredentialMetadata> PasswordItemsForTest => _passwordItems.Peek();
    internal bool SuggestPopupOpenForTest => _suggestPopupOpen.Peek();
    internal int PasswordHighlightForTest => _passwordHighlight.Peek();
    internal string PasswordStatusForTest => _passwordStatus.Peek();
    internal string PasswordWarningForTest => _passwordWarning.Peek();
    internal Task QuickCommandAcceptForTest { get; private set; } = Task.CompletedTask;

    internal void ClosePasswordPopupForTest() => ClosePasswordPopup(suppress: true);

    internal void AcceptSuggestionForTest(CommandSuggestion suggestion)
    {
        _suggestions = [suggestion];
        _suggestionRows.Value = [new SuggestionRow(0, suggestion)];
        _suggestSelectedIndex.Value = 0;
        AcceptSuggestion();
    }

    internal void PickPasswordItem(SharedCredentialMetadata item) => FillPassword(item);
    internal void RunSearchForTest(bool jumpToHit = true) => RunSearch(jumpToHit);
    internal void MoveHitForTest(int delta) => MoveHit(delta);

    // ── 模板绑定属性 ──────────────────────────────────────────────────────────

    internal bool IsInSyncChannel { get { _ = _rev.Value; return ViewModel?.IsInSyncChannel == true; } }
    internal ColorRgba SyncChannelBrush { get { _ = _rev.Value; return ViewModel?.SyncChannelBrush ?? VelaUiHost.ThemeState.Tokens.Value.Accent; } }
    internal string SyncChannelLetter { get { _ = _rev.Value; return ViewModel?.SyncChannelLetter ?? string.Empty; } }
    internal bool IsSyncPaused { get { _ = _rev.Value; return ViewModel?.IsSyncPaused == true; } }
    internal string? AutoResponseNotice { get { _ = _rev.Value; return ViewModel?.AutoResponseNotice; } }
    internal bool ShowConnectingOverlay { get { _ = _rev.Value; return ViewModel?.ShowConnectingOverlay == true; } }
    internal string ConnectingOverlayTitle { get { _ = _rev.Value; return ViewModel?.ConnectingOverlayTitle ?? string.Empty; } }
    internal bool ShowDisconnectedOverlay { get { _ = _rev.Value; return ViewModel?.ShowDisconnectedOverlay == true; } }
    internal bool HasConnectionError { get { _ = _rev.Value; return ViewModel?.HasConnectionError == true; } }
    internal string DisconnectOverlayTitle { get { _ = _rev.Value; return ViewModel?.DisconnectOverlayTitle ?? string.Empty; } }
    internal string DisconnectOverlayDetail { get { _ = _rev.Value; return ViewModel?.DisconnectOverlayDetail ?? string.Empty; } }
    internal bool ErrorCopied { get { _ = _rev.Value; return ViewModel?.ErrorCopied == true; } }
    internal bool HasAlgorithmRemedy { get { _ = _rev.Value; return ViewModel?.HasAlgorithmRemedy == true; } }
    internal string AlgorithmRemedyTip { get { _ = _rev.Value; return ViewModel?.AlgorithmRemedyTip ?? string.Empty; } }

    internal bool GutterMenuOpen => _gutterMenuOpen.Value;
    internal float GutterMenuX => _gutterMenuX.Value;
    internal float GutterMenuY => _gutterMenuY.Value;
    internal IReadOnlyList<ArcMenuItem> GutterMenuItems => _gutterMenuItems.Value;

    internal bool PasswordPopupOpen => _passwordPopupOpen.Value;
    internal (float X, float Y, bool Above)? PasswordPosition => _passwordPosition.Value;
    internal string PasswordWarningText => _passwordWarning.Value;
    internal string PasswordStatusText => _passwordStatus.Value;
    internal IReadOnlyList<SharedCredentialMetadata> PasswordItems => _passwordItems.Value;

    internal bool SuggestPopupOpen => _suggestPopupOpen.Value;
    internal float SuggestPopupX => _suggestPopupX.Value;
    internal float SuggestPopupY => _suggestPopupY.Value;
    internal IReadOnlyList<SuggestionRow> SuggestionRows => _suggestionRows.Value;
    internal int SuggestSelectedIndex => _suggestSelectedIndex.Value;

    internal bool SearchBarVisible => _searchBarVisible.Value;
    internal string SearchQuery => _searchQuery.Value;
    internal bool SearchMatchCase => _searchMatchCase.Value;
    internal bool SearchWholeWord => _searchWholeWord.Value;
    internal bool SearchUseRegex => _searchUseRegex.Value;
    internal string SearchCountText => _searchCountText.Value;
    internal bool SearchCountError => _searchCountError.Value;
    internal string SearchWrapNoticeText => _searchWrapNotice.Value;

    internal bool ScrollBarVisible => _scrollBarVisible.Value;
    internal float ScrollBarWidthPx => _scrollBarWidth.Value;
    internal float ScrollThumbTopPx => _scrollThumbTop.Value;
    internal float ScrollThumbHeightPx => _scrollThumbHeight.Value;

    internal static string SyncBannerPrefix => LocalizedStrings.Instance["SyncInput_BannerPrefix"];
    internal static string SyncBannerSuffix => LocalizedStrings.Instance["SyncInput_BannerSuffix"];
    internal static string SyncPausedText => LocalizedStrings.Instance["SyncInput_Paused"];
    internal static string ChannelManagerText => LocalizedStrings.Instance["ChannelManager_Title"];
    internal static string SyncPauseText => LocalizedStrings.Instance["SyncInput_Pause"];
    internal static string SyncResumeText => LocalizedStrings.Instance["SyncInput_Resume"];
    internal static string SyncLeaveText => LocalizedStrings.Instance["SyncInput_Leave"];
    internal static string SyncCloseText => LocalizedStrings.Instance["SyncInput_Close"];
    internal static string ConnectingDetailText => LocalizedStrings.Instance["Msg_ConnectingDetail"];
    internal static string CloseTabText => LocalizedStrings.Instance["CloseTab"];
    internal static string CopyErrorTip => LocalizedStrings.Instance["Profile_CopyErrorTip"];
    internal static string CopyText => LocalizedStrings.Instance["Copy"];
    internal static string ErrorCopiedText => LocalizedStrings.Instance["Profile_ErrorCopied"];
    internal static string AlgoFixText => LocalizedStrings.Instance["SshAlgoFix_Button"];
    internal static string ReconnectText => LocalizedStrings.Instance["Reconnect"];
    internal static string DismissOverlayText => LocalizedStrings.Instance["DismissOverlay"];
    internal static string DisconnectKeyHint => LocalizedStrings.Instance["Msg_DisconnectOverlayKeyHint"];
    internal static string SearchPlaceholder => LocalizedStrings.Instance["Term_SearchPlaceholder"];
    internal static string SearchMatchCaseTip => LocalizedStrings.Instance["Term_SearchMatchCase"];
    internal static string SearchWholeWordTip => LocalizedStrings.Instance["Term_SearchWholeWord"];
    internal static string SearchRegexTip => LocalizedStrings.Instance["Term_SearchRegex"];
    internal static string SearchPrevTip => LocalizedStrings.Instance["Term_SearchPrev"];
    internal static string SearchNextTip => LocalizedStrings.Instance["Term_SearchNext"];
    internal static string SearchCloseTip => LocalizedStrings.Instance["Term_SearchClose"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    internal static ColorRgba ErrorColor => VelaUiHost.ThemeState.Tokens.Value.Error;

    internal bool IsPasswordHighlighted(Guid id)
    {
        int hi = _passwordHighlight.Value;
        IReadOnlyList<SharedCredentialMetadata> items = _passwordItems.Value;
        return hi >= 0 && hi < items.Count && items[hi].Id == id;
    }

    // ── 生命周期与挂载 ────────────────────────────────────────────────────────

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _gutterMenuOpen.Attach(ref disposables);
        _gutterMenuX.Attach(ref disposables);
        _gutterMenuY.Attach(ref disposables);
        _gutterMenuItems.Attach(ref disposables);
        _passwordPopupOpen.Attach(ref disposables);
        _passwordPosition.Attach(ref disposables);
        _passwordWarning.Attach(ref disposables);
        _passwordStatus.Attach(ref disposables);
        _passwordItems.Attach(ref disposables);
        _passwordHighlight.Attach(ref disposables);
        _suggestPopupOpen.Attach(ref disposables);
        _suggestPopupX.Attach(ref disposables);
        _suggestPopupY.Attach(ref disposables);
        _suggestionRows.Attach(ref disposables);
        _suggestSelectedIndex.Attach(ref disposables);
        _searchBarVisible.Attach(ref disposables);
        _searchQuery.Attach(ref disposables);
        _searchMatchCase.Attach(ref disposables);
        _searchWholeWord.Attach(ref disposables);
        _searchUseRegex.Attach(ref disposables);
        _searchCountText.Attach(ref disposables);
        _searchCountError.Attach(ref disposables);
        _searchWrapNotice.Attach(ref disposables);
        _scrollBarVisible.Attach(ref disposables);
        _scrollBarWidth.Attach(ref disposables);
        _scrollThumbTop.Attach(ref disposables);
        _scrollThumbHeight.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _mounted = true;
        MountedViews.Add(this);
        // 终端在目标阶段就会编码方向键/回车/Esc/Tab 并停止冒泡，密码弹层、命令补全弹层与幽灵补全必须先于它处理。
        ctx.Arena.AddEventListener(rootNode, EventKind.KeyDown, PreviewTerminalKey, useCapture: true);

        _passwordHost = VelaUiHost.MainViewModel;
        _passwordHost?.PropertyChanged += OnPasswordHostChanged;

        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));

        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (!_scrollTrackNode.IsNone && arena.IsAlive(_scrollTrackNode))
        {
            arena.AddEventListener(_scrollTrackNode, EventKind.LostPointerCapture, HandleScrollTrackLostCapture);
            disposables.Add(new ActionDisposable(() =>
                arena.RemoveEventListener(_scrollTrackNode, EventKind.LostPointerCapture, HandleScrollTrackLostCapture)));
        }
        FocusTerminal();
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    protected override void OnUnmounting()
    {
        // ArcComponentBase 会在清理 disposables 之前清空 MountedArena。
        // 手动挂载的终端需要在此之前解绑，不能只让父树销毁它的节点。
        try
        {
            CleanupOnUnmount();
        }
        finally
        {
            base.OnUnmounting();
        }
    }

    private void CleanupOnUnmount()
    {
        if (_draggingScrollThumb)
        {
            ReleaseScrollTrackPointer(_scrollPointerId);
        }
        _mounted = false;
        MountedViews.Remove(this);
        if (MountedArena is { } arena && arena.IsAlive(RootNode))
        {
            arena.RemoveEventListener(RootNode, EventKind.KeyDown, PreviewTerminalKey, useCapture: true);
        }
        ClosePasswordPopup();
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        _searchOutputRefreshDebounce?.Dispose();
        _searchOutputRefreshDebounce = null;
        _searchWrapNoticeTimer?.Dispose();
        _searchWrapNoticeTimer = null;
        _suggestDebounce?.Dispose();
        _suggestDebounce = null;
        DismissSuggestions(suppress: false);
        _passwordHost?.PropertyChanged -= OnPasswordHostChanged;
        _passwordHost = null;
        BindViewModel(null);
    }

    private void BindViewModel(TerminalTabViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            HookTerminalControl();
            return;
        }
        ClosePasswordPopup();
        DismissSuggestions(suppress: false);
        _suppressedInput = null;

        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.InputTracker.InputChanged -= OnTrackedInputChanged;
            _observedVm.Disconnected -= OnSuggestVmDisconnected;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.InputTracker.InputChanged += OnTrackedInputChanged;
            _observedVm.Disconnected += OnSuggestVmDisconnected;
            _observedVm.CopyToClipboard = CopyToClipboardAsync;
        }

        HookTerminalControl();
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TerminalTabViewModel.ConnectionStatus))
        {
            BumpRevision();
            return;
        }
        VelaUiDispatcher.Post(() =>
        {
            if (!_mounted || !ReferenceEquals(_observedVm, sender)) return;
            _rev.Value++;
            // 首包、撤下连接覆盖层和 SFTP 自动展开可能在同一帧发生。重新绑定会同步尺寸并刷新正文层。
            if (_observedVm?.ConnectionStatus == SessionStatus.Connected)
            {
                HookTerminalControl();
            }
        });
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HookTerminalControl()
    {
        VelaTerminalControl? ctrl = _observedVm?.TerminalEmulator as VelaTerminalControl;
        if (ReferenceEquals(ctrl, _termControl))
        {
            EnsureTerminalMounted(ctrl);
            SyncScrollBar();
            return;
        }
        if (_termControl is not null)
        {
            _termControl.OutputUpdated -= OnPasswordOutputUpdated;
            _termControl.OutputUpdated -= OnSearchOutputUpdated;
            _termControl.ScrollChanged -= OnTerminalScrollChanged;
            _termControl.LostFocus -= OnTerminalLostFocus;
            _termControl.LayoutPaddingChanged -= OnTerminalPaddingChanged;
            _termControl.GutterContextMenuRequested -= OnGutterContextMenuRequested;
            _termControl.CursorChanged -= OnTerminalCursorChanged;
            _termControl.ClearGhostSuggestion();
            if (MountedArena is { } unmountArena)
            {
                _termControl.Unmount(unmountArena);
            }
        }
        _ghostFull = null;
        _ghostSuggestion = null;
        _termControl = ctrl;
        if (_termControl is not null)
        {
            EnsureTerminalMounted(_termControl);
            _termControl.OutputUpdated += OnPasswordOutputUpdated;
            _termControl.OutputUpdated += OnSearchOutputUpdated;
            _termControl.ScrollChanged += OnTerminalScrollChanged;
            _termControl.LostFocus += OnTerminalLostFocus;
            _termControl.LayoutPaddingChanged += OnTerminalPaddingChanged;
            _termControl.GutterContextMenuRequested += OnGutterContextMenuRequested;
            _termControl.CursorChanged += OnTerminalCursorChanged;
            SyncScrollBarGeometry();
        }
        SyncScrollBar();
    }

    private void OnTerminalCursorChanged(WowUI.Platform.Abstractions.CursorKind kind)
    {
        if (_termControl is { } ctrl
            && VelaUiHost.MainSession is { IsClosed: false } session
            && ReferenceEquals(session.Arena, MountedArena)
            && session.Input.HoveredNode == ctrl.RootNode)
        {
            session.Window.SetCursor(kind);
        }
    }

    private void EnsureTerminalMounted(VelaTerminalControl? ctrl)
    {
        if (ctrl is null || MountedArena is not { } arena || _terminalHostNode.IsNone || !arena.IsAlive(_terminalHostNode))
        {
            return;
        }
        if (ctrl.RootNode.IsNone || !arena.IsAlive(ctrl.RootNode) || arena.GetTopology(ctrl.RootNode).Parent != _terminalHostNode)
        {
            ctrl.Unmount(arena);
            ctrl.Mount(arena, _terminalHostNode);
        }
        if (VelaUiHost.MainContext is { } context && VelaUiHost.MainPipeline is { } pipeline)
        {
            ctrl.AttachContext(
                context,
                pipeline,
                VelaUiDispatcher.Current,
                VelaUiHost.Clipboard,
                VelaUiHost.MainSession?.Platform.ImeBridge);
        }
    }

    private void OnGutterContextMenuRequested(GutterContextMenuModel model)
    {
        var items = new List<ArcMenuItem>(model.Items.Count);
        int idx = 0;
        foreach (GutterMenuItem item in model.Items)
        {
            GutterMenuItem captured = item;
            if (captured.Kind == GutterMenuItemKind.Separator)
            {
                items.Add(ArcMenuItem.Separator($"g-sep-{idx++}"));
                continue;
            }
            string label = captured.Kind == GutterMenuItemKind.Toggle
                ? $"{(captured.IsChecked ? "✓ " : "   ")}{captured.Header}"
                : captured.Header;
            items.Add(new ArcMenuItem(
                Key: $"g-item-{idx++}",
                Label: label,
                Disabled: !captured.IsEnabled,
                OnSelect: captured.Invoke));
        }
        _gutterMenuItems.Value = items;
        _gutterMenuX.Value = model.AnchorRect.X;
        _gutterMenuY.Value = model.AnchorRect.Y;
        _gutterMenuOpen.Value = true;
    }

    private void HandleGutterMenuOpenChange(bool open) => _gutterMenuOpen.Value = open;

    // ── 共享密码填充弹层 ──────────────────────────────────────────────────────

    private void OnPasswordHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.ActiveTerminalTab))
        {
            ClosePasswordPopup();
        }
    }

    private void ClosePasswordPopup(bool suppress = false)
    {
        if (suppress && _termControl is { } control)
        {
            _suppressedPasswordPrompt = control.GetLogicalLineEndingAt(control.CursorRow);
        }
        if (_passwordSession is { } session)
        {
            session.FrameRendered -= PositionPasswordPopup;
            _passwordSession = null;
        }
        _passwordRequest?.Dispose();
        _passwordRequest = null;
        _passwordPopupOpen.Value = false;
        _passwordItems.Value = Array.Empty<SharedCredentialMetadata>();
        _passwordHighlight.Value = -1;
        _passwordStatus.Value = string.Empty;
    }

    private void OnPasswordRequestExpired(SharedPasswordFillRequest request)
    {
        if (ReferenceEquals(request, _passwordRequest))
        {
            ClosePasswordPopup();
        }
    }

    private void OnPasswordOutputUpdated()
    {
        if (_termControl is not { } control
            || ViewModel is not { IsConnected: true, Bridge: not null } tab
            || VelaUiHost.MainViewModel is not { } main
            || !ReferenceEquals(main.ActiveTerminalTab, tab)
            || !control.IsFocused
            || control.ScrollOffset != 0
            || control.IsAlternateScreenActive
            || !_mounted)
        {
            ClosePasswordPopup();
            return;
        }
        string cursorLine = control.GetBufferLine(control.CursorRow);
        ReadOnlySpan<char> tail = cursorLine.AsSpan().TrimEnd();
        if (tail.Length > 0 && tail[^1] is not (':' or '：'))
        {
            ClosePasswordPopup();
            _suppressedPasswordPrompt = null;
            return;
        }
        string line = control.GetLogicalLineEndingAt(control.CursorRow);
        if (!(InteractivePromptDetector.IsPasswordFillPrompt(line)
              || InteractivePromptDetector.IsPasswordFillPrompt(cursorLine))
            || line == _suppressedPasswordPrompt)
        {
            ClosePasswordPopup();
            if (line != _suppressedPasswordPrompt)
            {
                _suppressedPasswordPrompt = null;
            }
            return;
        }
        if (_passwordRequest is { PromptChanged: true })
        {
            ClosePasswordPopup();
        }
        if (!_passwordPopupOpen.Peek())
        {
            OpenPasswordPopup();
        }
    }

    private void OpenPasswordPopup()
    {
        if (ViewModel is not { IsConnected: true, Bridge: not null } tab
            || VelaUiHost.MainSession is not { IsClosed: false } session || !ReferenceEquals(session.Arena, MountedArena)
            || RepositoryFactory() is not { } repository)
        {
            return;
        }
        if (_passwordSession is null)
        {
            _passwordSession = session;
            session.FrameRendered += PositionPasswordPopup;
        }
        DismissSuggestions(suppress: false);
        _passwordRequest?.Dispose();
        _passwordItems.Value = Array.Empty<SharedCredentialMetadata>();
        _passwordHighlight.Value = -1;
        _passwordStatus.Value = string.Empty;

        SharedPasswordFillRequest request = new(
            tab,
            () => _mounted && _passwordPopupOpen.Peek() && ReferenceEquals(ViewModel, tab));
        request.Expired += () => OnPasswordRequestExpired(request);
        _passwordRequest = request;

        _passwordWarning.Value = Strings.Get(request.SubmitsWithEnter ? "PasswordFill_Warning" : "PasswordFill_WarningNoEnter");
        _passwordPosition.Value = null;
        _passwordPopupOpen.Value = true;

        FireAndForget.Run(() => LoadPasswordItemsAsync(request, repository));
    }

    // 首帧只测量；异步加载列表、状态行换行或分屏缩放后，用新尺寸重新判断该往哪边展开。
    private void PositionPasswordPopup(FrameMetrics _)
    {
        if (!_passwordPopupOpen.Peek() || _termControl is not { } control || MountedArena is not { } arena
            || !arena.IsAlive(_passwordPopupNode) || !arena.IsAlive(_stageNode) || !arena.IsAlive(control.RootNode))
        {
            return;
        }
        LayoutRect popup = arena.GetBoxModel(_passwordPopupNode).BorderBox;
        LayoutRect stage = arena.GetBoxModel(_stageNode).BorderBox;
        if (popup.Width <= 0 || popup.Height <= 0 || stage.Width <= 0 || stage.Height <= 0)
        {
            return;
        }

        // 光标相对终端，弹层相对 stage。上下的缝都留在锚点上，翻转时也不压住提示行。
        LayoutRect terminal = arena.GetBoxModel(control.RootNode).BorderBox;
        LayoutRect cursor = control.GetCursorRect();
        LayoutRect anchor = new(terminal.X - stage.X + cursor.X, terminal.Y - stage.Y + cursor.Y - CursorPopupGap,
            cursor.Width, cursor.Height + 2f * CursorPopupGap);
        OverlayPlacementResult placement = OverlayPositioner.Compute(new OverlayPlacementRequest(
            anchor, popup.Width, popup.Height, new LayoutRect(0, 0, stage.Width, stage.Height),
            OverlayPlacement.BottomLeft, Offset: 0f, ViewportPadding: 0f));

        // 翻到上方时固定下沿，列表加载出来的那一帧也只会向上长。
        float y = placement.WasFlipped ? anchor.Y - stage.Height : anchor.Bottom;
        var position = (placement.PopupRect.X, y, placement.WasFlipped);
        if (_passwordPosition.Peek() != position)
        {
            _passwordPosition.Value = position;
        }
    }

    private async Task LoadPasswordItemsAsync(SharedPasswordFillRequest request, ISharedCredentialRepository repository)
    {
        IReadOnlyList<SharedCredentialMetadata> items;
        string? status = null;
        try
        {
            IReadOnlyList<SharedCredentialMetadata> all = await repository.ListMetadataAsync();
            items = [.. all.Where(static c => c.AuthMethod == AuthMethod.Password && c.HasPassword)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PasswordFillLog.LogWarning(ex, "Listing shared credentials failed");
            items = [];
            status = "PasswordFill_ReadFailed";
        }
        VelaUiDispatcher.Post(() =>
        {
            if (!ReferenceEquals(request, _passwordRequest))
            {
                return;
            }
            _passwordItems.Value = items;
            string? key = status ?? (items.Count == 0 ? "PasswordFill_Empty" : null);
            _passwordStatus.Value = key is null ? string.Empty : Strings.Get(key);
        });
    }

    private void HandlePasswordItemClick(SharedCredentialMetadata cred, RoutedEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        if (!_passwordBusy)
        {
            FillPassword(cred);
        }
    }

    private void FillPassword(SharedCredentialMetadata selected)
    {
        if (_passwordRequest is not { } request || RepositoryFactory() is not { } repository)
        {
            return;
        }
        _passwordHighlight.Value = -1;
        Task fill = FillSelectedPasswordAsync(request, repository, selected.Id);
        PasswordFillForTest = fill;
        FireAndForget.Run(() => fill);
    }

    private async Task FillSelectedPasswordAsync(
        SharedPasswordFillRequest request,
        ISharedCredentialRepository repository,
        Guid id)
    {
        _passwordBusy = true;
        PasswordFillResult result;
        try
        {
            result = await request.FillAsync(repository, id);
        }
        finally
        {
            _passwordBusy = false;
        }
        VelaUiDispatcher.Post(() =>
        {
            if (result != PasswordFillResult.Queued)
            {
                string key = result switch
                {
                    PasswordFillResult.Expired => "PasswordFill_Expired",
                    PasswordFillResult.InvalidPassword => "PasswordFill_Invalid",
                    PasswordFillResult.Unavailable => "PasswordFill_Unavailable",
                    _ => "PasswordFill_ReadFailed",
                };
                _passwordStatus.Value = Strings.Get(key);
                return;
            }
            ClosePasswordPopup(suppress: true);
            if (_termControl is { } control && _mounted)
            {
                control.Focus();
            }
        });
    }

    private bool HandlePasswordKey(RoutedEvent e, TerminalKey key)
    {
        if (!_passwordPopupOpen.Peek())
        {
            return false;
        }
        if (key == TerminalKey.Escape)
        {
            ClosePasswordPopup(suppress: true);
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }
        if (e.Modifiers != WowUI.Core.KeyModifiers.None)
        {
            return false;
        }
        if (key is TerminalKey.Down or TerminalKey.Up)
        {
            if (!_passwordBusy)
            {
                IReadOnlyList<SharedCredentialMetadata> items = _passwordItems.Peek();
                if (items.Count > 0)
                {
                    int cur = _passwordHighlight.Peek();
                    int delta = key == TerminalKey.Down ? +1 : -1;
                    int next = cur < 0
                        ? (delta > 0 ? 0 : items.Count - 1)
                        : (((cur + delta) % items.Count) + items.Count) % items.Count;
                    _passwordHighlight.Value = next;
                }
            }
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }
        if (key == TerminalKey.Enter)
        {
            if (_passwordBusy)
            {
                e.PreventDefault();
                e.StopPropagation();
                return true;
            }
            int idx = _passwordHighlight.Peek();
            IReadOnlyList<SharedCredentialMetadata> items = _passwordItems.Peek();
            if (idx >= 0 && idx < items.Count)
            {
                FillPassword(items[idx]);
                e.PreventDefault();
                e.StopPropagation();
                return true;
            }
        }
        return false;
    }

    internal void OpenSharedPasswordPicker()
    {
        if (_termControl is { } control)
        {
            control.Focus();
            OpenPasswordPopup();
        }
    }

    // ── 命令 / 目录补全弹层与幽灵建议 ────────────────────────────────────────

    private void OnSuggestVmDisconnected(object? sender, EventArgs e)
    {
        ClosePasswordPopup();
        DismissSuggestions(suppress: false);
    }

    private void DismissSuggestions(bool suppress)
    {
        InvalidateSuggestionQuery();
        CloseSuggestPopup(suppress);
        ClearGhost();
    }

    private void ClearGhost()
    {
        _ghostFull = null;
        _ghostSuggestion = null;
        _termControl?.ClearGhostSuggestion();
    }

    private void InvalidateSuggestionQuery()
    {
        ++_suggestSeq;
        _suggestDebounce?.Dispose();
        _suggestDebounce = null;
        _suggestCancellation?.Cancel();
        _suggestCancellation?.Dispose();
        _suggestCancellation = null;
    }

    private static CommandSuggestion[] FilterSuggestions(string input, IReadOnlyList<CommandSuggestion> items) =>
        [.. items.Where(item => item.Text.Length > input.Length && item.Text.StartsWith(input, StringComparison.Ordinal))];

    private string EffectiveInput() =>
        _observedVm?.InputTracker.CurrentInput
        ?? _observedVm?.InputTracker.TentativeRun
        ?? string.Empty;

    private bool IsInteractivePromptLine()
    {
        if (_termControl is null)
        {
            return false;
        }
        try
        {
            return InteractivePromptDetector.IsInteractivePrompt(
                _termControl.GetBufferLine(_termControl.CursorRow),
                EffectiveInput());
        }
        catch
        {
            return false;
        }
    }

    private void OnTrackedInputChanged()
    {
        InvalidateSuggestionQuery();
        ClosePasswordPopup(suppress: true);
        string input = EffectiveInput();
        if (input != _suppressedInput)
        {
            _suppressedInput = null;
        }
        if (_observedVm?.IsProgrammaticInput == true)
        {
            DismissSuggestions(suppress: true);
            return;
        }
        if (_termControl?.IsAlternateScreenActive == true
            || string.IsNullOrEmpty(input)
            || input == _suppressedInput
            || IsInteractivePromptLine())
        {
            DismissSuggestions(suppress: false);
            return;
        }
        if (TryShowDirectorySuggestions(input, forceList: false))
        {
            return;
        }

        if (!_suggestPopupOpen.Peek())
        {
            if (_suggestions.Count > 0)
            {
                CommandSuggestion[] filtered = FilterSuggestions(input, _suggestions);
                if (filtered.Length == 0)
                {
                    CloseSuggestPopup(suppress: false);
                    ClearGhost();
                }
                else
                {
                    _suggestions = filtered;
                    ApplyGhost(input, filtered);
                }
            }
            else if (_ghostFull is not { } full
                || full.Length <= input.Length
                || !full.StartsWith(input, StringComparison.Ordinal))
            {
                ClearGhost();
            }
        }
        _suggestDebounce = VelaUiDispatcher.RunOnce(TimeSpan.FromMilliseconds(SuggestDebounceMs), () =>
        {
            _suggestDebounce = null;
            string current = EffectiveInput();
            if (string.IsNullOrEmpty(current) || current == _suppressedInput)
            {
                return;
            }
            _ = UpdateSuggestionsAsync(current, 20, openPanel: _suggestPopupOpen.Peek());
        });
    }

    private bool TryShowDirectorySuggestions(string input, bool forceList)
    {
        if (_observedVm is not { DirectorySuggestions: { } directories } vm
            || vm.InputTracker.CurrentInput is null
            || directories.Parse(input) is not { } query)
        {
            LeaveDirectoryMode();
            return false;
        }
        _suggestNavigated = false;
        if (directories.TryGetSuggestions(query, MaxDirectoryItems, out IReadOnlyList<CommandSuggestion>? items))
        {
            if (items is not { Count: > 0 })
            {
                LeaveDirectoryMode();
                return false;
            }
            ShowDirectorySuggestions(query, items, forceList);
            return true;
        }
        CloseSuggestPopup(suppress: false);
        ClearGhost();
        _ = ShowDirectorySuggestionsWhenListedAsync(directories, query, forceList);
        return true;
    }

    private async Task ShowDirectorySuggestionsWhenListedAsync(
        DirectorySuggestionProvider directories,
        DirectoryQuery query,
        bool forceList)
    {
        int seq = _suggestSeq;
        var cancellation = new CancellationTokenSource();
        _suggestCancellation = cancellation;
        try
        {
            IReadOnlyList<CommandSuggestion>? items = await directories.GetSuggestionsAsync(query, MaxDirectoryItems, cancellation.Token);
            VelaUiDispatcher.Post(() =>
            {
                if (seq != _suggestSeq || query.Input != EffectiveInput())
                {
                    return;
                }
                if (items is { Count: > 0 })
                {
                    ShowDirectorySuggestions(query, items, forceList);
                    return;
                }
                _ = UpdateSuggestionsAsync(query.Input, 20, openPanel: forceList);
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_suggestCancellation, cancellation))
            {
                _suggestCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void ShowDirectorySuggestions(DirectoryQuery query, IReadOnlyList<CommandSuggestion> items, bool forceList)
    {
        string input = query.Input;
        if (input == _suppressedInput)
        {
            return;
        }
        if (_termControl is null || _termControl.IsAlternateScreenActive || IsInteractivePromptLine()
            || !_mounted || !_termControl.IsFocused)
        {
            CloseSuggestPopup(suppress: false);
            ClearGhost();
            return;
        }
        bool showList = forceList || items.Count > 1;
        if (!showList || (_suggestPopupOpen.Peek() && (!_directoryMode || _directoryListParent != query.Parent)))
        {
            CloseSuggestPopup(suppress: false);
        }
        _directoryMode = true;
        _suggestions = items;
        if (showList)
        {
            SetSuggestionList(items, 0);
            if (!_suggestPopupOpen.Peek())
            {
                LayoutRect cursor = _termControl.GetCursorRect(query.Name.Length);
                _suggestPopupX.Value = Math.Max(4f, cursor.X);
                _suggestPopupY.Value = Math.Max(4f, cursor.Y + cursor.Height + CursorPopupGap);
                _directoryListParent = query.Parent;
                _suggestPopupOpen.Value = true;
            }
        }
        ApplyGhost(input, [items[0]]);
    }

    private void LeaveDirectoryMode()
    {
        if (!_directoryMode)
        {
            return;
        }
        CloseSuggestPopup(suppress: false);
        ClearGhost();
    }

    private async Task UpdateSuggestionsAsync(string prefix, int max, bool openPanel)
    {
        if (_observedVm?.SuggestionProvider is not { } provider)
        {
            return;
        }
        InvalidateSuggestionQuery();
        int seq = _suggestSeq;
        var queryCancellation = new CancellationTokenSource();
        _suggestCancellation = queryCancellation;
        CancellationToken token = queryCancellation.Token;
        TerminalTabViewModel? owner = _observedVm;
        try
        {
            IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(prefix, max);
            if (!ReferenceEquals(owner, _observedVm) || token.IsCancellationRequested)
            {
                return;
            }
            VelaUiDispatcher.Post(() => ApplySuggestions(seq, prefix, items, openPanel));
        }
        catch
        {
            VelaUiDispatcher.Post(() =>
            {
                if (seq == _suggestSeq)
                {
                    CloseSuggestPopup(suppress: false);
                    ClearGhost();
                }
            });
        }
        finally
        {
            if (ReferenceEquals(_suggestCancellation, queryCancellation))
            {
                _suggestCancellation = null;
                queryCancellation.Dispose();
            }
        }
    }

    private void ApplySuggestions(int seq, string prefix, IReadOnlyList<CommandSuggestion> items, bool openPanel)
    {
        if (seq != _suggestSeq || prefix != EffectiveInput())
        {
            return;
        }
        if (_termControl?.IsAlternateScreenActive == true || IsInteractivePromptLine())
        {
            CloseSuggestPopup(suppress: false);
            ClearGhost();
            return;
        }
        if (!openPanel || _observedVm?.InputTracker.CurrentInput is null)
        {
            items = prefix.Length == 0 ? [] : FilterSuggestions(prefix, items);
        }
        if (items.Count == 0)
        {
            CloseSuggestPopup(suppress: false);
            ClearGhost();
            return;
        }
        string input = EffectiveInput();
        if (input == _suppressedInput || !_mounted || _termControl is { IsFocused: false })
        {
            CloseSuggestPopup(suppress: false);
            ClearGhost();
            return;
        }
        if (!openPanel)
        {
            CloseSuggestPopup(suppress: false);
            _suggestions = items;
            ApplyGhost(input, items);
            return;
        }
        ClearGhost();
        _suggestions = items;
        SetSuggestionList(items, 0);
        if (_termControl is not null)
        {
            LayoutRect cursor = _termControl.GetCursorRect(input.Length);
            _suggestPopupX.Value = Math.Max(4f, cursor.X);
            _suggestPopupY.Value = Math.Max(4f, cursor.Y + cursor.Height + CursorPopupGap);
        }
        _suggestPopupOpen.Value = true;
    }

    private void SetSuggestionList(IReadOnlyList<CommandSuggestion> items, int selectedIndex)
    {
        var rows = new SuggestionRow[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            rows[i] = new SuggestionRow(i, items[i]);
        }
        _suggestionRows.Value = rows;
        _suggestSelectedIndex.Value = items.Count > 0 ? Math.Clamp(selectedIndex, 0, items.Count - 1) : -1;
    }

    private void ApplyGhost(string input, IReadOnlyList<CommandSuggestion> items)
    {
        if (_termControl is null || input.Length == 0)
        {
            ClearGhost();
            return;
        }
        foreach (CommandSuggestion item in items)
        {
            if (item.Text.Length > input.Length && item.Text.StartsWith(input, StringComparison.Ordinal))
            {
                _ghostFull = item.Text;
                _ghostSuggestion = item;
                _termControl.SetGhostSuggestion(item.Text);
                return;
            }
        }
        ClearGhost();
    }

    private void CloseSuggestPopup(bool suppress)
    {
        if (suppress)
        {
            _suppressedInput = EffectiveInput();
        }
        _suggestPopupOpen.Value = false;
        _suggestionRows.Value = Array.Empty<SuggestionRow>();
        _suggestions = [];
        _directoryMode = false;
        _suggestNavigated = false;
        _directoryListParent = null;
    }

    private void HandleSuggestItemClick(int index, RoutedEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        _suggestSelectedIndex.Value = index;
        AcceptSuggestion();
    }

    private void PreviewTerminalKey(RoutedEvent e)
    {
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (HandlePasswordKey(e, key))
        {
            e.StopImmediatePropagation();
            return;
        }
        if (_suggestPopupOpen.Peek() && _termControl is { IsFocused: false })
        {
            DismissSuggestions(suppress: false);
            FocusTerminal();
        }
        if (HandleSuggestionKey(e, key))
        {
            e.StopImmediatePropagation();
            return;
        }
        PreviewGhostKey(e, key);
    }

    private void PreviewGhostKey(RoutedEvent e, TerminalKey key)
    {
        if (_ghostSuggestion is not { } candidate || e.Modifiers != WowUI.Core.KeyModifiers.None
            || key is not (TerminalKey.Right or TerminalKey.End)
            || _passwordPopupOpen.Peek()
            || _termControl is not { IsFocused: true, IsImeComposing: false, IsAlternateScreenActive: false, ScrollOffset: 0 } terminal
            || e.Target != terminal.RootNode
            || terminal.CurrentGhostRemainder() is not { Length: > 0 } remainder)
        {
            return;
        }

        e.PreventDefault();
        e.StopPropagation();
        e.StopImmediatePropagation();
        DismissSuggestions(suppress: false);
        if (!TryAcceptWithVariables(candidate))
        {
            terminal.WriteInput(terminal.SessionEncoding.GetBytes(remainder));
        }
    }

    private bool HandleSuggestionKey(RoutedEvent e, TerminalKey key)
    {
        if (key == TerminalKey.Enter && e.Modifiers == WowUI.Core.KeyModifiers.Alt)
        {
            if (!IsInteractivePromptLine() && _termControl?.IsAlternateScreenActive != true)
            {
                DismissSuggestions(suppress: false);
                _suppressedInput = null;
                if (!TryShowDirectorySuggestions(EffectiveInput(), forceList: true))
                {
                    _ = UpdateSuggestionsAsync(EffectiveInput(), 20, openPanel: true);
                }
            }
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }

        if (_directoryMode && _suggestPopupOpen.Peek())
        {
            return HandleDirectoryListKey(e, key);
        }

        if (!_suggestPopupOpen.Peek())
        {
            if (key is TerminalKey.Enter or TerminalKey.Tab)
            {
                DismissSuggestions(suppress: false);
            }
            return false;
        }

        if (key == TerminalKey.Down && e.Modifiers == WowUI.Core.KeyModifiers.None)
        {
            MoveSuggestion(+1);
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }
        if (key == TerminalKey.Up && e.Modifiers == WowUI.Core.KeyModifiers.None)
        {
            MoveSuggestion(-1);
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }
        if (key == TerminalKey.Escape && e.Modifiers == WowUI.Core.KeyModifiers.None)
        {
            DismissSuggestions(suppress: true);
            e.PreventDefault();
            e.StopPropagation();
            return true;
        }
        if (key == TerminalKey.C && e.Modifiers == WowUI.Core.KeyModifiers.Control)
        {
            DismissSuggestions(suppress: false);
            return false;
        }
        if (key == TerminalKey.Enter && e.Modifiers == WowUI.Core.KeyModifiers.None)
        {
            int idx = _suggestSelectedIndex.Peek();
            if (idx >= 0 && idx < _suggestions.Count && _suggestions[idx].Text != EffectiveInput())
            {
                AcceptSuggestion();
                e.PreventDefault();
                e.StopPropagation();
                return true;
            }
            DismissSuggestions(suppress: false);
            return false;
        }
        if (key == TerminalKey.Tab)
        {
            DismissSuggestions(suppress: false);
            return false;
        }
        return false;
    }

    private void MoveSuggestion(int delta)
    {
        if (_suggestions.Count == 0)
        {
            return;
        }
        int cur = _suggestSelectedIndex.Peek();
        int next = (((cur + delta) % _suggestions.Count) + _suggestions.Count) % _suggestions.Count;
        _suggestSelectedIndex.Value = next;
        if (_directoryMode)
        {
            ApplyGhost(EffectiveInput(), [_suggestions[next]]);
        }
    }

    private bool HandleDirectoryListKey(RoutedEvent e, TerminalKey key)
    {
        if (e.Modifiers != WowUI.Core.KeyModifiers.None)
        {
            if (key == TerminalKey.C && e.Modifiers == WowUI.Core.KeyModifiers.Control)
            {
                DismissSuggestions(suppress: false);
            }
            return false;
        }
        switch (key)
        {
            case TerminalKey.Tab:
                AcceptSuggestion();
                e.PreventDefault();
                e.StopPropagation();
                return true;
            case TerminalKey.Down:
                _suggestNavigated = true;
                MoveSuggestion(+1);
                e.PreventDefault();
                e.StopPropagation();
                return true;
            case TerminalKey.Up when _suggestNavigated:
                MoveSuggestion(-1);
                e.PreventDefault();
                e.StopPropagation();
                return true;
            case TerminalKey.Up:
                DismissSuggestions(suppress: true);
                return false;
            case TerminalKey.Enter when _suggestNavigated:
                AcceptSuggestion();
                e.PreventDefault();
                e.StopPropagation();
                return true;
            case TerminalKey.Enter:
                DismissSuggestions(suppress: false);
                return false;
            case TerminalKey.Escape:
                DismissSuggestions(suppress: true);
                e.PreventDefault();
                e.StopPropagation();
                return true;
            default:
                return false;
        }
    }

    private void AcceptSuggestion()
    {
        int idx = _suggestSelectedIndex.Peek();
        if (_termControl is null || idx < 0 || idx >= _suggestions.Count)
        {
            return;
        }
        CommandSuggestion suggestion = _suggestions[idx];
        DismissSuggestions(suppress: false);
        if (TryAcceptWithVariables(suggestion))
        {
            return;
        }
        WriteCompletion(suggestion.Text);
        if (_termControl is { IsFocused: false })
        {
            FocusTerminal();
        }
    }

    private void WriteCompletion(string text)
    {
        if (_termControl is null)
        {
            return;
        }
        string current = EffectiveInput();
        bool lineKnown = _observedVm?.InputTracker.CurrentInput is not null;
        if (!lineKnown && (current.Length == 0 || !text.StartsWith(current, StringComparison.Ordinal)))
        {
            return;
        }
        string payload = text.StartsWith(current, StringComparison.Ordinal)
            ? text[current.Length..]
            : new string('\x7f', current.Length) + text;
        if (payload.Length > 0)
        {
            _termControl.WriteInput(_termControl.SessionEncoding.GetBytes(payload));
        }
    }

    private bool TryAcceptWithVariables(CommandSuggestion suggestion)
    {
        if (!suggestion.HasVariables
            || _observedVm is not { QuickCommandTextResolver: { } resolve } vm
            || suggestion.Command is not { } command)
        {
            return false;
        }
        string inputBefore = EffectiveInput();
        QuickCommandAcceptForTest = AcceptWithVariablesAsync();
        return true;

        async Task AcceptWithVariablesAsync()
        {
            string? text = null;
            try
            {
                text = await resolve(command);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                VelaShellLog.LogWarning("Quick command variables prompt failed: {Error}", ex.Message);
            }
            VelaUiDispatcher.Post(() =>
            {
                if (text is not null
                    && ReferenceEquals(vm, _observedVm)
                    && vm.IsConnected
                    && EffectiveInput() == inputBefore)
                {
                    WriteCompletion(text);
                }
                if (ReferenceEquals(vm, _observedVm) && _mounted)
                {
                    FocusTerminal();
                }
            });
        }
    }

    // ── 终端内搜索栏 ──────────────────────────────────────────────────────────

    internal void OpenSearch()
    {
        if (_termControl is not null)
        {
            _searchAnchorRow = _termControl.ViewportTopRow;
            _searchEvictedBaseline = _termControl.EvictedScrollbackLines;
            if (_termControl.GetSingleLineSelectionForSearch() is { } selected)
            {
                _searchQuery.Value = selected;
            }
        }
        HideSearchWrapNotice();
        _searchBarVisible.Value = true;
        VelaUiDispatcher.Post(FocusSearchInput);
        RunSearch(jumpToHit: true);
    }

    private void CloseSearch()
    {
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        _searchOutputRefreshDebounce?.Dispose();
        _searchOutputRefreshDebounce = null;
        HideSearchWrapNotice();
        _searchBarVisible.Value = false;
        _searchMatches = [];
        _searchIndex = -1;
        _termControl?.ClearSearchHighlights();
        FocusTerminal();
    }

    private void FocusSearchInput()
    {
        if (MountedArena is not { } arena || _searchInputWrapNode.IsNone || !arena.IsAlive(_searchInputWrapNode))
        {
            return;
        }
        NodeId input = FindDescendantInput(arena, _searchInputWrapNode);
        if (!input.IsNone)
        {
            VelaUiHost.MainContext?.Focus.Focus(input);
        }
    }

    private static NodeId FindDescendantInput(NodeArena arena, NodeId root)
    {
        if (arena.GetTag(root) == ElementTag.Input)
        {
            return root;
        }
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindDescendantInput(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }

    private BufferSearchOptions CurrentSearchOptions => new(
        MatchCase: _searchMatchCase.Peek(),
        WholeWord: _searchWholeWord.Peek(),
        UseRegex: _searchUseRegex.Peek());

    private void ScheduleSearch()
    {
        _searchDebounce?.Dispose();
        _searchDebounce = VelaUiDispatcher.RunOnce(SearchDebounce, () =>
        {
            _searchDebounce = null;
            RunSearch(jumpToHit: true);
        });
    }

    private void OnSearchOutputUpdated()
    {
        if (!_searchBarVisible.Peek() || string.IsNullOrEmpty(_searchQuery.Peek()))
        {
            return;
        }
        if (_searchOutputRefreshDebounce is not null)
        {
            return;
        }
        _searchOutputRefreshDebounce = VelaUiDispatcher.RunOnce(SearchOutputRefreshDebounce, () =>
        {
            _searchOutputRefreshDebounce = null;
            RunSearch(jumpToHit: false);
        });
    }

    private void FlushPendingSearch()
    {
        if (_searchDebounce is not null)
        {
            _searchDebounce.Dispose();
            _searchDebounce = null;
            RunSearch(jumpToHit: true);
        }
    }

    private void RunSearch(bool jumpToHit)
    {
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        _searchOutputRefreshDebounce?.Dispose();
        _searchOutputRefreshDebounce = null;
        if (_termControl is null || !_searchBarVisible.Peek())
        {
            return;
        }

        string query = _searchQuery.Peek();
        long evictedNow = _termControl.EvictedScrollbackLines;
        long evictedDelta = Math.Max(0, evictedNow - _searchEvictedBaseline);
        _searchEvictedBaseline = evictedNow;
        if (evictedDelta > 0)
        {
            _searchAnchorRow = (int)Math.Max(0, _searchAnchorRow - evictedDelta);
        }

        IReadOnlyList<BufferSearchMatch> previousMatches = _searchMatches;
        int previousIndex = _searchIndex;

        BufferSearchResult result = _termControl.SearchBuffer(query, CurrentSearchOptions);
        if (result.RegexError)
        {
            _searchMatches = [];
            _searchIndex = -1;
            HideSearchWrapNotice();
            _searchCountError.Value = true;
            _searchCountText.Value = Strings.Get("Term_SearchInvalidRegex");
            _termControl.ClearSearchHighlights();
            return;
        }

        _searchMatches = result.Matches;
        if (jumpToHit)
        {
            _searchIndex = BufferSearchNavigator.SelectInitialIndex(_searchMatches, _searchAnchorRow);
            HideSearchWrapNotice();
        }
        else
        {
            _searchIndex = BufferSearchNavigator.ReconcileIndexAfterBufferUpdate(
                previousMatches,
                previousIndex,
                _searchMatches,
                _searchAnchorRow,
                evictedDelta);
        }
        ShowCurrentHit(scrollToHit: jumpToHit, timedOut: result.RegexTimedOut);
    }

    private void MoveHit(int delta)
    {
        FlushPendingSearch();
        if (_searchMatches.Count == 0)
        {
            return;
        }
        BufferSearchNavigator.StepResult step = BufferSearchNavigator.Step(_searchIndex, _searchMatches.Count, delta);
        _searchIndex = step.Index;
        if (step.Wrapped)
        {
            ShowSearchWrapNotice(delta >= 0
                ? Strings.Get("Term_SearchWrappedTop")
                : Strings.Get("Term_SearchWrappedBottom"));
        }
        else
        {
            HideSearchWrapNotice();
        }
        ShowCurrentHit(scrollToHit: true, timedOut: false);
        if (_searchIndex >= 0 && _searchIndex < _searchMatches.Count)
        {
            _searchAnchorRow = _searchMatches[_searchIndex].FirstRow;
            if (_termControl is not null)
            {
                _searchEvictedBaseline = _termControl.EvictedScrollbackLines;
            }
        }
    }

    private void ShowCurrentHit(bool scrollToHit, bool timedOut)
    {
        _searchCountError.Value = timedOut;
        _searchCountText.Value = timedOut && _searchMatches.Count == 0
            ? Strings.Get("Term_SearchRegexTimeout")
            : _searchMatches.Count == 0
                ? string.IsNullOrEmpty(_searchQuery.Peek()) ? string.Empty : Strings.Get("Term_NoMatches")
                : $"{_searchIndex + 1}/{_searchMatches.Count}";

        _termControl?.SetSearchMatchHighlights(_searchMatches, _searchIndex);
        if (scrollToHit && _searchIndex >= 0 && _searchIndex < _searchMatches.Count && _termControl is not null)
        {
            _navigatingSearchHit = true;
            try
            {
                _termControl.ShowMatch(_searchMatches[_searchIndex], scrollIfVisible: false);
            }
            finally
            {
                _navigatingSearchHit = false;
            }
        }
    }

    private void ShowSearchWrapNotice(string message)
    {
        _searchWrapNotice.Value = message;
        _searchWrapNoticeTimer?.Dispose();
        _searchWrapNoticeTimer = VelaUiDispatcher.RunOnce(SearchWrapNoticeDuration, HideSearchWrapNotice);
    }

    private void HideSearchWrapNotice()
    {
        _searchWrapNoticeTimer?.Dispose();
        _searchWrapNoticeTimer = null;
        _searchWrapNotice.Value = string.Empty;
    }

    private void HandleSearchQueryChange(string value)
    {
        _searchQuery.Value = value;
        ScheduleSearch();
    }

    private void HandleSearchSubmit(string _) => MoveHit(+1);

    private void HandleSearchBoxKeyDown(RoutedEvent e)
    {
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key == TerminalKey.Enter)
        {
            MoveHit(e.Modifiers.HasFlag(WowUI.Core.KeyModifiers.Shift) ? -1 : +1);
            e.PreventDefault();
            e.StopPropagation();
        }
        else if (key == TerminalKey.F3
            && (e.Modifiers is WowUI.Core.KeyModifiers.None or WowUI.Core.KeyModifiers.Shift))
        {
            MoveHit(e.Modifiers.HasFlag(WowUI.Core.KeyModifiers.Shift) ? -1 : +1);
            e.PreventDefault();
            e.StopPropagation();
        }
        else if (key == TerminalKey.Escape)
        {
            CloseSearch();
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void HandleToggleMatchCase() { _searchMatchCase.Value = !_searchMatchCase.Peek(); RunSearch(jumpToHit: true); }
    private void HandleToggleWholeWord() { _searchWholeWord.Value = !_searchWholeWord.Peek(); RunSearch(jumpToHit: true); }
    private void HandleToggleUseRegex() { _searchUseRegex.Value = !_searchUseRegex.Peek(); RunSearch(jumpToHit: true); }
    private void HandleSearchPrevClick() => MoveHit(-1);
    private void HandleSearchNextClick() => MoveHit(+1);
    private void HandleSearchCloseClick() => CloseSearch();

    // ── 覆盖式滚动条同步 ──────────────────────────────────────────────────────

    private void OnTerminalPaddingChanged() => SyncScrollBarGeometry();

    private void SyncScrollBarGeometry()
    {
        if (_termControl is null)
        {
            return;
        }
        _scrollBarWidth.Value = MathF.Max(8f, (float)_termControl.RightPadding);
    }

    private void OnTerminalScrollChanged()
    {
        ClosePasswordPopup();
        SyncScrollBar();
        if (_searchBarVisible.Peek() && !_navigatingSearchHit && _termControl is not null)
        {
            _searchAnchorRow = _termControl.ViewportTopRow;
            _searchEvictedBaseline = _termControl.EvictedScrollbackLines;
        }
    }

    private void SyncScrollBar()
    {
        if (_termControl is null)
        {
            _scrollBarVisible.Value = false;
            return;
        }
        int max = _termControl.MaxScrollOffset;
        if (max <= 0)
        {
            _scrollBarVisible.Value = false;
            return;
        }
        _scrollBarVisible.Value = true;
        float trackHeight = 300f;
        if (MountedArena is { } arena && !_scrollTrackNode.IsNone && arena.IsAlive(_scrollTrackNode))
        {
            float h = arena.GetBoxModel(_scrollTrackNode).BorderBox.Height;
            if (h > 20f)
            {
                trackHeight = h;
            }
        }
        int rows = Math.Max(1, _termControl.Rows);
        float ratio = Math.Clamp((float)rows / (rows + max), 0.08f, 1f);
        float thumbHeight = Math.Max(20f, trackHeight * ratio);
        float travel = Math.Max(1f, trackHeight - thumbHeight);
        float posFraction = 1f - Math.Clamp((float)_termControl.ScrollOffset / max, 0f, 1f);
        _scrollThumbHeight.Value = thumbHeight;
        _scrollThumbTop.Value = posFraction * travel;
    }

    private void HandleScrollTrackPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 0 || MountedArena is not { } arena || _scrollTrackNode.IsNone || !arena.IsAlive(_scrollTrackNode))
        {
            return;
        }
        _draggingScrollThumb = true;
        _scrollPointerId = e.PointerId;
        arena.SetPointerCapture(_scrollTrackNode, e.PointerId);
        ApplyScrollTrackPointer(e.PointerY);
        e.StopPropagation();
    }

    private void HandleScrollTrackPointerMove(RoutedEvent e)
    {
        if (_draggingScrollThumb && e.PointerId == _scrollPointerId)
        {
            ApplyScrollTrackPointer(e.PointerY);
            e.StopPropagation();
        }
    }

    private void HandleScrollTrackPointerUp(RoutedEvent e)
    {
        if (!_draggingScrollThumb || e.PointerId != _scrollPointerId)
        {
            return;
        }
        ReleaseScrollTrackPointer(e.PointerId);
    }

    private void HandleScrollTrackLostCapture(RoutedEvent _)
    {
        if (_draggingScrollThumb)
        {
            ReleaseScrollTrackPointer(_scrollPointerId);
        }
    }

    private void ReleaseScrollTrackPointer(int pointerId)
    {
        _draggingScrollThumb = false;
        _scrollPointerId = 0;
        if (MountedArena is { } arena && !_scrollTrackNode.IsNone && arena.IsAlive(_scrollTrackNode)
            && arena.HasPointerCapture(_scrollTrackNode, pointerId))
        {
            arena.ReleasePointerCapture(_scrollTrackNode, pointerId);
        }
    }

    private void ApplyScrollTrackPointer(float pointerY)
    {
        if (_termControl is null || MountedArena is not { } arena || _scrollTrackNode.IsNone || !arena.IsAlive(_scrollTrackNode))
        {
            return;
        }
        LayoutRect box = arena.GetBoxModel(_scrollTrackNode).BorderBox;
        if (box.Height <= 1f)
        {
            return;
        }
        int max = _termControl.MaxScrollOffset;
        if (max <= 0)
        {
            return;
        }
        float localY = Math.Clamp(pointerY - box.Y, 0f, box.Height);
        float fraction = localY / box.Height;
        _termControl.ScrollOffset = max - (int)Math.Round(fraction * max);
    }

    // ── 根事件与焦点 ──────────────────────────────────────────────────────────

    private void OnTerminalLostFocus()
    {
        ClosePasswordPopup();
        DismissSuggestions(suppress: false);
    }

    private void HandleTerminalHostPointerDown(RoutedEvent _)
    {
        if (_suggestPopupOpen.Peek())
        {
            DismissSuggestions(suppress: false);
        }
    }

    private void HandleRootPointerDown(RoutedEvent _) => FocusTerminal();

    private void HandleRootKeyDown(RoutedEvent e)
    {
        if (e.IsPropagationStopped || e.IsDefaultPrevented)
        {
            return;
        }

        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);

        if ((ShortcutKeymapService.Resolve()?.Current ?? ShortcutKeymap.Default).Matches("search.terminal", e))
        {
            OpenSearch();
            e.PreventDefault();
            e.StopPropagation();
            return;
        }
        if (_searchBarVisible.Peek()
            && key == TerminalKey.F3
            && (e.Modifiers is WowUI.Core.KeyModifiers.None or WowUI.Core.KeyModifiers.Shift))
        {
            MoveHit(e.Modifiers.HasFlag(WowUI.Core.KeyModifiers.Shift) ? -1 : +1);
            e.PreventDefault();
            e.StopPropagation();
            return;
        }
        if (key == TerminalKey.Escape && _searchBarVisible.Peek())
        {
            CloseSearch();
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        if (ViewModel is { } vm)
        {
            if (key == TerminalKey.Escape && e.Modifiers == WowUI.Core.KeyModifiers.None && vm.ShowDisconnectedOverlay)
            {
                vm.RequestClose();
                e.PreventDefault();
                e.StopPropagation();
                return;
            }
            if (vm.ConnectionStatus == SessionStatus.Disconnected)
            {
                bool reconnect = (key == TerminalKey.Enter && e.Modifiers == WowUI.Core.KeyModifiers.None)
                    || (key == TerminalKey.R && e.Modifiers == WowUI.Core.KeyModifiers.Control);
                if (reconnect)
                {
                    vm.RequestReconnect();
                    e.PreventDefault();
                    e.StopPropagation();
                    return;
                }
            }
        }

        // 回退快捷键（当焦点落在外层视图而非 VelaTerminalControl 时）
        if (_termControl is not { IsFocused: true })
        {
            ShortcutKeyModifiers mods = MapShortcutModifiers(e.Modifiers);
            KeyCode code = MapShortcutKey(key);
            if (code != KeyCode.None)
            {
                ShortcutAction action = _shortcutService.Resolve(mods, code, ShortcutContext.Terminal);
                switch (action)
                {
                    case ShortcutAction.Copy:
                        if (_termControl is not null)
                        {
                            _ = _termControl.CopyAsync();
                        }
                        e.PreventDefault();
                        e.StopPropagation();
                        return;
                    case ShortcutAction.Paste:
                        if (_termControl is not null)
                        {
                            _ = _termControl.PasteAsync();
                        }
                        e.PreventDefault();
                        e.StopPropagation();
                        return;
                    case ShortcutAction.SendInterrupt:
                        if (_termControl?.TryCopyOnCtrlC() != true)
                        {
                            ViewModel?.TerminalEmulator.WriteInput([0x03]);
                        }
                        e.PreventDefault();
                        e.StopPropagation();
                        return;
                    case ShortcutAction.NewTab:
                    case ShortcutAction.CloseTab:
                    case ShortcutAction.NextTab:
                    case ShortcutAction.PreviousTab:
                    case ShortcutAction.OpenSettings:
                        if (ExecuteGlobalShortcut(action))
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            return;
                        }
                        break;
                }
            }
        }
    }

    private void HandleRootTextInput(RoutedEvent e)
    {
        if (_termControl is { IsFocused: true }
            || FilePaneKeys.IsInTextInput(MountedArena, e.Target)
            || string.IsNullOrEmpty(e.Text)
            || ViewModel is not { } vm)
        {
            return;
        }
        vm.TerminalEmulator.WriteInput(vm.TerminalEmulator.SessionEncoding.GetBytes(e.Text));
        e.PreventDefault();
        e.StopPropagation();
    }

    private static bool ExecuteGlobalShortcut(ShortcutAction action)
    {
        if (VelaUiHost.MainViewModel is not { } vm)
        {
            return false;
        }
        switch (action)
        {
            case ShortcutAction.NewTab:
                return vm.Commands.Execute("session.new");
            case ShortcutAction.CloseTab:
                vm.CloseActiveTabCommand.Execute().Subscribe(_ => { }, _ => { });
                return true;
            case ShortcutAction.NextTab:
                vm.NextTabCommand.Execute().Subscribe(_ => { }, _ => { });
                return true;
            case ShortcutAction.PreviousTab:
                vm.PreviousTabCommand.Execute().Subscribe(_ => { }, _ => { });
                return true;
            case ShortcutAction.OpenSettings:
                vm.OpenSettingsCommand.Execute().Subscribe(_ => { }, _ => { });
                return true;
            default:
                return false;
        }
    }

    /// <summary>把键盘焦点交给终端模拟器控件。</summary>
    public void FocusTerminal()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        VelaUiDispatcher.Post(() =>
        {
            if (_passwordPopupOpen.Peek()
                || !ReferenceEquals(ViewModel, vm)
                || !_mounted
                || (VelaUiHost.MainViewModel is { } main && !ReferenceEquals(main.ActiveTerminalTab, vm)))
            {
                return;
            }
            _termControl?.Focus();
        });
    }

    // ── 按钮动作 ──────────────────────────────────────────────────────────────

    private static void HandleOpenChannelManagerClick() => MainWindow.Current?.OpenChannelManager();
    private void HandleToggleSyncPauseClick() => ViewModel?.ToggleSyncPauseCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleLeaveSyncChannelClick() => ViewModel?.LeaveSyncChannelCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCloseSyncChannelClick() => ViewModel?.CloseSyncChannelCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCloseTabClick() => ViewModel?.CloseTabCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCopyErrorClick() => ViewModel?.CopyErrorCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleAllowAlgorithmsClick() => ViewModel?.AllowAlgorithmsCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleReconnectClick() => ViewModel?.ReconnectCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleDismissOverlayClick() => ViewModel?.DismissDisconnectedOverlayCommand.Execute().Subscribe(_ => { }, _ => { });

    private static async Task CopyToClipboardAsync(string text)
    {
        if (VelaUiHost.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private static ShortcutKeyModifiers MapShortcutModifiers(WowUI.Core.KeyModifiers mods)
    {
        ShortcutKeyModifiers result = ShortcutKeyModifiers.None;
        if (mods.HasFlag(WowUI.Core.KeyModifiers.Control)) result |= ShortcutKeyModifiers.Ctrl;
        if (mods.HasFlag(WowUI.Core.KeyModifiers.Shift)) result |= ShortcutKeyModifiers.Shift;
        if (mods.HasFlag(WowUI.Core.KeyModifiers.Alt)) result |= ShortcutKeyModifiers.Alt;
        if (mods.HasFlag(WowUI.Core.KeyModifiers.Meta)) result |= ShortcutKeyModifiers.Meta;
        return result;
    }

    private static KeyCode MapShortcutKey(TerminalKey key) => key switch
    {
        TerminalKey.C => KeyCode.C,
        TerminalKey.V => KeyCode.V,
        TerminalKey.T => KeyCode.T,
        TerminalKey.W => KeyCode.W,
        TerminalKey.Tab => KeyCode.Tab,
        TerminalKey.OemComma => KeyCode.Comma,
        _ => KeyCode.None,
    };
}
