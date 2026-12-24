using VelaShell.Terminal.Rendering;
using WowUI.Platform.Abstractions;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 输入法组字串（预编辑）在终端里的落点、列布局与 <see cref="IImeBridge" /> 集成。
/// </summary>
[TestClass]
[TestCategory("Ime")]
public sealed class ImePreeditTests
{
    private static TerminalTestHost ShowFocused()
    {
        TerminalTestHost host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        host.FeedText("$ ");
        host.Control.Focus();
        host.RenderFrame();
        return host;
    }

    [TestMethod]
    public void Focus_ActivatesImeBridgeTextInput()
    {
        using TerminalTestHost host = ShowFocused();
        Assert.IsTrue(host.Ime.IsTextInputActive, "终端聚焦且开启 IME 时应激活 IImeBridge 文本输入。");
    }

    [TestMethod]
    public void SetPreeditText_IsHeldForDisplay()
    {
        using TerminalTestHost host = ShowFocused();
        host.Ime.SimulateCompositionUpdate("ni'hao", 6);
        Assert.AreEqual("ni'hao", host.Control.PreeditTextForTest);
        Assert.IsTrue(host.Control.IsImeComposing);
    }

    [TestMethod]
    public void EmptyOrNullPreedit_EndsComposition()
    {
        using TerminalTestHost host = ShowFocused();
        host.Ime.SimulateCompositionUpdate("ni", 2);
        host.Ime.SimulateCompositionEnd();
        Assert.IsNull(host.Control.PreeditTextForTest);

        host.Ime.SimulateCompositionUpdate("ni", 2);
        host.Ime.SimulateCompositionUpdate(string.Empty, 0);
        Assert.IsNull(host.Control.PreeditTextForTest);
    }

    [TestMethod]
    public void CaretColumn_FollowsTheCompositionCaret()
    {
        using TerminalTestHost host = ShowFocused();
        host.Ime.SimulateCompositionUpdate("nihao", 2);
        Assert.AreEqual(2, host.Control.PreeditCaretColumnForTest);
    }

    [TestMethod]
    public void CaretColumn_CountsWideCharactersAsTwoCells()
    {
        using TerminalTestHost host = ShowFocused();
        host.Ime.SimulateCompositionUpdate("にほんご", 2);
        Assert.AreEqual(4, host.Control.PreeditCaretColumnForTest);
    }

    [TestMethod]
    public void MissingCaret_PutsItAtTheEnd()
    {
        using TerminalTestHost host = ShowFocused();
        host.Control.SetPreedit("ni'hao", null);
        Assert.AreEqual(6, host.Control.PreeditCaretColumnForTest);
    }

    [TestMethod]
    public void CompositionRect_SpansTheWholeCompositionSoTheCandidateWindowClearsIt()
    {
        using TerminalTestHost host = ShowFocused();
        float cell = host.Ime.CaretRect.Width;
        host.Ime.SimulateCompositionUpdate("ni'hao", 6);

        Assert.AreEqual(
            6f * cell,
            host.Ime.CaretRect.Width,
            0.01f,
            "报给 IImeBridge 的排除矩形必须横跨整条组字串，候选窗才不会压在拼音上。");

        // 命令补全弹层用的锚点仍是单格，不受组字影响。
        Assert.AreEqual(cell, host.Control.GetCursorRect().Width, 0.01f);
    }

    [TestMethod]
    public void PreeditIsNotSentToThePty()
    {
        using TerminalTestHost host = ShowFocused();
        var sent = new List<byte>();
        host.Control.UserInput += bytes => sent.AddRange(bytes);

        host.Ime.SimulateCompositionUpdate("ni'hao", 6);
        Assert.IsEmpty(sent, "组字串还没提交，一个字节都不该下发。");
    }

    [TestMethod]
    public void DisablingIme_ClearsAStuckComposition()
    {
        using TerminalTestHost host = ShowFocused();
        host.Ime.SimulateCompositionUpdate("ni'hao", 6);
        host.Control.ImeEnabled = false;

        Assert.IsNull(host.Control.PreeditTextForTest, "关掉输入法后不清就会永久挂在光标上。");
        Assert.IsFalse(host.Ime.IsTextInputActive);
    }
}
