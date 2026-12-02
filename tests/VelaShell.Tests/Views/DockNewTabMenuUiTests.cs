using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;

namespace VelaShell.Tests.Views;

/// <summary>
/// 标签条「+」旁边的「▾」(本地终端入口方案 A)与空工作区快捷入口的挂载点(方案 B)。
/// </summary>
/// <remarks>
/// 两样都是停靠层的通用能力:停靠层不知道菜单里有什么、空工作区里摆什么,只报「哪一格、锚在哪」,
/// 只在宿主给了内容的时候挂。这里钉住显隐、落位与上报的那一格。
/// </remarks>
[TestClass]
[TestCategory("DockPaneUi")]
public sealed class DockNewTabMenuUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DockNewTabMenuUiTests).Assembly);

    /// <summary>没人接的「▾」点了什么也不会发生,不该摆出来;「+」都没有时它也不出现。</summary>
    [TestMethod]
    public void MenuButton_IsShownOnlyWhileTheHostHandlesIt()
    {
        _session.Dispatch(() =>
        {
            var workspace = new DockWorkspace();
            Add(workspace, Docs("alpha"));
            (Window window, DockWorkspaceControl dock) = Show(workspace, 800, 300);
            DockGroupControl group = Groups(dock).Single();
            Button caret = Named<Button>(group, "NewTabMenuButton");

            static void Menu(DockGroup g, Control a)
            {
            }
            dock.NewTabMenuRequested += Menu;
            Pump(window);
            Assert.IsFalse(caret.IsVisible, "「+」没接时「▾」也不单独出现");

            dock.NewTabRequested += _ => { };
            Pump(window);
            Assert.IsTrue(caret.IsVisible);

            dock.NewTabMenuRequested -= Menu;
            Pump(window);
            Assert.IsFalse(caret.IsVisible);

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>「▾」紧贴在「+」右边、同一排;横排时两枚一起让出位置,标签放不下时一起钉在视口末端。</summary>
    [TestMethod]
    public void MenuButton_SitsRightAfterThePlus_AndBothStayClearOfTheTabs()
    {
        _session.Dispatch(() =>
        {
            var workspace = new DockWorkspace();
            PluginDocument[] docs = Docs("alpha", "beta");
            Add(workspace, docs);
            (Window window, DockWorkspaceControl dock) = Show(workspace, 900, 300);
            dock.NewTabRequested += _ => { };
            dock.NewTabMenuRequested += (_, _) => { };
            Pump(window);
            DockGroupControl group = Groups(dock).Single();
            Rect plus = BoundsIn(group, Named<Button>(group, "NewTabButton"));
            Rect caret = BoundsIn(group, Named<Button>(group, "NewTabMenuButton"));

            Assert.AreEqual(plus.Right + 1, caret.Left, 0.5, "紧贴「+」");
            Assert.AreEqual(plus.Center.Y, caret.Center.Y, 0.5, "同一排");
            Assert.IsLessThan(plus.Width, caret.Width, "比「+」窄,读作它的附属");

            foreach (PluginDocument doc in Docs([.. Enumerable.Range(1, 12).Select(i => $"host-{i:00}")]))
            {
                workspace.AddDocument(doc);
            }
            Pump(window);
            ScrollViewer strip = group.TabScrollViewer;
            Rect viewport = BoundsIn(group, strip);
            caret = BoundsIn(group, Named<Button>(group, "NewTabMenuButton"));
            Assert.IsLessThanOrEqualTo(group.Bounds.Width, caret.Right, "溢出时也不伸出窗格");
            Assert.IsGreaterThan(viewport.Left + strip.Viewport.Width, caret.Left, "不压在标签上");

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>宿主把「+」换成别的动作时,提示与读屏名跟着说清楚;撤掉后回到「新建标签页」。</summary>
    [TestMethod]
    public void PlusToolTip_FollowsTheHostOverride()
    {
        _session.Dispatch(() =>
        {
            var workspace = new DockWorkspace();
            Add(workspace, Docs("alpha"));
            (Window window, DockWorkspaceControl dock) = Show(workspace, 800, 300);
            dock.NewTabRequested += _ => { };
            Pump(window);
            Button plus = Named<Button>(Groups(dock).Single(), "NewTabButton");
            Assert.AreEqual(VelaShell.Core.Resources.Strings.Get("Dock_NewTab"), ToolTip.GetTip(plus));

            dock.NewTabToolTip = "Open default local terminal (PowerShell 7)";
            Pump(window);
            Assert.AreEqual("Open default local terminal (PowerShell 7)", ToolTip.GetTip(plus));
            Assert.AreEqual("Open default local terminal (PowerShell 7)", Avalonia.Automation.AutomationProperties.GetName(plus));

            dock.NewTabToolTip = null;
            Pump(window);
            Assert.AreEqual(VelaShell.Core.Resources.Strings.Get("Dock_NewTab"), ToolTip.GetTip(plus));

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>报的是按下「▾」的那一格与「▾」自己(菜单锚点),并且那一格先成了活动窗格。</summary>
    [TestMethod]
    public void MenuButton_ReportsItsOwnPaneAndAnchor_AndActivatesThePane()
    {
        _session.Dispatch(() =>
        {
            var workspace = new DockWorkspace();
            PluginDocument[] docs = Docs("alpha", "beta", "gamma");
            Add(workspace, docs);
            workspace.SplitDocument(docs[2], DockOrientation.Horizontal);
            workspace.ActivateDocument(docs[0]);
            (Window window, DockWorkspaceControl dock) = Show(workspace, 900, 400);
            List<(DockGroup Pane, Control Anchor)> requested = [];
            dock.NewTabRequested += _ => { };
            dock.NewTabMenuRequested += (pane, anchor) => requested.Add((pane, anchor));
            Pump(window);
            DockGroupControl right = Groups(dock).Single(g => !ReferenceEquals(g.Group, workspace.PrimaryGroup));
            Button caret = Named<Button>(right, "NewTabMenuButton");

            ClickCenter(window, caret);
            Pump(window);
            Assert.HasCount(1, requested);
            Assert.AreSame(right.Group, requested[0].Pane);
            Assert.AreSame(caret, requested[0].Anchor, "菜单锚在「▾」上");
            Assert.AreSame(docs[2], workspace.ActiveDocument, "那一格成了活动窗格");

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 宿主给的快捷入口只挂在「整个工作区都空了」那一格,并顶替停靠层自带的那行通用提示;
    /// 拆分留下的空窗格不挂(那里的下一步是拖标签进来或关掉它)。
    /// </summary>
    [TestMethod]
    public void EmptyWorkspaceContent_ShowsOnlyInTheEmptyRootPane()
    {
        _session.Dispatch(() =>
        {
            var workspace = new DockWorkspace();
            (Window window, DockWorkspaceControl dock) = Show(workspace, 800, 400);
            DockGroupControl root = Groups(dock).Single();
            ContentControl actions = Named<ContentControl>(root, "NoSessionActions");
            TextBlock defaultHint = Named<TextBlock>(root, "NoSessionDefaultHint");
            Assert.IsFalse(actions.IsVisible, "宿主没给内容时不挂");
            Assert.IsTrue(defaultHint.IsVisible, "此时仍是那行通用提示");

            dock.EmptyWorkspaceContentTemplate = new FuncDataTemplate<string>((text, _) => new TextBlock { Name = "HostActions", Text = text });
            dock.EmptyWorkspaceContent = "quick actions";
            Pump(window);
            Assert.IsTrue(actions.IsVisible);
            Assert.IsFalse(defaultHint.IsVisible, "下一步由宿主来说");
            Assert.IsTrue(root.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Name == "HostActions" && t.Text == "quick actions"),
                          "按宿主给的模板画出来");

            PluginDocument[] docs = Docs("alpha");
            Add(workspace, docs);
            Pump(window);
            Assert.IsFalse(actions.IsVisible, "有了标签就收起");

            workspace.SplitDocument(docs[0], DockOrientation.Horizontal);
            workspace.CloseDocument(docs[0]);
            Pump(window);
            Assert.IsTrue(Groups(dock).All(g => !Named<ContentControl>(g, "NoSessionActions").IsVisible || g.Group?.Parent is null),
                          "拆分留下的空窗格不挂快捷入口");

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void ClickCenter(Window window, Control control)
    {
        Point spot = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                     ?? throw new AssertFailedException("控件不在可视树上。");
        window.MouseDown(spot, MouseButton.Left);
        window.MouseUp(spot, MouseButton.Left);
    }

    private static PluginDocument[] Docs(params string[] titles) =>
        [.. titles.Select((title, i) => new PluginDocument($"doc-{i}", title, "acme.demo", new Border()))];

    private static void Add(DockWorkspace workspace, IEnumerable<DockDocument> documents)
    {
        DockDocument? first = null;
        foreach (DockDocument document in documents)
        {
            workspace.AddDocument(document);
            first ??= document;
        }
        if (first is not null)
        {
            workspace.ActivateDocument(first);
        }
    }

    private static (Window Window, DockWorkspaceControl Dock) Show(DockWorkspace workspace, double width, double height)
    {
        var dock = new DockWorkspaceControl { Workspace = workspace };
        var window = new Window { Width = width, Height = height, Content = dock };
        window.Show();
        Pump(window);
        return (window, dock);
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static DockGroupControl[] Groups(DockWorkspaceControl dock) =>
        [.. dock.GetVisualDescendants().OfType<DockGroupControl>()];

    private static T Named<T>(DockGroupControl group, string name) where T : Control =>
        group.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static Rect BoundsIn(Visual root, Visual visual) =>
        new(visual.TranslatePoint(default, root) ?? throw new AssertFailedException("控件不在可视树上。"), visual.Bounds.Size);
}
