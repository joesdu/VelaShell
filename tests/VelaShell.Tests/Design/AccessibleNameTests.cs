using NSubstitute;
using VelaShell.Behaviors;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Tests.Design;

/// <summary>
/// 无障碍名称与 <see cref="SemanticsTree" /> 同步测试（WowUI）。
/// </summary>
[TestClass]
[TestCategory("Design")]
public sealed class AccessibleNameTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => HeadlessUi.EnsureInitialized();

    [TestMethod]
    public void AnIconButtonTakesItsNameFromTheTooltip()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId button = arena.CreateNode(ElementTag.Button, "NewConnectionBtn");
            NodeId icon = arena.CreateNode(ElementTag.Path, "Icon");
            arena.AppendChild(button, icon);

            AccessibleName.Apply(arena, button, "新建连接", SemanticsRole.Button);

            Assert.IsTrue(SemanticsTree.TryGetOverride(arena, button, out SemanticsOverride sem));
            Assert.AreEqual("新建连接", sem.Name);
            Assert.AreEqual(SemanticsRole.Button, sem.Role);
        });
    }

    [TestMethod]
    public void AnExplicitNameIsNeverOverwritten()
    {
        // 显式写过的名字是作者刻意为读屏器准备的,通常比提示更准确。
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId button = arena.CreateNode(ElementTag.Button, "ExplicitBtn");
            AccessibleName.SetName(arena, button, "刻意写的名字", SemanticsRole.Button);

            AccessibleName.Apply(arena, button, "提示文案", SemanticsRole.Button);

            Assert.IsTrue(SemanticsTree.TryGetOverride(arena, button, out SemanticsOverride sem));
            Assert.AreEqual("刻意写的名字", sem.Name);
        });
    }

    [TestMethod]
    public void ATextButtonIsLeftAlone()
    {
        // 文字按钮的内容本身就是名字,读屏器读得到,不必再套一层。
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId button = arena.CreateNode(ElementTag.Button, "SaveBtn");
            NodeId text = arena.CreateNode(ElementTag.Text, "SaveText");
            arena.SetText(text, "保存");
            arena.AppendChild(button, text);

            AccessibleName.Apply(arena, button, "保存全部设置", SemanticsRole.Button);

            Assert.IsFalse(SemanticsTree.TryGetOverride(arena, button, out SemanticsOverride sem)
                           && !string.IsNullOrEmpty(sem.Name));
        });
    }

    [TestMethod]
    public void AButtonWithNeitherTooltipNorTextGetsNothing()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId button = arena.CreateNode(ElementTag.Button, "EmptyBtn");

            AccessibleName.Apply(arena, button, null, SemanticsRole.Button);
            AccessibleName.Apply(arena, button, "   ", SemanticsRole.Button);

            Assert.IsFalse(SemanticsTree.TryGetOverride(arena, button, out SemanticsOverride sem)
                           && !string.IsNullOrEmpty(sem.Name));
        });
    }

    [TestMethod]
    public void ASettingsToggleTakesItsNameFromTheRowLabel()
    {
        // 设置页的开关自己一个字都没有,说明全在同一行左侧的标签上。
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId row = arena.CreateNode(ElementTag.Div, "Row");
            NodeId label = arena.CreateNode(ElementTag.Text, "RowLabel");
            arena.SetText(label, "启动时检查更新");
            arena.ToggleClass(label, CssAtomRegistry.Intern("row-label"), true);
            NodeId toggle = arena.CreateNode(ElementTag.Button, "Toggle");
            arena.AppendChild(row, label);
            arena.AppendChild(row, toggle);

            AccessibleName.ApplyRowLabel(arena, toggle, role: SemanticsRole.CheckBox);

            Assert.IsTrue(SemanticsTree.TryGetOverride(arena, toggle, out SemanticsOverride sem));
            Assert.AreEqual("启动时检查更新", sem.Name);
            Assert.AreEqual(SemanticsRole.CheckBox, sem.Role);
        });
    }

    [TestMethod]
    public void ARowLabelNeverReachesIntoTheNeighbouringRow()
    {
        // 往上找得太深会窜到隔壁行的标签,给出一个错的名字 —— 那比没有名字更糟。
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId stack = arena.CreateNode(ElementTag.Div, "Stack");
            NodeId row1 = arena.CreateNode(ElementTag.Div, "Row1");
            NodeId neighbour = arena.CreateNode(ElementTag.Text, "NeighbourLabel");
            arena.SetText(neighbour, "隔壁行的标签");
            arena.ToggleClass(neighbour, CssAtomRegistry.Intern("row-label"), true);
            arena.AppendChild(row1, neighbour);

            NodeId row2 = arena.CreateNode(ElementTag.Div, "Row2");
            NodeId inner1 = arena.CreateNode(ElementTag.Div, "Inner1");
            NodeId inner2 = arena.CreateNode(ElementTag.Div, "Inner2");
            NodeId inner3 = arena.CreateNode(ElementTag.Div, "Inner3");
            NodeId toggle = arena.CreateNode(ElementTag.Button, "Toggle");
            arena.AppendChild(inner3, toggle);
            arena.AppendChild(inner2, inner3);
            arena.AppendChild(inner1, inner2);
            arena.AppendChild(row2, inner1);

            arena.AppendChild(stack, row1);
            arena.AppendChild(stack, row2);

            AccessibleName.ApplyRowLabel(arena, toggle);

            Assert.IsFalse(SemanticsTree.TryGetOverride(arena, toggle, out SemanticsOverride sem)
                           && !string.IsNullOrEmpty(sem.Name));
        });
    }

    [TestMethod]
    public void TheTerminalIntroducesItselfAsANamedSemanticsNode()
    {
        // 终端整片是自绘网格:挂载后通过 TerminalAutomationPeer 把名称与角色写入 SemanticsTree。
        HeadlessUi.RunOnUi(ui =>
        {
            using var terminal = new VelaTerminalControl { AccessibleName = "root@10.0.0.5" };
            ui.Mount(terminal);
            terminal.AttachContext(ui.Session.Context, ui.Pipeline, ui.Session.Dispatcher, ui.Clipboard);
            _ = ui.RenderFrame();

            var peer = new TerminalAutomationPeer(terminal);
            peer.SyncTo(ui.Arena, terminal.RootNode);

            Assert.AreEqual(SemanticsRole.TextBox, TerminalAutomationPeer.Role);
            Assert.AreEqual("Terminal", TerminalAutomationPeer.ClassName);
            Assert.AreEqual("root@10.0.0.5", peer.Name);

            Assert.IsTrue(SemanticsTree.TryGetOverride(ui.Arena, terminal.RootNode, out SemanticsOverride sem));
            Assert.AreEqual(SemanticsRole.TextBox, sem.Role);
            Assert.AreEqual("root@10.0.0.5", sem.Name);
        });
    }

    [TestMethod]
    public void SettingsWindow_MountsEverySectionAndExposesInteractiveControls()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            ISettingsService settings = Substitute.For<ISettingsService>();
            IThemeService theme = Substitute.For<IThemeService>();
            settings.GetSettingsAsync().Returns(new AppSettings());
            var viewModel = new SettingsViewModel(settings, theme);
            var view = new SettingsView(viewModel);
            ui.Mount(view);

            int buttonNodes = 0;
            foreach (SettingsSectionKey key in Enum.GetValues<SettingsSectionKey>())
            {
                view.SelectSection(key);
                XTestWire.PumpUi();
                _ = ui.RenderFrame();
                buttonNodes += CountInteractiveButtons(ui.Arena, view.RootNode);
            }

            Assert.IsGreaterThan(10, buttonNodes,
                $"设置窗口各分页只扫到 {buttonNodes} 个按钮节点 —— 扫描八成失效了。");
        });
    }

    [TestMethod]
    [DynamicData(nameof(NamedSurfaces))]
    public void MainSurfaces_MountCleanlyAndExposeInteractiveButtons(string surface, Func<WowComponent> build)
    {
        HeadlessUi.RunOnUi(ui =>
        {
            WowComponent component = build();
            ui.Mount(component);
            XTestWire.PumpUi();
            _ = ui.RenderFrame();

            int buttons = CountInteractiveButtons(ui.Arena, component.RootNode);
            Assert.IsGreaterThan(0, buttons, $"{surface}:一个按钮节点都没扫到。");
        });
    }

    public static IEnumerable<object[]> NamedSurfaces =>
    [
        ["远端文件面板", () => (WowComponent)new FileBrowserView(
            new FileBrowserViewModel(Substitute.For<ISftpService>(), Guid.NewGuid()) { IsVisible = true })],
        ["传输浮窗", () => (WowComponent)new FileTransferView(BuildVisibleTransferPanel())],
        ["本地文件面板", () => (WowComponent)new LocalFilePaneView(
            new LocalFilePaneViewModel(new TransferOptions()))]
    ];

    private static FileTransferViewModel BuildVisibleTransferPanel()
    {
        var viewModel = new FileTransferViewModel();
        viewModel.AddTransfer(new TransferTask
        {
            Id = Guid.NewGuid(),
            Type = TransferType.Upload,
            LocalPath = "/tmp/app.conf",
            RemotePath = "/etc/app.conf",
            Status = TransferStatus.InProgress
        });
        viewModel.ShowPanel();
        return viewModel;
    }

    private static int CountInteractiveButtons(NodeArena arena, NodeId root)
    {
        if (root.IsNone || !arena.IsAlive(root))
        {
            return 0;
        }
        int count = arena.GetTag(root) == ElementTag.Button ? 1 : 0;
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            count += CountInteractiveButtons(arena, child);
            child = arena.GetTopology(child).NextSibling;
        }
        return count;
    }
}
