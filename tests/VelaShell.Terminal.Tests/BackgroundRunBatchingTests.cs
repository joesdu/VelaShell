using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 背景矩形合批的守门回归。
/// 在 WowUI 节点树中，每行的背景矩形层严格位于文本层之下，因此相邻同色背景不仅在空白区合并为单个矩形，
/// 在共享底色但前景色变化的区域（例如 vim 状态栏）也能完整合并为一个矩形且不遮挡文字。
/// </summary>
[TestClass]
[TestCategory("BackgroundBatching")]
public class BackgroundRunBatchingTests
{
    private static TerminalTestHost ShowTerminal(string text)
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false
        };
        TerminalTestHost host = TerminalTestHost.Create(control);
        host.FeedText(text);
        return host;
    }

    private static int RenderAndCountRects(TerminalTestHost host)
    {
        host.Control.InvalidateTerminal();
        host.RenderFrame();
        return host.Control.BackgroundRectCountForTest;
    }

    [TestMethod]
    public void DefaultBackgroundOnly_EmitsNoRectangles()
    {
        using TerminalTestHost host = ShowTerminal("hello world\r\nsecond line\r\n");
        Assert.AreEqual(0, RenderAndCountRects(host), "默认背景不应产生任何背景矩形。");
    }

    [TestMethod]
    public void ARunOfBlanksInOneColour_CollapsesToASingleRectangle()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m" + new string(' ', 40) + "\e[0m");
        Assert.AreEqual(1, RenderAndCountRects(host), "一整段同色空白背景应当只发一个矩形。");
    }

    [TestMethod]
    public void ColourChanges_BreakTheRun()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m          \e[42m          \e[41m          \e[0m");
        Assert.AreEqual(3, RenderAndCountRects(host), "颜色变化处必须断开背景 run。");
    }

    [TestMethod]
    public void DefaultBackgroundGaps_BreakTheRun()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m     \e[49m     \e[41m     \e[0m");
        Assert.AreEqual(2, RenderAndCountRects(host), "回到默认背景处必须断开 run，否则中间那段会被误涂成红色。");
    }

    [TestMethod]
    public void RunsDoNotCrossLineBoundaries()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m          \e[0m\r\n\e[41m          \e[0m\r\n");
        Assert.AreEqual(2, RenderAndCountRects(host), "背景 run 不得跨越行边界。");
    }

    [TestMethod]
    public void ForegroundChangesOnASharedBackground_MergeCleanlyBeneathTextLayer()
    {
        // WowUI 将每行的背景节点层排在文本节点之下，共享红底上切换前景色不会覆盖字形，可合并为单个背景矩形。
        using TerminalTestHost host = ShowTerminal("\e[41m\e[31mAAA\e[32mBBB\e[34mCCC\e[0m");
        Assert.AreEqual(1, RenderAndCountRects(host));
    }

    [TestMethod]
    public void UnderlinedTextOnAColouredBackground_StillRasterisesTheUnderline()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m\e[4munderlined\e[0m");
        Assert.IsGreaterThan(0, RenderAndCountRects(host));
    }

    [TestMethod]
    public void CountIsResetEveryFrame()
    {
        using TerminalTestHost host = ShowTerminal("\e[41m          \e[0m");
        int first = RenderAndCountRects(host);
        int second = RenderAndCountRects(host);
        Assert.AreEqual(first, second, "计数器应当每帧归零，而不是累加。");
    }
}
