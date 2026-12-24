using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>承载进程内 AI 插件 <see cref="WowComponent" /> 的右侧专属区,提供固定、悬浮自动隐藏、折叠与拖动调宽。</summary>
public partial class AiAssistantRegionView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private AiAssistantRegionViewModel? _observed;
    private IDisposable? _hideTimer;
    private bool _pointerOver;
    private float? _dragStartX;
    private double _dragStartWidth;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public AiAssistantRegionViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsRegionVisible { get { _ = _rev.Value; return ViewModel?.IsVisible == true; } }
    internal bool ShowPane { get { _ = _rev.Value; return ViewModel?.ShowPane == true; } }
    internal bool ShowRail { get { _ = _rev.Value; return ViewModel?.ShowRail == true; } }
    internal bool IsPinned { get { _ = _rev.Value; return ViewModel?.IsPinned == true; } }
    internal string TitleText { get { _ = _rev.Value; return ViewModel?.Title ?? string.Empty; } }
    internal float DisplayWidthPx { get { _ = _rev.Value; return ViewModel is { IsVisible: true } vm ? (float)vm.DisplayWidth : 0f; } }
    internal float PaneWidthPx { get { _ = _rev.Value; return ViewModel is { } vm ? (float)vm.PaneWidth : 360f; } }
    internal WowComponent? PluginContent { get { _ = _rev.Value; return ViewModel is { IsVisible: true, ShowPane: true, Content: WowComponent comp } ? comp : null; } }

    internal static string PinTip => LocalizedStrings.Instance["AiRegion_Pin"];
    internal static string CollapseTip => LocalizedStrings.Instance["AiRegion_Collapse"];
    internal static string HideTip => LocalizedStrings.Instance["AiRegion_Hide"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;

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
        disposables.Add(new ActionDisposable(() =>
        {
            CancelHideTimer();
            BindViewModel(null);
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

    private void BindViewModel(AiAssistantRegionViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();

    private void BumpRevision()
    {
        if (VelaUiDispatcher.CheckAccess())
        {
            _rev.Value++;
            return;
        }
        VelaUiDispatcher.Post(() => _rev.Value++);
    }

    private void HandlePointerEnter(RoutedEvent _)
    {
        _pointerOver = true;
        CancelHideTimer();
    }

    private void HandleRailHover(RoutedEvent _)
    {
        _pointerOver = true;
        CancelHideTimer();
        if (ViewModel is { IsAutoHide: true, IsVisible: true } vm)
        {
            vm.Activate();
        }
    }

    private void HandlePointerLeave(RoutedEvent _)
    {
        _pointerOver = false;
        ScheduleAutoHideIfNeeded();
    }

    private void ScheduleAutoHideIfNeeded()
    {
        CancelHideTimer();
        if (ViewModel is not { IsDocked: false, IsExpanded: true } || _pointerOver || _dragStartX.HasValue)
        {
            return;
        }
        _hideTimer = VelaUiDispatcher.RunOnce(TimeSpan.FromMilliseconds(300), () =>
        {
            _hideTimer = null;
            if (!_pointerOver && !_dragStartX.HasValue && ViewModel is { IsDocked: false } vm)
            {
                vm.Collapse();
            }
        });
    }

    private void CancelHideTimer()
    {
        _hideTimer?.Dispose();
        _hideTimer = null;
    }

    private void PinClick() => ViewModel?.TogglePin();
    private void CollapseClick() => ViewModel?.Collapse();
    private void HideClick() => ViewModel?.Hide();
    private void ExpandClick() => ViewModel?.Activate();

    private void HandleResizeStart(RoutedEvent e)
    {
        if (e.PointerButton != 0 || ViewModel is not { } vm)
        {
            return;
        }
        _dragStartX = e.PointerX;
        _dragStartWidth = vm.PaneWidth;
        CancelHideTimer();
        e.StopPropagation();
    }

    private void HandleResizeMove(RoutedEvent e)
    {
        if (_dragStartX is not { } startX || ViewModel is not { } vm)
        {
            return;
        }
        vm.Resize(_dragStartWidth + (startX - e.PointerX));
        e.StopPropagation();
    }

    private void HandleResizeEnd(RoutedEvent _)
    {
        _dragStartX = null;
    }
}
