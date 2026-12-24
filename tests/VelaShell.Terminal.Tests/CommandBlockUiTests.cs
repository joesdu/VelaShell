using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// OSC 133 命令块的界面交互：侧栏标记列的显隐与命中、点标记选中输出、
/// Ctrl+Shift+↑/↓ 在提示符间跳转、以及折叠按块对齐。
/// </summary>
[TestClass]
[TestCategory("Mouse")]
public sealed class CommandBlockUiTests
{
    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";

    private static string D(int code) => $"\e]133;D;{code}\e\\";

    private static TerminalTestHost Show()
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = true,
            CursorBlink = false
        };
        TerminalTestHost host = TerminalTestHost.Create(control, 700f, 400f);
        host.Control.Focus();
        host.RenderFrame();
        return host;
    }

    private static void FeedTwoCommands(TerminalTestHost host) =>
        host.FeedText(
            A + "$ " + B + "one\r\n" + C + "out-one\r\n" + D(0) +
            A + "$ " + B + "two\r\n" + C + "out-two\r\n" + D(1));

    [TestMethod]
    public void WithoutShellIntegration_TheMarkColumnTakesNoSpace()
    {
        using TerminalTestHost host = Show();
        host.FeedText("plain output, no marks\r\n");
        Assert.AreEqual(0, host.Control.GutterForTest.CommandMarkWidth);
    }

    [TestMethod]
    public void OnceMarksArrive_TheColumnAppearsAndStaysPut()
    {
        using TerminalTestHost host = Show();
        FeedTwoCommands(host);

        double width = host.Control.GutterForTest.CommandMarkWidth;
        Assert.IsGreaterThan(0, width);

        host.FeedText(string.Concat(Enumerable.Repeat("filler\r\n", 60)));
        host.Control.ScrollOffset = 40;
        host.RenderFrame();

        Assert.AreEqual(width, host.Control.GutterForTest.CommandMarkWidth);
    }

    [TestMethod]
    public void MarkColumnAndFoldColumnDoNotOverlap()
    {
        using TerminalTestHost host = Show();
        FeedTwoCommands(host);
        GutterLayout g = host.Control.GutterForTest;

        for (double x = 0; x < g.TotalWidth; x += 0.5)
        {
            Assert.IsFalse(
                g.IsCommandMarkHit(x) && g.IsFoldColumnHit(x),
                $"x={x} 同时落在标记列与折叠列。");
        }
    }

    [TestMethod]
    public void ClickingAMark_SelectsThatCommandsOutput()
    {
        using TerminalTestHost host = Show();
        FeedTwoCommands(host);
        GutterLayout g = host.Control.GutterForTest;

        float x = (float)(g.CommandMarkLeft + g.CommandMarkWidth / 2);
        host.PointerDown(x, (float)(host.Control.CellHeightForTest / 2));

        Assert.AreEqual("out-one", host.Control.GetSelectedText().Trim());
    }

    [TestMethod]
    public void CtrlShiftUp_JumpsToThePreviousPrompt()
    {
        using TerminalTestHost host = Show();
        FeedTwoCommands(host);
        host.FeedText(string.Concat(Enumerable.Repeat("filler\r\n", 60)));
        Assert.AreEqual(0, host.Control.ScrollOffset);

        host.KeyDown(TerminalKey.Up, KeyModifiers.Control | KeyModifiers.Shift);

        Assert.IsGreaterThan(0, host.Control.ScrollOffset, "应当往回滚到上一条提示符。");
    }

    [TestMethod]
    public void CtrlShiftArrows_AreSentToThePtyWhenThereAreNoMarks()
    {
        using TerminalTestHost host = Show();
        var sent = new List<byte[]>();
        host.Control.TypedInput += sent.Add;
        host.FeedText("no marks here\r\n");

        host.KeyDown(TerminalKey.Up, KeyModifiers.Control | KeyModifiers.Shift);

        Assert.IsNotEmpty(sent, "没有标记时 Ctrl+Shift+↑ 应当原样编码下发。");
    }

    [TestMethod]
    public void FoldingSnapsToTheCommandBlock_KeepingThePromptRowVisible()
    {
        using TerminalTestHost host = Show();
        FeedTwoCommands(host);
        GutterLayout g = host.Control.GutterForTest;

        float x = (float)(g.FoldLeft + g.FoldWidth / 2);
        host.PointerDown(x, (float)(host.Control.CellHeightForTest * 1.5));

        Assert.AreEqual(1, host.Control.FoldCountForTest, "应当折出一个区域。");
    }
}
