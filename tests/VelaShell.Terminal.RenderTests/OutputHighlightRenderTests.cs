using System.Text;
using VelaShell.Core.Models;
using VelaShell.Core.OutputRules;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 用户高亮规则的渲染回归：规则选的调色板色真的画到命中格上，而且选区底色仍压在它上面。
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class OutputHighlightRenderTests
{
    [TestMethod]
    public void RuleBackground_IsThePaletteColor_AndSelectionStaysOnTop()
    {
        using var host = RenderTestHost.Create(new VelaTerminalControl { CopyOnSelect = false, CursorBlink = false });
        VelaTerminalControl control = host.Control;

        control.OutputRules = OutputRuleCompiler.Build(
            [new OutputRule { Pattern = "HIT", Action = OutputRuleActions.Highlight, Background = 1 }], null, null);
        control.FeedRemote(Encoding.ASCII.GetBytes("\e[41mR\e[0m HIT miss"));
        IReadOnlyList<RecordedDrawCommand> cmds = host.RenderFrame();

        uint reference = host.CellBackgroundAt(cmds, 0, 0);
        uint plain = host.CellBackgroundAt(cmds, 0, 6);
        Assert.AreNotEqual(plain, reference, "参照格要真有底色。");
        Assert.AreEqual(reference, host.CellBackgroundAt(cmds, 0, 2), "规则选的调色板 1 号底色要画在命中的格上。");
        Assert.AreEqual(reference, host.CellBackgroundAt(cmds, 0, 4));
        Assert.AreEqual(plain, host.CellBackgroundAt(cmds, 0, 5), "命中之外的格不受影响。");

        host.DragCells((0, 2), (0, 5));
        IReadOnlyList<RecordedDrawCommand> afterSelect = host.RenderFrame();
        Assert.AreNotEqual(reference, host.CellBackgroundAt(afterSelect, 0, 3), "选区底色压在用户高亮之上。");
    }
}
