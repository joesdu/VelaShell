using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WowUI.Platform.Desktop;

namespace VelaShell.Services.XServer;

/// <summary>
/// 请用户注意一个窗口(闪任务栏按钮),但不把它切到前台。Windows 上是 FlashWindowEx;别的平台什么也不做。
/// </summary>
internal static partial class WindowAttention
{
    public static void Request(INativeDesktopWindow? window)
    {
        if (window is not null)
        {
            Request(window.NativeWindowHandle);
        }
    }

    public static void Request(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
        {
            return;
        }
        try
        {
            FlashWindowInfo info = new()
            {
                Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
                Window = hwnd,
                Flags = FlashTray | FlashUntilForeground,
            };
            FlashWindowEx(ref info);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private const uint FlashTray = 0x2, FlashUntilForeground = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashWindowInfo info);
}
