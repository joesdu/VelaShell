using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

[TestClass]
[TestCategory("SelectionMatchHighlight")]
public sealed class SelectionMatchHighlightTests
{
    [TestMethod]
    public void Drag_HighlightsCaseInsensitiveSubstrings_WithoutChangingCopy() =>
        Run("error terror ERROR\r\nerror", host =>
        {
            Drag(host, (0, 0), (0, 5));
            Assert.HasCount(4, host.Control.SelectionMatchesForTest);
            Assert.AreEqual("error", host.Control.GetSelectedText());
            Assert.AreEqual(7, host.Control.SelectionMatchesForTest[1].StartCol);
        });

    [TestMethod]
    public void DoubleClick_HighlightsAllWords() =>
        Run("alpha alpha\r\nALPHA", host =>
        {
            HeadlessDoubleClick.DoubleClick(host, host.CellPoint(0, 2));
            host.RenderFrame();
            Assert.AreEqual("alpha", host.Control.GetSelectedText());
            Assert.HasCount(3, host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void PhraseAndTrailingSpace_AreMatchedExactly_NotTrimmedForCopy() =>
        Run("foo bar foo bar\r\nfooX foo foo", host =>
        {
            Drag(host, (0, 0), (0, 7));
            Assert.HasCount(2, host.Control.SelectionMatchesForTest);
            Drag(host, (1, 5), (1, 9));
            Assert.AreEqual("foo", host.Control.GetSelectedText());
            Assert.IsTrue(host.Control.SelectionMatchesForTest.All(hit => hit.Length == 4));
            Assert.DoesNotContain(hit => hit.Row == 1 && hit.StartCol == 0, host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void ExplicitTrailingSpaces_RemainPartOfTheQuery() =>
        Run("foo \r\nfoo \r\nfoo", host =>
        {
            Drag(host, (0, 0), (0, 4));
            Assert.AreSequenceEqual([0, 1], [.. host.Control.SelectionMatchesForTest.Select(hit => hit.Row)]);
        });

    [TestMethod]
    public void DragPastEndOfLine_MatchesTheWrittenText() =>
        Run("error: disk full\r\nlog: error: disk full\r\nerror: disk", host =>
        {
            Drag(host, (0, 0), (0, 30));
            Assert.AreEqual("error: disk full", host.Control.GetSelectedText());
            Assert.AreSequenceEqual(
                [new BufferSearchHit(0, 0, 16), new BufferSearchHit(1, 5, 16)],
                [.. host.Control.SelectionMatchesForTest]);
        });

    [TestMethod]
    public void SingleCharacter_OnlyMatchesAsAWholeWord() =>
        Run("x = a + a; alpha", host =>
        {
            Drag(host, (0, 12), (0, 13));
            Assert.AreEqual("l", host.Control.GetSelectedText());
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);

            HeadlessDoubleClick.DoubleClick(host, host.CellPoint(0, 4));
            host.RenderFrame();
            Assert.AreEqual("a", host.Control.GetSelectedText());
            Assert.AreSequenceEqual(
                [new BufferSearchHit(0, 4, 1), new BufferSearchHit(0, 8, 1)],
                [.. host.Control.SelectionMatchesForTest]);
        });

    [TestMethod]
    public void DoubleClickWrappedWord_MatchesAcrossTheSoftWrap() =>
        Run("", host =>
        {
            int cols = host.Control.Columns;
            host.FeedText($"{new string('x', cols - 3)} abcdef\r\nabcdef zz");
            HeadlessDoubleClick.DoubleClick(host, host.CellPoint(1, 1));
            host.RenderFrame();
            Assert.AreEqual("abcdef", host.Control.GetSelectedText());
            Assert.AreSequenceEqual(
                [new BufferSearchHit(0, cols - 2, 2), new BufferSearchHit(1, 0, 4), new BufferSearchHit(2, 0, 6)],
                [.. host.Control.SelectionMatchesForTest]);
        });

    [TestMethod]
    public void UnicodeSelection_IncludesCombiningMarksAndWideColumns() =>
        Run("中e\u0301 中e\u0301", host =>
        {
            Drag(host, (0, 0), (0, 3));
            Assert.AreSequenceEqual(
                [new BufferSearchHit(0, 0, 3), new BufferSearchHit(0, 4, 3)],
                [.. host.Control.SelectionMatchesForTest]);
        });

    [TestMethod]
    public void NewSelectionAndClick_ReplaceThenClearMatches() =>
        Run("alpha alpha beta beta", host =>
        {
            Drag(host, (0, 0), (0, 5));
            Drag(host, (0, 12), (0, 16));
            Assert.HasCount(2, host.Control.SelectionMatchesForTest);
            Assert.IsTrue(host.Control.SelectionMatchesForTest.All(hit => hit.Length == 4));

            (float x, float y) = host.CellPoint(1, 1);
            host.PointerDown(x, y);
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            host.PointerUp(x, y);
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void ComplexAndWhitespaceSelections_DoNotActivateMatches() =>
        Run("alpha alpha\r\nalpha alpha", host =>
        {
            Drag(host, (0, 1), (0, 5), KeyModifiers.Alt);
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            Drag(host, (0, 0), (1, 5));
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            Drag(host, (1, 0), (1, 5));
            Drag(host, (0, 0), (0, 5), KeyModifiers.Control | KeyModifiers.Shift);
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            Assert.AreEqual("alpha\nalpha", host.Control.GetSelectedText());
            Drag(host, (2, 0), (2, 4));
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void ShiftExtension_ReplacesMatchQuery() =>
        Run("foo bar foo bar", host =>
        {
            Drag(host, (0, 0), (0, 3));
            (float x, float y) = host.CellPoint(0, 7);
            host.Click(x, y, button: 0, modifiers: KeyModifiers.Shift);
            host.RenderFrame();
            Assert.AreEqual("foo bar", host.Control.GetSelectedText());
            Assert.HasCount(2, host.Control.SelectionMatchesForTest);
            Assert.AreEqual(7, host.Control.SelectionMatchesForTest[0].Length);
        });

    [TestMethod]
    public void OutputUpdates_AreCoalescedUntilRender_AndIdleRenderDoesNotSearch() =>
        Run("alpha alpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            int count = host.Control.SelectionMatchRefreshCountForTest;
            host.Control.Feed(Encoding.UTF8.GetBytes("\r\nalpha"));
            host.Control.Feed(Encoding.UTF8.GetBytes(" alpha"));
            Assert.AreEqual(count, host.Control.SelectionMatchRefreshCountForTest);
            host.RenderFrame();
            Assert.HasCount(4, host.Control.SelectionMatchesForTest);
            Assert.AreEqual(count + 1, host.Control.SelectionMatchRefreshCountForTest);
            host.Control.InvalidateTerminal();
            host.RenderFrame();
            Assert.AreEqual(count + 1, host.Control.SelectionMatchRefreshCountForTest);
        });

    [TestMethod]
    public void Scrolling_SearchesOnlyVisibleRows() =>
        Run("", host =>
        {
            int rows = host.Control.Rows;
            host.FeedText(string.Join("\r\n", Enumerable.Repeat("alpha", rows * 3)));
            Drag(host, (0, 0), (0, 5));
            Assert.HasCount(rows, host.Control.SelectionMatchesForTest);
            Assert.IsTrue(host.Control.SelectionMatchesForTest.All(hit => hit.Row >= host.Control.ViewportRow));
            host.Control.ScrollOffset = host.Control.MaxScrollOffset;
            host.RenderFrame();
            Assert.HasCount(rows, host.Control.SelectionMatchesForTest);
            Assert.AreEqual(0, host.Control.SelectionMatchesForTest[0].Row);
        });

    [TestMethod]
    public void Folding_ExcludesHiddenRowsAndUpdatesWhenExpanded() =>
        Run("alpha\r\nalpha\r\nalpha\r\nalpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            host.Click((float)(host.Control.GutterForTest.FoldLeft + 2), (float)(3 * host.Control.CellHeightForTest + 2));
            host.RenderFrame();
            Assert.AreEqual(1, host.Control.FoldCountForTest);
            Assert.IsLessThan(4, host.Control.SelectionMatchesForTest.Count);

            host.Click((float)(host.Control.GutterForTest.FoldLeft + 2), 2f);
            host.RenderFrame();
            Assert.HasCount(4, host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void SearchHighlights_AreIndependent_AndNavigationDoesNotStartSelectionMatching() =>
        Run("alpha alpha beta", host =>
        {
            host.Control.SetSearchHighlights([new(0, 12, 4)], 0);
            Drag(host, (0, 0), (0, 5));
            host.Control.ClearSearchHighlights();
            host.RenderFrame();
            Assert.HasCount(2, host.Control.SelectionMatchesForTest);

            host.Control.ShowHit(new(0, 12, 4));
            host.RenderFrame();
            Assert.AreEqual("beta", host.Control.GetSelectedText());
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void CopyOnSelect_AndCtrlC_PreserveOriginalCopySemantics() =>
        Run("alpha alpha", host =>
        {
            host.Control.CopyOnSelect = true;
            Drag(host, (0, 0), (0, 5));
            Assert.AreEqual("alpha", host.Control.GetSelectedText());
            Assert.HasCount(2, host.Control.SelectionMatchesForTest);
            Assert.IsTrue(host.Control.TryCopyOnCtrlC());
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            Assert.AreEqual("", host.Control.GetSelectedText());
        });

    [TestMethod]
    public void InputResizeAndScreenSwitch_ClearMatches() =>
        Run("alpha alpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            host.Control.WriteTextInput("x");
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);

            Drag(host, (0, 0), (0, 5));
            host.FeedText("\e[?1049h");
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);

            host.FeedText("\e[?1049l");
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);

            Drag(host, (0, 0), (0, 5));
            host.Control.Resize(host.Control.Columns + 1, host.Control.Rows);
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void LegacyWriteInput_ClearsSelectionMatches() =>
        Run("alpha alpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            host.Control.WriteInput("x"u8.ToArray());
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
            Assert.AreEqual("", host.Control.GetSelectedText());
        });

    [TestMethod]
    public void BatchedScreenRoundTrip_ClearsMatchesEvenWhenFinalScreenIsTheSame() =>
        Run("alpha alpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            host.Control.Feed("\e[?1049h\e[?1049l"u8.ToArray());
            host.RenderFrame();
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void ImeCompositionFromHistory_ClearsMatchesBeforeReturningToLiveScreen() =>
        Run("", host =>
        {
            host.Control.Focus();
            host.FeedText(string.Join("\r\n", Enumerable.Repeat("alpha", host.Control.Rows * 2)));
            host.Control.ScrollOffset = host.Control.MaxScrollOffset;
            host.RenderFrame();
            Drag(host, (0, 0), (0, 5));
            Assert.IsNotEmpty(host.Control.SelectionMatchesForTest);

            host.Ime.SimulateCompositionUpdate("ni", 2);
            host.RenderFrame();
            Assert.AreEqual(0, host.Control.ScrollOffset);
            Assert.IsEmpty(host.Control.SelectionMatchesForTest);
        });

    [TestMethod]
    public void WheelAtScrollBoundary_DoesNotRescanUnchangedViewport() =>
        Run("alpha alpha", host =>
        {
            Drag(host, (0, 0), (0, 5));
            int refreshes = host.Control.SelectionMatchRefreshCountForTest;
            (float x, float y) = host.CellPoint(0, 2);
            host.Wheel(x, y, -1);
            host.RenderFrame();
            Assert.AreEqual(refreshes, host.Control.SelectionMatchRefreshCountForTest);
        });

    private static void Run(string text, Action<TerminalTestHost> body)
    {
        var control = new VelaTerminalControl
        {
            CopyOnSelect = false,
            CursorBlink = false,
            ShowFoldMarker = true,
            CtrlCCopiesWhenSelected = true,
        };
        using var host = TerminalTestHost.Create(control);
        if (text.Length > 0)
        {
            host.FeedText(text);
        }
        body(host);
    }

    private static void Drag(
        TerminalTestHost host,
        (int Row, int Col) from,
        (int Row, int Col) to,
        KeyModifiers modifiers = KeyModifiers.None)
    {
        host.DragCells(from, to, modifiers);
        host.RenderFrame();
    }
}
