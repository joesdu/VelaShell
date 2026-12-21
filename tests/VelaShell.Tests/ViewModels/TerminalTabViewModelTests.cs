using Avalonia.Headless;
using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;
using VelaShell.Services;
using VelaShell.Terminal;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

[TestClass]
public class TerminalTabViewModelTests
{
    private readonly IShellStreamWrapper _shellStream;
    private readonly ITerminalEmulator _terminalEmulator;
    private readonly TerminalTabViewModel _vm;

    public TerminalTabViewModelTests()
    {
        _terminalEmulator = FakeTerminal.Emulator();
        _shellStream = Substitute.For<IShellStreamWrapper>();
        _vm = new(_terminalEmulator, _shellStream);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Constructor_SetsDefaultTitle() => Assert.IsFalse(string.IsNullOrEmpty(_vm.Title));

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Constructor_SetsDefaultConnectionStatus_ToDisconnected()
    {
        Assert.AreEqual(SessionStatus.Disconnected, _vm.ConnectionStatus);
        Assert.IsFalse(_vm.IsConnected);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ConnectionStatus_Connected_SetsIsConnectedTrue()
    {
        _vm.ConnectionStatus = SessionStatus.Connected;
        Assert.IsTrue(_vm.IsConnected);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ConnectionStatus_Disconnected_SetsIsConnectedFalse()
    {
        _vm.ConnectionStatus = SessionStatus.Connected;
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        Assert.IsFalse(_vm.IsConnected);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void TrySendCommandText_Connected_SendsBodyWithoutTrailingNewline()
    {
        _vm.ConnectionStatus = SessionStatus.Connected;

        bool sent = _vm.TrySendCommandText(" echo hello\r\n");

        Assert.IsTrue(sent);
        // 只发正文不带回车:快捷命令可能是待补全的模板,由用户自行按 Enter 执行。
        _terminalEmulator
            .Received(1)
            .WriteInput(
                Arg.Is<byte[]>(bytes =>
                    bytes.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(" echo hello"))
                )
            );
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void TrySendCommandText_Disconnected_DoesNotSend()
    {
        bool sent = _vm.TrySendCommandText("uptime");

        Assert.IsFalse(sent);
        _terminalEmulator.DidNotReceive().WriteInput(Arg.Any<byte[]>());
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void IncrementReconnectAttempt_IncrementsCounter()
    {
        Assert.AreEqual(0, _vm.ReconnectAttempts);
        _vm.IncrementReconnectAttempt();
        Assert.AreEqual(1, _vm.ReconnectAttempts);
        _vm.IncrementReconnectAttempt();
        Assert.AreEqual(2, _vm.ReconnectAttempts);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ResetReconnectAttempts_ResetsToZero()
    {
        _vm.IncrementReconnectAttempt();
        _vm.IncrementReconnectAttempt();
        Assert.AreEqual(2, _vm.ReconnectAttempts);
        _vm.ResetReconnectAttempts();
        Assert.AreEqual(0, _vm.ReconnectAttempts);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void CanReconnect_UnderMax_ReturnsTrue()
    {
        Assert.IsTrue(_vm.CanReconnect);
        _vm.IncrementReconnectAttempt();
        Assert.IsTrue(_vm.CanReconnect);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void CanReconnect_AtMax_ReturnsFalse()
    {
        for (int i = 0; i < _vm.MaxReconnectAttempts; i++)
        {
            _vm.IncrementReconnectAttempt();
        }
        Assert.IsFalse(_vm.CanReconnect);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task Dispose_DisposesBridgeAndTerminalEmulator()
    {
        await _vm.DisposeAsync();
        _terminalEmulator.Received(1).Dispose();
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task Dispose_CalledTwice_OnlyDisposesOnce()
    {
        await _vm.DisposeAsync();
        await _vm.DisposeAsync();
        _terminalEmulator.Received(1).Dispose();
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Constructor_InitializesAllCommands()
    {
        Assert.IsNotNull(_vm.DisconnectCommand);
        Assert.IsNotNull(_vm.ReconnectCommand);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Constructor_StoresTerminalEmulatorAndShellStream()
    {
        Assert.AreSame(_terminalEmulator, _vm.TerminalEmulator);
        Assert.AreSame(_shellStream, _vm.ShellStream);
        Assert.IsNotNull(_vm.Bridge);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Id_IsUniquePerInstance()
    {
        var vm2 = new TerminalTabViewModel(
            FakeTerminal.Emulator(),
            Substitute.For<IShellStreamWrapper>()
        );
        Assert.AreNotEqual(vm2.Id, _vm.Id);
        Assert.AreNotEqual(Guid.Empty, _vm.Id);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ConnectingConstructor_HasNoTransportYet()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        Assert.IsNull(vm.Bridge);
        Assert.IsNull(vm.ShellStream);
        Assert.AreEqual(SessionStatus.Disconnected, vm.ConnectionStatus);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void Start_WithoutTransport_IsNoOp()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        vm.Start(); // must not throw with no transport attached
        Assert.IsNull(vm.Bridge);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_WiresBridgeAndShellStream()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        IShellStreamWrapper? stream = Substitute.For<IShellStreamWrapper>();
        await vm.AttachTransportAsync(stream);
        Assert.IsNotNull(vm.Bridge);
        Assert.AreSame(stream, vm.ShellStream);
    }

    /// <summary>
    /// 防空闲按本会话的高级设置走,而且<b>每次挂载传输都要重设一遍</b>。
    /// </summary>
    /// <remarks>
    /// 重连会新建一条桥,漏掉这一步的表现是"断线重连之后又开始被踢" —— 用户不会把这件事
    /// 和重连联系起来,而这条路平时又跑得最勤(掉线、换网、休眠唤醒)。
    /// </remarks>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_AppliesTheSessionsAntiIdleInterval()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator)
        {
            Profile = new SessionProfile { Terminal = new() { AntiIdleSeconds = 90 } }
        };

        await vm.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        Assert.AreEqual(TimeSpan.FromSeconds(90), vm.Bridge!.AntiIdleInterval);

        await vm.AttachTransportAsync(Substitute.For<IShellStreamWrapper>()); // 重连:新的桥,同一份配置。
        Assert.AreEqual(TimeSpan.FromSeconds(90), vm.Bridge!.AntiIdleInterval);
    }

    /// <summary>没有会话配置的标签(本地终端)恒为关闭:即使全局防空闲已开启也绝不注入字节。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_WithoutAProfile_LeavesAntiIdleOff()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        vm.ApplyAntiIdleSettings(new AppSettings { General = new() { AntiIdleSeconds = 60 } });

        await vm.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());

        Assert.AreEqual(TimeSpan.Zero, vm.Bridge!.AntiIdleInterval);
    }

    /// <summary>
    /// 全局防空闲对未单独覆写的远端会话(含临时会话)生效且保存设置时免重连热更新;
    /// 单连接显式设成 0 或自定义秒数不受全局变更覆盖,本地终端恒为关闭(#935)。
    /// </summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task ApplyAntiIdleSettings_HotAppliesToUnoverriddenRemoteTabs_AndRespectsOverrides()
    {
        var temporary = new TerminalTabViewModel(_terminalEmulator) { Profile = new SessionProfile { Name = "temp" } };
        var forcedOff = new TerminalTabViewModel(_terminalEmulator)
        {
            Profile = new SessionProfile { Name = "strict", Terminal = new() { AntiIdleSeconds = 0 } }
        };
        var custom = new TerminalTabViewModel(_terminalEmulator)
        {
            Profile = new SessionProfile { Name = "custom", Terminal = new() { AntiIdleSeconds = 120 } }
        };
        var local = new TerminalTabViewModel(_terminalEmulator)
        {
            LocalShell = new LocalShellInfo("pwsh", "PowerShell", "pwsh.exe"),
        };

        await temporary.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        await forcedOff.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        await custom.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        await local.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());

        Assert.AreEqual(TimeSpan.Zero, temporary.Bridge!.AntiIdleInterval);
        Assert.AreEqual(TimeSpan.Zero, forcedOff.Bridge!.AntiIdleInterval);
        Assert.AreEqual(TimeSpan.FromSeconds(120), custom.Bridge!.AntiIdleInterval);
        Assert.AreEqual(TimeSpan.Zero, local.Bridge!.AntiIdleInterval);

        AppSettings enabled = new() { General = new() { AntiIdleSeconds = 60 } };
        temporary.ApplyAntiIdleSettings(enabled);
        forcedOff.ApplyAntiIdleSettings(enabled);
        custom.ApplyAntiIdleSettings(enabled);
        local.ApplyAntiIdleSettings(enabled);

        Assert.AreEqual(TimeSpan.FromSeconds(60), temporary.Bridge.AntiIdleInterval, "未覆写的远端会话应立即热更新为全局值");
        Assert.AreEqual(TimeSpan.Zero, forcedOff.Bridge.AntiIdleInterval, "单连接显式设 0 不受全局开启影响");
        Assert.AreEqual(TimeSpan.FromSeconds(120), custom.Bridge.AntiIdleInterval, "单连接自定义值不受全局变更覆盖");
        Assert.AreEqual(TimeSpan.Zero, local.Bridge.AntiIdleInterval, "本地终端不受全局防空闲影响");

        // 重连后仍保持最新全局值;再次把全局调回 0 也立即热关闭。
        await temporary.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        Assert.AreEqual(TimeSpan.FromSeconds(60), temporary.Bridge.AntiIdleInterval);

        temporary.ApplyAntiIdleSettings(new AppSettings { General = new() { AntiIdleSeconds = 0 } });
        Assert.AreEqual(TimeSpan.Zero, temporary.Bridge.AntiIdleInterval);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_Null_Throws()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            async () => await vm.AttachTransportAsync(null!));
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_AfterDisposed_Throws()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await vm.DisposeAsync();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await vm.AttachTransportAsync(Substitute.For<IShellStreamWrapper>())
        );
    }

    /// <summary>在远端敲 <c>exit</c> 之后,标签记住"是它自己退的"(#383)。</summary>
    /// <remarks>
    /// 这是自动重连唯一能据以放手的信号:少了它,exit 之后标签会被自动连回来,
    /// 用户按常规办法根本退不掉。
    /// </remarks>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task ARemoteShellThatExits_IsRememberedAsSuch()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await vm.AttachTransportAsync(ClosingStream(ShellCloseReason.RemoteExited));
        vm.Start();

        WaitUntil(() => vm.RemoteShellExited);
        Assert.IsTrue(vm.RemoteShellExited);
    }

    /// <summary>掉线不是用户意图,不能被当成 exit —— 那正是自动重连要救的场景。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task ADroppedConnection_IsNotMistakenForAnExit()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await vm.AttachTransportAsync(ClosingStream(ShellCloseReason.ConnectionLost));
        vm.Start();

        WaitUntil(() => vm.ConnectionStatus == SessionStatus.Disconnected || vm.RemoteShellExited);
        Assert.IsFalse(vm.RemoteShellExited);
    }

    /// <summary>重连挂上新传输后标志复位,否则一次 exit 会永久禁掉这个标签的自动重连。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_ClearsTheRemoteExitFlag()
    {
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await vm.AttachTransportAsync(ClosingStream(ShellCloseReason.RemoteExited));
        vm.Start();
        WaitUntil(() => vm.RemoteShellExited);

        await vm.AttachTransportAsync(Substitute.For<IShellStreamWrapper>());
        Assert.IsFalse(vm.RemoteShellExited);
    }

    /// <summary>
    /// 长时间无交互输入后对端以退出码关闭通道(堡垒机 5 分钟空闲踢出或远端 <c>TMOUT</c> 自动注销):
    /// 不应判为用户主动 <c>exit</c>,自动重连必须介入(#934);即便期间发过防空闲 NUL 也一样。
    /// </summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AnIdleRemoteExit_IsNotMistakenForAUserExit()
    {
        var clock = new SteppingTimeProvider();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CanWrite.Returns(true);
        stream.CloseReason.Returns(ShellCloseReason.RemoteExited);
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task);

        var vm = new TerminalTabViewModel(_terminalEmulator) { TimeProvider = clock };
        await vm.AttachTransportAsync(stream);
        // 挂在 AttachTransportAsync 之后:按多播委托顺序,OnBridgeClosed 先写完 RemoteShellExited,随后这里才置位。
        vm.Bridge!.Closed += _ => closed.TrySetResult();
        vm.Start();

        // 模拟静置 5 分钟(无交互输入;防空闲 NUL 不刷新计时已在 TerminalBridgeTests 覆盖)。
        clock.Advance(TimeSpan.FromMinutes(5));

        release.SetResult(0);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(vm.RemoteShellExited, "长时间空闲后对端退出属于空闲超时踢出,不该拦住自动重连");
    }

    /// <summary>
    /// 静置 5 分钟后用户回到终端敲下 <c>exit</c>:交互输入刷新了计时,仍识别为用户主动退出(#383)。
    /// </summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AUserExitAfterLongIdle_IsStillRememberedAsRemoteExit()
    {
        var clock = new SteppingTimeProvider();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CanWrite.Returns(true);
        stream.CloseReason.Returns(ShellCloseReason.RemoteExited);
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task);

        var vm = new TerminalTabViewModel(_terminalEmulator) { TimeProvider = clock };
        await vm.AttachTransportAsync(stream);
        vm.Bridge!.Closed += _ => closed.TrySetResult();
        vm.Start();

        clock.Advance(TimeSpan.FromMinutes(5));
        _terminalEmulator.UserInput += Raise.Event<Action<byte[]>>("exit\r"u8.ToArray());
        clock.Advance(TimeSpan.FromSeconds(1));

        release.SetResult(0);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(vm.RemoteShellExited, "刚敲完 exit 的远端退出不能被自动重连拉回来");
    }

    /// <summary>本地终端即便静置很久才退出,也绝不触发自动重开。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AnIdleLocalShellExit_IsStillMarkedAsRemoteExited()
    {
        var clock = new SteppingTimeProvider();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CloseReason.Returns(ShellCloseReason.RemoteExited);
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task);

        var vm = new TerminalTabViewModel(_terminalEmulator)
        {
            TimeProvider = clock,
            LocalShell = new LocalShellInfo("pwsh", "PowerShell", "pwsh.exe"),
        };
        await vm.AttachTransportAsync(stream);
        vm.Bridge!.Closed += _ => closed.TrySetResult();
        vm.Start();

        clock.Advance(TimeSpan.FromMinutes(10));
        release.SetResult(0);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(vm.RemoteShellExited);
    }

    private sealed class SteppingTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.FromHours(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    /// <summary>
    /// 挂上传输时把模拟器当前的尺寸补推过去,像素一起:通道打开时 <c>pty-req</c> 的像素是 0,
    /// 靠的就是这一次把它覆盖掉。
    /// </summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AttachTransport_PushesTheCurrentPtySize_IncludingPixels()
    {
        var size = new PtySize(132, 43, 1056, 731);
        _terminalEmulator.CurrentPtySize.Returns(size);
        IShellStreamWrapper stream = WritableStream();
        var vm = new TerminalTabViewModel(_terminalEmulator);

        await vm.AttachTransportAsync(stream);

        WaitUntil(() => ResizeCalls(stream) > 0);
        stream.Received(1).Resize(size);
    }

    /// <summary>控件报出来的尺寸原样交给传输,像素不在半路丢掉。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task PtySizeChanged_ForwardsThePixelsToTheTransport()
    {
        IShellStreamWrapper stream = WritableStream();
        var vm = new TerminalTabViewModel(_terminalEmulator);
        await vm.AttachTransportAsync(stream);

        var size = new PtySize(200, 60, 1600, 1200);
        _terminalEmulator.PtySizeChanged += Raise.Event<Action<PtySize>>(size);

        WaitUntil(() => ResizeCalls(stream) > 0);
        stream.Received(1).Resize(size);
    }

    private static IShellStreamWrapper WritableStream()
    {
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanWrite.Returns(true);
        return stream;
    }

    /// <summary>尺寸在后台线程上串行发出(<c>DrainPtyResizeQueue</c>),只能数调用次数来等。</summary>
    private static int ResizeCalls(IShellStreamWrapper stream) =>
        stream.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IShellStreamWrapper.Resize));

    /// <summary>一条读一次就到头的流,并按 <paramref name="reason" /> 交代原因。</summary>
    private static IShellStreamWrapper ClosingStream(ShellCloseReason reason)
    {
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CloseReason.Returns(reason);
        stream
            .ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(0));
        return stream;
    }

    /// <summary>等一个后台读循环推出来的状态;读循环在别的线程上,只能轮询。</summary>
    private static void WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task DetachTransport_ClearsBridgeAndShellStream()
    {
        await _vm.DetachTransportAsync();
        Assert.IsNull(_vm.Bridge);
        Assert.IsNull(_vm.ShellStream);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void MarkDisconnected_SetsStatus_AndRaisesEvent()
    {
        _vm.ConnectionStatus = SessionStatus.Connected;
        bool raised = false;
        _vm.Disconnected += (_, _) => raised = true;
        _vm.MarkDisconnected();
        Assert.AreEqual(SessionStatus.Disconnected, _vm.ConnectionStatus);
        Assert.IsFalse(_vm.IsConnected);
        Assert.IsTrue(raised);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void MarkDisconnected_WhenAlreadyDisconnected_DoesNotRaise()
    {
        bool raised = false;
        _vm.Disconnected += (_, _) => raised = true;
        _vm.MarkDisconnected(); // already Disconnected from construction
        Assert.IsFalse(raised);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task AuthenticationPause_PrecedesDisconnectAndPreservesLatestReasonUntilTransportAttach()
    {
        await HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TerminalTabViewModelTests).Assembly).RunOnUiAsync(async () =>
        {
            _vm.ConnectionStatus = SessionStatus.Connected;
            int disconnects = 0;
            _vm.Disconnected += (_, _) =>
            {
                disconnects++;
                Assert.IsTrue(_vm.AuthenticationRequiresUserAction, "后台排程看到断开事件前必须已经知道认证暂停。");
            };

            _vm.MarkAuthenticationRequiresUserAction("ops@jump:22: 第一次拒绝");
            Assert.AreEqual(1, disconnects);
            Assert.IsFalse(_vm.UserRequestedDisconnect);
            Assert.IsFalse(_vm.HostKeyRejected);
            _vm.MarkAuthenticationRequiresUserAction("ops@jump:22: 最新验证失败");
            Assert.AreEqual("ops@jump:22: 最新验证失败", _vm.ConnectionError);
            Assert.AreEqual(1, disconnects, "已断开时只更新安全原因,不重复排程。");
            _vm.MarkDisconnected("后来一次网络失败");
            Assert.AreEqual("后来一次网络失败", _vm.ConnectionError);
            Assert.IsTrue(_vm.AuthenticationRequiresUserAction);

            _vm.ConnectionStatus = SessionStatus.Connecting;
            Assert.IsTrue(_vm.AuthenticationRequiresUserAction, "显式手动尝试开始不代表认证成功。");
            await _vm.AttachTransportAsync(_shellStream);
            Assert.IsFalse(_vm.AuthenticationRequiresUserAction);
            await _vm.DisposeAsync();
        });
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void RequestReconnect_OnlyFiresWhenDisconnected()
    {
        int count = 0;
        _vm.ReconnectRequested += (_, _) => count++;
        _vm.ConnectionStatus = SessionStatus.Connected;
        _vm.RequestReconnect(); // must be ignored while connected
        Assert.AreEqual(0, count);
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        _vm.RequestReconnect();
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void RequestClose_RaisesCloseRequested()
    {
        int count = 0;
        _vm.CloseRequested += (_, _) => count++;
        _vm.RequestClose();
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void DisconnectOverlayDetail_PrefersProfileName_OverHostPort()
    {
        _vm.Profile = new()
        {
            Name = "生产数据库",
            Host = "192.168.16.123",
            Port = 22
        };
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        Assert.IsTrue(_vm.DisconnectOverlayDetail.Contains("生产数据库", StringComparison.Ordinal));
        Assert.IsFalse(_vm.DisconnectOverlayDetail.Contains("192.168.16.123", StringComparison.Ordinal));
        // 设计稿注释前缀曾漏进用户可见文案,回归守卫。
        Assert.IsFalse(_vm.DisconnectOverlayDetail.StartsWith("//", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void DisconnectOverlayDetail_UnnamedProfile_FallsBackToHostPort()
    {
        _vm.Profile = new() { Name = "", Host = "10.0.0.5", Port = 2222 };
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        Assert.IsTrue(_vm.DisconnectOverlayDetail.Contains("10.0.0.5:2222", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void DisconnectOverlayDetail_LocalShell_DoesNotClaimSshConnection()
    {
        _vm.LocalShell = new("pwsh", "PowerShell", "pwsh.exe");
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        Assert.IsTrue(_vm.DisconnectOverlayDetail.Contains("PowerShell", StringComparison.Ordinal));
        Assert.IsFalse(
            _vm.DisconnectOverlayDetail.Contains("SSH", StringComparison.OrdinalIgnoreCase)
        );
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ShowDisconnectedOverlay_TrueForExitedLocalShell()
    {
        _vm.LocalShell = new("cmd", "命令提示符", "cmd.exe");
        _vm.ConnectionStatus = SessionStatus.Connected;
        Assert.IsFalse(_vm.ShowDisconnectedOverlay);
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        Assert.IsTrue(_vm.ShowDisconnectedOverlay);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task DismissDisconnectedOverlay_HidesOnlyOverlay_AndResetsForNextDisconnect()
    {
        _vm.LocalShell = new("cmd", "命令提示符", "cmd.exe");
        _vm.ConnectionStatus = SessionStatus.Connected;
        _vm.ConnectionStatus = SessionStatus.Disconnected;
        int closeRequests = 0;
        _vm.CloseRequested += (_, _) => closeRequests++;

        await _vm.DismissDisconnectedOverlayCommand.Execute().FirstAsync();

        Assert.IsFalse(_vm.ShowDisconnectedOverlay);
        Assert.AreEqual(SessionStatus.Disconnected, _vm.ConnectionStatus);
        Assert.AreEqual(0, closeRequests);

        _vm.ConnectionStatus = SessionStatus.Connecting;
        _vm.ConnectionStatus = SessionStatus.Disconnected;

        Assert.IsTrue(_vm.ShowDisconnectedOverlay);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task CopyErrorCommand_CopiesTheWholeOverlayText_AndAcknowledges()
    {
        // 算法协商失败这类原因是多行的(双方的算法名单都列出来),正是照着屏幕抄不动、
        // 必须能整段拿走的那种。复制的内容必须与覆盖层上显示的完全一致 ——
        // 少一行就会让人以为漏复制了。
        const string failure = """
            连接失败:probe@10.0.3.21:22
            The connection could not be established - KeyExchangeFailed - No common encryption algorithm.
            加密:对端提供 [aes128-ctr];本客户端支持 [aes256-gcm@openssh.com]
            """;
        string? copied = null;
        _vm.CopyToClipboard = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        _vm.MarkConnectionFailed(failure);
        Assert.IsTrue(_vm.HasConnectionError);
        Assert.IsFalse(_vm.ErrorCopied);

        await _vm.CopyErrorCommand.Execute().FirstAsync();

        Assert.AreEqual(_vm.DisconnectOverlayDetail, copied);
        Assert.Contains("aes128-ctr", copied!, "多行原因必须整段进剪贴板,不能只留第一行。");
        // 没有这句回执就分不清"复制成功了"和"按钮没反应",用户只会再点两下。
        Assert.IsTrue(_vm.ErrorCopied);
    }

    /// <summary>
    /// 连接失败后标签停在 <see cref="SessionStatus.Disconnected" /> + <c>ConnectionError</c>,
    /// **没有** <see cref="SessionStatus.Error" /> 这一态。
    /// </summary>
    /// <remarks>
    /// 这不是实现细节,是所有"挑出失败标签"的逻辑必须照着写的前提 ——
    /// #464 的「改完代理自动重连失败标签」第一版就是按 <c>SessionStatus.Error</c> 筛的,
    /// 于是一个标签都选不中、整段成了死代码。谁要是把这里改成 Error,
    /// <c>ReconnectPolicy.ShouldReconnectAfterProxyChange</c> 的调用点得跟着改。
    /// </remarks>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public void MarkConnectionFailed_LeavesDisconnectedPlusError_NotErrorStatus()
    {
        _vm.ConnectionStatus = SessionStatus.Connecting;

        _vm.MarkConnectionFailed("Connection timed out");

        Assert.AreEqual(SessionStatus.Disconnected, _vm.ConnectionStatus,
            "终端标签没有 Error 态;按它筛选失败标签会一个都选不中。");
        Assert.IsTrue(_vm.HasConnectionError, "失败原因是区分「连接失败」与「连接已断开」的唯一标志。");
        Assert.IsTrue(_vm.ShowDisconnectedOverlay || _vm.Profile is null,
            "有 Profile 时失败覆盖层要亮着 —— 那是用户看到的「连接失败」。");
    }

    /// <summary>连上之后失败原因必须被清掉,否则重连成功的标签仍会被当成"失败标签"。</summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ConnectingSuccessfully_ClearsTheFailureMarker()
    {
        _vm.MarkConnectionFailed("Connection timed out");

        _vm.ConnectionStatus = SessionStatus.Connected;

        Assert.IsFalse(_vm.HasConnectionError);
    }

    [TestMethod]
    [TestCategory("TerminalTab")]
    public async Task CopyErrorCommand_IsUnavailable_UntilThereIsAFailureToCopy()
    {
        // 普通掉线的覆盖层没有"失败原因"可言:按钮该是灰的,而不是复制一句空话。
        Assert.IsFalse(await _vm.CopyErrorCommand.CanExecute.FirstAsync());

        _vm.MarkConnectionFailed("Permission denied (publickey,password).");

        Assert.IsTrue(await _vm.CopyErrorCommand.CanExecute.FirstAsync());
    }

    /// <summary>
    /// 标签在握手开始前就建好,这中间正文本是一片空白终端 —— 链路一慢就看不出自己
    /// 到底点没点上(#385 反馈)。三种非正常态现在各有各的画面,且互不重叠。
    /// </summary>
    [TestMethod]
    [TestCategory("TerminalTab")]
    public void ConnectingOverlay_CoversTheGapBetweenTabCreationAndHandshake()
    {
        _vm.Profile = new() { Name = "生产库", Host = "db.example", Port = 22 };

        _vm.ConnectionStatus = SessionStatus.Connecting;
        Assert.IsTrue(_vm.ShowConnectingOverlay, "连接中要有覆盖层,不能是一片空白终端。");
        Assert.IsFalse(_vm.ShowDisconnectedOverlay, "两个覆盖层不能同时出现。");
        Assert.Contains("生产库", _vm.ConnectingOverlayTitle, "标题指名道姓说在连哪一台。");

        _vm.ConnectionStatus = SessionStatus.Connected;
        Assert.IsFalse(_vm.ShowConnectingOverlay, "连上之后立刻让位给终端正文。");
        Assert.IsFalse(_vm.ShowDisconnectedOverlay);

        _vm.MarkConnectionFailed("Connection refused");
        Assert.IsFalse(_vm.ShowConnectingOverlay);
        Assert.IsTrue(_vm.ShowDisconnectedOverlay, "失败之后换成失败覆盖层。");
    }
}
