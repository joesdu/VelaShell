using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 设备像素吸附（issue #245「终端能看出方块」）：相邻矩形零缝隙零重叠，且每条边落在整数设备像素上。
/// </summary>
[TestClass]
[TestCategory("DevicePixelSnap")]
public class DevicePixelGridTests
{
    private const double CellWidth = 8;
    private const double CellHeight = 17;
    private const double Padding = 5;
    private const double FractionalScale = 1.25;

    private static void AssertOnDevicePixel(double dip, double origin, double scale, string what)
    {
        double device = (origin + dip) * scale;
        Assert.AreEqual(
            Math.Round(device),
            device,
            1e-4,
            $"{what} 落在设备像素 {device} 上，不是整数边界 —— 抗锯齿会在这里留缝。");
    }

    [TestMethod]
    public void Snap_AdjacentColumns_ShareExactlyOneDevicePixelEdge()
    {
        var grid = new DevicePixelGrid(Padding, Padding, FractionalScale);
        float previousRight = float.NaN;
        for (int col = 0; col < 64; col++)
        {
            LayoutRect snapped = grid.Snap(new((float)(col * CellWidth), 0f, (float)CellWidth, (float)CellHeight));
            if (!float.IsNaN(previousRight))
            {
                Assert.AreEqual(
                    previousRight,
                    snapped.X,
                    1e-4f,
                    $"第 {col} 列的左边与前一列的右边必须严丝合缝。");
            }
            AssertOnDevicePixel(snapped.X, Padding, FractionalScale, $"第 {col} 列左边");
            AssertOnDevicePixel(snapped.Right, Padding, FractionalScale, $"第 {col} 列右边");
            Assert.IsGreaterThan(0f, snapped.Width, $"第 {col} 列被吸附成了零宽，背景会整格消失。");
            previousRight = snapped.Right;
        }
    }

    [TestMethod]
    public void Snap_AdjacentRows_TileWithoutSeam_AndKeepHeightWithinOneDevicePixel()
    {
        var grid = new DevicePixelGrid(Padding, Padding, FractionalScale);
        float previousBottom = float.NaN;
        var deviceHeights = new HashSet<long>();
        for (int row = 0; row < 40; row++)
        {
            LayoutRect snapped = grid.Snap(new(0f, (float)(row * CellHeight), (float)CellWidth, (float)CellHeight));
            if (!float.IsNaN(previousBottom))
            {
                Assert.AreEqual(
                    previousBottom,
                    snapped.Y,
                    1e-4f,
                    $"第 {row} 行的上边与前一行的下边必须严丝合缝。");
            }
            AssertOnDevicePixel(snapped.Y, Padding, FractionalScale, $"第 {row} 行上边");
            AssertOnDevicePixel(snapped.Bottom, Padding, FractionalScale, $"第 {row} 行下边");
            deviceHeights.Add((long)Math.Round(snapped.Height * FractionalScale));
            previousBottom = snapped.Bottom;
        }

        Assert.AreSequenceEqual(
            [21L, 22L], [.. deviceHeights.OrderBy(h => h)], SequenceOrder.InAnyOrder, "行高应只在 21/22 设备像素之间浮动。");
    }

    [TestMethod]
    public void WithoutSnapping_RowEdges_FallBetweenDevicePixels()
    {
        int offGrid = 0;
        for (int row = 0; row < 8; row++)
        {
            double device = (Padding + (row * CellHeight)) * FractionalScale;
            if (Math.Abs(device - Math.Round(device)) > 1e-6)
            {
                offGrid++;
            }
        }
        Assert.IsGreaterThan(0, offGrid, "125% 缩放下未吸附的行边界本应大多不在整数设备像素上。");
    }

    [TestMethod]
    [DataRow(1.0)]
    [DataRow(2.0)]
    public void Snap_IntegerScale_IsIdentity(double scale)
    {
        var grid = new DevicePixelGrid(Padding, Padding, scale);
        Assert.IsTrue(grid.IsAligned, $"{scale}× 且整数原点下应判定为天然对齐。");
        for (int col = 0; col < 16; col++)
        {
            var raw = new LayoutRect((float)(col * CellWidth), (float)(3 * CellHeight), (float)CellWidth, (float)CellHeight);
            LayoutRect snapped = grid.Snap(raw);
            Assert.AreEqual(raw.X, snapped.X, 1e-5f);
            Assert.AreEqual(raw.Y, snapped.Y, 1e-5f);
            Assert.AreEqual(raw.Width, snapped.Width, 1e-5f);
            Assert.AreEqual(raw.Height, snapped.Height, 1e-5f);
        }
    }

    [TestMethod]
    public void IsAligned_DetectsFractionalScaleAndFractionalOrigin()
    {
        Assert.IsFalse(new DevicePixelGrid(Padding, Padding, 1.25).IsAligned, "1.25× 不对齐。");
        Assert.IsFalse(new DevicePixelGrid(0.5, 0, 1.0).IsAligned, "100% 下 0.5 DIP 的原点不对齐。");
        Assert.IsTrue(new DevicePixelGrid(0.5, 0, 2.0).IsAligned, "200% 下 0.5 DIP 正好是一个设备像素。");
    }

    [TestMethod]
    [DataRow(0.0)]
    [DataRow(-2.0)]
    [DataRow(double.NaN)]
    public void Snap_InvalidScale_FallsBackToOne(double scale)
    {
        var grid = new DevicePixelGrid(Padding, Padding, scale);
        Assert.AreEqual(1.0, grid.Scale, 1e-9);
        LayoutRect snapped = grid.Snap(new((float)CellWidth, (float)CellHeight, (float)CellWidth, (float)CellHeight));
        Assert.AreEqual((float)CellWidth, snapped.Width, 1e-5f);
        Assert.AreEqual((float)CellHeight, snapped.Height, 1e-5f);
    }
}
