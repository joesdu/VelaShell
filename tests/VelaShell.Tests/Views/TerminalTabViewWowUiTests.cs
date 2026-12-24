using System.Text;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.Views;

/// <summary>
/// 终端标签页视图（<see cref="TerminalTabView" />）无头测试：
/// 验证 <see cref="VelaTerminalControl" /> 挂载、行内搜索栏开关与命中跳转、幽灵补全文本与侧栏上下文菜单模型。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("TerminalUI")]
public sealed class TerminalTabViewWowUiTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ConnectedTerminal_DrawsRemotePromptAfterOpeningFilePane(bool outputBeforeMount) => HeadlessUi.RunOnUiAsync(async session =>
    {
        var settings = new AppSettings();
        var service = Substitute.For<ISettingsService>();
        service.GetSettingsAsync().Returns(settings);
        service.CurrentSnapshot.Returns(settings);
        service.GetStateAsync().Returns(new AppState());
        var vm = new MainWindowViewModel(settingsService: service);
        vm.StatusMetrics.Dispose();
        vm.PrepareForStartup(settings);
        var main = new MainWindow(vm, session.Session);
        main.ApplyStartupAppearance(settings);
        session.Mount(main);
        var terminal = new VelaTerminalControl();
        var profile = new SessionProfile { Id = Guid.NewGuid(), Name = "Test", Host = "example.invalid" };
        TerminalSettingsApplier.Apply(terminal, settings, UiThemeCatalog.DefaultDark, profile: profile);
        await using var tab = new TerminalTabViewModel(terminal)
        {
            Profile = profile, Title = profile.Name, ConnectionStatus = SessionStatus.Connecting
        };
        if (!outputBeforeMount)
        {
            vm.Open(tab);
            session.RenderFrame();
        }
        var outputThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int uiThread = Environment.CurrentManagedThreadId;
        terminal.OutputUpdated += () =>
        {
            if (terminal.GetBufferText().Contains("REMOTE_PROMPT", StringComparison.Ordinal))
                outputThread.TrySetResult(Environment.CurrentManagedThreadId);
        };
        var stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CanWrite.Returns(true);
        int read = 0;
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (Interlocked.Increment(ref read) > 1)
                    return WaitForCloseAsync(call.Arg<CancellationToken>());
                byte[] prompt = "\e[32mREMOTE_PROMPT\e[0m $ "u8.ToArray();
                prompt.CopyTo(call.Arg<byte[]>(), call.ArgAt<int>(1));
                return Task.FromResult(prompt.Length);
            });
        tab.SessionId = profile.Id;
        await tab.AttachTransportAsync(stream);
        tab.Start();
        tab.ConnectionStatus = SessionStatus.Connected;
        int writerThread = await outputThread.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(uiThread, writerThread, "首包必须和布局在同一 UI 线程处理，即使控件还未挂载。");
        if (outputBeforeMount) vm.Open(tab);
        vm.FileBrowser.IsVisible = true;
        session.RenderFrame();
        bool painted = false;
        void Inspect(DisplayList list)
        {
            foreach (DisplayListCommand command in list.Commands)
            {
                if (command.Kind == DisplayListCommandKind.DrawLayer && command.Opacity > 0
                    && list.TryGetLayer(command.LayerId, out DisplayList? layer) && layer is not null)
                {
                    painted = layer.Commands.Any(c => c.Kind == DisplayListCommandKind.DrawText
                        && c.Rect.Width > 0 && c.Rect.Height > 0 && c.Text?.Contains("REMOTE_PROMPT", StringComparison.Ordinal) == true);
                    if (painted) return;
                }
            }
        }
        session.Pipeline.OverlayPaintHook += Inspect;
        try
        {
            for (int i = 0; i < 4; i++) session.RenderFrame();
            Assert.IsTrue(painted, "SFTP 展开后，终端绘制层必须仍包含首个 SSH 提示符。");
        }
        finally
        {
            session.Pipeline.OverlayPaintHook -= Inspect;
        }

        static async Task<int> WaitForCloseAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }, 1524, 1278);

    [TestMethod]
    public Task Remount_DetachesOldTerminalAndRestoresItsBufferedOutput() => HeadlessUi.RunOnUiAsync(async session =>
    {
        var terminal = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(terminal) { Title = "remount" };
        var first = session.Mount(new TerminalTabView(tab));
        first.Unmount(session.Arena);
        Assert.IsTrue(terminal.RootNode.IsNone);
        terminal.Feed("stored before remount"u8.ToArray());
        var second = session.Mount(new TerminalTabView(tab));
        session.RenderFrame();
        Assert.AreSame(second, TerminalTabView.FindMounted(tab));
        Assert.IsTrue(session.Arena.IsAlive(terminal.RootNode));
        Assert.Contains("stored before remount", terminal.GetBufferText());
    });

    [TestMethod]
    public void TerminalTabView_MountsVelaTerminalControl_AndRendersFrame() => HeadlessUi.RunOnUi(session =>
    {
        var terminal = new VelaTerminalControl();
        var vm = new TerminalTabViewModel(terminal) { Title = "local" };
        var view = new TerminalTabView(vm);
        session.Mount(view);

        terminal.Feed(Encoding.UTF8.GetBytes("hello velashell\r\nready> "));
        FrameMetrics frame = session.RenderFrame();

        Assert.IsFalse(terminal.RootNode.IsNone, "VelaTerminalControl 应挂载到终端容器节点下。");
        Assert.IsTrue(session.Arena.IsAlive(terminal.RootNode));
        Assert.AreSame(view, TerminalTabView.FindMounted(vm));
        Assert.IsGreaterThan(0, frame.ActiveNodes);
        Assert.IsGreaterThan(0, frame.DrawCommands);
    });

    [TestMethod]
    public void InlineSearchBar_OpensFindsMatchesNavigatesAndClosesOnEscape() => HeadlessUi.RunOnUi(session =>
    {
        var terminal = new VelaTerminalControl();
        var vm = new TerminalTabViewModel(terminal) { Title = "search-test" };
        var view = new TerminalTabView(vm);
        session.Mount(view);

        terminal.Feed(Encoding.UTF8.GetBytes("alpha beta\r\nalpha gamma\r\nalpha delta\r\n"));
        _ = session.RenderFrame();

        Assert.IsFalse(view.SearchBarVisible);
        view.OpenSearch();
        _ = session.RenderFrame();
        Assert.IsTrue(view.SearchBarVisible);

        // 找到搜索框的 Input 节点并键入查询串。
        NodeId inputNode = FindFirstInputNode(session.Arena, view.RootNode);
        Assert.IsFalse(inputNode.IsNone, "打开搜索栏后可视树中应存在搜索输入框节点。");

        session.Arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, inputNode)
        {
            Text = "alpha",
            IsIncrementalTextInput = false
        });
        view.RunSearchForTest(jumpToHit: true);
        _ = session.RenderFrame();

        Assert.AreEqual("alpha", view.SearchQuery);
        Assert.AreEqual("1/3", view.SearchCountText);

        view.MoveHitForTest(+1);
        _ = session.RenderFrame();
        Assert.AreEqual("2/3", view.SearchCountText);

        view.MoveHitForTest(+1);
        _ = session.RenderFrame();
        Assert.AreEqual("3/3", view.SearchCountText);

        // 越过末条回绕到第一条并给出回绕提示。
        view.MoveHitForTest(+1);
        _ = session.RenderFrame();
        Assert.AreEqual("1/3", view.SearchCountText);
        Assert.IsFalse(string.IsNullOrEmpty(view.SearchWrapNoticeText));

        // 向上回绕到最后一条。
        view.MoveHitForTest(-1);
        _ = session.RenderFrame();
        Assert.AreEqual("3/3", view.SearchCountText);

        // Escape 关闭行内搜索栏。
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, view.RootNode)
        {
            KeyCode = (ushort)VirtualKey.Escape,
            Modifiers = InputModifiers.None
        });
        _ = session.RenderFrame();
        Assert.IsFalse(view.SearchBarVisible);
    });

    [TestMethod]
    [DataRow(SessionStatus.Disconnected, false)]
    [DataRow(SessionStatus.Disconnected, true)]
    [DataRow(SessionStatus.Error, false)]
    public Task Escape_FocusedTerminalClosesOnlyVisibleDisconnectOverlay(SessionStatus status, bool searchOpen) => HeadlessUi.RunOnUiAsync(async session =>
    {
        var terminal = new VelaTerminalControl();
        await using var vm = new TerminalTabViewModel(terminal)
        {
            Profile = new SessionProfile { Name = "demo", Host = "example.invalid" },
            ConnectionStatus = SessionStatus.Connected
        };
        int closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        var view = session.Mount(new TerminalTabView(vm));
        session.RenderFrame();
        Assert.AreEqual(terminal.RootNode, session.Session.Context.Focus.FocusedNode);
        var sent = new List<byte>();
        terminal.UserInput += sent.AddRange;
        void Escape() => session.Session.Input.OnVirtualKeyDown(VirtualKey.Escape, InputModifiers.None);
        Escape();
        Assert.AreEqual("\e", Encoding.ASCII.GetString([.. sent]));
        sent.Clear();
        vm.ConnectionStatus = status;
        session.RenderFrame();
        Assert.IsTrue(vm.ShowDisconnectedOverlay);
        if (searchOpen)
        {
            view.OpenSearch();
            session.RenderFrame();
            terminal.Focus();
            Escape();
            Assert.IsFalse(view.SearchBarVisible);
        }
        Assert.AreEqual(0, closed);
        Escape();
        Assert.AreEqual(1, closed);
        Assert.IsEmpty(sent);
        vm.DismissDisconnectedOverlay();
        Escape();
        Assert.AreEqual(1, closed);
    });

    [TestMethod]
    [DataRow(VirtualKey.Enter, InputModifiers.None)]
    [DataRow(VirtualKey.R, InputModifiers.Control)]
    public Task DisconnectedTerminal_ReconnectKeysDoNotReachPty(VirtualKey key, InputModifiers modifiers) => HeadlessUi.RunOnUiAsync(async session =>
    {
        var terminal = new VelaTerminalControl();
        await using var vm = new TerminalTabViewModel(terminal)
        {
            Profile = new SessionProfile { Name = "demo", Host = "example.invalid" },
            ConnectionStatus = SessionStatus.Disconnected
        };
        int requested = 0;
        vm.ReconnectRequested += (_, _) => requested++;
        session.Mount(new TerminalTabView(vm));
        session.RenderFrame();
        var sent = new List<byte>();
        terminal.UserInput += sent.AddRange;
        session.Session.Input.OnVirtualKeyDown(key, modifiers);
        Assert.AreEqual(1, requested);
        Assert.IsEmpty(sent);
    });

    [TestMethod]
    [DataRow(VirtualKey.Right, InputModifiers.None, "ort")]
    [DataRow(VirtualKey.End, InputModifiers.None, "ort")]
    [DataRow(VirtualKey.Right, InputModifiers.Control, "\e[1;5C")]
    public Task GhostText_FocusedTerminalAcceptsOnlyVisibleSuffix(VirtualKey key, InputModifiers modifiers, string expected) => HeadlessUi.RunOnUiAsync(async session =>
    {
        var history = new CommandHistoryService(null);
        history.Record("git status --short");
        var terminal = new VelaTerminalControl();
        await using var vm = new TerminalTabViewModel(terminal)
        {
            Title = "ghost", ConnectionStatus = SessionStatus.Connected,
            SuggestionProvider = new CommandSuggestionProvider(history, null)
        };
        session.Mount(new TerminalTabView(vm));
        session.RenderFrame();
        terminal.Focus();
        Assert.AreEqual(terminal.RootNode, session.Session.Context.Focus.FocusedNode);
        session.Session.Input.OnTextInput("git status --sh");
        terminal.Feed("$ git status --sh"u8.ToArray());
        for (int i = 0; i < 100 && !terminal.HasGhost; i++)
        {
            await Task.Delay(10);
        }
        session.RenderFrame();
        Assert.AreEqual("ort", terminal.CurrentGhostRemainder());
        var sent = new List<byte>();
        terminal.UserInput += sent.AddRange;
        session.Session.Input.OnVirtualKeyDown(key, modifiers);
        Assert.AreEqual(expected, Encoding.UTF8.GetString([.. sent]));
        Assert.IsFalse(terminal.HasGhost);
        sent.Clear();
        session.Session.Input.OnVirtualKeyDown(VirtualKey.Right, InputModifiers.None);
        Assert.AreEqual("\e[C", Encoding.ASCII.GetString([.. sent]));
    });

    [TestMethod]
    public void GhostText_SetAndClear_UpdatesTerminalAndAcceptWritesCompletion() => HeadlessUi.RunOnUi(session =>
    {
        var terminal = new VelaTerminalControl();
        List<byte[]> written = [];
        terminal.UserInput += bytes => written.Add(bytes);

        var vm = new TerminalTabViewModel(terminal) { Title = "ghost-test" };
        var view = new TerminalTabView(vm);
        session.Mount(view);

        terminal.Feed(Encoding.UTF8.GetBytes("git st"));
        _ = session.RenderFrame();

        Assert.IsFalse(terminal.HasGhost);
        terminal.SetGhostSuggestion("git status");
        _ = session.RenderFrame();

        Assert.IsTrue(terminal.HasGhost);
        Assert.AreEqual("atus", terminal.CurrentGhostRemainder());

        terminal.ClearGhostSuggestion();
        _ = session.RenderFrame();
        Assert.IsFalse(terminal.HasGhost);
        Assert.IsNull(terminal.CurrentGhostRemainder());

        // 通过视图测试入口接受候选，将剩余补全写入终端输入。
        view.AcceptSuggestionForTest(new CommandSuggestion("git status", "git status", "history"));
        string combined = string.Concat(written.Select(b => Encoding.UTF8.GetString(b)));
        Assert.Contains("atus", combined);
    });

    [TestMethod]
    public void GutterContextMenuModel_ExposesTogglesAndUpdatesOptions() => HeadlessUi.RunOnUi(session =>
    {
        var terminal = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldGuideLine = false,
            ShowFoldMarker = false,
            GutterBlank = false
        };
        var vm = new TerminalTabViewModel(terminal) { Title = "gutter-test" };
        var view = new TerminalTabView(vm);
        session.Mount(view);

        int optionsChangedCount = 0;
        terminal.GutterOptionsChanged += (_, _, _, _, _) => optionsChangedCount++;

        GutterContextMenuModel model = terminal.BuildGutterContextMenu(absRow: -1, screenRow: 0, x: 12f, y: 24f);
        Assert.IsNotEmpty(model.Items, "侧栏上下文菜单模型应包含默认开关项。");
        Assert.AreEqual(5, model.Items.Count(item => item.Kind == GutterMenuItemKind.Toggle));

        GutterMenuItem lineNumberItem = model.Items.First(item => item.Header == terminal.GutterMenu.LineNumber);
        Assert.IsFalse(lineNumberItem.IsChecked);

        lineNumberItem.Invoke();
        Assert.IsTrue(lineNumberItem.IsChecked);
        Assert.IsTrue(terminal.ShowLineNumber);
        Assert.AreEqual(1, optionsChangedCount);
        Assert.IsGreaterThan(0, session.RenderFrame().DrawCommands);
    });

    private static NodeId FindFirstInputNode(NodeArena arena, NodeId root)
    {
        if (root.IsNone || !arena.IsAlive(root))
        {
            return NodeId.None;
        }
        if (arena.GetTag(root) == ElementTag.Input)
        {
            return root;
        }
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindFirstInputNode(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }
}
