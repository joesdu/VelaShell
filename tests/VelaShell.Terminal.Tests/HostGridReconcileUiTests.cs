using System.Text;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 宿主网格不得被主机流悄悄改小（issue #253）。
/// </summary>
[TestClass]
[TestCategory("TerminalGrid")]
public sealed class HostGridReconcileUiTests
{
    private const string XtermInitString = "\x1b[!p\x1b[?3;4l\x1b[4l\x1b>";

    [TestMethod]
    public void XtermInitString_DoesNotShrinkTheSelectableWidth()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 1400f, 400f);
        VelaTerminalControl control = host.Control;

        int cols = control.Columns;
        Assert.IsGreaterThan(80, cols, "测试前提：布局列数必须多于 80，才谈得上被压缩。");

        string row = new('x', cols);
        control.Feed(Encoding.ASCII.GetBytes(row));
        control.Feed(Encoding.ASCII.GetBytes(XtermInitString));
        host.RenderFrame();

        Assert.AreEqual(cols, control.Columns, "初始化串不得改变网格列数。");
        host.DragCells((0, 0), (0, cols));
        Assert.AreEqual(row, control.GetSelectedText(), "整行必须仍然可选中，而不是只剩前 80 列。");
    }

    [TestMethod]
    public void AllowedHostGeometryChange_UpdatesControlAndPtySize()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 1400f, 400f);
        VelaTerminalControl control = host.Control;

        var reported = new List<(int Columns, int Rows)>();
        control.PtySizeChanged += size => reported.Add((size.Columns, size.Rows));

        host.FeedText("\x1b[?40h\x1b[?3h");

        Assert.AreEqual(132, control.Columns, "获准的 DECCOLM 主机几何变化必须到达控件网格。");
        Assert.IsNotEmpty(reported, "HostGeometryChanged 必须转成 PtySizeChanged。");
        Assert.AreEqual((132, control.Rows), reported[^1]);
        Assert.AreEqual(control.CurrentPtySize.Columns, reported[^1].Columns);
        Assert.AreEqual(control.CurrentPtySize.Rows, reported[^1].Rows);
    }

    [TestMethod]
    public void GridChangedBehindTheHost_SnapsBackOnNextOutput()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 1400f, 400f);
        VelaTerminalControl control = host.Control;

        int cols = control.Columns;
        int rows = control.Rows;

        (int Cols, int Rows)? pty = null;
        control.PtySizeChanged += size => pty = (size.Columns, size.Rows);

        control.DesyncGridForTest(80, rows);
        Assert.AreEqual(80, control.Columns);

        host.FeedText("hello");

        Assert.AreEqual(cols, control.Columns, "网格应自愈回布局尺寸。");
        Assert.AreEqual(rows, control.Rows);
        Assert.AreEqual((cols, rows), pty, "远端 PTY 必须收到纠正后的尺寸。");
    }
}
