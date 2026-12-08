using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace VelaShell.Views;

/// <summary>
/// 给 <c>WindowDecorations="None"</c> 的自绘窗体补回 DWM 框架语义(WindowChrome 手法)。
/// </summary>
/// <remarks>
/// 自绘窗体默认会丢掉 DWM 框架,表现为:没有阴影、Win11 下没有圆角、最小化/最大化没有动画、
/// 也没有悬停最大化按钮弹出的贴靠布局面板 —— 看上去就是一个"原生的方框窗口"。
///
/// 做法是补回 WS_CAPTION|WS_THICKFRAME|WS_MIN/MAXIMIZEBOX(经样式回调,防 Avalonia 每次
/// 重算窗口样式时清掉),再用 WM_NCCALCSIZE 让客户区占满整个窗口,于是框架语义还在、
/// 可视的系统标题栏和边框没了。WM_NCHITTEST 其余区域一律报 HTCLIENT,否则系统会按
/// WS_CAPTION 在顶部划出一条非客户带,吞掉自绘标题栏的输入(Avalonia 12 的 extend 模式踩过)。
///
/// 圆角要显式声明:WM_NCCALCSIZE 把非客户区裁到零之后,DWM 的默认策略(DWMWCP_DEFAULT =
/// 系统自行判断)对这种"没有可见框架"的窗口不保证圆角,还原、改尺寸时尤其容易掉回直角。
/// 用 DWMWA_WINDOW_CORNER_PREFERENCE 显式声明即可,但必须【跟着窗口状态走】:普通态圆角、
/// 最大化/全屏直角,见 <see cref="ApplyFramePreference" />。
///
/// 非客户区绘制策略本身不保证产生投影;客户区占满窗口时,还需扩展四边各 1 个物理像素的 DWM 框架。
/// 客户区仍由 Avalonia 不透明绘制,不添加窗口外边距。仅在状态或原生框架失效时重新扩展,
/// 避免移动、缩放期间反复重建框架。最大化/全屏清零扩展,不使用负边距的整窗玻璃效果。
/// Avalonia 的 None 外框会吞掉非客户区重绘与激活消息,须在这里交回系统以保留 DWM 绘制。
/// 原生样式和状态变化结束后合并补应用一次策略,让普通态、最大化与全屏使用对应外观。
/// 次级窗体不走这条路,仍由透明窗 + WindowChrome.axaml 的独立底层绘制 VelaShadowWindow。
///
/// 主窗口通过 <see cref="Attach" /> 使用这一套原生外框语义。
/// </remarks>
internal static partial class Win32WindowChrome
{
    private const int HTMAXBUTTON = 9;

    private const long StyleWsCaption = 0x00C00000,
        StyleWsThickFrame = 0x00040000,
        StyleWsMinimizeBox = 0x00020000,
        StyleWsMaximizeBox = 0x00010000;

    private static readonly HashSet<Window> Attached = [];
    private static readonly ConditionalWeakTable<Window, FrameExtensionState> FrameExtensions = new();

    /// <summary>窗口的 WM_SYSCOMMAND 处理器(系统菜单里加的自定义项),见 <see cref="AddSystemCommandHandler" />。</summary>
    private static readonly Dictionary<Window, Func<uint, bool>> SystemCommands = [];

    private const uint WmSysCommand = 0x0112;

    /// <summary>
    /// 给窗口挂一个 WM_SYSCOMMAND 处理器(系统菜单里加的自定义项被选中时调,参数是去掉低 4 位的命令号;返回 true = 处理了)。
    /// 窗口装了框架语义(<see cref="Attach" />)时并进同一个钩子;否则这就是它唯一的 WndProc 钩子 —— 一个窗口始终只有一个钩子
    /// (第二个会把命中测试的返回值盖掉,见 WndProcHookOwnershipTests)。同一窗口再挂一次替换前一个处理器。只在 Windows 上有效。
    /// </summary>
    public static void AddSystemCommandHandler(Window window, Func<uint, bool> handler)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(handler);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        bool hooked = Attached.Contains(window) || SystemCommands.ContainsKey(window);
        SystemCommands[window] = handler;
        if (hooked)
        {
            return;
        }
        window.Closed += (_, _) => SystemCommands.Remove(window);
        Win32Properties.AddWndProcHookCallback(window, (_, msg, wParam, _, ref handled) =>
        {
            handled |= msg == WmSysCommand && SystemCommands.TryGetValue(window, out Func<uint, bool>? h) && h((uint)wParam & 0xFFF0);
            return 0;
        });
    }

    /// <summary>
    /// 为窗口装上原生框架语义。仅在 Windows 上有效,其他平台是空操作;同一窗口重复调用只装一次
    /// (Opened 每次 Show 都会重发,不去重会让钩子越积越多)。
    /// </summary>
    /// <param name="window">目标窗口,须为 <c>WindowDecorations="None"</c>。</param>
    /// <param name="maximizeButton">
    /// 自绘的最大化按钮。传入后,鼠标悬停其上时会向系统报 HTMAXBUTTON,从而弹出 Win11 的
    /// 贴靠布局面板;为 null 则不提供该交互。
    /// </param>
    /// <param name="setMaximizeHover">按钮进入/离开非客户区悬停时的视觉反馈回调。</param>
    /// <param name="toggleMaximize">在按钮上完成点击时执行的最大化/还原动作。</param>
    public static void Attach(
        Window window,
        Func<Control?>? maximizeButton = null,
        Action<bool>? setMaximizeHover = null,
        Action? toggleMaximize = null
    )
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        if (!Attached.Add(window))
        {
            // 从托盘重新 Show 时 Avalonia 会重新应用窗口样式,钩子不重复注册,外观要重新应用。
            InvalidateFrameExtension(window);
            if (window.TryGetPlatformHandle() is { } existing) ApplyFramePreference(window, existing.Handle);
            return;
        }
        window.Closed += (_, _) =>
        {
            Attached.Remove(window);
            FrameExtensions.Remove(window);
        };

        bool frameUpdateQueued = false;
        void QueueFrameUpdate()
        {
            if (frameUpdateQueued) return;
            frameUpdateQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                frameUpdateQueued = false;
                if (Attached.Contains(window) && window.TryGetPlatformHandle() is { } current)
                    ApplyFramePreference(window, current.Handle);
            }, DispatcherPriority.Loaded);
        }

        Win32Properties.AddWindowStylesCallback(
            window,
            (style, exStyle) =>
                (
                    (uint)(
                        style
                        | StyleWsCaption
                        | StyleWsThickFrame
                        | StyleWsMinimizeBox
                        | StyleWsMaximizeBox
                    ),
                    exStyle
                )
        );
        Win32Properties.AddWndProcHookCallback(
            window,
            (hWnd, msg, wParam, lParam, ref handled) =>
                WndProc(
                    window,
                    hWnd,
                    msg,
                    wParam,
                    lParam,
                    ref handled,
                    QueueFrameUpdate,
                    maximizeButton,
                    setMaximizeHover,
                    toggleMaximize
                )
        );

        // 立即应用一次并触发 FRAMECHANGED,当前会话即刻生效。
        if (window.TryGetPlatformHandle() is { } handle)
        {
            const int GWL_STYLE = -16;
            const uint SWP_FRAMECHANGED = 0x0020,
                SWP_NOMOVE = 0x0002,
                SWP_NOSIZE = 0x0001,
                SWP_NOACTIVATE = 0x0010,
                SWP_NOZORDER = 0x0004;
            long style = GetWindowLongPtrW(handle.Handle, GWL_STYLE);
            SetWindowLongPtrW(
                handle.Handle,
                GWL_STYLE,
                style | StyleWsCaption | StyleWsThickFrame | StyleWsMinimizeBox | StyleWsMaximizeBox
            );
            SetWindowPos(
                handle.Handle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
            );
            ApplyFramePreference(window, handle.Handle);
            QueueFrameUpdate();
        }
        // 兜底:WM_SIZE 里读到的 Avalonia 窗口状态可能还没跟上这一拍(还原时尤其明显),
        // 状态属性真正落定后再钉一次,两条路合起来才不会停在错的那一档。
        window.PropertyChanged += (_, args) =>
        {
            if (args.Property == Window.WindowStateProperty
                && window.TryGetPlatformHandle() is { } current)
            {
                ApplyFramePreference(window, current.Handle);
                QueueFrameUpdate();
            }
        };
    }

    /// <summary>
    /// 按窗口当前状态应用 DWM 非客户区绘制与 Win11 圆角:普通态投影与圆角,最大化/全屏收起。
    /// </summary>
    /// <remarks>
    /// 不设这个属性时 DWM 走 DWMWCP_DEFAULT —— 由系统判断该不该圆,而本窗口的非客户区已在
    /// WM_NCCALCSIZE 里裁到零,判断结果并不稳定:常见表现是改完尺寸之后变回直角。
    ///
    /// 但【不能无条件钉 ROUND】:最大化的窗口铺满工作区,圆角会在屏幕边缘啃出四个缺口。
    /// 启动即最大化时尤其明显 —— 窗口状态在 Show 之前就设好了(App 恢复上次的最大化),
    /// Attach 这一刻窗口已是最大化,无条件 ROUND 就把圆角钉在了铺满的窗口上,
    /// 而手动还原再最大化时系统真正走了一遍 zoom,反倒显得"第二次就正常了"。
    ///
    /// 判定同时看 Avalonia 的 WindowState 与 Win32 的 IsZoomed:两者在状态切换的瞬间
    /// 谁先更新并不确定,取并集才不会在中间态判错。
    /// 22000 以下不认这个属性,会返回 E_INVALIDARG,直接不发;失败也忽略 —— 圆角只是观感。
    /// </remarks>
    private static void ApplyFramePreference(Window window, IntPtr hWnd)
    {
        bool flat = window.WindowState is WindowState.Maximized or WindowState.FullScreen || IsZoomed(hWnd);
        _ = SetNonClientRendering(hWnd, flat);
        FrameExtensionState frame = FrameExtensions.GetOrCreateValue(window);
        bool extend = !flat;
        if (frame.Handle != hWnd || frame.Extended != extend)
        {
            int result = SetFrameExtension(hWnd, extend);
            if (result >= 0)
            {
                frame.Handle = hWnd;
                frame.Extended = extend;
            }
        }
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33,
            DWMWCP_DONOTROUND = 1,
            DWMWCP_ROUND = 2;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }
        int corner = flat ? DWMWCP_DONOTROUND : DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, in corner, sizeof(int));
    }

    /// <summary>恢复 DWM 投影所需的非客户区绘制,不改变窗口尺寸、客户区范围或玻璃边距。</summary>
    internal static int SetNonClientRendering(IntPtr hWnd, bool expanded)
    {
        const int DWMWA_NCRENDERING_POLICY = 2, DWMNCRP_DISABLED = 1, DWMNCRP_ENABLED = 2;
        int policy = expanded ? DWMNCRP_DISABLED : DWMNCRP_ENABLED;
        return DwmSetWindowAttribute(hWnd, DWMWA_NCRENDERING_POLICY, in policy, sizeof(int));
    }

    /// <summary>恢复可供 DWM 投影的最小框架;不修改客户区尺寸或窗口矩形。</summary>
    internal static int SetFrameExtension(IntPtr hWnd, bool enabled)
    {
        int edge = enabled ? 1 : 0;
        var margins = new MARGINS { Left = edge, Right = edge, Top = edge, Bottom = edge };
        return DwmExtendFrameIntoClientArea(hWnd, in margins);
    }

    private static void InvalidateFrameExtension(Window window)
    {
        if (FrameExtensions.TryGetValue(window, out FrameExtensionState? frame)) frame.Extended = null;
    }

    private static IntPtr WndProc(
        Window window,
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled,
        Action queueFrameUpdate,
        Func<Control?>? maximizeButton,
        Action<bool>? setMaximizeHover,
        Action? toggleMaximize
    )
    {
        const uint WM_SIZE = 0x0005,
            WM_ACTIVATE = 0x0006,
            WM_SHOWWINDOW = 0x0018,
            WM_WINDOWPOSCHANGED = 0x0047,
            WM_STYLECHANGED = 0x007D,
            WM_DWMCOMPOSITIONCHANGED = 0x031E,
            WM_DWMNCRENDERINGCHANGED = 0x031F,
            WM_NCCALCSIZE = 0x0083,
            WM_NCHITTEST = 0x0084,
            WM_NCPAINT = 0x0085,
            WM_NCACTIVATE = 0x0086,
            WM_NCMOUSELEAVE = 0x02A2,
            WM_NCLBUTTONDOWN = 0x00A1,
            WM_NCLBUTTONUP = 0x00A2;
        const int HTCLIENT = 1;
        switch (msg)
        {
            case WmSysCommand when SystemCommands.TryGetValue(window, out Func<uint, bool>? command):
                handled = command((uint)wParam & 0xFFF0);
                break;
            case WM_SIZE:
                // 每次尺寸变化都按当前状态重钉一次:退出最大化时 DWM 不一定把圆角还回来
                // (反馈:窗口一缩小就变直角),进入最大化又必须收掉圆角,免得铺满的窗口
                // 在屏幕四角啃出缺口。幂等且极廉价,不设 handled,尺寸消息照常交给 Avalonia。
                ApplyFramePreference(window, hWnd);
                queueFrameUpdate();
                break;
            case WM_ACTIVATE:
            case WM_SHOWWINDOW:
                if (msg == WM_SHOWWINDOW && wParam != IntPtr.Zero) InvalidateFrameExtension(window);
                queueFrameUpdate();
                break;
            case WM_WINDOWPOSCHANGED:
                if (lParam != IntPtr.Zero && (Marshal.PtrToStructure<WINDOWPOS>(lParam).Flags & 0x0020) != 0)
                    InvalidateFrameExtension(window);
                queueFrameUpdate();
                break;
            case WM_STYLECHANGED:
            case WM_DWMCOMPOSITIONCHANGED:
                InvalidateFrameExtension(window);
                // 钩子先于 Avalonia 的默认处理运行,后者可能把策略与圆角恢复为默认值。
                // 延后到本轮原生消息处理完再补应用,不需要手动改变窗口尺寸触发刷新。
                queueFrameUpdate();
                break;
            case WM_DWMNCRENDERINGCHANGED when wParam == IntPtr.Zero && window.WindowState == WindowState.Normal:
                InvalidateFrameExtension(window);
                queueFrameUpdate();
                break;
            case WM_NCPAINT:
                // Avalonia 的 None 外框会吞掉这条消息;这里保留 DWM 绘制,客户区范围仍由 NCCALCSIZE 占满。
                handled = true;
                return DefWindowProcW(hWnd, msg, wParam, lParam);
            case WM_NCACTIVATE:
                handled = true;
                return DefWindowProcW(hWnd, msg, wParam, new IntPtr(-1));
            case WM_NCCALCSIZE when wParam != IntPtr.Zero:
                // 客户区占满窗口(去掉可视的系统标题/边框,保留 DWM 框架语义)。
                // 最大化时窗口矩形按惯例大出边框宽度,须裁回工作区,否则四周越屏。
                if (IsZoomed(hWnd))
                {
                    IntPtr monitor = MonitorFromWindow(hWnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                    var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
                    if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info))
                    {
                        Marshal.StructureToPtr(info.Work, lParam, false);
                    }
                }
                handled = true;
                return IntPtr.Zero;
            case WM_NCHITTEST:
                if (IsPointOverMaximizeButton(window, maximizeButton?.Invoke(), lParam))
                {
                    setMaximizeHover?.Invoke(true);
                    handled = true;
                    return HTMAXBUTTON;
                }
                setMaximizeHover?.Invoke(false);
                // 其余全部按客户区处理:拖动/双击由自绘标题栏负责,缩放由自绘抓取区负责;
                // 不拦截会让 DefWindowProc 按 WS_CAPTION 在顶部划非客户带吞掉输入。
                handled = true;
                return HTCLIENT;
            case WM_NCMOUSELEAVE:
                setMaximizeHover?.Invoke(false);
                break;
            case WM_NCLBUTTONDOWN when wParam.ToInt64() == HTMAXBUTTON:
                handled = true; // 吞掉按下,防 DefWindowProc 的历史行为
                return IntPtr.Zero;
            case WM_NCLBUTTONUP when wParam.ToInt64() == HTMAXBUTTON:
                handled = true;
                setMaximizeHover?.Invoke(false);
                toggleMaximize?.Invoke();
                return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private static bool IsPointOverMaximizeButton(Window window, Control? button, IntPtr lParam)
    {
        if (button is not { IsVisible: true } || !button.IsAttachedToVisualTree())
        {
            return false;
        }
        // lParam:屏幕物理坐标(低 16 位 x / 高 16 位 y,有符号)。
        long packed = lParam.ToInt64();
        int screenX = unchecked((short)(packed & 0xFFFF));
        int screenY = unchecked((short)((packed >> 16) & 0xFFFF));
        PixelPoint topLeft = button.PointToScreen(new(0, 0));
        var rect = new PixelRect(
            topLeft,
            new PixelSize(
                (int)(button.Bounds.Width * window.RenderScaling),
                (int)(button.Bounds.Height * window.RenderScaling)
            )
        );
        return rect.Contains(new PixelPoint(screenX, screenY));
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial long GetWindowLongPtrW(IntPtr hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = false)]
    private static partial IntPtr DefWindowProcW(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial long SetWindowLongPtrW(IntPtr hWnd, int index, long value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO info);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute", SetLastError = false)]
    private static partial int DwmSetWindowAttribute(IntPtr hWnd, int attribute, in int value, int size);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmExtendFrameIntoClientArea", SetLastError = false)]
    private static partial int DwmExtendFrameIntoClientArea(IntPtr hWnd, in MARGINS margins);

    private sealed class FrameExtensionState
    {
        public IntPtr Handle;
        public bool? Extended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr Handle, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINRECT
    {
        public int Left,
            Top,
            Right,
            Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public WINRECT Monitor;
        public WINRECT Work;
        public uint Flags;
    }
}
