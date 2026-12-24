using WowUI.Core;
using WowUI.Rendering.Abstractions;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Views;

/// <summary>
/// <c>Views/</c> 目录下 WowUI 无头视图测试共用的渲染断言辅助：
/// <see cref="WowUiTestSession.Mount{TComponent}" /> 内部已先渲染一次首帧，
/// 在随后验证帧度量时需显式标脏根节点以触发完整重排与绘制记录。
/// </summary>
internal static class WowUiViewTestHelpers
{
    public static FrameMetrics ForceRenderFrame(WowUiTestSession session, NodeId? dirtyNode = null)
    {
        NodeId target = dirtyNode is { IsNone: false } node && session.Arena.IsAlive(node)
            ? node
            : session.Session.Context.Root;
        session.Arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
        session.Pipeline.RequestFrame();
        return session.RenderFrame();
    }

    public static FrameMetrics AssertRendered(WowUiTestSession session, string name, NodeId? dirtyNode = null)
    {
        FrameMetrics frame = ForceRenderFrame(session, dirtyNode);
        Assert.IsGreaterThan(0, frame.ActiveNodes, $"{name} 应产出有效 UI 节点。");
        Assert.IsGreaterThan(0, frame.DrawCommands, $"{name} 应产出非空绘制指令。");
        return frame;
    }

    public static FrameMetrics MountAndAssertRendered(WowUiTestSession session, WowComponent component, string name)
    {
        session.Mount(component);
        Assert.IsFalse(component.RootNode.IsNone, $"{name} 必须创建有效根节点。");
        Assert.IsTrue(session.Arena.IsAlive(component.RootNode), $"{name} 根节点应处于存活状态。");
        return AssertRendered(session, name, component.RootNode);
    }
}
