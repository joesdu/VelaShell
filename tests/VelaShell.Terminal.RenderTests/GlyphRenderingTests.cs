using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 终端渲染命令（<see cref="DisplayList" />）的端到端回归：
/// 验证文本 <see cref="TextSpanRun" /> 批处理、SGR 2 暗淡混色、备用屏局部重绘、
/// 制表符/方块元素无缝矢量几何与失焦光标形状。
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class GlyphRenderingTests
{
    private static RenderTestHost ShowTerminal(string text, double lineHeight = 1.0, string cursorStyle = "bar", float width = 640f)
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
            LineHeight = lineHeight,
            CursorStyle = cursorStyle,
        };
        RenderTestHost host = RenderTestHost.Create(control, width: width);
        if (text.Length > 0)
        {
            host.FeedText(text);
        }
        return host;
    }

    [TestMethod]
    public void PlainText_IsActuallyRasterized()
    {
        using RenderTestHost withTextHost = ShowTerminal("hello world");
        IReadOnlyList<RecordedDrawCommand> withText = withTextHost.RenderFrame();

        using RenderTestHost blankHost = ShowTerminal("");
        IReadOnlyList<RecordedDrawCommand> blank = blankHost.RenderFrame();

        List<RecordedDrawCommand> textCmds = [.. withText.Where(c => c.Kind == DisplayListCommandKind.DrawText)];
        List<RecordedDrawCommand> blankTextCmds = [.. blank.Where(c => c.Kind == DisplayListCommandKind.DrawText)];

        Assert.IsEmpty(blankTextCmds, "空屏不应发出任何 DrawText 指令。");
        Assert.HasCount(1, textCmds, "单行纯文本应合批为一条 DrawText 指令。");
        Assert.AreEqual("hello world", textCmds[0].Text);
        Assert.IsNotNull(textCmds[0].TextStyle?.Spans);
        Assert.HasCount(1, textCmds[0].TextStyle!.Spans!);
        Assert.AreEqual("hello world", textCmds[0].TextStyle!.Spans![0].Text);
        Assert.IsGreaterThan(0u, textCmds[0].TextStyle!.Spans![0].ColorRgba >> 24);
    }

    [TestMethod]
    public void FaintText_BlendsOnlyTheForeground_UntilNormalIntensity()
    {
        const string colors = "\e[38;2;220;180;140;48;2;20;40;60m";
        using RenderTestHost host = ShowTerminal("\e[?25l" + colors + "Sessions \e[2mIssues\e[22m Gists");
        IReadOnlyList<RecordedDrawCommand> actual = host.RenderFrame();

        // 同一位置显式给出前景色与背景色的中点色作参照。
        host.FeedText("\r" + colors + "Sessions \e[38;2;120;110;100mIssues" + colors + " Gists");
        IReadOnlyList<RecordedDrawCommand> expected = host.RenderFrame();

        AssertSameDisplaySequence(expected, actual);
    }

    [TestMethod]
    public void ManyStyledRuns_AllRasterize_SoBufferReuseDoesNotCorruptEarlierRuns()
    {
        var many = new StringBuilder();
        for (int i = 0; i < 12; i++)
        {
            many.Append("\e[3").Append((char)('1' + (i % 7))).Append('m');
            many.Append(i % 2 == 0 ? "\e[1m" : "\e[22m");
            many.Append("SEGMENT");
        }
        many.Append("\e[0m");

        using RenderTestHost host = ShowTerminal(many.ToString(), width: 960f);
        IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();

        RecordedDrawCommand textCmd = cmds.Single(c => c.Kind == DisplayListCommandKind.DrawText);
        IReadOnlyList<TextSpanRun>? spans = textCmd.TextStyle?.Spans;
        Assert.IsNotNull(spans);
        Assert.HasCount(12, spans, "12 段不同样式的文本应完整保留为 12 个独立 TextSpanRun。");
        for (int i = 0; i < 12; i++)
        {
            Assert.AreEqual("SEGMENT", spans[i].Text, $"第 {i} 段文本不得被后续复用缓冲覆写。");
            Assert.AreEqual(i % 2 == 0 ? 700 : 400, spans[i].FontWeight);
        }
    }

    [TestMethod]
    public void AlternateScreen_EditRedrawsOnlyOneBand_AndMatchesFullRender()
    {
        const string text = "\x1b[?25l\x1b[2;1H\x1b[34;43mworker\x1b[6;3Hsecond\x1b[10;2Hthird";
        const string edit = "\x1b[6;3H\x1b[31mZ";
        using RenderTestHost host = ShowTerminal("");

        host.FeedText(text);
        IReadOnlyList<RecordedDrawCommand> initial = host.RenderFrame();
        host.FeedText(edit);
        IReadOnlyList<RecordedDrawCommand> edited = host.RenderFrame();
        Assert.AreNotEqual(DescribeSequence(initial), DescribeSequence(edited));

        host.FeedText("\x1b[0m\x1b[?1049h" + text);
        IReadOnlyList<RecordedDrawCommand> alternateInitial = host.RenderFrame();
        AssertSameDisplaySequence(initial, alternateInitial);
        int before = host.Control.AlternateBandRenderCountForTest;
        Assert.IsGreaterThan(1, before, "进入备用屏首帧应绘制多个分带。");

        host.FeedText(edit);
        IReadOnlyList<RecordedDrawCommand> alternateEdited = host.RenderFrame();
        AssertSameDisplaySequence(edited, alternateEdited);
        Assert.AreEqual(before + 1, host.Control.AlternateBandRenderCountForTest, "只改第 6 行应只重绘 1 个分带。");

        host.FeedText("\x1b[?1049l");
        AssertSameDisplaySequence(edited, host.RenderFrame());
    }

    [TestMethod]
    public void RepeatedRepaints_KeepRasterizingText()
    {
        using RenderTestHost host = ShowTerminal("persistent text across frames");
        IReadOnlyList<RecordedDrawCommand> first = host.RenderFrame();
        Assert.IsTrue(first.Any(c => c.Kind == DisplayListCommandKind.DrawText && c.Text == "persistent text across frames"));

        for (int frame = 0; frame < 5; frame++)
        {
            host.Control.InvalidateTerminal();
            IReadOnlyList<RecordedDrawCommand> next = host.RenderFrame();
            AssertSameDisplaySequence(first, next);
        }
    }

    [TestMethod]
    public void CopilotInputBox_HalfBlocksAndHeavyRail_HaveNoVerticalSeams_EvenWithTallLineHeight()
    {
        const string inputBox =
            "\e[?25l" +
            "\e[38;2;0;205;0m\u257B\e[38;2;31;34;38m\u2584\u2584\u2584\u2584\u2584\u2584\e[0m\r\n" +
            "\e[38;2;0;205;0m\u2503\e[48;2;31;34;38m      \e[0m\r\n" +
            "\e[38;2;0;205;0m\u2579\e[38;2;31;34;38m\u2580\u2580\u2580\u2580\u2580\u2580\e[0m";

        using RenderTestHost host = ShowTerminal(inputBox, lineHeight: 1.4);
        IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();

        uint green = 0xFF00CD00u;
        uint gray = 0xFF1F2226u;

        // 收集所有绿色竖条（╻┃╹）与灰色填充（▄ / 行1背景 / ▀）在世界坐标里的纵向区间 [minY, maxY]。
        List<(float MinY, float MaxY)> greenIntervals = [];
        List<(float MinY, float MaxY)> grayIntervals = [];

        foreach (RecordedDrawCommand cmd in cmds)
        {
            if (cmd.Kind == DisplayListCommandKind.DrawPath)
            {
                (float minY, float maxY) = PathWorldYBounds(cmd);
                if (cmd.VectorPath.FillRgba == green)
                {
                    greenIntervals.Add((minY, maxY));
                }
                else if (cmd.VectorPath.FillRgba == gray)
                {
                    grayIntervals.Add((minY, maxY));
                }
            }
            else if (cmd.Kind == DisplayListCommandKind.DrawRect && cmd.ColorRgba == gray)
            {
                grayIntervals.Add((cmd.WorldRect.Y, cmd.WorldRect.Bottom));
            }
        }

        Assert.HasCount(3, greenIntervals, "三行应分别画出 ╻、┃、╹ 三段绿色竖条。");
        Assert.IsGreaterThanOrEqualTo(3, grayIntervals.Count, "三行应画出 ▄、背景矩形、▀。");

        (float greenTop, float greenBottom) = AssertContiguousVerticalCoverage(greenIntervals, "绿色竖条 ╻┃╹");
        (float grayTop, float grayBottom) = AssertContiguousVerticalCoverage(grayIntervals, "灰色输入框 ▄/背景/▀");

        Assert.IsGreaterThan(0f, greenTop, "第 0 行的 ╻ 应从单元格下半段起笔。");
        Assert.AreEqual(grayTop, greenTop, 1e-3f, "╻ 顶部应与同行 ▄ 顶部像素级平齐。");
        Assert.AreEqual(grayBottom, greenBottom, 1e-3f, "╹ 底部应与同行 ▀ 底部像素级平齐。");
        Assert.IsGreaterThan((float)(host.Control.CellHeightForTest * 1.5), grayBottom - grayTop, "输入框总高度应接近 2 行。");
    }

    [TestMethod]
    public void BoxDrawingAndBlockElements_AllCodePointsRasterizeCleanly()
    {
        var sb = new StringBuilder("\e[?25l");
        for (int cp = 0x2500; cp <= 0x259F; cp++)
        {
            sb.Append((char)cp);
            if ((cp - 0x2500 + 1) % 32 == 0)
            {
                sb.Append("\r\n");
            }
        }

        using RenderTestHost host = ShowTerminal(sb.ToString());
        IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();
        List<RecordedDrawCommand> pathCmds = [.. cmds.Where(c => c.Kind == DisplayListCommandKind.DrawPath)];

        Assert.HasCount(160, pathCmds, "全部 160 个制表符与方块字符都应以矢量路径发出。");
        foreach (RecordedDrawCommand cmd in pathCmds)
        {
            Assert.IsNotNull(cmd.VectorPath.Path);
            Assert.IsGreaterThan(0, cmd.VectorPath.Path.VerbCount);
            bool hasInk = (cmd.VectorPath.FillRgba >> 24) != 0
                || ((cmd.VectorPath.StrokeRgba >> 24) != 0 && cmd.VectorPath.StrokeWidth > 0f);
            Assert.IsTrue(hasInk, "每个矢量制表符必须具备可见填充或描边。");
        }
    }

    [TestMethod]
    public void UnfocusedCursor_PreservesBarAndUnderlineShapes_WhileBlockStaysHollow()
    {
        static (IReadOnlyList<RecordedDrawCommand> Commands, LayoutRect Cell) CaptureUnfocused(string style)
        {
            using RenderTestHost host = ShowTerminal("", cursorStyle: style);
            Assert.IsFalse(host.Control.IsFocused);
            IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();
            return (cmds, host.Control.CellRectForTest(0, 0));
        }

        (IReadOnlyList<RecordedDrawCommand> barCmds, LayoutRect barCell) = CaptureUnfocused("bar");
        RecordedDrawCommand barCursor = barCmds.Last(c => c.Kind == DisplayListCommandKind.DrawRect && c.WorldRect.Width < 100f);
        Assert.IsLessThan(barCell.Width / 2f, barCursor.WorldRect.Width, "失焦 bar 光标应保持细竖线。");
        Assert.IsGreaterThan(barCell.Height / 2f, barCursor.WorldRect.Height, "失焦 bar 光标应占满行高。");
        Assert.IsLessThan(0xFFu, barCursor.ColorRgba >> 24, "失焦 bar 光标应使用柔和半透明色。");

        (IReadOnlyList<RecordedDrawCommand> ulCmds, LayoutRect ulCell) = CaptureUnfocused("underline");
        RecordedDrawCommand ulCursor = ulCmds.Last(c => c.Kind == DisplayListCommandKind.DrawRect && c.WorldRect.Height < 100f);
        Assert.IsLessThan(ulCell.Height / 2f, ulCursor.WorldRect.Height, "失焦 underline 光标应保持底部横线。");
        Assert.IsGreaterThan(ulCell.Width / 2f, ulCursor.WorldRect.Width, "失焦 underline 光标应占满格宽。");
        Assert.IsLessThan(0xFFu, ulCursor.ColorRgba >> 24);

        (IReadOnlyList<RecordedDrawCommand> blkCmds, LayoutRect blkCell) = CaptureUnfocused("block");
        List<RecordedDrawCommand> blkBorders = [.. blkCmds.Where(c => c.Kind == DisplayListCommandKind.DrawBorderRRect)];
        Assert.HasCount(1, blkBorders, "失焦 block 光标应画空心边框。");
        Assert.AreEqual(blkCell.Width, blkBorders[0].WorldRect.Width, 0.5f);
        Assert.AreEqual(blkCell.Height, blkBorders[0].WorldRect.Height, 0.5f);
        Assert.IsFalse(
            blkCmds.Any(c => c.Kind == DisplayListCommandKind.DrawRect && c.WorldRect.Width <= blkCell.Width + 1f && c.WorldRect.Height <= blkCell.Height + 1f),
            "失焦 block 光标内部应为空心，不应绘制实心填充矩形。");
    }

    [TestMethod]
    public void MixedCjkAndAscii_AnchorsSubsequentAsciiToExactCellColumns()
    {
        using RenderTestHost host = ShowTerminal("root@观星云:/root/国产# echo hello-world-long-command", width: 960f);
        IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();
        List<RecordedDrawCommand> textCmds = [.. cmds.Where(c => c.Kind == DisplayListCommandKind.DrawText)];

        // root@(0..4) + 观(5..6) + 星(7..8) + 云(9..10) + :/root/(11..17) + 国(18..19) + 产(20..21) + # echo...(22..52)
        RecordedDrawCommand middleAscii = textCmds.Single(c => c.Text == ":/root/");
        RecordedDrawCommand tailAscii = textCmds.Single(c => c.Text == "# echo hello-world-long-command");
        float originX = (float)(host.Control.ContentPadding + host.Control.GutterForTest.TotalWidth);

        Assert.AreEqual(originX + host.Control.CellRectForTest(11, 0).X, middleAscii.WorldRect.X, 0.51f, "宽字符后的 ASCII 必须重锚定到第 11 列。");
        Assert.AreEqual(originX + host.Control.CellRectForTest(22, 0).X, tailAscii.WorldRect.X, 0.51f, "第二段中文后的命令行必须重锚定到第 22 列。");
        Assert.AreEqual(53, host.Control.CursorCol);
    }

    private static (float MinY, float MaxY) PathWorldYBounds(RecordedDrawCommand cmd)
    {
        VectorPathLayer layer = cmd.VectorPath;
        float sy = layer.ViewBoxHeight > 0f ? cmd.WorldRect.Height / layer.ViewBoxHeight : 1f;
        ReadOnlySpan<float> pts = layer.Path.Points;
        float minY = float.MaxValue;
        float maxY = float.MinValue;
        for (int i = 1; i < pts.Length; i += 2)
        {
            float wy = cmd.WorldRect.Y + (pts[i] - layer.ViewBoxY) * sy;
            if (wy < minY) minY = wy;
            if (wy > maxY) maxY = wy;
        }
        return (minY, maxY);
    }

    private static (float Top, float Bottom) AssertContiguousVerticalCoverage(List<(float MinY, float MaxY)> intervals, string label)
    {
        intervals.Sort((a, b) => a.MinY.CompareTo(b.MinY));
        float top = intervals[0].MinY;
        float bottom = intervals[0].MaxY;
        for (int i = 1; i < intervals.Count; i++)
        {
            Assert.IsLessThanOrEqualTo(bottom + 1e-3f, intervals[i].MinY, $"{label} 在 y={bottom} 与 y={intervals[i].MinY} 之间出现纵向接缝。");
            if (intervals[i].MaxY > bottom)
            {
                bottom = intervals[i].MaxY;
            }
        }
        return (top, bottom);
    }

    private static void AssertSameDisplaySequence(IReadOnlyList<RecordedDrawCommand> expected, IReadOnlyList<RecordedDrawCommand> actual) =>
        Assert.AreEqual(DescribeSequence(expected), DescribeSequence(actual));

    private static string DescribeSequence(IReadOnlyList<RecordedDrawCommand> commands)
    {
        var sb = new StringBuilder();
        foreach (RecordedDrawCommand cmd in commands)
        {
            sb.Append(cmd.Kind).Append('@')
              .Append(cmd.WorldRect.X.ToString("F2")).Append(',')
              .Append(cmd.WorldRect.Y.ToString("F2")).Append(',')
              .Append(cmd.WorldRect.Width.ToString("F2")).Append('x')
              .Append(cmd.WorldRect.Height.ToString("F2")).Append(':')
              .Append(cmd.ColorRgba.ToString("X8")).Append(':');
            if (cmd.Text is not null)
            {
                sb.Append('[').Append(cmd.Text).Append(']');
            }
            if (cmd.TextStyle?.Spans is { Count: > 0 } spans)
            {
                foreach (TextSpanRun s in spans)
                {
                    sb.Append('{').Append(s.Text).Append('|')
                      .Append(s.ColorRgba.ToString("X8")).Append('|')
                      .Append(s.BackgroundRgba.ToString("X8")).Append('|')
                      .Append(s.FontWeight).Append('|')
                      .Append(s.FontStyle).Append('|')
                      .Append(s.Decorations).Append('}');
                }
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
