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

    [TestMethod]
    public void EmbeddedCascadiaMono_DeclaresLatinAndMonospaceCoverage()
    {
        IReadOnlyList<FontRegistration> regs = VelaShell.Controls.Themes.VelaEmbeddedFonts.GetRegistrations();
        Assert.HasCount(4, regs);
        foreach (FontRegistration reg in regs)
        {
            Assert.IsTrue(
                reg.ScriptCoverage.HasFlag(FontScriptCoverage.Monospace)
                && reg.ScriptCoverage.HasFlag(FontScriptCoverage.Latin),
                $"内置字体 {reg.FamilyAlias} (weight={reg.Weight}, style={reg.Style}) 必须同时声明 Monospace | Latin 覆盖，否则拉丁字符会被字体回退链跳过。");
        }
    }

    [STATestMethod]
    public void LiveGpu_LongCommandCursor_AlignsWithRenderedCascadiaMonoAndMixedCjk()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Requires interactive Windows Vulkan desktop.");
            return;
        }

        var builder = WowUI.Desktop.WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "TerminalCursorCheck";
        builder.Window.Width = 1280;
        builder.Window.Height = 360;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.Fonts = VelaShell.Controls.Themes.VelaEmbeddedFonts.CreateFontRegistryOptions();
        builder.Window.Opacity = 0f;
        builder.Window.EnableInputRouting = false;

        using var app = builder.Build();
        using var session = app.CreateSession();
        var window = (WowUI.Platform.Desktop.Win32NativeWindow)session.Window;
        if (window.ScaleFactor != 1f)
        {
            _ = window.SimulateDpiChange(96);
        }
        _ = window.SetClientSize(1280, 360);
        var backend = (WowUI.Rendering.Impeller.ImpellerRenderBackend)session.Backend;
        Assert.IsTrue(session.Pipeline.TextMeasurer.IsNativeBacked, "实时 GPU 会话应启用原生 Impeller 字体排版上下文。");

        var control = new VelaTerminalControl
        {
            ContentPadding = 8,
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
            CursorStyle = "block",
            FontSize = 14,
        };
        control.Mount(session.Arena, session.Context.Root);
        control.AttachContext(session.Context, session.Pipeline);
        control.Focus();

        const string longAscii = "root@prod-01:~# docker compose -f /opt/velashell/docker-compose.prod.yml logs --tail=200 --follow api-gateway-service";
        const string mixedCjk = "root@观星云:/root/国产系统部署文件x86# systemctl status nginx.service --no-pager --full";
        control.Feed(Encoding.UTF8.GetBytes("\e[1;32m" + longAscii[..15] + "\e[0m" + longAscii[15..]));
        session.RenderFrame(16.0);
        session.RenderFrame(16.0);

        // 1. 核对原生 Cascadia Mono 14px 实测格宽：应精确为 14 * 1200 / 2048 = 8.203125 DIP（不得取整为 8，不得回退 Segoe UI）。
        LayoutRect cursorAfterLongAscii = control.GetCursorRect();
        double expectedCascadia = 14.0 * 1200.0 / 2048.0;
        Assert.AreEqual(expectedCascadia, cursorAfterLongAscii.Width, 0.05,
            $"Cascadia Mono 14px 格宽应接近 {expectedCascadia:F4}，实际为 {cursorAfterLongAscii.Width:F4}。");

        // 2. 核对 117 字符多样式（含粗体）ASCII 长命令的实际排版宽度与光标列位置误差 < 1px。
        var rowStyle = new TextParagraphStyle
        {
            FontFamily = "Cascadia Mono",
            FontFallbackChain = ["JetBrains Mono", "Consolas", "Microsoft YaHei", "Segoe UI", "monospace"],
            MaxLines = 1,
            Spans =
            [
                new TextSpanRun(longAscii[..15], 0xFF50FA7Bu, 14f, FontWeight: 700, FontFamily: "Cascadia Mono"),
                new TextSpanRun(longAscii[15..], 0xFFF8F8F2u, 14f, FontWeight: 400, FontFamily: "Cascadia Mono"),
            ],
        };
        RichTextMetrics actualLine = backend.MeasureRichText(longAscii, 14f, float.PositiveInfinity, rowStyle);
        double cursorContentX = cursorAfterLongAscii.X - control.ContentPadding;
        Assert.AreEqual(actualLine.Width, cursorContentX, 1.0,
            $"长命令({longAscii.Length} 列)实测绘制宽 {actualLine.Width:F2}px 与光标 X {cursorContentX:F2}px 偏差超限。");

        // 3. 同样验证中英混排长命令，并在设置 VELASHELL_CURSOR_PNG 时导出实机 Vulkan GPU 帧截图。
        control.Feed(Encoding.UTF8.GetBytes("\r\n" + mixedCjk));
        session.RenderFrame(16.0);
        session.RenderFrame(16.0);

        string? outPath = Environment.GetEnvironmentVariable("VELASHELL_CURSOR_PNG");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            window.Show();
            _ = window.SetClientSize(1280, 360);
            for (int i = 0; i < 6; i++)
            {
                session.Window.PollEvents();
                session.Arena.MarkDirty(session.Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
                session.Pipeline.RequestFrame();
                session.RenderFrame(16.0);
            }
            backend.Flush();
            Assert.IsTrue(backend.TryCapturePresentedFrame(out FrameCaptureResult cap) && cap.Succeeded && cap.Frame.IsValid, cap.FailureReason);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            WriteCapturedFramePng(outPath, cap.Frame);
        }
    }

    private static void WriteCapturedFramePng(string path, CapturedFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        bool bgra = frame.PixelFormat == CapturedPixelFormat.Bgra8888;
        byte[] src = frame.Pixels;
        byte[] raw = new byte[h * (1 + w * 4)];
        for (int y = 0; y < h; y++)
        {
            int dstRow = y * (1 + w * 4);
            raw[dstRow] = 0; // filter None
            int srcRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int s = srcRow + x * 4;
                int d = dstRow + 1 + x * 4;
                if (bgra)
                {
                    raw[d] = src[s + 2];
                    raw[d + 1] = src[s + 1];
                    raw[d + 2] = src[s];
                    raw[d + 3] = 255;
                }
                else
                {
                    raw[d] = src[s];
                    raw[d + 1] = src[s + 1];
                    raw[d + 2] = src[s + 2];
                    raw[d + 3] = 255;
                }
            }
        }
        using var zms = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(zms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }
        byte[] idat = zms.ToArray();
        using var fs = File.Create(path);
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        byte[] ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
        WriteChunk(fs, "IHDR"u8, ihdr);
        WriteChunk(fs, "IDAT"u8, idat);
        WriteChunk(fs, "IEND"u8, []);

        static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> len = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            s.Write(len);
            s.Write(type);
            s.Write(data);
            uint crc = 0xFFFFFFFFu;
            crc = UpdateCrc(crc, type);
            crc = UpdateCrc(crc, data);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, ~crc);
            s.Write(len);
        }

        static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return crc;
        }
    }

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
