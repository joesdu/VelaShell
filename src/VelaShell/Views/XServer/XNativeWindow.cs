using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Infrastructure.XServer;
using VelaShell.Services;
using VelaShell.Services.XServer;
using VelaShell.Terminal.Emulation;
using VelaShell.XServer;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.XServer;

/// <summary>
/// 一个 X11 顶层窗口对应的 WowUI 原生窗口组件: 使用 <see cref="ElementTag.Image" /> +
/// <see cref="RenderFramePipeline.SetNodeImage(NodeId, ImageKey, DecodedImage, ImageFit, ImageSampling)" />
/// 显示 X11 帧缓冲像素, 并将指针、滚轮、键盘、文本输入、拖放、缩放与关闭事件交回
/// <see cref="WowUIXServerHost" /> / <see cref="X11Server" />。
/// </summary>
public sealed class XNativeWindow : VelaToolWindowComponent
{
    private static readonly ILogger Log = AppLog.For("XServer");
    private const double PixelsPerWheelNotch = 64.0;

    private readonly WowUIXServerHost _host;
    private readonly ImageKey _imageKey;
    private readonly HashSet<byte> _heldKeys = [];
    private readonly HashSet<byte> _pressedWithCommand = [];
    private readonly HashSet<int> _heldButtons = [];

    private NodeId _surfaceNode = NodeId.None;
    private NodeArena? _mountedArena;
    private WowUIDesktopSession? _hookedSession;
    private IDisposable? _dropTargetHandle;

    private byte[] _rgbaBuffer = [];
    private int _fbWidth;
    private int _fbHeight;
    private bool _frameDirty;
    private DecodedImage? _currentFrame;

    private string _title = string.Empty;
    private int _boundsX;
    private int _boundsY;
    private int _boundsWidth = 640;
    private int _boundsHeight = 480;
    private bool _applyingBounds;
    private bool _keyTextPending;
    private bool _closed;
    private long _controlLeftDownAt;
    private (int X, int Y) _lastPointer;
    private (XOutgoingDrag Drag, CancellationTokenSource Cancel)? _outgoingDrag;

    /// <summary>
    /// macOS 下 Command 组合键可能丢失 KeyUp: 释放 Command 时同步在 X 侧释放期间按下的键。
    /// </summary>
    internal static bool CommandKeyUpMayBeLost { get; set; } = OperatingSystem.IsMacOS();

    /// <summary>创建对应 X11 顶层窗口句柄的 WowUI 原生窗口组件。</summary>
    public XNativeWindow(WowUIXServerHost host, XTopLevelWindow handle)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        Handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _imageKey = ImageKey.FromUri($"velashell://x11-window/{Guid.NewGuid():N}");

        XTopLevelSnapshot snap = handle.Snapshot;
        _boundsX = snap.X;
        _boundsY = snap.Y;
        _boundsWidth = Math.Max(1, snap.Width);
        _boundsHeight = Math.Max(1, snap.Height);
        _title = WowUIXServerHost.FormatWindowTitle(snap, host.ShowsWindowSource);

        Closed += HandleClosedCleanup;
    }

    /// <summary>服务端那边的 X11 顶层窗口句柄。</summary>
    public XTopLevelWindow Handle { get; }

    /// <summary>单窗口模式的整个 X 屏幕窗口。</summary>
    internal bool IsScreen => ReferenceEquals(Handle, Handle.Server.Screen);

    /// <summary>宿主是否正在主动收掉这个窗口。</summary>
    public bool ClosingByHost { get; private set; }

    /// <summary>是否已打开原生窗口。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false } && !_closed;

    /// <summary>用户此刻是否按着鼠标键。</summary>
    internal bool HoldsButtons => _heldButtons.Count > 0;

    /// <summary>当前窗口对应的像素呈现节点。</summary>
    public NodeId SurfaceNode => _surfaceNode;

    /// <summary>最近一次提交到渲染管线的 RGBA8888 帧图像。</summary>
    public DecodedImage? CurrentFrame => _currentFrame;

    /// <summary>窗口在任务栏上归进的组。</summary>
    internal string? TaskbarGroup { get; set; }

    /// <summary>此窗口对应的有效 X11 服务端。</summary>
    private X11Server? Server => _host.CurrentServer(Handle);

    private double Scale => WindowSession?.Window.ScaleFactor is > 0f and var sf ? sf : 1.0;

    /// <summary>计算 X 顶层窗口标题（按需带远端来源前缀）。</summary>
    internal static string TitleOf(XTopLevelSnapshot s, bool showSource) =>
        WowUIXServerHost.FormatWindowTitle(s, showSource);

    /// <summary>拼接来源前缀与标题。</summary>
    internal static string WithSource(string? label, string title, bool showSource) =>
        WowUIXServerHost.WithSource(label, title, showSource);

    // ================================================================== 宿主 / 服务端 → 窗口

    /// <summary>打开原生窗口会话并开始呈递 X11 帧缓冲与输入事件。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        _closed = false;
        double scale = VelaUiHost.MainSession?.Window.ScaleFactor is > 0f and var sf ? sf : 1.0;
        int logicalW = Math.Max(1, (int)Math.Round(_boundsWidth / scale));
        int logicalH = Math.Max(1, (int)Math.Round(_boundsHeight / scale));

        XTopLevelSnapshot snap = Handle.Snapshot;
        bool undecorated = IsScreen
            ? _host.ScreenUndecorated
            : snap.OverrideRedirect || !snap.Decorated
              || snap.WindowType is XWindowType.Splash or XWindowType.Tooltip or XWindowType.Notification
                  or XWindowType.Dnd or XWindowType.Dock or XWindowType.Desktop;

        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            _title,
            width: logicalW,
            height: logicalH,
            minWidth: snap.MinWidth > 0 ? (float)(snap.MinWidth / scale) : 64f,
            minHeight: snap.MinHeight > 0 ? (float)(snap.MinHeight / scale) : 48f,
            owner: owner,
            chromeMode: undecorated ? WindowChromeMode.Borderless : WindowChromeMode.System);

        if (session is not null)
        {
            AttachSessionHooks(session);
            ApplyInitialWindowState(session, snap);
            ApplyPendingPosition(session);
            FlushFrameToPipeline();
        }
        return session;
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>由宿主主动关闭窗口（客户端取消映射、销毁或停服）。</summary>
    public void Close()
    {
        ClosingByHost = true;
        if (!_closed)
        {
            RequestClose();
        }
    }

    /// <summary><see cref="Close" /> 的兼容别名。</summary>
    public void CloseByHost() => Close();

    /// <summary>仅标记正在由宿主关闭。</summary>
    public void MarkClosingByHost() => ClosingByHost = true;

    /// <summary>更新窗口标题。</summary>
    public void SetWindowTitle(string title)
    {
        _title = title ?? string.Empty;
        if (WindowSession is { IsClosed: false } session)
        {
            session.Window.SetTitle(_title);
        }
    }

    /// <summary>按 X11 物理像素坐标与尺寸更新窗口边界。</summary>
    public void SetWindowBounds(int x, int y, int width, int height)
    {
        _boundsX = x;
        _boundsY = y;
        _boundsWidth = Math.Max(1, width);
        _boundsHeight = Math.Max(1, height);

        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState is WindowVisualState.Maximized or WindowVisualState.FullScreen)
        {
            return;
        }
        _applyingBounds = true;
        try
        {
            double scale = Scale;
            int logicalW = Math.Max(1, (int)Math.Round(_boundsWidth / scale));
            int logicalH = Math.Max(1, (int)Math.Round(_boundsHeight / scale));
            _ = session.Window.SetClientSize(logicalW, logicalH);
            ApplyPendingPosition(session);
        }
        finally
        {
            _applyingBounds = false;
        }
    }

    /// <summary>
    /// 接收 X11 服务端导出的 BGRA8888 像素缓冲, 转换为预乘 RGBA8888 缓冲(不透明窗口补齐 Alpha=0xFF,
    /// 非矩形 SHAPE 窗口在形状外部清零)并标记待提交。
    /// </summary>
    public void UpdateFramebuffer(ReadOnlySpan<byte> bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }
        int expectedBytes = checked(width * height * 4);
        if (bgraPixels.Length < expectedBytes)
        {
            return;
        }
        if (_rgbaBuffer.Length != expectedBytes)
        {
            _rgbaBuffer = new byte[expectedBytes];
        }
        _fbWidth = width;
        _fbHeight = height;

        XTopLevelSnapshot snap = Handle.Snapshot;
        bool opaque = !snap.HasAlpha;
        IReadOnlyList<XRect>? shape = snap.Shape;

        if (shape is null)
        {
            ConvertBgraToRgba(bgraPixels[..expectedBytes], _rgbaBuffer, opaque);
        }
        else
        {
            Array.Clear(_rgbaBuffer, 0, expectedBytes);
            for (int i = 0; i < shape.Count; i++)
            {
                XRect rect = shape[i].Intersect(new XRect(0, 0, width, height));
                if (rect.IsEmpty)
                {
                    continue;
                }
                for (int y = rect.Y; y < rect.Bottom; y++)
                {
                    int rowOffset = ((y * width) + rect.X) * 4;
                    int rowLen = rect.Width * 4;
                    ConvertBgraToRgba(
                        bgraPixels.Slice(rowOffset, rowLen),
                        _rgbaBuffer.AsSpan(rowOffset, rowLen),
                        opaque);
                }
            }
        }
        _frameDirty = true;
    }

    /// <summary>提交已更新的帧缓冲到 WowUI <see cref="RenderFramePipeline" /> 图像节点。</summary>
    public void PresentDamage(IReadOnlyList<XRect> damage)
    {
        _ = damage;
        if (!_frameDirty || _fbWidth <= 0 || _fbHeight <= 0 || _rgbaBuffer.Length != _fbWidth * _fbHeight * 4)
        {
            return;
        }
        _currentFrame = new DecodedImage(
            _fbWidth,
            _fbHeight,
            _rgbaBuffer,
            isPremultiplied: true,
            sourceFormat: ImageFormatKind.RawRgba8888);
        _frameDirty = false;
        FlushFrameToPipeline();
        XServerHostMetrics.Frames.Add(1);
    }

    /// <summary>发起由 X 程序拖出到本机的拖放。</summary>
    internal void BeginOutgoingDrag(XOutgoingDrag drag) =>
        FireAndForget.Run(() => RunOutgoingDragAsync(drag));

    /// <summary>取消正在准备的 X 拖出。</summary>
    internal void CancelOutgoingDrag(XOutgoingDrag drag)
    {
        if (_outgoingDrag is { } current && ReferenceEquals(current.Drag, drag))
        {
            current.Cancel.Cancel();
        }
    }

    private async Task RunOutgoingDragAsync(XOutgoingDrag drag)
    {
        if (Server is not { } server)
        {
            return;
        }
        if (_heldButtons.Count == 0 || _outgoingDrag is not null || _surfaceNode.IsNone)
        {
            server.CompleteOutgoingDrag(drag, dropped: false);
            return;
        }
        using var cancel = new CancellationTokenSource();
        using var downloads = new XServerDragDownloadScope(_host.DragDownloader);
        _outgoingDrag = (drag, cancel);
        bool dropped = false;
        try
        {
            DragDataTransfer? data = await XDragSource.BuildAsync(
                _surfaceNode,
                drag,
                downloads,
                WowUIXServerHost.NotifyUser,
                cancel.Token);
            if (data is null || cancel.IsCancellationRequested)
            {
                return;
            }
            if (_heldButtons.Count == 0)
            {
                WowUIXServerHost.NotifyUser(Core.Resources.Strings.Get("XServer_DragOutReleased"), false);
                return;
            }
            // WowUI DragDropCoordinator 仅驱动进程内拖放; 若有剪贴板文本负载则同步供用户粘贴兜底。
            if (data.TryGetData(DragDataTransfer.TextPlainFormat, out string text) && text.Length > 0)
            {
                _ = await VelaUiHost.Clipboard.SetTextAsync(text);
                dropped = true;
                downloads.HandedOff = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.LogWarning("X outgoing drag failed: {Error}", ex.Message);
        }
        finally
        {
            _outgoingDrag = null;
            server.CompleteOutgoingDrag(drag, dropped);
            ReleaseHeldButtons();
        }
    }

    // ================================================================== WowUI 组件构建与输入路由

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        NodeArena arena = ctx.Arena;
        _mountedArena = arena;

        NodeId imgNode = ctx.CreateElement(ElementTag.Image, $"XNativeWindow:{_title}");
        _surfaceNode = imgNode;
        arena.SetTabIndex(imgNode, 0);

        StyleResolver.SetInlineStyle(arena, imgNode, new StyleDeclaration
        {
            WidthLength = CssLength.Percent(100f),
            HeightLength = CssLength.Percent(100f),
            FlexGrow = 1f,
            Background = new ColorRgba(0, 0, 0, 0)
        });

        Action<RoutedEvent> onPointerMove = HandlePointerMove;
        Action<RoutedEvent> onPointerDown = HandlePointerDown;
        Action<RoutedEvent> onPointerUp = HandlePointerUp;
        Action<RoutedEvent> onPointerLeave = HandlePointerLeave;
        Action<RoutedEvent> onScroll = HandleScroll;
        Action<RoutedEvent> onKeyDown = HandleKeyDown;
        Action<RoutedEvent> onKeyUp = HandleKeyUp;
        Action<RoutedEvent> onTextInput = HandleTextInput;
        Action<RoutedEvent> onFocus = HandleFocus;
        Action<RoutedEvent> onBlur = HandleBlur;

        arena.AddEventListener(imgNode, EventKind.PointerMove, onPointerMove);
        arena.AddEventListener(imgNode, EventKind.PointerDown, onPointerDown);
        arena.AddEventListener(imgNode, EventKind.PointerUp, onPointerUp);
        arena.AddEventListener(imgNode, EventKind.PointerLeave, onPointerLeave);
        arena.AddEventListener(imgNode, EventKind.Scroll, onScroll);
        arena.AddEventListener(imgNode, EventKind.KeyDown, onKeyDown);
        arena.AddEventListener(imgNode, EventKind.KeyUp, onKeyUp);
        arena.AddEventListener(imgNode, EventKind.TextInput, onTextInput);
        arena.AddEventListener(imgNode, EventKind.Focus, onFocus);
        arena.AddEventListener(imgNode, EventKind.Blur, onBlur);

        _dropTargetHandle = XDropTarget.Attach(
            arena,
            imgNode,
            Handle,
            () => Server,
            ToPixels,
            _host.DropUploader,
            WowUIXServerHost.NotifyUser);

        disposables.Add(new ActionDisposable(() =>
        {
            _dropTargetHandle?.Dispose();
            _dropTargetHandle = null;
            if (arena.IsAlive(imgNode))
            {
                arena.RemoveEventListener(imgNode, EventKind.PointerMove, onPointerMove);
                arena.RemoveEventListener(imgNode, EventKind.PointerDown, onPointerDown);
                arena.RemoveEventListener(imgNode, EventKind.PointerUp, onPointerUp);
                arena.RemoveEventListener(imgNode, EventKind.PointerLeave, onPointerLeave);
                arena.RemoveEventListener(imgNode, EventKind.Scroll, onScroll);
                arena.RemoveEventListener(imgNode, EventKind.KeyDown, onKeyDown);
                arena.RemoveEventListener(imgNode, EventKind.KeyUp, onKeyUp);
                arena.RemoveEventListener(imgNode, EventKind.TextInput, onTextInput);
                arena.RemoveEventListener(imgNode, EventKind.Focus, onFocus);
                arena.RemoveEventListener(imgNode, EventKind.Blur, onBlur);
            }
            if (WindowSession is { Pipeline: { } pipe })
            {
                pipe.ClearNodeImage(imgNode);
            }
            _surfaceNode = NodeId.None;
            _mountedArena = null;
        }));

        FlushFrameToPipeline();
        return imgNode;
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        // X11 帧缓冲表面无需额外 Arc 样式表。
    }

    private void FlushFrameToPipeline()
    {
        if (_currentFrame is not { } image
            || _surfaceNode.IsNone
            || WindowSession is not { IsClosed: false, Pipeline: { } pipeline }
            || _mountedArena is null
            || !_mountedArena.IsAlive(_surfaceNode))
        {
            return;
        }
        pipeline.SetNodeImage(_surfaceNode, _imageKey, image, ImageFit.Fill, ImageSampling.Nearest);
    }

    private void AttachSessionHooks(WowUIDesktopSession? session)
    {
        if (ReferenceEquals(_hookedSession, session))
        {
            return;
        }
        if (_hookedSession is not null)
        {
            _hookedSession.Closing -= OnSessionClosing;
            _hookedSession.Window.Resized -= OnWindowResized;
            _hookedSession.Window.Destroying -= HandleClosedCleanup;
        }
        _hookedSession = session;
        if (_hookedSession is not null)
        {
            _hookedSession.Closing += OnSessionClosing;
            _hookedSession.Window.Resized += OnWindowResized;
            _hookedSession.Window.Destroying += HandleClosedCleanup;
        }
    }

    private void ApplyInitialWindowState(WowUIDesktopSession session, XTopLevelSnapshot snap)
    {
        if (IsScreen)
        {
            if (_host.ScreenFullscreen)
            {
                session.Window.Maximize();
            }
            return;
        }
        if (snap.OverrideRedirect)
        {
            return;
        }
        if ((snap.States & XWindowStates.Hidden) != 0)
        {
            session.Window.Minimize();
        }
        else if ((snap.States & XWindowStates.Maximized) == XWindowStates.Maximized
                 || (snap.States & XWindowStates.Fullscreen) != 0)
        {
            session.Window.Maximize();
        }
    }

    private void ApplyPendingPosition(WowUIDesktopSession session)
    {
        if (IsScreen)
        {
            return;
        }
        (int ox, int oy) = _host.RootOrigin;
        XTopLevelSnapshot snap = Handle.Snapshot;
        int targetX = _boundsX + snap.BorderWidth + ox;
        int targetY = _boundsY + snap.BorderWidth + oy;
        _ = MainWindowPlacement.TryRestorePosition(session.Window, new WindowPoint(targetX, targetY));
    }

    private void OnWindowResized(int physicalWidth, int physicalHeight, float scaleFactor)
    {
        _ = scaleFactor;
        if (_applyingBounds || Server is not { } server)
        {
            return;
        }
        if (WindowSession is { Window.IsMinimized: true })
        {
            return;
        }
        int width = Math.Clamp(physicalWidth, 1, X11ServerOptions.MaxScreenSize);
        int height = Math.Clamp(physicalHeight, 1, X11ServerOptions.MaxScreenSize);
        XTopLevelSnapshot snap = Handle.Snapshot;
        if (width != snap.Width || height != snap.Height)
        {
            server.ResizeTopLevel(Handle, width, height);
        }
    }

    private void OnSessionClosing(WindowClosingEventArgs args)
    {
        if (ClosingByHost || args.Reason == WindowCloseReason.ApplicationShutdown)
        {
            if (TaskbarGroup is not null && WindowSession is { Window.NativeWindowHandle: not 0 } session)
            {
                _host.GroupWindow(session.Window.NativeWindowHandle, null);
                TaskbarGroup = null;
            }
            return;
        }
        if (args.Reason == WindowCloseReason.User)
        {
            args.Cancel = true;
            if (IsScreen)
            {
                FireAndForget.Run(() => _host.CloseScreenAsync(Handle, WindowSession));
            }
            else if (!Handle.Snapshot.OverrideRedirect)
            {
                Server?.CloseTopLevel(Handle);
            }
        }
    }

    private void HandleClosedCleanup()
    {
        if (_closed)
        {
            return;
        }
        if (!ClosingByHost && WindowSession is { IsClosed: false })
        {
            return;
        }
        _closed = true;
        _outgoingDrag?.Cancel.Cancel();
        ReleaseHeldKeys();
        ReleaseHeldButtons();
        AttachSessionHooks(null);
        _host.OnWindowClosed(Handle, this);
    }

    private void HandlePointerMove(RoutedEvent evt)
    {
        (int x, int y) = ToPixels(evt.PointerX, evt.PointerY);
        _lastPointer = (x, y);
        Server?.InjectPointerMotion(Handle, x, y);
    }

    private void HandlePointerDown(RoutedEvent evt)
    {
        int button = XInputMap.Button(evt.PointerButton);
        if (button == 0)
        {
            return;
        }
        _host.OnWindowActivated(Handle);
        if (WindowSession is { Context.Focus: { } focus } && !_surfaceNode.IsNone)
        {
            focus.Focus(_surfaceNode);
        }
        _heldButtons.Add(button);
        (int x, int y) = ToPixels(evt.PointerX, evt.PointerY);
        _lastPointer = (x, y);
        Server?.InjectPointerButton(Handle, x, y, button, pressed: true);
        evt.StopPropagation();
    }

    private void HandlePointerUp(RoutedEvent evt)
    {
        int button = XInputMap.Button(evt.PointerButton);
        if (button == 0)
        {
            return;
        }
        evt.StopPropagation();
        if (!_heldButtons.Remove(button))
        {
            return;
        }
        (int x, int y) = ToPixels(evt.PointerX, evt.PointerY);
        _lastPointer = (x, y);
        Server?.InjectPointerButton(Handle, x, y, button, pressed: false);
    }

    private void HandlePointerLeave(RoutedEvent evt)
    {
        if (_heldButtons.Count == 0)
        {
            Server?.InjectPointerLeave();
        }
    }

    private void HandleScroll(RoutedEvent evt)
    {
        if (Server is not { } server)
        {
            return;
        }
        (int x, int y) = ToPixels(evt.PointerX, evt.PointerY);
        double dx = Math.Clamp(-evt.DeltaX / PixelsPerWheelNotch, -10000.0, 10000.0);
        double dy = Math.Clamp(-evt.DeltaY / PixelsPerWheelNotch, -10000.0, 10000.0);
        if (double.IsFinite(dx) && double.IsFinite(dy) && (dx != 0.0 || dy != 0.0))
        {
            server.InjectScroll(Handle, x, y, dx, dy);
        }
        evt.StopPropagation();
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        _keyTextPending = false;
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(evt.KeyCode);
        if (key == TerminalKey.ImeProcessed)
        {
            return;
        }
        byte keycode = XInputMap.Keycode(key);
        if (keycode == 0)
        {
            return;
        }
        if (key == TerminalKey.F4 && evt.Modifiers == KeyModifiers.Alt)
        {
            return;
        }
        if (IsSyntheticAltGrControl(key))
        {
            evt.StopPropagation();
            return;
        }
        bool repeat = !_heldKeys.Add(keycode);
        if (!repeat)
        {
            _host.RefreshKeyboardLayoutOnKey();
        }
        if (CommandKeyUpMayBeLost
            && (evt.Modifiers & KeyModifiers.Meta) != 0
            && keycode is not (XKeycodes.SuperLeft or XKeycodes.SuperRight))
        {
            if (repeat && _pressedWithCommand.Contains(keycode))
            {
                Server?.InjectKey(keycode, pressed: false);
                repeat = false;
            }
            _pressedWithCommand.Add(keycode);
        }
        Server?.InjectKey(keycode, pressed: true, repeat);
        _keyTextPending = !key.IsModifierKey() && key is not (TerminalKey.CapsLock or TerminalKey.NumLock or TerminalKey.Scroll);
        evt.StopPropagation();
    }

    private void HandleKeyUp(RoutedEvent evt)
    {
        _keyTextPending = false;
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(evt.KeyCode);
        byte keycode = XInputMap.Keycode(key);
        if (keycode == 0)
        {
            return;
        }
        _pressedWithCommand.Remove(keycode);
        if (_heldKeys.Remove(keycode))
        {
            Server?.InjectKey(keycode, pressed: false);
            evt.StopPropagation();
        }
        if (keycode is XKeycodes.SuperLeft or XKeycodes.SuperRight && _pressedWithCommand.Count != 0)
        {
            foreach (byte held in _pressedWithCommand)
            {
                if (_heldKeys.Remove(held))
                {
                    Server?.InjectKey(held, pressed: false);
                }
            }
            _pressedWithCommand.Clear();
        }
    }

    private void HandleTextInput(RoutedEvent evt)
    {
        if (_keyTextPending)
        {
            evt.StopPropagation();
            return;
        }
        if (!_host.UsesHostInputMethod || string.IsNullOrEmpty(evt.Text) || Server is not { } server)
        {
            return;
        }
        string text = evt.Text;
        int at = 0;
        while (at < text.Length)
        {
            int length = Math.Min(X11Server.MaxInjectedTextLength, text.Length - at);
            if (length < text.Length - at && char.IsHighSurrogate(text[at + length - 1]))
            {
                length--;
            }
            server.InjectText(text.Substring(at, length));
            at += length;
        }
        evt.StopPropagation();
    }

    private void HandleFocus(RoutedEvent evt)
    {
        _ = evt;
        _host.OnWindowActivated(Handle);
    }

    private void HandleBlur(RoutedEvent evt)
    {
        _ = evt;
        ReleaseHeldKeys();
        ReleaseHeldButtons();
        _host.OnWindowDeactivated(Handle);
    }

    private bool IsSyntheticAltGrControl(TerminalKey key)
    {
        if (!OperatingSystem.IsWindows() || !_host.HasAltGr)
        {
            return false;
        }
        if (key is TerminalKey.LeftCtrl or TerminalKey.Control)
        {
            _controlLeftDownAt = Environment.TickCount64;
            return _heldKeys.Contains(XKeycodes.AltRight);
        }
        if (key == TerminalKey.RightAlt
            && _heldKeys.Contains(XKeycodes.ControlLeft)
            && Environment.TickCount64 - _controlLeftDownAt < 50)
        {
            _heldKeys.Remove(XKeycodes.ControlLeft);
            Server?.InjectKey(XKeycodes.ControlLeft, pressed: false);
        }
        return false;
    }

    private void ReleaseHeldKeys()
    {
        if (_heldKeys.Count > 0 && Server is { } server)
        {
            foreach (byte key in _heldKeys)
            {
                server.InjectKey(key, pressed: false);
            }
        }
        _heldKeys.Clear();
        _pressedWithCommand.Clear();
    }

    internal void ReleaseHeldButtons()
    {
        if (_heldButtons.Count == 0)
        {
            return;
        }
        int[] held = [.. _heldButtons];
        _heldButtons.Clear();
        foreach (int button in held)
        {
            Server?.InjectPointerButton(Handle, _lastPointer.X, _lastPointer.Y, button, pressed: false);
        }
    }

    private (int X, int Y) ToPixels(float logicalX, float logicalY)
    {
        double scale = Scale;
        return (ClampCoordinate(Math.Floor(logicalX * scale)), ClampCoordinate(Math.Floor(logicalY * scale)));
    }

    private static int ClampCoordinate(double value) => (int)Math.Clamp(value, short.MinValue, short.MaxValue);

    private static void ConvertBgraToRgba(ReadOnlySpan<byte> bgra, Span<byte> rgba, bool opaque)
    {
        int len = Math.Min(bgra.Length, rgba.Length) & ~3;
        for (int i = 0; i < len; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = opaque ? (byte)0xFF : bgra[i + 3];
        }
    }
}
