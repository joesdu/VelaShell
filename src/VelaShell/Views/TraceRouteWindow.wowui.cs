using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using VelaShell.Controls;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>链路追踪窗口: 左侧挂载 <see cref="TraceWorldMap" /> 点阵地球仪, 右侧展示逐跳延迟与丢包判定表。</summary>
public partial class TraceRouteWindow
{
    internal sealed record HopRowItem(string Key, string TtlText, string HostTooltip, TraceHopViewModel Hop);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<bool> _autoRotate = new(true);
    private readonly TraceWorldMap _worldMap = new() { AutoRotate = true, Width = 400d, Height = 340d };
    private readonly List<TraceHopViewModel> _subscribedHops = [];

    private NodeId _mapHost = NodeId.None;
    private TraceRouteViewModel? _viewModel;

    /// <summary>构造无参链路追踪窗口。</summary>
    public TraceRouteWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造链路追踪窗口。</summary>
    public TraceRouteWindow(TraceRouteViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的链路追踪视图模型。</summary>
    public TraceRouteViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            DetachViewModel();
            _viewModel = value;
            AttachViewModel();
            if (_viewModel is not null)
            {
                WindowSession?.Window.SetTitle(Strings.Format("Trace_TitleFormat", _viewModel.SessionLabel));
            }
            SyncVisuals();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as TraceRouteViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开链路追踪窗口并自动发起首轮追踪。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        string title = _viewModel is not null
            ? Strings.Format("Trace_TitleFormat", _viewModel.SessionLabel)
            : Strings.Get("Trace_Title");
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 956,
            height: 536,
            minWidth: 836f,
            minHeight: 376f,
            owner: owner);
        HandleStart();
        return session;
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

    private static string TargetLabel => LocalizedStrings.Instance["Trace_Target"];
    private static string StartLabel => LocalizedStrings.Instance["Trace_Start"];
    private static string StopLabel => LocalizedStrings.Instance["Trace_Stop"];
    private static string ContinuousLabel => LocalizedStrings.Instance["Trace_Continuous"];
    private static string AutoRotateLabel => LocalizedStrings.Instance["Trace_AutoRotate"];
    private static string MapNeedsDatabaseText => LocalizedStrings.Instance["Trace_MapNeedsDatabase"];
    private static string GeoDownloadLabel => LocalizedStrings.Instance["Trace_GeoDownload"];
    private static string GeoPickLabel => LocalizedStrings.Instance["Trace_GeoPick"];
    private static string GeoAttributionText => LocalizedStrings.Instance["Trace_GeoAttribution"];
    private static string GeoDatabaseUrlText => TraceRouteViewModel.GeoDatabaseUrl;
    private static string ColHostText => LocalizedStrings.Instance["Trace_ColHost"];
    private static string ColLocationText => LocalizedStrings.Instance["Trace_ColLocation"];
    private static string ColLossText => LocalizedStrings.Instance["Trace_ColLoss"];
    private static string ColAvgText => LocalizedStrings.Instance["Trace_ColAvg"];
    private static string ColLastText => LocalizedStrings.Instance["Trace_ColLast"];
    private static string LocationHintText => LocalizedStrings.Instance["Trace_LocationHint"];

    private string HeaderLabelText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.SessionLabel ?? LocalizedStrings.Instance["Trace_Title"];
        }
    }

    private string TargetText { get { _ = _vmRevision.Value; return _viewModel?.Target ?? string.Empty; } }
    private bool IsRunning { get { _ = _vmRevision.Value; return _viewModel?.IsRunning == true; } }
    private bool Continuous { get { _ = _vmRevision.Value; return _viewModel?.Continuous == true; } }
    private bool AutoRotate => _autoRotate.Value;
    private bool GeoDatabaseMissing { get { _ = _vmRevision.Value; return _viewModel?.GeoDatabaseMissing == true; } }
    private string GeoDatabaseStatusText { get { _ = _vmRevision.Value; return _viewModel?.GeoDatabaseStatus ?? string.Empty; } }
    private string StatusText { get { _ = _vmRevision.Value; return _viewModel?.Status ?? string.Empty; } }

    private IReadOnlyList<HopRowItem> HopItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Hops: { Count: > 0 } hops })
            {
                return [];
            }
            var list = new HopRowItem[hops.Count];
            for (int i = 0; i < hops.Count; i++)
            {
                TraceHopViewModel hop = hops[i];
                string tip = string.IsNullOrEmpty(hop.VerdictHint) ? hop.Host : $"{hop.Host} — {hop.VerdictHint}";
                list[i] = new HopRowItem(
                    $"ttl:{hop.Ttl}:{i}",
                    hop.Ttl.ToString(CultureInfo.InvariantCulture),
                    tip,
                    hop);
            }
            return list;
        }
    }

    private void HandleTargetChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.Target = value ?? string.Empty;
        }
    }

    private void HandleStartSubmit(string _) => HandleStart();
    private void HandleStart() => ExecuteCommand(_viewModel?.StartCommand);
    private void HandleStop() => ExecuteCommand(_viewModel?.StopCommand);
    private void HandleOpenDatabaseUrl() => ExecuteCommand(_viewModel?.OpenDatabaseUrlCommand);
    private void HandlePickDatabase() => ExecuteCommand(_viewModel?.PickDatabaseCommand);

    private void HandleContinuousChanged(bool value)
    {
        if (_viewModel is not null)
        {
            _viewModel.Continuous = value;
        }
    }

    private void HandleAutoRotateChanged(bool value)
    {
        _autoRotate.Value = value;
        _worldMap.AutoRotate = value;
    }

    private async Task<string?> PickDatabaseAsync()
    {
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("Trace_GeoPick"),
            InitialDirectory = initialDir,
            AllowMultiple = false,
            Filters = [new FileDialogFilter(Strings.Get("Trace_GeoFileType"), ["mmdb", "gz"])],
            OwnerWindowHandle = WindowSession?.Window.NativeWindowHandle ?? 0
        });
        return files.Count > 0 ? files[0].Path : null;
    }

    private static Task OpenUrlAsync(string url)
    {
        VelaUiHost.TryOpenExternalUrl(url);
        return Task.CompletedTask;
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void HandleClosed()
    {
        TraceRouteViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.DatabaseFilePicker = PickDatabaseAsync;
        _viewModel.UrlOpener = OpenUrlAsync;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Hops.CollectionChanged += OnHopsCollectionChanged;
        ResubscribeHops();
    }

    private void DetachViewModel()
    {
        ClearHopSubscriptions();
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Hops.CollectionChanged -= OnHopsCollectionChanged;
        _viewModel.DatabaseFilePicker = null;
        _viewModel.UrlOpener = null;
    }

    private void ResubscribeHops()
    {
        ClearHopSubscriptions();
        if (_viewModel is null)
        {
            return;
        }
        foreach (TraceHopViewModel hop in _viewModel.Hops)
        {
            hop.PropertyChanged += OnHopPropertyChanged;
            _subscribedHops.Add(hop);
        }
    }

    private void ClearHopSubscriptions()
    {
        foreach (TraceHopViewModel hop in _subscribedHops)
        {
            hop.PropertyChanged -= OnHopPropertyChanged;
        }
        _subscribedHops.Clear();
    }

    private void SyncVisuals()
    {
        _worldMap.Hops = _viewModel?.Hops;
        _worldMap.Revision = _viewModel?.Revision ?? 0;
        _worldMap.AutoRotate = _autoRotate.Peek();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            SyncVisuals();
            BumpRevision();
        });

    private void OnHopsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            ResubscribeHops();
            SyncVisuals();
            BumpRevision();
        });

    private void OnHopPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            SyncVisuals();
            BumpRevision();
        });

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    private static void ExecuteCommand(ICommand? command, object? parameter = null)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _autoRotate.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_mapHost.IsNone)
        {
            MountChild(_worldMap, ctx.Arena, _mapHost);
        }
        SyncVisuals();
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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
