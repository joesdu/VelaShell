using System.Text;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

[TestClass]
[TestCategory("Search")]
public class BufferSearchTests
{
    private static TerminalEmulator Feed(params string[] lines)
    {
        var e = new TerminalEmulator(80, 24);
        e.Feed(Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        return e;
    }

    [TestMethod]
    public void CopyTextTo_MatchesGetText()
    {
        // FindAll 已改为逐行写进复用缓冲(不再每行 GetText() 造 string),
        // 这里锁住这条零分配路径与 GetText 的逐字等价 —— 含尾部裁剪、宽字符与组合标记。
        TerminalEmulator e = Feed(
            "plain ascii",
            "中文宽字符 mixed 混排",
            "é 组合标记",
            "",
            "trailing spaces then nothing");

        Span<char> buffer = stackalloc char[512];
        for (int row = 0; row < e.Screen.TotalRows; row++)
        {
            TerminalRow line = e.Screen.ViewLine(row);
            int written = line.CopyTextTo(buffer);
            Assert.IsGreaterThanOrEqualTo(0, written, $"第 {row} 行放不进 512 字符缓冲。");
            Assert.AreEqual(line.GetText(), new string(buffer[..written]), $"第 {row} 行两条路径产出不一致。");
        }
    }

    [TestMethod]
    public void CopyTextTo_ReturnsNegativeOne_WhenBufferTooSmall()
    {
        TerminalEmulator e = Feed("this line is definitely longer than eight characters");
        Span<char> tooSmall = stackalloc char[8];
        Assert.AreEqual(-1, e.Screen.ViewLine(0).CopyTextTo(tooSmall));
    }

    [TestMethod]
    public void FindAll_HandlesWideCharsAndCombiningMarks()
    {
        // 缓冲按 Columns*2 起步、命中 -1 才扩容,这条覆盖"一行字符数可能超过列数"的扩容分支。
        TerminalEmulator e = Feed("needle 中文中文中文 ééé needle");

        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindAll(e.Screen, "needle");

        Assert.HasCount(2, hits);
        Assert.AreEqual(0, hits[0].StartCol);
    }

    [TestMethod]
    public void FindAll_FindsHits_CaseInsensitive_WithPositions()
    {
        TerminalEmulator e = Feed("hello world", "no match here", "WORLD of Hello");

        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindAll(e.Screen, "world");

        Assert.HasCount(2, hits);
        Assert.AreEqual(0, hits[0].Row);
        Assert.AreEqual(6, hits[0].StartCol);
        Assert.AreEqual(2, hits[1].Row);
        Assert.AreEqual(0, hits[1].StartCol);
        Assert.AreEqual(5, hits[1].Length);
    }

    [TestMethod]
    public void FindAll_MultipleHitsPerLine()
    {
        TerminalEmulator e = Feed("ab ab ab");

        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindAll(e.Screen, "ab");

        Assert.HasCount(3, hits);
        Assert.AreEqual(0, hits[0].StartCol);
        Assert.AreEqual(3, hits[1].StartCol);
        Assert.AreEqual(6, hits[2].StartCol);
    }

    [TestMethod]
    public void FindAll_SearchesScrollback()
    {
        var e = new TerminalEmulator(80, 4); // tiny screen so early lines scroll out
        var sb = new StringBuilder();
        sb.Append("needle-in-history\r\n");
        for (int i = 0; i < 10; i++)
            sb.Append($"filler {i}\r\n");
        e.Feed(Encoding.UTF8.GetBytes(sb.ToString()));

        Assert.IsGreaterThan(0, e.Screen.ScrollbackCount, "line must have scrolled out");
        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindAll(e.Screen, "needle-in-history");
        Assert.HasCount(1, hits);
        Assert.AreEqual(0, hits[0].Row);
    }

    [TestMethod]
    public void FindAll_EmptyQuery_ReturnsNothing()
    {
        TerminalEmulator e = Feed("anything");
        Assert.IsEmpty(BufferSearch.FindAll(e.Screen, ""));
    }

    // ———————————————————— 命中坐标是屏幕列,不是字符下标 ————————————————————
    //
    // 渲染层拿 StartCol/Length 直接画高亮、拉选区。行文本里的字符下标与屏幕列在三种
    // 情形下会分道扬镳(宽字符、组合标记、代理对),纯 ASCII 上永远看不出来 ——
    // 上面那些用例正好全是 ASCII,所以这个错位一直没被发现。

    /// <summary>宽字符之后的匹配:列 = 字符下标 + 已经过的宽字符个数。</summary>
    [TestMethod]
    public void FindAll_AfterAWideChar_ReportsScreenColumnNotCharIndex()
    {
        TerminalEmulator e = Feed("中a");

        BufferSearchHit hit = BufferSearch.FindAll(e.Screen, "a").Single();

        // "中"占第 0、1 两列,"a" 的字符下标是 1、屏幕列是 2。
        Assert.AreEqual(2, hit.StartCol, "宽字符后面的命中被当成字符下标,高亮整体左移了一列。");
        Assert.AreEqual(1, hit.Length);
    }

    /// <summary>组合标记之后的匹配:列 = 字符下标 - 已经过的组合标记个数。</summary>
    [TestMethod]
    public void FindAll_AfterACombiningMark_ReportsScreenColumnNotCharIndex()
    {
        TerminalEmulator e = Feed("éx"); // e + 组合锐音符,合起来占一列

        BufferSearchHit hit = BufferSearch.FindAll(e.Screen, "x").Single();

        // 行文本是 e、U+0301、x 三个字符,x 的字符下标是 2、屏幕列是 1。
        Assert.AreEqual(1, hit.StartCol, "组合标记被当成占了一列,高亮整体右移了。");
    }

    /// <summary>命中项本身是宽字符时,两列都要盖住,不能只盖前半格。</summary>
    [TestMethod]
    public void FindAll_WideCharHit_SpansBothOfItsColumns()
    {
        TerminalEmulator e = Feed("ab中cd");

        BufferSearchHit hit = BufferSearch.FindAll(e.Screen, "中").Single();

        Assert.AreEqual(2, hit.StartCol);
        Assert.AreEqual(2, hit.Length, "宽字符命中只盖了一列,右半格漏色。");
    }

    /// <summary>跨越宽字符的多字符匹配:长度按列算,不是按字符数。</summary>
    [TestMethod]
    public void FindAll_HitSpanningWideChars_MeasuresLengthInColumns()
    {
        TerminalEmulator e = Feed("x中文y");

        BufferSearchHit hit = BufferSearch.FindAll(e.Screen, "中文").Single();

        Assert.AreEqual(1, hit.StartCol);
        Assert.AreEqual(4, hit.Length, "两个宽字符占四列,按字符数算只有二。");
    }

    /// <summary>行尾宽字符:结束列不能越过行宽,也不能漏掉尾格。</summary>
    [TestMethod]
    public void FindAll_WideCharAtEndOfLine_StaysWithinTheRow()
    {
        var e = new TerminalEmulator(4, 4);
        e.Feed(Encoding.UTF8.GetBytes("ab中")); // 恰好占满 4 列

        BufferSearchHit hit = BufferSearch.FindAll(e.Screen, "中").Single();

        Assert.AreEqual(2, hit.StartCol);
        Assert.AreEqual(2, hit.Length);
        Assert.IsLessThanOrEqualTo(4, hit.StartCol + hit.Length, "选区结束列越过了行宽。");
    }

    [TestMethod]
    public void FindVisible_SearchesOnlySuppliedRows_IncludingHistory()
    {
        var e = new TerminalEmulator(40, 3);
        e.Feed(Encoding.UTF8.GetBytes("needle\r\nneedle\r\nneedle\r\nneedle\r\nneedle"));

        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindVisible(e.Screen, "NEEDLE", [0, 3, -1]);

        Assert.AreSequenceEqual([0, 3], [.. hits.Select(hit => hit.Row)]);
        Assert.HasCount(5, BufferSearch.FindAll(e.Screen, "needle"));
    }

    [TestMethod]
    public void FindVisible_EmptyRowsOrQuery_HasNoMatches()
    {
        TerminalEmulator e = Feed("needle");
        Assert.IsEmpty(BufferSearch.FindVisible(e.Screen, "needle", []));
        Assert.IsEmpty(BufferSearch.FindVisible(e.Screen, "", [0]));
        Assert.IsEmpty(BufferSearch.FindVisible(e.Screen, "needle", [-1]));
    }

    /// <summary>
    /// 自动换行折开的相邻可见行接成一段再找,跨折行的命中按行切段;搜索栏用的 FindAll 不接,
    /// 它要按命中计数、逐个跳转。
    /// </summary>
    [TestMethod]
    public void FindVisible_JoinsSoftWrappedRows_AndSplitsTheHitPerRow()
    {
        var e = new TerminalEmulator(8, 4);
        // 8 列:"xxxxx ab" 正好占满第 0 行,"cdef" 折到第 1 行;第 2 行是一个不折行的 abcdef。
        e.Feed(Encoding.UTF8.GetBytes("xxxxx abcdef\r\nabcdef"));
        Assert.IsTrue(e.Screen.ViewLine(0).Wrapped, "前提:第 0 行确实是自动换行折下去的。");

        Assert.AreSequenceEqual(
            [new BufferSearchHit(0, 6, 2), new BufferSearchHit(1, 0, 4), new BufferSearchHit(2, 0, 6)], [.. BufferSearch.FindVisible(e.Screen, "ABCDEF", [0, 1, 2, 3])]);
        // 视口里不相邻(折叠藏掉了第 1 行)就不接。
        Assert.AreSequenceEqual(
            [new BufferSearchHit(2, 0, 6)], [.. BufferSearch.FindVisible(e.Screen, "abcdef", [0, 2, 3])]);
        Assert.HasCount(1, BufferSearch.FindAll(e.Screen, "abcdef"));
    }

    [TestMethod]
    public void FindVisible_PreservesUnicodeColumnsAndMultipleMatches()
    {
        TerminalEmulator e = Feed("hidden", "中e\u0301 中e\u0301");
        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindVisible(e.Screen, "中E\u0301", [1]);
        Assert.AreSequenceEqual(
            [new BufferSearchHit(1, 0, 3), new BufferSearchHit(1, 4, 3)], [.. hits]);
    }

    /// <summary>之前只断言了第一个命中的列 —— 而错位恰恰只在宽字符之后的那个命中上现形。</summary>
    [TestMethod]
    public void FindAll_SecondHitAfterWideRun_IsAlsoInScreenColumns()
    {
        TerminalEmulator e = Feed("needle 中文中文中文 needle");

        IReadOnlyList<BufferSearchHit> hits = BufferSearch.FindAll(e.Screen, "needle");

        Assert.HasCount(2, hits);
        Assert.AreEqual(0, hits[0].StartCol);
        // "needle"(6) + " "(1) + 六个宽字符(12) + " "(1) = 20 列。
        Assert.AreEqual(20, hits[1].StartCol);
    }

    [TestMethod]
    public void FindMatches_JoinsSoftWrappedLinesAsSingleLogicalMatch()
    {
        var e = new TerminalEmulator(8, 4);
        // "xxxxx ab" 占第 0 行(Wrapped=true),"cdef" 折到第 1 行;第 2 行是不折行的 "abcdef"。
        e.Feed(Encoding.UTF8.GetBytes("xxxxx abcdef\r\nabcdef"));
        Assert.IsTrue(e.Screen.ViewLine(0).Wrapped);

        BufferSearchResult res = BufferSearch.FindMatches(e.Screen, "abcdef");
        Assert.IsFalse(res.RegexError);
        Assert.HasCount(2, res.Matches);

        // 第一处逻辑命中跨 0、1 两行,但只计为 1 次命中!
        BufferSearchMatch wrapped = res.Matches[0];
        Assert.AreEqual(0, wrapped.FirstRow);
        Assert.AreEqual(1, wrapped.LastRow);
        Assert.AreSequenceEqual(
            [new BufferSearchHit(0, 6, 2), new BufferSearchHit(1, 0, 4)],
            [.. wrapped.Segments]);

        // 第二处位于第 2 行单段
        BufferSearchMatch plain = res.Matches[1];
        Assert.AreEqual(2, plain.FirstRow);
        Assert.AreSequenceEqual([new BufferSearchHit(2, 0, 6)], [.. plain.Segments]);
    }

    [TestMethod]
    public void FindMatches_SupportsMatchCase_WholeWord_AndRegex()
    {
        TerminalEmulator e = Feed("error ERROR error_code err 404 500");

        // 区分大小写
        BufferSearchResult caseSensitive = BufferSearch.FindMatches(e.Screen, "ERROR", new BufferSearchOptions(MatchCase: true));
        Assert.HasCount(1, caseSensitive.Matches);
        Assert.AreEqual(6, caseSensitive.Matches[0].Primary.StartCol);

        // 全字匹配:命中 "error" 与 "ERROR",跳过 "error_code" 里的 "error"
        BufferSearchResult wholeWord = BufferSearch.FindMatches(e.Screen, "error", new BufferSearchOptions(WholeWord: true));
        Assert.HasCount(2, wholeWord.Matches);
        Assert.AreSequenceEqual([0, 6], [.. wholeWord.Matches.Select(m => m.Primary.StartCol)]);

        // 正则匹配数字状态码
        BufferSearchResult regexRes = BufferSearch.FindMatches(e.Screen, @"\b[45]\d{2}\b", new BufferSearchOptions(UseRegex: true));
        Assert.IsFalse(regexRes.RegexError);
        Assert.HasCount(2, regexRes.Matches);

        // 非法正则不抛异常,返回 RegexError=true
        BufferSearchResult badRegex = BufferSearch.FindMatches(e.Screen, "[unclosed", new BufferSearchOptions(UseRegex: true));
        Assert.IsTrue(badRegex.RegexError);
        Assert.IsEmpty(badRegex.Matches);
    }

    [TestMethod]
    public void Navigator_SelectInitialIndex_StartsFromViewportAnchorAndWrapsToTop()
    {
        BufferSearchMatch[] matches =
        [
            new([new BufferSearchHit(2, 0, 3)]),
            new([new BufferSearchHit(10, 0, 3)]),
            new([new BufferSearchHit(25, 0, 3)]),
            new([new BufferSearchHit(40, 0, 3)])
        ];

        Assert.AreEqual(0, BufferSearchNavigator.SelectInitialIndex(matches, anchorRow: 0));
        Assert.AreEqual(1, BufferSearchNavigator.SelectInitialIndex(matches, anchorRow: 10));
        Assert.AreEqual(2, BufferSearchNavigator.SelectInitialIndex(matches, anchorRow: 11));
        Assert.AreEqual(3, BufferSearchNavigator.SelectInitialIndex(matches, anchorRow: 30));
        // 锚点下方已无命中 → 自动回绕到第 0 条
        Assert.AreEqual(0, BufferSearchNavigator.SelectInitialIndex(matches, anchorRow: 41));
        Assert.AreEqual(-1, BufferSearchNavigator.SelectInitialIndex([], anchorRow: 10));
    }

    [TestMethod]
    public void Navigator_Step_ReportsWrapAroundAtBothEnds()
    {
        Assert.AreEqual(new BufferSearchNavigator.StepResult(1, false), BufferSearchNavigator.Step(0, 3, +1));
        Assert.AreEqual(new BufferSearchNavigator.StepResult(0, true), BufferSearchNavigator.Step(2, 3, +1));
        Assert.AreEqual(new BufferSearchNavigator.StepResult(2, true), BufferSearchNavigator.Step(0, 3, -1));
        // 只有 1 处命中不算跨项回绕
        Assert.AreEqual(new BufferSearchNavigator.StepResult(0, false), BufferSearchNavigator.Step(0, 1, +1));
    }

    [TestMethod]
    public void Navigator_ReconcileIndexAfterBufferUpdate_TracksSameHitAcrossScrollbackEviction()
    {
        var oldMatches = new BufferSearchMatch[]
        {
            new([new BufferSearchHit(5, 0, 4)]),
            new([new BufferSearchHit(50, 12, 4)]),
            new([new BufferSearchHit(80, 0, 4)])
        };
        // 回滚区淘汰了 10 行:原第 50 行前移到第 40 行,且末尾新增第 95 行命中。
        var newMatches = new BufferSearchMatch[]
        {
            new([new BufferSearchHit(40, 12, 4)]),
            new([new BufferSearchHit(70, 0, 4)]),
            new([new BufferSearchHit(95, 0, 4)])
        };

        int reconciled = BufferSearchNavigator.ReconcileIndexAfterBufferUpdate(
            oldMatches,
            oldIndex: 1,
            newMatches,
            anchorRow: 45,
            evictedDelta: 10);
        Assert.AreEqual(0, reconciled, "原第 50 行列 12 的命中前移 10 行后应仍对准新集合中的第 40 行列 12");
    }

    [TestMethod]
    public void TerminalScreen_EvictedScrollbackCount_TracksHeadEvictions()
    {
        var e = new TerminalEmulator(40, 3);
        e.Screen.MaxScrollback = 5;
        for (int i = 0; i < 12; i++)
        {
            e.Feed(Encoding.UTF8.GetBytes($"line {i}\r\n"));
        }
        Assert.IsGreaterThan(0L, e.Screen.EvictedScrollbackCount);
        long beforeClear = e.Screen.EvictedScrollbackCount;
        int held = e.Screen.ScrollbackCount;
        e.Screen.ClearScrollback();
        Assert.AreEqual(beforeClear + held, e.Screen.EvictedScrollbackCount);
    }

    [TestMethod]
    public void GutterFoldModel_UnfoldContaining_ExpandsRegionHidingTargetRow()
    {
        TerminalEmulator e = Feed("cmd 1", "out 1", "out 2", "cmd 2", "out 3");
        var fold = new GutterFoldModel();
        Assert.IsTrue(fold.FoldRegion(e.Screen, anchorAbs: 0, firstAbs: 0, lastAbs: 2));
        Assert.AreEqual(1, fold.Count);

        // 折叠头自身(0)可见,不展开;未折叠行(4)不展开
        Assert.IsFalse(fold.UnfoldContaining(e.Screen, 0));
        Assert.IsFalse(fold.UnfoldContaining(e.Screen, 4));
        Assert.AreEqual(1, fold.Count);

        // 藏在折叠块内的第 1 行必须触发自动展开
        Assert.IsTrue(fold.UnfoldContaining(e.Screen, 1));
        Assert.AreEqual(0, fold.Count);
    }
}
