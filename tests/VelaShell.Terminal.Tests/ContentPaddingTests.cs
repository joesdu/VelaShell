using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 可调内边距（#227）：网格随留白收缩、光标矩形整体平移、侧栏命中跟着平移。
/// </summary>
[TestClass]
[TestCategory("TerminalPadding")]
public class ContentPaddingTests
{
    [TestMethod]
    public void Padding_ShrinksGrid_AndShiftsCursorRect()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl(), 640f, 400f);
        VelaTerminalControl control = host.Control;

        int baseCols = control.Columns;
        int baseRows = control.Rows;
        LayoutRect baseCursor = control.GetCursorRect();
        double cellWidth = control.CellWidthForTest;
        double cellHeight = control.CellHeightForTest;
        Assert.IsGreaterThan(0, cellWidth);
        Assert.IsGreaterThan(0, cellHeight);

        const double pad = 16;
        control.ContentPadding = pad;
        host.RenderFrame();

        int expectedColLoss = (int)(2 * pad / cellWidth);
        Assert.AreEqual((double)(baseCols - expectedColLoss), control.Columns, 1, "列数应随左右留白按格宽收缩。");
        Assert.AreEqual((double)(baseRows - (int)(2 * pad / cellHeight)), control.Rows, 1, "行数应随上下留白按行高收缩。");

        LayoutRect padded = control.GetCursorRect();
        Assert.AreEqual(baseCursor.X + pad, padded.X, 0.01);
        Assert.AreEqual(baseCursor.Y + pad, padded.Y, 0.01);

        control.ContentPadding = 0;
        host.RenderFrame();
        Assert.AreEqual(baseCols, control.Columns, "归零后应回到原网格。");
        Assert.AreEqual(baseRows, control.Rows, "归零后应回到原网格。");
    }

    [TestMethod]
    public void Padding_IsClampedToSaneRange()
    {
        using var control = new VelaTerminalControl { ContentPadding = -5 };
        Assert.AreEqual(0d, control.ContentPadding, "负留白无意义，钳到 0。");

        control.ContentPadding = 1000;
        Assert.AreEqual(VelaTerminalControl.MaxContentPadding, control.ContentPadding, "过大的留白会把正文挤没，钳到上限。");

        control.ContentPadding = 7.6;
        Assert.AreEqual(8d, control.ContentPadding);
    }

    [TestMethod]
    public void Padding_ShiftsGutterHitTesting()
    {
        const double pad = 12;
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldMarker = true, ContentPadding = pad }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");
        Assert.AreEqual(0, host.Control.FoldCountForTest);

        GutterLayout gutter = host.Control.GutterForTest;
        host.Click((float)(pad + gutter.FoldLeft + 2), (float)(pad + 3 * host.Control.CellHeightForTest + 2));
        Assert.AreEqual(1, host.Control.FoldCountForTest, "扣掉留白后应命中折叠列。");

        host.RenderFrame();
        host.Click((float)(gutter.FoldLeft + 2), (float)(pad + 5 * host.Control.CellHeightForTest + 2));
        Assert.AreEqual(1, host.Control.FoldCountForTest, "留白带内的点击不应被当成折叠列命中。");
    }
}
