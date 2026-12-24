using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// Alt+左键矩形块选（#128）。
/// </summary>
[TestClass]
[TestCategory("BlockSelection")]
public sealed class BlockSelectionTests
{
    [TestMethod]
    public void Normalize_Block_TakesRectangleCorners_RegardlessOfDragDirection()
    {
        ((int Row, int Col) start, (int Row, int Col) end) = TerminalSelectionMath.Normalize((5, 9), (2, 3), block: true);
        Assert.AreEqual((2, 3), start);
        Assert.AreEqual((5, 9), end);
    }

    [TestMethod]
    public void Normalize_Linear_KeepsRowOrder_AndDoesNotSwapColumns()
    {
        ((int Row, int Col) start, (int Row, int Col) end) = TerminalSelectionMath.Normalize((5, 3), (2, 9), block: false);
        Assert.AreEqual((2, 9), start);
        Assert.AreEqual((5, 3), end);
    }

    [TestMethod]
    public void RowSpan_Block_LimitsEveryRowToTheSameColumnRange()
    {
        ((int Row, int Col) Start, (int Row, int Col) End) sel = ((1, 2), (3, 5));

        Assert.AreEqual((2, 5), TerminalSelectionMath.RowSpan(sel, true, 2, 80), "每行同一段：左含右排它。");
        Assert.AreEqual((0, 0), TerminalSelectionMath.RowSpan(sel, true, 0, 80), "行在选区之上。");
        Assert.AreEqual((0, 0), TerminalSelectionMath.RowSpan(sel, true, 4, 80), "行在选区之下。");
        Assert.AreEqual((0, 80), TerminalSelectionMath.RowSpan(sel, false, 2, 80));
    }

    [TestMethod]
    public void RowSpan_ClampsToLineWidth_AndCollapsesEmptyRanges()
    {
        ((int Row, int Col) Start, (int Row, int Col) End) sel = ((1, 2), (3, 80));

        Assert.AreEqual((2, 10), TerminalSelectionMath.RowSpan(sel, true, 2, 10));
        Assert.AreEqual((1, 1), TerminalSelectionMath.RowSpan(sel, true, 2, 1));
        Assert.AreEqual((0, 10), TerminalSelectionMath.RowSpan(sel, false, 2, 10));
        Assert.AreEqual((0, 0), TerminalSelectionMath.RowSpan(sel, false, 9, 10));
    }

    [TestMethod]
    public void AltDrag_SelectsRectangle_WhilePlainDragSelectsWholeLines()
    {
        Assert.AreEqual("cde\nklm\nstu", SelectedTextAfterDrag(withAlt: true));
        Assert.AreEqual("cdefgh\nijklmnop\nqrstu", SelectedTextAfterDrag(withAlt: false));
    }

    private static string SelectedTextAfterDrag(bool withAlt)
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 480f, 320f);
        host.FeedText("abcdefgh\r\nijklmnop\r\nqrstuvwx");

        KeyModifiers modifiers = withAlt ? KeyModifiers.Alt : KeyModifiers.None;
        host.DragCells((0, 2), (2, 5), modifiers);

        Assert.AreEqual(withAlt, host.Control.IsBlockSelection, "块选模式应由按下鼠标时的 Alt 决定。");
        return host.Control.GetSelectedText();
    }
}
