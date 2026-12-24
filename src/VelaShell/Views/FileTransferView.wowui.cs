using ReactiveUI.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>文件传输视图，展示传输进度与结果提示；表头可拖动，位置跨会话保留。</summary>
public partial class FileTransferView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private readonly List<(INotifyPropertyChanged Source, PropertyChangedEventHandler Handler)> _itemSubscriptions = [];
    private FileTransferViewModel? _observedVm;
    private bool _dragging;
    private int _dragPointerId;
    private NodeId _rootNode = NodeId.None;
    private float _dragStartX;
    private float _dragStartY;
    private double _dragOriginOffsetX;
    private double _dragOriginOffsetY;

    /// <summary>初始化文件传输浮动视图。</summary>
    public FileTransferView() { }

    /// <summary>使用指定视图模型初始化文件传输视图。</summary>
    public FileTransferView(FileTransferViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public FileTransferViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsPanelVisible { get { _ = _rev.Value; return ViewModel?.IsPanelVisible == true; } }
    internal bool IsBatchActive { get { _ = _rev.Value; return ViewModel?.IsBatchActive == true; } }
    internal bool IsPreparing { get { _ = _rev.Value; return ViewModel?.IsPreparing == true; } }
    internal int PendingCount { get { _ = _rev.Value; return ViewModel?.PendingCount ?? 0; } }
    internal string PreparingText { get { _ = _rev.Value; return ViewModel?.PreparingText ?? string.Empty; } }
    internal float PanelOffsetX { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetX ?? 0d); } }
    internal float PanelOffsetY { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetY ?? 0d); } }

    internal static string TitleText => LocalizedStrings.Instance["Transfer_Title"];
    internal static string CancelText => LocalizedStrings.Instance["Cancel"];
    internal static string CancelRemainingTip => LocalizedStrings.Instance["Transfer_CancelRemainingTip"];
    internal static string ClearCompletedText => LocalizedStrings.Instance["Transfer_ClearCompleted"];
    internal static string CollapseTip => LocalizedStrings.Instance["Transfer_CollapseTip"];
    internal static string ResumeText => LocalizedStrings.Instance["Transfer_Resume"];
    internal static string ResumeTip => LocalizedStrings.Instance["Transfer_ResumeTip"];
    internal static string DiscardText => LocalizedStrings.Instance["Transfer_Discard"];
    internal static string DiscardTip => LocalizedStrings.Instance["Transfer_DiscardTip"];
    internal static string RetryText => LocalizedStrings.Instance["Transfer_Retry"];
    internal static string CancelItemTip => LocalizedStrings.Instance["Transfer_CancelItemTip"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    internal IReadOnlyList<PausedTransferBatchViewModel> PausedBatches
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.PausedBatches is { } list
                ? list.ToArray()
                : Array.Empty<PausedTransferBatchViewModel>();
        }
    }

    internal IReadOnlyList<TransferItemViewModel> Transfers
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.Transfers is { } list
                ? list.ToArray()
                : Array.Empty<TransferItemViewModel>();
        }
    }

    internal static ColorRgba GetStatusColor(TransferItemViewModel item)
    {
        var tokens = VelaUiHost.ThemeState.Tokens.Value;
        if (item.IsCompleted)
        {
            return tokens.StatusConnected;
        }
        if (item.IsFailed)
        {
            return tokens.Error;
        }
        if (item.IsWaiting || item.IsCancelled)
        {
            return tokens.TextMuted;
        }
        return tokens.Accent;
    }

    internal static ArcStatus GetProgressStatus(TransferItemViewModel item)
    {
        if (item.IsCompleted)
        {
            return ArcStatus.Success;
        }
        if (item.IsFailed)
        {
            return ArcStatus.Danger;
        }
        return ArcStatus.Info;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            arena.AddEventListener(_rootNode, EventKind.LostPointerCapture, HandleDragLostCapture);
            disposables.Add(new ActionDisposable(() =>
                arena.RemoveEventListener(_rootNode, EventKind.LostPointerCapture, HandleDragLostCapture)));
        }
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

    private void BindViewModel(FileTransferViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Transfers.CollectionChanged -= OnCollectionChanged;
            _observedVm.PausedBatches.CollectionChanged -= OnCollectionChanged;
            ClearRowSubscriptions();
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Transfers.CollectionChanged += OnCollectionChanged;
            _observedVm.PausedBatches.CollectionChanged += OnCollectionChanged;
            RebindRowSubscriptions(_observedVm);
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_observedVm is { } vm)
        {
            RebindRowSubscriptions(vm);
        }
        BumpRevision();
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void RebindRowSubscriptions(FileTransferViewModel vm)
    {
        ClearRowSubscriptions();
        foreach (TransferItemViewModel item in vm.Transfers)
        {
            item.PropertyChanged += OnVmPropertyChanged;
            _itemSubscriptions.Add((item, OnVmPropertyChanged));
        }
        foreach (PausedTransferBatchViewModel batch in vm.PausedBatches)
        {
            batch.PropertyChanged += OnVmPropertyChanged;
            _itemSubscriptions.Add((batch, OnVmPropertyChanged));
        }
    }

    private void ClearRowSubscriptions()
    {
        foreach ((INotifyPropertyChanged source, PropertyChangedEventHandler handler) in _itemSubscriptions)
        {
            source.PropertyChanged -= handler;
        }
        _itemSubscriptions.Clear();
    }

    private void HandlePointerEnter(RoutedEvent _) => ViewModel?.SetPointerOver(true);
    private void HandlePointerLeave(RoutedEvent _) => ViewModel?.SetPointerOver(false);

    private void HandleDragPointerDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm || e.PointerButton != 0)
        {
            return;
        }
        _dragging = true;
        _dragPointerId = e.PointerId;
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            arena.SetPointerCapture(_rootNode, e.PointerId);
        }
        _dragStartX = e.PointerX;
        _dragStartY = e.PointerY;
        _dragOriginOffsetX = vm.PanelOffsetX;
        _dragOriginOffsetY = vm.PanelOffsetY;
    }

    private void HandleDragPointerMove(RoutedEvent e)
    {
        if (!_dragging || e.PointerId != _dragPointerId || ViewModel is not { } vm)
        {
            return;
        }
        double nextX = _dragOriginOffsetX + (e.PointerX - _dragStartX);
        double nextY = _dragOriginOffsetY + (e.PointerY - _dragStartY);
        vm.PanelOffsetX = Math.Clamp(nextX, -1200d, 1200d);
        vm.PanelOffsetY = Math.Clamp(nextY, -800d, 800d);
    }

    private void HandleDragPointerUp(RoutedEvent e)
    {
        if (!_dragging || e.PointerId != _dragPointerId)
        {
            return;
        }
        EndDrag(e.PointerId, persist: true);
    }

    private void HandleDragPointerCancel(RoutedEvent _) => EndDrag(_dragPointerId, persist: false);

    private void HandleDragLostCapture(RoutedEvent _)
    {
        if (_dragging)
        {
            EndDrag(_dragPointerId, persist: false);
        }
    }

    private void EndDrag(int pointerId, bool persist)
    {
        _dragging = false;
        _dragPointerId = 0;
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode)
            && arena.HasPointerCapture(_rootNode, pointerId))
        {
            arena.ReleasePointerCapture(_rootNode, pointerId);
        }
        if (persist && ViewModel is IDraggablePanel draggable)
        {
            draggable.PersistPanelPosition();
        }
    }

    private void HandleCancelAllClick() => ViewModel?.CancelAllCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleClearCompletedClick() => ViewModel?.ClearCompletedCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleHidePanelClick() => ViewModel?.HidePanelCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleResumePausedClick(Guid batchId) => ViewModel?.ResumePausedBatchCommand.Execute(batchId).Subscribe(_ => { }, _ => { });
    private void HandleDiscardPausedClick(Guid batchId) => ViewModel?.DiscardPausedBatchCommand.Execute(batchId).Subscribe(_ => { }, _ => { });
    private void HandleRetryClick(Guid transferId) => ViewModel?.RetryTransferCommand.Execute(transferId).Subscribe(_ => { }, _ => { });
    private void HandleCancelItemClick(Guid transferId) => ViewModel?.CancelTransferCommand.Execute(transferId).Subscribe(_ => { }, _ => { });

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
