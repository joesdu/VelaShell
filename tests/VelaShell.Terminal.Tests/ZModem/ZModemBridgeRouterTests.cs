using System.Text;
using System.Threading.Channels;
using NSubstitute;
using VelaShell.Core.Ssh;
using VelaShell.Core.ZModem;
using VelaShell.Core.ZModem.Protocol;
using VelaShell.Terminal.ZModem;

namespace VelaShell.Terminal.Tests.ZModem;

[TestClass]
[TestCategory("ZModem")]
public sealed class ZModemBridgeRouterTests
{
    private sealed class StrictSingleWriterShellStream : IShellStreamWrapper
    {
        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>();
        private int _activeWriters;
        private int _disposed;

        public int ConcurrentWriteViolations { get; private set; }
        public List<byte[]> AllOutboundChunks { get; } = [];
        private readonly Lock _outLock = new();

        public bool DataAvailable => false;
        public bool CanRead => Volatile.Read(ref _disposed) == 0;
        public bool CanWrite => Volatile.Read(ref _disposed) == 0;
        public bool SupportsBinaryTransfer => true;
        public ShellCloseReason CloseReason => ShellCloseReason.RemoteExited;

        public string? Expect(string regex, TimeSpan timeout) => null;
        public void WriteLine(string line) => throw new NotSupportedException();
        public void Flush() { }
        public void Resize(PtySize size) { }

        public void PushRemote(byte[] bytes) => _inbound.Writer.TryWrite(bytes);

        public async ValueTask<byte[]> ReadOutboundAsync(CancellationToken ct) =>
            await _outbound.Reader.ReadAsync(ct).ConfigureAwait(false);

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                if (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                    && _inbound.Reader.TryRead(out byte[]? chunk))
                {
                    int n = Math.Min(count, chunk.Length);
                    Array.Copy(chunk, 0, buffer, offset, n);
                    return n;
                }
            }
            catch (ChannelClosedException)
            {
            }
            return 0;
        }

        public async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            // 严格模拟 VelaShell.Ssh 的 PipeWriter 单写者约束:并发进入立即计数报错!
            if (Interlocked.Increment(ref _activeWriters) != 1)
            {
                ConcurrentWriteViolations++;
            }
            try
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                byte[] copy = new byte[count];
                Array.Copy(buffer, offset, copy, 0, count);
                lock (_outLock)
                {
                    AllOutboundChunks.Add(copy);
                }
                _outbound.Writer.TryWrite(copy);
            }
            finally
            {
                Interlocked.Decrement(ref _activeWriters);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _inbound.Writer.TryComplete();
                _outbound.Writer.TryComplete();
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingSink : IZModemSink
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        private readonly Dictionary<Guid, (string Name, MemoryStream Stream)> _open = [];

        public ValueTask<(ZModemDisposition Disposition, long ResumeOffset)> OnFileOfferedAsync(
            ZModemFileMetadata metadata,
            ZModemItem item,
            CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            _open[item.Id] = (metadata.FileName, new MemoryStream());
            return ValueTask.FromResult((ZModemDisposition.Accept, 0L));
        }

        public ValueTask WriteAsync(ZModemItem item, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            _open[item.Id].Stream.Write(data.Span);
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(ZModemItem item, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            if (_open.Remove(item.Id, out (string Name, MemoryStream Stream) entry))
            {
                Files[entry.Name] = entry.Stream.ToArray();
                entry.Stream.Dispose();
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask FailAsync(ZModemItem item, Exception? error, CancellationToken cancellationToken)
        {
            _ = error;
            _ = cancellationToken;
            if (_open.Remove(item.Id, out (string Name, MemoryStream Stream) entry))
            {
                entry.Stream.Dispose();
            }
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public void Detector_RejectsCorruptedCrcHexHeader_AcceptsValidLrzsz0x8AHeader()
    {
        var detector = new ZModemDetector();

        // 1. 合法 18 字节格式但 CRC16 故意改坏(最后两位不是正确 CRC):不得误触发!
        byte[] fakeHex = "**\x18B0000000000ffff\r\n"u8.ToArray();
        ZModemDetectResult bad = detector.Process(fakeHex);
        Assert.IsFalse(bad.Detected, "CRC16 校验失败的十六进制序列不得触发 ZMODEM");

        // 2. 合法 ZRQINIT + lrzsz 真实尾字节 CR 0x8A XON:必须命中 Receive!
        byte[] valid = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZRQINIT), ZModemHeaderFormat.Hex);
        // 把 0x0A 替换为 lrzsz 真实发出的 0x8A
        int lfIndex = Array.IndexOf(valid, (byte)0x0A);
        valid[lfIndex] = ZModemConstants.HighBitLf;

        ZModemDetectResult ok = detector.Process(valid);
        Assert.IsTrue(ok.Detected);
        Assert.AreEqual(ZModemTrigger.Receive, ok.Trigger);
    }

    [TestMethod]
    public void Detector_ZeroHoldoverAcrossSplitChunks()
    {
        var detector = new ZModemDetector();
        byte[] valid = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZRINIT), ZModemHeaderFormat.Hex);

        // 分两段投喂:第一段仅含 "**\x18",零扣留要求它照常喂入终端,第二段补齐后触发 Send。
        ZModemDetectResult p1 = detector.Process(valid[..3]);
        Assert.IsFalse(p1.Detected);
        CollectionAssert.AreEqual(valid[..3], p1.TerminalBytes);

        ZModemDetectResult p2 = detector.Process(valid[3..]);
        Assert.IsTrue(p2.Detected);
        Assert.AreEqual(ZModemTrigger.Send, p2.Trigger);
        Assert.IsEmpty(p2.TerminalBytes);
        CollectionAssert.AreEqual(valid, p2.ProtocolBytes);
    }

    [TestMethod]
    public void CommandParser_ParsesRzSzWithPrefixesAndRejectsUnrelatedCommands()
    {
        Assert.AreEqual(ZModemDirection.Receive, ZModemCommandParser.TryParse("sz -be report.tar.gz"));
        Assert.AreEqual(ZModemDirection.Receive, ZModemCommandParser.TryParse("sudo -u root /usr/bin/sz a.txt"));
        Assert.AreEqual(ZModemDirection.Send, ZModemCommandParser.TryParse("LC_ALL=C rz -y"));
        Assert.IsNull(ZModemCommandParser.TryParse("ls -la"));
        Assert.IsNull(ZModemCommandParser.TryParse("grep sz /var/log/syslog"));
    }

    [TestMethod]
    public void Router_DisabledByDefault_PassesThroughAndResetsCarryOnToggle()
    {
        var sink = new CapturingSink();
        var router = new ZModemTransferRouter(
            (_, _) => ValueTask.CompletedTask,
            () => sink);

        byte[] valid = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZRQINIT), ZModemHeaderFormat.Hex);
        // 默认关闭:快路径直接放行,不嗅探。
        Assert.IsFalse(router.Policy.Enabled);
        Assert.IsTrue(router.CanPassThrough(valid));

        // 启用后投半个帧头 -> 关闭 -> 再重新启用后投后半段:开关翻转清除了陈旧副本,不得拼接出误触发。
        router.UpdatePolicy(new ZModemSessionPolicy(true, false));
        ZModemRouteResult half = router.ProcessIncoming(valid[..5]);
        Assert.IsFalse(half.SessionStarted);

        router.UpdatePolicy(new ZModemSessionPolicy(false, false));
        router.UpdatePolicy(new ZModemSessionPolicy(true, false));
        ZModemRouteResult rest = router.ProcessIncoming(valid[5..]);
        Assert.IsFalse(rest.SessionStarted, "策略翻开关后残留半个帧头应已清空");
    }

    [TestMethod]
    public async Task Bridge_DuringActiveZModem_EnforcesSingleWriterBlocksAllSideWritesAndIsolatesDataReceived()
    {
        ITerminalEmulator terminal = Substitute.For<ITerminalEmulator>();
        await using var stream = new StrictSingleWriterShellStream();
        await using var bridge = new SshTerminalBridge(terminal, stream);

        var loggedBytes = new List<byte>();
        var promptTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.DataReceived += chunk =>
        {
            lock (loggedBytes)
            {
                loggedBytes.AddRange(chunk);
                if (Encoding.Latin1.GetString([.. loggedBytes]).Contains("after-prompt$ ", StringComparison.Ordinal))
                {
                    promptTcs.TrySetResult();
                }
            }
        };

        var sink = new CapturingSink();
        var endedTcs = new TaskCompletionSource<ZModemSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new ZModemTransferRouter(
            bridge.WriteZModemAsync,
            () => sink,
            initialPolicy: new ZModemSessionPolicy(true, false),
            isAlternateScreenProvider: () => true);
        router.SessionEnded += args => endedTcs.TrySetResult(args);
        bridge.ZModemRouter = router;
        bridge.Start();

        // 推入一段前置普通输出 + ZRQINIT 引导
        byte[] preText = "before-zmodem\r\n"u8.ToArray();
        byte[] zrqinit = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZRQINIT), ZModemHeaderFormat.Hex);
        stream.PushRemote([.. preText, .. zrqinit]);

        // 等桥的读循环触发 ZMODEM 并发出 ZRINIT
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] zrinitWire = await stream.ReadOutboundAsync(cts.Token);
        Assert.IsTrue(bridge.IsInZModemSession);
        Assert.IsNotEmpty(zrinitWire);

        // 会话期间猛灌各种旁路出站:SendRaw / TrySendRaw / TrySendInjection / AntiIdle / 普通击键 — 全部必须被拦截且绝不并发写!
        long gen = bridge.InputGeneration;
        bridge.SendRaw("INJECTED_BROADCAST\r"u8.ToArray());
        Assert.IsFalse(bridge.TrySendRaw("SHARED_PW\r"u8.ToArray(), gen));
        Assert.IsFalse(bridge.TrySendInjection("SENTINEL"u8.ToArray(), "HOOK\n"u8.ToArray(), gen));
        bridge.AntiIdleInterval = TimeSpan.FromSeconds(1);
        bridge.AntiIdleTickForTest();
        terminal.UserInput += Raise.Event<Action<byte[]>>("typed-noise"u8.ToArray());

        // 发送 ZFILE + 二进制载荷 + ZEOF + ZFIN + OO + 后续提示符
        byte[] secretFileBytes = "BINARY-PAYLOAD-MUST-NOT-LEAK-TO-LOG"u8.ToArray();
        byte[] zfileHdr = ZModemFrameWriter.Write(new ZModemHeader(ZModemFrameType.ZFILE, 0, 0, 0, 1), ZModemHeaderFormat.Binary32);
        byte[] zfileInfo = ZModemSubpacket.Write(
            ZModemFileInfoCodec.Encode("demo.bin", secretFileBytes.Length, null, 0, secretFileBytes.Length),
            ZModemSubpacketEnd.EndAck,
            useCrc32: true);
        stream.PushRemote([.. zfileHdr, .. zfileInfo]);

        _ = await stream.ReadOutboundAsync(cts.Token); // ZRPOS(0)

        byte[] zdataHdr = ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZDATA, 0), ZModemHeaderFormat.Binary32);
        byte[] zdataSub = ZModemSubpacket.Write(secretFileBytes, ZModemSubpacketEnd.EndNoAck, useCrc32: true);
        byte[] zeofHdr = ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZEOF, (uint)secretFileBytes.Length), ZModemHeaderFormat.Binary32);
        stream.PushRemote([.. zdataHdr, .. zdataSub, .. zeofHdr]);

        _ = await stream.ReadOutboundAsync(cts.Token); // ZRINIT (ready for next)

        byte[] zfinHdr = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZFIN), ZModemHeaderFormat.Hex);
        stream.PushRemote(zfinHdr);
        _ = await stream.ReadOutboundAsync(cts.Token); // ZFIN ack
        stream.PushRemote("OOafter-prompt$ "u8.ToArray());

        ZModemSessionEndedEventArgs ended = await endedTcs.Task.WaitAsync(cts.Token);
        await promptTcs.Task.WaitAsync(cts.Token);
        Assert.AreEqual(ZModemState.Completed, ended.Session.Status);
        Assert.IsTrue(ended.StartedInAlternateScreen, "进入前处于备用屏的标记必须保留");
        Assert.AreEqual(0, stream.ConcurrentWriteViolations, "底层流绝不允许发生并发写");
        CollectionAssert.AreEqual(secretFileBytes, sink.Files["demo.bin"]);

        // 核实出站字节里不含任何旁路注入内容
        byte[] allOut = [.. stream.AllOutboundChunks.SelectMany(c => c)];
        string outAscii = Encoding.Latin1.GetString(allOut);
        Assert.DoesNotContain("INJECTED_BROADCAST", outAscii);
        Assert.DoesNotContain("SHARED_PW", outAscii);
        Assert.DoesNotContain("HOOK", outAscii);
        Assert.DoesNotContain("typed-noise", outAscii);

        // 核实 DataReceived(会话日志/录制)里包含前后普通文本,但绝不含 ZMODEM 二进制载荷!
        string loggedText;
        lock (loggedBytes)
        {
            loggedText = Encoding.Latin1.GetString([.. loggedBytes]);
        }
        Assert.Contains("before-zmodem", loggedText);
        Assert.Contains("after-prompt$ ", loggedText);
        Assert.DoesNotContain("BINARY-PAYLOAD-MUST-NOT-LEAK-TO-LOG", loggedText);
    }
}
