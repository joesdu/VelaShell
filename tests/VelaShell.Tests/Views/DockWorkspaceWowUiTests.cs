using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.Localization;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Views;

/// <summary>
/// 停靠工作区控件（<see cref="DockWorkspaceControl" />）无头渲染与视图缓存回归：
/// 覆盖终端/连接中/插件三类文档增删激活、水平与垂直分屏，以及跨切换/分屏时的 <see cref="WowComponent" /> 视图复用。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("Docking")]
public sealed class DockWorkspaceWowUiTests
{
    [TestMethod]
    public void AddActivateAndClose_TerminalConnectingAndPluginDocuments_RendersCleanly() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace();
        var control = new DockWorkspaceControl
        {
            Workspace = workspace,
            EmptyWorkspaceContentFactory = static () => new StubPanelComponent("empty")
        };
        session.Mount(control);

        FrameMetrics emptyFrame = WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode);
        Assert.IsGreaterThan(0, emptyFrame.ActiveNodes);
        Assert.IsGreaterThan(0, emptyFrame.DrawCommands);

        var terminalDoc = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "ssh-prod" });
        var connectingDoc = new ConnectingDocument(
            new SessionProfile { Name = "staging-sftp", Host = "10.0.0.12", Port = 22, Username = "ops" },
            "SFTP");
        var pluginView = new StubPanelComponent("plugin-body");
        var pluginDoc = new PluginDocument("panel-1", "AI Panel", "velashell.ai", pluginView);

        workspace.AddDocument(terminalDoc);
        workspace.AddDocument(connectingDoc);
        workspace.AddDocument(pluginDoc);

        Assert.AreEqual(3, workspace.AllDocuments().Count());
        Assert.AreSame(pluginDoc, workspace.ActiveDocument);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode).DrawCommands);

        workspace.ActivateDocument(terminalDoc);
        Assert.AreSame(terminalDoc, workspace.ActiveDocument);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode).DrawCommands);

        workspace.ActivateDocument(connectingDoc);
        Assert.AreSame(connectingDoc, workspace.ActiveDocument);
        connectingDoc.MarkFailed("Connection refused");
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode).DrawCommands);

        workspace.CloseDocument(connectingDoc);
        workspace.CloseDocument(pluginDoc);
        Assert.AreEqual(1, workspace.AllDocuments().Count());
        Assert.AreSame(terminalDoc, workspace.ActiveDocument);

        workspace.CloseDocument(terminalDoc);
        Assert.AreEqual(0, workspace.AllDocuments().Count());
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode).DrawCommands);
    });

    [TestMethod]
    public void SplitPanesHorizontallyAndVertically_MountsMultipleGroupsAndRenders() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace();
        var control = new DockWorkspaceControl { Workspace = workspace };
        session.Mount(control);

        var doc1 = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Pane 1" });
        var doc2 = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Pane 2" });
        var doc3 = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Pane 3" });

        workspace.AddDocument(doc1);
        workspace.AddDocument(doc2);
        workspace.AddDocument(doc3);

        workspace.SplitDocument(doc2, DockOrientation.Horizontal);
        _ = session.RenderFrame();
        Assert.HasCount(2, control.GroupControls, "水平分屏后应挂载两个标签组控件。");

        workspace.SplitDocument(doc3, DockOrientation.Vertical);
        FrameMetrics splitFrame = WowUiViewTestHelpers.ForceRenderFrame(session, control.RootNode);
        Assert.HasCount(3, control.GroupControls, "再垂直分屏后应挂载三个标签组控件。");
        Assert.IsGreaterThan(0, splitFrame.ActiveNodes);
        Assert.IsGreaterThan(0, splitFrame.DrawCommands);

        // 最大化与还原窗格不应抛出异常。
        DockGroup firstGroup = workspace.FindGroup(doc1)!;
        workspace.ToggleMaximizeGroup(firstGroup);
        _ = session.RenderFrame();
        Assert.HasCount(1, control.GroupControls);

        workspace.ToggleMaximizeGroup(firstGroup);
        _ = session.RenderFrame();
        Assert.HasCount(3, control.GroupControls);
    });

    [TestMethod]
    public void SwitchingTabsAndSplitting_ReusesCachedWowComponentWithoutRecreation() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace();
        var control = new DockWorkspaceControl { Workspace = workspace };
        session.Mount(control);

        var countingA = new CountingDocument("doc-a", "Counting A");
        var countingB = new CountingDocument("doc-b", "Counting B");
        var terminalDoc = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Term" });

        workspace.AddDocument(countingA);
        workspace.AddDocument(countingB);
        workspace.AddDocument(terminalDoc);
        _ = session.RenderFrame();

        WowComponent? cachedA = control.ViewFor(countingA);
        WowComponent? cachedB = control.ViewFor(countingB);
        WowComponent? cachedTerm = control.ViewFor(terminalDoc);
        Assert.IsNotNull(cachedA);
        Assert.IsNotNull(cachedB);
        Assert.IsNotNull(cachedTerm);

        // 反复在三个标签间切换，均不得重建视图实例。
        for (int i = 0; i < 4; i++)
        {
            workspace.ActivateDocument(countingA);
            _ = session.RenderFrame();
            workspace.ActivateDocument(countingB);
            _ = session.RenderFrame();
            workspace.ActivateDocument(terminalDoc);
            _ = session.RenderFrame();
        }

        Assert.AreEqual(1, countingA.CreateCount, "标签切换期间 Counting A 视图只能创建一次。");
        Assert.AreEqual(1, countingB.CreateCount, "标签切换期间 Counting B 视图只能创建一次。");
        Assert.AreSame(cachedA, control.ViewFor(countingA));
        Assert.AreSame(cachedB, control.ViewFor(countingB));
        Assert.AreSame(cachedTerm, control.ViewFor(terminalDoc));

        // 拆分窗格触发重建布局树，文档视图仍保持同一实例被重新收养。
        workspace.SplitDocument(countingB, DockOrientation.Horizontal);
        _ = session.RenderFrame();
        workspace.SplitDocument(terminalDoc, DockOrientation.Vertical);
        _ = session.RenderFrame();

        Assert.AreEqual(1, countingA.CreateCount, "分屏重建树后 Counting A 视图不得重建。");
        Assert.AreEqual(1, countingB.CreateCount, "分屏重建树后 Counting B 视图不得重建。");
        Assert.AreSame(cachedA, control.ViewFor(countingA));
        Assert.AreSame(cachedB, control.ViewFor(countingB));
        Assert.AreSame(cachedTerm, control.ViewFor(terminalDoc));
    });

    [TestMethod]
    public void ChangingDefaultEdge_ReflowsSplitPanesAndIndicator_WithoutReplacingViews() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace();
        var first = new CountingDocument("first", "First");
        var second = new CountingDocument("second", "Second");
        workspace.AddDocument(first);
        workspace.AddDocument(second);
        workspace.SplitDocument(second, DockOrientation.Horizontal);
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        NodeArena arena = session.Arena;
        Assert.HasCount(2, control.GroupControls);

        foreach (DockTabsPosition edge in new[] { DockTabsPosition.Bottom, DockTabsPosition.Left, DockTabsPosition.Right, DockTabsPosition.Top })
        {
            workspace.DefaultTabsPosition = edge;
            SettleLayout(session);
            foreach (DockGroupControl pane in control.GroupControls)
            {
                LayoutRect group = Bounds(arena, pane.RootNode);
                LayoutRect strip = Bounds(arena, pane.TabStripNode);
                LayoutRect separator = Bounds(arena, Find(arena, pane.RootNode, "vela-dock-sep"));
                LayoutRect body = Bounds(arena, Find(arena, pane.RootNode, "vela-dock-content-area"));
                LayoutRect line = Bounds(arena, Find(arena, pane.RootNode, "vela-dock-indicator"));
                LayoutRect tab = Bounds(arena, pane.GetTabNodeAt(0));
                Assert.IsTrue(body.Width > 0 && body.Height > 0 && tab.Width > 0 && tab.Height > 0);
                if (edge is DockTabsPosition.Left or DockTabsPosition.Right)
                {
                    bool left = edge == DockTabsPosition.Left;
                    Assert.AreEqual(group.Height, strip.Height, 0.5f);
                    Assert.AreEqual(left ? group.X : body.Right + 1f, strip.X, 0.5f);
                    Assert.AreEqual(left ? strip.Right : body.Right, separator.X, 0.5f);
                    Assert.AreEqual(1f, separator.Width, 0.5f);
                    Assert.AreEqual(group.Height, separator.Height, 0.5f);
                    Assert.AreEqual(2f, line.Width, 0.5f);
                    Assert.AreEqual(left ? strip.Right - 2f : strip.X, line.X, 0.5f);
                    Assert.AreEqual(tab.Height, line.Height, 0.5f);
                }
                else
                {
                    bool top = edge == DockTabsPosition.Top;
                    Assert.AreEqual(group.Width, strip.Width, 0.5f);
                    Assert.AreEqual(top ? group.Y : body.Bottom + 1f, strip.Y, 0.5f);
                    Assert.AreEqual(top ? strip.Bottom : body.Bottom, separator.Y, 0.5f);
                    Assert.AreEqual(1f, separator.Height, 0.5f);
                    Assert.AreEqual(group.Width, separator.Width, 0.5f);
                    Assert.AreEqual(2f, line.Height, 0.5f);
                    Assert.AreEqual(tab.Width, line.Width, 0.5f);
                }
                Assert.AreEqual(tab.Y, line.Y, 0.5f);
            }
        }
        Assert.AreEqual(1, first.CreateCount);
        Assert.AreEqual(1, second.CreateCount);
    });

    [TestMethod]
    [DataRow(11f)]
    [DataRow(13f)]
    [DataRow(16f)]
    public void TabMenu_UsesSecondaryFont(float fontSize) => HeadlessUi.RunOnUi(session =>
    {
        session.ThemeState.ApplyFontSettings(fontSize);
        var workspace = new DockWorkspace();
        workspace.AddDocument(new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl())
        {
            Title = "test", ConnectionStatus = SessionStatus.Connected,
            Profile = new SessionProfile { Name = "test", Host = "test.invalid" }
        }));
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        NodeArena arena = session.Arena;
        NodeId tab = control.GroupControls.Single().GetTabNodeAt(0);
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, tab) { PointerButton = 2, PointerX = 343, PointerY = 45 });
        SettleLayout(session);
        var entry = session.Session.Context.Overlays.Topmost;
        Assert.IsNotNull(entry);
        NodeId panel = Find(arena, entry.ContentNode, "arc-context-menu-panel");
        NodeId last = Nodes(arena, panel, "arc-context-menu-item").Last();
        var label = Find(arena, last, "arc-context-menu-label");
        Assert.AreEqual(session.ThemeState.FontSize11, arena.GetVisualStyle(label).FontSize, 0.1f);
    });

    [TestMethod]
    public void TabMenu_DistinguishesBulkCloseFromSingleCloseAndKeepsPointerAnchor() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace();
        workspace.AddDocument(new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "demo" }));
        var dock = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        NodeArena arena = session.Arena;
        NodeId tab = dock.GroupControls.Single().GetTabNodeAt(0);
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, tab) { PointerButton = 2, PointerX = 343, PointerY = 45 });
        SettleLayout(session);
        var menu = session.Session.Context.Overlays.Topmost;
        Assert.IsNotNull(menu);
        Assert.AreEqual(343f, menu.AnchorPlacement?.AnchorRect.X);
        Assert.AreEqual(45f, menu.AnchorPlacement?.AnchorRect.Y);
        NodeId Label(string key) => Nodes(arena, menu.ContentNode, "arc-context-menu-label")
            .Single(node => arena.GetText(node) == Strings.Get(key));
        uint warning = session.ThemeState.Tokens.Value.Error.Packed;
        Assert.AreNotEqual(warning, arena.GetVisualStyle(Label("Dock_Close")).TextColorRgba);
        foreach (string key in new[] { "Dock_CloseOthers", "Dock_CloseAll", "Dock_CloseLeft", "Dock_CloseRight" })
        {
            Assert.AreEqual(warning, arena.GetVisualStyle(Label(key)).TextColorRgba, key);
        }
    });

    [TestMethod]
    public void Tooltip_TracksTheSecondaryFontAcrossChanges() => HeadlessUi.RunOnUi(session =>
    {
        var tip = session.Mount(new ArcTooltip { Text = "连接信息" });
        foreach (float size in new[] { 11f, 13f, 16f })
        {
            session.ThemeState.ApplyFontSettings(size);
            tip.Show();
            SettleLayout(session);
            NodeId text = Find(session.Arena, tip.TooltipNode, "arc-tooltip-text");
            Assert.AreEqual(session.ThemeState.FontSize11, session.Arena.GetVisualStyle(text).FontSize, 0.1f);
            tip.Hide();
            SettleLayout(session);
        }
    });

    [TestMethod]
    public void TabMenu_ChecksEffectiveEdge_AndEnablesWrappingOnlyOnHorizontalStrips() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace { DefaultTabsPosition = DockTabsPosition.Left };
        workspace.AddDocument(new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "edge" }));
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        DockGroupControl pane = control.GroupControls.Single();
        NodeArena arena = session.Arena;

        NodeId OpenMenu(string selectedKey, bool wrapEnabled, string targetKey)
        {
            arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, pane.GetTabNodeAt(0)) { PointerButton = 2 });
            SettleLayout(session);
            NodeId menu = session.Session.Context.Overlays.Topmost!.ContentNode;
            NodeId Item(string key) => Nodes(arena, menu, "arc-context-menu-item")
                .Single(node => SemanticsTree.ResolveNode(arena, node).Name == Strings.Get(key));
            // arc-menu-icon 是节点调试名；ArcContextMenu 实际挂载的样式类是 arc-context-menu-icon。
            // WowUI 0.1.12 起开启默认 ReserveIconColumn 图标列对齐占位，无图标行也会挂空占位容器，因此只统计实际挂有图标子节点的槽位。
            foreach (string key in new[] { "Dock_TabsTop", "Dock_TabsBottom", "Dock_TabsLeft", "Dock_TabsRight" })
            {
                int checkCount = Nodes(arena, Item(key), "arc-context-menu-icon")
                    .Count(node => !arena.GetTopology(node).FirstChild.IsNone);
                Assert.AreEqual(key == selectedKey ? 1 : 0, checkCount, key);
            }
            Assert.AreEqual(wrapEnabled, SemanticsTree.ResolveNode(arena, Item("Dock_MultiRowTabs")).IsEnabled);
            return Item(targetKey);
        }

        NodeId bottom = OpenMenu("Dock_TabsLeft", false, "Dock_TabsBottom");
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, bottom));
        Assert.AreEqual(DockTabsPosition.Bottom, workspace.PrimaryGroup.TabsPosition);
        Assert.IsTrue(workspace.PrimaryGroup.HasCustomTabsPosition);
        workspace.DefaultTabsPosition = DockTabsPosition.Right;
        SettleLayout(session);
        NodeId right = OpenMenu("Dock_TabsBottom", true, "Dock_TabsRight");
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, right));
        Assert.AreEqual(DockTabsPosition.Right, workspace.PrimaryGroup.TabsPosition);
        Assert.IsFalse(workspace.PrimaryGroup.HasCustomTabsPosition);
    });

    [TestMethod]
    public void SideStrip_ReservesNewTabButtons_ScrollsVertically_AndRevealsActiveTab() => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace { DefaultTabsPosition = DockTabsPosition.Left, MultiRowTabs = true };
        var control = new DockWorkspaceControl { Workspace = workspace };
        DockGroup? requested = null;
        control.NewTabRequested += group => requested = group;
        control.NewTabMenuRequested += (_, _) => { };
        session.Mount(control);
        SettleLayout(session);
        NodeArena arena = session.Arena;
        DockGroupControl pane = control.GroupControls.Single();
        NodeId strip = pane.TabStripNode;
        NodeId plus = Find(arena, strip, "vela-dock-nav-btn");
        NodeId menu = Find(arena, strip, "vela-dock-nav-menu-btn");
        Assert.IsTrue(Bounds(arena, plus).X >= Bounds(arena, strip).X);
        Assert.IsTrue(Bounds(arena, menu).Right <= Bounds(arena, strip).Right);
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, plus));
        Assert.AreSame(workspace.PrimaryGroup, requested);

        var first = new CountingDocument("first", "First");
        workspace.AddDocument(first);
        SettleLayout(session);
        Assert.AreEqual(Bounds(arena, pane.GetTabNodeAt(0)).Bottom + 2f, Bounds(arena, plus).Y, 0.5f);
        for (int i = 1; i < 12; i++)
        {
            workspace.AddDocument(new CountingDocument($"doc-{i}", $"Tab {i}"));
        }
        workspace.ActivateDocument(first);
        SettleLayout(session);
        NodeId scroll = Find(arena, strip, "vela-dock-scroll");
        NodeId overflow = Find(arena, strip, "vela-dock-overflow");
        NodeId[] nav = Nodes(arena, overflow, "vela-dock-nav-btn").ToArray();
        Assert.HasCount(3, nav);
        Assert.AreEqual(Bounds(arena, strip).Bottom, Bounds(arena, overflow).Bottom, 0.5f);
        Assert.AreEqual(Bounds(arena, scroll).Bottom + 2f, Bounds(arena, plus).Y, 0.5f);
        Assert.IsTrue(arena.GetState(nav[0]).HasFlag(ElementStateFlags.Disabled));
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, nav[1]));
        SettleLayout(session);
        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, scroll);
        Assert.IsTrue(state.ScrollOffsetY > 0f);
        Assert.AreEqual(0f, state.ScrollOffsetX);
        Assert.IsFalse(arena.GetState(nav[0]).HasFlag(ElementStateFlags.Disabled));
        arena.DispatchEvent(new RoutedEvent(EventKind.Scroll, scroll) { DeltaY = -1f });
        Assert.IsTrue(LayoutStyleTable.GetScrollState(arena, scroll).ScrollOffsetY < state.ScrollOffsetY);
        workspace.ActivateDocument(workspace.PrimaryGroup.Documents[^1]);
        SettleLayout(session);
        Assert.AreEqual(Bounds(arena, scroll).Bottom, Bounds(arena, pane.GetTabNodeAt(11)).Bottom, 0.5f);
        Assert.IsTrue(arena.GetState(nav[1]).HasFlag(ElementStateFlags.Disabled));
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, nav[2]));
        var overlays = session.Session.Context.Overlays;
        Assert.AreEqual(OverlayPlacement.RightBottom, overlays.Topmost?.AnchorPlacement?.Placement);
        overlays.CloseTopmost();

        workspace.DefaultTabsPosition = DockTabsPosition.Bottom;
        SettleLayout(session);
        Assert.IsFalse(Nodes(arena, strip, "vela-dock-overflow").Any());
        Assert.IsTrue(Bounds(arena, strip).Height > 35f);
        Assert.AreEqual(Bounds(arena, pane.RootNode).Bottom, Bounds(arena, strip).Bottom, 0.5f);
        Assert.AreEqual(0f, LayoutStyleTable.GetScrollState(arena, scroll).ScrollOffsetY);

        workspace.MultiRowTabs = false;
        SettleLayout(session);
        overflow = Find(arena, strip, "vela-dock-overflow");
        nav = Nodes(arena, overflow, "vela-dock-nav-btn").ToArray();
        Assert.IsTrue(LayoutStyleTable.GetScrollState(arena, scroll).ScrollOffsetX > 0f);
        arena.DispatchEvent(new RoutedEvent(EventKind.Click, nav[2]));
        Assert.AreEqual(OverlayPlacement.TopRight, overlays.Topmost?.AnchorPlacement?.Placement);
        overlays.CloseTopmost();
    }, width: 540, height: 240);

    [TestMethod]
    [DataRow(DockTabsPosition.Bottom)]
    [DataRow(DockTabsPosition.Right)]
    public void DragTab_ReordersByMiddleOfTargetOnStripAxis(DockTabsPosition edge) => HeadlessUi.RunOnUi(session =>
    {
        var workspace = new DockWorkspace { DefaultTabsPosition = edge, MultiRowTabs = true };
        var first = new CountingDocument("first", "First");
        var second = new CountingDocument("second", "Second");
        workspace.AddDocument(first);
        workspace.AddDocument(second);
        var control = session.Mount(new DockWorkspaceControl { Workspace = workspace });
        SettleLayout(session);
        NodeArena arena = session.Arena;
        DockGroupControl pane = control.GroupControls.Single();
        NodeId source = pane.GetTabNodeAt(0);
        LayoutRect start = Bounds(arena, source);
        LayoutRect target = Bounds(arena, pane.GetTabNodeAt(1));
        float x = edge == DockTabsPosition.Bottom ? target.Right - 2f : target.X + 2f;
        float y = edge == DockTabsPosition.Bottom ? target.Y + 2f : target.Bottom - 2f;
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, source) { PointerX = start.X + 2f, PointerY = start.Y + 2f });
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerMove, source) { PointerX = x, PointerY = y });
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, source) { PointerX = x, PointerY = y });
        Assert.AreSame(second, workspace.PrimaryGroup.Documents[0]);
        Assert.AreSame(first, workspace.PrimaryGroup.Documents[1]);
    });

    private static void SettleLayout(WowUiTestSession session)
    {
        // 模板重排 → 按溢出结果挂载导航按钮 → 更新视口与强调线。
        for (int i = 0; i < 3; i++)
        {
            session.RenderFrame();
        }
    }

    private static LayoutRect Bounds(NodeArena arena, NodeId node) => OverlayPositioner.ComputeNodeViewportRect(arena, node);

    private static NodeId Find(NodeArena arena, NodeId root, string name) => Nodes(arena, root, name).Single();

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root, string name)
    {
        ushort atom = CssAtomRegistry.Intern(name);
        return Descendants(root).Where(node => arena.GetClassAtoms(node).Contains(atom));

        IEnumerable<NodeId> Descendants(NodeId parent)
        {
            for (NodeId child = arena.GetTopology(parent).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
            {
                yield return child;
                foreach (NodeId descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    private sealed class CountingDocument : DockDocument, IDockViewProvider
    {
        public CountingDocument(string id, string title)
        {
            Id = id;
            Title = title;
        }

        public int CreateCount { get; private set; }

        public WowComponent CreateView()
        {
            CreateCount++;
            return new StubPanelComponent(Id);
        }
    }

    private sealed class StubPanelComponent(string label) : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeId root = ctx.CreateElement(ElementTag.Div, $"StubPanel.{label}");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration
            {
                FlexGrow = 1f,
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f),
            });
            ctx.CreateText(root, label, $"StubPanel.Text.{label}");
            return root;
        }
    }
}
