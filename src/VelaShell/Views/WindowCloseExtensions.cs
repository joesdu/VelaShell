using VelaShell.Services;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// 在输入事件处理链里安全推迟关闭窗口或对话框的助手,避免在路由事件尚未出栈时销毁窗口会话。
/// </summary>
internal static class WindowCloseExtensions
{
    /// <summary>推迟到当前 UI 调度队列出栈后关闭指定桌面会话窗口。</summary>
    public static void PostClose(this WowUIDesktopSession session, WindowCloseReason reason = WindowCloseReason.Programmatic)
    {
        ArgumentNullException.ThrowIfNull(session);
        VelaUiDispatcher.Post(() => _ = session.TryClose(reason));
    }

    /// <summary>推迟到当前 UI 调度队列出栈后关闭指定工具窗口组件。</summary>
    public static void PostClose(this VelaToolWindowComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        VelaUiDispatcher.Post(component.RequestClose);
    }

    /// <summary>推迟到当前 UI 调度队列出栈后以给定结果关闭指定模态对话框组件。</summary>
    public static void PostClose<TResult>(this VelaDialogComponent<TResult> dialog, TResult? result = default)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        VelaUiDispatcher.Post(() => dialog.Close(result));
    }
}
