using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using ReactiveUI.Primitives;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Core.XServer;
using VelaShell.Infrastructure.XServer;
using VelaShell.ViewModels;
using VelaShell.Views;
using VelaShell.Views.XServer;
using VelaShell.XServer;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.XServer;

/// <summary>
/// 内置 X 服务端的 WowUI 宿主:每个 X 顶层窗口对应一个 <see cref="XNativeWindow" />(<see cref="VelaToolWindowComponent" />)，
/// 宿主扮演窗口管理器并将 X11 帧缓冲、损伤矩形、标题、边界与平台能力桥接到 WowUI。
/// </summary>
public sealed class WowUIXServerHost : IEmbeddedXServerHost
{
    private static readonly ILogger Log = AppLog.For("XServer");

    private const int MaxQueuedDamageRects = 32;
    private const int MaxRememberedPlacements = 256;

    private readonly Dictionary<XTopLevelWindow, XNativeWindow> _windows = [];
    private readonly HashSet<XTopLevelWindow> _desktops = [];
    private readonly Dictionary<XTopLevelWindow, List<XRect>> _heldDamage = [];
    private readonly Lock _damageGate = new();
    private readonly Action _deliverDamage;
    private readonly XTrayIcons _trayIcons;

    private Dictionary<XTopLevelWindow, List<XRect>> _incomingDamage = [];
    private Dictionary<XTopLevelWindow, List<XRect>> _deliveringDamage = [];
    private Dictionary<XTopLevelWindow, long> _incomingSince = [];
    private Dictionary<XTopLevelWindow, long> _deliveringSince = [];
    private bool _damagePosted;

    private volatile X11Server? _server;
    private XTopLevelWindow? _activeWindow;
    private string? _lastClipboard;
    private (object? Source, DecodedImage? Icon) _iconCache;
    private nint _keyboardLayout;
    private HostKeymapResult? _appliedKeymap;
    private volatile string _chosenLayout = "";
    private string _windowMode = XServerWindowModes.MultiWindow;
    private string? _sessionLabel;
    private long _layoutCheckedAt;
    private Task? _desktopRead;
    private bool _desktopReadAgain;
    private bool _saverSuspended;
    private XRect? _confinement;
    private bool _confined;
    private bool _frameClockWanted;
    private IDisposable? _frameClockTimer;
    private XInputMethodFocus? _inputMethodFocus;

    private static volatile WowUIXServerHost[] _attached = [];
    private static readonly Lock AttachedGate = new();
    private static readonly Dictionary<(string Class, string Instance, string Role), RememberedPlacement> Placements = [];

    private sealed record RememberedPlacement(int FrameX, int FrameY, int Width, int Height);

    /// <summary>新建一个 WowUI X 服务端宿主;经 <see cref="AttachAsync" /> 接到服务端上。</summary>
    public WowUIXServerHost(IXServerDropUploader? dropUploader = null, IXServerDragDownloader? dragDownloader = null)
    {
        _deliverDamage = DeliverDamage;
        DropUploader = dropUploader;
        DragDownloader = dragDownloader;
        _trayIcons = new XTrayIcons(CurrentServer, () => ShowsWindowSource);
    }

    /// <summary>此刻挂着的 X 托盘图标数。</summary>
    internal int TrayIconCount => _trayIcons.Count;

    /// <summary>本机文件拖进经 SSH 转发来的 X 程序时的远端上传器。</summary>
    internal IXServerDropUploader? DropUploader { get; }

    /// <summary>从经 SSH 转发来的 X 程序往本机拖出文件时的下载器。</summary>
    internal IXServerDragDownloader? DragDownloader { get; }

    /// <summary>当前附着的服务端;没在运行时为 <see langword="null" />。</summary>
    public X11Server? Server => _server;

    /// <summary>当前开着的原生 X 窗口集合。</summary>
    internal IReadOnlyCollection<XNativeWindow> Windows => _windows.Values;

    /// <summary>用户此刻是否正在使用某个 X 窗口。</summary>
    public bool XActive => _activeWindow is not null && _windows.ContainsKey(_activeWindow);

    /// <summary>根窗口原点在系统虚拟桌面里的位置(物理像素)。</summary>
    public (int X, int Y) RootOrigin { get; private set; }

    /// <summary>最近一个有系统边框的原生窗口量到的边框尺寸。</summary>
    internal XFrameExtents LastDecoratedFrame { get; set; }

    /// <summary>单窗口模式的屏幕窗口不带边框。</summary>
    internal bool ScreenUndecorated => _windowMode == XServerWindowModes.NoDecoration;

    /// <summary>单窗口模式的屏幕窗口一开始就全屏。</summary>
    internal bool ScreenFullscreen => _windowMode == XServerWindowModes.Fullscreen;

    /// <summary>X 窗口里是否使用本机输入法。</summary>
    public bool UsesHostInputMethod { get; private set; } = true;

    /// <summary>转发来的 X 窗口是否在标题前标出来源。</summary>
    public bool ShowsWindowSource { get; private set; } = true;

    /// <summary>当前键盘布局是否有 AltGr 层。</summary>
    public bool HasAltGr { get; private set; }

    /// <summary>当前激活的 XIM 输入法焦点上下文。</summary>
    public XInputMethodFocus? ActiveInputMethodFocus => _inputMethodFocus;

    /// <summary>把原生窗口归进任务栏的一组。</summary>
    internal Func<nint, string?, bool> GroupWindow { get; set; } = TaskbarGroup.Apply;

    /// <summary>读桌面的键位表与锁定键(Linux)。</summary>
    internal Func<int, DesktopKeyboard?>? DesktopKeyboardReader { get; set; } =
        OperatingSystem.IsLinux() ? display => OperatingSystem.IsLinux() ? LinuxKeymap.ReadDesktop(display) : null : null;

    /// <summary>报一帧给服务端。</summary>
    internal Action<X11Server> NotifyFrame { get; set; } = static server => server.NotifyHostFrame();

    /// <summary>抑制 / 恢复本机屏保。</summary>
    internal Func<bool, bool> InhibitIdle { get; set; } = SystemIdle.Inhibit;

    /// <summary>重置本机空闲计时。</summary>
    internal Func<bool> ResetIdle { get; set; } = SystemIdle.Reset;

    /// <summary>挪系统光标(物理像素屏幕坐标)。</summary>
    internal Func<int, int, bool> WarpCursor { get; set; } = SystemPointer.Warp;

    /// <summary>关住 / 放开系统光标。</summary>
    internal Func<XRect?, bool> ConfineCursor { get; set; } = SystemPointer.Confine;

    /// <summary>按会话分出来的显示关闭屏幕窗口前的确认委托。</summary>
    internal Func<WowUIDesktopSession?, string, int, Task<bool>> ConfirmCloseSessionDisplay { get; set; } =
        static (owner, label, clients) => MessageDialog.ConfirmAsync(
            Strings.Get("XServer_CloseDesktopConfirmTitle"),
            Strings.Format("XServer_CloseDesktopConfirmMessage", label, clients),
            Strings.Get("Close"),
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true,
            owner: owner);

    /// <inheritdoc />
    public event EventHandler<XServerGrabStall>? GrabStallReported;

    /// <inheritdoc />
    public event EventHandler? SessionDisplayCloseRequested;

    /// <summary>给用户一条提示(主窗口右下的提示浮层)。</summary>
    internal static void NotifyUser(string message, bool error)
    {
        if (VelaUiHost.MainViewModel is { Toasts: { } toasts })
        {
            if (error)
            {
                toasts.Error(message);
            }
            else
            {
                toasts.Info(message);
            }
        }
    }

    /// <summary>由主窗口输入路由在本地键鼠交互时调用，将用户活跃信号转发给全部附着的 X 服务端。</summary>
    public static void NotifyLocalActivity()
    {
        foreach (WowUIXServerHost host in _attached)
        {
            host._server?.NoteUserActivity();
        }
    }

    /// <summary>计算 X 顶层窗口的展示标题（按需带远端来源前缀）。</summary>
    public static string FormatWindowTitle(XTopLevelSnapshot snapshot, bool showSource)
    {
        string raw = snapshot.Title.Length > 0 ? snapshot.Title : snapshot.ClassName;
        return WithSource(snapshot.ClientLabel, raw, showSource);
    }

    /// <summary>把来源标签拼在标题前面（与旧 <c>XNativeWindow.WithSource</c> 同一口径）。</summary>
    public static string WithSource(string? clientLabel, string title, bool showSource)
    {
        if (!showSource || string.IsNullOrWhiteSpace(clientLabel))
        {
            return title;
        }
        return string.IsNullOrWhiteSpace(title) ? clientLabel : $"{clientLabel} — {title}";
    }

    private bool IsCurrent(XTopLevelWindow handle) => _server is { } server && ReferenceEquals(handle.Server, server);

    /// <summary>句柄所属的服务端,只在它就是此刻附着的那个时给出。</summary>
    internal X11Server? CurrentServer(XTopLevelWindow handle) => IsCurrent(handle) ? handle.Server : null;

    /// <inheritdoc />
    public async Task AttachAsync(X11Server server, CancellationToken cancellationToken)
    {
        _server = server;
        lock (AttachedGate)
        {
            _attached = [.. _attached.Where(h => !ReferenceEquals(h, this)), this];
        }
        cancellationToken.ThrowIfCancellationRequested();
        await VelaUiDispatcher.InvokeAsync(() =>
        {
            _keyboardLayout = 0;
            _appliedKeymap = null;
            ApplyKeyboardLayout(server);
            if (server.Screen is { } screen)
            {
                ApplyScreenSize(server);
                Map(screen);
            }
            else
            {
                ApplyLayout(server);
            }
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Detach()
    {
        _server = null;
        lock (AttachedGate)
        {
            _attached = [.. _attached.Where(h => !ReferenceEquals(h, this))];
        }
        VelaUiDispatcher.Post(() =>
        {
            _trayIcons.Clear();
            _activeWindow = null;
            _confinement = null;
            ApplyConfinement();
            if (_saverSuspended)
            {
                _saverSuspended = false;
                InhibitIdle(false);
            }
            _frameClockWanted = false;
            StopFrameClock();
            _inputMethodFocus = null;
            XNativeWindow[] windows = [.. _windows.Values];
            _windows.Clear();
            _desktops.Clear();
            _heldDamage.Clear();
            foreach (XNativeWindow window in windows)
            {
                window.Close();
            }
        });
    }

    /// <inheritdoc />
    public void UseWindowMode(string mode) => _windowMode = mode;

    /// <inheritdoc />
    public void UseSessionLabel(string label) => _sessionLabel = label;

    /// <inheritdoc />
    public void UseKeyboardLayout(string layout) => _chosenLayout = layout ?? "";

    /// <inheritdoc />
    public void UseHostInputMethod(bool enabled) => UsesHostInputMethod = enabled;

    /// <inheritdoc />
    public void ShowWindowSource(bool enabled)
    {
        if (ShowsWindowSource == enabled)
        {
            return;
        }
        ShowsWindowSource = enabled;
        VelaUiDispatcher.Post(() =>
        {
            foreach ((XTopLevelWindow handle, XNativeWindow window) in _windows)
            {
                window.SetWindowTitle(ResolveTitle(handle));
            }
            _trayIcons.RefreshToolTips();
        });
    }

    /// <summary>屏幕窗口的标题。</summary>
    internal string ScreenTitle(X11Server server) =>
        Strings.Format(
            "XServer_ScreenTitle",
            _sessionLabel ?? (server.Display is { } display
                ? display.Split('.')[0].Replace("localhost", "")
                : $":{server.DisplayNumber}"));

    /// <summary>用户关了单窗口模式的屏幕窗口。</summary>
    internal async Task CloseScreenAsync(XTopLevelWindow handle, WowUIDesktopSession? ownerSession = null)
    {
        if (_sessionLabel is not { } label)
        {
            RequestStop();
            return;
        }
        if (CurrentServer(handle) is not { } server)
        {
            return;
        }
        int clients;
        try
        {
            IReadOnlyList<XClientInfo> allClients = await server.GetClientsAsync();
            clients = allClients.Count(c => !c.Retained);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (clients > 0)
        {
            bool confirmed = await ConfirmCloseSessionDisplay(ownerSession ?? VelaUiHost.MainSession, label, clients);
            if (!confirmed)
            {
                return;
            }
        }
        if (ReferenceEquals(_server, server))
        {
            SessionDisplayCloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>用户关了共用显示的屏幕窗口:当作要停 X Server。</summary>
    internal static void RequestStop()
    {
        if (VelaUiHost.MainViewModel is { XServer: { } xserver })
        {
            xserver.StopCommand.Execute().Subscribe(_ => { }, _ => { });
        }
    }

    internal static IReadOnlyList<T> LimitScreens<T>(IReadOnlyList<T> all, Func<T, bool> isPrimary)
    {
        if (all.Count <= X11Server.MaxMonitors)
        {
            return all;
        }
        T[] primary = [.. all.Where(isPrimary).Take(1)];
        return [.. primary, .. all.Where(s => !isPrimary(s)).Take(X11Server.MaxMonitors - primary.Length)];
    }

    private void ApplyScreenSize(X11Server server)
    {
        (double logicalW, double logicalH, double scaling) = ReadPrimaryDisplayMetrics();
        int physW = (int)Math.Round(logicalW * scaling);
        int physH = (int)Math.Round(logicalH * scaling);
        int width = ScreenFullscreen ? physW : (int)(physW * 0.8);
        int height = ScreenFullscreen ? physH : (int)(physH * 0.8);
        width = Math.Clamp(width, 1, X11ServerOptions.MaxScreenSize);
        height = Math.Clamp(height, 1, X11ServerOptions.MaxScreenSize);
        int refresh = DisplayRefreshRate.OfPrimaryMonitor() ?? 60;
        server.SetScreenLayout(width, height, [new XMonitor(0, 0, width, height) { Primary = true, RefreshRate = refresh }]);
        server.SetDisplayScale(Math.Max(1, (int)Math.Round(96 * scaling)), scaling >= 2 ? (int)Math.Floor(scaling) : 1);
    }

    private void ApplyLayout(X11Server server)
    {
        (double logicalW, double logicalH, double scaling) = ReadPrimaryDisplayMetrics();
        int width = Math.Clamp((int)Math.Round(logicalW * scaling), 1, X11ServerOptions.MaxScreenSize);
        int height = Math.Clamp((int)Math.Round(logicalH * scaling), 1, X11ServerOptions.MaxScreenSize);
        double dpi = 96 * Math.Max(1, scaling);
        RootOrigin = (0, 0);
        int refresh = DisplayRefreshRate.OfPrimaryMonitor() ?? 60;
        var monitor = new XMonitor(0, 0, width, height)
        {
            Name = "SCREEN-1",
            Primary = true,
            RefreshRate = refresh,
            WidthMillimeters = (int)Math.Round(width / dpi * 25.4),
            HeightMillimeters = (int)Math.Round(height / dpi * 25.4)
        };
        server.SetScreenLayout(width, height, [monitor]);
        int scale = scaling >= 2 ? (int)Math.Floor(scaling) : 1;
        server.SetDisplayScale(Math.Max(1, (int)Math.Round(96 * scaling)), scale);
    }

    private static (double LogicalW, double LogicalH, double Scaling) ReadPrimaryDisplayMetrics()
    {
        double scaling = VelaUiHost.MainSession?.Window.ScaleFactor is > 0f and var sf ? sf : 1d;
        if (MainWindowPlacement.TryGetPrimaryWorkAreaLogicalSize(scaling) is var (workW, workH)
            && workW > 0 && workH > 0)
        {
            return (workW, workH, scaling);
        }
        if (VelaUiHost.MainSession is { Window: { LogicalWidth: > 0f, LogicalHeight: > 0f } win })
        {
            return (win.LogicalWidth, win.LogicalHeight, scaling);
        }
        return (1920d, 1080d, scaling);
    }

    private void ApplyKeyboardLayout(X11Server server)
    {
        if (DesktopKeyboardReader is not null)
        {
            RefreshFromDesktop(server);
            if (ChosenKeymap() is null)
            {
                return;
            }
        }
        HostKeymapResult? keymap;
        try
        {
            keymap = BuildHostKeymap();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return;
        }
        ApplyKeymap(server, keymap);
    }

    private void ApplyKeymap(X11Server server, HostKeymapResult? keymap)
    {
        if (keymap is null || keymap.SameAs(_appliedKeymap))
        {
            return;
        }
        _appliedKeymap = keymap;
        HasAltGr = keymap.HasAltGr;
        server.SetKeymap(keymap.ToXKeymap());
    }

    private void RefreshFromDesktop(X11Server server)
    {
        if (DesktopKeyboardReader is not { } reader)
        {
            return;
        }
        if (_desktopRead is not null)
        {
            _desktopReadAgain = true;
            return;
        }
        int display = server.DisplayNumber;
        Task<DesktopKeyboard?> read = Task.Run(() => reader(display));
        _desktopRead = read.ContinueWith(done => VelaUiDispatcher.Post(() => OnDesktopRead(server, done)), TaskScheduler.Default);
    }

    private void OnDesktopRead(X11Server server, Task<DesktopKeyboard?> read)
    {
        _desktopRead = null;
        if (read.IsFaulted)
        {
            Log.LogWarning("cannot read the desktop keyboard: {Message}", read.Exception.InnerException?.Message);
        }
        if (ReferenceEquals(_server, server) && read.IsCompletedSuccessfully && read.Result is { } desktop)
        {
            if (desktop.Locks is var (capsLock, numLock))
            {
                server.SetLockState(capsLock, numLock);
            }
            if (ChosenKeymap() is null)
            {
                ApplyKeymap(server, desktop.Keymap);
            }
        }
        if (_desktopReadAgain && _server is { } current)
        {
            _desktopReadAgain = false;
            RefreshFromDesktop(current);
        }
    }

    internal void RefreshKeyboardLayoutOnKey()
    {
        if (_server is not { } server || _chosenLayout.Length != 0)
        {
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            long now = Environment.TickCount64;
            if (now - _layoutCheckedAt < 1000)
            {
                return;
            }
            _layoutCheckedAt = now;
        }
        ApplyKeyboardLayout(server);
    }

    private HostKeymapResult? ChosenKeymap() => _chosenLayout.Length != 0 ? HostKeymap.FromBundled(_chosenLayout) : null;

    private HostKeymapResult? BuildHostKeymap()
    {
        if (ChosenKeymap() is { } chosen)
        {
            return chosen;
        }
        if (OperatingSystem.IsWindows())
        {
            nint layout = WindowsKeymap.CurrentLayout();
            if (layout == 0 || layout == _keyboardLayout)
            {
                return null;
            }
            _keyboardLayout = layout;
            return WindowsKeymap.Build(layout);
        }
        if (OperatingSystem.IsMacOS())
        {
            return MacKeymap.Build();
        }
        return null;
    }

    // ================================================================== 服务端回调

    /// <inheritdoc />
    public void TopLevelMapped(XTopLevelWindow window) => VelaUiDispatcher.Post(() => Map(window));

    /// <inheritdoc />
    public void TopLevelUnmapped(XTopLevelWindow window) => VelaUiDispatcher.Post(() =>
    {
        _desktops.Remove(window);
        if (ReferenceEquals(_activeWindow, window))
        {
            _activeWindow = null;
        }
        if (_windows.Remove(window, out XNativeWindow? native))
        {
            RememberPlacement(window, native);
            native.Close();
        }
    });

    /// <inheritdoc />
    public void TopLevelChanged(XTopLevelWindow window, XTopLevelChanges changes) => VelaUiDispatcher.Post(() =>
    {
        if (_windows.TryGetValue(window, out XNativeWindow? native))
        {
            XTopLevelSnapshot snapshot = window.Snapshot;
            if (IsDesktop(snapshot))
            {
                _windows.Remove(window);
                _desktops.Add(window);
                native.Close();
                return;
            }
            if ((changes & XTopLevelChanges.Title) != 0)
            {
                native.SetWindowTitle(ResolveTitle(window));
            }
            if ((changes & XTopLevelChanges.Geometry) != 0)
            {
                native.SetWindowBounds(snapshot.X, snapshot.Y, snapshot.Width, snapshot.Height);
            }
            if ((changes & XTopLevelChanges.Shape) != 0 && native.WindowSession is { Window: { } win })
            {
                WindowRegion.Apply(win, snapshot.Shape);
            }
        }
        else if (_desktops.Contains(window) && !IsDesktop(window.Snapshot))
        {
            _desktops.Remove(window);
            Map(window);
        }
    });

    private static bool IsDesktop(XTopLevelSnapshot snapshot) => snapshot.WindowType == XWindowType.Desktop && !snapshot.OverrideRedirect;

    /// <inheritdoc />
    public void TopLevelDamaged(XTopLevelWindow window, IReadOnlyList<XRect> damage)
    {
        lock (_damageGate)
        {
            if (!_incomingDamage.TryGetValue(window, out List<XRect>? rects))
            {
                _incomingDamage[window] = rects = [];
            }
            _incomingSince.TryAdd(window, Stopwatch.GetTimestamp());
            rects.AddRange(damage);
            if (rects.Count > MaxQueuedDamageRects)
            {
                int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
                foreach (XRect r in rects)
                {
                    (x1, y1) = (Math.Min(x1, r.X), Math.Min(y1, r.Y));
                    (x2, y2) = (Math.Max(x2, r.X + r.Width), Math.Max(y2, r.Y + r.Height));
                }
                rects.Clear();
                rects.Add(new XRect(x1, y1, x2 - x1, y2 - y1));
            }
            if (_damagePosted)
            {
                return;
            }
            _damagePosted = true;
        }
        VelaUiDispatcher.Post(_deliverDamage);
    }

    private void DeliverDamage()
    {
        Dictionary<XTopLevelWindow, List<XRect>> batch;
        Dictionary<XTopLevelWindow, long> since;
        lock (_damageGate)
        {
            (batch, _incomingDamage, _deliveringDamage) = (_incomingDamage, _deliveringDamage, _incomingDamage);
            (since, _incomingSince, _deliveringSince) = (_incomingSince, _deliveringSince, _incomingSince);
            _damagePosted = false;
        }
        foreach ((XTopLevelWindow handle, List<XRect> rects) in batch)
        {
            if (handle.AwaitingRedraw)
            {
                HoldDamage(handle, rects);
                continue;
            }
            if (_windows.TryGetValue(handle, out XNativeWindow? native))
            {
                if (_heldDamage.Remove(handle, out List<XRect>? held))
                {
                    held.AddRange(rects);
                    PushPixelsAndPresent(handle, native, held);
                }
                else
                {
                    PushPixelsAndPresent(handle, native, rects);
                }
            }
            else
            {
                _trayIcons.Damaged(handle);
            }
        }
        batch.Clear();
        since.Clear();
    }

    internal bool IsHoldingDamage(XTopLevelWindow window) => _heldDamage.ContainsKey(window);

    private void HoldDamage(XTopLevelWindow handle, List<XRect> rects)
    {
        if (!_heldDamage.TryGetValue(handle, out List<XRect>? held))
        {
            _heldDamage[handle] = held = [];
        }
        held.AddRange(rects);
        if (held.Count > MaxQueuedDamageRects)
        {
            int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
            foreach (XRect r in held)
            {
                (x1, y1) = (Math.Min(x1, r.X), Math.Min(y1, r.Y));
                (x2, y2) = (Math.Max(x2, r.X + r.Width), Math.Max(y2, r.Y + r.Height));
            }
            held.Clear();
            held.Add(new XRect(x1, y1, x2 - x1, y2 - y1));
        }
    }

    /// <inheritdoc />
    public void TopLevelRedrawn(XTopLevelWindow window) => VelaUiDispatcher.Post(() =>
    {
        if (_heldDamage.Remove(window, out List<XRect>? held) && _windows.TryGetValue(window, out XNativeWindow? native))
        {
            PushPixelsAndPresent(window, native, held);
        }
    });

    private static void PushPixelsAndPresent(XTopLevelWindow handle, XNativeWindow native, IReadOnlyList<XRect> damage)
    {
        handle.ReadPixels((pixels, width, height) =>
        {
            if (width <= 0 || height <= 0)
            {
                return;
            }
            ReadOnlySpan<byte> bgra = MemoryMarshal.AsBytes(pixels);
            native.UpdateFramebuffer(bgra, width, height);
        });
        native.PresentDamage(damage);
    }

    /// <inheritdoc />
    public void CursorChanged(XTopLevelWindow? window, XCursor cursor) => VelaUiDispatcher.Post(() =>
    {
        if (window is not null && _windows.TryGetValue(window, out XNativeWindow? native)
            && native.WindowSession is { IsClosed: false } session)
        {
            session.Window.SetCursor(XInputMap.Cursor(cursor.Shape));
        }
    });

    /// <inheritdoc />
    public void BellRequested(int volume)
    {
        if (volume > 0)
        {
            VelaUiDispatcher.Post(SystemSound.Alert);
        }
    }

    /// <inheritdoc />
    public void SystemTrayIconAdded(XTopLevelWindow icon, string title) =>
        VelaUiDispatcher.Post(() =>
        {
            if (IsCurrent(icon))
            {
                _trayIcons.Add(icon, title);
            }
        });

    /// <inheritdoc />
    public void SystemTrayIconRemoved(XTopLevelWindow icon) =>
        VelaUiDispatcher.Post(() => _trayIcons.Remove(icon));

    /// <inheritdoc />
    public void ServerGrabStalled(XServerGrabStall stall) => GrabStallReported?.Invoke(this, stall);

    /// <inheritdoc />
    public void ClipboardChanged(string text) => ClipboardContentChanged(new XClipboardContent { Text = text });

    /// <inheritdoc />
    public void ClipboardContentChanged(XClipboardContent content) => VelaUiDispatcher.Post(() => FireAndForget.Run(async () =>
    {
        _lastClipboard = content.Text;
        if (content.Text is { } text)
        {
            try
            {
                _ = await VelaUiHost.Clipboard.SetTextAsync(text);
            }
            catch (Exception ex)
            {
                Log.LogWarning("clipboard write failed: {Error}", ex.Message);
            }
        }
    }));

    /// <inheritdoc />
    public void PointerWarped(int rootX, int rootY) => VelaUiDispatcher.Post(() =>
    {
        if (XActive)
        {
            (int ox, int oy) = RootOrigin;
            WarpCursor(rootX + ox, rootY + oy);
        }
    });

    /// <inheritdoc />
    public void PointerConfinementChanged(XRect? area) => VelaUiDispatcher.Post(() =>
    {
        _confinement = area;
        ApplyConfinement();
    });

    /// <inheritdoc />
    public void ScreenSaverSuspensionChanged(bool suspended) => VelaUiDispatcher.Post(() =>
    {
        _saverSuspended = suspended;
        InhibitIdle(suspended);
    });

    /// <inheritdoc />
    public void ScreenSaverReset() => VelaUiDispatcher.Post(() => ResetIdle());

    /// <inheritdoc />
    public void InputMethodFocusChanged(XInputMethodFocus? focus) => VelaUiDispatcher.Post(() =>
    {
        if (focus is not null && !IsCurrent(focus.Window))
        {
            return;
        }
        _inputMethodFocus = focus;
    });

    /// <inheritdoc />
    public void OutgoingDragStarted(XOutgoingDrag drag) => VelaUiDispatcher.Post(() =>
    {
        // Outgoing drag completion fallback until WowUI native drag-out bridge is active.
        _server?.CompleteOutgoingDrag(drag, dropped: false);
    });

    /// <inheritdoc />
    public void OutgoingDragEnded(XOutgoingDrag drag)
    {
        _ = drag;
    }

    /// <inheritdoc />
    public void FrameClockWanted(bool wanted) => VelaUiDispatcher.Post(() =>
    {
        _frameClockWanted = wanted;
        if (wanted)
        {
            StartFrameClock();
        }
        else
        {
            StopFrameClock();
        }
    });

    private void StartFrameClock()
    {
        if (_frameClockTimer is not null)
        {
            return;
        }
        int hz = Math.Clamp(DisplayRefreshRate.OfPrimaryMonitor() ?? 60, 30, 240);
        TimeSpan interval = TimeSpan.FromMilliseconds(1000.0 / hz);
        _frameClockTimer = VelaUiDispatcher.StartPeriodic(interval, () =>
        {
            if (_frameClockWanted && _server is { } server)
            {
                NotifyFrame(server);
            }
        });
    }

    private void StopFrameClock()
    {
        _frameClockTimer?.Dispose();
        _frameClockTimer = null;
    }

    private void ApplyConfinement()
    {
        if (_confinement is { } area && XActive)
        {
            (int ox, int oy) = RootOrigin;
            _confined = ConfineCursor(new XRect(area.X + ox, area.Y + oy, area.Width, area.Height));
        }
        else if (_confined)
        {
            ConfineCursor(null);
            _confined = false;
        }
    }

    /// <inheritdoc />
    public void WindowManagerRequested(XWindowManagerRequest request) => VelaUiDispatcher.Post(() =>
    {
        if (!_windows.TryGetValue(request.Window, out XNativeWindow? native))
        {
            return;
        }
        INativeDesktopWindow? win = native.WindowSession?.Window;
        switch (request)
        {
            case XActivateRequest activate when activate.UserInitiated && XActive:
                BringToFront(win);
                break;
            case XActivateRequest:
                WindowAttention.Request(win);
                break;
            case XRaiseRequest when !ReferenceEquals(_activeWindow, request.Window) && XActive:
                BringToFront(win);
                break;
            case XFocusRequest when !ReferenceEquals(_activeWindow, request.Window) && XActive:
                BringToFront(win);
                break;
            case XMinimizeRequest:
                win?.Minimize();
                break;
            case XCloseRequest:
                CurrentServer(request.Window)?.CloseTopLevel(request.Window);
                break;
            case XNotRespondingRequest:
                FireAndForget.Run(() => ConfirmKillAsync(native, request.Window));
                break;
        }
    });

    private async Task ConfirmKillAsync(XNativeWindow native, XTopLevelWindow handle)
    {
        string name = FormatWindowTitle(handle.Snapshot, ShowsWindowSource);
        bool kill = await MessageDialog.ConfirmAsync(
            Strings.Get("XServer_NotRespondingTitle"),
            Strings.Format("XServer_NotRespondingMessage", name),
            Strings.Get("XServer_ForceQuit"),
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: native.WindowSession ?? VelaUiHost.MainSession);
        if (kill)
        {
            CurrentServer(handle)?.KillTopLevelClient(handle);
        }
    }

    // ================================================================== UI 线程窗口管理

    private void Map(XTopLevelWindow handle)
    {
        if (!IsCurrent(handle) || !handle.IsAlive || _windows.ContainsKey(handle) || handle.Snapshot.InputOnly)
        {
            return;
        }
        XTopLevelSnapshot snapshot = handle.Snapshot;
        if (IsDesktop(snapshot))
        {
            _desktops.Add(handle);
            return;
        }

        XNativeWindow window = new(this, handle);
        _windows[handle] = window;
        window.Closed += () => OnWindowClosed(handle, window);

        window.SetWindowTitle(ResolveTitle(handle));
        window.SetWindowBounds(snapshot.X, snapshot.Y, Math.Max(1, snapshot.Width), Math.Max(1, snapshot.Height));
        PushPixelsAndPresent(handle, window, [new XRect(0, 0, Math.Max(1, snapshot.Width), Math.Max(1, snapshot.Height))]);
        window.Show();

        if (window.WindowSession is { Window: { } nativeWin })
        {
            if (TaskbarGroup.IdFor(snapshot) is { } group)
            {
                _ = GroupWindow(nativeWin.NativeWindowHandle, group);
            }
            if (snapshot.Shape is { } shape)
            {
                WindowRegion.Apply(nativeWin, shape);
            }
        }
    }

    private string ResolveTitle(XTopLevelWindow handle) =>
        _server is { Screen: { } screen } && ReferenceEquals(screen, handle)
            ? ScreenTitle(_server)
            : FormatWindowTitle(handle.Snapshot, ShowsWindowSource);

    private static (string Class, string Instance, string Role)? PlacementKey(XTopLevelSnapshot s) =>
        s.ClassName.Length > 0 && !s.OverrideRedirect && s.TransientFor is null && s.WindowType == XWindowType.Normal
            ? (s.ClassName, s.InstanceName, s.Role)
            : null;

    private static void RememberPlacement(XTopLevelWindow handle, XNativeWindow native)
    {
        XTopLevelSnapshot s = handle.Snapshot;
        if (PlacementKey(s) is not { } key
            || native.WindowSession is not { Window: { WindowState: WindowVisualState.Normal } win }
            || MainWindowPlacement.TryGetWindowPosition(win) is not { } pos)
        {
            return;
        }
        if (!Placements.ContainsKey(key) && Placements.Count >= MaxRememberedPlacements)
        {
            Placements.Remove(Placements.Keys.First());
        }
        Placements[key] = new RememberedPlacement(pos.X, pos.Y, s.Width, s.Height);
    }

    internal static void ForgetPlacements() => Placements.Clear();

    /// <summary>某个 X 窗口成了活动窗口:键盘焦点给它,并同步系统剪贴板文本。</summary>
    public void OnWindowActivated(XTopLevelWindow handle)
    {
        if (CurrentServer(handle) is not { } server)
        {
            return;
        }
        _activeWindow = handle;
        ApplyConfinement();
        server.FocusTopLevel(handle);
        if (HostLockState.Read() is var (capsLock, numLock))
        {
            server.SetLockState(capsLock, numLock);
        }
        ApplyKeyboardLayout(server);
        FireAndForget.Run(() => OfferSystemClipboardAsync(server));
    }

    private async Task OfferSystemClipboardAsync(X11Server server)
    {
        try
        {
            string? text = await VelaUiHost.Clipboard.GetTextAsync();
            if (string.IsNullOrEmpty(text) || text == _lastClipboard)
            {
                return;
            }
            _lastClipboard = text;
            if (Encoding.UTF8.GetByteCount(text) <= X11Server.MaxClipboardBytes)
            {
                server.SetClipboard(new XClipboardContent { Text = text });
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("clipboard read failed: {Error}", ex.Message);
        }
    }

    /// <summary>某个 X 窗口失活。</summary>
    public void OnWindowDeactivated(XTopLevelWindow? handle = null) => VelaUiDispatcher.Post(() =>
    {
        if (handle is null || ReferenceEquals(_activeWindow, handle))
        {
            _activeWindow = null;
        }
        if (!XActive)
        {
            _server?.FocusTopLevel(null);
            ApplyConfinement();
        }
    });

    /// <summary>原生窗口已关闭。</summary>
    public void OnWindowClosed(XTopLevelWindow handle, XNativeWindow window)
    {
        if (_windows.TryGetValue(handle, out XNativeWindow? current) && ReferenceEquals(current, window))
        {
            _windows.Remove(handle);
        }
        if (ReferenceEquals(_activeWindow, handle))
        {
            _activeWindow = null;
            ApplyConfinement();
        }
    }

    /// <summary>窗口图标:取不超过 256 的最大一幅并转换为 <see cref="DecodedImage" />。</summary>
    public DecodedImage? IconFor(IReadOnlyList<XWindowIcon> icons)
    {
        if (ReferenceEquals(_iconCache.Source, icons))
        {
            return _iconCache.Icon;
        }
        XWindowIcon? best = icons.Where(i => i.Width <= 256 && i.Height <= 256).MaxBy(i => i.Width * i.Height);
        DecodedImage? icon = null;
        if (best is { Width: > 0, Height: > 0 })
        {
            int count = best.Width * best.Height;
            byte[] rgba = new byte[count * 4];
            ReadOnlySpan<uint> src = best.Pixels.Span;
            int len = Math.Min(count, src.Length);
            for (int i = 0; i < len; i++)
            {
                uint p = src[i];
                int o = i * 4;
                rgba[o] = (byte)((p >> 16) & 0xFF);
                rgba[o + 1] = (byte)((p >> 8) & 0xFF);
                rgba[o + 2] = (byte)(p & 0xFF);
                rgba[o + 3] = (byte)((p >> 24) & 0xFF);
            }
            icon = new DecodedImage(best.Width, best.Height, rgba, isPremultiplied: false, sourceFormat: ImageFormatKind.RawRgba8888);
        }
        _iconCache = (icons, icon);
        return icon;
    }

    /// <summary>图片指纹:尺寸加 RGBA 像素的 SHA-256。</summary>
    internal static string ImageFingerprint(DecodedImage image) =>
        $"{image.Width}x{image.Height}:{Convert.ToHexString(SHA256.HashData(image.Rgba8888Pixels))}";

    private static void BringToFront(INativeDesktopWindow? win)
    {
        if (win is null)
        {
            return;
        }
        if (win.IsMinimized)
        {
            win.Restore();
        }
        if (OperatingSystem.IsWindows() && win.NativeWindowHandle != 0)
        {
            _ = SetForegroundWindow(win.NativeWindowHandle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
}
