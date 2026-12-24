using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>消息中心面板视图:侧边栏铃铛切换的非模态浮层,表头支持拖动并持久化偏移。</summary>
public partial class NotificationPanelView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private NotificationPanelViewModel? _observed;
    private bool _dragging;
    private float _dragStartX;
    private float _dragStartY;
    private double _dragOriginOffsetX;
    private double _dragOriginOffsetY;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public NotificationPanelViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal float OffsetX { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetX ?? 0d); } }
    internal float OffsetY { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetY ?? 0d); } }
    internal bool HasUnread { get { _ = _rev.Value; return ViewModel?.HasUnread == true; } }
    internal int UnreadCount { get { _ = _rev.Value; return ViewModel?.UnreadCount ?? 0; } }
    internal bool UnreadOnly { get { _ = _rev.Value; return ViewModel?.UnreadOnly == true; } }
    internal bool IsEmpty { get { _ = _rev.Value; return ViewModel?.IsEmpty ?? true; } }
    internal string EmptyHint { get { _ = _rev.Value; return ViewModel?.EmptyHint ?? string.Empty; } }

    internal IReadOnlyList<NotificationItemViewModel> Items
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.Items is { } items ? [.. items] : [];
        }
    }

    internal static string TitleText => LocalizedStrings.Instance["Notify_Title"];
    internal static string UnreadOnlyText => LocalizedStrings.Instance["Notify_UnreadOnly"];
    internal static string UnreadOnlyTip => LocalizedStrings.Instance["Notify_UnreadOnlyTip"];
    internal static string MarkAllReadTip => LocalizedStrings.Instance["Notify_MarkAllRead"];
    internal static string ClearAllTip => LocalizedStrings.Instance["Notify_ClearAll"];
    internal static string CloseTip => LocalizedStrings.Instance["Notify_Close"];
    internal static string RemoveTip => LocalizedStrings.Instance["Notify_Remove"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba SecondaryColor => VelaUiHost.ThemeState.Tokens.Value.TextSecondary;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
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

    private void BindViewModel(NotificationPanelViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Items is INotifyCollectionChanged oldCol)
            {
                oldCol.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Items is INotifyCollectionChanged newCol)
            {
                newCol.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleDragStart(RoutedEvent e)
    {
        if (e.PointerButton != 0 || ViewModel is not { } vm)
        {
            return;
        }
        if (MountedArena is { } arena && IsInsideButton(arena, e.Target))
        {
            return;
        }
        _dragging = true;
        _dragStartX = e.PointerX;
        _dragStartY = e.PointerY;
        _dragOriginOffsetX = vm.PanelOffsetX;
        _dragOriginOffsetY = vm.PanelOffsetY;
    }

    private void HandleDragMove(RoutedEvent e)
    {
        if (!_dragging || ViewModel is not { } vm)
        {
            return;
        }
        vm.PanelOffsetX = _dragOriginOffsetX + (e.PointerX - _dragStartX);
        vm.PanelOffsetY = _dragOriginOffsetY + (e.PointerY - _dragStartY);
    }

    private void HandleDragEnd(RoutedEvent e)
    {
        if (!_dragging)
        {
            return;
        }
        _dragging = false;
        ViewModel?.PersistPanelPosition();
    }

    private static bool IsInsideButton(NodeArena arena, NodeId target)
    {
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void ToggleUnreadOnly()
    {
        if (ViewModel is { } vm)
        {
            vm.UnreadOnly = !vm.UnreadOnly;
        }
    }

    private void MarkAllRead() => Execute(ViewModel?.MarkAllReadCommand, null);
    private void ClearAll() => Execute(ViewModel?.ClearCommand, null);
    private void ClosePanel() => Execute(ViewModel?.CloseCommand, null);
    private void ActivateItem(string id) => Execute(ViewModel?.ActivateCommand, id);
    private void ActivateSecondary(string id) => Execute(ViewModel?.ActivateSecondaryCommand, id);
    private void RemoveItem(string id) => Execute(ViewModel?.RemoveCommand, id);

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
