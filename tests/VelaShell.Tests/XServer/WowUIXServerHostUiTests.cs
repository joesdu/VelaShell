using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using VelaShell.Services;
using VelaShell.Services.XServer;
using VelaShell.Ssh.Transport;
using VelaShell.Terminal.Emulation;
using VelaShell.Tests.TestSupport;
using VelaShell.Views.XServer;
using VelaShell.XServer;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.XServer;

/// <summary>
/// 内置 X 服务端的 WowUI 宿主:X 客户端映射一个窗口 → 生成 <see cref="XNativeWindow" />,
/// 标题、帧缓冲像素、输入转发、截图、形状裁剪、同步重绘、帧时钟、指针限制与清理全部端到端验证。
/// </summary>
[TestClass]
[TestCategory("XServerHostUi")]
public sealed class WowUIXServerHostUiTests
{
    [TestMethod]
    public void InputMap_TranslatesKeysButtonsAndCursors()
    {
        Assert.AreEqual(XKeycodes.A, XInputMap.Keycode(TerminalKey.A));
        Assert.AreEqual(XKeycodes.Return, XInputMap.Keycode(TerminalKey.Enter));
        Assert.AreEqual(XKeycodes.ControlLeft, XInputMap.Keycode(TerminalKey.LeftCtrl));
        Assert.AreEqual(XKeycodes.Up, XInputMap.Keycode(TerminalKey.Up));
        Assert.AreEqual(0, XInputMap.Keycode(TerminalKey.None));
        Assert.AreEqual(XKeycodes.F13, XInputMap.Keycode(TerminalKey.F13));
        Assert.AreEqual(XKeycodes.F24, XInputMap.Keycode(TerminalKey.F24));

        Assert.AreEqual(1, XInputMap.Button(0));
        Assert.AreEqual(2, XInputMap.Button(1));
        Assert.AreEqual(3, XInputMap.Button(2));
        Assert.AreEqual(8, XInputMap.Button(3));
        Assert.AreEqual(9, XInputMap.Button(4));
        Assert.AreEqual(0, XInputMap.Button(99));

        Assert.AreEqual(CursorKind.Text, XInputMap.Cursor(XCursorShape.Text));
        Assert.AreEqual(CursorKind.Default, XInputMap.Cursor(XCursorShape.Arrow));
        Assert.AreEqual(CursorKind.ResizeNWSE, XInputMap.Cursor(XCursorShape.ResizeSouthEast));
        Assert.AreEqual(CursorKind.Hand, XInputMap.Cursor(XCursorShape.Hand));

        Assert.AreEqual((uint)'a', XInputMap.Keysym(TerminalKey.A, InputModifiers.None));
        Assert.AreEqual((uint)'A', XInputMap.Keysym(TerminalKey.A, InputModifiers.Shift));
        Assert.AreEqual(0xFF0Du, XInputMap.Keysym(TerminalKey.Enter, InputModifiers.None));
    }

    /// <summary>扩展键位按系统布局推出的键值并进键位表。</summary>
    [TestMethod]
    public void HostKeymap_ExtrasJoinTheKeymap()
    {
        HostKeymapResult us = HostKeymap.FromBundled("us")!;
        Assert.IsEmpty(us.Extras, "手选布局:随程序带的表里没有 Ro / Yen,服务端沿用起步的 JIS 键值");
        // ABNT2:Ro 是 / ?;Yen 这台键盘没有(第一层 0 跳过)。
        HostKeymapResult abnt2 = HostKeymap.WithExtras(us, [('/', '?', 0, 0), (0, 0, 0, 0)]);
        Assert.HasCount(1, abnt2.Extras);
        Assert.AreEqual(XKeycodes.IntlRo, abnt2.Extras[0].Keycode);
        Assert.AreSequenceEqual(['/', '?'], abnt2.Extras[0].Columns);
        Assert.IsFalse(abnt2.SameAs(us), "多了额外的键就不是同一个结果");
        Assert.AreEqual(2, abnt2.ToXKeymap().KeysymsPerKeycode);
    }

    /// <summary>显示器多于服务端的上限(16 台)时只交主显示器与排在前面的几台。</summary>
    [TestMethod]
    public void LimitScreens_KeepsPrimaryAndLeadingMonitors()
    {
        (int Id, bool Primary)[] screens = [.. Enumerable.Range(0, 20).Select(i => (i, i == 18))];
        IReadOnlyList<(int Id, bool Primary)> limited = WowUIXServerHost.LimitScreens(screens, s => s.Primary);
        Assert.HasCount(X11Server.MaxMonitors, limited);
        Assert.AreEqual(18, limited[0].Id, "主显示器留着");
        Assert.AreEqual(14, limited[^1].Id, "其余按先后取够");
        Assert.HasCount(3, WowUIXServerHost.LimitScreens(screens[..3], s => s.Primary), "没超过就原样交");
    }

    [TestMethod]
    public void HostKeymap_MapsCharactersAndDeadKeysToKeysyms()
    {
        Assert.AreEqual('a', HostKeymap.Keysym('a'));
        Assert.AreEqual(0xe4u, HostKeymap.Keysym('ä'), "Latin-1 字符就是它自己");
        Assert.AreEqual(0x0100_20ACu, HostKeymap.Keysym('€'), "其余用 Unicode 键值");
        Assert.AreEqual(0u, HostKeymap.Keysym('\u0001'), "控制字符按「打不出字符」算");
        Assert.AreEqual(0xfe52u, HostKeymap.DeadKeysym('^'), "dead_circumflex");
        Assert.AreEqual(0xfe52u, HostKeymap.DeadKeysym('ˆ'), "macOS 的死键给 U+02C6");
        Assert.AreEqual(0xfe53u, HostKeymap.DeadKeysym('˜'), "macOS 的死键给 U+02DC");
        Assert.AreEqual(0xfe51u, HostKeymap.DeadKeysym('´'), "dead_acute");
        Assert.AreEqual('@', HostKeymap.DeadKeysym('@'), "不认识的死键按普通字符给");
    }

    [TestMethod]
    public void HostKeymap_AssemblesCoreColumns()
    {
        byte[] keycodes = [.. HostKeymap.Keycodes()];
        Assert.HasCount(HostKeymap.LastKeycode - HostKeymap.FirstKeycode + 2, keycodes);
        Assert.AreEqual(XKeycodes.IntlBackslash, keycodes[^1]);

        (uint, uint, uint, uint)[] plain = [.. keycodes.Select(k => k == XKeycodes.Q ? ('q', 'Q', 0u, 0u) : (1u, 0u, 0u, 0u))];
        HostKeymapResult two = HostKeymap.Assemble(plain);
        Assert.AreEqual(2, two.PerKeycode);
        Assert.IsFalse(two.HasAltGr);
        Assert.AreEqual('Q', two.Main[((XKeycodes.Q - HostKeymap.FirstKeycode) * 2) + 1]);
        Assert.AreEqual(1u, two.Main[1], "第二层缺的照抄第一层");

        plain[XKeycodes.Q - HostKeymap.FirstKeycode] = ('q', 'Q', '@', 0u);
        HostKeymapResult six = HostKeymap.Assemble(plain);
        Assert.IsTrue(six.HasAltGr);
        Assert.AreSequenceEqual(['q', 'Q', 'q', 'Q', '@', '@'], six.Main.AsSpan((XKeycodes.Q - HostKeymap.FirstKeycode) * 6, 6).ToArray(), "第四层缺的照抄第三层");
        Assert.IsTrue(six.SameAs(HostKeymap.Assemble(plain)));
        Assert.IsFalse(six.SameAs(two));
    }

    [TestMethod]
    public void HostKeymap_BuildsChosenLayoutsFromTheBundledTable()
    {
        HostKeymapResult de = HostKeymap.FromBundled("de")!;
        Assert.IsTrue(de.HasAltGr);
        static uint At(HostKeymapResult k, byte keycode, int column) => k.Main[((keycode - HostKeymap.FirstKeycode) * k.PerKeycode) + column];
        Assert.AreEqual('z', At(de, XKeycodes.Y, 0), "德语 QWERTZ:Y 的位置打 z");
        Assert.AreEqual('y', At(de, XKeycodes.Z, 0));
        Assert.AreEqual('@', At(de, XKeycodes.Q, 4), "AltGr+Q");
        Assert.AreEqual(0x20acu, At(de, XKeycodes.E, 4), "AltGr+E = EuroSign");
        Assert.AreEqual(0xff08u, At(de, XKeycodes.BackSpace, 0), "固定键不取表里的值");

        HostKeymapResult us = HostKeymap.FromBundled("us")!;
        Assert.IsFalse(us.HasAltGr, "美式布局没有 Level3 键");
        Assert.AreEqual('!', At(us, XKeycodes.D1, 1));

        Assert.IsNull(HostKeymap.FromBundled("xx"));

        Assert.AreEqual("de", de.Layout, "手选的布局名跟着键位表走");
        var keymap = de.ToXKeymap();
        Assert.AreEqual("de", keymap.Layout);
        Assert.IsTrue(keymap.AltGr, "有 AltGr 层:右 Alt 当 AltGr");
        Assert.AreEqual(6, keymap.KeysymsPerKeycode);
    }

    [TestMethod]
    public void HostKeymap_GuessesTheLayoutNameWhenFollowingTheSystem()
    {
        byte[] keycodes = [.. HostKeymap.Keycodes()];
        List<(uint, uint, uint, uint)> Levels(string layout)
        {
            uint[] t = BundledKeymaps.Layouts[layout];
            return [.. keycodes.Select((k, i) => HostKeymap.Fixed(k) is { } f ? (f.Item1, f.Item2, 0u, 0u) : (t[i * 4], t[i * 4 + 1], t[i * 4 + 2], t[i * 4 + 3]))];
        }
        Assert.AreEqual("de", HostKeymap.Assemble(Levels("de")).Layout);
        Assert.AreEqual("fr", HostKeymap.Assemble(Levels("fr")).Layout);
        Assert.AreEqual("us", HostKeymap.Assemble(Levels("us")).Layout);
        Assert.AreEqual("us", HostKeymap.Assemble([.. keycodes.Select(_ => ((uint)'a', (uint)'A', 0u, 0u))]).Layout, "认不出来");
    }

    [TestMethod]
    public void BundledKeymaps_CoverEveryLayoutOfferedInSettings()
    {
        string[] offered = [.. VelaShell.ViewModels.SettingsViewModel.BuildKeyboardLayouts().Select(c => c.Value).Where(v => v.Length != 0)];
        Assert.IsNotEmpty(offered);
        string[] missing = [.. offered.Where(v => !BundledKeymaps.Layouts.ContainsKey(v))];
        Assert.IsEmpty(missing, string.Join(", ", missing));
        Assert.IsTrue(BundledKeymaps.Layouts.Values.All(t => t.Length == HostKeymap.Keycodes().Count() * 4));
    }

    [TestMethod]
    public void MacKeymap_VirtualKeyTableCoversEveryCharacterKey()
    {
        int[] codes = [.. HostKeymap.Keycodes().Where(k => HostKeymap.Fixed(k) is null).Select(MacKeymap.VirtualKeyFor)];
        Assert.IsTrue(codes.All(c => c >= 0), "每个打字符的键都有 kVK_* 对应");
        Assert.HasCount(codes.Length, codes.Distinct());
        Assert.AreEqual(0x00, MacKeymap.VirtualKeyFor(XKeycodes.A), "kVK_ANSI_A");
        Assert.AreEqual(0x0A, MacKeymap.VirtualKeyFor(XKeycodes.IntlBackslash), "kVK_ISO_Section");
    }

    [TestMethod]
    public void LinuxKeymap_ParsesDisplayNumber()
    {
        Assert.AreEqual(0, LinuxKeymap.DisplayNumber(":0"));
        Assert.AreEqual(12, LinuxKeymap.DisplayNumber("localhost:12.0"));
        Assert.AreEqual(1, LinuxKeymap.DisplayNumber("unix:1"));
        Assert.AreEqual(-1, LinuxKeymap.DisplayNumber("wayland-0"));
        Assert.AreEqual(-1, LinuxKeymap.DisplayNumber(":x"));
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.OSX, IgnoreMessage = "macOS 的 TIS 接口只能在主线程上调,宿主在 UI 线程上调用")]
    public void HostKeymap_BuildsFromTheCurrentSystemLayout()
    {
        HostKeymapResult? keymap = OperatingSystem.IsWindows() ? WindowsKeymap.Build(WindowsKeymap.CurrentLayout())
            : OperatingSystem.IsLinux() ? LinuxKeymap.Build(ownDisplay: -1)
            : null;
        if (keymap is null)
        {
            Assert.IsTrue(OperatingSystem.IsLinux(), "Windows 上总能按当前布局算出键位表");
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                Assert.Inconclusive("没有 $DISPLAY:沿用服务端的 US 键位表");
                return;
            }
            string[] missing = [.. new[] { "libxcb.so.1", "libxkbcommon.so.0", "libxkbcommon-x11.so.0" }
                .Where(name => !NativeLibrary.TryLoad(name, out _))];
            if (missing.Length > 0)
            {
                Assert.Inconclusive($"缺少 {string.Join("、", missing)}:沿用服务端的 US 键位表");
                return;
            }
            Assert.Fail("有 $DISPLAY、库也都在,却没按桌面布局算出键位表");
        }
        int per = keymap.PerKeycode;
        Assert.IsTrue(per is 2 or 6, "无 AltGr 两列;有 AltGr 按 XKB §17 的核心列序六列");
        uint At(byte keycode, int column) => keymap.Main[((keycode - HostKeymap.FirstKeycode) * per) + column];
        Assert.AreEqual(0xff08u, At(XKeycodes.BackSpace, 0));
        Assert.AreEqual(0xfe20u, At(XKeycodes.Tab, 1), "Shift+Tab = ISO_Left_Tab");
        Assert.AreEqual(0xff0du, At(XKeycodes.Return, 0));
        Assert.AreEqual(0xffe1u, At(XKeycodes.ShiftLeft, 0));
        Assert.AreNotEqual(0u, At(XKeycodes.A, 0), "字母键在任何布局下都打得出字符");
        Assert.AreNotEqual(0u, At(XKeycodes.D1, 1), "数字行的 Shift 层也有字符");
        Assert.HasCount(per, keymap.IntlBackslash);
        if (per == 6)
        {
            Assert.AreEqual(At(XKeycodes.A, 0), At(XKeycodes.A, 2), "组 2 照抄组 1");
        }
    }

    /// <summary>桌面的键位表与锁定键在后台读,多次激活合并为一次额外读取。</summary>
    [TestMethod]
    public Task DesktopKeyboard_IsReadInTheBackground_AndActivationsCoalesce() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        TaskCompletionSource<bool> startedOnUi = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        using CancellationTokenRegistration registration = timeout.Token.Register(() => release.TrySetCanceled());
        int reads = 0;
        WowUIXServerHost host = new()
        {
            DesktopKeyboardReader = _ =>
            {
                Interlocked.Increment(ref reads);
                bool onUi = VelaUiDispatcher.CheckAccess();
                startedOnUi.TrySetResult(onUi);
                if (!onUi)
                {
                    release.Task.GetAwaiter().GetResult();
                }
                return new DesktopKeyboard(HostKeymap.FromBundled("de"), (CapsLock: false, NumLock: true));
            },
        };
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        try
        {
            await host.AttachAsync(server, CancellationToken.None);
            bool onUiThread = await startedOnUi.Task.WaitAsync(timeout.Token);
            Assert.IsFalse(onUiThread, "桌面键盘应在后台读");

            (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
            _ = server.ServeAsync(serverSide, isLocal: true);
            (uint idBase, uint root) = await HandshakeAsync(client);
            await SendAsync(client, 1, 24, w => w.U32(idBase | 1).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
            await SendAsync(client, 8, 0, w => w.U32(idBase | 1));
            XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());

            for (int i = 0; i < 3; i++)
            {
                host.OnWindowActivated(native.Handle);
                XTestWire.PumpUi();
            }
            Assert.AreEqual(1, Volatile.Read(ref reads), "同一时刻只读一次");
            Assert.IsFalse(host.HasAltGr);

            release.SetResult();
            _ = await WaitForAsync(() => host.HasAltGr ? host : null);
            _ = await WaitForAsync(() => Volatile.Read(ref reads) == 2 ? host : null);
        }
        finally
        {
            release.TrySetResult();
            host.Detach();
            XTestWire.PumpUi();
        }
    });

    [TestMethod]
    public Task MappedWindow_BecomesNativeWindow_PushesPixels_AndCloseDisconnectsClient() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);

        (uint idBase, uint root) = await HandshakeAsync(client);
        uint window = idBase | 1, gc = idBase | 2;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(100).I16(50).U16(60).U16(40).U16(0).U16(1).U32(0)
            .U32(0x2).U32(0xFFFFFF));
        byte[] title = Encoding.ASCII.GetBytes("xtest");
        await SendAsync(client, 18, 0, w => w.U32(window).U32(39).U32(31).U8(8).Zero(3).U32((uint)title.Length).Bytes(title).Pad());
        await SendAsync(client, 8, 0, w => w.U32(window));
        await SendAsync(client, 55, 0, w => w.U32(gc).U32(window).U32(0x4).U32(0xFF0000));
        await SendAsync(client, 70, 0, w => w.U32(window).U32(gc).I16(0).I16(0).U16(10).U16(10));

        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        _ = await WaitForAsync(() => native.Handle.Snapshot.Title == "xtest" ? native : null);
        Assert.AreEqual(window, native.Handle.Id);
        Assert.AreEqual((60, 40), (native.Handle.Snapshot.Width, native.Handle.Snapshot.Height));

        _ = await WaitForAsync(() => FramePixelRgb(native, 5, 5) == 0xFF0000 ? native : null);
        Assert.AreEqual(0xFFFFFFu, FramePixelRgb(native, 50, 30));

        // 服务端请求关闭:客户端没声明 WM_DELETE_WINDOW → 服务端断开它 → 窗口随之收掉。
        server.CloseTopLevel(native.Handle);
        _ = await WaitForAsync(() => host.Windows.Count == 0 ? native : null);
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
        host.Detach();
        XTestWire.PumpUi();
    });

    /// <summary>X 窗口截图(xs_plan F20):截到窗口像素(深度 24 补成不透明),非矩形形状以外透明,PNG 编码有效。</summary>
    [TestMethod]
    public Task Screenshot_CapturesTheWindowPixels_AndClearsOutsideTheShape() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        _ = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte[]> replies = new();
        (uint idBase, uint root) = await HandshakeAsync(client, replies: replies);
        byte[] shapeName = Encoding.ASCII.GetBytes("SHAPE");
        await SendAsync(client, 98, 0, w => w.U16((ushort)shapeName.Length).U16(0).Bytes(shapeName).Pad());
        byte[] shapeReply = await WaitForAsync(() => replies.TryDequeue(out byte[]? r) ? r : null);
        byte shape = shapeReply[9];
        uint window = idBase | 1, gc = idBase | 2;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(10).I16(10).U16(60).U16(40).U16(0).U16(1).U32(0)
            .U32(0x2).U32(0xFFFFFF));
        await SendAsync(client, 8, 0, w => w.U32(window));
        await SendAsync(client, 55, 0, w => w.U32(gc).U32(window).U32(0x4).U32(0xFF0000));
        await SendAsync(client, 70, 0, w => w.U32(window).U32(gc).I16(0).I16(0).U16(10).U16(10));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        _ = await WaitForAsync(() => FramePixelRgb(native, 5, 5) == 0xFF0000 ? native : null, "画上了");

        static uint ArgbAt(DecodedImage img, int x, int y)
        {
            int o = ((y * img.Width) + x) * 4;
            ReadOnlySpan<byte> p = img.Rgba8888Pixels;
            return ((uint)p[o + 3] << 24) | ((uint)p[o] << 16) | ((uint)p[o + 1] << 8) | p[o + 2];
        }

        DecodedImage shot = WindowScreenshot.Capture(native.Handle)!;
        Assert.AreEqual((60, 40), (shot.Width, shot.Height));
        Assert.AreEqual(0xFFFF0000u, ArgbAt(shot, 5, 5), "填的红,不透明");
        Assert.AreEqual(0xFFFFFFFFu, ArgbAt(shot, 50, 30), "背景白");

        using var pngStream = new MemoryStream();
        WindowScreenshot.EncodePng(shot, pngStream);
        byte[] png = pngStream.ToArray();
        Assert.AreSequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // ShapeRectangles:边界形状只留左半边。
        await SendAsync(client, shape, 1, w => w.U8(0).U8(0).U8(0).U8(0).U32(window).I16(0).I16(0).I16(0).I16(0).U16(30).U16(40));
        _ = await WaitForAsync(() => native.Handle.Snapshot.Shape is not null ? native : null, "形状生效");
        DecodedImage shaped = WindowScreenshot.Capture(native.Handle)!;
        Assert.AreEqual(0xFFFF0000u, ArgbAt(shaped, 5, 5));
        Assert.AreEqual(0u, ArgbAt(shaped, 50, 30), "形状以外透明");

        host.Detach();
        XTestWire.PumpUi();
    });

    [TestMethod]
    public void ScreenshotFileName_IsSafe()
    {
        string name = WindowScreenshot.FileNameFor("a/b:c*d?\u0001");
        Assert.AreEqual(-1, name.IndexOfAny(Path.GetInvalidFileNameChars()), name);
        Assert.EndsWith(".png", name);
        Assert.IsGreaterThan(4, WindowScreenshot.FileNameFor("  ").Length, "空标题有默认名");
    }

    [TestMethod]
    [DataRow("XTerm", "VelaShell.X11.XTerm")]
    [DataRow("Gimp-2.10", "VelaShell.X11.Gimp-2.10")]
    [DataRow("My App/中文", "VelaShell.X11.My_App___")]
    [DataRow("", null)]
    public void TaskbarGroupId_FollowsTheClassName(string className, string? expected)
    {
        Assert.AreEqual(expected, TaskbarGroup.IdFor(new XTopLevelSnapshot { ClassName = className }));
        Assert.IsLessThanOrEqualTo(128, TaskbarGroup.IdFor(new XTopLevelSnapshot { ClassName = new string('a', 500) })!.Length);
    }

    [TestMethod]
    [DataRow("alice@build:22", true, "alice@build:22 — Windows Security")]
    [DataRow("alice@build:22", false, "Windows Security")]
    [DataRow(null, true, "Windows Security")]
    public void ForwardedWindowTitle_ShowsTheSource(string? label, bool show, string expected)
    {
        var snapshot = new XTopLevelSnapshot { Title = "Windows Security", ClientLabel = label };
        Assert.AreEqual(expected, WowUIXServerHost.FormatWindowTitle(snapshot, show));
    }

    /// <summary>InputOnly 的顶层(GTK 的 GtkInvisible):看不见,不开原生窗口。</summary>
    [TestMethod]
    public Task InputOnlyTopLevel_GetsNoNativeWindow() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        (uint idBase, uint root) = await HandshakeAsync(client);
        uint invisible = idBase | 1, visible = idBase | 2;
        await SendAsync(client, 1, 0, w => w.U32(invisible).U32(root).I16(-100).I16(-100).U16(10).U16(10).U16(0).U16(2).U32(0).U32(0));
        await SendAsync(client, 8, 0, w => w.U32(invisible));
        await SendAsync(client, 1, 24, w => w.U32(visible).U32(root).I16(10).I16(10).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 8, 0, w => w.U32(visible));
        _ = await WaitForAsync(() => host.Windows.FirstOrDefault(w => w.Handle.Id == visible));
        Assert.DoesNotContain(w => w.Handle.Id == invisible, host.Windows);

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>停服后马上重启:旧服务端的迟到回调不得误伤新服务端的同名 XID 窗口。</summary>
    [TestMethod]
    public Task StaleCallbacksFromAStoppedServer_DoNotTouchTheNewServersWindows() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        X11ServerOptions options = new() { ListenTcp = false, UnixSocketPath = "" };
        await using X11Server old = new(options, host);
        await host.AttachAsync(old, CancellationToken.None);
        (InMemoryDuplexStream oldSide, InMemoryDuplexStream oldClient) = InMemoryTransport.CreatePair();
        _ = old.ServeAsync(oldSide, isLocal: true);
        (uint oldBase, uint oldRoot) = await HandshakeAsync(oldClient);
        await SendAsync(oldClient, 1, 24, w => w.U32(oldBase | 1).U32(oldRoot).I16(10).I16(10).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(oldClient, 8, 0, w => w.U32(oldBase | 1));
        XNativeWindow oldWindow = await WaitForAsync(() => host.Windows.FirstOrDefault());
        XTopLevelWindow stale = oldWindow.Handle;
        host.Detach();
        XTestWire.PumpUi();

        await using X11Server current = new(options, host);
        await host.AttachAsync(current, CancellationToken.None);
        (InMemoryDuplexStream newSide, InMemoryDuplexStream newClient) = InMemoryTransport.CreatePair();
        _ = current.ServeAsync(newSide, isLocal: true);
        (uint newBase, uint newRoot) = await HandshakeAsync(newClient);
        await SendAsync(newClient, 1, 24, w => w.U32(newBase | 1).U32(newRoot).I16(10).I16(10).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(newClient, 8, 0, w => w.U32(newBase | 1));
        XNativeWindow fresh = await WaitForAsync(() => host.Windows.FirstOrDefault(w => ReferenceEquals(w.Handle.Server, current)));
        Assert.AreEqual(stale.Id, fresh.Handle.Id, "两个服务端的第一个窗口 XID 相同");

        host.TopLevelUnmapped(stale);
        host.TopLevelMapped(stale);
        host.TopLevelChanged(stale, XTopLevelChanges.All);
        await Task.Delay(100);
        XTestWire.PumpUi();
        Assert.Contains(fresh, host.Windows, "新服务端的窗口没被旧回调关掉");
        Assert.DoesNotContain(w => ReferenceEquals(w.Handle, stale), host.Windows, "旧句柄没有原生窗口");

        host.Detach();
        XTestWire.PumpUi();
    });

    /// <summary>桌面类窗口不给原生窗口;映射之后改成桌面类型收掉,改回普通重新显示。</summary>
    [TestMethod]
    public Task DesktopTypeWindow_GetsNoNativeWindow() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        _ = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte[]> replies = new();
        (uint idBase, uint root) = await HandshakeAsync(client, replies: replies);
        uint type = await InternAsync(client, replies, "_NET_WM_WINDOW_TYPE");
        uint desktop = await InternAsync(client, replies, "_NET_WM_WINDOW_TYPE_DESKTOP");
        uint normal = await InternAsync(client, replies, "_NET_WM_WINDOW_TYPE_NORMAL");
        uint icons = idBase | 1, editor = idBase | 2;

        await SendAsync(client, 1, 24, w => w.U32(icons).U32(root).I16(0).I16(0).U16(800).U16(600).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 18, 0, w => w.U32(icons).U32(type).U32(4).U8(32).Zero(3).U32(1).U32(desktop));
        await SendAsync(client, 8, 0, w => w.U32(icons));
        await SendAsync(client, 1, 24, w => w.U32(editor).U32(root).I16(10).I16(10).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 8, 0, w => w.U32(editor));
        _ = await WaitForAsync(() => host.Windows.FirstOrDefault(w => w.Handle.Id == editor));
        Assert.DoesNotContain(w => w.Handle.Id == icons, host.Windows, "桌面窗口没有原生窗口");

        await SendAsync(client, 18, 0, w => w.U32(editor).U32(type).U32(4).U8(32).Zero(3).U32(1).U32(desktop));
        _ = await WaitForAsync(() => host.Windows.All(w => w.Handle.Id != editor) ? host : null);
        await SendAsync(client, 18, 0, w => w.U32(editor).U32(type).U32(4).U8(32).Zero(3).U32(1).U32(normal));
        _ = await WaitForAsync(() => host.Windows.FirstOrDefault(w => w.Handle.Id == editor));

        host.Detach();
        XTestWire.PumpUi();
    });

    [TestMethod]
    public Task ReleaseHeldButtons_ReleasesInX_AndTheLaterPointerUpIsNotRepeated() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte> events = new();
        (uint idBase, uint root) = await HandshakeAsync(client, events);
        uint window = idBase | 1;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0)
            .U32(0x800).U32(0x4 | 0x8));
        await SendAsync(client, 8, 0, w => w.U32(window));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        ui.Mount(native);

        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, native.SurfaceNode) { PointerX = 5, PointerY = 5, PointerButton = 0 });
        _ = await WaitForAsync(() => events.Contains((byte)4) ? native : null);

        native.ReleaseHeldButtons();
        _ = await WaitForAsync(() => events.Count(e => e == 5) == 1 ? native : null);

        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, native.SurfaceNode) { PointerX = 5, PointerY = 5, PointerButton = 0 });
        await Task.Delay(100);
        XTestWire.PumpUi();
        Assert.ContainsSingle(e => e == 5, events, "松开只有一次");

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task HeldKeyRepeat_ForwardedAsAutoRepeat_AndModifiersDoNotRepeat() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte> events = new();
        (uint idBase, uint root) = await HandshakeAsync(client, events);
        uint window = idBase | 1;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0)
            .U32(0x800).U32(0x1 | 0x2));
        await SendAsync(client, 8, 0, w => w.U32(window));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        ui.Mount(native);
        server.FocusTopLevel(native.Handle);
        byte[] Keys() => [.. events.Where(e => e is 2 or 3)];

        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.A, InputModifiers.None);
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.A, InputModifiers.None);
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyUp, TerminalKey.A, InputModifiers.None);
        _ = await WaitForAsync(() => Keys().Length >= 4 ? native : null);

        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.LeftShift, InputModifiers.Shift);
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.LeftShift, InputModifiers.Shift);
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyUp, TerminalKey.LeftShift, InputModifiers.None);
        _ = await WaitForAsync(() => Keys().Length >= 6 ? native : null);
        await Task.Delay(100);
        XTestWire.PumpUi();
        Assert.AreSequenceEqual(new byte[] { 2, 3, 2, 3, 2, 3 }, Keys());

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task HostInputMethod_CommitsTextWithoutDuplicatingKeyDownText_AndHonorsToggle() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new() { DesktopKeyboardReader = null };
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte> events = new();
        (uint idBase, uint root) = await HandshakeAsync(client, events);
        uint window = idBase | 1;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0)
            .U32(0x800).U32(0x1 | 0x2));
        await SendAsync(client, 8, 0, w => w.U32(window));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        ui.Mount(native);
        server.FocusTopLevel(native.Handle);
        byte[] Seen() => [.. events.Where(e => e is 2 or 3 or 34)];
        static async Task SettleAsync()
        {
            await Task.Delay(120);
            XTestWire.PumpUi();
        }

        // 普通键:KeyDown 注入了键码,随后 TextInput 不重复输入
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.A, InputModifiers.None);
        DispatchText(ui.Arena, native.SurfaceNode, "a");
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyUp, TerminalKey.A, InputModifiers.None);
        await SettleAsync();
        Assert.AreSequenceEqual(new byte[] { 2, 3 }, Seen(), "a 只按了一次");

        // 输入法组字:ImeProcessed 不转交;上屏字经 InjectText 借键码注入
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.ImeProcessed, InputModifiers.None);
        DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyUp, TerminalKey.ImeProcessed, InputModifiers.None);
        DispatchText(ui.Arena, native.SurfaceNode, "中");
        await SettleAsync();
        Assert.AreSequenceEqual(new byte[] { 2, 3, 34, 2, 3 }, Seen(), "组字不转交;上屏字借键码输入");

        // 设置关掉:不接输入法文本
        host.UseHostInputMethod(false);
        DispatchText(ui.Arena, native.SurfaceNode, "文");
        await SettleAsync();
        Assert.HasCount(5, Seen());

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task InputMethodFocusChanged_TracksActiveFocusAndClearsOnNull() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new() { DesktopKeyboardReader = null };
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "", InputMethodName = "velashell" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        (uint idBase, uint root) = await HandshakeAsync(client);
        uint id = idBase | 1;
        await SendAsync(client, 1, 24, w => w.U32(id).U32(root).I16(100).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 8, 0, w => w.U32(id));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault(w => w.Handle.Id == id));

        var focus = new XInputMethodFocus(native.Handle, ClientDrawsPreedit: true, Cursor: new XRect(30, 20, 1, 16));
        host.InputMethodFocusChanged(focus);
        _ = await WaitForAsync(() => host.ActiveInputMethodFocus);
        Assert.AreEqual(focus, host.ActiveInputMethodFocus);

        host.InputMethodFocusChanged(null);
        _ = await WaitForAsync(() => host.ActiveInputMethodFocus is null ? host : null);

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task PointerWarpAndConfinement_FollowActiveXWindowAndClearOnUngrab() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        List<(int X, int Y)> warps = [];
        List<XRect?> confines = [];
        host.WarpCursor = (x, y) => { warps.Add((x, y)); return true; };
        host.ConfineCursor = area => { confines.Add(area); return true; };
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        (uint idBase, uint root) = await HandshakeAsync(client, new ConcurrentQueue<byte>());
        uint window = idBase | 1;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 8, 0, w => w.U32(window));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        host.OnWindowActivated(native.Handle);
        XTestWire.PumpUi();
        (int ox, int oy) = host.RootOrigin;

        await SendAsync(client, 26, 0, w => w.U32(window).U16(0x40).U8(1).U8(1).U32(window).U32(0).U32(0));
        await SendAsync(client, 41, 0, w => w.U32(0).U32(window).I16(0).I16(0).U16(0).U16(0).I16(10).I16(12));
        _ = await WaitForAsync(() => warps.Count > 0 ? native : null);
        XTopLevelSnapshot s = native.Handle.Snapshot;
        Assert.AreEqual((s.X + s.BorderWidth + 10 + ox, s.Y + s.BorderWidth + 12 + oy), warps[0], "根坐标加 RootOrigin");
        Assert.IsTrue(confines.Count > 0 && confines[^1] is { } area && area.Width > 0, "关在 confine-to 窗口里");

        await SendAsync(client, 27, 0, w => w.U32(0));
        _ = await WaitForAsync(() => confines.Count > 0 && confines[^1] is null ? native : null);
        await SendAsync(client, 41, 0, w => w.U32(0).U32(root).I16(0).I16(0).U16(0).U16(0).I16(30).I16(30));
        await Task.Delay(120);
        XTestWire.PumpUi();
        Assert.HasCount(1, warps, "不再抓着指针:不挪光标");

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task SyncRequest_HoldsDamageUntilCounterAdvances() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        ConcurrentQueue<byte[]> replies = new();
        (uint idBase, uint root) = await HandshakeAsync(client, replies: replies);
        byte[] syncName = Encoding.ASCII.GetBytes("SYNC");
        await SendAsync(client, 98, 0, w => w.U16((ushort)syncName.Length).U16(0).Bytes(syncName).Pad());
        byte[] syncReply = await WaitForAsync(() => replies.TryDequeue(out byte[]? r) ? r : null);
        byte sync = syncReply[9];
        uint protocols = await InternAsync(client, replies, "WM_PROTOCOLS");
        uint request = await InternAsync(client, replies, "_NET_WM_SYNC_REQUEST");
        uint counterProperty = await InternAsync(client, replies, "_NET_WM_SYNC_REQUEST_COUNTER");
        uint window = idBase | 1, counter = idBase | 2, gc = idBase | 3;
        await SendAsync(client, sync, 2, w => w.U32(counter).U32(0).U32(0));
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0).U32(0));
        await SendAsync(client, 18, 0, w => w.U32(window).U32(protocols).U32(4).U8(32).U8(0).U8(0).U8(0).U32(1).U32(request));
        await SendAsync(client, 18, 0, w => w.U32(window).U32(counterProperty).U32(6).U8(32).U8(0).U8(0).U8(0).U32(1).U32(counter));
        await SendAsync(client, 55, 0, w => w.U32(gc).U32(window).U32(0x4).U32(0xFF0000));
        await SendAsync(client, 8, 0, w => w.U32(window));
        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());

        server.ResizeTopLevel(native.Handle, 80, 50);
        bool awaiting = false;
        for (int i = 0; i < 100 && !awaiting; i++)
        {
            awaiting = native.Handle.AwaitingRedraw;
            await Task.Delay(5);
        }
        Assert.IsTrue(awaiting);
        await SendAsync(client, 70, 0, w => w.U32(window).U32(gc).I16(0).I16(0).U16(80).U16(50));
        bool held = false;
        for (int i = 0; i < 40 && !held; i++)
        {
            await Task.Delay(5);
            XTestWire.PumpUi();
            held = host.IsHoldingDamage(native.Handle);
        }
        Assert.IsTrue(held, "损伤应先攒着");

        await SendAsync(client, sync, 3, w => w.U32(counter).U32(0).U32(1));
        _ = await WaitForAsync(() => !host.IsHoldingDamage(native.Handle) && !native.Handle.AwaitingRedraw ? native : null);

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [TestMethod]
    public Task FrameClockWanted_NotifiesFramesUntilStopped() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        int frames = 0;
        host.NotifyFrame = _ => Interlocked.Increment(ref frames);
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);

        host.FrameClockWanted(true);
        _ = await WaitForAsync(() => Volatile.Read(ref frames) >= 2 ? host : null, "帧时钟开始报帧");

        host.FrameClockWanted(false);
        XTestWire.PumpUi();
        await Task.Delay(60);
        XTestWire.PumpUi();
        int afterStop = Volatile.Read(ref frames);
        await Task.Delay(120);
        XTestWire.PumpUi();
        Assert.AreEqual(afterStop, Volatile.Read(ref frames), "关闭后不再报帧");

        host.Detach();
        XTestWire.PumpUi();
    });

    [TestMethod]
    public Task NotifyLocalActivity_ResetsIdleTimeAcrossAllAttachedServers() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost firstHost = new(), secondHost = new();
        await using X11Server first = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, firstHost);
        await using X11Server second = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, secondHost);
        await firstHost.AttachAsync(first, CancellationToken.None);
        await secondHost.AttachAsync(second, CancellationToken.None);
        List<(InMemoryDuplexStream Client, Task Serve, ConcurrentQueue<byte[]> Replies, uint Root, byte Saver)> clients = [];
        static ushort Sequence(byte[] reply) => BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(2));
        foreach (X11Server server in (X11Server[])[first, second])
        {
            (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
            Task serve = server.ServeAsync(serverSide, isLocal: true);
            ConcurrentQueue<byte[]> replies = new();
            (_, uint root) = await HandshakeAsync(client, replies: replies);
            byte[] name = Encoding.ASCII.GetBytes("MIT-SCREEN-SAVER");
            await SendAsync(client, 98, 0, w => w.U16((ushort)name.Length).U16(0).Bytes(name).Pad());
            byte[] saverReply = await WaitForAsync(() => replies.FirstOrDefault(r => Sequence(r) == 1));
            clients.Add((client, serve, replies, root, saverReply[9]));
        }

        await Task.Delay(1000);
        WowUIXServerHost.NotifyLocalActivity();

        foreach ((InMemoryDuplexStream client, _, ConcurrentQueue<byte[]> replies, uint root, byte saver) in clients)
        {
            await SendAsync(client, saver, 1, w => w.U32(root));
            byte[] info = await WaitForAsync(() => replies.FirstOrDefault(r => Sequence(r) == 2));
            uint idle = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(16));
            Assert.IsLessThan(600u, idle, $"本机活跃后每个服务端的空闲都应归零,实际 {idle} ms");
        }

        firstHost.Detach();
        secondHost.Detach();
        XTestWire.PumpUi();
        foreach ((InMemoryDuplexStream client, Task serve, _, _, _) in clients)
        {
            client.Dispose();
            await serve.WaitAsync(TimeSpan.FromSeconds(5));
        }
    });

    [TestMethod]
    public Task CommandKeyUpMayBeLost_ReleasesKeysPressedWithMetaWhenMetaReleases() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        bool before = XNativeWindow.CommandKeyUpMayBeLost;
        XNativeWindow.CommandKeyUpMayBeLost = true;
        try
        {
            WowUIXServerHost host = new();
            await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
            await host.AttachAsync(server, CancellationToken.None);
            (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
            Task serve = server.ServeAsync(serverSide, isLocal: true);
            ConcurrentQueue<byte> events = new();
            (uint idBase, uint root) = await HandshakeAsync(client, events);
            uint window = idBase | 1;
            await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(0).I16(0).U16(60).U16(40).U16(0).U16(1).U32(0)
                .U32(0x800).U32(0x1 | 0x2));
            await SendAsync(client, 8, 0, w => w.U32(window));
            XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
            ui.Mount(native);
            server.FocusTopLevel(native.Handle);
            byte[] Keys() => [.. events.Where(e => e is 2 or 3)];

            DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.LWin, InputModifiers.Meta);
            DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyDown, TerminalKey.C, InputModifiers.Meta);
            DispatchKey(ui.Arena, native.SurfaceNode, EventKind.KeyUp, TerminalKey.LWin, InputModifiers.None);
            _ = await WaitForAsync(() => Keys().Length >= 4 ? native : null);
            Assert.AreSequenceEqual(new byte[] { 2, 2, 3, 3 }, Keys(), "Command 与 C 都松开了");

            host.Detach();
            XTestWire.PumpUi();
            client.Dispose();
            await serve.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            XNativeWindow.CommandKeyUpMayBeLost = before;
        }
    });

    [TestMethod]
    public Task FramebufferSurface_CopiesDamage_AndFollowsResize() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "" }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);

        (uint idBase, uint root) = await HandshakeAsync(client);
        uint window = idBase | 1, red = idBase | 2, green = idBase | 3, blue = idBase | 4;
        await SendAsync(client, 1, 24, w => w.U32(window).U32(root).I16(40).I16(40).U16(300).U16(270).U16(0).U16(1).U32(0)
            .U32(0x2).U32(0xFFFFFF));
        await SendAsync(client, 8, 0, w => w.U32(window));
        await SendAsync(client, 55, 0, w => w.U32(red).U32(window).U32(0x4).U32(0xFF0000));
        await SendAsync(client, 55, 0, w => w.U32(green).U32(window).U32(0x4).U32(0x00FF00));
        await SendAsync(client, 55, 0, w => w.U32(blue).U32(window).U32(0x4).U32(0x0000FF));
        await SendAsync(client, 70, 0, w => w.U32(window).U32(red).I16(0).I16(0).U16(10).U16(10));

        XNativeWindow native = await WaitForAsync(() => host.Windows.FirstOrDefault());
        _ = await WaitForAsync(() => FramePixelRgb(native, 5, 5) == 0xFF0000 ? native : null);
        Assert.AreEqual(0xFFFFFFu, FramePixelRgb(native, 290, 260));

        await SendAsync(client, 70, 0, w => w.U32(window).U32(green).I16(280).I16(260).U16(10).U16(10));
        _ = await WaitForAsync(() => FramePixelRgb(native, 285, 265) == 0x00FF00 ? native : null);
        Assert.AreEqual(0xFF0000u, FramePixelRgb(native, 5, 5));
        Assert.AreEqual(0xFFFFFFu, FramePixelRgb(native, 150, 150));

        await SendAsync(client, 12, 0, w => w.U32(window).U16(0x4 | 0x8).U16(0).U32(520).U32(300));
        await SendAsync(client, 70, 0, w => w.U32(window).U32(blue).I16(510).I16(290).U16(10).U16(10));
        _ = await WaitForAsync(() => native.CurrentFrame is { Width: 520, Height: 300 }
            && FramePixelRgb(native, 515, 295) == 0x0000FF ? native : null);
        foreach ((int x, int y) in new[] { (5, 5), (285, 265), (400, 10), (10, 290), (515, 295) })
        {
            Assert.AreEqual(ServerPixel(native, x, y), FramePixelRgb(native, x, y), $"({x},{y}) 与服务端的缓冲一致");
        }

        await SendAsync(client, 4, 0, w => w.U32(window));
        _ = await WaitForAsync(() => host.Windows.Count == 0 ? native : null);
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
        host.Detach();
        XTestWire.PumpUi();
    });

    private static void DispatchKey(NodeArena arena, NodeId target, EventKind kind, TerminalKey key, InputModifiers modifiers) =>
        arena.DispatchEvent(new RoutedEvent(kind, target)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers
        });

    private static void DispatchText(NodeArena arena, NodeId target, string text) =>
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, target)
        {
            Text = text,
            IsIncrementalTextInput = true
        });

    private static uint ServerPixel(XNativeWindow window, int x, int y)
    {
        uint[] pixels = new uint[window.Handle.Snapshot.Width * window.Handle.Snapshot.Height];
        (int w, _) = window.Handle.CopyPixels(pixels);
        return pixels[(y * w) + x] & 0xFFFFFF;
    }

    private static uint FramePixelRgb(XNativeWindow window, int x, int y)
    {
        XTestWire.PumpUi();
        if (window.CurrentFrame is not { } frame || x < 0 || y < 0 || x >= frame.Width || y >= frame.Height)
        {
            return 0;
        }
        int o = ((y * frame.Width) + x) * 4;
        ReadOnlySpan<byte> px = frame.Rgba8888Pixels;
        return ((uint)px[o] << 16) | ((uint)px[o + 1] << 8) | px[o + 2];
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe, string? what = null) where T : class
    {
        for (int i = 0; i < 250; i++)
        {
            XTestWire.PumpUi();
            if (probe() is { } value)
            {
                return value;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException(what is null ? "等不到预期的状态" : $"等不到预期的状态:{what}");
    }

    // ------------------------------------------------------------------ 最小的 X 客户端(小端)

    private static async Task<(uint IdBase, uint Root)> HandshakeAsync(
        Stream stream,
        ConcurrentQueue<byte>? events = null,
        ConcurrentQueue<byte[]>? replies = null)
    {
        await stream.WriteAsync(new byte[] { (byte)'l', 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        await stream.FlushAsync();
        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        Assert.AreEqual(1, head[0], "连接建立成功");
        byte[] rest = new byte[BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6)) * 4];
        await stream.ReadExactlyAsync(rest);
        byte[] reply = [.. head, .. rest];
        uint idBase = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(12));
        int vendor = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(24));
        int formats = reply[29];
        uint root = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(40 + ((vendor + 3) & ~3) + (formats * 8)));
        _ = replies is not null ? ReadRepliesAsync(stream, replies)
            : events is null ? ReadAndDiscardAsync(stream) : ReadEventsAsync(stream, events);
        return (idBase, root);
    }

    private static async Task<uint> InternAsync(Stream stream, ConcurrentQueue<byte[]> replies, string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        await SendAsync(stream, 16, 0, w => w.U16((ushort)bytes.Length).U16(0).Bytes(bytes).Pad());
        byte[] reply = await WaitForAsync(() => replies.TryDequeue(out byte[]? r) ? r : null);
        return BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(8));
    }

    private static async Task ReadRepliesAsync(Stream stream, ConcurrentQueue<byte[]> replies)
    {
        byte[] head = new byte[32];
        try
        {
            while (true)
            {
                await stream.ReadExactlyAsync(head);
                byte[] extra = [];
                if (head[0] == 1 || (head[0] & 0x7F) == 35)
                {
                    extra = new byte[BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)) * 4];
                    await stream.ReadExactlyAsync(extra);
                }
                if (head[0] == 1)
                {
                    replies.Enqueue([.. head, .. extra]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or EndOfStreamException)
        {
        }
    }

    private static async Task ReadEventsAsync(Stream stream, ConcurrentQueue<byte> events)
    {
        byte[] head = new byte[32];
        try
        {
            while (true)
            {
                await stream.ReadExactlyAsync(head);
                if (head[0] == 1 || (head[0] & 0x7F) == 35)
                {
                    await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)) * 4]);
                }
                if (head[0] > 1)
                {
                    events.Enqueue((byte)(head[0] & 0x7F));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or EndOfStreamException)
        {
        }
    }

    private static async Task ReadAndDiscardAsync(Stream stream)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task SendAsync(Stream stream, byte opcode, byte data, Action<Body> body)
    {
        Body b = new();
        body(b);
        byte[] payload = b.ToArray();
        byte[] request = new byte[4 + payload.Length];
        request[0] = opcode;
        request[1] = data;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(2), (ushort)(request.Length / 4));
        payload.CopyTo(request, 4);
        await stream.WriteAsync(request);
        await stream.FlushAsync();
    }

    private sealed class Body
    {
        private readonly List<byte> _bytes = [];

        public Body U8(byte v) { _bytes.Add(v); return this; }

        public Body U16(ushort v) { _bytes.Add((byte)v); _bytes.Add((byte)(v >> 8)); return this; }

        public Body I16(short v) => U16(unchecked((ushort)v));

        public Body U32(uint v) => U16((ushort)v).U16((ushort)(v >> 16));

        public Body Zero(int n) { _bytes.AddRange(new byte[n]); return this; }

        public Body Bytes(byte[] data) { _bytes.AddRange(data); return this; }

        public Body Pad() { while (_bytes.Count % 4 != 0) { _bytes.Add(0); } return this; }

        public byte[] ToArray() => [.. _bytes];
    }
}
