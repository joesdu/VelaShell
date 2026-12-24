using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 不连续多段选区：Ctrl+Shift+左键拖拽再添一段，复制时各段按文档顺序拼接、段间断行。
/// </summary>
[TestClass]
[TestCategory("MultiRegionSelection")]
public sealed class MultiRegionSelectionTests
{
    private const string Sample = "abcdefgh\r\nijklmnop\r\nqrstuvwx";
    private const KeyModifiers Append = KeyModifiers.Control | KeyModifiers.Shift;

    private static TerminalTestHost NewTerminal()
    {
        TerminalTestHost host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 480f, 320f);
        host.FeedText(Sample);
        return host;
    }

    [TestMethod]
    public void CtrlShiftDrag_AddsASecondRegion_AndCopiesBoth()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 0), (0, 8));
        host.DragCells((2, 0), (2, 8), Append);

        Assert.AreEqual("abcdefgh\nqrstuvwx", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void Regions_AreCopiedTopDown_RegardlessOfThePickingOrder()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((2, 0), (2, 8));
        host.DragCells((0, 0), (0, 8), Append);

        Assert.AreEqual("abcdefgh\nqrstuvwx", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void PlainDrag_StartsOver_DiscardingEarlierRegions()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 0), (0, 8));
        host.DragCells((2, 0), (2, 8), Append);
        host.DragCells((1, 0), (1, 8));

        Assert.AreEqual("ijklmnop", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void ShiftClick_ExtendsOnlyTheLatestRegion_LeavingEarlierOnesIntact()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 0), (0, 3));
        host.DragCells((2, 0), (2, 3), Append);

        (float x, float y) = host.CellPoint(2, 8);
        host.Click(x, y, button: 0, modifiers: KeyModifiers.Shift);

        Assert.AreEqual("abc\nqrstuvwx", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void CtrlShiftAltDrag_AppendsARectangularRegion()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 0), (0, 3));
        host.DragCells((1, 2), (2, 5), Append | KeyModifiers.Alt);

        Assert.AreEqual("abc\nklm\nstu", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void CtrlShiftDoubleClick_AddsAnotherWord()
    {
        using TerminalTestHost host = NewTerminal();
        host.DragCells((0, 0), (0, 3));

        HeadlessDoubleClick.DoubleClick(host, host.CellPoint(2, 3), Append);

        Assert.AreEqual("abc\nqrstuvwx", host.Control.GetSelectedText());
    }
}
