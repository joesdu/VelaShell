using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 记录每帧 <see cref="DisplayList" /> 完整命令（含嵌套 <see cref="NodeBoundaryFlags.RepaintBoundary" /> 图层）的渲染测试后端。
/// </summary>
internal sealed class RecordingRenderBackend : IRenderBackend
{
    public DisplayList LastFrame { get; } = new();
    public int SubmittedFrames { get; private set; }

    public string BackendName => "RecordingHeadless";
    public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;

    public void SubmitFrame(DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor)
    {
        SubmittedFrames++;
        LastFrame.CopyFrom(displayList);
    }

    public GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);

    public void Dispose() { }
}

/// <summary>展开变换与 RepaintBoundary 图层后的世界坐标绘制指令快照。</summary>
internal readonly record struct RecordedDrawCommand(
    DisplayListCommandKind Kind,
    LayoutRect WorldRect,
    uint ColorRgba,
    float Opacity,
    float StrokeWidth,
    string? Text,
    TextParagraphStyle? TextStyle,
    VectorPathLayer VectorPath);

/// <summary>
/// WowUI 渲染回归测试宿主：驱动真实 <see cref="RenderFramePipeline" /> 并提供展开后的 <see cref="RecordedDrawCommand" /> 检查工具。
/// </summary>
internal sealed class RenderTestHost : IDisposable
{
    public NodeArena Arena { get; }
    public NodeId RootNode { get; }
    public ReactiveScheduler Scheduler { get; }
    public FlexLayoutEngine Layout { get; }
    public FocusManager Focus { get; }
    public UiDispatcher Dispatcher { get; }
    public InMemoryClipboard Clipboard { get; }
    public InMemoryImeBridge Ime { get; }
    public RecordingRenderBackend Backend { get; }
    public RenderFramePipeline Pipeline { get; }
    public VelaTerminalControl Control { get; }

    public float Width { get; }
    public float Height { get; }
    public float Scale { get; }

    private RenderTestHost(VelaTerminalControl control, float width, float height, float scale)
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
        Backend = new RecordingRenderBackend();
        Pipeline = new RenderFramePipeline(Arena, Scheduler, Layout, Backend);

        RootNode = Arena.CreateNode(ElementTag.Root, "RenderTestRoot");
        ref NodeLayoutSpec spec = ref Arena.GetLayoutSpec(RootNode);
        spec.HasExplicitWidth = true;
        spec.Width = width;
        spec.HasExplicitHeight = true;
        spec.Height = height;

        Control = control;
        Control.Mount(Arena, RootNode);
        Control.AttachPipeline(Pipeline, Dispatcher, Clipboard, Ime, Focus, () => Scale);
        RenderFrame();
    }

    public static RenderTestHost Create(
        VelaTerminalControl? control = null,
        float width = 640f,
        float height = 360f,
        float scale = 1f) =>
        new(control ?? new VelaTerminalControl(), width, height, scale);

    public IReadOnlyList<RecordedDrawCommand> RenderFrame()
    {
        Dispatcher.DrainPending();
        Pipeline.TickFrame(RootNode, Width, Height, Scale);
        Dispatcher.DrainPending();
        if (Pipeline.NeedsFrame(RootNode, Width, Height, Scale))
        {
            Pipeline.TickFrame(RootNode, Width, Height, Scale);
        }
        return FlattenVisibleCommands(Backend.LastFrame);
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

    public void DragCells((int Row, int Col) from, (int Row, int Col) to, KeyModifiers modifiers = KeyModifiers.None)
    {
        (float fx, float fy) = CellPoint(from.Row, from.Col);
        (float tx, float ty) = CellPoint(to.Row, to.Col);
        Arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, Control.RootNode) { PointerX = fx, PointerY = fy, PointerButton = 0, Modifiers = modifiers, ClickCount = 1 });
        Arena.DispatchEvent(new RoutedEvent(EventKind.PointerMove, Control.RootNode) { PointerX = tx, PointerY = ty, Modifiers = modifiers });
        Arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, Control.RootNode) { PointerX = tx, PointerY = ty, PointerButton = 0, Modifiers = modifiers });
        Dispatcher.DrainPending();
    }

    /// <summary>
    /// 查出覆盖单元格 (<paramref name="row" />, <paramref name="col" />) 中心点的最顶层 <see cref="DisplayListCommandKind.DrawRect" /> 背景色。
    /// </summary>
    public uint CellBackgroundAt(IReadOnlyList<RecordedDrawCommand> commands, int row, int col)
    {
        float cx = (float)(Control.ContentPadding + Control.GutterForTest.TotalWidth + (col + 0.5) * Control.CellWidthForTest);
        float cy = (float)(Control.ContentPadding + (row + 0.5) * Control.CellHeightForTest);
        uint color = 0u;
        for (int i = 0; i < commands.Count; i++)
        {
            RecordedDrawCommand cmd = commands[i];
            if (cmd.Kind == DisplayListCommandKind.DrawRect
                && cmd.WorldRect.Contains(cx, cy)
                && (cmd.ColorRgba >> 24) != 0)
            {
                color = cmd.ColorRgba;
            }
        }
        return color;
    }

    /// <summary>展开所有嵌套 <c>DrawLayer</c> 与平移/透明度栈，返回可见绘制指令序列。</summary>
    public static List<RecordedDrawCommand> FlattenVisibleCommands(DisplayList root)
    {
        var result = new List<RecordedDrawCommand>(root.CommandCount * 2);
        FlattenInto(root, root, 0f, 0f, 1f, result);
        return result;
    }

    private static void FlattenInto(
        DisplayList rootRegistry,
        DisplayList current,
        float baseX,
        float baseY,
        float baseOpacity,
        List<RecordedDrawCommand> sink)
    {
        var transforms = new Stack<(float Tx, float Ty)>();
        var opacities = new Stack<float>();
        float tx = baseX;
        float ty = baseY;
        float opacity = baseOpacity;

        IReadOnlyList<DisplayListCommand> commands = current.Commands;
        for (int i = 0; i < commands.Count; i++)
        {
            DisplayListCommand cmd = commands[i];
            switch (cmd.Kind)
            {
                case DisplayListCommandKind.PushTransform:
                case DisplayListCommandKind.PushTransformMatrix:
                    transforms.Push((tx, ty));
                    tx += cmd.Transform.M31;
                    ty += cmd.Transform.M32;
                    break;

                case DisplayListCommandKind.PopTransform:
                    if (transforms.Count > 0)
                    {
                        (tx, ty) = transforms.Pop();
                    }
                    break;

                case DisplayListCommandKind.PushSaveLayer:
                    opacities.Push(opacity);
                    opacity *= cmd.Opacity;
                    break;

                case DisplayListCommandKind.PopSaveLayer:
                    if (opacities.Count > 0)
                    {
                        opacity = opacities.Pop();
                    }
                    break;

                case DisplayListCommandKind.DrawLayer:
                    if (opacity * cmd.Opacity > 0.001f && rootRegistry.TryGetLayer(cmd.LayerId, out DisplayList? layer) && layer is not null)
                    {
                        FlattenInto(rootRegistry, layer, tx + cmd.Rect.X, ty + cmd.Rect.Y, opacity * cmd.Opacity, sink);
                    }
                    break;

                case DisplayListCommandKind.DrawRect:
                case DisplayListCommandKind.DrawRRect:
                case DisplayListCommandKind.DrawBorderRRect:
                case DisplayListCommandKind.DrawText:
                case DisplayListCommandKind.DrawPath:
                    if (opacity * cmd.Opacity > 0.001f)
                    {
                        var worldRect = new LayoutRect(cmd.Rect.X + tx, cmd.Rect.Y + ty, cmd.Rect.Width, cmd.Rect.Height);
                        sink.Add(new RecordedDrawCommand(
                            cmd.Kind,
                            worldRect,
                            cmd.ColorRgba,
                            opacity * cmd.Opacity,
                            cmd.StrokeWidth,
                            cmd.Text,
                            cmd.TextStyle,
                            cmd.VectorPath));
                    }
                    break;
            }
        }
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
