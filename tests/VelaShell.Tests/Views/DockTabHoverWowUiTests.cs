using System.Diagnostics;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("WowUI")]
[TestCategory("Docking")]
public sealed class DockTabHoverWowUiTests
{
    [TestMethod]
    public Task DwellingOnInactiveTitle_OpensItsLiveMonitorAtPointer_AndLeavingStopsPolling() => HeadlessUi.RunOnUiAsync(async session =>
    {
        var metrics = Substitute.For<ISessionMetricsService>();
        var monitor = new ResourceMonitorViewModel(metrics, Guid.NewGuid(), "test-monitor");
        var sample = SessionMetrics.Parse("__P__\n8\n__L__\n0.96 0 0\n__M__\n17179869184 4509715660\n__D__\n549755813888 128849018880\n__O__\nTestOS\n__K__\n6.8\n");
        var probe = new TaskCompletionSource<SessionMetrics?>(TaskCreationOptions.RunContinuationsAsynchronously);
        metrics.GetMetricsAsync(monitor.SessionId).Returns(probe.Task);
        var hovered = Document("test-inactive");
        var active = Document("test-active");
        active.Terminal.ResourceMonitor = new(metrics, Guid.NewGuid(), "other-monitor");
        var workspace = new DockWorkspace();
        workspace.AddDocument(hovered);
        workspace.AddDocument(active);
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        // 握手结束后才有监视模型，创建标签时还没有。
        hovered.Terminal.ResourceMonitor = monitor;
        session.RenderFrame();
        NodeId tab = control.GroupControls.Single().GetTabNodeAt(0);
        LayoutRect title = Bounds(session, tab, "vela-dock-tab-title");
        float x = title.X + title.Width / 2;
        float y = title.Y + title.Height / 2;
        var input = session.Session.Input;
        var overlays = session.Session.Context.Overlays;
        input.OnPointerMoved(x - 6, y);
        await Task.Delay(150);
        Assert.IsNull(overlays.Topmost);
        _ = metrics.DidNotReceiveWithAnyArgs().GetMetricsAsync(default);

        var dwell = Stopwatch.StartNew();
        input.OnPointerMoved(x, y);
        OverlayEntry entry = await WaitForMonitor(session);
        Assert.IsGreaterThanOrEqualTo(380L, dwell.ElapsedMilliseconds, "指针在标题内移动后应重新等待 400ms。");
        Assert.AreSame(active, workspace.ActiveDocument);
        Assert.AreEqual(OverlayKind.Tooltip, entry.Kind);
        _ = metrics.Received().GetMetricsAsync(monitor.SessionId);
        _ = metrics.DidNotReceive().GetMetricsAsync(active.Terminal.ResourceMonitor.SessionId);
        Assert.Contains(Strings.Get("Monitor_Unavailable"), Text(session.Arena, entry.ContentNode));
        probe.SetResult(sample);
        await WaitUntil(session, () => monitor.IsAvailable);
        LayoutRect panel = Bounds(session, entry.ContentNode, "vela-resmon");
        Assert.AreEqual(x, panel.X, 1f);
        Assert.IsGreaterThan(y, panel.Y);
        Assert.AreEqual(280f, panel.Width, 1f);
        string[] text = Text(session.Arena, entry.ContentNode);
        Assert.Contains(monitor.HostName, text);
        Assert.Contains("CPU (8 cores)", text);
        Assert.Contains("TestOS", text);
        Assert.Contains("Linux 6.8", text);
        Assert.IsGreaterThan(120f, panel.Height);
        AssertPainted(session, "TestOS");

        input.OnPointerMoved(panel.X + 12f, panel.Y + 12f);
        await Task.Delay(250);
        Assert.IsTrue(entry.IsOpen, "从标题移入面板不应关闭。");
        input.OnPointerMoved(900f, 540f);
        await WaitUntil(session, () => !entry.IsOpen);
        Assert.IsFalse(entry.IsOpen);
        int calls = metrics.ReceivedCalls().Count();
        await Task.Delay(1100);
        Assert.AreEqual(calls, metrics.ReceivedCalls().Count(), "悬浮卡已关闭，不能继续采样。");
    });

    [TestMethod]
    public Task BottomTitle_LateMonitorShowsUnavailableAbovePointer_WithoutSwallowingActivation() => HeadlessUi.RunOnUiAsync(async session =>
    {
        var doc = Document("test-late");
        var workspace = new DockWorkspace { DefaultTabsPosition = DockTabsPosition.Bottom };
        workspace.AddDocument(doc);
        workspace.AddDocument(Document("test-selected"));
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        session.RenderFrame();
        NodeId tab = control.GroupControls.Single().GetTabNodeAt(0);
        LayoutRect title = Bounds(session, tab, "vela-dock-tab-title");
        float x = title.X + 4, y = title.Y + 4;
        var input = session.Session.Input;
        input.OnPointerMoved(x, y);
        await Task.Delay(500);
        Assert.IsNull(session.Session.Context.Overlays.Topmost);

        doc.Terminal.ResourceMonitor = new(Substitute.For<ISessionMetricsService>(), Guid.NewGuid(), "test-unavailable");
        OverlayEntry entry = await WaitForMonitor(session);
        LayoutRect panel = Bounds(session, entry.ContentNode, "vela-resmon");
        Assert.IsTrue(panel.Y > 0 && panel.Bottom < y && panel.Height > 0, $"{panel} 应在标题上方，指针位置 {x}, {y}。");
        Assert.Contains(Strings.Get("Monitor_Unavailable"), Text(session.Arena, entry.ContentNode));
        input.OnPointerDown(x, y);
        input.OnPointerUp(x, y);
        session.RenderFrame();
        Assert.IsFalse(entry.IsOpen);
        Assert.AreSame(doc, workspace.ActiveDocument);
    });

    [TestMethod]
    public Task LeavingTitleOrRemovingTabBeforeDwell_CancelsThePendingProbe() => HeadlessUi.RunOnUiAsync(async session =>
    {
        var metrics = Substitute.For<ISessionMetricsService>();
        var doc = Document("test-cancel");
        doc.Terminal.ResourceMonitor = new(metrics, Guid.NewGuid(), "test-cancel");
        var workspace = new DockWorkspace();
        workspace.AddDocument(doc);
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        session.RenderFrame();
        NodeId tab = control.GroupControls.Single().GetTabNodeAt(0);
        LayoutRect title = Bounds(session, tab, "vela-dock-tab-title");
        LayoutRect close = Bounds(session, tab, "vela-dock-tab-action");
        var input = session.Session.Input;
        input.OnPointerMoved(title.X + 2, title.Y + 2);
        input.OnPointerMoved(close.X + 2, close.Y + 2);
        await Task.Delay(500);
        Assert.IsNull(session.Session.Context.Overlays.Topmost);
        _ = metrics.DidNotReceiveWithAnyArgs().GetMetricsAsync(default);

        input.OnPointerMoved(title.X + 2, title.Y + 2);
        OverlayEntry entry = await WaitForMonitor(session);
        doc.Terminal.ResourceMonitor = null;
        session.RenderFrame();
        Assert.IsFalse(entry.IsOpen);
        metrics.ClearReceivedCalls();
        doc.Terminal.ResourceMonitor = new(metrics, Guid.NewGuid(), "test-reconnect");
        session.RenderFrame();
        workspace.CloseDocument(doc);
        session.RenderFrame();
        await Task.Delay(500);
        Assert.IsNull(session.Session.Context.Overlays.Topmost);
        _ = metrics.DidNotReceiveWithAnyArgs().GetMetricsAsync(default);
    });

    private static TerminalDocument Document(string name) => new(new TerminalTabViewModel(new VelaTerminalControl()) { Title = name });

    private static async Task<OverlayEntry> WaitForMonitor(WowUiTestSession session)
    {
        var overlays = session.Session.Context.Overlays;
        await WaitUntil(session, () => overlays.Topmost is not null);
        var entry = overlays.Topmost;
        Assert.IsNotNull(entry, "鼠标停在终端标题上应弹出该会话的资源监控面板。");
        return entry;
    }

    private static async Task WaitUntil(WowUiTestSession session, Func<bool> ready)
    {
        var timeout = Stopwatch.StartNew();
        while (!ready() && timeout.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(20);
            session.RenderFrame();
        }
        session.RenderFrame();
    }

    private static void AssertPainted(WowUiTestSession session, string text)
    {
        bool painted = false;
        void Inspect(DisplayList frame) => painted = ContainsText(frame, frame);
        bool ContainsText(DisplayList frame, DisplayList list)
        {
            // 嵌套的 Portal 重绘层也登记在根帧上。
            foreach (var command in list.Commands)
            {
                if (command.Kind == DisplayListCommandKind.DrawText && command.Rect.Width > 0
                    && command.Rect.Height > 0 && command.Text == text) return true;
                if (command.Kind == DisplayListCommandKind.DrawLayer && command.Opacity > 0
                    && frame.TryGetLayer(command.LayerId, out var layer) && layer is not null
                    && ContainsText(frame, layer)) return true;
            }
            return false;
        }
        session.Pipeline.OverlayPaintHook += Inspect;
        try
        {
            session.RenderFrame();
            Assert.IsTrue(painted, $"未绘制监控面板内容：{text}");
        }
        finally
        {
            session.Pipeline.OverlayPaintHook -= Inspect;
        }
    }

    private static LayoutRect Bounds(WowUiTestSession session, NodeId root, string name)
    {
        NodeArena arena = session.Arena;
        ushort atom = CssAtomRegistry.Intern(name);
        NodeId node = Descendants(arena, root).Single(id => arena.GetClassAtoms(id).Contains(atom));
        return OverlayPositioner.ComputeNodeViewportRect(arena, node);
    }

    private static string[] Text(NodeArena arena, NodeId root) => Descendants(arena, root)
        .Where(n => arena.GetTag(n) == ElementTag.Text).Select(n => arena.GetText(n) ?? string.Empty).ToArray();

    private static IEnumerable<NodeId> Descendants(NodeArena arena, NodeId root)
    {
        for (NodeId node = arena.GetTopology(root).FirstChild; !node.IsNone; node = arena.GetTopology(node).NextSibling)
        {
            yield return node;
            foreach (var child in Descendants(arena, node)) yield return child;
        }
    }
}
