using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 二级工具窗口与弹窗共用的 28px 无边框自绘标题栏（与主窗口 <see cref="TitleBarView" /> 及原版
/// <c>window-titlebar</c> 规范 1:1 对齐）：支持拖动、最大化状态下拖动还原、双击最大化与右侧动作插槽。
/// </summary>
public partial class SecondaryTitleBar
{
    private const float DragRestoreThreshold = 4f;

    private readonly ArcScopedState<bool> _isMaximized = new(false);
    private readonly ArcScopedState<bool> _isMaximizeNcHovered = new(false);
    private readonly ArcScopedState<float> _titleBarHeight = new((float)WindowChrome.TitleBarHeight);
    private readonly ArcScopedState<bool> _usesNativeTrafficLights = new(false);

    private NodeId _barNode = NodeId.None;
    private NodeId _maximizeBtnNode = NodeId.None;
    private IWindowChromeController? _observedController;
    private bool _pendingMaximizedDrag;
    private float _dragStartX;
    private float _dragStartY;

    internal bool IsMaximized => _isMaximized.Value;
    internal bool IsMaximizeNcHovered => _isMaximizeNcHovered.Value;
    internal float TitleBarHeightPx => _titleBarHeight.Value;
    internal bool UsesNativeTrafficLights => _usesNativeTrafficLights.Value;

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    internal LayoutRect? GetMaximizeButtonRect()
    {
        if (!ShowMinMax || MountedArena is not { } arena || _maximizeBtnNode.IsNone || !arena.IsAlive(_maximizeBtnNode))
        {
            return null;
        }
        LayoutRect box = arena.GetBoxModel(_maximizeBtnNode).BorderBox;
        return box.Width > 0f && box.Height > 0f ? box : null;
    }

    internal void SetMaximizeNcHover(bool hovered) => _isMaximizeNcHovered.Value = hovered;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _isMaximized.Attach(ref disposables);
        _isMaximizeNcHovered.Attach(ref disposables);
        _titleBarHeight.Attach(ref disposables);
        _usesNativeTrafficLights.Attach(ref disposables);
    }

    private IWindowChromeController? ResolveController()
    {
        if (WindowController is { } explicitCtrl)
        {
            return explicitCtrl;
        }
        if (MountedArena is { } arena && VelaUiHost.Windows is { } windows)
        {
            foreach (WowUI.Desktop.WowUIDesktopSession open in windows.OpenWindows)
            {
                if (!open.IsClosed && ReferenceEquals(open.Arena, arena))
                {
                    return open.Window;
                }
            }
        }
        return null;
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindController(ResolveController()), scheduler));
        disposables.Add(new ActionDisposable(() => BindController(null)));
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

    private void BindController(IWindowChromeController? next)
    {
        if (ReferenceEquals(_observedController, next))
        {
            return;
        }
        if (_observedController is not null)
        {
            _observedController.WindowStateChanged -= OnWindowStateChanged;
        }
        _observedController = next;
        if (_observedController is not null)
        {
            _observedController.WindowStateChanged += OnWindowStateChanged;
            _isMaximized.Value = _observedController.IsMaximized;
            _usesNativeTrafficLights.Value = _observedController.UsesNativeTrafficLights;
            _titleBarHeight.Value = (float)WindowChrome.ResolveTitleBarHeight(_observedController);
        }
        else
        {
            _isMaximized.Value = false;
            _usesNativeTrafficLights.Value = false;
            _titleBarHeight.Value = (float)WindowChrome.TitleBarHeight;
        }
    }

    private void OnWindowStateChanged(WindowVisualState state)
    {
        bool maxed = state == WindowVisualState.Maximized;
        if (VelaUiDispatcher.CheckAccess())
        {
            _isMaximized.Value = maxed;
        }
        else
        {
            VelaUiDispatcher.Post(() => _isMaximized.Value = maxed);
        }
    }

    private void HandleBarPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 0 || IsInteractiveTarget(e.Target))
        {
            return;
        }
        if (ResolveController() is not { } controller)
        {
            return;
        }
        BindController(controller);
        if (controller.IsMaximized)
        {
            _pendingMaximizedDrag = true;
            _dragStartX = e.PointerX;
            _dragStartY = e.PointerY;
            return;
        }
        WindowMoveDrag.BeginWindowMoveDrag(controller);
    }

    private void HandleBarPointerMove(RoutedEvent e)
    {
        if (!_pendingMaximizedDrag || ResolveController() is not { } controller)
        {
            return;
        }
        float dx = e.PointerX - _dragStartX;
        float dy = e.PointerY - _dragStartY;
        if ((dx * dx) + (dy * dy) >= DragRestoreThreshold * DragRestoreThreshold)
        {
            _pendingMaximizedDrag = false;
            controller.Restore();
            WindowMoveDrag.BeginWindowMoveDrag(controller);
        }
    }

    private void HandleBarPointerUp(RoutedEvent _) => _pendingMaximizedDrag = false;

    private void HandleBarDoubleClick(RoutedEvent e)
    {
        if (!ShowMinMax || e.PointerButton != 0 || IsInteractiveTarget(e.Target))
        {
            return;
        }
        ResolveController()?.ToggleMaximize();
    }

    private void MinimizeClick() => ResolveController()?.Minimize();

    private void MaximizeClick() => ResolveController()?.ToggleMaximize();

    private void CloseClick()
    {
        if (OnCloseClick is { } handler)
        {
            handler();
            return;
        }
        IWindowChromeController? ctrl = ResolveController();
        if (ctrl is WowUI.Platform.Desktop.INativeDesktopWindow desktop)
        {
            _ = desktop.TryRequestClose(WindowCloseReason.User);
            return;
        }
        ctrl?.RequestClose();
    }

    private bool IsInteractiveTarget(NodeId target)
    {
        if (MountedArena is not { } arena || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur) && cur != _barNode)
        {
            ElementTag tag = arena.GetTag(cur);
            if (tag is ElementTag.Button or ElementTag.Input)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }
}
