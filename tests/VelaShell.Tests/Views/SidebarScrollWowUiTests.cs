using NSubstitute;
using ReactiveUI.Primitives;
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
    public void Lists_ScrollOnWheelOnlyOnOverflow(int rows, bool overflow) => HeadlessUi.RunOnUi(ui =>
    {
        var vm = Model(rows);
        var view = ui.Mount(new SidebarView { ViewModel = vm });
        Settle(ui);
        NodeArena arena = ui.Arena;
        var ports = Descendants(arena, view.RootNode).Where(n => arena.GetTag(n) == ElementTag.ScrollView).ToArray();
        Assert.HasCount(3, ports);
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
        }
        vm.SessionTree!.Rows.Clear();
        vm.QuickCommands!.Library.FilteredGroups.Clear();
        vm.RecentConnections.Connections.Clear();
        Settle(ui);
        foreach (var port in ports) Assert.AreEqual(0f, LayoutStyleTable.GetScrollState(arena, port).ScrollOffsetY);
    }, width: 260, height: 900);

    [TestMethod]
    public void ResizingAndCollapsingGroups_ReevaluateTheVisibleRows() => HeadlessUi.RunOnUi(ui =>
    {
        var vm = Model(3);
        var view = ui.Mount(new SidebarView { ViewModel = vm });
        int OverflowingLists() => Descendants(ui.Arena, view.RootNode).Count(n =>
            ui.Arena.GetTag(n) == ElementTag.ScrollView && LayoutStyleTable.GetScrollState(ui.Arena, n).MaxScrollY > 0.5f);
        Settle(ui);
        vm.QuickCommandsHeight = 160;
        vm.RecentConnectionsHeight = 120;
        Settle(ui);
        Assert.AreEqual(2, OverflowingLists());
        var header = Nodes(ui.Arena, view.RootNode, "vela-qc-group-header").Single();
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, header));
        vm.RecentConnectionsHeight = 132; // 36px 分区标题 + 3 × 32px 行高，正好放满。
        Settle(ui);
        Assert.AreEqual(0, OverflowingLists());
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, header));
        Settle(ui);
        Assert.AreEqual(1, OverflowingLists());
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
        var overlay = ui.Session.Context.Overlays.Topmost;
        Assert.IsNotNull(overlay);
        var popup = Nodes(ui.Arena, overlay.ContentNode, "vela-qc-target-popover").Single();
        var port = Descendants(ui.Arena, popup).Single(n => ui.Arena.GetTag(n) == ElementTag.ScrollView);
        var state = LayoutStyleTable.GetScrollState(ui.Arena, port);
        context.WriteLine($"Targets: viewport {state.ViewportHeight}, content {state.ScrollContentHeight}");
        Assert.IsTrue(state.ViewportHeight is > 0f and <= 180f && state.MaxScrollY > 0f);
        vm.QuickCommands.UpdateTargets([(Guid.NewGuid(), "Only terminal")]);
        Settle(ui);
        Assert.AreEqual(0f, LayoutStyleTable.GetScrollState(ui.Arena, port).MaxScrollY, 0.5f);
    }, width: 260, height: 900);

    [TestMethod]
    public Task SessionTree_InternalDragToRootMovesTheSessionAndClearsDropFeedback() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        var group = new ServerGroup { Id = Guid.NewGuid(), Name = "Production" };
        var profile = new SessionProfile
        {
            Id = Guid.NewGuid(),
            GroupId = group.Id,
            Name = "prod-web",
            Host = "prod.example.test",
            Username = "ops"
        };
        ISessionRepository repository = Substitute.For<ISessionRepository>();
        repository.GetAllGroupsAsync().Returns(_ => Task.FromResult(new List<ServerGroup> { group }));
        repository.GetAllSessionsAsync().Returns(_ => Task.FromResult(new List<SessionProfile> { profile }));
        repository.SaveSessionAsync(Arg.Any<SessionProfile>()).Returns(Task.CompletedTask);

        var tree = new SessionTreeViewModel(repository);
        await tree.LoadCommand.Execute().FirstAsync();
        var view = ui.Mount(new SessionTreeView { ViewModel = tree });
        Settle(ui);

        NodeArena arena = ui.Arena;
        NodeId sessionRow = Nodes(arena, view.RootNode, "vela-tree-session").Single();
        var data = DragDataTransfer.CreateInternal(sessionRow, allowedEffects: DragDropEffect.Move);
        arena.DispatchEvent(new RoutedEvent(EventKind.DragStart, sessionRow)
        {
            DataTransfer = data,
            PointerX = 80,
            PointerY = 120
        });
        Assert.AreEqual(profile.Id.ToString("D"), data.GetData("application/x-velashell-session"));

        arena.DispatchEvent(new RoutedEvent(EventKind.DragOver, view.RootNode)
        {
            DataTransfer = data,
            PointerX = 80,
            PointerY = 120
        });
        Assert.IsTrue(data.DropEffect == DragDropEffect.Move);

        arena.DispatchEvent(new RoutedEvent(EventKind.Drop, view.RootNode)
        {
            DataTransfer = data,
            PointerX = 80,
            PointerY = 120
        });
        for (int i = 0; i < 40 && tree.FindGroupIdOfSession(profile.Id) != Guid.Empty; i++)
        {
            await Task.Delay(10);
            ui.PumpPending();
        }

        Assert.AreEqual(Guid.Empty, tree.FindGroupIdOfSession(profile.Id));
        Assert.IsFalse(view.RootDropActive);
        Assert.IsFalse(tree.Rows.Any(static row => row.IsDropTarget));
    });

    [TestMethod]
    public void SessionMenu_DisconnectAndDeleteUseWarningColor() => HeadlessUi.RunOnUi(ui =>
    {
        var view = ui.Mount(new SidebarView { ViewModel = Model(1) });
        Settle(ui);
        var arena = ui.Arena;
        NodeId row = Nodes(arena, view.RootNode, "vela-tree-session").Single();
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, row) { PointerButton = 2, PointerX = 80, PointerY = 120 });
        Settle(ui);
        var menu = ui.Session.Context.Overlays.Topmost;
        Assert.IsNotNull(menu);
        var labels = Nodes(arena, menu.ContentNode, "arc-context-menu-label").ToArray();
        foreach (var key in new[] { "Disconnect", "Delete" })
        {
            var label = labels.Single(n => arena.GetText(n) == VelaShell.Localization.LocalizedStrings.Instance[key]);
            Assert.AreEqual(ui.ThemeState.Tokens.Value.Error.Packed, arena.GetVisualStyle(label).TextColorRgba, key);
        }
    });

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
