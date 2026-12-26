using NSubstitute;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Terminal.Emulation;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Controls;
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
    [DataRow(120, false)]
    [DataRow(220, false)]
    [DataRow(120, true)]
    public void FilePanes_ShortViewportKeepsHeaderAboveScrollingRows(int height, bool local) => HeadlessUi.RunOnUi(session =>
    {
        using var localVm = local ? UnwatchedLocalFileSystem.NewPane() : null;
        WowComponent pane = localVm is null ? CreateRemotePane(40) : CreateLocalPane(localVm, 40);
        session.Mount(pane);
        WowUiViewTestHelpers.ForceRenderFrame(session);
        var arena = session.Arena;
        string prefix = local ? "vela-lfp-" : "vela-fb-";
        IEnumerable<NodeId> Nodes(string role) => FindNodes(arena, pane.RootNode, prefix + role);
        LayoutRect Box(NodeId node) => OverlayPositioner.ComputeNodeViewportRect(arena, node);

        NodeId header = Nodes("col-header").Single();
        NodeId list = Nodes("list").Single();
        NodeId parent = Nodes("row-parent").Single();
        LayoutRect top = Box(header);
        Assert.AreEqual(26f, top.Height, 0.5f);
        Assert.AreEqual(Box(Nodes("topbar").Single()).Bottom, top.Y, 0.5f);
        Assert.AreEqual(top.Bottom, Box(list).Y, 0.5f);
        Assert.AreEqual(height, Box(list).Bottom, 0.5f);
        Assert.AreEqual(top.Bottom, Box(parent).Y, 0.5f);
        Assert.AreEqual(28f, Box(parent).Height, 0.5f);
        NodeId parentText = Nodes("name-text").First();
        Assert.AreEqual("..", arena.GetText(parentText));
        Assert.IsTrue(Box(parentText).Y > Box(parent).Y && Box(parentText).Bottom < Box(parent).Bottom);
        Assert.AreEqual(session.ThemeState.UiMonoFontFamily.Value, StyleResolver.GetComputedStyle(arena, parentText).FontFamily);
        NodeId glyph = Nodes("col-glyph").Single();
        Assert.IsTrue(Box(glyph).Width > session.ThemeState.FontSize10, "排序符号前的空格不能挤掉箭头。");
        foreach (NodeId label in Nodes("col-label").Append(glyph))
        {
            LayoutRect text = Box(label);
            Assert.IsTrue(text.Height > 0 && text.Y >= top.Y && text.Bottom <= top.Bottom);
        }

        session.Session.Input.OnMouseWheel(new MouseWheelEvent(100f, top.Bottom + 12f, 0f, -1f, -120, false));
        session.RenderFrame();
        NodeScrollState scroll = LayoutStyleTable.GetScrollState(arena, list);
        Assert.IsTrue(scroll.ScrollOffsetY > 0f);
        Assert.AreEqual(top.Bottom - scroll.ScrollOffsetY, Box(parent).Y, 0.5f);
        Assert.AreEqual(top, Box(header));
        arena.SetScrollOffset(list, 0f, scroll.MaxScrollY);
        session.RenderFrame();
        Assert.AreEqual(Box(list).Bottom, Box(Nodes("row").Last()).Bottom, 0.5f);
        arena.SetScrollOffset(list, 0f, 0f);
        session.RenderFrame();
        Assert.AreEqual(top.Bottom, Box(parent).Y, 0.5f);
    }, width: 1280, height: height);

    [TestMethod]
    public void FileBrowser_ScalesMonoHeadersNamesAndMetadataWithUiFont() => HeadlessUi.RunOnUi(session =>
    {
        var view = session.Mount(CreateRemotePane(2));
        var theme = session.ThemeState;
        theme.ApplyFontSettings(uiFontSize: 16f, uiMonoFontFamily: "Consolas");
        WowUiViewTestHelpers.ForceRenderFrame(session);
        var tokens = theme.Tokens.Value;
        CheckText("server-name", theme.FontSize11, tokens.TextPrimary);
        CheckText("crumb-text", theme.FontSize11, tokens.TextPrimary);
        CheckText("upload-text", theme.FontSize10, tokens.Accent);
        CheckText("col-label", theme.FontSize10, tokens.TextMuted);
        CheckText("col-glyph", theme.FontSize10, tokens.Accent);
        CheckText("name-text", theme.FontSize11, tokens.TextSecondary);
        CheckText("dir-name", theme.FontSize11, tokens.FileDirName);
        CheckText("name-text", theme.FontSize11, tokens.TextSecondary, 2);
        CheckText("cell-text", theme.FontSize11, tokens.TextTertiary);

        void CheckText(string role, float size, ColorRgba color, int index = 0)
        {
            NodeId node = FindNodes(session.Arena, view.RootNode, "vela-fb-" + role)
                .Where(n => !string.IsNullOrEmpty(session.Arena.GetText(n))).ElementAt(index);
            ComputedStyle style = StyleResolver.GetComputedStyle(session.Arena, node);
            Assert.AreEqual(theme.UiMonoFontFamily.Value, style.FontFamily, role);
            Assert.AreEqual(size, style.FontSize, role);
            Assert.AreEqual(color.Packed, style.TextColorRgba, role);
        }
    }, height: 160);

    private static FileBrowserView CreateRemotePane(int count)
    {
        var vm = new FileBrowserViewModel(CreateEmptySftp(), Guid.NewGuid())
        {
            IsVisible = true, ServerDisplayName = "测试主机", CurrentPath = "/demo", TransferOptions = new()
        };
        vm.Files.Add(RemoteFileInfoViewModel.CreateParentEntry("/"));
        for (int i = 0; i < count; i++)
        {
            string name = i == 0 ? "目录" : $"测试-gyp-{i}.txt";
            vm.Files.Add(new RemoteFileInfoViewModel(new RemoteFileInfo
            {
                FullPath = $"/demo/{name}", Name = name, IsDirectory = i == 0, Size = 4096,
                Owner = "owner", Group = "group", Permissions = "rwxr-xr-x", LastModified = DateTime.UnixEpoch
            }));
        }
        return new FileBrowserView(vm);
    }

    private static LocalFilePaneView CreateLocalPane(LocalFilePaneViewModel vm, int count)
    {
        vm.Entries.Add(new LocalFileEntry("..", "/", true, 0, DateTime.UnixEpoch, IsParentEntry: true));
        for (int i = 0; i < count; i++)
        {
            vm.Entries.Add(new LocalFileEntry($"文件-{i}", $"/demo/文件-{i}", false, 4096, DateTime.UnixEpoch));
        }
        return new LocalFilePaneView(vm);
    }

    private static IEnumerable<NodeId> FindNodes(NodeArena arena, NodeId root, string name)
    {
        ushort atom = CssAtomRegistry.Intern(name);
        return Descendants(root).Where(node => arena.HasClassAtom(node, atom));

        IEnumerable<NodeId> Descendants(NodeId parent)
        {
            for (NodeId child = arena.GetTopology(parent).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
            {
                yield return child;
                foreach (NodeId descendant in Descendants(child))
                    yield return descendant;
            }
        }
    }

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
        AssertDocumentActions(sftpView, "vela-sftpdoc-btn-text");
        AssertMeasuredSplitWidth(sftpView, "vela-sftpdoc-split");

        var dualVm = new DualSftpDocumentViewModel(
            new DualSftpEndpoint(profileA, Guid.NewGuid(), null, static (_, _) => Task.CompletedTask),
            new DualSftpEndpoint(profileB, Guid.NewGuid(), null, static (_, _) => Task.CompletedTask),
            sftp,
            new TransferOptions(),
            transferVm);
        var dualView = new DualSftpDocumentView { DataContext = dualVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, dualView, nameof(DualSftpDocumentView));
        AssertDocumentActions(dualView, "vela-dualsftp-btn-text");
        AssertMeasuredSplitWidth(dualView, "vela-dualsftp-split");

        transferVm.IsPanelVisible = true;
        var transferView = new FileTransferView { DataContext = transferVm };
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, transferView, nameof(FileTransferView));

        void AssertMeasuredSplitWidth(WowComponent document, string role)
        {
            NodeId split = FindNodes(session.Arena, document.RootNode, role).Single();
            float width = session.Arena.GetBoxModel(split).BorderBox.Width;
            Assert.IsGreaterThan(0f, width);
            if (document is SftpDocumentView sftp)
            {
                Assert.AreEqual(width, sftp.SplitContainerSizePx, 1f);
            }
            else if (document is DualSftpDocumentView dual)
            {
                Assert.AreEqual(width, dual.SplitContainerSizePx, 1f);
            }
            else
            {
                Assert.Fail($"Unexpected split document type: {document.GetType().Name}");
            }
        }

        void AssertDocumentActions(WowComponent document, string name)
        {
            NodeId action = FindNodes(session.Arena, document.RootNode, name).First();
            ComputedStyle style = StyleResolver.GetComputedStyle(session.Arena, action);
            Assert.AreEqual(session.ThemeState.UiFontFamily.Value, style.FontFamily);
            Assert.AreEqual(session.ThemeState.FontSize11, style.FontSize);
            Assert.AreEqual(session.ThemeState.Tokens.Value.TextSecondary.Packed, style.TextColorRgba);
        }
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
    [DataRow(false)]
    [DataRow(true)]
    public void FilePanes_HoverDoesNotSelectAndDragEndsOnOutsideRelease(bool local) => HeadlessUi.RunOnUi(session =>
    {
        using var localVm = local ? UnwatchedLocalFileSystem.NewPane() : null;
        WowComponent pane = localVm is null ? CreateRemotePane(4) : CreateLocalPane(localVm, 4);
        session.Mount(pane);
        WowUiViewTestHelpers.ForceRenderFrame(session);
        var arena = session.Arena;
        var input = session.Session.Input;
        string prefix = local ? "vela-lfp-" : "vela-fb-";
        IEnumerable<NodeId> Nodes(string role) => FindNodes(arena, pane.RootNode, prefix + role);
        var list = Nodes("list").Single();
        var rows = Nodes("row").ToArray();
        var overlay = Nodes("marquee").Single();
        LayoutRect box = OverlayPositioner.ComputeNodeViewportRect(arena, list);
        float x = box.X + 120, start = box.Y + 160, end = box.Y + 70;

        input.OnPointerMoved(x, start);
        input.OnPointerMoved(x + 60, end);
        session.RenderFrame();
        Assert.IsTrue(arena.GetState(rows[2]).HasFlag(ElementStateFlags.Hover));
        Assert.IsEmpty(Nodes("row-selected").ToArray());
        Assert.AreEqual(0f, StyleResolver.GetComputedStyle(arena, overlay).Opacity);

        input.OnPointerDown(x, start);
        input.OnPointerMoved(x + 2, start - 2);
        session.RenderFrame();
        Assert.AreEqual(0f, StyleResolver.GetComputedStyle(arena, overlay).Opacity);
        input.OnPointerMoved(x + 60, end);
        session.RenderFrame();
        Assert.IsGreaterThan(0f, StyleResolver.GetComputedStyle(arena, overlay).Opacity);
        Assert.AreEqual(60f, arena.GetBoxModel(overlay).BorderBox.Width);
        Assert.AreSequenceEqual(rows[2..], Nodes("row-selected").ToArray());

        input.OnPointerUp(x, box.Y - 10);
        input.OnPointerMoved(x, box.Y + 42);
        session.RenderFrame();
        Assert.AreEqual(0f, StyleResolver.GetComputedStyle(arena, overlay).Opacity);
        Assert.AreSequenceEqual(rows[2..], Nodes("row-selected").ToArray());
    });

    [TestMethod]
    [DataRow(EventKind.PointerUp, false)]
    [DataRow(EventKind.PointerUp, true)]
    [DataRow(EventKind.Blur, false)]
    [DataRow(EventKind.Blur, true)]
    [DataRow(EventKind.PointerCancel, true)]
    [DataRow(EventKind.LostPointerCapture, true)]
    public void FileBrowser_InterruptedPressCannotResumeOnMove(EventKind interruption, bool dragging) => HeadlessUi.RunOnUi(session =>
    {
        var view = session.Mount(CreateRemotePane(4));
        WowUiViewTestHelpers.ForceRenderFrame(session);
        var arena = session.Arena;
        var input = session.Session.Input;
        NodeId list = FindNodes(arena, view.RootNode, "vela-fb-list").Single();
        NodeId overlay = FindNodes(arena, view.RootNode, "vela-fb-marquee").Single();
        LayoutRect box = OverlayPositioner.ComputeNodeViewportRect(arena, list);
        float x = box.X + 120, y = box.Y;
        input.OnPointerDown(x, y + 160);
        Assert.AreEqual(list, session.Session.Context.Focus.FocusedNode);
        if (dragging)
        {
            input.OnPointerMoved(x + 60, y + 98);
            session.RenderFrame();
            Assert.AreEqual(60f, arena.GetBoxModel(overlay).BorderBox.Width);
        }
        var selection = view.DataContext!.SelectedFiles.ToArray();
        switch (interruption)
        {
            case EventKind.PointerUp:
                // 路由已松开左键，但上层捕获阶段截走了列表的 PointerUp。
                arena.AddEventListener(view.RootNode, EventKind.PointerUp, e => e.StopPropagation(), useCapture: true);
                input.OnPointerUp(x, y + 160);
                Assert.IsTrue(input.PressedNode.IsNone);
                break;
            case EventKind.Blur:
                session.Session.Context.Focus.ClearFocus();
                break;
            case EventKind.PointerCancel:
                arena.DispatchEvent(new RoutedEvent(EventKind.PointerCancel, list));
                break;
            case EventKind.LostPointerCapture:
                Assert.IsTrue(arena.ReleasePointerCapture(list));
                break;
        }
        if (interruption != EventKind.PointerUp)
        {
            Assert.IsTrue(arena.GetPointerCapture().IsNone);
        }
        input.OnPointerMoved(x + 80, y + 42);
        session.RenderFrame();
        Assert.AreEqual(0f, StyleResolver.GetComputedStyle(arena, overlay).Opacity);
        Assert.AreSequenceEqual(selection, view.DataContext.SelectedFiles.ToArray());
        Assert.IsTrue(arena.GetPointerCapture().IsNone);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FileBrowser_DoubleClickFolderOpensDirectoryUnderWin32MessageOrder(bool isDragEnabled) => HeadlessUi.RunOnUi(session =>
    {
        ISftpService sftp = CreateEmptySftp();
        var sessionId = Guid.NewGuid();
        var vm = new FileBrowserViewModel(sftp, sessionId)
        {
            IsVisible = true,
            IsDragEnabled = isDragEnabled,
            ServerDisplayName = "测试主机",
            CurrentPath = "/demo",
            TransferOptions = new()
        };
        vm.Files.Add(RemoteFileInfoViewModel.CreateParentEntry("/"));
        vm.Files.Add(new RemoteFileInfoViewModel(new RemoteFileInfo
        {
            FullPath = "/demo/subdir",
            Name = "subdir",
            IsDirectory = true,
            Size = 4096,
            Owner = "root",
            Group = "root",
            Permissions = "drwxr-xr-x",
            LastModified = DateTime.UnixEpoch
        }));

        var view = session.Mount(new FileBrowserView(vm));
        WowUiViewTestHelpers.ForceRenderFrame(session);

        NodeId folderRow = FindNodes(session.Arena, view.RootNode, "vela-fb-row").ElementAt(1);
        LayoutRect rowBox = OverlayPositioner.ComputeNodeViewportRect(session.Arena, folderRow);
        // 点在文件夹名称文字区域（同时覆盖 bottom SFTP 与 dual SFTP 行空白）
        float clickX = rowBox.X + 40f;
        float clickY = rowBox.Y + (rowBox.Height * 0.5f);
        var input = session.Session.Input;

        // 完整复现 Win32 双击消息序列：WM_LBUTTONDOWN -> WM_LBUTTONUP -> WM_LBUTTONDBLCLK(PointerDown + PointerDoubleClick) -> WM_LBUTTONUP
        input.OnPointerDown(clickX, clickY);
        input.OnPointerUp(clickX, clickY);
        input.OnPointerDown(clickX, clickY);
        input.OnPointerDoubleClick(clickX, clickY);
        input.OnPointerUp(clickX, clickY);
        session.RenderFrame();

        Assert.AreEqual("/demo/subdir", vm.CurrentPath, "双击远端 SFTP 文件夹后应立即导航进入该目录。");
        _ = sftp.Received(1).ListDirectoryAsync(sessionId, "/demo/subdir", Arg.Any<CancellationToken>());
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
        var input = session.Session.Input;
        // 无头窗口没有物理修饰键，只补 Ctrl，命中测试和按键状态仍由桌面路由维护。
        arena.AddEventListener(session.Session.Context.Root, EventKind.PointerDown,
            e => e.Modifiers |= KeyModifiers.Control, useCapture: true);
        input.OnPointerDown(box.X + 20f, box.Y + 42f);
        Assert.IsFalse(marquee.IsActive, "未超过 4px 拖动阈值前不激活框选。");

        input.OnPointerMoved(box.X + 180f, box.Y + 98f);
        Assert.IsTrue(marquee.IsActive);
        Assert.IsTrue(lastAdditive);
        Assert.AreSequenceEqual([1, 2, 3], [.. lastSelection]);

        input.OnPointerCaptureLost();
        Assert.IsFalse(marquee.IsActive);
        input.OnPointerMoved(box.X + 200f, box.Y + 188f);
        Assert.AreSequenceEqual([1, 2, 3], [.. lastSelection]);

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
