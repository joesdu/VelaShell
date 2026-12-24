using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// Shift+左键扩展选区（#266）。
/// </summary>
[TestClass]
[TestCategory("ShiftExtendSelection")]
public sealed class ShiftExtendSelectionTests
{
    private const string Sample = "abcdefgh\r\nijklmnop\r\nqrstuvwx";

    private static TerminalTestHost NewTerminal()
    {
        TerminalTestHost host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 480f, 320f);
        host.FeedText(Sample);
        return host;
    }

    [TestMethod]
    public void ShiftClick_ExtendsFromExistingAnchor_InsteadOfDroppingTheSelection()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 2), (0, 5));
        Assert.AreEqual("cde", host.Control.GetSelectedText());

        ShiftClick(host, (2, 5));
        Assert.AreEqual("cdefgh\nijklmnop\nqrstu", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void ShiftClick_ExtendsBackwards_WhenClickedBeforeTheAnchor()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((1, 2), (1, 5));
        ShiftClick(host, (0, 1));

        Assert.AreEqual("bcdefgh\nij", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void ShiftDrag_AfterExtending_KeepsAdjustingTheSameAnchor()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 2), (0, 5));
        host.DragCells((2, 5), (1, 4), KeyModifiers.Shift);

        Assert.AreEqual("cdefgh\nijkl", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void ShiftClick_KeepsBlockMode_TakenAtTheOriginalPress()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 2), (2, 5), KeyModifiers.Alt);
        Assert.AreEqual("cde\nklm\nstu", host.Control.GetSelectedText());

        ShiftClick(host, (2, 7));

        Assert.IsTrue(host.Control.IsBlockSelection);
        Assert.AreEqual("cdefg\nklmno\nstuvw", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void ShiftClick_WithoutSelection_StartsANewSelection()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((1, 1), (1, 4), KeyModifiers.Shift);

        Assert.AreEqual("jkl", host.Control.GetSelectedText());
    }

    private static void ShiftClick(TerminalTestHost host, (int Row, int Col) cell)
    {
        (float x, float y) = host.CellPoint(cell.Row, cell.Col);
        host.Click(x, y, button: 0, modifiers: KeyModifiers.Shift);
    }
}
