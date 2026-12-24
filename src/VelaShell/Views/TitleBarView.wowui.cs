using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 无边框自绘标题栏(28px):品牌标识 + 全局工具图标组 + 最小化/最大化/关闭按钮,
/// 支持原生窗口拖动、双击最大化切换与 Windows 11 Snap Layout <c>HTMAXBUTTON</c> 集成。
/// </summary>
public partial class TitleBarView
{
    private const double DoubleClickMaxMs = 400.0;
    private const float DragThresholdPx = 4f;

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<WindowVisualState> _windowState = new(WindowVisualState.Normal);
    private NodeId _logoNode = NodeId.None;
    private readonly ArcScopedState<bool> _maximizeNcHover = new(false);

    private MainWindowViewModel? _observedVm;
    private IWindowChromeController? _observedController;
    private NodeId _barNode = NodeId.None;
    private NodeId _maximizeBtnNode = NodeId.None;
    private bool _pendingMaximizedDrag;
    private float _dragStartX;
    private float _dragStartY;
    private long _lastClickTs;
    private float _lastClickX;
    private float _lastClickY;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public MainWindowViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal float TitleBarHeightPx => (float)WindowChrome.ResolveTitleBarHeight(EffectiveController);
    internal bool UsesNativeTrafficLights => EffectiveController?.UsesNativeTrafficLights == true;
    private bool ShowTrafficSpacer => UsesNativeTrafficLights && _windowState.Value != WindowVisualState.FullScreen;
    internal bool IsMaximized => _windowState.Value == WindowVisualState.Maximized;
    internal bool IsMaximizeNcHovered => _maximizeNcHover.Value;

    internal bool IsLockScreenVisible { get { _ = _rev.Value; return ViewModel?.IsLockScreenVisible == true; } }
    internal bool IsFileBrowserVisible { get { _ = _rev.Value; return ViewModel?.FileBrowser.IsVisible == true; } }
    internal bool IsXServerSupported { get { _ = _rev.Value; return ViewModel?.XServer.IsSupported == true; } }
    internal bool IsXServerRunning { get { _ = _rev.Value; return ViewModel?.XServer.IsRunning == true; } }
    internal string XServerToolTip { get { _ = _rev.Value; return ViewModel?.XServer.ToolTip ?? string.Empty; } }

    internal static string AppNameText => LocalizedStrings.Instance["AppName"];
    internal static string SearchTerminalTip => LocalizedStrings.Instance["Menu_SearchTerminalTip"];
    internal static string SftpManagerTip => LocalizedStrings.Instance["Cmd_SftpFileManager"];
    internal static string TraceRouteTip => LocalizedStrings.Instance["Trace_Title"];
    internal static string ProcessManagerTip => LocalizedStrings.Instance["Menu_ProcessManagerTip"];
    internal static string TunnelTip => LocalizedStrings.Instance["Menu_TunnelTip"];
    internal static string LayoutTemplateTip => LocalizedStrings.Instance["LayoutTemplate_Title"];
    internal static string CommandPaletteTip => LocalizedStrings.Instance["Menu_CommandPaletteTip"];
    internal static string AiAssistantTip => LocalizedStrings.Instance["Menu_AiAssistantTip"];

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    internal ColorRgba AccentColor => ChromeTheme.Tokens.Value.Accent;
    internal ColorRgba MutedColor => ChromeTheme.Tokens.Value.TextMuted;
    internal ColorRgba TertiaryColor => ChromeTheme.Tokens.Value.TextTertiary;

    private bool CanRun(ICommand? command)
    {
        _ = _rev.Value;
        return command?.CanExecute(null) == true;
    }

    internal IReadOnlyList<ArcMenuItem> LayoutTemplateItems
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            LayoutTemplatesViewModel templates = vm.LayoutTemplates;
            bool canSave = vm.Layout.AllDocuments().Any();
            var items = new List<ArcMenuItem>(templates.Templates.Count + 4);
            if (templates.Templates.Count == 0)
            {
                items.Add(new ArcMenuItem("tpl-none", LocalizedStrings.Instance["LayoutTemplate_None"], Disabled: true));
            }
            else
            {
                foreach (LayoutTemplateItemViewModel template in templates.Templates.ToArray())
                {
                    LayoutTemplateItemViewModel captured = template;
                    items.Add(new ArcMenuItem(
                        Key: $"tpl-{captured.Template.Id}",
                        Label: $"{captured.Name}  ·  {captured.Summary}",
                        Icon: ArcIconName.LayoutTemplate,
                        OnSelect: () => _ = templates.OpenAsync(captured)));
                }
            }
            items.Add(ArcMenuItem.Separator("tpl-sep"));
            items.Add(new ArcMenuItem(
                Key: "tpl-save",
                Label: LocalizedStrings.Instance["LayoutTemplate_SaveCurrent"],
                Icon: ArcIconName.Plus,
                Disabled: !canSave,
                OnSelect: () => _ = templates.SaveCurrentAsync()));
            items.Add(new ArcMenuItem(
                Key: "tpl-manage",
                Label: LocalizedStrings.Instance["LayoutTemplate_Manage"],
                Icon: ArcIconName.SlidersHorizontal,
                OnSelect: () => templates.OpenManager()));
            return items;
        }
    }

    private IWindowChromeController? EffectiveController => WindowController ?? VelaUiHost.MainSession?.Window;

    /// <summary>返回自定义最大化按钮的逻辑视口矩形,供 Win11 Snap Layout <c>HTMAXBUTTON</c> 命中测试使用。</summary>
    internal LayoutRect? GetMaximizeButtonRect()
    {
        if (MountedArena is { } arena && !_maximizeBtnNode.IsNone && arena.IsAlive(_maximizeBtnNode))
        {
            LayoutRect box = arena.GetBoxModel(_maximizeBtnNode).BorderBox;
            if (box.Width > 0f && box.Height > 0f)
            {
                return box;
            }
        }
        return null;
    }

    /// <summary>设置最大化按钮的非客户区悬停高亮。</summary>
    internal void SetMaximizeNcHover(bool hovered) =>
        VelaUiDispatcher.Post(() => _maximizeNcHover.Value = hovered);

    /// <summary>在最大化与普通窗口状态之间切换宿主窗口。</summary>
    internal void ToggleMaximize() => EffectiveController?.ToggleMaximize();

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _windowState.Attach(ref disposables);
        _maximizeNcHover.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindLogo(ctx.Arena, ref disposables);
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
            BindController(EffectiveController);
        }, scheduler));
        disposables.Add(new ActionDisposable(() =>
        {
            BindViewModel(null);
            BindController(null);
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    private void BindLogo(NodeArena arena, ref DisposableBag disposables)
    {
        if (NodeImageBinding.TryGetPipeline(arena) is not { } pipeline || _logoNode.IsNone)
        {
            return;
        }
        // 与启动画面共用嵌入的 Assets/velashell.png，图像缓存随窗口管线释放。
        const string resource = "VelaShell.Splash.logo.png";
        ImageKey key = ImageKey.FromUri(resource);
        if (!pipeline.Images.TryGet(key, out _, out _))
        {
            using Stream? source = typeof(TitleBarView).Assembly.GetManifestResourceStream(resource);
            if (source is null)
            {
                return;
            }
            byte[] png = new byte[source.Length];
            source.ReadExactly(png);
            if (!SimdCodecsImageDecoder.Default.TryDecode(png, out DecodedImage? image, premultiplyAlpha: true) || image is null)
            {
                return;
            }
            pipeline.Images.Register(key, image);
        }
        NodeId logoNode = _logoNode;
        pipeline.SetNodeImage(logoNode, key, ImageFit.Contain);
        disposables.Add(new ActionDisposable(() => pipeline.ClearNodeImage(logoNode)));
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash) with
        {
            Danger = ChromeTheme.Tokens.Value.DangerHover,
            Foreground = VelaThemeTokens.DefaultDark.ShellWhite
        };
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void BindViewModel(MainWindowViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            ((ICommand)_observedVm.ToggleFileBrowserCommand).CanExecuteChanged -= OnCanExecuteChanged;
            ((ICommand)_observedVm.OpenTraceRouteCommand).CanExecuteChanged -= OnCanExecuteChanged;
            ((ICommand)_observedVm.OpenProcessManagerCommand).CanExecuteChanged -= OnCanExecuteChanged;
            ((ICommand)_observedVm.XServer.ButtonCommand).CanExecuteChanged -= OnCanExecuteChanged;
            _observedVm.FileBrowser.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.XServer.PropertyChanged -= OnVmPropertyChanged;
            if (_observedVm.LayoutTemplates.Templates is INotifyCollectionChanged oldT)
            {
                oldT.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            ((ICommand)_observedVm.ToggleFileBrowserCommand).CanExecuteChanged += OnCanExecuteChanged;
            ((ICommand)_observedVm.OpenTraceRouteCommand).CanExecuteChanged += OnCanExecuteChanged;
            ((ICommand)_observedVm.OpenProcessManagerCommand).CanExecuteChanged += OnCanExecuteChanged;
            ((ICommand)_observedVm.XServer.ButtonCommand).CanExecuteChanged += OnCanExecuteChanged;
            _observedVm.FileBrowser.PropertyChanged += OnVmPropertyChanged;
            _observedVm.XServer.PropertyChanged += OnVmPropertyChanged;
            if (_observedVm.LayoutTemplates.Templates is INotifyCollectionChanged newT)
            {
                newT.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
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
            _windowState.Value = _observedController.WindowState;
            _observedController.WindowStateChanged += OnWindowStateChanged;
        }
    }

    private void OnWindowStateChanged(WindowVisualState state) =>
        VelaUiDispatcher.Post(() => _windowState.Value = state);

    private void OnCanExecuteChanged(object? sender, EventArgs e) => BumpRevision();

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleBarPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 0 || EffectiveController is not { } controller)
        {
            return;
        }
        if (IsInsideButton(e.Target))
        {
            return;
        }
        long now = Stopwatch.GetTimestamp();
        bool isDoubleClick = _lastClickTs != 0
            && Stopwatch.GetElapsedTime(_lastClickTs, now).TotalMilliseconds <= DoubleClickMaxMs
            && MathF.Abs(e.PointerX - _lastClickX) <= 6f
            && MathF.Abs(e.PointerY - _lastClickY) <= 6f;
        _lastClickTs = now;
        _lastClickX = e.PointerX;
        _lastClickY = e.PointerY;

        if (isDoubleClick)
        {
            _lastClickTs = 0;
            _pendingMaximizedDrag = false;
            controller.ToggleMaximize();
            return;
        }
        if (controller.WindowState == WindowVisualState.Maximized)
        {
            _pendingMaximizedDrag = true;
            _dragStartX = e.PointerX;
            _dragStartY = e.PointerY;
            return;
        }
        controller.BeginWindowMoveDrag();
    }

    private void HandleBarPointerMove(RoutedEvent e)
    {
        if (!_pendingMaximizedDrag || EffectiveController is not { } controller)
        {
            return;
        }
        if (MathF.Abs(e.PointerX - _dragStartX) < DragThresholdPx
            && MathF.Abs(e.PointerY - _dragStartY) < DragThresholdPx)
        {
            return;
        }
        _pendingMaximizedDrag = false;
        controller.Restore();
        controller.BeginWindowMoveDrag();
    }

    private void HandleBarPointerUp(RoutedEvent _) => _pendingMaximizedDrag = false;

    private bool IsInsideButton(NodeId target)
    {
        if (MountedArena is not { } arena || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur) && cur != _barNode)
        {
            if (arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void MinimizeClick(RoutedEvent e)
    {
        e.StopPropagation();
        EffectiveController?.Minimize();
    }

    private void MaximizeClick(RoutedEvent e)
    {
        e.StopPropagation();
        ToggleMaximize();
    }

    private void CloseClick(RoutedEvent e)
    {
        e.StopPropagation();
        if (EffectiveController is INativeDesktopWindow nativeWindow)
        {
            _ = nativeWindow.TryRequestClose(WindowCloseReason.User);
        }
        else
        {
            EffectiveController?.RequestClose();
        }
    }

    private void RunSearchTerminal() => Execute(ViewModel?.RunCommand, "search.terminal");
    private void ToggleFileBrowser() => Execute(ViewModel?.ToggleFileBrowserCommand, null);
    private void OpenTraceRoute() => Execute(ViewModel?.OpenTraceRouteCommand, null);
    private void OpenProcessManager() => Execute(ViewModel?.OpenProcessManagerCommand, null);
    private void ToggleTunnelPanel() => Execute(ViewModel?.RunCommand, "tools.tunnel");
    private void OpenCommandPalette() => Execute(ViewModel?.OpenCommandPaletteCommand, null);
    private void OpenAiAssistant() => Execute(ViewModel?.RunCommand, "velashell.ai.chat");
    private void TriggerXServer() => Execute(ViewModel?.XServer.ButtonCommand, null);

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
