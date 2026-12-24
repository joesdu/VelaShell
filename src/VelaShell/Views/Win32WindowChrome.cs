using System.Runtime.InteropServices;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// Windows 平台无边框自绘窗体的原生框架辅助:把自定义最大化按钮矩形与非客户区悬停回调
/// 挂接到 WowUI 的 <see cref="IWindowChromeController" />(Windows 11 Snap Layouts <c>HTMAXBUTTON</c>),
/// 并按窗口状态同步 DWM 圆角偏好(普通态圆角、最大化/全屏直角)。
/// </summary>
internal static partial class Win32WindowChrome
{
    /// <summary>为 WowUI 桌面会话挂接 Win11 Snap Layout 与 DWM 圆角策略。</summary>
    public static IDisposable Attach(
        WowUIDesktopSession session,
        Func<LayoutRect?>? maximizeButtonRectProvider = null,
        Action<bool>? setMaximizeHover = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Attach(session.Window, session.Window.NativeWindowHandle, maximizeButtonRectProvider, setMaximizeHover);
    }

    /// <summary>为指定 <see cref="IWindowChromeController" /> 挂接最大化按钮命中区与圆角同步。</summary>
    public static IDisposable Attach(
        IWindowChromeController controller,
        nint nativeWindowHandle = 0,
        Func<LayoutRect?>? maximizeButtonRectProvider = null,
        Action<bool>? setMaximizeHover = null)
    {
        ArgumentNullException.ThrowIfNull(controller);

        if (maximizeButtonRectProvider is not null)
        {
            controller.MaximizeButtonRectProvider = maximizeButtonRectProvider;
        }

        if (setMaximizeHover is not null)
        {
            controller.MaximizeButtonNcHoverChanged += setMaximizeHover;
        }

        void OnStateChanged(WindowVisualState state)
        {
            if (OperatingSystem.IsWindows() && nativeWindowHandle != 0)
            {
                ApplyCornerPreference(state, nativeWindowHandle);
            }
        }

        controller.WindowStateChanged += OnStateChanged;
        if (OperatingSystem.IsWindows() && nativeWindowHandle != 0)
        {
            ApplyCornerPreference(controller.WindowState, nativeWindowHandle);
        }

        return new ActionDisposable(() =>
        {
            controller.WindowStateChanged -= OnStateChanged;
            if (setMaximizeHover is not null)
            {
                controller.MaximizeButtonNcHoverChanged -= setMaximizeHover;
            }
            if (maximizeButtonRectProvider is not null
                && ReferenceEquals(controller.MaximizeButtonRectProvider, maximizeButtonRectProvider))
            {
                controller.MaximizeButtonRectProvider = null;
            }
        });
    }

    /// <summary>按窗口状态设置 Windows 11 DWM 圆角偏好:普通态圆角,最大化/全屏直角。</summary>
    private static void ApplyCornerPreference(WindowVisualState state, nint hWnd)
    {
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_DONOTROUND = 1;
        const int DWMWCP_ROUND = 2;

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || hWnd == 0)
        {
            return;
        }
        bool flat = state is WindowVisualState.Maximized or WindowVisualState.FullScreen || IsZoomed(hWnd);
        int corner = flat ? DWMWCP_DONOTROUND : DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, in corner, sizeof(int));
    }

    [LibraryImport("user32.dll", EntryPoint = "IsZoomed")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(nint hWnd);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static partial int DwmSetWindowAttribute(nint hWnd, int attribute, in int value, int size);
}
