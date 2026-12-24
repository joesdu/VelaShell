using System.Runtime.CompilerServices;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>窗口在外框上的角色,决定各平台用哪种外框(见 <see cref="WindowChrome" />)。</summary>
internal enum WindowChromeKind
{
    /// <summary>主窗口:macOS 保留原生红绿灯与阴影,其余平台沿用无边框自绘标题栏。</summary>
    Main,

    /// <summary>模态对话框:卡片外观。</summary>
    Dialog,

    /// <summary>非模态工具窗口:卡片外观,最大化/全屏时铺满。</summary>
    Tool
}

/// <summary>窗口外框按哪个平台的机制实现。</summary>
internal enum ChromePlatform
{
    Windows,
    MacOS,
    LinuxWayland,
    LinuxX11
}

/// <summary>
/// WowUI 自绘窗体外框统一入口:按平台和 <see cref="IWindowChromeController" /> 状态维护窗口样式类、
/// 标题栏高度(<see cref="TitleBarHeight" />)与缩放抓取区可见性。
/// </summary>
internal static class WindowChrome
{
    /// <summary>卡片外边距(逻辑像素)。</summary>
    internal const double CardMargin = 16;

    /// <summary>卡片描边宽度(逻辑像素)。</summary>
    internal const double CardFrame = 1;

    /// <summary>全部窗口标题栏的标准高度(28px)。</summary>
    internal const double TitleBarHeight = 28;

    private static readonly ushort ClsWindows = CssAtomRegistry.Intern("chrome-windows");
    private static readonly ushort ClsMacOS = CssAtomRegistry.Intern("chrome-macos");
    private static readonly ushort ClsWayland = CssAtomRegistry.Intern("chrome-wayland");
    private static readonly ushort ClsX11 = CssAtomRegistry.Intern("chrome-x11");
    private static readonly ushort ClsMain = CssAtomRegistry.Intern("window-main");
    private static readonly ushort ClsTrafficLights = CssAtomRegistry.Intern("chrome-traffic-lights");
    private static readonly ushort ClsExpanded = CssAtomRegistry.Intern("window-expanded");
    private static readonly ushort ClsCardFlat = CssAtomRegistry.Intern("window-card-flat");
    private static readonly ushort ClsFullScreen = CssAtomRegistry.Intern("window-fullscreen");

    private static readonly ConditionalWeakTable<IWindowChromeController, ChromeState> States = [];

    /// <summary>按当前平台给 WowUI 桌面会话装上外框状态追踪。</summary>
    public static IDisposable Apply(
        WowUIDesktopSession session,
        WindowChromeKind kind,
        NodeId rootNode = default,
        NodeId resizeGripsNode = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Apply(session.Window, session.Arena, kind, Detect(session.Window), rootNode, resizeGripsNode);
    }

    /// <summary>按指定平台给 <see cref="IWindowChromeController" /> 应用外框样式类与状态监听。</summary>
    internal static IDisposable Apply(
        IWindowChromeController controller,
        NodeArena? arena,
        WindowChromeKind kind,
        ChromePlatform platform,
        NodeId rootNode = default,
        NodeId resizeGripsNode = default)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ChromeState state = States.GetOrCreateValue(controller);
        state.Platform = platform;
        state.Kind = kind;
        state.Arena = arena;
        state.RootNode = rootNode;
        state.ResizeGripsNode = resizeGripsNode;

        ApplyClasses(controller, state);

        void OnStateChanged(WindowVisualState _) => ApplyClasses(controller, state);
        controller.WindowStateChanged += OnStateChanged;
        return new ActionDisposable(() => controller.WindowStateChanged -= OnStateChanged);
    }

    /// <summary>
    /// 标题栏高度计算:macOS 显示原生红绿灯时对齐系统标题栏高度,否则使用 <see cref="TitleBarHeight" />。
    /// </summary>
    internal static double? TitleBarHeightFor(bool trafficLights, double systemTitleBarHeight, double current) =>
        !trafficLights ? null
        : systemTitleBarHeight > 0 ? systemTitleBarHeight
        : double.IsNaN(current) ? null : current;

    /// <summary>根据 <see cref="IWindowChromeController" /> 解析实际标题栏高度。</summary>
    internal static double ResolveTitleBarHeight(IWindowChromeController? controller)
    {
        if (controller is { UsesNativeTrafficLights: true, NativeTitleBarHeight: > 0f })
        {
            return controller.NativeTitleBarHeight;
        }
        return TitleBarHeight;
    }

    /// <summary>判断控制器所在的平台。</summary>
    internal static ChromePlatform Detect(IWindowChromeController? controller)
    {
        if (controller is not null)
        {
            return controller.Platform switch
            {
                TargetPlatformKind.Windows => ChromePlatform.Windows,
                TargetPlatformKind.MacOS => ChromePlatform.MacOS,
                TargetPlatformKind.Linux => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                    ? ChromePlatform.LinuxX11
                    : ChromePlatform.LinuxWayland,
                _ => DetectFromRuntime()
            };
        }
        return DetectFromRuntime();
    }

    /// <summary>判断运行期操作系统平台。</summary>
    internal static ChromePlatform DetectFromRuntime()
    {
        if (OperatingSystem.IsWindows())
        {
            return ChromePlatform.Windows;
        }
        if (OperatingSystem.IsMacOS())
        {
            return ChromePlatform.MacOS;
        }
        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            ? ChromePlatform.LinuxX11
            : ChromePlatform.LinuxWayland;
    }

    /// <summary>查询控制器装外框时记录的平台。</summary>
    internal static ChromePlatform? PlatformOf(IWindowChromeController controller) =>
        States.TryGetValue(controller, out ChromeState? state) ? state.Platform : null;

    /// <summary>判断是否需要自绘边缘缩放抓取区(普通态且非原生装饰接管时显示)。</summary>
    internal static bool ShouldShowResizeGrips(IWindowChromeController? controller, WindowChromeKind kind)
    {
        if (controller is null || controller.ChromeMode != WindowChromeMode.Borderless)
        {
            return false;
        }
        if (controller.WindowState != WindowVisualState.Normal)
        {
            return false;
        }
        ChromePlatform platform = Detect(controller);
        // Windows 的 Win32NativeWindow 通过 WM_NCHITTEST 原生处理无边框 8 向缩放与光标,
        // macOS 与非主窗口 Wayland 同样由系统/合成器接管,无需在客户端再叠一层全窗缩放抓取区。
        bool systemResizes = platform is ChromePlatform.Windows or ChromePlatform.MacOS
            || (platform == ChromePlatform.LinuxWayland && kind != WindowChromeKind.Main);
        return !systemResizes;
    }

    private static void ApplyClasses(IWindowChromeController controller, ChromeState state)
    {
        if (state.Arena is not { } arena)
        {
            return;
        }

        WindowVisualState windowState = controller.WindowState;
        bool expanded = windowState is WindowVisualState.Maximized or WindowVisualState.FullScreen;
        bool flat = state.Kind != WindowChromeKind.Main
            && (state.Platform is ChromePlatform.MacOS or ChromePlatform.LinuxX11 || expanded);
        bool trafficLights = controller.UsesNativeTrafficLights
            || (state.Platform == ChromePlatform.MacOS && state.Kind != WindowChromeKind.Dialog);

        if (!state.RootNode.IsNone && arena.IsAlive(state.RootNode))
        {
            arena.ToggleClass(state.RootNode, ClsWindows, state.Platform == ChromePlatform.Windows);
            arena.ToggleClass(state.RootNode, ClsMacOS, state.Platform == ChromePlatform.MacOS);
            arena.ToggleClass(state.RootNode, ClsWayland, state.Platform == ChromePlatform.LinuxWayland);
            arena.ToggleClass(state.RootNode, ClsX11, state.Platform == ChromePlatform.LinuxX11);
            arena.ToggleClass(state.RootNode, ClsMain, state.Kind == WindowChromeKind.Main);
            arena.ToggleClass(state.RootNode, ClsTrafficLights, trafficLights);
            arena.ToggleClass(state.RootNode, ClsExpanded, expanded);
            arena.ToggleClass(state.RootNode, ClsCardFlat, flat);
            arena.ToggleClass(state.RootNode, ClsFullScreen, windowState == WindowVisualState.FullScreen);
        }

        if (!state.ResizeGripsNode.IsNone && arena.IsAlive(state.ResizeGripsNode))
        {
            bool showGrips = ShouldShowResizeGrips(controller, state.Kind);
            ResizeGripLayout.Apply(arena, state.ResizeGripsNode, rounded: state.Kind != WindowChromeKind.Main && !flat, visible: showGrips);
        }
    }

    private sealed class ChromeState
    {
        public ChromePlatform Platform { get; set; }
        public WindowChromeKind Kind { get; set; }
        public NodeArena? Arena { get; set; }
        public NodeId RootNode { get; set; } = NodeId.None;
        public NodeId ResizeGripsNode { get; set; } = NodeId.None;
    }
}
