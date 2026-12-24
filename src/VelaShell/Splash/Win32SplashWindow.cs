using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using static VelaShell.Splash.SplashNative;

namespace VelaShell.Splash;

/// <summary>
/// 启动画面的原生窗口:无边框的分层窗口(<c>WS_EX_LAYERED</c>),内容由 <see cref="SplashCanvas" /> 直接画进一块 DIB,
/// 再用 <c>UpdateLayeredWindow</c> 按逐像素 alpha 贴上屏幕。零 SkiaSharp / 零外部图形库依赖。
/// </summary>
internal sealed unsafe class Win32SplashWindow : IDisposable
{
    private static readonly ILogger Log = AppLog.For("Splash");

    private const string ClassName = "VelaShell.Splash";
    private const nuint TimerId = 1;
    private const uint WmRequestClose = WM_APP + 1;
    private const float ShadowMargin = 32;
    private const double FadeInMs = 120;
    private const double FadeOutMs = 160;

    [ThreadStatic]
    private static Win32SplashWindow? _current;

    private readonly SplashRenderer _renderer;
    private readonly Func<SplashFrame> _frames;
    private readonly float _scale;
    private readonly int _x;
    private readonly int _y;
    private readonly int _width;
    private readonly int _height;
    private readonly nint _hwnd;
    private readonly nint _memoryDc;
    private readonly nint _dib;
    private readonly nint _previousBitmap;
    private readonly SplashCanvas _canvas;
    private readonly nint _bigIcon;
    private readonly nint _smallIcon;
    private readonly long _shownAt;
    private long _closingAt = -1;
    private bool _destroyed;
    private bool _disposed;
    private int _frameCount;
    private double _renderMsTotal;
    private double _renderMsMax;

    /// <summary>在当前线程上创建窗口(还不显示)。</summary>
    public Win32SplashWindow(SplashRenderer renderer, Func<SplashFrame> frames)
    {
        _renderer = renderer;
        _frames = frames;

        POINT cursor;
        _ = GetCursorPos(&cursor);
        nint monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        MONITORINFO info = new() { CbSize = (uint)sizeof(MONITORINFO) };
        _ = GetMonitorInfoW(monitor, &info);
        uint dpiX = 96, dpiY = 96;
        if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &dpiX, &dpiY) != 0 || dpiX == 0)
        {
            dpiX = 96;
        }
        _scale = dpiX / 96f;
        _width = (int)Math.Ceiling((SplashRenderer.Width + (2 * ShadowMargin)) * _scale);
        _height = (int)Math.Ceiling((SplashRenderer.Height + (2 * ShadowMargin)) * _scale);
        RECT work = info.RcWork;
        _x = work.Left + ((work.Right - work.Left - _width) / 2);
        _y = work.Top + ((work.Bottom - work.Top - _height) / 2);

        nint instance = GetModuleHandleW(0);
        fixed (char* className = ClassName)
        {
            WNDCLASSEXW windowClass = new()
            {
                CbSize = (uint)sizeof(WNDCLASSEXW),
                LpfnWndProc = &WindowProc,
                HInstance = instance,
                HCursor = LoadCursorW(0, IDC_APPSTARTING),
                LpszClassName = className
            };
            RegisterClassExW(&windowClass);
        }

        _current = this;
        _hwnd = CreateWindowExW(
            WS_EX_LAYERED | WS_EX_APPWINDOW, ClassName, "VelaShell", WS_POPUP,
            _x, _y, _width, _height, 0, 0, instance, 0);
        if (_hwnd == 0)
        {
            _current = null;
            throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        }

        BITMAPINFOHEADER header = new()
        {
            BiSize = (uint)sizeof(BITMAPINFOHEADER),
            BiWidth = _width,
            BiHeight = -_height,
            BiPlanes = 1,
            BiBitCount = 32
        };
        nint screenDc = GetDC(0);
        _memoryDc = CreateCompatibleDC(screenDc);
        void* bits;
        _dib = CreateDIBSection(screenDc, &header, DIB_RGB_COLORS, &bits, 0, 0);
        _ = ReleaseDC(0, screenDc);
        if (_dib == 0 || bits is null)
        {
            throw new InvalidOperationException("CreateDIBSection failed.");
        }
        _previousBitmap = SelectObject(_memoryDc, _dib);
        _canvas = new SplashCanvas((byte*)bits, _width, _height, _width * 4);

        (_bigIcon, _smallIcon) = (ExtractIcon(32), ExtractIcon(16));
        if (_bigIcon != 0)
        {
            SendMessageW(_hwnd, WM_SETICON, ICON_BIG, _bigIcon);
        }
        if (_smallIcon != 0)
        {
            SendMessageW(_hwnd, WM_SETICON, ICON_SMALL, _smallIcon);
        }
        _shownAt = Stopwatch.GetTimestamp();
    }

    /// <summary>显示窗口并跑消息循环,直到窗口销毁。</summary>
    public void Run()
    {
        Present();
        _ = ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        SetTimer(_hwnd, TimerId, 16, 0);
        MSG message;
        while (GetMessageW(&message, 0, 0, 0) > 0)
        {
            _ = TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    }

    /// <summary>请求关闭(开始淡出)。可在任意线程调用。</summary>
    public void RequestClose() => _ = PostMessageW(_hwnd, WmRequestClose, 0, 0);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (!_destroyed)
        {
            _ = DestroyWindow(_hwnd);
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation(
                "style={Style} scale={Scale:0.##} open={TotalMilliseconds:0} ms frames={FrameCount} render avg={Value:0.0} ms max={RenderMsMax:0.0} ms",
                _renderer.Style,
                _scale,
                Stopwatch.GetElapsedTime(_shownAt).TotalMilliseconds,
                _frameCount,
                _frameCount == 0 ? 0 : _renderMsTotal / _frameCount,
                _renderMsMax);
        }
        SelectObject(_memoryDc, _previousBitmap);
        _ = DeleteObject(_dib);
        _ = DeleteDC(_memoryDc);
        if (_bigIcon != 0)
        {
            _ = DestroyIcon(_bigIcon);
        }
        if (_smallIcon != 0)
        {
            _ = DestroyIcon(_smallIcon);
        }
        UnregisterClassW(ClassName, GetModuleHandleW(0));
        if (ReferenceEquals(_current, this))
        {
            _current = null;
        }
    }

    private void Present()
    {
        double opacity = Math.Clamp(Stopwatch.GetElapsedTime(_shownAt).TotalMilliseconds / FadeInMs, 0, 1);
        if (_closingAt >= 0)
        {
            double fadeOut = 1 - (Stopwatch.GetElapsedTime(_closingAt).TotalMilliseconds / FadeOutMs);
            if (fadeOut <= 0)
            {
                _ = DestroyWindow(_hwnd);
                return;
            }
            opacity = Math.Min(opacity, fadeOut);
        }

        long renderStart = Stopwatch.GetTimestamp();
        _canvas.Clear(default);
        _canvas.Save();
        _canvas.Scale(_scale);
        _canvas.Translate(ShadowMargin, ShadowMargin);
        SplashRenderer.DrawShadow(_canvas, _renderer.Palette.IsDark);
        _renderer.Render(_canvas, _frames());
        _canvas.Restore();

        POINT position = new() { X = _x, Y = _y };
        SIZE size = new() { Cx = _width, Cy = _height };
        POINT source = default;
        BLENDFUNCTION blend = new()
        {
            BlendOp = AC_SRC_OVER,
            SourceConstantAlpha = (byte)Math.Round(opacity * 255),
            AlphaFormat = AC_SRC_ALPHA
        };
        _ = UpdateLayeredWindow(_hwnd, 0, &position, &size, _memoryDc, &source, 0, &blend, ULW_ALPHA);

        double renderMs = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
        _frameCount++;
        _renderMsTotal += renderMs;
        _renderMsMax = Math.Max(_renderMsMax, renderMs);
    }

    private nint ExtractIcon(int logicalSize)
    {
        string? exe = Environment.ProcessPath;
        if (exe is null || !string.Equals(Path.GetFileNameWithoutExtension(exe), "VelaShell", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        int size = (int)Math.Round(logicalSize * _scale);
        nint icon;
        uint id;
        return PrivateExtractIconsW(exe, 0, size, size, &icon, &id, 1, 0) == 1 ? icon : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            Win32SplashWindow? self = _current;
            if (self is not null && self._hwnd == hwnd)
            {
                switch (message)
                {
                    case WM_TIMER:
                        self.Present();
                        return 0;
                    case WmRequestClose:
                        if (self._closingAt < 0)
                        {
                            self._closingAt = Stopwatch.GetTimestamp();
                        }
                        return 0;
                    case WM_DESTROY:
                        self._destroyed = true;
                        _ = KillTimer(hwnd, TimerId);
                        PostQuitMessage(0);
                        return 0;
                }
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Window procedure failed, closing the splash screen");
            _ = DestroyWindow(hwnd);
            return 0;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }
}
