using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReactiveUI.Primitives;
using VelaShell.Controls.Controls;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
using VelaShell.Core.Diagnostics;
using VelaShell.Core.Import;
using VelaShell.Core.Layouts;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Processes;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.PluginSdk;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.Services.ZModem;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>应用主窗口：自绘无边框标题栏、侧边栏、停靠终端工作区、文件浏览器与全部浮层/工具窗口调度器。</summary>
public partial class MainWindow
{
    private static readonly ILogger ConnectLog = AppLog.For("Connect");
    private static readonly ILogger CredLog = AppLog.For("Cred");
    private static readonly ILogger SecretsLog = AppLog.For("Secrets");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    private const string ProcessManagerLayoutKey = "processManager";
    private const string TraceRouteLayoutKey = "traceRoute";
    private const string ResourceMonitorLayoutKey = "resourceMonitor";
    private const string PluginManagerLayoutKey = "pluginManager";
    private const string LayoutTemplatesLayoutKey = "layoutTemplates";
    private const string ChannelManagerLayoutKey = "channelManager";
    private const string CommandHistoryLayoutKey = "commandHistory";
    private const string ConnectionInfoLayoutKey = "connectionInfo";
    private const string HealthCheckLayoutKey = "healthCheck";

    private const float SidebarRailWidth = 40f;
    private const float SidebarMinWidth = 180f;
    private const float SidebarMaxWidth = 520f;
    private const float MinFileRowHeight = 120f;
    private const double MinUiFontSize = 9d;
    private const double MaxUiFontSize = 24d;

    /// <summary>当前活动主窗口实例（供子视图触发频道管理、资料编辑等）。</summary>
    internal static MainWindow? Current { get; private set; }

    private readonly WowUIDesktopSession? _session;
    private readonly MainWindowPlacement? _placement;
    private readonly ShortcutKeymapService? _keymapService;
    private readonly SemaphoreSlim _connectPromptGate = new(1, 1);

    private readonly Dictionary<Guid, ProcessManagerView> _processManagers = [];
    private readonly Dictionary<Guid, ResourceMonitorWindow> _resourceMonitors = [];
    private readonly Dictionary<string, TraceRouteWindow> _traceWindows = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<TerminalTabViewModel, SshConnectionInfoWindow> _connectionInfoWindows = [];
    private LayoutTemplatesWindow? _layoutTemplatesWindow;
    private CommandHistoryWindow? _commandHistoryWindow;
    private SessionHealthCheckWindow? _healthCheckWindow;
    private ChannelManagerWindow? _channelManagerWindow;
    private PluginManagerWindow? _pluginManagerWindow;
    private SettingsView? _settingsWindow;

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<float> _sidebarWidth = new(260f);
    private readonly ArcScopedState<bool> _sidebarOnRight = new(false);
    private readonly ArcScopedState<float> _fileRowHeight = new(360f);
    private readonly ArcScopedState<string> _imagePath = new(string.Empty);
    private readonly ArcScopedState<float> _imageOpacity = new(1f);
    private readonly ArcScopedState<float> _scrimOpacity = new(0.85f);
    private readonly ArcScopedState<bool> _contentCovered = new(false);
    private readonly ArcScopedState<bool> _showResizeGrips = new(false);
    private readonly ArcScopedState<bool> _newTabMenuOpen = new(false);
    private readonly ArcScopedState<float> _newTabMenuX = new(0f);
    private readonly ArcScopedState<float> _newTabMenuY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _newTabMenuItems = new(Array.Empty<ArcMenuItem>());

    private NodeId _rootNode = NodeId.None;
    private NodeId _contentAreaNode = NodeId.None;
    private NodeId _dockHostNode = NodeId.None;
    private NodeId _splitterCaptureNode = NodeId.None;

    private TitleBarView? _titleBar;
    private SidebarView? _sidebar;
    private LockScreenView? _lockScreen;
    private DockWorkspaceControl? _dockHost;
    private MainWindowViewModel? _observedVm;
    private DockWorkspace? _tabRenameHooked;

    private float _lastExpandedSidebarWidth = 260f;
    private float _lastMeasuredContentWidth;
    private float _lastMeasuredSidebarWidth;
    private bool _draggingSidebarSplitter;
    private bool _draggingFileSplitter;
    private int _splitterPointerId;
    private float _splitterStartPos;
    private float _splitterStartSize;

    private bool _forceClose;
    private bool _confirmationInProgress;
    private bool _standaloneSftpShutdownInProgress;
    private bool _standaloneSftpShutdownComplete;
    private bool _openedInitialized;
    private bool _startupAppearanceApplied;
    private AppSettings? _settings;
    private ISettingsService? _settingsService;
    private ISettingsPreviewService? _previewService;

    /// <summary>无参构造。</summary>
    public MainWindow()
    {
        _keymapService = ShortcutKeymapService.Resolve();
        Current = this;
    }

    /// <summary>使用指定主视图模型与 WowUI 桌面会话构造主窗口。</summary>
    public MainWindow(MainWindowViewModel viewModel, WowUIDesktopSession session)
        : this()
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(session);
        ViewModel = viewModel;
        _session = session;
        _placement = new MainWindowPlacement(session);
    }

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public MainWindowViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal IWindowChromeController? WindowController => _session?.Window ?? VelaUiHost.MainSession?.Window;

    internal string BackgroundImagePath => _imagePath.Value;
    internal bool HasBackgroundScrim => BackgroundImagePath.Length != 0;
    internal float BackgroundImageOpacity => _imageOpacity.Value;
    internal float ScrimOpacity => _scrimOpacity.Value;
    internal float ContentOpacity => _contentCovered.Value ? 0f : 1f;
    internal bool ShowResizeGrips => _showResizeGrips.Value;
    internal bool SidebarOnRight => _sidebarOnRight.Value;
    internal float FileRowHeightPx => _fileRowHeight.Value;

    internal bool IsSidebarCollapsed { get { _ = _rev.Value; return ViewModel?.Sidebar.IsCollapsed == true; } }
    internal float SidebarWidthPx => IsSidebarCollapsed ? SidebarRailWidth : _sidebarWidth.Value;
    internal bool IsFileBrowserVisible { get { _ = _rev.Value; return ViewModel?.FileBrowser.IsVisible == true; } }
    internal float AiReservedWidthPx { get { _ = _rev.Value; return (float)(ViewModel?.AiAssistant.ReservedWidth ?? 0d); } }
    internal bool IsCommandPaletteOpen { get { _ = _rev.Value; return ViewModel?.CommandPalette.IsOpen == true; } }
    internal bool IsTunnelPanelOpen { get { _ = _rev.Value; return ViewModel?.IsTunnelPanelOpen == true; } }
    internal bool IsXServerPanelOpen { get { _ = _rev.Value; return ViewModel?.XServer.IsPanelOpen == true; } }
    internal bool IsNotificationPanelOpen { get { _ = _rev.Value; return ViewModel?.IsNotificationPanelOpen == true; } }
    internal bool IsLockScreenVisible { get { _ = _rev.Value; return ViewModel?.IsLockScreenVisible == true; } }

    internal SidebarViewModel? SidebarVm { get { _ = _rev.Value; return ViewModel?.Sidebar; } }
    internal FileBrowserViewModel? FileBrowserVm { get { _ = _rev.Value; return ViewModel?.FileBrowser; } }
    internal AiAssistantRegionViewModel? AiAssistantVm { get { _ = _rev.Value; return ViewModel?.AiAssistant; } }
    internal StatusBarViewModel? StatusBarVm { get { _ = _rev.Value; return ViewModel?.StatusBar; } }
    internal CommandPaletteViewModel? CommandPaletteVm { get { _ = _rev.Value; return ViewModel?.CommandPalette; } }
    internal FileTransferViewModel? FileTransferVm { get { _ = _rev.Value; return ViewModel?.FileTransfer; } }
    internal TunnelPanelViewModel? TunnelPanelVm { get { _ = _rev.Value; return ViewModel?.TunnelPanel; } }
    internal XServerToggleViewModel? XServerVm { get { _ = _rev.Value; return ViewModel?.XServer; } }
    internal NotificationPanelViewModel? NotificationPanelVm { get { _ = _rev.Value; return ViewModel?.NotificationPanel; } }
    internal ToastHostViewModel? ToastsVm { get { _ = _rev.Value; return ViewModel?.Toasts; } }

    internal bool NewTabMenuOpen => _newTabMenuOpen.Value;
    internal float NewTabMenuX => _newTabMenuX.Value;
    internal float NewTabMenuY => _newTabMenuY.Value;
    internal IReadOnlyList<ArcMenuItem> NewTabMenuItems => _newTabMenuItems.Value;

    // ── 生命周期与构建 ────────────────────────────────────────────────────────

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _sidebarWidth.Attach(ref disposables);
        _sidebarOnRight.Attach(ref disposables);
        _fileRowHeight.Attach(ref disposables);
        _imagePath.Attach(ref disposables);
        _imageOpacity.Attach(ref disposables);
        _scrimOpacity.Attach(ref disposables);
        _contentCovered.Attach(ref disposables);
        _showResizeGrips.Value = WindowChrome.ShouldShowResizeGrips(WindowController, WindowChromeKind.Main);
        _showResizeGrips.Attach(ref disposables);
        _newTabMenuOpen.Attach(ref disposables);
        _newTabMenuX.Attach(ref disposables);
        _newTabMenuY.Attach(ref disposables);
        _newTabMenuItems.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (_session is { } session)
        {
            disposables.Add(WindowChrome.Apply(session, WindowChromeKind.Main, _rootNode));
            disposables.Add(Win32WindowChrome.Attach(
                session,
                maximizeButtonRectProvider: () => _titleBar?.GetMaximizeButtonRect(),
                setMaximizeHover: hovered => _titleBar?.SetMaximizeNcHover(hovered)));

            void OnWindowStateChanged(WindowVisualState state)
            {
                ViewModel?.StatusMetrics.SetSuspended(state == WindowVisualState.Minimized);
                bool show = WindowChrome.ShouldShowResizeGrips(session.Window, WindowChromeKind.Main);
                if (VelaUiDispatcher.CheckAccess())
                {
                    _showResizeGrips.Value = show;
                }
                else
                {
                    VelaUiDispatcher.Post(() => _showResizeGrips.Value = show);
                }
            }
            session.Window.WindowStateChanged += OnWindowStateChanged;
            disposables.Add(new ActionDisposable(() => session.Window.WindowStateChanged -= OnWindowStateChanged));

            session.Closing += OnSessionClosing;
            disposables.Add(new ActionDisposable(() => session.Closing -= OnSessionClosing));

            session.FrameRendered += OnMainWindowFrameRendered;
            disposables.Add(new ActionDisposable(() => session.FrameRendered -= OnMainWindowFrameRendered));
        }

        NodeArena builtArena = ctx.Arena;
        if (!_rootNode.IsNone && builtArena.IsAlive(_rootNode))
        {
            builtArena.AddEventListener(_rootNode, EventKind.LostPointerCapture, HandleShellLostPointerCapture);
            disposables.Add(new ActionDisposable(() =>
            {
                EndShellSplitterDrag();
                if (builtArena.IsAlive(_rootNode))
                {
                    builtArena.RemoveEventListener(_rootNode, EventKind.LostPointerCapture, HandleShellLostPointerCapture);
                }
            }));
        }

        if (_sidebar is { } sidebar)
        {
            sidebar.OpenConnectionProfileRequested += OnOpenConnectionProfileRequested;
            sidebar.RecentConnectRequested += OnSidebarRecentConnectRequested;
            sidebar.SettingsRequested += OnSidebarSettingsRequested;
            sidebar.PluginsRequested += OnSidebarPluginsRequested;
            sidebar.ImportSessionsRequested += OnSidebarImportSessionsRequested;
            sidebar.ChannelManagerRequested += OnSidebarChannelManagerRequested;
            disposables.Add(new ActionDisposable(() =>
            {
                sidebar.OpenConnectionProfileRequested -= OnOpenConnectionProfileRequested;
                sidebar.RecentConnectRequested -= OnSidebarRecentConnectRequested;
                sidebar.SettingsRequested -= OnSidebarSettingsRequested;
                sidebar.PluginsRequested -= OnSidebarPluginsRequested;
                sidebar.ImportSessionsRequested -= OnSidebarImportSessionsRequested;
                sidebar.ChannelManagerRequested -= OnSidebarChannelManagerRequested;
            }));
        }

        MountDockWorkspace(ctx.Arena, ref disposables);

        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
        disposables.Add(new ActionDisposable(() =>
        {
            BindViewModel(null);
            _channelManagerWindow?.Close();
            _placement?.Dispose();
            if (_settingsService is { } settings)
            {
                settings.SettingsSaved -= OnSettingsSavedForWindow;
                _settingsService = null;
            }
            if (_previewService is { } preview)
            {
                preview.PreviewRequested -= OnSettingsPreviewedForWindow;
                preview.BackgroundOpacityPreviewRequested -= OnBackgroundOpacityPreviewedForWindow;
                _previewService = null;
            }
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }
        }));

        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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

    private void MountDockWorkspace(NodeArena arena, ref DisposableBag disposables)
    {
        if (_dockHostNode.IsNone || !arena.IsAlive(_dockHostNode))
        {
            return;
        }
        var dock = new DockWorkspaceControl();
        dock.NewTabRequested += pane => ViewModel?.OpenNewTabInPane(pane);
        if (LocalShellCatalog.DetectShells().Count > 0)
        {
            dock.NewTabMenuRequested += ShowNewTabMenu;
        }
        dock.OpenChannelManagerRequested += OpenChannelManager;
        dock.TabRenameCompleted += RestoreFocusAfterTabRename;
        dock.Mount(arena, _dockHostNode);
        _dockHost = dock;
        disposables.Add(new ActionDisposable(() =>
        {
            dock.Unmount(arena);
            _dockHost = null;
        }));
    }

    private void BindViewModel(MainWindowViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            if (_lockScreenHooked is { } lockedVm)
            {
                lockedVm.LockScreenVisibilityChanged -= OnLockScreenVisibilityChanged;
                _lockScreenHooked = null;
            }
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.FileBrowser.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Sidebar.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.CommandPalette.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.AiAssistant.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.XServer.PropertyChanged -= OnVmPropertyChanged;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.FileBrowser.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Sidebar.PropertyChanged += OnVmPropertyChanged;
            _observedVm.CommandPalette.PropertyChanged += OnVmPropertyChanged;
            _observedVm.AiAssistant.PropertyChanged += OnVmPropertyChanged;
            _observedVm.XServer.PropertyChanged += OnVmPropertyChanged;

            if (_dockHost is not null)
            {
                MainWindowViewModel vm = _observedVm;
                _dockHost.Workspace = vm.Layout;
                _dockHost.NewTabToolTip = vm.NewTabToolTip;
                _dockHost.EmptyWorkspaceContentFactory = () => new EmptyWorkspaceView(vm.EmptyWorkspace);
            }

            RestoreAiRegion();
            UpdateAiRegionSize();
            HookLockScreen();
            HookTabRename();
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.NewTabToolTip) && _dockHost is not null && ViewModel is { } vm)
        {
            string? tip = vm.NewTabToolTip;
            if (VelaUiDispatcher.CheckAccess())
            {
                _dockHost.NewTabToolTip = tip;
            }
            else
            {
                VelaUiDispatcher.Post(() =>
                {
                    if (_dockHost is not null)
                    {
                        _dockHost.NewTabToolTip = tip;
                    }
                });
            }
        }
        if (ReferenceEquals(sender, ViewModel?.Sidebar)
            && e.PropertyName == nameof(SidebarViewModel.IsCollapsed))
        {
            VelaUiDispatcher.Post(UpdateAiRegionSize);
        }
        BumpRevision();
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    // ── 首帧初始化（App.cs 触发） ─────────────────────────────────────────────

    /// <summary>在首帧渲染完成后一次性完成事件接线、设置加载与会话恢复。</summary>
    internal void NotifyOpened()
    {
        if (_openedInitialized)
        {
            return;
        }
        _openedInitialized = true;
        StartupTrace.Mark("WindowOpened");
        FireAndForget.Run(InitializeOnOpenedAsync);
    }

    private async Task InitializeOnOpenedAsync()
    {
        IServiceProvider? services = VelaUiHost.Services;
        if (ViewModel is { } vm)
        {
            vm.TerminalSearchRequested += OnTerminalSearchRequested;
            vm.SharedPasswordFillRequested += OnSharedPasswordFillRequested;
            vm.TerminalFocusRequested += (_, _) => FocusActiveTerminal(vm);
            vm.CloseConfirmer = (title, body) => MessageDialog.ConfirmAsync(
                title,
                body,
                confirmText: Strings.Get("Main_CloseTabConfirmAction"),
                cancelText: Strings.Cancel,
                kind: MessageDialogKind.Warning,
                danger: true,
                owner: _session);
            vm.XServer.ConfirmStopAsync = clients => MessageDialog.ConfirmAsync(
                Strings.Get("XServer_StopConfirmTitle"),
                Strings.Format("XServer_StopConfirmMessage", clients),
                confirmText: Strings.Get("XServer_Stop"),
                cancelText: Strings.Cancel,
                kind: MessageDialogKind.Warning,
                danger: true,
                owner: _session);
            vm.NewConnectionDialog = () => OpenProfileDialogAsync(null);
            vm.SettingsRequested += (_, _) => FireAndForget.Run(() => OpenSettingsAsync());
            vm.SettingsSectionRequested += (_, section) => FireAndForget.Run(() => OpenSettingsAsync(section));
            vm.ExternalUrlRequested += (_, url) => OpenExternalUrl(url);
            vm.InteractiveAuthenticator = PromptCredentialsAsync;
            vm.FtpCertificateTrustPrompt = (profile, cert) => PromptCertificateTrustAsync(
                profile.Host, cert.Subject, cert.Issuer, cert.ExpiresOn, cert.Thumbprint, cert.PolicyErrors);
            vm.PluginCertificateTrustPrompt = (profile, cert) => PromptCertificateTrustAsync(
                profile.Host, cert.Subject, cert.Issuer, cert.ExpiresOn, cert.Thumbprint, cert.PolicyErrors);
            vm.ConnectionFailureReporter = ReportConnectionFailureAsync;
            if (services?.GetService<Infrastructure.Plugins.Protocols.PluginProtocolRegistry>() is { } proposalRegistry)
            {
                proposalRegistry.ConnectionProposalHandler = ProposeConnectionAsync;
            }
            vm.MultilinePasteConfirmer = ConfirmMultilinePasteAsync;
            vm.ZModemDownloadFolderPicker = PromptForZModemDownloadFolderAsync;
            vm.ZModemUploadFilePicker = PromptForZModemUploadFilesAsync;
            vm.QuickCommandVariablePrompt = (name, template, initial) =>
                QuickCommandVariablesPrompt.ShowAsync(name, template, initial, _session);
            vm.QuickCommandMultilineConfirmer = ConfirmQuickCommandMultilineAsync;
            vm.CommandRerunConfirmer = ConfirmCommandRerunMultilineAsync;
            vm.AllowAlgorithmsConfirmer = (title, body) => MessageDialog.ConfirmAsync(
                title,
                body,
                confirmText: Strings.Get("SshAlgoFix_ConfirmAction"),
                kind: MessageDialogKind.Warning,
                owner: _session);
            vm.RemoteEditDraftConfirmer = (title, body, confirmText) => MessageDialog.ConfirmAsync(
                title,
                body,
                confirmText: confirmText,
                kind: MessageDialogKind.Warning,
                owner: _session);
            vm.ExportBufferRequested += (_, _) => FireAndForget.Run(() => ExportTerminalBufferAsync(vm));
            vm.DiagnosticsRequested += profile => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenDiagnosticsDialogAsync(profile)));
            vm.ProcessManagerRequested += (sessionId, label) => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenProcessManagerAsync(sessionId, label)));
            vm.ResourceMonitorRequested += (sessionId, label) => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenResourceMonitorAsync(sessionId, label)));
            vm.LayoutTemplates.Dialogs = new LayoutTemplateDialogs(_session);
            vm.LayoutTemplates.ManagerRequested += () => VelaUiDispatcher.Post(() => FireAndForget.Run(() => ShowLayoutTemplatesWindowAsync(vm.LayoutTemplates)));
            vm.CommandHistoryRequested += () => VelaUiDispatcher.Post(() => FireAndForget.Run(() => ShowCommandHistoryWindowAsync(vm)));
            vm.TraceRouteRequested += (host, label) => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenTraceRouteAsync(vm, host, label)));
            vm.ConnectionInfoRequested += tab => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenConnectionInfoAsync(vm, tab)));
            vm.HealthCheckRequested += profiles => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles)));

            if (vm.Sidebar.SessionTree is { } tree)
            {
                tree.ConnectRequested += profile => VelaUiDispatcher.Post(() => FireAndForget.Run(() => vm.TryConnectProfileAsync(profile)));
                tree.EditRequested += profile => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenProfileDialogAsync(profile)));
                tree.OpenSftpRequested += profile => VelaUiDispatcher.Post(() => FireAndForget.Run(() => vm.OpenSftpForProfileAsync(profile)));
                tree.DualSftpFilter = vm.CanOpenInDualSftp;
                tree.OpenDualSftpRequested += (left, right) => VelaUiDispatcher.Post(() => FireAndForget.Run(() => vm.OpenDualSftpDocumentAsync(left, right)));
                tree.PortForwardRequested += profile => VelaUiDispatcher.Post(() => vm.OpenTunnelPanel(profile));
                tree.DiagnoseRequested += profile => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenDiagnosticsDialogAsync(profile)));
                tree.HealthCheckRequested += profiles => VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles)));
                tree.DisconnectRequested += profile =>
                    VelaUiDispatcher.Post(() =>
                    {
                        foreach (TerminalTabViewModel tab in vm.TerminalTabs
                            .Where(t => t.Profile?.Id == profile.Id && t.ConnectionStatus == SessionStatus.Connected)
                            .ToList())
                        {
                            tab.DisconnectCommand.Execute().Subscribe(_ => { }, _ => { });
                        }
                    });
                tree.ConfirmDeleteGroup = ConfirmDeleteGroupAsync;
                if (services is not null)
                {
                    new SessionTreeActions(_session, vm, services).Attach(tree);
                }
            }

            _ = vm.ShowLockScreenAtStartupAsync();
            await vm.InitializeAsync();
        }

        if (services?.GetService<ISettingsService>() is { } settingsService)
        {
            _settingsService = settingsService;
            settingsService.SettingsSaved += OnSettingsSavedForWindow;
            if (services.GetService<ISettingsPreviewService>() is { } previewService)
            {
                _previewService = previewService;
                previewService.PreviewRequested += OnSettingsPreviewedForWindow;
                previewService.BackgroundOpacityPreviewRequested += OnBackgroundOpacityPreviewedForWindow;
            }
            try
            {
                AppSettings loadedSettings = await settingsService.GetSnapshotAsync();
                bool appearanceChanged = !_startupAppearanceApplied || !HasSameWindowAppearance(_settings, loadedSettings);
                _settings = loadedSettings;
                if (appearanceChanged)
                {
                    ApplyWindowAppearance(loadedSettings);
                }
                if (!_startupAppearanceApplied)
                {
                    RestoreAiRegion();
                }
                _keymapService?.Update(_settings.Shortcuts);
            }
            catch
            {
                // 设置读取失败不影响窗口本身。
            }
            await RestoreSessionsAsync(_settings);
        }
    }

    // ── 窗口级键盘快捷键拦截（App.cs VirtualKeyDown 钩子调用） ──────────────

    /// <summary>
    /// 处理窗口级快捷键、分屏 Alt+方向移焦与聚焦终端时的 <c>Tab</c> 透传。
    /// 返回 <see langword="true" /> 表示按键已被消费，不再交由 WowUI 默认焦点循环处理。
    /// </summary>
    internal bool TryHandleWindowVirtualKeyDown(VirtualKey key, KeyModifiers modifiers)
    {
        if (ViewModel is not { } vm)
        {
            return false;
        }
        TerminalKey termKey = TerminalKeyExtensions.FromKeyCode((ushort)key);
        bool lockedOrRenaming = vm.IsLockScreenVisible || vm.Layout.IsRenamingTab;

        if (!lockedOrRenaming)
        {
            ShortcutKeymap keymap = _keymapService?.Current ?? ShortcutKeymap.Default;
            string? commandId = ShortcutKeyBindings.MatchWindowCommand(keymap, termKey, modifiers);
            if (commandId is not null && vm.ExecuteShortcut(commandId))
            {
                return true;
            }

            // 分屏 Alt+方向移焦：仅在存在多个窗格且焦点不在文件栏时拦截。
            if (modifiers == KeyModifiers.Alt && vm.Layout.HasMultipleGroups && vm.RunCommand is not null)
            {
                NodeId focused = VelaUiHost.MainContext?.Focus.FocusedNode ?? NodeId.None;
                if (!FilePaneKeys.OwnsPaneNavigationKey(MountedArena, focused, termKey, modifiers))
                {
                    string? paneCmd = termKey switch
                    {
                        TerminalKey.Left => "pane.focus.left",
                        TerminalKey.Right => "pane.focus.right",
                        TerminalKey.Up => "pane.focus.up",
                        TerminalKey.Down => "pane.focus.down",
                        _ => null,
                    };
                    if (paneCmd is not null)
                    {
                        vm.RunCommand.Execute(paneCmd).Subscribe(_ => { }, _ => { });
                        return true;
                    }
                }
            }
        }

        // 终端持有焦点时，Tab 必须直达终端 PTY（用于 shell 补全），不让 WowUI 焦点循环抢走。
        if (key == VirtualKey.Tab && !lockedOrRenaming && VelaUiHost.MainContext is { } ctx)
        {
            NodeId focused = ctx.Focus.FocusedNode;
            if (!focused.IsNone
                && vm.ActiveTerminalTab?.TerminalEmulator is VelaTerminalControl activeTerm
                && !activeTerm.RootNode.IsNone
                && focused == activeTerm.RootNode)
            {
                var routed = new RoutedEvent(EventKind.KeyDown, focused)
                {
                    KeyCode = (ushort)key,
                    Modifiers = modifiers,
                };
                _ = ctx.Arena.DispatchEvent(routed);
                return true;
            }
        }

        return false;
    }

    // ── 启动外观与热更新 ──────────────────────────────────────────────────────

    internal void ApplyStartupAppearance(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        ApplyWindowAppearance(settings);
        RestoreAiRegion();
        _startupAppearanceApplied = true;
    }

    private void ApplyWindowAppearance(AppSettings settings)
    {
        AppearanceOptions a = settings.Appearance;
        ApplySidebarPosition(a.SidebarPosition == "right");
        ViewModel?.ApplyTabBarPosition(a);
        ApplyBackgroundAppearance(a);
        ApplyUiFontTokens(a);
    }

    private static bool HasSameWindowAppearance(AppSettings? left, AppSettings right)
    {
        if (left is null)
        {
            return false;
        }
        AppearanceOptions a = left.Appearance;
        AppearanceOptions b = right.Appearance;
        return a.WindowOpacityPercent == b.WindowOpacityPercent
            && string.Equals(a.SidebarPosition, b.SidebarPosition, StringComparison.Ordinal)
            && string.Equals(a.TabBarPosition, b.TabBarPosition, StringComparison.Ordinal)
            && string.Equals(a.BackgroundImagePath, b.BackgroundImagePath, StringComparison.Ordinal)
            && a.BackgroundImageOpacity == b.BackgroundImageOpacity
            && a.ContentBackgroundOpacity == b.ContentBackgroundOpacity
            && string.Equals(a.UiFont, b.UiFont, StringComparison.Ordinal)
            && a.UiFontSize == b.UiFontSize;
    }

    /// <summary>将界面字体与基准字号同步到 <see cref="VelaUiHost.ThemeState" />。</summary>
    internal static void ApplyUiFontTokens(AppearanceOptions a)
    {
        float fontSize = (float)Math.Clamp(a.UiFontSize, MinUiFontSize, MaxUiFontSize);
        string uiFont = a.UiFont?.Trim() ?? string.Empty;
        bool useDefault = string.IsNullOrEmpty(uiFont) || string.Equals(uiFont, "Inter", StringComparison.OrdinalIgnoreCase);
        string family = useDefault
            ? VelaShell.Controls.Themes.VelaEmbeddedFonts.DefaultUiFontStack
            : $"{uiFont}, Segoe UI, Microsoft YaHei, sans-serif";
        string mono = useDefault
            ? VelaShell.Controls.Themes.VelaEmbeddedFonts.DefaultUiMonoFontStack
            : family;
        VelaUiHost.ThemeState.ApplyFontSettings(fontSize, family, mono);
    }

    private void ApplyBackgroundAppearance(AppearanceOptions a)
    {
        string path = a.BackgroundImagePath?.Trim() ?? string.Empty;
        bool active = path.Length > 0 && File.Exists(path);
        _imagePath.Value = active ? Path.GetFullPath(path) : string.Empty;
        ApplyBackgroundOpacities(a.BackgroundImageOpacity, a.ContentBackgroundOpacity);
        ViewModel?.ApplyTerminalBackgroundOpacityToAllTabs(active ? 0d : 1d);
    }

    private void ApplySidebarPosition(bool right)
    {
        if (_sidebarOnRight.Peek() == right)
        {
            return;
        }
        _sidebarOnRight.Value = right;
        _sidebar?.SetRailEdge(right);
    }

    private void RestoreAiRegion()
    {
        if (ViewModel is { } vm && _settings is { } settings)
        {
            vm.AiAssistant.Restore(settings.Appearance.AiPanelWidth, settings.Appearance.AiPanelPinned);
        }
    }

    private void OnMainWindowFrameRendered(WowUI.Rendering.Abstractions.FrameMetrics _)
    {
        if (MountedArena is not { } arena || _contentAreaNode.IsNone || !arena.IsAlive(_contentAreaNode))
        {
            return;
        }
        float contentWidth = arena.GetBoxModel(_contentAreaNode).BorderBox.Width;
        float sidebarWidth = SidebarWidthPx;
        if (contentWidth <= 0f)
        {
            return;
        }
        if (MathF.Abs(contentWidth - _lastMeasuredContentWidth) > 0.5f
            || MathF.Abs(sidebarWidth - _lastMeasuredSidebarWidth) > 0.5f)
        {
            UpdateAiRegionSize();
        }
    }

    private void UpdateAiRegionSize()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        double width = 1280d;
        float sidebarWidth = SidebarWidthPx;
        if (MountedArena is { } arena && !_contentAreaNode.IsNone && arena.IsAlive(_contentAreaNode))
        {
            float measured = arena.GetBoxModel(_contentAreaNode).BorderBox.Width;
            if (measured > 0f)
            {
                width = measured;
                _lastMeasuredContentWidth = measured;
                _lastMeasuredSidebarWidth = sidebarWidth;
            }
        }
        vm.AiAssistant.SetAvailableWidth(
            width - sidebarWidth - 410d,
            Math.Max(0d, width - AiAssistantRegionViewModel.RailWidth - 5d));
    }

    private void OnSettingsSavedForWindow(AppSettings settings) =>
        VelaUiDispatcher.Post(() =>
        {
            _settings = settings;
            ApplyWindowAppearance(settings);
        });

    private void OnSettingsPreviewedForWindow(AppSettings settings) =>
        VelaUiDispatcher.Post(() => ApplyWindowAppearance(settings));

    private void OnBackgroundOpacityPreviewedForWindow((int Image, int Content) v) =>
        VelaUiDispatcher.Post(() => ApplyBackgroundOpacities(v.Image, v.Content));

    private void ApplyBackgroundOpacities(int image, int content)
    {
        _imageOpacity.Value = Math.Clamp(image, 0, 100) / 100f;
        _scrimOpacity.Value = Math.Clamp(content, 0, 100) / 100f;
    }

    // ── 分隔条拖动与无边框缩放抓取区 ──────────────────────────────────────────

    private void HandleSidebarSplitterPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 0 || IsSidebarCollapsed)
        {
            return;
        }
        _draggingSidebarSplitter = true;
        _splitterPointerId = e.PointerId;
        _splitterStartPos = e.PointerX;
        _splitterStartSize = _sidebarWidth.Peek();
        if (MountedArena is { } arena)
        {
            if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
            {
                arena.SetPointerCapture(_rootNode, e.PointerId);
                _splitterCaptureNode = _rootNode;
            }
            VelaCursorDesignSystem.SetDragCursor(arena, CursorKind.ResizeEW);
        }
        e.StopPropagation();
    }

    private void HandleFileSplitterPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 0 || !IsFileBrowserVisible)
        {
            return;
        }
        _draggingFileSplitter = true;
        _splitterPointerId = e.PointerId;
        _splitterStartPos = e.PointerY;
        _splitterStartSize = _fileRowHeight.Peek();
        if (MountedArena is { } arena)
        {
            if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
            {
                arena.SetPointerCapture(_rootNode, e.PointerId);
                _splitterCaptureNode = _rootNode;
            }
            VelaCursorDesignSystem.SetDragCursor(arena, CursorKind.ResizeNS);
        }
        e.StopPropagation();
    }

    private void HandleShellPointerMove(RoutedEvent e)
    {
        if (_draggingSidebarSplitter)
        {
            float delta = e.PointerX - _splitterStartPos;
            if (_sidebarOnRight.Peek())
            {
                delta = -delta;
            }
            float next = Math.Clamp(_splitterStartSize + delta, SidebarMinWidth, SidebarMaxWidth);
            _sidebarWidth.Value = next;
            _lastExpandedSidebarWidth = next;
            UpdateAiRegionSize();
        }
        else if (_draggingFileSplitter)
        {
            float delta = _splitterStartPos - e.PointerY;
            float next = Math.Clamp(_splitterStartSize + delta, MinFileRowHeight, 720f);
            _fileRowHeight.Value = next;
        }
    }

    private void HandleShellPointerUp(RoutedEvent _) => EndShellSplitterDrag();

    private void HandleShellLostPointerCapture(RoutedEvent _) => EndShellSplitterDrag();

    private void EndShellSplitterDrag()
    {
        bool wasDragging = _draggingSidebarSplitter || _draggingFileSplitter;
        _draggingSidebarSplitter = false;
        _draggingFileSplitter = false;
        if (MountedArena is { } arena)
        {
            if (!_splitterCaptureNode.IsNone
                && arena.IsAlive(_splitterCaptureNode)
                && arena.HasPointerCapture(_splitterCaptureNode, _splitterPointerId))
            {
                arena.ReleasePointerCapture(_splitterCaptureNode, _splitterPointerId);
            }
            if (wasDragging)
            {
                VelaCursorDesignSystem.ClearDragCursor(arena);
            }
        }
        _splitterCaptureNode = NodeId.None;
        _splitterPointerId = 0;
    }

    private void HandleResizeGripPointerDown(WindowResizeEdge edge, RoutedEvent e)
    {
        if (e.PointerButton != 0 || WindowController is not { } controller)
        {
            return;
        }
        if (controller.WindowState == WindowVisualState.Normal)
        {
            controller.BeginResizeDrag(edge);
            e.StopPropagation();
        }
    }

    private void HandleCloseCommandPalette() =>
        ViewModel?.CommandPalette.CloseCommand.Execute().Subscribe(_ => { }, _ => { });

    // ── 关闭链路与退出状态持久化 ──────────────────────────────────────────────

    /// <summary>托盘「退出」/关闭确认后的强制退出：跳过托盘拦截与确认弹窗。</summary>
    public void ForceClose()
    {
        _forceClose = true;
        (_session ?? VelaUiHost.MainSession)?.PostClose();
    }

    /// <summary>窗口关闭拦截链路：最小化到托盘 → 关闭前确认 → 持久化窗口几何与会话 → 独立 SFTP 清理。</summary>
    public void OnSessionClosing(WindowClosingEventArgs e)
    {
        AppSettings? settings = _settings;
        bool userInitiated = e.Reason == WindowCloseReason.User;
        if (!_forceClose && userInitiated && settings is not null)
        {
            if (settings.General.MinimizeToTray && VelaUiHost.TrayIconActive)
            {
                e.Cancel = true;
                WindowController?.Minimize();
                VelaUiHost.NotifyTrayHidden();
                return;
            }
            if (settings.General.ConfirmBeforeClose && HasOpenTabs())
            {
                e.Cancel = true;
                if (!_confirmationInProgress)
                {
                    _confirmationInProgress = true;
                    FireAndForget.Run(ConfirmCloseAsync);
                }
                return;
            }
        }

        PersistWindowBounds(settings);
        if (!_standaloneSftpShutdownComplete
            && ViewModel is { } vm
            && vm.HasPendingStandaloneSftpDocuments())
        {
            e.Cancel = true;
            if (!_standaloneSftpShutdownInProgress)
            {
                _standaloneSftpShutdownInProgress = true;
                FireAndForget.Run(() => CloseStandaloneSftpDocumentsAndRetryAsync(vm));
            }
        }
    }

    private async Task CloseStandaloneSftpDocumentsAndRetryAsync(MainWindowViewModel vm)
    {
        try
        {
            await vm.CloseStandaloneSftpDocumentsAsync();
        }
        catch
        {
        }
        finally
        {
            _standaloneSftpShutdownComplete = true;
            _standaloneSftpShutdownInProgress = false;
            ForceClose();
        }
    }

    private bool HasOpenTabs() => ViewModel?.Layout.AllDocuments().Any() == true;

    private async Task ConfirmCloseAsync()
    {
        try
        {
            bool confirmed = await MessageDialog.ConfirmAsync(
                Strings.Get("Main_CloseConfirmTitle"),
                Strings.Get("Main_CloseConfirmBody"),
                owner: _session);
            if (confirmed)
            {
                ForceClose();
            }
        }
        finally
        {
            _confirmationInProgress = false;
        }
    }

    private void PersistWindowBounds(AppSettings? settings)
    {
        if (ViewModel is { } vm)
        {
            try
            {
                vm.PersistSidebarStateAsync().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
        if (_settingsService is null || settings is null)
        {
            return;
        }
        try
        {
            if (ViewModel is { } aiVm)
            {
                settings.Appearance.AiPanelWidth = aiVm.AiAssistant.PreferredWidth;
                settings.Appearance.AiPanelPinned = aiVm.AiAssistant.IsPinned;
            }
            if (settings.Appearance.StartupWindowState == "remember")
            {
                _placement?.SaveTo(settings.Appearance);
            }
            if (settings.General.RestoreSessionsOnStartup && ViewModel is { } sessionVm)
            {
                settings.General.LastOpenProfileIds =
                [
                    .. sessionVm.TerminalTabs
                        .Where(t => t is { IsConnected: true, Profile: { } p } && p.Id != Guid.Empty)
                        .Select(t => t.Profile!.Id)
                        .Concat(
                            sessionVm.Layout
                                .AllDocuments()
                                .OfType<SftpDocument>()
                                .Select(document => document.ViewModel.Profile.Id)
                                .Where(id => id != Guid.Empty))
                        .Distinct(),
                ];
                try
                {
                    LayoutTemplate? layout = settings.General.RestoreLayoutOnStartup
                        ? sessionVm.LayoutTemplates.CaptureSessionLayout()
                        : null;
                    sessionVm.LayoutTemplates.SaveSessionLayoutAsync(layout).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    VelaShellLog.LogWarning("Saving the session layout failed: {Error}", ex.Message);
                }
            }
            _settingsService.SaveSettingsAsync(settings).GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    // ── 会话恢复 ──────────────────────────────────────────────────────────────

    private async Task RestoreSessionsAsync(AppSettings? settings)
    {
        if (settings?.General.RestoreSessionsOnStartup != true || ViewModel is not { } vm)
        {
            return;
        }
        if (settings.General.RestoreLayoutOnStartup)
        {
            bool restored = await vm.LayoutTemplates.RestoreSessionLayoutAsync();
            if (restored)
            {
                return;
            }
        }
        if (settings.General.LastOpenProfileIds.Count == 0
            || VelaUiHost.Services?.GetService<ISessionRepository>() is not { } repository)
        {
            return;
        }

        var profiles = new List<SessionProfile>(settings.General.LastOpenProfileIds.Count);
        foreach (Guid profileId in settings.General.LastOpenProfileIds.Distinct())
        {
            try
            {
                SessionProfile? profile = await repository.GetSessionAsync(profileId);
                if (profile is not null)
                {
                    profiles.Add(profile);
                }
            }
            catch
            {
            }
        }

        await Task.WhenAll(profiles.Select(async profile =>
        {
            try
            {
                await vm.TryConnectProfileAsync(profile);
            }
            catch
            {
            }
        }).ToList());
    }

    // ── 终端动作调度 ──────────────────────────────────────────────────────────

    private void OnTerminalSearchRequested(object? sender, EventArgs e) =>
        TerminalTabView.FindMounted(ViewModel?.ActiveTerminalTab)?.OpenSearch();

    private void OnSharedPasswordFillRequested(object? sender, EventArgs e) =>
        TerminalTabView.FindMounted(ViewModel?.ActiveTerminalTab)?.OpenSharedPasswordPicker();

    private static void FocusActiveTerminal(MainWindowViewModel vm) =>
        TerminalTabView.FindMounted(vm.ActiveTerminalTab)?.FocusTerminal();

    private void HookTabRename()
    {
        DockWorkspace? next = ViewModel?.Layout;
        if (ReferenceEquals(next, _tabRenameHooked))
        {
            return;
        }
        if (_tabRenameHooked is not null)
        {
            _tabRenameHooked.IsRenamingTabChanged -= OnTabRenameEditingChanged;
        }
        _tabRenameHooked = next;
        if (_tabRenameHooked is not null)
        {
            _tabRenameHooked.IsRenamingTabChanged += OnTabRenameEditingChanged;
        }
    }

    private void OnTabRenameEditingChanged(bool _) { }

    internal void RestoreFocusAfterTabRename()
    {
        if (ViewModel is { IsLockScreenVisible: false } vm)
        {
            FocusActiveTerminal(vm);
        }
    }

    // ── 侧边栏回调 ────────────────────────────────────────────────────────────

    private void OnOpenConnectionProfileRequested(object? sender, EventArgs e) => FireAndForget.Run(() => OpenProfileDialogAsync(null));
    private void OnSidebarRecentConnectRequested(object? sender, RecentConnectionEntry entry) => ViewModel?.TryConnectRecentAsync(entry);
    private void OnSidebarSettingsRequested(object? sender, EventArgs e) => FireAndForget.Run(() => OpenSettingsAsync());
    private void OnSidebarPluginsRequested(object? sender, EventArgs e) => OpenPluginManager();
    private void OnSidebarImportSessionsRequested(object? sender, EventArgs e) => FireAndForget.Run(OpenSessionImportDialogAsync);
    private void OnSidebarChannelManagerRequested(object? sender, EventArgs e) => OpenChannelManager();

    // ── 对话框与工具窗口启动器 ────────────────────────────────────────────────

    private async Task OpenSessionImportDialogAsync()
    {
        if (ViewModel is not { } mainVm || VelaUiHost.Services is not { } services)
        {
            return;
        }
        List<ISessionImportService> importServices = [.. services.GetServices<ISessionImportService>()];
        if (importServices.Count == 0)
        {
            return;
        }
        await SessionTreeActions.WarnIfImportingWhileLockedAsync(services, mainVm);
        SessionImportOutcome? outcome = await SessionImportView.ShowAsync(new SessionImportViewModel(importServices), _session);
        if (outcome is { Imported: > 0 })
        {
            await mainVm.RefreshSessionTreeAsync();
        }
    }

    private async Task<bool> ProposeConnectionAsync(PluginSdk.Workspaces.WorkspaceConnectionProposal proposal)
    {
        var profile = new SessionProfile
        {
            Id = Guid.NewGuid(),
            Name = proposal.Name,
            Host = proposal.Host,
            Port = proposal.Port,
            Username = proposal.Username,
            Password = proposal.Password,
            AuthMethod = AuthMethod.Password,
            ConnectionType = ConnectionType.Plugin,
            PluginProtocolId = proposal.WorkspaceId,
            PluginSettings = new Dictionary<string, string>(proposal.Settings, StringComparer.Ordinal),
            RememberPassword = proposal.Password.Length > 0,
        };
        await OpenProfileDialogAsync(profile);
        if (VelaUiHost.Services?.GetService<ISessionRepository>() is not { } repository)
        {
            return false;
        }
        IReadOnlyList<SessionProfile> saved = await repository.GetAllSessionsAsync();
        return saved.Any(candidate => candidate.Id == profile.Id);
    }

    /// <summary>从审计日志等其他窗口打开一条连接配置的编辑框。</summary>
    internal Task EditProfileAsync(SessionProfile profile, WowUIDesktopSession? owner = null) =>
        OpenProfileDialogAsync(profile, owner);

    private static bool IsTypedSecret(string? value) =>
        !string.IsNullOrEmpty(value) && !StoredSecret.IsUnreadable(value);

    private async Task<bool> OpenProfileDialogAsync(SessionProfile? existing, WowUIDesktopSession? owner = null)
    {
        if (ViewModel is not { } mainVm || VelaUiHost.Services is not { } services)
        {
            return false;
        }

        IMasterPasswordGate? masterPassword = services.GetService<IMasterPasswordGate>();
        if (existing is not null && masterPassword is not null && MasterPasswordGuard.UsesSavedSecrets(existing))
        {
            bool locked = await masterPassword.IsLockedAsync();
            if (locked)
            {
                bool unlockedNow = await masterPassword.EnsureUnlockedAsync(interactive: true);
                if (unlockedNow && services.GetService<ISessionRepository>() is { } sessions)
                {
                    SessionProfile? unlocked = await sessions.GetSessionAsync(existing.Id);
                    if (unlocked is not null)
                    {
                        existing = unlocked;
                    }
                }
            }
        }

        int defaultPort = _settings?.DefaultPort ?? 22;
        string? defaultKeyPath = null;
        if (_settings?.Keys.DefaultKeyName is { Length: > 0 } keyName)
        {
            string candidate = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".ssh",
                keyName);
            if (File.Exists(candidate))
            {
                defaultKeyPath = candidate;
            }
        }

        var profileVm = new ConnectionProfileViewModel(
            existing,
            services.GetService<IConnectionWorkflowService>(),
            services.GetService<ISessionRepository>(),
            defaultPort,
            defaultKeyPath,
            services.GetService<Infrastructure.Plugins.Protocols.PluginProtocolRegistry>(),
            services.GetService<ISshKeyService>(),
            services.GetService<ISharedCredentialRepository>(),
            services.GetService<ISystemKeyStore>())
        {
            OpenPluginManager = OpenPluginManager,
        };

        SessionProfile? profile = await ConnectionProfileView.ShowAsync(profileVm, owner ?? _session);
        if (profile is null)
        {
            return false;
        }

        await mainVm.RefreshSessionTreeAsync();
        if (masterPassword is not null)
        {
            bool stillLocked = await masterPassword.IsLockedAsync();
            if (stillLocked && (IsTypedSecret(profile.Password) || IsTypedSecret(profile.PrivateKeyPassphrase)))
            {
                mainVm.Toasts.Warning(Strings.Get("MasterPassword_SecretNotSaved"));
            }
        }

        if (!profileVm.ConnectAfterClose)
        {
            return true;
        }

        await mainVm.TryConnectProfileAsync(profile);
        return true;
    }

    private async Task OpenHealthCheckAsync(IReadOnlyList<SessionProfile> profiles, bool verifyLogin = false)
    {
        if (profiles.Count == 0)
        {
            return;
        }
        if (_healthCheckWindow is { IsOpen: true, ViewModel: { } existing } open)
        {
            if (verifyLogin && !existing.IsRunning)
            {
                existing.VerifyLogin = true;
            }
            if (!existing.TryStart(profiles))
            {
                ViewModel?.Toasts.Info(Strings.Get("Health_StillRunning"));
            }
            open.Activate();
            return;
        }
        if (VelaUiHost.Services is not { } services
            || services.GetService<IConnectionDiagnosticsService>() is not { } diagnostics)
        {
            return;
        }
        var viewModel = new SessionHealthCheckViewModel(diagnostics, services.GetService<ISessionRepository>());
        var window = new SessionHealthCheckWindow(viewModel);
        _healthCheckWindow = window;
        TrackToolWindow(window);
        window.Closed += () => _healthCheckWindow = null;

        viewModel.DiagnoseRequested += profile =>
            VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenDiagnosticsDialogAsync(profile, window.WindowSession)));
        viewModel.EditRequested += profile =>
            VelaUiDispatcher.Post(() => FireAndForget.Run(async () =>
            {
                bool saved = await OpenProfileDialogAsync(profile, window.WindowSession);
                if (saved)
                {
                    await viewModel.RecheckAsync(profile.Id);
                }
            }));

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(HealthCheckLayoutKey, winSession);
        }
        if (verifyLogin)
        {
            viewModel.VerifyLogin = true;
        }
        viewModel.TryStart(profiles);
    }

    private async Task OpenProcessManagerAsync(Guid sessionId, string label)
    {
        if (_processManagers.TryGetValue(sessionId, out ProcessManagerView? existing) && existing.IsOpen)
        {
            existing.Activate();
            return;
        }
        if (VelaUiHost.Services?.GetService<IRemoteProcessService>() is not { } processService)
        {
            return;
        }
        var window = new ProcessManagerView(new ProcessManagerViewModel(processService, sessionId, label));
        _processManagers[sessionId] = window;
        TrackToolWindow(window);
        window.Closed += () => _processManagers.Remove(sessionId);

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ProcessManagerLayoutKey, winSession);
        }
    }

    private async Task OpenResourceMonitorAsync(Guid sessionId, string label)
    {
        if (_resourceMonitors.TryGetValue(sessionId, out ResourceMonitorWindow? existing) && existing.IsOpen)
        {
            existing.Activate();
            return;
        }
        if (VelaUiHost.Services?.GetService<ISessionMetricsService>() is not { } metricsService)
        {
            return;
        }
        var window = new ResourceMonitorWindow(new ResourceMonitorWindowViewModel(metricsService, sessionId, label));
        _resourceMonitors[sessionId] = window;
        TrackToolWindow(window);
        window.Closed += () => _resourceMonitors.Remove(sessionId);

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ResourceMonitorLayoutKey, winSession);
        }
    }

    private async Task ShowLayoutTemplatesWindowAsync(LayoutTemplatesViewModel templates)
    {
        if (_layoutTemplatesWindow is { IsOpen: true } open)
        {
            open.Activate();
            return;
        }
        var window = new LayoutTemplatesWindow(templates);
        _layoutTemplatesWindow = window;
        TrackToolWindow(window);
        window.Closed += () => _layoutTemplatesWindow = null;

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(LayoutTemplatesLayoutKey, winSession);
        }
    }

    private async Task ShowCommandHistoryWindowAsync(MainWindowViewModel host)
    {
        if (_commandHistoryWindow is { IsOpen: true } open)
        {
            open.Activate();
            return;
        }
        var window = new CommandHistoryWindow(new CommandHistoryViewModel(
            host.GlobalCommandHistory,
            () => host.ActiveCommandOrigin,
            host.InsertIntoActiveTerminal));
        _commandHistoryWindow = window;
        TrackToolWindow(window);
        window.Closed += () => _commandHistoryWindow = null;

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(CommandHistoryLayoutKey, winSession);
        }
    }

    /// <summary>打开或前置同步输入频道管理窗口。</summary>
    internal void OpenChannelManager() => FireAndForget.Run(OpenChannelManagerAsync);

    private async Task OpenChannelManagerAsync()
    {
        if (ViewModel is not { } host)
        {
            return;
        }
        if (_channelManagerWindow is { IsOpen: true } existing)
        {
            existing.Activate();
            if (existing.ViewModel is { } model)
            {
                model.FilterIndex = 0;
            }
            return;
        }
        var viewModel = new ChannelManagerViewModel(host);
        var window = new ChannelManagerWindow(viewModel);
        _channelManagerWindow = window;
        TrackToolWindow(window);
        window.Closed += () =>
        {
            viewModel.Dispose();
            if (ReferenceEquals(_channelManagerWindow, window))
            {
                _channelManagerWindow = null;
            }
        };

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ChannelManagerLayoutKey, winSession);
        }
    }

    private async Task OpenTraceRouteAsync(MainWindowViewModel vm, string host, string label)
    {
        if (_traceWindows.TryGetValue(host, out TraceRouteWindow? existing) && existing.IsOpen)
        {
            existing.Activate();
            return;
        }
        IServiceProvider? services = VelaUiHost.Services;
        IIpGeolocationService? geo = services?.GetService<IIpGeolocationService>();
        ISettingsService? settings = services?.GetService<ISettingsService>();
        var viewModel = new TraceRouteViewModel(
            vm.TraceRouteService,
            geo,
            path => _ = RememberGeoDatabaseAsync(settings, path));
        viewModel.PointAt(host, label);

        var window = new TraceRouteWindow(viewModel);
        _traceWindows[host] = window;
        TrackToolWindow(window);
        window.Closed += () => _traceWindows.Remove(host);

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(TraceRouteLayoutKey, winSession);
        }
    }

    private async Task OpenConnectionInfoAsync(MainWindowViewModel vm, TerminalTabViewModel tab)
    {
        if (_connectionInfoWindows.TryGetValue(tab, out SshConnectionInfoWindow? existing) && existing.IsOpen)
        {
            existing.ViewModel?.Refresh();
            existing.Activate();
            return;
        }
        var window = new SshConnectionInfoWindow(vm.CreateConnectionInfo(tab));
        _connectionInfoWindows[tab] = window;
        TrackToolWindow(window);
        window.Closed += () => _connectionInfoWindows.Remove(tab);

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ConnectionInfoLayoutKey, winSession);
        }
    }

    private static async Task RememberGeoDatabaseAsync(ISettingsService? settings, string path)
    {
        if (settings is null)
        {
            return;
        }
        try
        {
            AppSettings current = await settings.GetSettingsAsync();
            current.General.GeoIpDatabasePath = path;
            await settings.SaveSettingsAsync(current);
        }
        catch
        {
        }
    }

    private async Task OpenDiagnosticsDialogAsync(SessionProfile profile, WowUIDesktopSession? owner = null)
    {
        if (VelaUiHost.Services is not { } services
            || services.GetService<IConnectionDiagnosticsService>() is not { } diagnosticsService)
        {
            return;
        }
        var viewModel = new ConnectionDiagnosticsViewModel(
            profile,
            diagnosticsService,
            services.GetService<ISessionRepository>(),
            services.GetService<IConnectionWorkflowService>());
        await ConnectionDiagnosticsView.ShowAsync(viewModel, owner ?? _session);
        if (viewModel.ChangedStoredProfiles && ViewModel is { } mainVm)
        {
            await mainVm.RefreshSessionTreeAsync();
        }
    }

    private static void OpenExternalUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            VelaUiHost.TryOpenExternalUrl(url);
        }
    }

    private async Task OpenSettingsAsync(SettingsSectionKey? section = null, bool checkForUpdates = false)
    {
        if (VelaUiHost.Services?.GetService<SettingsViewModel>() is not { } settingsVm)
        {
            return;
        }
        await settingsVm.LoadCommand.Execute().FirstAsync();
        if (section is { } target)
        {
            settingsVm.SelectSection(target);
        }
        if (_settingsWindow is { WindowSession.IsClosed: false } existing)
        {
            if (section is { } nextSection)
            {
                existing.SelectSection(nextSection);
            }
            existing.Activate();
            if (checkForUpdates)
            {
                FireAndForget.Run(async () => await settingsVm.CheckUpdatesCommand.Execute().FirstAsync());
            }
            return;
        }

        var settingsView = new SettingsView(settingsVm);
        _settingsWindow = settingsView;
        TrackToolWindow(settingsView);

        void TestLogins(IReadOnlyList<SessionProfile> profiles) =>
            VelaUiDispatcher.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles, verifyLogin: true)));
        settingsVm.SharedCredentials.LoginTestRequested += TestLogins;
        settingsView.Closed += () =>
        {
            settingsVm.SharedCredentials.LoginTestRequested -= TestLogins;
            if (ReferenceEquals(_settingsWindow, settingsView))
            {
                _settingsWindow = null;
            }
        };

        settingsView.Open(_session);
        if (checkForUpdates)
        {
            FireAndForget.Run(async () => await settingsVm.CheckUpdatesCommand.Execute().FirstAsync());
        }
    }

    /// <summary>提示用户升级宿主，以恢复因版本要求不满足而未启用的插件。</summary>
    public async Task PromptForPluginUpgradeAsync(PluginManager pluginManager)
    {
        ArgumentNullException.ThrowIfNull(pluginManager);
        if (_session is { IsClosed: true })
        {
            return;
        }

        (PluginDescriptor Plugin, string? Blocker)[] blockedPlugins = [.. pluginManager.Plugins
            .Where(static plugin => plugin.State == PluginState.Incompatible && plugin.Manifest is not null)
            .Select(plugin =>
            {
                PluginManifest manifest = plugin.Manifest!;
                return (Plugin: plugin, Blocker: pluginManager.DescribeUpdateBlocker(
                    manifest.ApiLevel, manifest.MinHostVersion, manifest.MinSdkVersion));
            })
            .Where(static item => item.Blocker is not null)
            .OrderBy(static item => item.Plugin.Manifest!.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
        if (blockedPlugins.Length == 0)
        {
            return;
        }

        string requirements = string.Join(Environment.NewLine,
            blockedPlugins.Select(item => Strings.Format(
                "PluginUpgrade_Requirement",
                item.Plugin.Manifest!.DisplayName,
                item.Blocker!)));
        bool checkUpdates = await MessageDialog.ConfirmAsync(
            Strings.Get("PluginUpgrade_Title"),
            Strings.Format("PluginUpgrade_Message", pluginManager.HostVersion, requirements),
            confirmText: Strings.Get("PluginUpgrade_CheckUpdates"),
            cancelText: Strings.Cancel,
            kind: MessageDialogKind.Warning,
            owner: _session);
        if (checkUpdates)
        {
            await OpenSettingsAsync(SettingsSectionKey.About, checkForUpdates: true);
        }
    }

    private void OpenPluginManager() => FireAndForget.Run(OpenPluginManagerAsync);

    private async Task OpenPluginManagerAsync()
    {
        if (_pluginManagerWindow is { IsOpen: true } existing)
        {
            existing.Activate();
            return;
        }
        if (VelaUiHost.Services is not { } services
            || services.GetService<PluginManager>() is not { } manager)
        {
            return;
        }
        var viewModel = new PluginManagerViewModel(
            manager,
            services.GetService<PluginPermissionGate>(),
            services.GetService<Infrastructure.Plugins.Market.IPluginMarketClient>(),
            services.GetService<PluginNotificationService>(),
            services.GetService<PluginStatusService>());
        var window = new PluginManagerWindow(viewModel);
        _pluginManagerWindow = window;
        TrackToolWindow(window);
        window.Closed += () => _pluginManagerWindow = null;

        WowUIDesktopSession? winSession = window.Show(_session);
        if (winSession is not null && services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(PluginManagerLayoutKey, winSession);
        }
    }

    // ── 连接凭据、证书与失败提示 ──────────────────────────────────────────────

    private async Task ReportConnectionFailureAsync(SessionProfile profile, string message)
    {
        await _connectPromptGate.WaitAsync();
        try
        {
            await MessageDialog.ShowMessageAsync(
                Strings.Get("Msg_ConnectionFailedTitle"),
                string.IsNullOrWhiteSpace(profile.Name) ? message : $"{profile.Name}\n\n{message}",
                MessageDialogKind.Error,
                owner: _session);
        }
        finally
        {
            _connectPromptGate.Release();
        }
    }

    private Task<bool> PromptCertificateTrustAsync(
        string host,
        string subject,
        string issuer,
        DateTimeOffset expiresOn,
        string thumbprint,
        string policyErrors)
    {
        string message = string.Join(Environment.NewLine,
            Strings.Format("Cert_UntrustedFmt", host),
            string.Empty,
            $"{Strings.Get("Cert_Subject")}: {subject}",
            $"{Strings.Get("Cert_Issuer")}: {issuer}",
            $"{Strings.Get("Cert_Expires")}: {expiresOn:yyyy-MM-dd}",
            $"{Strings.Get("Cert_Fingerprint")}: {FormatThumbprint(thumbprint)}",
            $"{Strings.Get("Cert_Problem")}: {policyErrors}");
        return MessageDialog.ConfirmAsync(
            Strings.Get("Cert_Title"),
            message,
            confirmText: Strings.Get("Cert_Trust"),
            cancelText: Strings.Cancel,
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: _session);
    }

    private Task<bool> ConfirmDeleteGroupAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("Tree_DeleteGroup"),
            message,
            confirmText: Strings.Delete,
            cancelText: Strings.Cancel,
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: _session);

    private static string FormatThumbprint(string thumbprint) =>
        thumbprint.Length < 2
            ? thumbprint
            : string.Join(':', Enumerable.Range(0, thumbprint.Length / 2).Select(i => thumbprint.Substring(i * 2, 2)));

    private async Task<SessionProfile?> PromptCredentialsAsync(SessionProfile profile)
    {
        await _connectPromptGate.WaitAsync();
        try
        {
            return await PromptCredentialsCoreAsync(profile);
        }
        finally
        {
            _connectPromptGate.Release();
        }
    }

    private async Task<SessionProfile?> PromptCredentialsCoreAsync(SessionProfile profile)
    {
        IServiceProvider? services = VelaUiHost.Services;
        string? knownFingerprint = null;
        if (services?.GetService<IHostKeyService>() is { } hostKeys)
        {
            try
            {
                List<KnownHost> hosts = await hostKeys.GetKnownHostsAsync();
                knownFingerprint = hosts
                    .FirstOrDefault(h => h.Host == profile.Host && h.Port == profile.Port)
                    ?.Fingerprint;
            }
            catch
            {
            }
        }

        SharedCredential? credential = null;
        SharedCredentialPromptContext? sharedContext = null;
        if (profile.AuthMethod != AuthMethod.Tailscale
            && SharedCredentialService.SharedCredentialIdOf(profile) is { } credentialId
            && services?.GetService<ISharedCredentialRepository>() is { } credentials
            && services.GetService<SharedCredentialService>() is { } credentialService)
        {
            try
            {
                credential = await credentials.GetAsync(credentialId);
                IReadOnlyDictionary<Guid, int> usages = await credentialService.CountUsagesAsync();
                sharedContext = SharedCredentialPrompt.BuildContext(profile, credential, usages.GetValueOrDefault(credentialId));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
            }
        }

        bool temporary = await TemporaryConnectionPrompt.IsTemporaryAsync(services?.GetService<ISessionRepository>(), profile);
        string? unreadableNotice = null;
        if (UnreadableSecretPrompt.Applies(profile, credential))
        {
            MasterKeyStatus? keyStatus = null;
            if (services?.GetService<IMasterKeyStatusSource>() is { } keys)
            {
                try
                {
                    keyStatus = await Task.Run(keys.GetKeyStatus);
                }
                catch (Exception ex)
                {
                    SecretsLog.LogWarning("Master key status unavailable for the login prompt: {Error}", ex.Message);
                }
            }
            bool locked = false;
            if (services?.GetService<IMasterPasswordGate>() is { } gate)
            {
                locked = await gate.IsLockedAsync();
            }
            unreadableNotice = UnreadableSecretPrompt.Describe(profile.CredentialSource is null ? null : credential!.Name, keyStatus, locked);
        }

        AuthenticationDialogViewModel viewModel = SharedCredentialPrompt.CreateDialog(
            profile, credential, knownFingerprint, sharedContext, temporary, unreadableNotice);
        AuthenticationResult? result = await AuthenticationDialogView.ShowAsync(viewModel, _session);
        if (result is null)
        {
            return null;
        }
        string? password = null;
        if (result.AuthMethod == AuthMethod.Password)
        {
            using (result.Password)
            {
                password = SecureStringConvert.ToPlaintext(result.Password);
            }
        }
        SessionProfile copy = SharedCredentialPrompt.Apply(profile, credential, result, password, out SharedCredential? updated);
        if (updated is not null && services?.GetService<ISharedCredentialRepository>() is { } repository)
        {
            try
            {
                using IDisposable source = AuditSourceScope.Enter(AuditSources.LoginPrompt);
                await repository.SaveAsync(updated);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                CredLog.LogWarning("Updating shared credential {Id} failed: {Error}", updated.Id, ex.Message);
            }
        }
        if (result.SaveAsConnection && services?.GetService<IConnectionWorkflowService>() is { } workflow)
        {
            try
            {
                await TemporaryConnectionPrompt.SaveAsConnectionAsync(workflow, copy);
                if (ViewModel is { } vm)
                {
                    await vm.RefreshSessionTreeAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                ConnectLog.LogWarning("Saving temporary profile {Id} as a connection failed: {Error}", copy.Id, ex.Message);
                ViewModel?.Toasts.Error(Strings.Format("Auth_SaveAsConnectionFailed", ex.Message));
            }
        }
        return copy;
    }

    // ── 终端导出、ZMODEM 文件框与多行确认 ─────────────────────────────────────

    private async Task ExportTerminalBufferAsync(MainWindowViewModel vm)
    {
        (string Text, string SuggestedFileName)? export = vm.GetActiveTerminalExport();
        if (export is null || VelaUiHost.FileDialogs is not { } dialogs)
        {
            return;
        }
        (string text, string suggestedName) = export.Value;
        string? startDir = await StorageDefaults.DownloadsDirectoryAsync();
        var options = new SaveFileDialogOptions
        {
            Title = Strings.Get("Main_ExportTerminalTitle"),
            SuggestedFileName = suggestedName,
            InitialDirectory = startDir,
            Filters =
            [
                new FileDialogFilter(Strings.Get("Main_FileTypeText"), ["txt"]),
                new FileDialogFilter(Strings.Get("Main_FileTypeLog"), ["log"]),
            ],
        };
        SelectedFileInfo? selected = await dialogs.ShowSaveFileDialogAsync(options);
        string? path = selected?.Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            await File.WriteAllTextAsync(path, text);
            vm.Toasts.Info(Strings.Format("Main_TerminalExported", path));
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowMessageAsync(
                Strings.Get("Main_ExportFailed"),
                ex.Message,
                MessageDialogKind.Error,
                owner: _session);
        }
    }

    private Task<string?> PromptForZModemDownloadFolderAsync(
        ZModemFolderPromptRequest request,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return VelaUiDispatcher.InvokeAsync(async () =>
        {
            if (VelaUiHost.FileDialogs is not { } dialogs)
            {
                return null;
            }
            string title = string.IsNullOrEmpty(request.FirstFileName)
                ? Strings.Get("ZModem_ChooseDownloadFolder")
                : Strings.Format("ZModem_ChooseDownloadFolderFor", request.FirstFileName);
            var options = new OpenFolderDialogOptions
            {
                Title = title,
                AllowMultiple = false,
                InitialDirectory = StorageDefaults.ExistingDirectory(request.SuggestedDirectory) ?? StorageDefaults.HomeDirectory(),
            };
            IReadOnlyList<string> folders = await dialogs.ShowOpenFolderDialogAsync(options);
            return folders.Count > 0 ? folders[0] : null;
        });
    }

    private Task<IReadOnlyList<string>> PromptForZModemUploadFilesAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return VelaUiDispatcher.InvokeAsync<IReadOnlyList<string>>(async () =>
        {
            if (VelaUiHost.FileDialogs is not { } dialogs)
            {
                return [];
            }
            string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
            var options = new OpenFileDialogOptions
            {
                Title = Strings.Get("ZModem_ChooseUploadFiles"),
                AllowMultiple = true,
                InitialDirectory = initialDir,
            };
            IReadOnlyList<SelectedFileInfo> files = await dialogs.ShowOpenFileDialogAsync(options);
            return files.Select(static f => f.Path).ToArray();
        });
    }

    private Task<bool> ConfirmMultilinePasteAsync(string text)
    {
        string[] lines = text.Split('\n');
        string preview = string.Join('\n', lines.Take(5).Select(l => l.TrimEnd('\r')));
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            Strings.Get("Main_PasteMultilineTitle"),
            Strings.Format("Main_PasteMultilineBody", lines.Length, preview),
            owner: _session);
    }

    private Task<bool> ConfirmCommandRerunMultilineAsync(string text)
    {
        string[] lines = text.Split('\n');
        string preview = string.Join('\n', lines.Take(5));
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            Strings.Get("Gutter_RerunMultilineTitle"),
            Strings.Format("Gutter_RerunMultilineBody", lines.Length, preview),
            confirmText: Strings.Get("Gutter_RerunCommand"),
            owner: _session);
    }

    private Task<bool> ConfirmQuickCommandMultilineAsync(string text)
    {
        string[] lines = text.Split('\n');
        string preview = string.Join('\n', lines.Take(5).Select(l => l.TrimEnd('\r')));
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            Strings.Get("QuickCmd_MultilineConfirmTitle"),
            Strings.Format("QuickCmd_MultilineConfirmBody", lines.Length, preview),
            confirmText: Strings.Get("QuickCmd_VariablesSend"),
            owner: _session);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
