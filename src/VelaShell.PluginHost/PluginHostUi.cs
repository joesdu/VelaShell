using Avalonia.Controls;
using Avalonia.Threading;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.PluginHost;

/// <summary>
/// 隔离插件的界面能力:UI 在本进程(内建 Avalonia)呈现为**独立卡片窗口**
/// (<see cref="PluginHostShellWindow" />,与主程序资源监视窗口同规格),插件可用
/// 全部 Avalonia 能力(AXAML/样式/国际化/第三方组件包)。
/// </summary>
/// <remarks>
/// 隔离模式**不做** dock 内嵌:跨进程窗口收养(SetParent)与 dock 的单宿主
/// reparenting 有根本张力(切标签反复摘挂跨进程窗口会卡顿、窗口飘出)。因此
/// <see cref="PanelDisplayMode.Document" /> 与 <see cref="PanelDisplayMode.Window" />
/// 在隔离模式下都是独立卡片窗口;需要真·dock 标签页请用 <c>inProcess</c> 宿主模式。
/// 面板数变化上报宿主(空闲回收的"无打开面板"条件)。
/// <para>
/// 往消息中心发通知走 <c>ui/notify</c>:宿主握手宣告了(<see cref="HandshakeResponse.SupportsNotifications" />)才支持;
/// 先在本进程用 SDK 的同一套规则校验,不合格的不必过一趟进程边界。发送方由连接绑定,宿主那边不信消息里的任何身份。
/// 插件管理里的状态同理走 <c>ui/status</c>;按钮的回调留在本进程,点击由 <c>ui/statusAction</c> 通知过来。
/// </para>
/// </remarks>
internal sealed class PluginHostUi(string pluginId, IPluginLogger log, RpcConnection rpc, bool supportsNotifications = false,
    bool supportsPluginStatus = false, CancellationToken shutdown = default)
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

    public async Task<IPluginPanel> ShowPanelAsync(PanelOptions options, Func<object> contentFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(contentFactory);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Program.IsWorker)
        {
            // worker 进程不建 Avalonia 派发循环:排进 UIThread 的工作永远等不到执行。
            throw new NotSupportedException("Workers cannot show panels; keep plugin UI in the main process.");
        }

        if (options.DisplayMode == PanelDisplayMode.Document)
        {
            // 隔离插件不做 dock 内嵌 —— 独立卡片窗口稳定且与主程序统一。这是常态,不是异常。
            log.Info($"Panel '{options.Title}': shown as a window (isolated plugins use windows; use inProcess for in-dock tabs).");
        }
        IPluginPanel panel = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Control content = RequireControl(contentFactory());
            // 自绘卡片壳:按平台的卡片外框 + 标题栏 + 三连按钮 + 缩放抓取区,配色用宿主下发的
            // Vela* 令牌 —— 与主程序资源监视/任务管理器窗口统一。
            var window = new PluginHostShellWindow(options.Title, pluginId, content, options.TitleActions, options.Icon);
            // 插件声明的尺寸按 Windows 口径(含卡片外 16px 的投影留白);其它平台没有那圈留白,
            // 减掉才让卡片的可见尺寸在各平台一致(见 PluginHostShellWindow.SizeReduction)。
            double inset = window.SizeReduction;
            window.Width = Math.Max(options.WindowWidth, 280) - inset;
            window.Height = Math.Max(options.WindowHeight, 200) - inset;
            window.MinWidth = 280 - inset;
            window.MinHeight = 200 - inset;
            var created = new LocalPanel(window, log, pluginId);
            window.Show();
            return (IPluginPanel)created;
        });
        Track(panel);
        return panel;
    }

    /// <inheritdoc />
    public bool SupportsNotifications => supportsNotifications;

    /// <inheritdoc />
    public async Task<PluginNotificationOutcome> PostNotificationAsync(PluginNotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!supportsNotifications)
        {
            throw new NotSupportedException("This host does not accept plugin notifications.");
        }
        notification.Validate(pluginId);
        UiNotifyResponse? response = await rpc.RequestAsync<UiNotifyResponse>(PluginRpc.UiNotify,
            new UiNotifyRequest(notification), NotifyTimeout, cancellationToken).ConfigureAwait(false);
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
        await rpc.RequestAsync<object>(PluginRpc.UiStatus, UiStatusRequest.From(status, revision), NotifyTimeout,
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

    private static Control RequireControl(object content) =>
        content as Control
        ?? throw new ArgumentException("contentFactory must return an Avalonia Control.");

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

    /// <summary>本进程独立卡片窗口形态的面板句柄。</summary>
    private sealed class LocalPanel : IPluginPanel
    {
        private readonly Window _window;
        private readonly IPluginLogger _log;
        private readonly string _pluginId;
        private int _closed;

        public LocalPanel(Window window, IPluginLogger log, string pluginId)
        {
            _window = window;
            _log = log;
            _pluginId = pluginId;
            window.Closed += (_, _) => NotifyClosed();
        }

        public string PanelId { get; } = Guid.NewGuid().ToString("N");

        public bool IsOpen => _closed == 0;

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
                await Dispatcher.UIThread.InvokeAsync(_window.Close).GetTask().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 进程停机:派发循环收摊会取消排队作业,窗口随进程消亡,无需噪声。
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
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_window.WindowState == WindowState.Minimized)
                    {
                        _window.WindowState = WindowState.Normal;
                    }
                    _window.Activate();
                }).GetTask().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 插件进程退出:窗口随之消亡,聚焦已无意义。
            }
        }

        public ValueTask DisposeAsync() => new(CloseAsync());

        private void NotifyClosed()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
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
