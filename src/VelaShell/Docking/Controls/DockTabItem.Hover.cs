using VelaShell.Services;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;

namespace VelaShell.Docking.Controls;

public partial class DockTabItem
{
    private (float X, float Y)? _titlePointer;
    private IDisposable? _hoverDelay;
    private OverlayEntry? _monitorTip;

    private void BindMonitorHover(ref DisposableBag disposables)
    {
        ResourceMonitorViewModel? previous = Terminal?.ResourceMonitor;
        disposables.Add(new ReactiveEffect(() =>
        {
            _ = ModelRevision;
            var monitor = Terminal?.ResourceMonitor;
            if (IsEditingTitle || IsDragging)
            {
                DismissMonitor();
            }
            else if (!ReferenceEquals(previous, monitor))
            {
                // 握手完成 / 重连会换掉模型，不能继续轮询原会话。
                _monitorTip?.Close();
                ScheduleMonitor();
            }
            previous = monitor;
        }, ReactiveScheduler.Current));
    }

    private void HandleTerminalPointerDown(RoutedEvent evt)
    {
        DismissMonitor();
        HandleTabPointerDown(evt);
    }

    private void HandleTitleEnter(RoutedEvent evt)
    {
        _titlePointer = (evt.PointerX, evt.PointerY);
        ScheduleMonitor();
    }

    private void HandleTitleMove(RoutedEvent evt)
    {
        if (_titlePointer is { } point && point != (evt.PointerX, evt.PointerY) && _monitorTip is null)
        {
            HandleTitleEnter(evt);
        }
    }

    private void HandleTitleLeave(RoutedEvent _)
    {
        _titlePointer = null;
        ScheduleClose();
    }

    private void ScheduleMonitor()
    {
        CancelDelay();
        if (_titlePointer.HasValue && _monitorTip is null && Terminal?.ResourceMonitor is not null)
        {
            DelayHover(400, ShowMonitor);
        }
    }

    private void ScheduleClose()
    {
        CancelDelay();
        if (_monitorTip is not null)
        {
            // 留出从标题移入浮层的间隙。
            DelayHover(150, DismissMonitor);
        }
    }

    private void DelayHover(int milliseconds, Action callback)
    {
        // RunOnce 可能已经把回调排入 UI 队列；只接受最后一次悬停。
        IDisposable? pending = null;
        _hoverDelay = pending = VelaUiDispatcher.RunOnce(TimeSpan.FromMilliseconds(milliseconds), () =>
        {
            if (!ReferenceEquals(_hoverDelay, pending)) return;
            _hoverDelay = null;
            callback();
        });
    }

    private void CancelDelay()
    {
        _hoverDelay?.Dispose();
        _hoverDelay = null;
    }

    private void DismissMonitor()
    {
        _titlePointer = null;
        CancelDelay();
        _monitorTip?.Close();
    }

    private void ShowMonitor()
    {
        if (_titlePointer is not { } point || IsEditingTitle || IsDragging || Terminal?.ResourceMonitor is not { } monitor
            || MountedArena is not { } arena || PortalOverlayManager.TryGetForArena(arena) is not { } overlays)
        {
            return;
        }

        // 磁盘行数及可用状态随采样变化。固定靠近指针的一边，另一边随内容自然伸展。
        LayoutRect viewport = ResolveViewportRect(default);
        const float width = 280f, margin = 8f, gap = 16f;
        bool above = point.Y > viewport.Height / 2f;
        float inset = (above ? viewport.Height - point.Y : point.Y) + gap;
        _monitorTip = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Tooltip,
            DebugName = "vela-tab-monitor",
            Width = width,
            DismissOnClickOutside = false,
            RestoreFocusOnClose = false,
            OnClosed = (_, _) => _monitorTip = null
        }, (ref ComponentMountContext ctx, NodeId host, NodeId before, ref DisposableBag bag) =>
        {
            ref var layout = ref LayoutStyleTable.Edit(arena, host);
            layout.InsetLeft = LayoutLength.Px(Math.Clamp(point.X, margin, Math.Max(margin, viewport.Width - width - margin)));
            if (above) layout.InsetBottom = LayoutLength.Px(inset);
            else layout.InsetTop = LayoutLength.Px(inset);
            layout.MaxHeight = LayoutLength.Px(Math.Max(0f, viewport.Height - inset - margin));
            layout.OverflowY = OverflowMode.Scroll;
            arena.AddEventListener(host, EventKind.PointerEnter, _ => CancelDelay());
            arena.AddEventListener(host, EventKind.PointerLeave, _ => ScheduleClose());
            ctx.MountChild(new ResourceMonitorView { ViewModel = monitor }, host, ref bag);
        });
    }
}
