using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 资源监视窗口: 左侧导航栏（迷你趋势曲线 + 采样间隔分段控制）+ 右侧六页实时遥测面板
/// （总览 / CPU / GPU / 内存 / 磁盘 / 网络），打开即采样一次，关闭时释放定时器。
/// </summary>
public partial class ResourceMonitorWindow
{
    internal sealed record KvItem(string Key, KeyValueRow Row);
    internal sealed record CoreRowItem(string Key, CoreRow Row);
    internal sealed record GpuRowItem(string Key, GpuCardRow Row, IReadOnlyList<ChartSeries> MiniSeries);
    internal sealed record GpuProcItem(string Key, GpuProcessRow Row, string PidText);
    internal sealed record MemProcItem(string Key, ProcessRow Row, string PidText);
    internal sealed record DiskRowItem(string Key, DiskDeviceRow Row, ColorRgba PctColor);
    internal sealed record PartitionRowItem(string Key, PartitionRow Row, ColorRgba PctColor, bool IsStriped);
    internal sealed record NicRowItem(string Key, NicRow Row, IReadOnlyList<ChartSeries> MiniSeries);
    internal sealed record ConnRowItem(string Key, ConnectionRow Row);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private ResourceMonitorWindowViewModel? _viewModel;
    private NodeId _detailScrollNode = NodeId.None;
    private NodeId _cpuTopRowNode = NodeId.None;
    private NodeId _coreGridHostNode = NodeId.None;
    private NodeId _gpuStripNode = NodeId.None;
    private NodeId _nicStripNode = NodeId.None;
    private INativeDesktopWindow? _observedWindow;
    private double _windowLogicalWidth = 1296d;
    private double _windowLogicalHeight = 836d;

    /// <summary>构造无参资源监视窗口。</summary>
    public ResourceMonitorWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造资源监视窗口。</summary>
    public ResourceMonitorWindow(ResourceMonitorWindowViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的资源监视视图模型。</summary>
    public ResourceMonitorWindowViewModel? ViewModel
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
                WindowSession?.Window.SetTitle(Strings.Format("Monitor_TitleFormat", _viewModel.HostName));
            }
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as ResourceMonitorWindowViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开资源监视窗口并立刻拉取首轮数据。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        string title = _viewModel is not null
            ? Strings.Format("Monitor_TitleFormat", _viewModel.HostName)
            : Strings.Get("Monitor_Title");
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 1296,
            height: 836,
            minWidth: 976f,
            minHeight: 636f,
            owner: owner);
        AttachWindowResize(session?.Window);
        if (_viewModel is { } vm)
        {
            FireAndForget.Run(vm.RefreshAsync);
        }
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

    private static VelaThemeTokens Tokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba TransparentColor => default;
    private static ColorRgba AccentColor => Tokens.Accent;
    private static ColorRgba MutedColor => Tokens.TextMuted;
    private static ColorRgba BgPageColor => Tokens.BgPage;
    private static ColorRgba BorderColor => Tokens.BorderPrimary;
    private static ColorRgba BorderSecondaryColor => Tokens.BorderSecondary;
    private static ColorRgba ChartLabelBgColor => Tokens.ChartLabelBg;
    private static ColorRgba GaugeTrackColor => Tokens.GaugeTrack;
    private static ColorRgba StatusConnectedColor => Tokens.StatusConnected;
    private static ColorRgba StatusDisconnectedColor => Tokens.StatusDisconnected;
    private static ColorRgba WarningColor => Tokens.Warning;
    private static ColorRgba ErrorColor => Tokens.Error;
    private static ColorRgba ShellBlueColor => Tokens.ShellBlue;
    private static ColorRgba ShellBlueDimColor => Tokens.ShellBlueDim;
    private static ColorRgba ShellCyanColor => Tokens.ShellCyan;
    private static ColorRgba ShellGreenColor => Tokens.ShellGreen;
    private static ColorRgba ShellYellowColor => Tokens.ShellYellow;
    private static ColorRgba ShellMagentaColor => Tokens.ShellMagenta;
    private static ColorRgba ShellSubtleColor => Tokens.ShellSubtle;
    private static ColorRgba Heat1Color => Tokens.Heat1;
    private static ColorRgba Heat2Color => Tokens.Heat2;
    private static ColorRgba Heat3Color => Tokens.Heat3;
    private static ColorRgba Heat4Color => Tokens.Heat4;
    private static ColorRgba Heat5Color => Tokens.Heat5;

    private static string TitleText => LocalizedStrings.Instance["Monitor_Title"];
    private static string OverviewLabel => LocalizedStrings.Instance["Monitor_Overview"];
    private static string SampleIntervalLabel => LocalizedStrings.Instance["Monitor_SampleInterval"];
    private static string HintText => LocalizedStrings.Instance["Monitor_Hint"];
    private static string StaleText => LocalizedStrings.Instance["Monitor_Stale"];
    private static string UnavailableText => LocalizedStrings.Instance["Monitor_Unavailable"];
    private static string NowText => LocalizedStrings.Instance["Monitor_Now"];
    private static string ThroughputLabel => LocalizedStrings.Instance["Monitor_Throughput"];
    private static string CpuLabel => LocalizedStrings.Instance["Monitor_Cpu"];
    private static string GpuLabel => LocalizedStrings.Instance["Monitor_Gpu"];
    private static string MemoryLabel => LocalizedStrings.Instance["Monitor_Memory"];
    private static string DiskLabel => LocalizedStrings.Instance["Monitor_Disk"];
    private static string NetworkLabel => LocalizedStrings.Instance["Monitor_Network"];
    private static string TotalUsageLabel => LocalizedStrings.Instance["Monitor_TotalUsage"];
    private static string UserSpaceLabel => LocalizedStrings.Instance["Monitor_UserSpace"];
    private static string KernelSpaceLabel => LocalizedStrings.Instance["Monitor_KernelSpace"];
    private static string LogicalProcessorsLabel => LocalizedStrings.Instance["Monitor_LogicalProcessors"];
    private static string SortByIndexLabel => LocalizedStrings.Instance["Monitor_SortByIndex"];
    private static string SortByLoadLabel => LocalizedStrings.Instance["Monitor_SortByLoad"];
    private static string ViewHeatLabel => LocalizedStrings.Instance["Monitor_ViewHeat"];
    private static string ViewSparkLabel => LocalizedStrings.Instance["Monitor_ViewSpark"];
    private static string ViewListLabel => LocalizedStrings.Instance["Monitor_ViewList"];
    private static string LoadLegendLabel => LocalizedStrings.Instance["Monitor_LoadLegend"];
    private static string ColCoreText => LocalizedStrings.Instance["Monitor_ColCore"];
    private static string ColLoadText => LocalizedStrings.Instance["Monitor_ColLoad"];
    private static string GpuUtilLabel => LocalizedStrings.Instance["Monitor_GpuUtil"];
    private static string MetricUnavailableText => LocalizedStrings.Instance["Monitor_MetricUnavailable"];
    private static string GpuDetailsLabel => LocalizedStrings.Instance["Monitor_GpuDetails"];
    private static string GpuProcessesLabel => LocalizedStrings.Instance["Monitor_GpuProcesses"];
    private static string ColProcessText => LocalizedStrings.Instance["Monitor_ColProcess"];
    private static string VramLabel => LocalizedStrings.Instance["Monitor_Vram"];
    private static string UsedLabel => LocalizedStrings.Instance["Monitor_Used"];
    private static string CacheBuffersLabel => LocalizedStrings.Instance["Monitor_CacheBuffers"];
    private static string FreeLabel => LocalizedStrings.Instance["Monitor_Free"];
    private static string DetailsLabel => LocalizedStrings.Instance["Monitor_Details"];
    private static string SwapLabel => LocalizedStrings.Instance["Monitor_Swap"];
    private static string MemCompositionLabel => LocalizedStrings.Instance["Monitor_MemComposition"];
    private static string TopByMemoryLabel => LocalizedStrings.Instance["Monitor_TopByMemory"];
    private static string ColRssText => LocalizedStrings.Instance["Monitor_ColRss"];
    private static string ColMemShareText => LocalizedStrings.Instance["Monitor_ColMemShare"];
    private static string ColSharedText => LocalizedStrings.Instance["Monitor_ColShared"];
    private static string ColSwapText => LocalizedStrings.Instance["Monitor_ColSwap"];
    private static string ColCpuText => LocalizedStrings.Instance["Monitor_ColCpu"];
    private static string PhysicalDisksLabel => LocalizedStrings.Instance["Monitor_PhysicalDisks"];
    private static string PartitionsLabel => LocalizedStrings.Instance["Monitor_Partitions"];
    private static string ColMountText => LocalizedStrings.Instance["Monitor_ColMount"];
    private static string ColDeviceText => LocalizedStrings.Instance["Monitor_ColDevice"];
    private static string ColFsTypeText => LocalizedStrings.Instance["Monitor_ColFsType"];
    private static string ColUsageText => LocalizedStrings.Instance["Monitor_ColUsage"];
    private static string ColCapacityText => LocalizedStrings.Instance["Monitor_ColCapacity"];
    private static string NicDetailsLabel => LocalizedStrings.Instance["Monitor_NicDetails"];
    private static string TopConnectionsLabel => LocalizedStrings.Instance["Monitor_TopConnections"];
    private static string ConnectionsUnavailableText => LocalizedStrings.Instance["Monitor_ConnectionsUnavailable"];
    private static string ColPeerText => LocalizedStrings.Instance["Monitor_ColPeer"];
    private static string DownLabel => LocalizedStrings.Instance["Monitor_Down"];
    private static string UpLabel => LocalizedStrings.Instance["Monitor_Up"];

    private string HostNameText { get { _ = _vmRevision.Value; return _viewModel?.HostName ?? string.Empty; } }
    private string HeaderSubtitleText { get { _ = _vmRevision.Value; return _viewModel?.HeaderSubtitle ?? string.Empty; } }
    private bool IsAvailable { get { _ = _vmRevision.Value; return _viewModel?.IsAvailable == true; } }
    private bool IsPaused { get { _ = _vmRevision.Value; return _viewModel?.IsPaused == true; } }
    private bool IsStale { get { _ = _vmRevision.Value; return _viewModel?.IsStale == true; } }
    private bool HasGpu { get { _ = _vmRevision.Value; return _viewModel?.HasGpu == true; } }
    private int Revision { get { _ = _vmRevision.Value; return _viewModel?.Revision ?? 0; } }
    private int ChartRevision { get { int r = _vmRevision.Value; return unchecked((_viewModel?.Revision ?? 0) * 397 ^ r); } }
    private double CoreGridWidth
    {
        get
        {
            _ = _vmRevision.Value;
            if (MountedArena is { } arena && !_coreGridHostNode.IsNone && arena.IsAlive(_coreGridHostNode))
            {
                float measured = arena.GetBoxModel(_coreGridHostNode).BorderBox.Width;
                if (measured > 60f)
                {
                    return measured;
                }
            }
            LayoutRect vp = ResolveViewportRect(default);
            double winW = vp.Width > 100f ? vp.Width : _windowLogicalWidth;
            return Math.Max(320d, winW - 200d - 32d - 26d);
        }
    }

    private double CoreGridViewportHeight
    {
        get
        {
            _ = _vmRevision.Value;
            LayoutRect vp = ResolveViewportRect(default);
            double winH = vp.Height > 100f ? vp.Height : _windowLogicalHeight;
            double scrollHeight = winH - 56d;
            double topRowHeight = 220d;
            if (MountedArena is { } arena)
            {
                if (!_detailScrollNode.IsNone && arena.IsAlive(_detailScrollNode))
                {
                    float measuredScroll = arena.GetBoxModel(_detailScrollNode).BorderBox.Height;
                    if (measuredScroll > 120f)
                    {
                        scrollHeight = measuredScroll;
                    }
                }
                if (!_cpuTopRowNode.IsNone && arena.IsAlive(_cpuTopRowNode))
                {
                    float measuredTop = arena.GetBoxModel(_cpuTopRowNode).BorderBox.Height;
                    if (measuredTop > 100f)
                    {
                        topRowHeight = measuredTop;
                    }
                }
            }
            double chrome = 44d + 56d + (IsHeatView ? 26d : 0d);
            return Math.Max(180d, scrollHeight - topRowHeight - chrome);
        }
    }
    private string PauseButtonTip => LocalizedStrings.Instance[IsPaused ? "Monitor_Resume" : "Monitor_Pause"];

    private bool IsOverview { get { _ = _vmRevision.Value; return _viewModel?.IsOverview ?? true; } }
    private bool IsCpuPage { get { _ = _vmRevision.Value; return _viewModel?.IsCpuPage == true; } }
    private bool IsGpuPage { get { _ = _vmRevision.Value; return _viewModel?.IsGpuPage == true; } }
    private bool IsMemoryPage { get { _ = _vmRevision.Value; return _viewModel?.IsMemoryPage == true; } }
    private bool IsDiskPage { get { _ = _vmRevision.Value; return _viewModel?.IsDiskPage == true; } }
    private bool IsNetworkPage { get { _ = _vmRevision.Value; return _viewModel?.IsNetworkPage == true; } }

    private bool Is1S { get { _ = _vmRevision.Value; return _viewModel?.Is1S == true; } }
    private bool Is2S { get { _ = _vmRevision.Value; return _viewModel?.Is2S == true; } }
    private bool Is5S { get { _ = _vmRevision.Value; return _viewModel?.Is5S == true; } }
    private bool Is10S { get { _ = _vmRevision.Value; return _viewModel?.Is10S == true; } }

    private string NavCpuSubText { get { _ = _vmRevision.Value; return _viewModel?.NavCpuSub ?? "--"; } }
    private string NavGpuSubText { get { _ = _vmRevision.Value; return _viewModel?.NavGpuSub ?? "--"; } }
    private string NavMemorySubText { get { _ = _vmRevision.Value; return _viewModel?.NavMemorySub ?? "--"; } }
    private string NavDiskSubText { get { _ = _vmRevision.Value; return _viewModel?.NavDiskSub ?? "--"; } }
    private string NavNetworkSubText { get { _ = _vmRevision.Value; return _viewModel?.NavNetworkSub ?? "--"; } }

    private string CpuText { get { _ = _vmRevision.Value; return _viewModel?.CpuText ?? "--"; } }
    private string CpuBreakdownText { get { _ = _vmRevision.Value; return _viewModel?.CpuBreakdownText ?? "--"; } }
    private string HistoryWindowText { get { _ = _vmRevision.Value; return _viewModel?.HistoryWindowText ?? string.Empty; } }
    private bool HasCpuModel { get { _ = _vmRevision.Value; return _viewModel?.HasCpuModel == true; } }
    private string CpuModelText { get { _ = _vmRevision.Value; return _viewModel?.CpuModelText ?? string.Empty; } }
    private string CoreSubtitleText { get { _ = _vmRevision.Value; return _viewModel?.CoreSubtitle ?? string.Empty; } }
    private bool IsSortByIndex { get { _ = _vmRevision.Value; return _viewModel?.IsSortByIndex ?? true; } }
    private bool IsSortByLoad { get { _ = _vmRevision.Value; return _viewModel?.IsSortByLoad == true; } }
    private bool IsHeatView { get { _ = _vmRevision.Value; return _viewModel?.IsHeatView ?? true; } }
    private bool IsSparkView { get { _ = _vmRevision.Value; return _viewModel?.IsSparkView == true; } }
    private bool IsListView { get { _ = _vmRevision.Value; return _viewModel?.IsListView == true; } }
    private IReadOnlyList<double> CorePercents { get { _ = _vmRevision.Value; return _viewModel?.CorePercents ?? []; } }
    private IReadOnlyList<string> CoreLabels { get { _ = _vmRevision.Value; return _viewModel?.CoreLabels ?? []; } }
    private IReadOnlyList<IReadOnlyList<double>> CoreHistories { get { _ = _vmRevision.Value; return _viewModel?.CoreHistories ?? []; } }
    private int SelectedCoreIndex { get { _ = _vmRevision.Value; return _viewModel?.SelectedCoreIndex ?? -1; } }

    private string SelectedGpuLabel { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.Label ?? string.Empty; } }
    private string SelectedGpuUtilText { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.UtilText ?? "--"; } }
    private string SelectedGpuMemTitle { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.MemoryTitle ?? GpuLabel; } }
    private string SelectedGpuMemPercentText { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.MemPercentText ?? "--"; } }
    private string SelectedGpuMemText { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.MemText ?? "--"; } }
    private double SelectedGpuMemTotalBytes { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.MemTotalBytes ?? 1d; } }
    private bool SelectedGpuHasUtil { get { _ = _vmRevision.Value; return _viewModel?.SelectedGpu.HasUtil ?? true; } }

    private string MemoryText { get { _ = _vmRevision.Value; return _viewModel?.MemoryText ?? "--"; } }
    private double MemoryTotalBytes { get { _ = _vmRevision.Value; return _viewModel?.MemoryTotalBytes ?? 1d; } }
    private string MemoryUsedText { get { _ = _vmRevision.Value; return _viewModel?.MemoryUsedText ?? "--"; } }
    private string MemoryCacheText { get { _ = _vmRevision.Value; return _viewModel?.MemoryCacheText ?? "--"; } }
    private string MemoryFreeText { get { _ = _vmRevision.Value; return _viewModel?.MemoryFreeText ?? "--"; } }
    private CssLength MemoryUsedWidth => CssLength.Percent(MemoryCompositionPercent(0));
    private CssLength MemoryCacheWidth => CssLength.Percent(MemoryCompositionPercent(1));
    private CssLength MemoryFreeWidth => CssLength.Percent(MemoryCompositionPercent(2));

    private float MemoryCompositionPercent(int slot)
    {
        _ = _vmRevision.Value;
        float used = MathF.Max(0f, (float)(_viewModel?.MemoryUsedRatio ?? 0d));
        float cache = MathF.Max(0f, (float)(_viewModel?.MemoryCacheRatio ?? 0d));
        float free = MathF.Max(0f, (float)(_viewModel?.MemoryFreeRatio ?? 1d));
        float sum = used + cache + free;
        if (sum <= 0.0001f)
        {
            return slot == 2 ? 100f : 0f;
        }
        return slot switch
        {
            0 => used * 100f / sum,
            1 => cache * 100f / sum,
            _ => free * 100f / sum
        };
    }
    private string SwapText { get { _ = _vmRevision.Value; return _viewModel?.SwapText ?? "--"; } }
    private double SwapPercent { get { _ = _vmRevision.Value; return _viewModel?.SwapPercent ?? 0d; } }

    private string DiskThroughputText { get { _ = _vmRevision.Value; return _viewModel?.DiskThroughputText ?? "--"; } }
    private string DiskCountText { get { _ = _vmRevision.Value; return _viewModel?.DiskCountText ?? string.Empty; } }
    private string SelectedDiskName { get { _ = _vmRevision.Value; return _viewModel?.SelectedDisk.Name ?? string.Empty; } }
    private int SelectedDiskRevision { get { _ = _vmRevision.Value; return _viewModel?.SelectedDisk.Revision ?? 0; } }

    private string NetThroughputText { get { _ = _vmRevision.Value; return _viewModel?.NetThroughputText ?? "--"; } }
    private string SelectedNicName { get { _ = _vmRevision.Value; return _viewModel?.SelectedNic.Name ?? string.Empty; } }
    private int SelectedNicRevision { get { _ = _vmRevision.Value; return _viewModel?.SelectedNic.Revision ?? 0; } }
    private string SelectedNicRxText { get { _ = _vmRevision.Value; return _viewModel?.SelectedNic.RxText ?? "--"; } }
    private string SelectedNicTxText { get { _ = _vmRevision.Value; return _viewModel?.SelectedNic.TxText ?? "--"; } }
    private bool ConnectionsUnavailable { get { _ = _vmRevision.Value; return _viewModel?.ConnectionsUnavailable ?? true; } }

    // Sidebar mini sparkline series
    private IReadOnlyList<ChartSeries> NavCpuSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.CpuHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellBlue, Fill = t.ShellBlueDim }];
        }
    }

    private IReadOnlyList<ChartSeries> NavGpuSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.SelectedGpu.UtilHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim }];
        }
    }

    private IReadOnlyList<ChartSeries> NavMemorySeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.MemoryHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellYellow, Fill = t.ShellYellowDim }];
        }
    }

    private IReadOnlyList<ChartSeries> NavDiskSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.DiskReadHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellGreen, Fill = t.ShellGreenDim }];
        }
    }

    private IReadOnlyList<ChartSeries> NavNetSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.NetRxHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellCyan, Fill = t.ShellCyanDim }];
        }
    }

    // Main page TimeSeriesChart series
    private IReadOnlyList<ChartSeries> OverviewCpuSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.CpuHistory.Values, Stroke = t.ShellBlue, Fill = t.ShellBlueDim }];
        }
    }

    private IReadOnlyList<ChartSeries> DetailCpuSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.CpuHistory.Values, Stroke = t.ShellBlue, Fill = t.ShellBlueDim },
                new ChartSeries { Values = _viewModel.CpuUserHistory.Values, Stroke = t.ShellCyan, Fill = t.ShellCyanDim },
                new ChartSeries { Values = _viewModel.CpuSystemHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> OverviewGpuSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.SelectedGpu.UtilHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim },
                new ChartSeries { Values = _viewModel.SelectedGpu.MemBandwidthHistory.Values, Stroke = t.ShellBlue, Fill = t.ShellSubtleDim }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> OverviewGpuMemSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return [new ChartSeries { Values = _viewModel.SelectedGpu.MemHistory.Values, Stroke = t.ShellCyan, Fill = t.ShellCyanDim }];
        }
    }

    private IReadOnlyList<ChartSeries> OverviewMemorySeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.CacheHistory.Values, Stroke = t.ShellSubtle, Fill = t.ShellSubtleDim },
                new ChartSeries { Values = _viewModel.MemoryHistory.Values, Stroke = t.ShellYellow, Fill = t.ShellYellowDim }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> OverviewDiskSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.DiskReadHistory.Values, Stroke = t.ShellGreen, Fill = t.ShellGreenDim },
                new ChartSeries { Values = _viewModel.DiskWriteHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> SelectedDiskSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.SelectedDisk.ReadHistory.Values, Stroke = t.ShellGreen, Fill = t.ShellGreenDim },
                new ChartSeries { Values = _viewModel.SelectedDisk.WriteHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> OverviewNetSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.NetRxHistory.Values, Stroke = t.ShellCyan, Fill = t.ShellCyanDim },
                new ChartSeries { Values = _viewModel.NetTxHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim, Mirror = true }
            ];
        }
    }

    private IReadOnlyList<ChartSeries> SelectedNicSeries
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is null) return [];
            VelaThemeTokens t = Tokens;
            return
            [
                new ChartSeries { Values = _viewModel.SelectedNic.RxHistory.Values, Stroke = t.ShellCyan, Fill = t.ShellCyanDim },
                new ChartSeries { Values = _viewModel.SelectedNic.TxHistory.Values, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim, Mirror = true }
            ];
        }
    }

    private IReadOnlyList<KvItem> CpuDetailItems => WrapKv(_viewModel?.CpuDetails);
    private IReadOnlyList<KvItem> GpuDetailItems => WrapKv(_viewModel?.SelectedGpu.Details);
    private IReadOnlyList<KvItem> MemoryDetailItems => WrapKv(_viewModel?.MemoryDetails);
    private IReadOnlyList<KvItem> DiskDetailItems => WrapKv(_viewModel?.DiskDetails);
    private IReadOnlyList<KvItem> NicDetailItems => WrapKv(_viewModel?.SelectedNic.Details);

    private KvItem[] WrapKv(IReadOnlyList<KeyValueRow>? rows)
    {
        _ = _vmRevision.Value;
        if (rows is null || rows.Count == 0) return [];
        var list = new KvItem[rows.Count];
        for (int i = 0; i < rows.Count; i++) list[i] = new KvItem($"{rows[i].Key}:{i}", rows[i]);
        return list;
    }

    private IReadOnlyList<CoreRowItem> CoreRowItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { CoreRows.Count: > 0 } vm) return [];
            var list = new CoreRowItem[vm.CoreRows.Count];
            for (int i = 0; i < vm.CoreRows.Count; i++) list[i] = new CoreRowItem($"{vm.CoreRows[i].Label}:{i}", vm.CoreRows[i]);
            return list;
        }
    }

    private IReadOnlyList<GpuRowItem> GpuItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Gpus.Count: > 0 } vm) return [];
            VelaThemeTokens t = Tokens;
            var list = new GpuRowItem[vm.Gpus.Count];
            for (int i = 0; i < vm.Gpus.Count; i++)
            {
                GpuCardRow row = vm.Gpus[i];
                list[i] = new GpuRowItem(
                    $"{row.Label}:{i}",
                    row,
                    [new ChartSeries { Values = row.UtilHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim }]);
            }
            return list;
        }
    }

    private IReadOnlyList<GpuProcItem> GpuProcessItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { GpuProcesses.Count: > 0 } vm) return [];
            var list = new GpuProcItem[vm.GpuProcesses.Count];
            for (int i = 0; i < vm.GpuProcesses.Count; i++)
            {
                GpuProcessRow r = vm.GpuProcesses[i];
                list[i] = new GpuProcItem($"{r.Pid}:{i}", r, r.Pid.ToString(CultureInfo.InvariantCulture));
            }
            return list;
        }
    }

    private IReadOnlyList<MemProcItem> TopMemoryProcessItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { TopMemoryProcesses.Count: > 0 } vm) return [];
            var list = new MemProcItem[vm.TopMemoryProcesses.Count];
            for (int i = 0; i < vm.TopMemoryProcesses.Count; i++)
            {
                ProcessRow r = vm.TopMemoryProcesses[i];
                list[i] = new MemProcItem($"{r.Pid}:{i}", r, r.Pid.ToString(CultureInfo.InvariantCulture));
            }
            return list;
        }
    }

    private IReadOnlyList<DiskRowItem> DiskItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Disks.Count: > 0 } vm) return [];
            VelaThemeTokens t = Tokens;
            var list = new DiskRowItem[vm.Disks.Count];
            for (int i = 0; i < vm.Disks.Count; i++)
            {
                DiskDeviceRow d = vm.Disks[i];
                ColorRgba pctColor = d.IsCrit ? t.Error : d.IsWarn ? t.Warning : t.ShellGreen;
                list[i] = new DiskRowItem($"{d.Name}:{i}", d, pctColor);
            }
            return list;
        }
    }

    private IReadOnlyList<PartitionRowItem> PartitionItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Partitions.Count: > 0 } vm) return [];
            VelaThemeTokens t = Tokens;
            var list = new PartitionRowItem[vm.Partitions.Count];
            for (int i = 0; i < vm.Partitions.Count; i++)
            {
                PartitionRow part = vm.Partitions[i];
                ColorRgba pctColor = part.IsCrit ? t.Error : part.IsWarn ? t.Warning : t.ShellGreen;
                list[i] = new PartitionRowItem($"{part.MountPoint}:{i}", part, pctColor, i % 2 == 1);
            }
            return list;
        }
    }

    private IReadOnlyList<NicRowItem> NicItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Nics.Count: > 0 } vm) return [];
            VelaThemeTokens t = Tokens;
            var list = new NicRowItem[vm.Nics.Count];
            for (int i = 0; i < vm.Nics.Count; i++)
            {
                NicRow nic = vm.Nics[i];
                list[i] = new NicRowItem(
                    $"{nic.Name}:{i}",
                    nic,
                    [
                        new ChartSeries { Values = nic.RxHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellCyan, Fill = t.ShellCyanDim },
                        new ChartSeries { Values = nic.TxHistory.Values, StrokeThickness = 1.2d, Stroke = t.ShellMagenta, Fill = t.ShellMagentaDim, Mirror = true }
                    ]);
            }
            return list;
        }
    }

    private IReadOnlyList<ConnRowItem> ConnectionItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { TopConnections.Count: > 0 } vm) return [];
            var list = new ConnRowItem[vm.TopConnections.Count];
            for (int i = 0; i < vm.TopConnections.Count; i++) list[i] = new ConnRowItem($"{vm.TopConnections[i].Peer}:{i}", vm.TopConnections[i]);
            return list;
        }
    }

    private void HandleSelectPage(string page) => ExecuteCommand(_viewModel?.SelectPageCommand, page);
    private void HandleSetInterval(string seconds) => ExecuteCommand(_viewModel?.SetIntervalCommand, seconds);
    private void HandleTogglePause() => ExecuteCommand(_viewModel?.TogglePauseCommand);
    private void HandleSetCoreSort(string mode) => ExecuteCommand(_viewModel?.SetCoreSortCommand, mode);
    private void HandleSetCoreView(string mode) => ExecuteCommand(_viewModel?.SetCoreViewCommand, mode);
    private void HandleSelectGpu(GpuCardRow row) => ExecuteCommand(_viewModel?.SelectGpuCommand, row);
    private void HandleSelectDisk(DiskDeviceRow row) => ExecuteCommand(_viewModel?.SelectDiskCommand, row);
    private void HandleSelectNic(NicRow row) => ExecuteCommand(_viewModel?.SelectNicCommand, row);

    private void HandleGpuStripScroll(RoutedEvent evt) => ScrollHorizontalStrip(_gpuStripNode, evt);
    private void HandleNicStripScroll(RoutedEvent evt) => ScrollHorizontalStrip(_nicStripNode, evt);

    private void ScrollHorizontalStrip(NodeId stripNode, RoutedEvent evt)
    {
        if (MountedArena is not { } arena || stripNode.IsNone || !arena.IsAlive(stripNode))
        {
            return;
        }
        float delta = MathF.Abs(evt.DeltaX) > 0.01f ? evt.DeltaX : evt.DeltaY;
        if (MathF.Abs(delta) > 0.01f && WowUI.Layout.LayoutStyleTable.ScrollBy(arena, stripNode, delta, 0f))
        {
            evt.PreventDefault();
            evt.StopPropagation();
        }
    }

    private void AttachWindowResize(INativeDesktopWindow? window)
    {
        DetachWindowResize();
        if (window is null)
        {
            return;
        }
        _observedWindow = window;
        if (window.LogicalWidth > 0f) _windowLogicalWidth = window.LogicalWidth;
        if (window.LogicalHeight > 0f) _windowLogicalHeight = window.LogicalHeight;
        window.Resized += OnWindowResized;
    }

    private void DetachWindowResize()
    {
        if (_observedWindow is not null)
        {
            _observedWindow.Resized -= OnWindowResized;
            _observedWindow = null;
        }
    }

    private void OnWindowResized(int physicalWidth, int physicalHeight, float scaleFactor)
    {
        float scale = scaleFactor > 0f ? scaleFactor : 1f;
        _windowLogicalWidth = physicalWidth / scale;
        _windowLogicalHeight = physicalHeight / scale;
        VelaUiDispatcher.Post(BumpRevision);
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
        DetachWindowResize();
        ResourceMonitorWindowViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null) return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.CoreRows.CollectionChanged += OnCollectionChanged;
        _viewModel.Gpus.CollectionChanged += OnCollectionChanged;
        _viewModel.GpuProcesses.CollectionChanged += OnCollectionChanged;
        _viewModel.TopMemoryProcesses.CollectionChanged += OnCollectionChanged;
        _viewModel.Disks.CollectionChanged += OnCollectionChanged;
        _viewModel.Partitions.CollectionChanged += OnCollectionChanged;
        _viewModel.Nics.CollectionChanged += OnCollectionChanged;
        _viewModel.TopConnections.CollectionChanged += OnCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null) return;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.CoreRows.CollectionChanged -= OnCollectionChanged;
        _viewModel.Gpus.CollectionChanged -= OnCollectionChanged;
        _viewModel.GpuProcesses.CollectionChanged -= OnCollectionChanged;
        _viewModel.TopMemoryProcesses.CollectionChanged -= OnCollectionChanged;
        _viewModel.Disks.CollectionChanged -= OnCollectionChanged;
        _viewModel.Partitions.CollectionChanged -= OnCollectionChanged;
        _viewModel.Nics.CollectionChanged -= OnCollectionChanged;
        _viewModel.TopConnections.CollectionChanged -= OnCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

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
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        AttachWindowResize(WindowSession?.Window);
        disposables.Add(new ActionDisposable(DetachWindowResize));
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
