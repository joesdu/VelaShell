using VelaShell.Terminal.Rendering;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 输入法组字串的渲染指令回归：组字期间在叠加层画出组字串、不透明底、下划线与插入符，
/// 组字结束后完整复原，不留任何残迹。
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class ImePreeditRenderTests
{
    [TestMethod]
    public void Composing_PaintsThePinyinOnScreen()
    {
        var control = new VelaTerminalControl
        {
            CopyOnSelect = false,
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
        };
        using var host = RenderTestHost.Create(control);
        host.FeedText("$ ");
        control.Focus();
        IReadOnlyList<RecordedDrawCommand> before = host.RenderFrame();

        host.Ime.SimulateCompositionUpdate("ni'hao", 6);
        IReadOnlyList<RecordedDrawCommand> composing = host.RenderFrame();

        Assert.IsTrue(
            composing.Any(c => c.Kind == DisplayListCommandKind.DrawText && c.Text == "ni'hao"),
            "组字期间必须在叠加层发出包含拼音文本的 DrawText 指令。");
        Assert.IsTrue(
            composing.Any(c => c.Kind == DisplayListCommandKind.DrawRect
                && c.WorldRect.Height <= 2.5f
                && c.WorldRect.Width >= (float)(5 * control.CellWidthForTest)),
            "组字期间必须在组字串下方绘制 2px 下划线。");

        host.Ime.SimulateCompositionEnd();
        IReadOnlyList<RecordedDrawCommand> after = host.RenderFrame();

        Assert.IsFalse(
            after.Any(c => c.Kind == DisplayListCommandKind.DrawText && c.Text == "ni'hao"),
            "组字结束后叠加层不得残留预编辑文本。");
        Assert.HasCount(before.Count, after, "组字撤销后绘制指令数应完全复原。");
        for (int i = 0; i < before.Count; i++)
        {
            Assert.AreEqual(before[i].Kind, after[i].Kind);
            Assert.AreEqual(before[i].WorldRect, after[i].WorldRect);
            Assert.AreEqual(before[i].ColorRgba, after[i].ColorRgba);
            Assert.AreEqual(before[i].Text, after[i].Text);
        }
    }
}
