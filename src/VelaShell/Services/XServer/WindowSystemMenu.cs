using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.Core.Resources;
using WowUI.Platform.Desktop;

namespace VelaShell.Services.XServer;

/// <summary>
/// X 窗口系统菜单(Windows 上标题栏右键 / Alt+空格)里加的截图条目。
/// </summary>
internal static partial class WindowSystemMenu
{
    internal const uint CopyScreenshotCommand = 0x1F10;
    internal const uint SaveScreenshotCommand = 0x1F20;
    private const uint MfString = 0x0, MfSeparator = 0x800;

    /// <summary>为原生窗口的系统菜单追加截图条目（仅 Windows 生效）。</summary>
    public static bool Attach(INativeDesktopWindow? window) =>
        window is not null && AppendScreenshotItems(window.NativeWindowHandle);

    /// <summary>为指定 Win32 窗口句柄的系统菜单追加截图两项。</summary>
    public static bool AppendScreenshotItems(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
        {
            return false;
        }
        try
        {
            nint menu = GetSystemMenu(hwnd, false);
            return menu != 0
                && AppendMenuW(menu, MfSeparator, 0, null)
                && AppendMenuW(menu, MfString, CopyScreenshotCommand, Strings.Get("XServer_CopyScreenshot"))
                && AppendMenuW(menu, MfString, SaveScreenshotCommand, Strings.Get("XServer_SaveScreenshot"));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>派发系统菜单截图命令到 UI 线程。</summary>
    public static bool TryDispatchSystemCommand(uint command, Action copy, Action save)
    {
        if (command is not (CopyScreenshotCommand or SaveScreenshotCommand))
        {
            return false;
        }
        VelaUiDispatcher.Post(command == CopyScreenshotCommand ? copy : save);
        return true;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    private static partial nint GetSystemMenu(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool revert);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
}
