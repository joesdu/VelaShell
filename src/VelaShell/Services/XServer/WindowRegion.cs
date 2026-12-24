using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.XServer;
using WowUI.Platform.Desktop;

namespace VelaShell.Services.XServer;

/// <summary>
/// 非矩形 X 窗口(SHAPE 扩展:xeyes、不规则的弹层)的原生窗口只在形状里面接收鼠标。
/// Windows 上用窗口区域(SetWindowRgn)把命中范围裁成形状;别的平台什么也不做。
/// </summary>
internal static partial class WindowRegion
{
    /// <summary>把原生窗口的命中范围裁成 <paramref name="shape" />;null = 恢复整个矩形。</summary>
    public static void Apply(INativeDesktopWindow? window, IReadOnlyList<XRect>? shape)
    {
        if (window is not null)
        {
            Apply(window.NativeWindowHandle, shape);
        }
    }

    /// <summary>把 Win32 窗口句柄的命中范围裁成 <paramref name="shape" />;null = 恢复整个矩形。</summary>
    public static void Apply(nint hwnd, IReadOnlyList<XRect>? shape)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
        {
            return;
        }
        try
        {
            nint region = 0;
            if (shape is not null)
            {
                region = CreateRectRgn(0, 0, 0, 0);
                foreach (XRect r in shape)
                {
                    nint part = CreateRectRgn(r.X, r.Y, r.X + r.Width, r.Y + r.Height);
                    _ = CombineRgn(region, region, part, RegionOr);
                    _ = DeleteObject(part);
                }
            }
            if (SetWindowRgn(hwnd, region, redraw: true) == 0 && region != 0)
            {
                _ = DeleteObject(region);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private const int RegionOr = 2;

    [SupportedOSPlatform("windows")]
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateRectRgn(int left, int top, int right, int bottom);

    [SupportedOSPlatform("windows")]
    [LibraryImport("gdi32.dll")]
    private static partial int CombineRgn(nint destination, nint source1, nint source2, int mode);

    [SupportedOSPlatform("windows")]
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint handle);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
}
