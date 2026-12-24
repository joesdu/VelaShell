using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Presentation.ViewModels;
using VelaShell.Tests.TestSupport;
using VelaShell.Views;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("WowUI")]
public sealed class SidebarScrollWowUiTests(TestContext context)
{
    [TestMethod]
    [DataRow(3, false)]
    [DataRow(24, true)]
    public void Lists_ShowDraggableThumbOnlyOnOverflow(int rows, bool overflow) => HeadlessUi.RunOnUi(ui =>
    {
        var vm = Model(rows);
        var view = ui.Mount(new SidebarView { ViewModel = vm });
        Settle(ui);
        NodeArena arena = ui.Arena;
        var ports = Descendants(arena, view.RootNode).Where(n => arena.GetTag(n) == ElementTag.ScrollView).ToArray();
        Assert.HasCount(3, ports);
        var thumbs = Nodes(arena, view.RootNode, "vela-sidebar-thumb").ToArray();
        Assert.IsEmpty(Nodes(arena, view.RootNode, "arc-scrollarea-thumb-v").ToArray(), "不得叠加不可拖动的装饰滑块。");
        Assert.HasCount(overflow ? 3 : 0, thumbs);
        Assert.HasCount(thumbs.Length, Nodes(arena, view.RootNode, "vela-sidebar-track").ToArray());
        string[] names = ["Tree", "Quick commands", "Recent"];
        for (int i = 0; i < ports.Length; i++)
        {
            var port = ports[i];
            var state = LayoutStyleTable.GetScrollState(arena, port);
            Assert.IsTrue(state.ViewportHeight > 0f);
            var box = OverlayPositioner.ComputeNodeViewportRect(arena, port);
            var input = ui.Session.Input;
            input.OnMouseWheel(new MouseWheelEvent(box.X + 30, box.Y + 12, 0, -1, -120, false));
            Settle(ui);
            float offset = LayoutStyleTable.GetScrollState(arena, port).ScrollOffsetY;
            context.WriteLine($"{names[i]}: viewport {state.ViewportHeight}, content {state.ScrollContentHeight}, max {state.MaxScrollY}, wheel {offset}");
            if (!overflow)
            {
                Assert.AreEqual(0f, state.MaxScrollY, 0.5f);
                Assert.AreEqual(0f, offset, 0.5f);
                continue;
            }
            Assert.IsTrue(offset > 0f);
            var thumb = OverlayPositioner.ComputeNodeViewportRect(arena, thumbs[i]);
            Assert.IsTrue(thumb.Y > box.Y && thumb.Height < box.Height);
            Assert.AreEqual(box.Height * box.Height / state.ScrollContentHeight, thumb.Height, 0.5f);
            float x = thumb.X + thumb.Width / 2f, y = thumb.Y + thumb.Height / 2f;
            input.OnPointerDown(x, y);
            // 横向移出轨道并跨帧继续拖动，确认滑块捕获了指针而非点击列表行。
            input.OnPointerMoved(x - 30, box.Y + box.Height / 2f);
            Settle(ui);
            Assert.AreEqual(state.MaxScrollY / 2f, LayoutStyleTable.GetScrollState(arena, port).ScrollOffsetY, 0.5f);
            input.OnPointerMoved(x - 30, box.Bottom);
            input.OnPointerUp(x - 30, box.Bottom);
            Settle(ui);
            var after = LayoutStyleTable.GetScrollState(arena, port);
            context.WriteLine($"{names[i]}: dragged to {after.ScrollOffsetY}");
            Assert.AreEqual(state.MaxScrollY, after.ScrollOffsetY, 0.5f);
            Assert.AreEqual(box.Bottom, OverlayPositioner.ComputeNodeViewportRect(arena, thumbs[i]).Bottom, 0.5f);
        }
        vm.SessionTree!.Rows.Clear();
        vm.QuickCommands!.Library.FilteredGroups.Clear();
        vm.RecentConnections.Connections.Clear();
        Settle(ui);
        Assert.IsEmpty(Nodes(arena, view.RootNode, "vela-sidebar-thumb").ToArray());
        foreach (var port in ports) Assert.AreEqual(0f, LayoutStyleTable.GetScrollState(arena, port).ScrollOffsetY);
    }, width: 260, height: 900);

    [TestMethod]
    public void ResizingAndCollapsingGroups_ReevaluateTheVisibleRows() => HeadlessUi.RunOnUi(ui =>
    {
        var vm = Model(3);
        var view = ui.Mount(new SidebarView { ViewModel = vm });
        NodeId[] Find(string name) => Nodes(ui.Arena, view.RootNode, name).ToArray();
        Settle(ui);
        vm.QuickCommandsHeight = 160;
        vm.RecentConnectionsHeight = 120;
        Settle(ui);
        Assert.HasCount(2, Find("vela-sidebar-thumb"));
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, Find("vela-qc-group-header").Single()));
        vm.RecentConnectionsHeight = 132; // 36px 分区标题 + 3 × 32px 行高，正好放满。
        Settle(ui);
        Assert.IsEmpty(Find("vela-sidebar-thumb"));
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, Find("vela-qc-group-header").Single()));
        Settle(ui);
        Assert.HasCount(1, Find("vela-sidebar-thumb"));
    }, width: 260, height: 900);

    [TestMethod]
    public void TargetPicker_CapsTheViewportAndOnlyScrollsOverflow() => HeadlessUi.RunOnUi(ui =>
    {
        var vm = Model(1);
        vm.QuickCommandsHeight = 450;
        vm.QuickCommands!.UpdateTargets(Enumerable.Range(0, 20).Select(i => (Guid.NewGuid(), $"Terminal {i}")));
        var view = ui.Mount(new SidebarView { ViewModel = vm });
        var button = Nodes(ui.Arena, view.RootNode, "vela-qc-target-btn").Single();
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, button));
        Settle(ui);
        var popup = Nodes(ui.Arena, view.RootNode, "vela-qc-target-popover").Single();
        var port = Nodes(ui.Arena, popup, "vela-sidebar-viewport").Single();
        var state = LayoutStyleTable.GetScrollState(ui.Arena, port);
        context.WriteLine($"Targets: viewport {state.ViewportHeight}, content {state.ScrollContentHeight}");
        Assert.IsTrue(state.ViewportHeight is > 0f and <= 180f && state.MaxScrollY > 0f);
        Assert.HasCount(1, Nodes(ui.Arena, popup, "vela-sidebar-thumb").ToArray());
        vm.QuickCommands.UpdateTargets([(Guid.NewGuid(), "Only terminal")]);
        Settle(ui);
        Assert.IsEmpty(Nodes(ui.Arena, popup, "vela-sidebar-thumb").ToArray());
    }, width: 260, height: 900);

    [TestMethod]
    public void SearchHintsAndPreviews_StaySmallerThanLabels() => HeadlessUi.RunOnUi(ui =>
    {
        var view = ui.Mount(new SidebarView { ViewModel = Model(1) });
        foreach (int size in new[] { 13, 17 })
        {
            ui.ThemeState.ApplyFontSettings(uiFontSize: size);
            Settle(ui);
            float Font(NodeId n) => ui.Arena.GetVisualStyle(n).FontSize;
            float Label(string css) => Font(Nodes(ui.Arena, view.RootNode, css).Single());
            var hints = Nodes(ui.Arena, view.RootNode, "arc-input-placeholder").Select(Font).ToArray();
            Assert.HasCount(2, hints);
            context.WriteLine($"Base {size}: hints {hints[0]}, {hints[1]}, command {Label("vela-qc-cmd-name")}, preview {Label("vela-qc-cmd-preview")}");
            Assert.AreEqual(ui.ThemeState.FontSize10, hints[1]);
            Assert.AreEqual(hints[0], hints[1]);
            Assert.IsTrue(hints[1] < Label("vela-qc-cmd-name"));
            Assert.AreEqual(Label("vela-recent-name"), Label("vela-qc-cmd-name"));
            Assert.AreEqual(Label("vela-tree-session-name"), Label("vela-qc-cmd-name"));
            Assert.AreEqual(ui.ThemeState.FontSize9, Label("vela-qc-cmd-preview"));
            Assert.AreEqual(ui.ThemeState.FontSize9, Label("vela-qc-hint"));
        }
    }, width: 260, height: 900);

    private static SidebarViewModel Model(int rows)
    {
        var library = new QuickCommandsViewModel(Substitute.For<IQuickCommandRepository>());
        var group = new QuickCommandGroupViewModel(new QuickCommandGroup(), "Synthetic");
        library.FilteredGroups.Clear();
        library.FilteredGroups.Add(group);
        var vm = new SidebarViewModel(quickCommands: new QuickCommandRunnerViewModel(library))
        {
            SessionTree = new SessionTreeViewModel(Substitute.For<ISessionRepository>()),
            IsQuickCommandsVisible = true,
            QuickCommandsHeight = 300,
            RecentConnectionsHeight = 180
        };
        for (int i = 0; i < rows; i++)
        {
            vm.SessionTree.Rows.Add(new SessionTreeNodeViewModel(Guid.NewGuid(), $"Session {i}", false));
            group.FilteredCommands.Add(new QuickCommandViewModel(new QuickCommand { Name = $"Snippet {i}", CommandText = $"echo {i}" }));
            vm.RecentConnections.Connections.Add(new RecentConnectionItemViewModel(new RecentConnectionEntry { Name = $"Recent {i}", Host = "demo.example.test" }));
        }
        return vm;
    }

    private static void Settle(WowUiTestSession ui)
    {
        for (int i = 0; i < 3; i++) ui.RenderFrame();
    }

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root, string name)
    {
        ushort atom = CssAtomRegistry.Intern(name);
        return Descendants(arena, root).Where(n => arena.HasClass(n, atom));
    }

    private static IEnumerable<NodeId> Descendants(NodeArena arena, NodeId parent)
    {
        for (NodeId child = arena.GetTopology(parent).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
        {
            yield return child;
            foreach (var node in Descendants(arena, child)) yield return node;
        }
    }
}
