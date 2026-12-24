using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Platform.Abstractions;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// Ctrl 悬停在链接上时的反馈：手型光标 + 完整地址提示。
/// </summary>
[TestClass]
[TestCategory("Mouse")]
public sealed class LinkHoverTests
{
    private static TerminalTestHost ShowWithLink()
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false
        };
        TerminalTestHost host = TerminalTestHost.Create(control);
        host.FeedText("see https://example.com/docs for details");
        host.Control.Focus();
        host.RenderFrame();
        return host;
    }

    private static void MoveTo(TerminalTestHost host, int col, KeyModifiers modifiers)
    {
        float x = (float)((col + 0.5) * host.Control.CellWidthForTest);
        float y = (float)(host.Control.CellHeightForTest / 2);
        host.PointerMove(x, y, modifiers);
    }

    [TestMethod]
    public void CtrlHoveringAUrl_ShowsTheHandCursorAndTheFullAddress()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.Control);

        Assert.AreEqual(CursorKind.Hand, host.Control.CurrentCursor, "Ctrl 悬停在 URL 上应当给手型光标。");
        Assert.AreEqual("https://example.com/docs", host.Control.HoveredLinkTooltip, "提示里应当是完整地址。");
    }

    [TestMethod]
    public void HoveringWithoutCtrl_DoesNothing()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.None);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void CtrlHoveringPlainText_ShowsNothing()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 1, KeyModifiers.Control);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void MovingOffTheLink_ClearsTheFeedback()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.Control);
        Assert.IsNotNull(host.Control.HoveredLinkTooltip);

        MoveTo(host, 1, KeyModifiers.Control);
        Assert.IsNull(host.Control.HoveredLinkTooltip, "移开之后手型与提示都该撤掉。");
        Assert.AreEqual(CursorKind.Default, host.Control.CurrentCursor);
    }

    [TestMethod]
    public void PressingCtrlWhileAlreadyOverTheLink_ShowsTheFeedbackWithoutMovingTheMouse()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.None);
        Assert.IsNull(host.Control.HoveredLinkTooltip);

        host.KeyDown(TerminalKey.LeftCtrl, KeyModifiers.Control);

        Assert.AreEqual("https://example.com/docs", host.Control.HoveredLinkTooltip, "按下 Ctrl 就该立即出现手型与地址。");
        Assert.AreEqual(CursorKind.Hand, host.Control.CurrentCursor);
    }

    [TestMethod]
    public void PressingCtrlOverPlainText_ShowsNothing()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 1, KeyModifiers.None);
        host.KeyDown(TerminalKey.LeftCtrl, KeyModifiers.Control);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void PressingCtrlAfterThePointerLeft_ShowsNothing()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.None);
        host.PointerLeave();

        host.KeyDown(TerminalKey.LeftCtrl, KeyModifiers.Control);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void ReleasingCtrl_ClearsTheFeedback()
    {
        using TerminalTestHost host = ShowWithLink();
        MoveTo(host, 8, KeyModifiers.Control);
        Assert.IsNotNull(host.Control.HoveredLinkTooltip);

        host.KeyUp(TerminalKey.LeftCtrl, KeyModifiers.None);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
        Assert.AreEqual(CursorKind.Default, host.Control.CurrentCursor);
    }

    private static TerminalTestHost ShowWithOsc8Link()
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false
        };
        TerminalTestHost host = TerminalTestHost.Create(control);
        host.FeedText("go \e]8;;https://example.com/report\e\\报告\e]8;;\e\\ now");
        host.Control.Focus();
        host.RenderFrame();
        return host;
    }

    [TestMethod]
    public void CtrlHoveringAnOsc8Link_ShowsTheDeclaredTarget()
    {
        using TerminalTestHost host = ShowWithOsc8Link();
        MoveTo(host, 3, KeyModifiers.Control);
        Assert.AreEqual("https://example.com/report", host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void CtrlHoveringTheTrailingHalfOfAWideAnchor_StillHitsTheLink()
    {
        using TerminalTestHost host = ShowWithOsc8Link();
        MoveTo(host, 4, KeyModifiers.Control);
        Assert.AreEqual("https://example.com/report", host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void CtrlHoveringOutsideTheOsc8Run_ShowsNothing()
    {
        using TerminalTestHost host = ShowWithOsc8Link();
        MoveTo(host, 8, KeyModifiers.Control);
        Assert.IsNull(host.Control.HoveredLinkTooltip);
    }

    [TestMethod]
    public void HoverJudgementMatchesTheCtrlClickTarget()
    {
        const string line = "see https://example.com/docs for details";
        for (int col = 0; col < line.Length; col++)
        {
            string? url = Semantics.SemanticMatcher.UrlAt(line, col);
            bool insideUrl = col >= 4 && col < 4 + "https://example.com/docs".Length;
            Assert.AreEqual(insideUrl, url is not null, $"第 {col} 列的判定与预期不符。");
        }
    }
}
