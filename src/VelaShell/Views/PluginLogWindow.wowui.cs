using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 插件日志窗口(插件管理页每行的「查看日志」): 只读显示插件日志尾部,
/// 支持筛选、自动滚底、复制、清屏、刷新与打开所在文件夹。
/// </summary>
public partial class PluginLogWindow
{
    private static readonly ILogger Log = AppLog.For("PluginLogWindow");

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<string> _filterText = new(string.Empty);
    private readonly ArcScopedState<bool> _autoScroll = new(true);
    private readonly ArcScopedState<bool> _cleared = new(false);
    private readonly ArcScopedState<float> _scrollOffsetY = new(0f);

    private NodeId _rootNode = NodeId.None;
    private SecondaryTitleBar? _titleBar;
    private IDisposable? _chromeHook;
    private IDisposable? _win32ChromeHook;
    private PluginLogViewModel? _viewModel;

    /// <summary>构造无参插件日志窗口。</summary>
    public PluginLogWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造插件日志窗口。</summary>
    public PluginLogWindow(PluginLogViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的插件日志视图模型。</summary>
    public PluginLogViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }
            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
                WindowSession?.Window.SetTitle(_viewModel.Title);
            }
            _cleared.Value = false;
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as PluginLogViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开插件日志窗口并立刻加载一次尾部。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        string title = _viewModel?.Title ?? Strings.Get("PluginManager_ViewLog");
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 820,
            height: 560,
            minWidth: 520f,
            minHeight: 320f,
            owner: owner);
        if (session is not null)
        {
            AttachSessionChrome(session);
        }
        FireAndForget.Run(RefreshAsync);
        return session;
    }

    internal void AttachSessionChrome(WowUIDesktopSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        DetachSessionChrome();
        _chromeHook = WindowChrome.Apply(session, WindowChromeKind.Tool, _rootNode);
        _win32ChromeHook = Win32WindowChrome.Attach(
            session,
            maximizeButtonRectProvider: () => _titleBar?.GetMaximizeButtonRect(),
            setMaximizeHover: hovered => _titleBar?.SetMaximizeNcHover(hovered));
        BumpRevision();
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    /// <summary>重读尾部日志并在开启自动滚动时定位到底部。</summary>
    internal async Task RefreshAsync()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        if (VelaUiDispatcher.CheckAccess())
        {
            _cleared.Value = false;
        }
        else
        {
            VelaUiDispatcher.Post(() => _cleared.Value = false);
        }
        await vm.RefreshAsync();
        void ApplyAfterRefresh()
        {
            BumpRevision();
            if (_autoScroll.Peek())
            {
                ScrollToBottom();
            }
        }
        if (VelaUiDispatcher.CheckAccess())
        {
            ApplyAfterRefresh();
        }
        else
        {
            VelaUiDispatcher.Post(ApplyAfterRefresh);
        }
    }

    private static string FilterPlaceholder => LocalizedStrings.Instance["Sftp_FilterPlaceholder"];
    private static string CopyLabel => LocalizedStrings.Instance["Copy"];
    private static string ClearLabel => LocalizedStrings.Instance["CommandHistory_ClearAll"];
    private static string RefreshLabel => LocalizedStrings.Instance["Refresh"];
    private static string OpenFolderLabel => LocalizedStrings.Instance["PluginLog_OpenFolder"];
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;

    private string TitleText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Title ?? LocalizedStrings.Instance["PluginManager_ViewLog"];
        }
    }

    private string SubtitleText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Subtitle ?? string.Empty;
        }
    }

    private string EmptyText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.EmptyText ?? LocalizedStrings.Instance["PluginLog_Empty"];
        }
    }

    private bool IsLoading
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsLoading == true;
        }
    }

    private bool CanOpenFolder
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.CanOpenFolder == true;
        }
    }

    private string FilterText => _filterText.Value;
    private bool AutoScroll => _autoScroll.Value;
    private float ScrollOffsetY => _scrollOffsetY.Value;

    private string DisplayedLogText
    {
        get
        {
            _ = _vmRevision.Value;
            if (_cleared.Value)
            {
                return string.Empty;
            }
            string raw = _viewModel?.Text ?? string.Empty;
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }
            string query = _filterText.Value.Trim();
            if (query.Length == 0)
            {
                return raw;
            }
            string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var matched = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(lines[i]);
                }
            }
            return string.Join('\n', matched);
        }
    }

    private bool IsDisplayEmpty => string.IsNullOrEmpty(DisplayedLogText);

    private void HandleFilterChanged(string value)
    {
        _filterText.Value = value ?? string.Empty;
        if (_autoScroll.Peek())
        {
            ScrollToBottom();
        }
    }

    private void HandleAutoScrollChanged(bool value)
    {
        _autoScroll.Value = value;
        if (value)
        {
            ScrollToBottom();
        }
    }

    private void HandleScroll(float _, float y) => _scrollOffsetY.Value = y;

    private void HandleCopy() => FireAndForget.Run(async () =>
    {
        string text = DisplayedLogText;
        if (!string.IsNullOrEmpty(text))
        {
            await VelaUiHost.Clipboard.SetTextAsync(text);
        }
    });

    private static void HandleCodeCopied(string text) => FireAndForget.Run(async () =>
    {
        if (!string.IsNullOrEmpty(text))
        {
            await VelaUiHost.Clipboard.SetTextAsync(text);
        }
    });

    private void HandleClear()
    {
        _cleared.Value = true;
        _scrollOffsetY.Value = 0f;
    }

    private void HandleRefresh() => FireAndForget.Run(RefreshAsync);

    private void HandleOpenFolder()
    {
        if (_viewModel?.Directory is not { Length: > 0 } directory)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.LogWarning("Open plugin log directory {Directory} failed: {Error}", directory, ex.Message);
        }
    }

    private void ScrollToBottom()
    {
        string text = DisplayedLogText;
        if (string.IsNullOrEmpty(text))
        {
            _scrollOffsetY.Value = 0f;
            return;
        }
        int lineCount = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lineCount++;
            }
        }
        _scrollOffsetY.Value = MathF.Max(0f, (lineCount * 20f) - 240f);
    }

    private void HandleSubtitlePointerDown(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || MountedArena is not { } arena || evt.Target.IsNone || !arena.IsAlive(evt.Target))
        {
            return;
        }
        NodeId cur = evt.Target;
        while (!cur.IsNone && arena.IsAlive(cur) && cur != _rootNode)
        {
            ElementTag tag = arena.GetTag(cur);
            if (tag is ElementTag.Button or ElementTag.Input)
            {
                return;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        BeginHeaderDrag(evt);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (_filterText.Peek().Length > 0)
            {
                _filterText.Value = string.Empty;
            }
            else
            {
                RequestClose();
            }
        }
    }

    private void HandleClosed()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _filterText.Attach(ref disposables);
        _autoScroll.Attach(ref disposables);
        _cleared.Attach(ref disposables);
        _scrollOffsetY.Attach(ref disposables);
    }

    private void DetachSessionChrome()
    {
        _win32ChromeHook?.Dispose();
        _win32ChromeHook = null;
        _chromeHook?.Dispose();
        _chromeHook = null;
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (WindowSession is { } session)
        {
            AttachSessionChrome(session);
        }
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        DetachSessionChrome();
        base.OnUnmounting();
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
}
