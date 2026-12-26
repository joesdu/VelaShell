using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using VelaShell.Controls.Themes;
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
/// 远端任务管理器窗口。键位与系统任务管理器对齐: Del 结束任务、F5 立即刷新、Esc 关闭窗口。
/// </summary>
public partial class ProcessManagerView
{
    internal sealed record ProcessRowItem(
        string Key,
        ProcessRowViewModel Row,
        float IndentPx,
        string ThreadsText,
        bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private ProcessManagerViewModel? _viewModel;
    private ArcContextMenu? _rowMenu;

    /// <summary>构造无参远端任务管理器窗口。</summary>
    public ProcessManagerView()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造远端任务管理器窗口。</summary>
    public ProcessManagerView(ProcessManagerViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的进程管理器视图模型。</summary>
    public ProcessManagerViewModel? ViewModel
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
                WindowSession?.Window.SetTitle(Strings.Format("Proc_TitleFormat", _viewModel.HostLabel));
            }
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as ProcessManagerViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开远端任务管理器并立刻拉取首轮数据。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        string title = _viewModel is not null
            ? Strings.Format("Proc_TitleFormat", _viewModel.HostLabel)
            : Strings.Get("Cmd_ProcessManager");
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 1016,
            height: 656,
            minWidth: 896f,
            minHeight: 436f,
            owner: owner);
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

    private static VelaThemeTokens ThemeTokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba GaugeCpuColor => ThemeTokens.GaugeCpu;
    private static ColorRgba GaugeMemColor => ThemeTokens.GaugeMemory;
    private static ColorRgba GaugeWarnColor => ThemeTokens.GaugeWarn;
    private static ColorRgba GaugeCritColor => ThemeTokens.GaugeCritical;
    private static ColorRgba MutedColor => ThemeTokens.TextMuted;
    private static ColorRgba SecondaryColor => ThemeTokens.TextSecondary;

    private static string TreeViewLabel => LocalizedStrings.Instance["Proc_TreeView"];
    private static string ShowKernelThreadsLabel => LocalizedStrings.Instance["Proc_ShowKernelThreads"];
    private static string SpeedPrefixText => LocalizedStrings.Instance["Proc_Speed"];
    private static string RefreshLabel => LocalizedStrings.Instance["Proc_Refresh"];
    private static string EndTaskLabel => LocalizedStrings.Instance["Proc_EndTask"];
    private static string EndTreeLabel => LocalizedStrings.Instance["Proc_EndTree"];
    private static string ForceEndLabel => LocalizedStrings.Instance["Proc_ForceEnd"];
    private static string SetPriorityLabel => LocalizedStrings.Instance["Proc_SetPriority"];
    private static string CopyCommandLabel => LocalizedStrings.Instance["Proc_CopyCommand"];
    private static string SearchPlaceholder => LocalizedStrings.Instance["Proc_SearchPlaceholder"];
    private static string ColNameText => LocalizedStrings.Instance["Proc_ColName"];
    private static string ColPidText => LocalizedStrings.Instance["Proc_ColPid"];
    private static string ColUserText => LocalizedStrings.Instance["Proc_ColUser"];
    private static string ColCpuText => LocalizedStrings.Instance["Proc_ColCpu"];
    private static string ColMemoryText => LocalizedStrings.Instance["Proc_ColMemory"];
    private static string ColThreadsText => LocalizedStrings.Instance["Proc_ColThreads"];
    private static string ColStateText => LocalizedStrings.Instance["Proc_ColState"];
    private static string ColTimeText => LocalizedStrings.Instance["Proc_ColTime"];
    private static string CpuNormalisedTip => LocalizedStrings.Instance["Proc_CpuNormalisedTip"];
    private static string ColCommandText => LocalizedStrings.Instance["Proc_ColCommand"];
    private static string UnavailableText => LocalizedStrings.Instance["Proc_Unavailable"];
    private static string UnavailableHintText => LocalizedStrings.Instance["Proc_UnavailableHint"];

    private string HeaderHostText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HostLabel ?? LocalizedStrings.Instance["Cmd_ProcessManager"];
        }
    }

    private string SpeedLabelText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.SpeedLabel ?? LocalizedStrings.Instance["Proc_SpeedNormal"];
        }
    }

    private string NameSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.NameSortGlyph ?? string.Empty; } }
    private string PidSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.PidSortGlyph ?? string.Empty; } }
    private string UserSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.UserSortGlyph ?? string.Empty; } }
    private string CpuSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.CpuSortGlyph ?? string.Empty; } }
    private string MemSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.MemSortGlyph ?? string.Empty; } }
    private string ThreadsSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.ThreadsSortGlyph ?? string.Empty; } }
    private string StateSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.StateSortGlyph ?? string.Empty; } }
    private string TimeSortGlyph { get { _ = _vmRevision.Value; return _viewModel?.TimeSortGlyph ?? string.Empty; } }

    private string SearchText { get { _ = _vmRevision.Value; return _viewModel?.SearchText ?? string.Empty; } }
    private bool ShowTree { get { _ = _vmRevision.Value; return _viewModel?.ShowTree == true; } }
    private bool ShowKernelThreads { get { _ = _vmRevision.Value; return _viewModel?.ShowKernelThreads == true; } }
    private double CpuPercent { get { _ = _vmRevision.Value; return _viewModel?.CpuPercent ?? 0d; } }
    private double MemoryPercent { get { _ = _vmRevision.Value; return _viewModel?.MemoryPercent ?? 0d; } }
    private string CpuSummaryText { get { _ = _vmRevision.Value; return _viewModel?.CpuSummary ?? string.Empty; } }
    private string MemoryPercentSummaryText { get { _ = _vmRevision.Value; return _viewModel?.MemoryPercentSummary ?? string.Empty; } }
    private string MemorySummaryText { get { _ = _vmRevision.Value; return _viewModel?.MemorySummary ?? string.Empty; } }
    private string CountSummaryText { get { _ = _vmRevision.Value; return _viewModel?.CountSummary ?? string.Empty; } }
    private string CoresSummaryText { get { _ = _vmRevision.Value; return _viewModel?.CoresSummary ?? string.Empty; } }
    private string StatusMessageText { get { _ = _vmRevision.Value; return _viewModel?.StatusMessage ?? string.Empty; } }
    private bool IsUnavailable { get { _ = _vmRevision.Value; return _viewModel?.IsUnavailable == true; } }
    private bool HasSelectedProcess { get { _ = _vmRevision.Value; return _viewModel?.SelectedProcess is not null; } }
    private WowUI.Controls.PortalOverlayManager? ActiveOverlays => WindowSession?.Context.Overlays;

    private IReadOnlyList<ArcMenuItem> SpeedMenuItems
    {
        get
        {
            string current = SpeedLabelText;
            string high = LocalizedStrings.Instance["Proc_SpeedHigh"];
            string normal = LocalizedStrings.Instance["Proc_SpeedNormal"];
            string low = LocalizedStrings.Instance["Proc_SpeedLow"];
            string paused = LocalizedStrings.Instance["Proc_SpeedPaused"];
            return
            [
                new("spd-high", high, Checked: string.Equals(current, high, StringComparison.Ordinal), OnSelect: () => ExecuteCommand(_viewModel?.SetSpeedCommand, "High")),
                new("spd-normal", normal, Checked: string.Equals(current, normal, StringComparison.Ordinal), OnSelect: () => ExecuteCommand(_viewModel?.SetSpeedCommand, "Normal")),
                new("spd-low", low, Checked: string.Equals(current, low, StringComparison.Ordinal), OnSelect: () => ExecuteCommand(_viewModel?.SetSpeedCommand, "Low")),
                ArcMenuItem.Separator("spd-sep"),
                new("spd-paused", paused, Checked: string.Equals(current, paused, StringComparison.Ordinal), OnSelect: () => ExecuteCommand(_viewModel?.SetSpeedCommand, "Paused")),
            ];
        }
    }

    private IReadOnlyList<ArcMenuItem> PriorityMenuItems =>
    [
        new("prio-rt", LocalizedStrings.Instance["Proc_PriorityRealtime"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "-20")),
        new("prio-hi", LocalizedStrings.Instance["Proc_PriorityHigh"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "-10")),
        new("prio-an", LocalizedStrings.Instance["Proc_PriorityAboveNormal"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "-5")),
        new("prio-nm", LocalizedStrings.Instance["Proc_PriorityNormal"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "0")),
        new("prio-bn", LocalizedStrings.Instance["Proc_PriorityBelowNormal"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "5")),
        new("prio-lo", LocalizedStrings.Instance["Proc_PriorityLow"], OnSelect: () => ExecuteCommand(_viewModel?.SetPriorityCommand, "10")),
    ];

    private IReadOnlyList<ArcMenuItem> RowContextMenuItems
    {
        get
        {
            _ = _vmRevision.Value;
            bool enabled = HasSelectedProcess;
            return
            [
                new("ctx-end", EndTaskLabel, Disabled: !enabled, OnSelect: HandleEndTask),
                new("ctx-tree", EndTreeLabel, Disabled: !enabled, OnSelect: HandleEndTree),
                new("ctx-force", ForceEndLabel, Danger: true, Disabled: !enabled, OnSelect: HandleForceEnd),
                ArcMenuItem.Separator("ctx-sep-1"),
                new("ctx-prio", SetPriorityLabel, Disabled: !enabled, Children: PriorityMenuItems),
                ArcMenuItem.Separator("ctx-sep-2"),
                new("ctx-copy", CopyCommandLabel, Disabled: !enabled, OnSelect: HandleCopyCommand),
            ];
        }
    }

    private IReadOnlyList<ProcessRowItem> ProcessItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Processes: { Count: > 0 } procs })
            {
                return [];
            }
            ProcessRowViewModel? selected = _viewModel.SelectedProcess;
            var list = new ProcessRowItem[procs.Count];
            for (int i = 0; i < procs.Count; i++)
            {
                ProcessRowViewModel row = procs[i];
                list[i] = new ProcessRowItem(
                    $"{row.PidText}:{i}",
                    row,
                    (float)row.IndentWidth,
                    row.Threads.ToString(CultureInfo.InvariantCulture),
                    ReferenceEquals(row, selected));
            }
            return list;
        }
    }

    private void HandleSearchChanged(string v) { _viewModel?.SearchText = v ?? string.Empty; }
    private void HandleShowTreeChanged(bool v) { _viewModel?.ShowTree = v; }
    private void HandleShowKernelThreadsChanged(bool v) { _viewModel?.ShowKernelThreads = v; }
    private void HandleSort(string col) => ExecuteCommand(_viewModel?.SortCommand, col);
    private void HandleRefresh() => ExecuteCommand(_viewModel?.RefreshCommand);
    private void HandleEndTask() => ExecuteCommand(_viewModel?.EndTaskCommand);
    private void HandleEndTree() => ExecuteCommand(_viewModel?.EndTaskTreeCommand);
    private void HandleForceEnd() => ExecuteCommand(_viewModel?.ForceEndTaskCommand);
    private void HandleCopyCommand() => ExecuteCommand(_viewModel?.CopyCommandLineCommand);

    private void SelectProcess(ProcessRowViewModel row)
    {
        if (_viewModel is not null)
        {
            _viewModel.SelectedProcess = row;
            BumpRevision();
        }
    }

    private void HandleRowContextMenu(RoutedEvent evt, ProcessRowViewModel row)
    {
        evt.PreventDefault();
        evt.StopPropagation();
        SelectProcess(row);
        if (_rowMenu is not null)
        {
            _rowMenu.Items = RowContextMenuItems;
            _rowMenu.OpenAt(evt.PointerX, evt.PointerY);
        }
    }

    private void HandleToggleExpand(RoutedEvent evt, ProcessRowViewModel row)
    {
        evt.StopPropagation();
        ExecuteCommand(_viewModel?.ToggleExpandCommand, row);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        switch ((VirtualKey)evt.KeyCode)
        {
            case VirtualKey.Escape when evt.Modifiers == KeyModifiers.None:
                evt.StopPropagation();
                RequestClose();
                return;
            case VirtualKey.F5:
                evt.StopPropagation();
                HandleRefresh();
                return;
            // Del 只在焦点不在输入框时结束任务，避免在搜索框按 Delete 误杀进程。
            case VirtualKey.Delete when HasSelectedProcess && !IsInputTarget(evt.Target):
                evt.StopPropagation();
                HandleEndTask();
                return;
        }
    }

    private bool IsInputTarget(NodeId target)
    {
        if (MountedArena is not { } arena || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Input)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void HandleClosed()
    {
        ProcessManagerViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.ConfirmAction = (title, body) =>
            MessageDialog.ConfirmAsync(title, body, danger: true, owner: WindowSession);
        _viewModel.CopyToClipboard = text =>
            VelaUiHost.Clipboard.SetTextAsync(text).AsTask();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Processes.CollectionChanged += OnProcessesCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Processes.CollectionChanged -= OnProcessesCollectionChanged;
        _viewModel.ConfirmAction = null;
        _viewModel.CopyToClipboard = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnProcessesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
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
