using System.ComponentModel;
using System.Runtime.InteropServices;
using VelaShell.Docking;
using VelaShell.Docking.Model;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Ui;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Desktop;

namespace VelaShell.Services.Plugins;

/// <summary>
/// <see cref="IPluginPanel" /> 的宿主实现(进程内插件):内容是插件自己创建的 <see cref="WowComponent" />,
/// 呈现为停靠文档、AI 专属侧栏或独立工具窗口。关闭从任意线程封送到 UI 线程。
/// </summary>
internal sealed partial class PluginPanel : IPluginPanel
{
    private const double MinSideRatio = 0.15, MaxSideRatio = 0.85;
    private const double DefaultSideRatio = 0.3;

    private readonly string _pluginId;
    private readonly IPluginLogger _log;
    private readonly PluginDocument? _document;
    private readonly DockWorkspace? _workspace;
    private readonly PluginPanelWindow? _window;
    private readonly WowUIDesktopSession? _windowSession;
    private readonly ViewModels.AiAssistantRegionViewModel? _aiRegion;
    private readonly WowComponent? _aiContent;
    private readonly Action<DockDocument>? _onDocumentRemoved;
    private DockGroup? _watchedGroup;
    private int _closed;

    public string PanelId { get; } = Guid.NewGuid().ToString("N");

    public bool IsOpen => _closed == 0;

    /// <inheritdoc />
    public double PlacementRatio { get; private set; } = double.NaN;

    public event Action? Closed;

    /// <inheritdoc />
    public event Action<double>? PlacementRatioChanged;

    /// <summary>AI 专属区形态,隐藏和折叠不关闭句柄。</summary>
    public PluginPanel(
        string pluginId,
        IPluginLogger log,
        PanelOptions options,
        WowComponent content,
        ViewModels.AiAssistantRegionViewModel region)
    {
        _pluginId = pluginId;
        _log = log;
        _aiRegion = region;
        _aiContent = content;
        region.Attach(content, options.Title);
    }

    /// <summary>停靠文档形态。调用方须在 UI 线程构造。</summary>
    public PluginPanel(
        string pluginId,
        IPluginLogger log,
        PanelOptions options,
        WowComponent content,
        DockWorkspace workspace)
    {
        _pluginId = pluginId;
        _log = log;
        _workspace = workspace;
        _document = new(PanelId, options.Title, pluginId, content, options.Icon);
        _onDocumentRemoved = removed =>
        {
            if (ReferenceEquals(removed, _document))
            {
                NotifyClosed();
            }
        };
        workspace.DocumentRemoved += _onDocumentRemoved;
        workspace.AddDocument(_document);
        ApplyPlacement(workspace, _document, options.Placement, options.PlacementRatio);
        WatchProportion();
    }

    /// <summary>独立工具窗口形态。调用方须在 UI 线程构造。</summary>
    public PluginPanel(
        string pluginId,
        IPluginLogger log,
        PanelOptions options,
        WowComponent content,
        WowUIDesktopSession? owner)
    {
        _pluginId = pluginId;
        _log = log;
        int width = Math.Max((int)Math.Round(options.WindowWidth), 280);
        int height = Math.Max((int)Math.Round(options.WindowHeight), 200);
        _window = new PluginPanelWindow(options.Title, content, options.Icon, options.TitleActions, width, height);
        _window.SetTitle(options.Title, pluginId);
        _window.Closed += NotifyClosed;
        _windowSession = VelaWindowHost.OpenToolWindow(
            _window,
            options.Title,
            width,
            height,
            minWidth: 280f,
            minHeight: 200f,
            owner: owner);
        if (_windowSession is not null)
        {
            _window.AttachSessionChrome(_windowSession);
        }
    }

    private void WatchProportion()
    {
        if (_workspace?.FindGroup(_document!) is not { } group)
        {
            return;
        }
        _watchedGroup = group;
        group.PropertyChanged += OnGroupPropertyChanged;
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DockNode.Proportion) || _watchedGroup is not { Parent: { } parent })
        {
            return;
        }
        double own = Weight(_watchedGroup);
        double total = 0;
        foreach (DockNode child in parent.Children)
        {
            total += Weight(child);
        }
        if (total <= 0)
        {
            return;
        }
        double ratio = own / total;
        PlacementRatio = ratio;
        PlacementRatioChanged?.Invoke(ratio);
    }

    private static double Weight(DockNode node) => double.IsNaN(node.Proportion) ? 1 : Math.Max(node.Proportion, 0);

    private static void ApplyPlacement(DockWorkspace workspace, DockDocument document, PanelPlacement placement, double ratio)
    {
        if (placement == PanelPlacement.Tabs)
        {
            return;
        }
        DockPosition position = placement switch
        {
            PanelPlacement.Left => DockPosition.Left,
            PanelPlacement.Bottom => DockPosition.Bottom,
            PanelPlacement.Top => DockPosition.Top,
            _ => DockPosition.Right
        };
        bool trailing = position is DockPosition.Right or DockPosition.Bottom;
        DockGroup anchor = trailing ? workspace.AllGroups().Last() : workspace.AllGroups().First();
        workspace.DockTo(document, anchor, position);

        if (workspace.FindGroup(document) is { } placed)
        {
            ApplyRatio(placed, anchor, ratio);
        }
    }

    private static void ApplyRatio(DockGroup placed, DockGroup anchor, double ratio)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, MinSideRatio, MaxSideRatio) : DefaultSideRatio;
        if (double.IsNaN(placed.Proportion))
        {
            double siblings = 0;
            if (placed.Parent is { } parent)
            {
                foreach (DockNode child in parent.Children)
                {
                    if (!ReferenceEquals(child, placed))
                    {
                        siblings += double.IsNaN(child.Proportion) ? 1 : child.Proportion;
                    }
                }
            }
            placed.Proportion = Math.Max(siblings, 1) * clamped / (1 - clamped);
            return;
        }
        if (!ReferenceEquals(anchor.Parent, placed.Parent) || double.IsNaN(anchor.Proportion))
        {
            placed.Proportion = clamped / (1 - clamped);
            return;
        }
        double pair = placed.Proportion + anchor.Proportion;
        placed.Proportion = pair * clamped;
        anchor.Proportion = pair * (1 - clamped);
    }

    public async Task CloseAsync()
    {
        if (!IsOpen)
        {
            return;
        }
        try
        {
            await VelaUiDispatcher.InvokeAsync(() =>
            {
                if (_document is not null && _workspace is not null)
                {
                    _workspace.RemoveDocument(_document);
                }
                if (_windowSession is { IsClosed: false } session)
                {
                    session.TryClose();
                }
                else
                {
                    _window?.RequestClose();
                }
                if (_aiRegion is not null && _aiContent is not null)
                {
                    _aiRegion.Detach(_aiContent);
                    NotifyClosed();
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            NotifyClosed();
        }
    }

    /// <inheritdoc />
    public async Task ActivateAsync()
    {
        if (!IsOpen)
        {
            return;
        }
        try
        {
            await VelaUiDispatcher.InvokeAsync(() =>
            {
                if (_document is not null && _workspace is not null)
                {
                    _workspace.ActivateDocument(_document);
                }
                if (IsOpen)
                {
                    _aiRegion?.Activate();
                }
                if (_windowSession is { IsClosed: false } session)
                {
                    if (session.Window.IsMinimized)
                    {
                        session.Window.Restore();
                    }
                    if (OperatingSystem.IsWindows() && session.Window.NativeWindowHandle != 0)
                    {
                        _ = SetForegroundWindow(session.Window.NativeWindowHandle);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 应用退出路径:面板随进程消亡。
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private void NotifyClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        if (_workspace is not null && _onDocumentRemoved is not null)
        {
            _workspace.DocumentRemoved -= _onDocumentRemoved;
        }
        if (_window is not null)
        {
            _window.Closed -= NotifyClosed;
        }
        if (_watchedGroup is not null)
        {
            _watchedGroup.PropertyChanged -= OnGroupPropertyChanged;
            _watchedGroup = null;
        }
        PlacementRatioChanged = null;
        if (Closed is { } handlers)
        {
            try
            {
                handlers();
            }
            catch (Exception ex)
            {
                _log.Error($"Panel Closed handler threw (panel of {_pluginId}).", ex);
            }
        }
        Closed = null;
    }

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);
}
