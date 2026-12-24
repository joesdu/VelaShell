using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.XServer;

namespace VelaShell.Services.XServer;

/// <summary>
/// 挪系统光标、把它关在一块矩形里(X 程序抓着指针时的 WarpPointer 与 confine-to,见 <see cref="WowUIXServerHost.PointerWarped" />)。
/// 坐标一律是物理像素的屏幕坐标。
/// </summary>
internal static partial class SystemPointer
{
    public static bool Warp(int x, int y)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return SetCursorPos(x, y);
            }
            if (OperatingSystem.IsLinux())
            {
                return LinuxWarp(x, y);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return false;
    }

    /// <summary>把光标关在 <paramref name="area" /> 里;null = 放开。只有 Windows 做得到。</summary>
    public static bool Confine(XRect? area)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (area is not { } a)
            {
                return ClipCursor(0);
            }
            Rect32 rect = new() { Left = a.X, Top = a.Y, Right = a.X + a.Width, Bottom = a.Y + a.Height };
            return ClipCursor(ref rect);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left, Top, Right, Bottom;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClipCursor(ref Rect32 rect);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClipCursor(nint none);

    // ------------------------------------------------------------------ Linux(X11 桌面)

    private static nint _display;
    private static bool _displayTried;

    private static bool LinuxWarp(int x, int y)
    {
        if (!_displayTried)
        {
            _displayTried = true;
            _display = Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } ? XOpenDisplay(0) : 0;
        }
        if (_display == 0)
        {
            return false;
        }
        _ = XWarpPointer(_display, 0, XDefaultRootWindow(_display), 0, 0, 0, 0, x, y);
        _ = XFlush(_display);
        return true;
    }

    [LibraryImport("libX11.so.6")]
    private static partial nint XOpenDisplay(nint name);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XWarpPointer(nint display, nint srcWindow, nint dstWindow, int srcX, int srcY, uint srcWidth, uint srcHeight, int dstX, int dstY);

    [LibraryImport("libX11.so.6")]
    private static partial int XFlush(nint display);
}
