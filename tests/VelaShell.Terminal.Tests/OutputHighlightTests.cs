using System.Text;
using VelaShell.Core.Models;
using VelaShell.Core.OutputRules;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 用户高亮规则接进渲染：逐列样式、规则之间的优先级、只在主屏；以及热路径缓存命中。
/// </summary>
[TestClass]
[TestCategory("OutputRules")]
public sealed class OutputHighlightTests
{
    private static OutputRule Rule(string pattern, int? fg = null, int? bg = null, bool bold = false) => new()
    {
        Name = pattern,
        Pattern = pattern,
        Action = OutputRuleActions.Highlight,
        Foreground = fg,
        Background = bg,
        Bold = bold,
    };

    [TestMethod]
    public void MatchedColumns_CarryTheRuleStyle()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        control.OutputRules = OutputRuleCompiler.Build([Rule("disk full", fg: 9, bg: 0, bold: true)], null, null);
        control.FeedRemote("warn: disk full now"u8);

        Assert.IsNull(control.UserHighlightAtForTest(0, 5));
        OutputHighlightStyle? matched = control.UserHighlightAtForTest(0, 6);
        Assert.IsNotNull(
            matched,
            $"第 6 列应命中 disk full；网格 {control.Columns}×{control.Rows}，第 0 行是「{control.GetBufferLine(0)}」");
        Assert.AreEqual(9, matched.Value.Foreground);
        Assert.AreEqual(0, matched.Value.Background);
        Assert.IsTrue(matched.Value.Bold);
        Assert.IsNotNull(control.UserHighlightAtForTest(0, 14));
        Assert.IsNull(control.UserHighlightAtForTest(0, 15));
    }

    [TestMethod]
    public void WideCharacters_MapToTheirScreenColumns()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        control.OutputRules = OutputRuleCompiler.Build([Rule("错误", fg: 1)], null, null);
        control.FeedRemote(Encoding.UTF8.GetBytes("中文 错误 x"));

        Assert.IsNull(control.UserHighlightAtForTest(0, 4));
        Assert.IsNotNull(control.UserHighlightAtForTest(0, 5));
        Assert.IsNotNull(control.UserHighlightAtForTest(0, 7));
        Assert.IsNull(control.UserHighlightAtForTest(0, 9));
        Assert.IsNull(control.UserHighlightAtForTest(0, 10));
    }

    [TestMethod]
    public void EarlierRule_WinsOnOverlap()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        control.OutputRules = OutputRuleCompiler.Build([Rule("ERROR", fg: 1), Rule("ERR.*", fg: 3)], null, null);
        control.FeedRemote("ERROR here"u8);

        Assert.AreEqual(1, control.UserHighlightAtForTest(0, 0)!.Value.Foreground);
        Assert.AreEqual(3, control.UserHighlightAtForTest(0, 7)!.Value.Foreground, "没被前一条盖住的列归后一条。");
    }

    [TestMethod]
    public void AlternateScreen_IsNotHighlighted()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        control.OutputRules = OutputRuleCompiler.Build([Rule("x", fg: 1)], null, null);
        control.FeedRemote("\e[?1049hx"u8);
        host.RenderFrame();
        int misses = control.HighlightMissCountForTest;
        host.RenderFrame();
        Assert.AreEqual(misses, control.HighlightMissCountForTest, "备用屏连扫都不扫。");
    }

    [TestMethod]
    public void UnchangedRows_DoNotRerunTheRules()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        List<OutputRule> rules = [.. Enumerable.Range(0, OutputRuleLimits.MaxRules).Select(i => Rule($"word{i}", fg: i % 16))];
        control.OutputRules = OutputRuleCompiler.Build(rules, null, null);
        control.FeedRemote(Encoding.UTF8.GetBytes(string.Join("\r\n", Enumerable.Range(0, 10).Select(i => $"line {i} word{i}"))));
        host.RenderFrame();
        int afterFirstFrame = control.HighlightMissCountForTest;
        Assert.IsGreaterThan(0, afterFirstFrame);

        for (int i = 0; i < 5; i++)
        {
            control.InvalidateTerminal();
            host.RenderFrame();
        }
        Assert.AreEqual(afterFirstFrame, control.HighlightMissCountForTest);

        control.FeedRemote("\r\nfresh word3"u8);
        host.RenderFrame();
        Assert.AreEqual(afterFirstFrame + 1, control.HighlightMissCountForTest);
    }

    [TestMethod]
    public void ReapplyingTheSameRules_KeepsTheCache_ChangingThemClearsIt()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        VelaTerminalControl control = host.Control;
        List<OutputRule> rules = [Rule("alpha", fg: 2)];
        control.OutputRules = OutputRuleCompiler.Build(rules, null, null);
        control.FeedRemote("alpha beta"u8);
        host.RenderFrame();
        int misses = control.HighlightMissCountForTest;

        control.OutputRules = OutputRuleCompiler.Build(rules, null, null);
        host.RenderFrame();
        Assert.AreEqual(misses, control.HighlightMissCountForTest, "内容没变，不清缓存。");

        rules[0].Foreground = 4;
        control.OutputRules = OutputRuleCompiler.Build(rules, null, null);
        host.RenderFrame();
        Assert.IsGreaterThan(misses, control.HighlightMissCountForTest, "换了规则，行要按新规则重算。");
        Assert.AreEqual(4, control.UserHighlightAtForTest(0, 0)!.Value.Foreground);
    }

    [TestMethod]
    public void NoUserRules_LeaveTheBuiltInHighlightingAlone()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { CursorBlink = false });
        host.Control.FeedRemote("error at https://example.com"u8);
        Assert.IsNull(host.Control.UserHighlightAtForTest(0, 0));
        Assert.AreSame(OutputRuleSet.Empty, host.Control.OutputRules);
    }
}
