using VelaShell.Core.Ssh;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 控件报给 PTY 的尺寸带上物理像素：像素 = 单元格尺寸（DIP）× 行列 × 显示缩放。
/// </summary>
[TestClass]
[TestCategory("TerminalGrid")]
public sealed class PtySizeReportingUiTests
{
    [TestMethod]
    public void CurrentPtySize_CarriesTheGridsPixelSize()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 900f, 400f);
        VelaTerminalControl control = host.Control;

        PtySize size = control.CurrentPtySize;
        Assert.AreEqual(control.Columns, size.Columns);
        Assert.AreEqual(control.Rows, size.Rows);
        Assert.AreEqual(Expected(control, control.Columns, control.Rows, 1), size);
        Assert.IsGreaterThan(0, size.PixelWidth, "像素宽度不能为 0。");
        Assert.IsGreaterThan(0, size.PixelHeight, "像素高度不能为 0。");
    }

    [TestMethod]
    public void ResizingTheWindow_ReportsTheNewGridWithPixels()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 900f, 400f);
        VelaTerminalControl control = host.Control;

        var reported = new List<PtySize>();
        control.PtySizeChanged += reported.Add;

        host.Resize(1300f, 600f);

        Assert.IsNotEmpty(reported, "窗口变大后必须向 PTY 报新尺寸。");
        PtySize last = reported[^1];
        Assert.AreEqual((control.Columns, control.Rows), (last.Columns, last.Rows));
        Assert.AreEqual(Expected(control, last.Columns, last.Rows, 1), last);
        Assert.IsGreaterThan(0, last.PixelWidth);
        Assert.IsGreaterThan(0, last.PixelHeight);
    }

    [TestMethod]
    public void ScalingChangeAlone_ReportsPhysicalPixels()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 900f, 400f);
        VelaTerminalControl control = host.Control;

        int cols = control.Columns;
        int rows = control.Rows;
        var reported = new List<PtySize>();
        control.PtySizeChanged += reported.Add;

        control.RenderScalingOverrideForTest = 1.5;
        control.NotifyScalingChanged();
        host.RenderFrame();

        Assert.HasCount(1, reported, "行列没变、像素变了，应当正好补报一次。");
        Assert.AreEqual(Expected(control, cols, rows, 1.5), reported[0]);
        Assert.AreEqual(reported[0], control.CurrentPtySize);

        control.NotifyScalingChanged();
        host.RenderFrame();
        Assert.HasCount(1, reported, "尺寸没变就不该再报。");
    }

    private static PtySize Expected(VelaTerminalControl control, int cols, int rows, double scale) =>
        new(
            cols,
            rows,
            (int)Math.Round(cols * control.CellWidthForTest * scale),
            (int)Math.Round(rows * control.CellHeightForTest * scale));
}
