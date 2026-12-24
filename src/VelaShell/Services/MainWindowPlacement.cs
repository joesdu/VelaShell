using System.Runtime.InteropServices;
using VelaShell.Core.Models;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.Services;

/// <summary>物理像素窗口坐标（平台无关纯数值记录）。</summary>
public readonly record struct WindowPoint(int X, int Y);

/// <summary>物理像素矩形区域（平台无关纯数值记录）。</summary>
public readonly record struct WindowRect(int X, int Y, int Width, int Height)
{
    /// <summary>右边界坐标。</summary>
    public int Right => X + Width;

    /// <summary>下边界坐标。</summary>
    public int Bottom => Y + Height;
}

/// <summary>显示器工作区与缩放倍率快照。</summary>
public readonly record struct DisplayWorkArea(WindowRect WorkingArea, double Scaling);

/// <summary>
/// 主窗口「记住上次」的位置、尺寸与最大化(设置 → 常规 → 启动时窗口状态,#529)。
/// 关闭时经 <see cref="SaveTo" /> 写进 <see cref="AppearanceOptions" /> 的几个槽位,
/// 启动时由 <see cref="TryRestorePosition(INativeDesktopWindow, WindowPoint)" /> 摆回去。
/// </summary>
internal sealed partial class MainWindowPlacement : IDisposable
{
    /// <summary>标题栏至少要露出这么宽(逻辑像素),才算抓得住、拖得回来。</summary>
    private const double GripWidth = 120;

    /// <summary>标题栏从窗口顶边往下至少要露出这么高(逻辑像素)。</summary>
    private const double GripHeight = 32;

    private readonly INativeDesktopWindow _window;
    private readonly bool _track;

    /// <summary>这次运行里最近一次普通态的位置(物理像素)与尺寸(逻辑像素);还没处于过普通态时为 null。</summary>
    private (WindowPoint? Position, double Width, double Height)? _normal;

    /// <summary>最小化之前的状态:从最小化关闭时,据它判断下次是否最大化打开。</summary>
    private WindowVisualState _restoreState;
    private bool _snapshotPending;

    /// <summary>开始跟踪主窗口会话。</summary>
    public MainWindowPlacement(WowUIDesktopSession session, bool? trackWhileOpen = null)
        : this((session ?? throw new ArgumentNullException(nameof(session))).Window, trackWhileOpen)
    {
    }

    /// <summary>开始跟踪原生桌面窗口。</summary>
    public MainWindowPlacement(INativeDesktopWindow window, bool? trackWhileOpen = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;
        _restoreState = window.WindowState;
        _track = trackWhileOpen ?? OperatingSystem.IsWindows();
        _window.WindowStateChanged += OnWindowStateChanged;
        if (_track)
        {
            _window.Resized += OnWindowResized;
        }
    }

    private void OnWindowStateChanged(WindowVisualState state)
    {
        if (state != WindowVisualState.Minimized)
        {
            _restoreState = state;
        }
        if (_track)
        {
            ScheduleSnapshot();
        }
    }

    private void OnWindowResized(int physicalWidth, int physicalHeight, float scaleFactor) => ScheduleSnapshot();

    /// <summary>把位置、尺寸与最大化写进设置的槽位;这次运行里从没处于过普通态时,位置与尺寸保留原值。</summary>
    public void SaveTo(AppearanceOptions appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        WindowVisualState state = _window.WindowState == WindowVisualState.Minimized ? _restoreState : _window.WindowState;
        appearance.LastWindowMaximized = state == WindowVisualState.Maximized;
        if (_window.WindowState == WindowVisualState.Normal)
        {
            Snapshot();
        }
        if (_normal is var (position, width, height))
        {
            if (position is { } pos)
            {
                appearance.LastWindowX = pos.X;
                appearance.LastWindowY = pos.Y;
            }
            if (width > 0)
            {
                appearance.LastWindowWidth = width;
            }
            if (height > 0)
            {
                appearance.LastWindowHeight = height;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _window.WindowStateChanged -= OnWindowStateChanged;
        if (_track)
        {
            _window.Resized -= OnWindowResized;
        }
    }

    /// <summary>把窗口摆到记下的位置（位置不可达或拿不到屏幕工作区时不动它）。</summary>
    public static bool TryRestorePosition(WowUIDesktopSession session, WindowPoint position)
    {
        ArgumentNullException.ThrowIfNull(session);
        return TryRestorePosition(session.Window, position);
    }

    /// <summary>把窗口摆到记下的位置（位置不可达或拿不到屏幕工作区时不动它）。</summary>
    public static bool TryRestorePosition(INativeDesktopWindow window, WindowPoint position)
    {
        ArgumentNullException.ThrowIfNull(window);
        List<DisplayWorkArea> areas = EnumerateDisplayWorkAreas(window.ScaleFactor);
        if (areas.Count == 0)
        {
            return false;
        }
        double width = window.LogicalWidth > 0 ? window.LogicalWidth : 1200d;
        foreach (DisplayWorkArea area in areas)
        {
            double scaling = area.Scaling > 0 ? area.Scaling : 1d;
            if (IsReachable(position, width * scaling, area.WorkingArea, scaling))
            {
                return TryMoveNativeWindow(window, position);
            }
        }
        return false;
    }

    /// <summary>读取当前窗口左上角的物理像素坐标（仅在平台支持时返回非 null）。</summary>
    internal static WindowPoint? TryGetWindowPosition(INativeDesktopWindow window)
    {
        if (OperatingSystem.IsWindows() && window.NativeWindowHandle != 0
            && GetWindowRect(window.NativeWindowHandle, out NativeRect rect))
        {
            return new WindowPoint(rect.Left, rect.Top);
        }
        return null;
    }

    /// <summary>读取主显示器的逻辑工作区尺寸（无法获取时返回 null）。</summary>
    internal static (double Width, double Height)? TryGetPrimaryWorkAreaLogicalSize(double fallbackScaling = 1d)
    {
        List<DisplayWorkArea> areas = EnumerateDisplayWorkAreas(fallbackScaling);
        if (areas.Count == 0)
        {
            return null;
        }
        DisplayWorkArea primary = areas[0];
        double scale = primary.Scaling > 0 ? primary.Scaling : 1d;
        return (primary.WorkingArea.Width / scale, primary.WorkingArea.Height / scale);
    }

    /// <summary>
    /// 左上角在 <paramref name="position" />、宽 <paramref name="width" /> 物理像素的窗口,标题栏在这块工作区里是否抓得住。
    /// </summary>
    internal static bool IsReachable(WindowPoint position, double width, WindowRect workingArea, double scaling)
    {
        if (position.Y < workingArea.Y || position.Y + (GripHeight * scaling) > workingArea.Bottom)
        {
            return false;
        }
        double overlap = Math.Min(position.X + width, workingArea.Right) - Math.Max(position.X, workingArea.X);
        return overlap >= GripWidth * scaling;
    }

    private void ScheduleSnapshot()
    {
        if (_snapshotPending)
        {
            return;
        }
        _snapshotPending = true;
        VelaUiDispatcher.Post(Snapshot);
    }

    private void Snapshot()
    {
        _snapshotPending = false;
        if (_window.WindowState == WindowVisualState.Normal && _window.LogicalWidth > 0 && _window.LogicalHeight > 0)
        {
            _normal = (TryGetWindowPosition(_window), _window.LogicalWidth, _window.LogicalHeight);
        }
    }

    private static bool TryMoveNativeWindow(INativeDesktopWindow window, WindowPoint position)
    {
        if (OperatingSystem.IsWindows() && window.NativeWindowHandle != 0)
        {
            const uint swpNoSize = 0x0001;
            const uint swpNoZOrder = 0x0004;
            const uint swpNoActivate = 0x0010;
            return SetWindowPos(window.NativeWindowHandle, 0, position.X, position.Y, 0, 0, swpNoSize | swpNoZOrder | swpNoActivate);
        }
        return false;
    }

    private static List<DisplayWorkArea> EnumerateDisplayWorkAreas(double fallbackScaling)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }
        double scale = fallbackScaling > 0 ? fallbackScaling : 1d;
        var results = new List<DisplayWorkArea>();
        MonitorEnumProc callback = (hMonitor, _, _, _) =>
        {
            var info = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMonitor, ref info))
            {
                var rect = new WindowRect(
                    info.RcWork.Left,
                    info.RcWork.Top,
                    info.RcWork.Right - info.RcWork.Left,
                    info.RcWork.Bottom - info.RcWork.Top);
                var entry = new DisplayWorkArea(rect, scale);
                // 将主显示器排在最前面
                if ((info.DwFlags & 1u) != 0)
                {
                    results.Insert(0, entry);
                }
                else
                {
                    results.Add(entry);
                }
            }
            return true;
        };
        _ = EnumDisplayMonitors(0, 0, callback, 0);
        return results;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hWnd, out NativeRect lpRect);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayMonitors")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);
}
