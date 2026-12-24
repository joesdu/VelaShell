using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Ui;
using VelaShell.ViewModels;
using WowUI.Core;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 每插件一个的界面能力(<see cref="IUiApi" />)实现(进程内插件):
/// 在宿主 UI 线程调用内容工厂拿到插件自己创建的 <see cref="WowComponent" />，按
/// <see cref="PanelOptions.DisplayMode" /> 呈现为停靠文档或独立窗口;
/// 实例释放(插件停用)时全部关闭 —— 插件离场,宿主 UI 不残留。
/// </summary>
internal sealed class PluginUiApi(
    string pluginId,
    IPluginLogger log,
    Func<MainWindowViewModel?> mainViewModel,
    IBackgroundActivityService? backgroundActivity = null,
    Infrastructure.Plugins.PluginNotificationService? notifications = null,
    Infrastructure.Plugins.PluginStatusService? statuses = null)
    : IUiApi, Infrastructure.Plugins.IPluginSurfaceSource, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<PluginPanel> _panels = [];
    private readonly Infrastructure.Plugins.PluginStatusSession? _status = statuses?.Open(pluginId, log);
    private bool _disposed;

    /// <inheritdoc />
    public event Action? SurfacesChanged;

    /// <inheritdoc />
    public int CountOpenSurfaces(PluginSdk.PluginManifest manifest)
    {
        lock (_gate)
        {
            return _panels.Count;
        }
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

        using IBackgroundActivityScope? activity =
            backgroundActivity?.Begin(Strings.Get("Msg_PluginOpeningPanel"), options.Title);
        PluginPanel panel = await VelaUiDispatcher.InvokeAsync(() =>
        {
            WowComponent content = contentFactory() as WowComponent
                ?? throw new ArgumentException("contentFactory must return a WowUI.Core.WowComponent.", nameof(contentFactory));
            if (options.DisplayMode == PanelDisplayMode.Document)
            {
                MainWindowViewModel viewModel = mainViewModel()
                    ?? throw new InvalidOperationException("Host main window is not ready; cannot open a docked panel.");
                return pluginId == "velashell.ai"
                       && options.Placement == PanelPlacement.Right
                       && viewModel.AiAssistant.Content is null
                    ? new PluginPanel(pluginId, log, options, content, viewModel.AiAssistant)
                    : new PluginPanel(pluginId, log, options, content, viewModel.Layout);
            }
            return new PluginPanel(pluginId, log, options, content, VelaUiHost.MainSession);
        });
        lock (_gate)
        {
            if (_disposed)
            {
                _ = panel.CloseAsync();
                throw new ObjectDisposedException(nameof(PluginUiApi));
            }
            _panels.Add(panel);
        }
        panel.Closed += () =>
        {
            bool removed;
            lock (_gate)
            {
                removed = _panels.Remove(panel);
            }
            if (removed)
            {
                RaiseSurfacesChanged();
            }
        };
        RaiseSurfacesChanged();
        return panel;
    }

    /// <inheritdoc />
    public bool SupportsNotifications => notifications is not null;

    /// <inheritdoc />
    public Task<PluginNotificationOutcome> PostNotificationAsync(
        PluginNotification notification,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return notifications is null
            ? throw new NotSupportedException("This host does not accept plugin notifications.")
            : notifications.PostAsync(pluginId, notification, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsPluginStatus => _status is not null;

    /// <inheritdoc />
    public Task SetPluginStatusAsync(PluginStatus? status, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _status is null
            ? throw new NotSupportedException("This host does not implement plugin status.")
            : _status.SetAsync(status, cancellationToken);
    }

    private void RaiseSurfacesChanged()
    {
        try
        {
            SurfacesChanged?.Invoke();
        }
        catch (Exception ex)
        {
            log.Error("Panel count change handler threw.", ex);
        }
    }

    /// <summary>插件停用:关闭其全部面板(封送到 UI 线程,尽力而为)。</summary>
    public void Dispose()
    {
        List<PluginPanel> panels;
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
        SurfacesChanged = null;
        _status?.Dispose();
        foreach (PluginPanel panel in panels)
        {
            _ = panel.CloseAsync();
        }
    }
}
