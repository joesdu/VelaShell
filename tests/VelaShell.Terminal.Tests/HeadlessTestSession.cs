using System.Text;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 基于 WowUI 无头管线（<see cref="NodeArena" /> + <see cref="FlexLayoutEngine" /> +
/// <see cref="RenderFramePipeline" /> + <see cref="HeadlessRenderBackend" />）的终端测试宿主。
/// 每个测试隔离独立实例，无进程级单例竞态，且覆盖真实的节点挂载、布局、帧管线、焦点、剪贴板与 IME 链路。
/// </summary>
internal sealed class TerminalTestHost : IDisposable
{
    public NodeArena Arena { get; }
    public NodeId RootNode { get; }
    public ReactiveScheduler Scheduler { get; }
    public FlexLayoutEngine Layout { get; }
    public FocusManager Focus { get; }
    public UiDispatcher Dispatcher { get; }
    public InMemoryClipboard Clipboard { get; }
    public InMemoryImeBridge Ime { get; }
    public HeadlessRenderBackend Backend { get; }
    public RenderFramePipeline Pipeline { get; }
    public VelaTerminalControl Control { get; }

    public float Width { get; private set; }
    public float Height { get; private set; }
    public float Scale { get; set; }

    private TerminalTestHost(VelaTerminalControl control, float width, float height, float scale)
    {
        Width = width;
        Height = height;
        Scale = scale;

        Arena = new NodeArena();
        Scheduler = new ReactiveScheduler();
        Layout = new FlexLayoutEngine();
        Focus = new FocusManager(Arena);
        Dispatcher = new UiDispatcher();
        Clipboard = new InMemoryClipboard();
        Ime = new InMemoryImeBridge();
        Backend = new HeadlessRenderBackend();
        Pipeline = new RenderFramePipeline(Arena, Scheduler, Layout, Backend);

        RootNode = Arena.CreateNode(ElementTag.Root, "TestRoot");
        ref NodeLayoutSpec rootSpec = ref Arena.GetLayoutSpec(RootNode);
        rootSpec.HasExplicitWidth = true;
        rootSpec.Width = width;
        rootSpec.HasExplicitHeight = true;
        rootSpec.Height = height;

        Control = control;
        Control.Mount(Arena, RootNode);
        Control.AttachPipeline(Pipeline, Dispatcher, Clipboard, Ime, Focus, () => Scale);
        RenderFrame();
    }

    public static TerminalTestHost Create(
        VelaTerminalControl? control = null,
        float width = 640f,
        float height = 360f,
        float scale = 1f) =>
        new(control ?? new VelaTerminalControl(), width, height, scale);

    /// <summary>排空调度队列并推进一次渲染帧（若布局发生变化则再收敛一帧）。</summary>
    public FrameMetrics RenderFrame()
    {
        Dispatcher.DrainPending();
        FrameMetrics metrics = Pipeline.TickFrame(RootNode, Width, Height, Scale);
        Dispatcher.DrainPending();
        if (Pipeline.NeedsFrame(RootNode, Width, Height, Scale))
        {
            metrics = Pipeline.TickFrame(RootNode, Width, Height, Scale);
        }
        return metrics;
    }

    /// <summary>强制单次渲染帧（不自动二次收敛，便于精确断言单帧计数）。</summary>
    public FrameMetrics TickSingleFrame()
    {
        Dispatcher.DrainPending();
        return Pipeline.TickFrame(RootNode, Width, Height, Scale);
    }

    public void Resize(float width, float height)
    {
        Width = width;
        Height = height;
        ref NodeLayoutSpec rootSpec = ref Arena.GetLayoutSpec(RootNode);
        rootSpec.Width = width;
        rootSpec.Height = height;
        Arena.MarkDirty(RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
        Control.SetSize(width, height);
        RenderFrame();
    }

    public void FeedText(string text)
    {
        Control.Feed(Encoding.UTF8.GetBytes(text));
        RenderFrame();
    }

    public (float X, float Y) CellPoint(int row, int col) =>
        (
            (float)(Control.ContentPadding + Control.GutterForTest.TotalWidth + (col * Control.CellWidthForTest) + 1),
            (float)(Control.ContentPadding + (row * Control.CellHeightForTest) + 1)
        );

    public RoutedEvent PointerDown(float x, float y, int button = 0, KeyModifiers modifiers = KeyModifiers.None, int clickCount = 1)
    {
        NodeId target = ResolveTarget(x, y);
        var evt = new RoutedEvent(EventKind.PointerDown, target)
        {
            PointerX = x,
            PointerY = y,
            PointerButton = button,
            Modifiers = modifiers,
            ClickCount = clickCount,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public RoutedEvent PointerMove(float x, float y, KeyModifiers modifiers = KeyModifiers.None)
    {
        NodeId target = ResolveTarget(x, y);
        var evt = new RoutedEvent(EventKind.PointerMove, target)
        {
            PointerX = x,
            PointerY = y,
            Modifiers = modifiers,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public RoutedEvent PointerUp(float x, float y, int button = 0, KeyModifiers modifiers = KeyModifiers.None)
    {
        NodeId target = ResolveTarget(x, y);
        var evt = new RoutedEvent(EventKind.PointerUp, target)
        {
            PointerX = x,
            PointerY = y,
            PointerButton = button,
            Modifiers = modifiers,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public void PointerLeave()
    {
        var evt = new RoutedEvent(EventKind.PointerLeave, Control.RootNode, bubbles: false, cancelable: false);
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
    }

    public void Click(float x, float y, int button = 0, KeyModifiers modifiers = KeyModifiers.None)
    {
        PointerDown(x, y, button, modifiers);
        PointerUp(x, y, button, modifiers);
    }

    public void Drag(float fromX, float fromY, float toX, float toY, KeyModifiers modifiers = KeyModifiers.None)
    {
        PointerDown(fromX, fromY, 0, modifiers);
        PointerMove(toX, toY, modifiers);
        PointerUp(toX, toY, 0, modifiers);
    }

    public void DragCells((int Row, int Col) from, (int Row, int Col) to, KeyModifiers modifiers = KeyModifiers.None)
    {
        (float fx, float fy) = CellPoint(from.Row, from.Col);
        (float tx, float ty) = CellPoint(to.Row, to.Col);
        Drag(fx, fy, tx, ty, modifiers);
    }

    /// <summary>向终端派发滚轮事件：<paramref name="notchesUp" /> &gt; 0 表示向上滚。</summary>
    public RoutedEvent Wheel(float x, float y, double notchesUp, KeyModifiers modifiers = KeyModifiers.None)
    {
        NodeId target = ResolveTarget(x, y);
        var evt = new RoutedEvent(EventKind.Scroll, target)
        {
            PointerX = x,
            PointerY = y,
            DeltaY = (float)(-notchesUp * VelaTerminalControl.PixelsPerWheelNotch),
            Modifiers = modifiers,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public RoutedEvent KeyDown(TerminalKey key, KeyModifiers modifiers = KeyModifiers.None, string? text = null)
    {
        var evt = new RoutedEvent(EventKind.KeyDown, Control.RootNode)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers,
            Text = text,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public RoutedEvent KeyUp(TerminalKey key, KeyModifiers modifiers = KeyModifiers.None)
    {
        var evt = new RoutedEvent(EventKind.KeyUp, Control.RootNode)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    public RoutedEvent TextInput(string text)
    {
        var evt = new RoutedEvent(EventKind.TextInput, Control.RootNode)
        {
            Text = text,
            IsIncrementalTextInput = true,
        };
        Arena.DispatchEvent(evt);
        Dispatcher.DrainPending();
        return evt;
    }

    private NodeId ResolveTarget(float x, float y)
    {
        NodeId captured = Arena.GetPointerCapture(0);
        if (!captured.IsNone)
        {
            return captured;
        }
        NodeId hit = Layout.HitTest(Arena, RootNode, x, y);
        return !hit.IsNone && Arena.IsAlive(hit) ? hit : Control.RootNode;
    }

    public void Dispose()
    {
        if (!Control.RootNode.IsNone && Arena.IsAlive(Control.RootNode))
        {
            Control.Unmount(Arena);
        }
        Control.Dispose();
        Backend.Dispose();
    }
}
