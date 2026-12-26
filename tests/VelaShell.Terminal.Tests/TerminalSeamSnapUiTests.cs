using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// issue #245「终端能看出方块」的端到端回归：验证 125% 缩放下相邻格子严丝合缝、每条边落在整数设备像素上。
/// </summary>
[TestClass]
[TestCategory("DevicePixelSnap")]
public class TerminalSeamSnapUiTests
{
    private const double FractionalScale = 1.25;
    private const double Padding = 5;

    private static TerminalTestHost RenderedHost(double scale)
    {
        var control = new VelaTerminalControl { ContentPadding = Padding, RenderScalingOverrideForTest = scale };
        TerminalTestHost host = TerminalTestHost.Create(control, 640f, 400f, (float)scale);
        host.FeedText("\u001b[7mPID USER  PRI NI VIRT\u001b[0m\r\nrow2\r\nrow3\r\nrow4");
        return host;
    }

    private static void AssertOnDevicePixel(double dip, double origin, double scale, string what)
    {
        double device = (origin + dip) * scale;
        Assert.AreEqual(Math.Round(device), device, 1e-4, $"{what} 落在设备像素 {device}，不是整数边界。");
    }

    [TestMethod]
    public void FractionalScaling_AdjacentCellBackgrounds_LeaveNoSeam()
    {
        using TerminalTestHost host = RenderedHost(FractionalScale);
        VelaTerminalControl control = host.Control;
        double originX = Padding + control.GutterForTest.TotalWidth;
        double originY = Padding;
        Assert.IsGreaterThan(0, control.CellWidthForTest);
        Assert.IsGreaterThan(0, control.CellHeightForTest);

        float previousRight = float.NaN;
        for (int col = 0; col < Math.Min(40, control.Columns); col++)
        {
            LayoutRect cell = control.CellRectForTest(col, 0);
            if (!float.IsNaN(previousRight))
            {
                Assert.AreEqual(previousRight, cell.X, 1e-4f, $"第 {col} 列与前一列之间出现缝隙/重叠。");
            }
            AssertOnDevicePixel(cell.X, originX, FractionalScale, $"第 {col} 列左边");
            AssertOnDevicePixel(cell.Right, originX, FractionalScale, $"第 {col} 列右边");
            Assert.IsGreaterThan(0f, cell.Width, $"第 {col} 列被吸附成零宽。");
            previousRight = cell.Right;
        }

        float previousBottom = float.NaN;
        for (int row = 0; row < Math.Min(20, control.Rows); row++)
        {
            LayoutRect cell = control.CellRectForTest(0, row);
            if (!float.IsNaN(previousBottom))
            {
                Assert.AreEqual(previousBottom, cell.Y, 1e-4f, $"第 {row} 行与前一行之间出现缝隙/重叠。");
            }
            AssertOnDevicePixel(cell.Y, originY, FractionalScale, $"第 {row} 行上边");
            AssertOnDevicePixel(cell.Bottom, originY, FractionalScale, $"第 {row} 行下边");
            Assert.IsGreaterThan(0f, cell.Height, $"第 {row} 行被吸附成零高。");
            previousBottom = cell.Bottom;
        }
    }

    [TestMethod]
    public void FractionalScaling_WideCell_StillTilesWithItsNeighbour()
    {
        using TerminalTestHost host = RenderedHost(FractionalScale);
        VelaTerminalControl control = host.Control;
        LayoutRect wide = control.CellRectForTest(0, 0, 2);
        LayoutRect next = control.CellRectForTest(2, 0);
        Assert.AreEqual(wide.Right, next.X, 1e-4f, "双宽格子的右边必须与第 3 列的左边重合。");
        Assert.AreEqual(control.CellRectForTest(0, 0).X, wide.X, 1e-4f, "双宽格子的左边应与单宽时一致。");
    }

    [TestMethod]
    public void FractionalScaling_ActuallyMovesSomeEdges()
    {
        using TerminalTestHost host = RenderedHost(FractionalScale);
        VelaTerminalControl control = host.Control;
        bool moved = false;
        for (int col = 0; col < Math.Min(16, control.Columns) && !moved; col++)
        {
            LayoutRect snapped = control.CellRectForTest(col, 0);
            moved = Math.Abs(snapped.X - (col * control.CellWidthForTest)) > 1e-4;
        }
        Assert.IsTrue(moved, "125% 缩放下应当有格子边界被吸附挪动。");
    }

    [TestMethod]
    public void IntegerScaling_IntegerCellWidth_LeavesCellRectsUntouched()
    {
        // 无头估算器下 FontSize=10 对应 6.0 DIP 整数格宽，100% 缩放时四边已在整数设备像素上无需移动。
        var control = new VelaTerminalControl { ContentPadding = Padding, FontSize = 10, RenderScalingOverrideForTest = 1.0 };
        using TerminalTestHost host = TerminalTestHost.Create(control, 640f, 400f, 1.0f);
        Assert.AreEqual(6.0, control.CellWidthForTest, 1e-6);
        for (int col = 0; col < Math.Min(16, control.Columns); col++)
        {
            LayoutRect cell = control.CellRectForTest(col, 2);
            Assert.AreEqual((float)(col * control.CellWidthForTest), cell.X, 1e-5f);
            Assert.AreEqual((float)(2 * control.CellHeightForTest), cell.Y, 1e-5f);
            Assert.AreEqual((float)control.CellWidthForTest, cell.Width, 1e-5f);
            Assert.AreEqual((float)control.CellHeightForTest, cell.Height, 1e-5f);
        }
    }

    [TestMethod]
    public void IntegerScaling_FractionalCellWidth_StillTilesSeamlesslyWithoutDrift()
    {
        using TerminalTestHost host = RenderedHost(1.0);
        VelaTerminalControl control = host.Control;
        double originX = Padding + control.GutterForTest.TotalWidth;

        float previousRight = float.NaN;
        for (int col = 0; col < Math.Min(64, control.Columns); col++)
        {
            LayoutRect cell = control.CellRectForTest(col, 2);
            if (!float.IsNaN(previousRight))
            {
                Assert.AreEqual(previousRight, cell.X, 1e-4f, $"第 {col} 列与前一列之间出现缝隙/重叠。");
            }
            AssertOnDevicePixel(cell.X, originX, 1.0, $"第 {col} 列左边");
            AssertOnDevicePixel(cell.Right, originX, 1.0, $"第 {col} 列右边");
            Assert.AreEqual(col * control.CellWidthForTest, cell.X, 0.5001, $"第 {col} 列光标/格子位置不得相对真实字宽累计漂移。");
            previousRight = cell.Right;
        }
    }

    [TestMethod]
    public void FractionalFontAdvance_PreservesSubpixelCellWidth_AndRefreshesWhenNativeMeasurerBecomesReady()
    {
        const double Cascadia14Advance = 14.0 * 1200.0 / 2048.0; // 8.203125 DIP
        var measurer = new SwitchableNativeMeasurer(Cascadia14Advance);
        var control = new VelaTerminalControl
        {
            ContentPadding = 0,
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
        };

        var arena = new NodeArena();
        var scheduler = new WowUI.Reactive.ReactiveScheduler();
        var layout = new WowUI.Layout.FlexLayoutEngine { TextMeasurer = measurer };
        var backend = new HeadlessMeasurerBackend(measurer);
        var pipeline = new WowUI.Rendering.Abstractions.RenderFramePipeline(arena, scheduler, layout, backend);
        NodeId root = arena.CreateNode(ElementTag.Root, "Root");
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(root);
        spec.HasExplicitWidth = true;
        spec.Width = 1280f;
        spec.HasExplicitHeight = true;
        spec.Height = 400f;

        try
        {
            control.Mount(arena, root);
            control.AttachPipeline(pipeline, scalingProvider: () => 1.0);
            pipeline.TickFrame(root, 1280f, 400f, 1.0f);
            Assert.AreEqual(8.4, control.CellWidthForTest, 1e-3, "原生字体就绪前使用估算步进。");

            // 模拟 GPU 线程稍后完成字体上下文初始化。
            measurer.IsNativeBacked = true;
            control.InvalidateTerminal();
            pipeline.TickFrame(root, 1280f, 400f, 1.0f);

            Assert.AreEqual(Cascadia14Advance, control.CellWidthForTest, 1e-4, "不得对浮点字宽做 Math.Round 截断。");
            Assert.Contains("Consolas", measurer.LastProbeFontFamily ?? string.Empty, "测宽请求应携带完整字体回退链以与绘制一致。");

            // 验证第 120 列的光标坐标与真实文本总宽（120 * 8.203125 = 984.375）对齐在半像素内。
            LayoutRect col120 = control.CellRectForTest(120, 0);
            Assert.AreEqual(120 * Cascadia14Advance, col120.X, 0.51, "120 列长命令行行尾光标不得左漂进入文字中间。");
        }
        finally
        {
            if (!control.RootNode.IsNone && arena.IsAlive(control.RootNode))
            {
                control.Unmount(arena);
            }
            control.Dispose();
        }
    }

    private sealed class SwitchableNativeMeasurer(double nativeCharAdvance) : WowUI.Layout.ITextMeasurer
    {
        public bool IsNativeBacked { get; set; }
        public string? LastProbeFontFamily { get; private set; }

        public WowUI.Layout.TextMetrics Measure(in WowUI.Layout.TextMeasureRequest request)
        {
            int len = request.Text?.Length ?? 0;
            if (len >= 64)
            {
                LastProbeFontFamily = request.FontFamily;
            }
            double advance = IsNativeBacked ? nativeCharAdvance : request.FontSize * 0.6;
            float width = (float)(len * advance);
            return new WowUI.Layout.TextMetrics(width, request.FontSize * 1.2f, request.FontSize * 0.9f, 1, width, width);
        }
    }

    private sealed class HeadlessMeasurerBackend(WowUI.Layout.ITextMeasurer measurer) : WowUI.Rendering.Abstractions.IRenderBackend
    {
        public string BackendName => "HeadlessMeasurer";
        public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;
        public WowUI.Layout.ITextMeasurer? TextMeasurer => measurer;
        public void SubmitFrame(WowUI.Rendering.Abstractions.DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor) { }
        public WowUI.Rendering.Abstractions.GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);
        public void Dispose() { }
    }
}
