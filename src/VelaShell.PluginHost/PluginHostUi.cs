using System.Runtime.InteropServices;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Ui;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.PluginHost;

/// <summary>
/// 隔离插件的界面能力:UI 在本进程(内建 WowUI + ArcDesign)通过 <see cref="IWowUIWindowManager" />
/// 呈现为独立无边框卡片窗口(<see cref="PluginHostShellWindow" />)。
/// </summary>
/// <remarks>
/// 隔离模式不做 dock 内嵌:跨进程窗口收养与 dock 的单宿主 reparenting 有根本张力,
/// 因此 <see cref="PanelDisplayMode.Document" /> 与 <see cref="PanelDisplayMode.Window" />
/// 在隔离模式下都是独立窗口;需要停靠标签页请用 <c>inProcess</c> 宿主模式。
/// 面板数变化上报宿主(空闲回收的"无打开面板"条件)。
/// <para>
/// 往消息中心发通知走 <c>ui/notify</c>:宿主握手宣告了(<see cref="HandshakeResponse.SupportsNotifications" />)才支持;
/// 先在本进程用 SDK 的同一套规则校验,不合格的不必过一趟进程边界。发送方由连接绑定,宿主那边不信消息里的任何身份。
/// 插件管理里的状态同理走 <c>ui/status</c>;按钮的回调留在本进程,点击由 <c>ui/statusAction</c> 通知过来。
/// </para>
/// </remarks>
internal sealed partial class PluginHostUi(
    string pluginId,
    IPluginLogger log,
    RpcConnection rpc,
    bool supportsNotifications = false,
    bool supportsPluginStatus = false,
    CancellationToken shutdown = default)
    : IUiApi, IDisposable
{
    private static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(30);
    private readonly HashSet<string> _runningStatusActions = [with(StringComparer.Ordinal)];
    private long _statusRevision;
    private PluginStatusAction? _statusAction;
    private readonly Lock _gate = new();
    private readonly List<IPluginPanel> _panels = [];
    private bool _disposed;

    /// <summary>上报当前面板数(尽力而为)。</summary>
    private void NotifySurfaces()
    {
        int count;
        lock (_gate)
        {
            count = _panels.Count;
        }
        _ = rpc.NotifyAsync(PluginRpc.UiSurfaces, new UiSurfacesNotification(count));
    }

    public async Task<IPluginPanel> ShowPanelAsync(
        PanelOptions options,
        Func<object> contentFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(contentFactory);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Program.IsWorker)
        {
            // worker 进程不建 WowUI 协调循环:排进 UI 派发器的工作永远等不到执行。
            throw new NotSupportedException("Workers cannot show panels; keep plugin UI in the main process.");
        }

        if (options.DisplayMode == PanelDisplayMode.Document)
        {
            // 隔离插件不做 dock 内嵌 —— 独立窗口稳定且与主程序统一。这是常态,不是异常。
            log.Info($"Panel '{options.Title}': shown as a window (isolated plugins use windows; use inProcess for in-dock tabs).");
        }

        IPluginPanel panel = await PluginHostApp.InvokeOnUiAsync(() => CreatePanelOnUiThread(options, contentFactory), cancellationToken)
            .ConfigureAwait(false);
        Track(panel);
        return panel;
    }

    /// <inheritdoc />
    public bool SupportsNotifications => supportsNotifications;

    /// <inheritdoc />
    public async Task<PluginNotificationOutcome> PostNotificationAsync(
        PluginNotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!supportsNotifications)
        {
            throw new NotSupportedException("This host does not accept plugin notifications.");
        }
        notification.Validate(pluginId);
        UiNotifyResponse? response = await rpc.RequestAsync<UiNotifyResponse>(
            PluginRpc.UiNotify,
            new UiNotifyRequest(notification),
            NotifyTimeout,
            cancellationToken).ConfigureAwait(false);
        return response?.Outcome ?? PluginNotificationOutcome.Unknown;
    }

    /// <inheritdoc />
    public bool SupportsPluginStatus => supportsPluginStatus;

    /// <inheritdoc />
    public async Task SetPluginStatusAsync(PluginStatus? status, CancellationToken cancellationToken = default)
    {
        if (!supportsPluginStatus)
        {
            throw new NotSupportedException("This host does not implement plugin status.");
        }
        status = status?.Normalize();
        cancellationToken.ThrowIfCancellationRequested();
        long revision;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            revision = ++_statusRevision;
            _statusAction = status?.Action;
        }
        // 取消只放弃等结果,请求照发:本进程已经换成这一份,宿主没收到的话那边的旧按钮就点不动了。
        await rpc.RequestAsync<object>(
            PluginRpc.UiStatus,
            UiStatusRequest.From(status, revision),
            NotifyTimeout,
            CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 用户在宿主那边点了状态按钮:在后台线程跑回调,异常记日志。点的已经不是当前那一份、
    /// 或同一个按钮的上一次还没跑完时忽略(宿主只发通知,不知道这边跑没跑完,所以防重入在这里)。
    /// </summary>
    internal void OnStatusAction(UiStatusActionInvocation invocation)
    {
        PluginStatusAction action;
        lock (_gate)
        {
            if (_disposed || invocation.Revision != _statusRevision
                || _statusAction is not { } current || !_runningStatusActions.Add(current.Label))
            {
                return;
            }
            action = current;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await action.ExecuteAsync(shutdown).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // 插件在停用。
            }
            catch (Exception ex)
            {
                log.Error($"Plugin status action '{action.Label}' threw.", ex);
            }
            finally
            {
                lock (_gate)
                {
                    _runningStatusActions.Remove(action.Label);
                }
            }
        });
    }

    private LocalPanel CreatePanelOnUiThread(PanelOptions options, Func<object> contentFactory)
    {
        IWowUIWindowManager windowManager = PluginHostApp.WindowManager
            ?? throw new InvalidOperationException("PluginHost WowUI window manager is not initialized.");

        object? rawContent = contentFactory();
        WowComponent bodyContent = ResolveBodyComponent(options, rawContent);

        int width = Math.Max((int)Math.Round(options.WindowWidth), 280);
        int height = Math.Max((int)Math.Round(options.WindowHeight), 200);
        bool headless = string.Equals(Environment.GetEnvironmentVariable("VELA_PLUGIN_HEADLESS"), "1", StringComparison.Ordinal);

        WowUIDesktopSession? openedSession = null;
        PluginHostShellWindow? shell = null;
        bool suppressEscapeClose = false;

        void OnPreInputKeyDown(VirtualKey key, KeyModifiers _)
        {
            if (key == VirtualKey.Escape && openedSession is { IsClosed: false } current)
            {
                suppressEscapeClose = current.Context.Overlays.HasOpenOverlays || current.Input.DragDrop.IsDragging;
            }
        }

        var openOptions = new WowUIWindowOpenOptions
        {
            Title = options.Title,
            Width = width,
            Height = height,
            MinWidth = 280f,
            MinHeight = 200f,
            CenterOnScreen = true,
            ChromeMode = WindowChromeMode.Borderless,
            Headless = headless,
            ConfigureOptions = sec =>
            {
                // ArcWindow 自绘跨平台标题栏按钮,避免 macOS 上与系统红绿灯重叠。
                sec.UseNativeMacOsTrafficLights = false;
                sec.ConfigureNativeWindow = native => native.VirtualKeyDown += OnPreInputKeyDown;
            }
        };

        WowUIDesktopSession session = windowManager.OpenWindow(
            _ =>
            {
                shell = new PluginHostShellWindow
                {
                    Config = PluginHostApp.ThemeProvider,
                    Title = options.Title,
                    Subtitle = pluginId,
                    Icon = options.Icon,
                    TitleActions = options.TitleActions,
                    BodyContent = bodyContent,
                    ActionErrorHandler = (toolTip, ex) =>
                        log.Error($"Panel title action '{toolTip}' threw (panel '{options.Title}').", ex),
                    OnRequestClose = () =>
                    {
                        if (openedSession is { IsClosed: false } current)
                        {
                            windowManager.TryCloseWindow(current, WindowCloseReason.User);
                        }
                    }
                };
                return shell;
            },
            openOptions);

        openedSession = session;
        shell?.AttachWindowController(session.Window);

        void OnPostInputKeyDown(VirtualKey key, KeyModifiers modifiers)
        {
            if (key != VirtualKey.Escape || modifiers != KeyModifiers.None)
            {
                return;
            }
            bool suppressed = suppressEscapeClose;
            suppressEscapeClose = false;
            if (suppressed || session.IsClosed || session.Context.Overlays.HasOpenOverlays)
            {
                return;
            }
            // 有聚焦节点时 Escape 会沿事件树冒泡到 PluginHostShellWindow(子控件可调用 StopPropagation 拦截);
            // 无聚焦节点时由窗口级回调兜底关闭。
            if (session.Context.Focus.FocusedNode.IsNone)
            {
                windowManager.TryCloseWindow(session, WindowCloseReason.User);
            }
        }

        session.Window.VirtualKeyDown += OnPostInputKeyDown;

        void DetachKeyHooks()
        {
            session.Window.VirtualKeyDown -= OnPreInputKeyDown;
            session.Window.VirtualKeyDown -= OnPostInputKeyDown;
        }

        var panel = new LocalPanel(session, windowManager, log, pluginId, DetachKeyHooks);
        PluginHostApp.WakeUiLoop();
        return panel;
    }

    private WowComponent ResolveBodyComponent(PanelOptions options, object? content)
    {
        if (content is WowComponent component)
        {
            return component;
        }

        string actualType = content?.GetType().FullName ?? "null";
        log.Warn($"Panel '{options.Title}': contentFactory returned '{actualType}' instead of WowUI.Core.WowComponent; rendering fallback view.");
        return new PluginFallbackContentComponent
        {
            Config = PluginHostApp.ThemeProvider,
            Heading = options.Title,
            Details = $"Unsupported panel content type '{actualType}'. Expected WowUI.Core.WowComponent.",
            Message = content?.ToString() ?? string.Empty
        };
    }

    private void Track(IPluginPanel panel)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                _ = panel.CloseAsync();
                throw new ObjectDisposedException(nameof(PluginHostUi));
            }
            _panels.Add(panel);
        }
        panel.Closed += () =>
        {
            lock (_gate)
            {
                _panels.Remove(panel);
            }
            NotifySurfaces();
        };
        NotifySurfaces();
    }

    /// <summary>插件停用:关闭其全部窗口。</summary>
    public void Dispose()
    {
        List<IPluginPanel> panels;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            panels = [.. _panels];
            _panels.Clear();
        }
        foreach (IPluginPanel panel in panels)
        {
            _ = panel.CloseAsync();
        }
    }

    private static void BringWindowToFront(INativeDesktopWindow window)
    {
        if (OperatingSystem.IsWindows() && window.NativeWindowHandle != 0)
        {
            _ = SetForegroundWindow(window.NativeWindowHandle);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>本进程独立 WowUI 窗口形态的面板句柄。</summary>
    private sealed class LocalPanel : IPluginPanel
    {
        private readonly WowUIDesktopSession _session;
        private readonly IWowUIWindowManager _windowManager;
        private readonly IPluginLogger _log;
        private readonly string _pluginId;
        private readonly Action _cleanup;
        private int _closed;

        public LocalPanel(
            WowUIDesktopSession session,
            IWowUIWindowManager windowManager,
            IPluginLogger log,
            string pluginId,
            Action cleanup)
        {
            _session = session;
            _windowManager = windowManager;
            _log = log;
            _pluginId = pluginId;
            _cleanup = cleanup;
            _windowManager.WindowClosed += OnWindowClosed;
            _session.Window.Destroying += OnWindowDestroying;
        }

        public string PanelId { get; } = Guid.NewGuid().ToString("N");

        public bool IsOpen => Volatile.Read(ref _closed) == 0 && !_session.IsClosed;

        public event Action? Closed;

        /// <summary>本进程的独立窗口没有分栏可拖,恒为 NaN、永不触发。</summary>
        public static double PlacementRatio => double.NaN;

        /// <inheritdoc cref="PlacementRatio" />
        public event Action<double>? PlacementRatioChanged { add { } remove { } }

        public async Task CloseAsync()
        {
            if (!IsOpen)
            {
                return;
            }
            try
            {
                await PluginHostApp.InvokeOnUiAsync(() =>
                {
                    if (!_session.IsClosed)
                    {
                        _windowManager.TryCloseWindow(_session, WindowCloseReason.Programmatic);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 进程停机:协调循环已结束,窗口随进程消亡,补发一次关闭通知即可。
                NotifyClosed();
            }
            catch (InvalidOperationException)
            {
                NotifyClosed();
            }
        }

        public async Task ActivateAsync()
        {
            if (!IsOpen)
            {
                return;
            }
            try
            {
                await PluginHostApp.InvokeOnUiAsync(() =>
                {
                    if (_session.IsClosed)
                    {
                        return;
                    }
                    if (_session.Window.IsMinimized)
                    {
                        _session.Window.Restore();
                    }
                    BringWindowToFront(_session.Window);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 插件进程退出:窗口随之消亡,聚焦已无意义。
            }
            catch (InvalidOperationException)
            {
                // UI 运行时尚未启动或已退出。
            }
        }

        public ValueTask DisposeAsync() => new(CloseAsync());

        private void OnWindowClosed(WowUIDesktopSession closedSession)
        {
            if (ReferenceEquals(closedSession, _session))
            {
                NotifyClosed();
            }
        }

        private void OnWindowDestroying() => NotifyClosed();

        private void NotifyClosed()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            _windowManager.WindowClosed -= OnWindowClosed;
            _session.Window.Destroying -= OnWindowDestroying;
            try
            {
                _cleanup();
            }
            catch
            {
                // 清理失败不影响后续关闭通知。
            }

            if (Closed is { } handlers)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        handlers();
                    }
                    catch (Exception ex)
                    {
                        _log.Error($"Panel Closed handler threw (panel of {_pluginId}).", ex);
                    }
                });
            }
            Closed = null;
        }
    }
}
