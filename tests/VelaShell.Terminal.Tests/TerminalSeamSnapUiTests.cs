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
    public void IntegerScaling_LeavesCellRectsUntouched()
    {
        using TerminalTestHost host = RenderedHost(1.0);
        VelaTerminalControl control = host.Control;
        for (int col = 0; col < Math.Min(16, control.Columns); col++)
        {
            LayoutRect cell = control.CellRectForTest(col, 2);
            Assert.AreEqual((float)(col * control.CellWidthForTest), cell.X, 1e-5f);
            Assert.AreEqual((float)(2 * control.CellHeightForTest), cell.Y, 1e-5f);
            Assert.AreEqual((float)control.CellWidthForTest, cell.Width, 1e-5f);
            Assert.AreEqual((float)control.CellHeightForTest, cell.Height, 1e-5f);
        }
    }
}
