using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace VelaShell.Services.XServer;

/// <summary>
/// 显示器此刻的刷新率(Hz),报给服务端的 RANDR(<see cref="VelaShell.XServer.XMonitor.RefreshRate" />):
/// Windows 经显示器句柄(HMONITOR)取设备名、读当前显示模式;macOS / Linux 返回 null(服务端按 60 报)。
/// </summary>
internal static unsafe partial class DisplayRefreshRate
{
    private const int EnumCurrentSettings = -1;
    private const uint MonitorDefaultToPrimary = 1;

    /// <summary>主显示器的刷新率;取不到时为 null。</summary>
    public static int? OfPrimaryMonitor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            nint monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
            return monitor != 0 ? OfMonitor(monitor) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>指定 Win32 <c>HMONITOR</c> 的刷新率;取不到时为 null。</summary>
    public static int? OfMonitor(nint monitor)
    {
        if (!OperatingSystem.IsWindows() || monitor == 0)
        {
            return null;
        }
        try
        {
            return OfMonitorWindows(monitor);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int? OfMonitorWindows(nint monitor)
    {
        MonitorInfoEx info = new() { Size = (uint)sizeof(MonitorInfoEx) };
        if (!GetMonitorInfoW(monitor, &info))
        {
            return null;
        }
        DevMode mode = new() { Size = (ushort)sizeof(DevMode) };
        if (!EnumDisplaySettingsW(info.Device, EnumCurrentSettings, &mode))
        {
            return null;
        }
        return mode.DisplayFrequency > 1 ? (int)mode.DisplayFrequency : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public fixed int Monitor[4];
        public fixed int Work[4];
        public uint Flags;
        public fixed char Device[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevMode
    {
        public fixed char DeviceName[32];
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TtOption, Collate;
        public fixed char FormName[32];
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point32 pt, uint dwFlags);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, MonitorInfoEx* info);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettingsW(char* deviceName, int modeNumber, DevMode* mode);
}
