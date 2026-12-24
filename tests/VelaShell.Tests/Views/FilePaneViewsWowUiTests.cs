using NSubstitute;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Terminal.Emulation;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Views;

/// <summary>
/// 文件面板系列视图与交互控制器无头测试：
/// 覆盖 <see cref="FileBrowserView" />、<see cref="LocalFilePaneView" />、<see cref="LocalPathBar" />、
/// <see cref="SftpDocumentView" />、<see cref="DualSftpDocumentView" />、<see cref="FileTransferView" />、
/// <see cref="FilePaneKeys" /> 与 <see cref="MarqueeSelection" />。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("FilePaneUI")]
public sealed class FilePaneViewsWowUiTests
{
    [TestMethod]
    public void FileBrowserAndLocalFilePaneAndPathBar_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        ISftpService sftp = CreateEmptySftp();
        var remoteVm = new FileBrowserViewModel(sftp, Guid.NewGuid())
        {
            IsVisible = true,
            TransferOptions = new TransferOptions()
        };
        var remoteView = new FileBrowserView { DataContext = remoteVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, remoteView, nameof(FileBrowserView));

        using LocalFilePaneViewModel localVm = UnwatchedLocalFileSystem.NewPane();
        var localView = new LocalFilePaneView { DataContext = localVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, localView, nameof(LocalFilePaneView));

        var pathBar = new LocalPathBar(localVm);
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, pathBar, nameof(LocalPathBar));

        localVm.BeginPathEdit();
        FrameMetrics editFrame = WowUiViewTestHelpers.ForceRenderFrame(session, pathBar.RootNode);
        Assert.IsTrue(pathBar.IsPathEditing);
        Assert.IsGreaterThan(0, editFrame.DrawCommands);
        localVm.CancelPathEdit();
    });

    [TestMethod]
    public void SftpDualSftpAndFileTransferViews_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        ISftpService sftp = CreateEmptySftp();
        var profileA = new SessionProfile { Name = "srv-a", Host = "10.0.0.1", Port = 22, Username = "root" };
        var profileB = new SessionProfile { Name = "srv-b", Host = "10.0.0.2", Port = 22, Username = "root" };
        var transferVm = new FileTransferViewModel();

        var sftpVm = new SftpDocumentViewModel(
            profileA,
            Guid.NewGuid(),
            static (_, _) => Task.CompletedTask,
            sftp,
            new TransferOptions(),
            transferVm);
        var sftpView = new SftpDocumentView { DataContext = sftpVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, sftpView, nameof(SftpDocumentView));

        var dualVm = new DualSftpDocumentViewModel(
            new DualSftpEndpoint(profileA, Guid.NewGuid(), null, static (_, _) => Task.CompletedTask),
            new DualSftpEndpoint(profileB, Guid.NewGuid(), null, static (_, _) => Task.CompletedTask),
            sftp,
            new TransferOptions(),
            transferVm);
        var dualView = new DualSftpDocumentView { DataContext = dualVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, dualView, nameof(DualSftpDocumentView));

        transferVm.IsPanelVisible = true;
        var transferView = new FileTransferView { DataContext = transferVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, transferView, nameof(FileTransferView));
    });

    [TestMethod]
    public void FilePaneKeys_ClassifiesShortcutsRespectsInputsAndOwnsAltNavigation() => HeadlessUi.RunOnUi(session =>
    {
        NodeArena arena = session.Arena;
        NodeId paneRoot = arena.CreateNode(ElementTag.Div, "TestPaneRoot");
        arena.ToggleClass(paneRoot, CssAtomRegistry.Intern("vela-file-pane-root"), true);
        NodeId listNode = arena.CreateNode(ElementTag.Div, "TestFileList");
        NodeId rowNode = arena.CreateNode(ElementTag.Div, "TestFileRow");
        NodeId toolbarBtn = arena.CreateNode(ElementTag.Button, "TestToolbarBtn");
        NodeId inputNode = arena.CreateNode(ElementTag.Input, "TestFilterInput");

        arena.AppendChild(session.Session.Context.Root, paneRoot);
        arena.AppendChild(paneRoot, listNode);
        arena.AppendChild(listNode, rowNode);
        arena.AppendChild(paneRoot, toolbarBtn);
        arena.AppendChild(paneRoot, inputNode);

        try
        {
            Assert.AreEqual(FilePaneKeyAction.Refresh,
                FilePaneKeys.Classify(KeyEvt(rowNode, VirtualKey.F5), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.Rename,
                FilePaneKeys.Classify(KeyEvt(rowNode, VirtualKey.F2), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.Delete,
                FilePaneKeys.Classify(KeyEvt(rowNode, VirtualKey.Delete), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.Back,
                FilePaneKeys.Classify(KeyEvt(rowNode, VirtualKey.Left, KeyModifiers.Alt), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.Forward,
                FilePaneKeys.Classify(KeyEvt(rowNode, VirtualKey.Right, KeyModifiers.Alt), arena, listNode));

            // F2 与 Delete 仅在焦点位于列表内时触发；工具栏按钮上不误触。
            Assert.AreEqual(FilePaneKeyAction.None,
                FilePaneKeys.Classify(KeyEvt(toolbarBtn, VirtualKey.F2), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.None,
                FilePaneKeys.Classify(KeyEvt(toolbarBtn, VirtualKey.Delete), arena, listNode));

            // 文本输入框内所有面板热键均应放行。
            Assert.AreEqual(FilePaneKeyAction.None,
                FilePaneKeys.Classify(KeyEvt(inputNode, VirtualKey.F5), arena, listNode));
            Assert.AreEqual(FilePaneKeyAction.None,
                FilePaneKeys.Classify(KeyEvt(inputNode, VirtualKey.Delete), arena, listNode));

            // Alt+←/→ 归属判定。
            Assert.IsTrue(FilePaneKeys.OwnsPaneNavigationKey(arena, rowNode, TerminalKey.Left, KeyModifiers.Alt));
            Assert.IsTrue(FilePaneKeys.OwnsPaneNavigationKey(arena, rowNode, TerminalKey.Right, KeyModifiers.Alt));
            Assert.IsFalse(FilePaneKeys.OwnsPaneNavigationKey(arena, rowNode, TerminalKey.Up, KeyModifiers.Alt));
            Assert.IsFalse(FilePaneKeys.OwnsPaneNavigationKey(arena, inputNode, TerminalKey.Left, KeyModifiers.Alt));

            // 过滤框 Esc 关闭、Enter 保持并交回焦点。
            int focused = 0;
            int closed = 0;
            Assert.IsTrue(FilePaneFilter.HandleKey(KeyEvt(inputNode, VirtualKey.Escape), () => focused++, () => closed++));
            Assert.AreEqual(1, closed);
            Assert.IsTrue(FilePaneFilter.HandleKey(KeyEvt(inputNode, VirtualKey.Enter), () => focused++, () => closed++));
            Assert.AreEqual(1, closed);
            Assert.IsFalse(FilePaneFilter.HandleKey(KeyEvt(inputNode, VirtualKey.A), () => focused++, () => closed++));
        }
        finally
        {
            arena.DestroySubtree(paneRoot);
        }
    });

    [TestMethod]
    public void MarqueeSelection_SweepsRowsOnDragAndDetectsDndSurface() => HeadlessUi.RunOnUi(session =>
    {
        NodeArena arena = session.Arena;
        NodeId listNode = arena.CreateNode(ElementTag.Div, "MarqueeList");
        NodeId overlayNode = arena.CreateNode(ElementTag.Div, "MarqueeOverlay");
        NodeId dndNode = arena.CreateNode(ElementTag.Div, "DndRow");
        arena.ToggleClass(dndNode, CssAtomRegistry.Intern("dnd-surface"), true);

        StyleResolver.SetInlineStyle(arena, listNode, new StyleDeclaration { Width = 400f, Height = 300f });
        arena.AppendChild(session.Session.Context.Root, listNode);
        arena.AppendChild(listNode, overlayNode);
        arena.AppendChild(listNode, dndNode);
        _ = session.RenderFrame();

        Assert.IsTrue(MarqueeSelection.IsDndSurface(arena, dndNode));
        Assert.IsFalse(MarqueeSelection.IsDndSurface(arena, listNode));

        IReadOnlyList<int> lastSelection = [];
        bool lastAdditive = false;
        using MarqueeSelection marquee = MarqueeSelection.Attach(
            arena,
            listNode,
            overlayNode,
            itemCount: static () => 10,
            rowHeight: static () => 28d,
            scrollOffsetY: static () => 0d,
            applySelection: (indices, additive) =>
            {
                lastSelection = indices;
                lastAdditive = additive;
            },
            canStart: static _ => true);

        LayoutRect box = arena.GetBoxModel(listNode).BorderBox;
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, listNode)
        {
            PointerButton = 0,
            PointerX = box.X + 20f,
            PointerY = box.Y + 42f,
            Modifiers = KeyModifiers.Control
        });
        Assert.IsFalse(marquee.IsActive, "未超过 4px 拖动阈值前不激活框选。");

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerMove, listNode)
        {
            PointerX = box.X + 180f,
            PointerY = box.Y + 98f,
            Modifiers = KeyModifiers.Control
        });
        Assert.IsTrue(marquee.IsActive);
        Assert.IsTrue(lastAdditive);
        Assert.AreSequenceEqual([1, 2, 3], [.. lastSelection]);

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, listNode)
        {
            PointerButton = 0,
            PointerX = box.X + 180f,
            PointerY = box.Y + 98f
        });
        Assert.IsFalse(marquee.IsActive);

        arena.DestroySubtree(listNode);
    });

    private static ISftpService CreateEmptySftp()
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        sftp.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new List<RemoteFileInfo>()));
        return sftp;
    }

    private static RoutedEvent KeyEvt(NodeId target, VirtualKey key, KeyModifiers modifiers = KeyModifiers.None) =>
        new(EventKind.KeyDown, target)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers
        };
}
