using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 软换行（<c>TerminalRow.Wrapped</c>）拼接复制、双击选词与缓冲区导出回归（#517）。
/// </summary>
[TestClass]
[TestCategory("SoftWrapCopy")]
public sealed class SoftWrapCopyTests
{
    private const string Base64Chars =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private static TerminalTestHost NewTerminal() =>
        TerminalTestHost.Create(new VelaTerminalControl { CopyOnSelect = false }, 480f, 320f);

    [TestMethod]
    public void Drag_AcrossASoftWrappedLine_CopiesItAsOneLine()
    {
        using TerminalTestHost host = NewTerminal();
        int cols = host.Control.Columns;
        string key = "ssh-rsa " + Base64(2 * cols);
        host.FeedText(key + "\r\nnext");

        host.DragCells((0, 0), (3, 4));
        Assert.AreEqual(key + "\nnext", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void Drag_ALineThatExactlyFillsTheWidth_StillEndsWithANewline()
    {
        using TerminalTestHost host = NewTerminal();
        string full = new('x', host.Control.Columns);
        host.FeedText(full + "\r\nnext");

        host.DragCells((0, 0), (1, 4));
        Assert.AreEqual(full + "\nnext", host.Control.GetSelectedText());
    }

    [TestMethod]
    public void Drag_KeepsASpaceThatFallsOnTheWrapBoundary()
    {
        using TerminalTestHost host = NewTerminal();
        string text = new string('a', host.Control.Columns - 1) + " bbbb";
        host.FeedText(text);

        Assert.IsTrue(host.Control.TrimTrailingWhitespaceOnCopy);
        host.DragCells((0, 0), (1, 4));
        Assert.AreEqual(text, host.Control.GetSelectedText());
    }

    [TestMethod]
    public void Drag_DoesNotCopyTheGapLeftByAWideCharThatWrapped()
    {
        using TerminalTestHost host = NewTerminal();
        string text = new string('a', host.Control.Columns - 1) + "中文";
        host.FeedText(text);

        host.DragCells((0, 0), (1, 4));
        Assert.AreEqual(text, host.Control.GetSelectedText());
    }

    [TestMethod]
    public void AltDrag_OverSoftWrappedRows_StillBreaksEveryRow()
    {
        using TerminalTestHost host = NewTerminal();
        int cols = host.Control.Columns;
        string text = Base64(2 * cols);
        host.FeedText(text);

        host.DragCells((0, 0), (1, 3), KeyModifiers.Alt);
        Assert.AreEqual(
            string.Concat(text.AsSpan(0, 3), "\n", text.AsSpan(cols, 3)),
            host.Control.GetSelectedText());
    }

    [TestMethod]
    public void DoubleClick_SelectsAWordThatContinuesAcrossTheWrap()
    {
        using TerminalTestHost host = NewTerminal();
        string word = Base64(2 * host.Control.Columns);
        host.FeedText("id " + word + " tail");

        HeadlessDoubleClick.DoubleClick(host, host.CellPoint(1, 5));
        Assert.AreEqual(word, host.Control.GetSelectedText());
    }

    [TestMethod]
    public void GetBufferText_JoinsSoftWrappedRows()
    {
        using TerminalTestHost host = NewTerminal();
        string key = "ssh-rsa " + Base64(2 * host.Control.Columns);
        host.FeedText(key + "\r\nnext");

        Assert.AreEqual(
            key + Environment.NewLine + "next" + Environment.NewLine,
            host.Control.GetBufferText());
    }

    private static string Base64(int length)
    {
        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            sb.Append(Base64Chars[(i * 7) % Base64Chars.Length]);
        }
        return sb.ToString();
    }
}
