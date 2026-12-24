using System.Text;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 幽灵文本剩余部分的现算逻辑（<see cref="VelaTerminalControl.CurrentGhostRemainder" />）。
/// </summary>
[TestClass]
[TestCategory("Ghost")]
public sealed class GhostTextRemainderTests
{
    private static string CursorBack(int n) => $"\u001b[{n}D";

    private static string? RemainderAfter(string echoed, string full)
    {
        using var control = new VelaTerminalControl();
        control.Feed(Encoding.ASCII.GetBytes(echoed));
        control.SetGhostSuggestion(full);
        return control.CurrentGhostRemainder();
    }

    [TestMethod]
    public void PartiallyTyped_ReturnsTrailingRemainder() =>
        Assert.AreEqual("kout", RemainderAfter("git chec", "git checkout"));

    [TestMethod]
    public void FullyTyped_ReturnsNull() =>
        Assert.IsNull(RemainderAfter("git checkout", "git checkout"));

    [TestMethod]
    public void FullyTypedWithRepeatingPrefix_DoesNotFallBackToShorterOverlap() =>
        Assert.IsNull(RemainderAfter("abcabc", "abcabc"));

    [TestMethod]
    public void DivergedInput_ReturnsNull() =>
        Assert.IsNull(RemainderAfter("git chez", "git checkout"));

    [TestMethod]
    public void RemainderBeginsWithSpace_WhenNextSuggestedCharIsSpace() =>
        Assert.AreEqual(" -la", RemainderAfter("ls", "ls -la"));

    [TestMethod]
    public void PromptPrefixedLine_MatchesOnlyTrailingInput() =>
        Assert.AreEqual("kout", RemainderAfter("user@host:~$ git chec", "git checkout"));

    [TestMethod]
    public void ShellOwnSuggestionRightOfCursor_ReturnsNull() =>
        Assert.IsNull(RemainderAfter($"git checkout -b{CursorBack(7)}", "git checkout"));

    [TestMethod]
    public void MidLineEditing_ReturnsNull() =>
        Assert.IsNull(RemainderAfter($"git chec --all{CursorBack(6)}", "git checkout"));

    [TestMethod]
    public void TrailingBlanksRightOfCursor_StillShowsRemainder() =>
        Assert.AreEqual("kout", RemainderAfter($"git chec    {CursorBack(4)}", "git checkout"));

    [TestMethod]
    public void EmptyLine_ReturnsNull() =>
        Assert.IsNull(RemainderAfter(string.Empty, "ls -la"));

    [TestMethod]
    public void NoSuggestionSet_ReturnsNull()
    {
        using var control = new VelaTerminalControl();
        control.Feed(Encoding.ASCII.GetBytes("git chec"));
        Assert.IsNull(control.CurrentGhostRemainder());
    }
}
