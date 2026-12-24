using VelaShell.Services;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// 自绘标题栏拖动窗口的统一入口:经由 WowUI 原生 <see cref="IWindowChromeController.BeginMoveDrag" />
/// 发起系统级窗口移动(保留 Win11 Aero Snap、macOS 拖动与 Wayland/X11 合成器语义)。
/// </summary>
internal static class WindowMoveDrag
{
    /// <summary>开始原生窗口移动拖动（在 UI 线程上同步进入 Win32/原生拖曳循环，避免 Post 延迟丢失按下态）。</summary>
    public static void BeginWindowMoveDrag(this IWindowChromeController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (VelaUiDispatcher.CheckAccess())
        {
            controller.BeginMoveDrag();
            return;
        }
        VelaUiDispatcher.Post(controller.BeginMoveDrag);
    }

    /// <summary>开始原生窗口移动拖动。</summary>
    public static void BeginWindowMoveDrag(this WowUIDesktopSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        BeginWindowMoveDrag(session.Window);
    }
}
