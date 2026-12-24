using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 光标/幽灵叠加层的 WowUI 端到端回归：
/// 验证光标叠加层独立于正文 <see cref="NodeBoundaryFlags.RepaintBoundary" />，
/// 闪烁走合成层零正文重绘，而输出更新与 <see cref="VelaTerminalControl.InvalidateTerminal" /> 会联动刷新叠加层。
/// </summary>
[TestClass]
[TestCategory("CursorOverlay")]
public class CursorOverlayUiTests
{
    private static TerminalTestHost ShowTerminal()
    {
        TerminalTestHost host = TerminalTestHost.Create(new VelaTerminalControl(), 480f, 320f);
        host.FeedText("abc");
        return host;
    }

    [TestMethod]
    public void CursorOverlay_IsArrangedAsVisualChild_CoveringTheControl()
    {
        using TerminalTestHost host = ShowTerminal();
        VelaTerminalControl control = host.Control;

        NodeId overlay = control.CursorOverlayNodeForTest;
        Assert.IsFalse(overlay.IsNone);
        Assert.IsTrue(host.Arena.IsAlive(overlay));
        Assert.AreEqual(control.RootNode, host.Arena.GetTopology(overlay).Parent, "光标叠加层应直接挂在终端根节点下。");

        LayoutRect rootBox = host.Arena.GetBoxModel(control.RootNode).BorderBox;
        LayoutRect overlayBox = host.Arena.GetBoxModel(overlay).BorderBox;
        Assert.IsGreaterThan(0f, overlayBox.Width, "叠加层应完成排布。");
        Assert.AreEqual(rootBox.Width, overlayBox.Width, 0.01f, "叠加层应铺满控件宽度。");
        Assert.AreEqual(rootBox.Height, overlayBox.Height, 0.01f, "叠加层应铺满控件高度。");
    }

    [TestMethod]
    public void CursorOverlay_RendersAtLeastOnce_WhenShown()
    {
        using TerminalTestHost host = ShowTerminal();
        Assert.IsGreaterThan(0, host.Control.BodyRenderCountForTest, "正文应至少渲染过一次。");
        Assert.IsGreaterThan(0, host.Control.OverlayRenderCountForTest, "叠加层应至少渲染过一次。");
    }

    [TestMethod]
    public void BlinkTick_RepaintsOverlayOnly_LeavingBodyUntouched()
    {
        using TerminalTestHost host = ShowTerminal();
        VelaTerminalControl control = host.Control;
        int bodyBefore = control.BodyRenderCountForTest;
        int overlayBefore = control.OverlayRenderCountForTest;
        int bodyBoundaryRecordsBefore = host.Pipeline.GetBoundaryRecordCount(control.BodyHostNodeForTest);

        control.BlinkTick();
        host.TickSingleFrame();

        Assert.IsGreaterThan(overlayBefore, control.OverlayRenderCountForTest, "闪烁应当刷新叠加层。");
        Assert.AreEqual(bodyBefore, control.BodyRenderCountForTest, "闪烁重绘了正文 —— 拆层的收益已经丢失。");
        Assert.AreEqual(
            bodyBoundaryRecordsBefore,
            host.Pipeline.GetBoundaryRecordCount(control.BodyHostNodeForTest),
            "闪烁期间正文 RepaintBoundary 必须命中缓存，不得重新录制。");
    }

    [TestMethod]
    public void InvalidateTerminal_RepaintsBodyAndOverlayTogether()
    {
        using TerminalTestHost host = ShowTerminal();
        VelaTerminalControl control = host.Control;
        int bodyBefore = control.BodyRenderCountForTest;
        int overlayBefore = control.OverlayRenderCountForTest;

        control.InvalidateTerminal();
        host.TickSingleFrame();

        Assert.IsGreaterThan(bodyBefore, control.BodyRenderCountForTest, "InvalidateTerminal 应重绘正文。");
        Assert.IsGreaterThan(overlayBefore, control.OverlayRenderCountForTest, "InvalidateTerminal 应连带重绘叠加层。");
    }

    [TestMethod]
    public void Output_RepaintsOverlay_SoCursorFollowsText()
    {
        using TerminalTestHost host = ShowTerminal();
        VelaTerminalControl control = host.Control;
        int overlayBefore = control.OverlayRenderCountForTest;

        control.Feed(Encoding.UTF8.GetBytes("defgh"));
        host.RenderFrame();

        Assert.IsGreaterThan(overlayBefore, control.OverlayRenderCountForTest, "有新输出后叠加层必须跟着重绘。");
    }
}
