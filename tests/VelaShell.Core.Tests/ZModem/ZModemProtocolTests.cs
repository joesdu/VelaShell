using System.Text;
using System.Threading.Channels;
using VelaShell.Core.Models;
using VelaShell.Core.ZModem;
using VelaShell.Core.ZModem.Protocol;

namespace VelaShell.Core.Tests.ZModem;

[TestClass]
[TestCategory("ZModem")]
public sealed class ZModemProtocolTests
{
    static ZModemProtocolTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private sealed class InMemoryDuplex : IZModemDuplex
    {
        private readonly Channel<ReadOnlyMemory<byte>> _rx;
        private readonly Channel<ReadOnlyMemory<byte>> _tx;
        private readonly List<ReadOnlyMemory<byte>> _unread = [];
        private readonly Lock _unreadGate = new();

        public InMemoryDuplex(Channel<ReadOnlyMemory<byte>> rx, Channel<ReadOnlyMemory<byte>> tx)
        {
            _rx = rx;
            _tx = tx;
        }

        public static (InMemoryDuplex A, InMemoryDuplex B) CreatePair()
        {
            var aToB = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
            var bToA = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
            return (new InMemoryDuplex(bToA, aToB), new InMemoryDuplex(aToB, bToA));
        }

        public bool HasPendingInbound => _rx.Reader.Count > 0;

        public void PushInbound(ReadOnlyMemory<byte> data) => _rx.Writer.TryWrite(data);

        public void CompleteInbound() => _rx.Writer.TryComplete();

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (await _rx.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                    && _rx.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
                {
                    return chunk;
                }
            }
            catch (ChannelClosedException)
            {
            }
            return ReadOnlyMemory<byte>.Empty;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            if (!data.IsEmpty)
            {
                _tx.Writer.TryWrite(data.ToArray());
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public void Unread(ReadOnlyMemory<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }
            lock (_unreadGate)
            {
                _unread.Add(data.ToArray());
            }
        }

        public byte[] DrainAllRemaining()
        {
            var list = new List<byte>();
            lock (_unreadGate)
            {
                foreach (ReadOnlyMemory<byte> u in _unread)
                {
                    list.AddRange(u.Span);
                }
                _unread.Clear();
            }
            while (_rx.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
            {
                list.AddRange(chunk.Span);
            }
            return [.. list];
        }

        public ValueTask DisposeAsync()
        {
            _tx.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemorySink : IZModemSink
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public Func<ZModemFileMetadata, Task<ZModemDisposition>>? OnOffer { get; init; }
        private readonly Dictionary<Guid, (string Name, MemoryStream Stream)> _open = [];

        public async ValueTask<(ZModemDisposition Disposition, long ResumeOffset)> OnFileOfferedAsync(
            ZModemFileMetadata metadata,
            ZModemItem item,
            CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            ZModemDisposition disp = OnOffer is not null
                ? await OnOffer(metadata).ConfigureAwait(false)
                : ZModemDisposition.Accept;
            if (disp != ZModemDisposition.Accept)
            {
                return (disp, 0);
            }
            _open[item.Id] = (metadata.FileName, new MemoryStream());
            return (ZModemDisposition.Accept, 0);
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

    private sealed class MemorySource(IReadOnlyList<(string Name, byte[] Data)> files) : IZModemSource
    {
        private readonly Dictionary<string, byte[]> _map = files.ToDictionary(f => f.Name, f => f.Data);
        public Func<Task>? BeforeReturnFiles { get; init; }

        public async ValueTask<IReadOnlyList<ZModemOutgoingFile>> GetFilesAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            if (BeforeReturnFiles is not null)
            {
                await BeforeReturnFiles().ConfigureAwait(false);
            }
            return [.. files.Select(f => new ZModemOutgoingFile(f.Name, f.Name, f.Data.Length, DateTimeOffset.UtcNow))];
        }

        public ValueTask<Stream> OpenReadAsync(ZModemOutgoingFile file, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return ValueTask.FromResult<Stream>(new MemoryStream(_map[file.LocalPath], writable: false));
        }
    }

    [TestMethod]
    public void ZdleCodec_Escapes0x7F_0xFF_AndCrAfterAt_RoundTripsAll256Bytes()
    {
        // 验证 0x7F -> ZDLE 'l'(ZRUB0)、0xFF -> ZDLE 'm'(ZRUB1)、@ 后 CR -> ZDLE 'M'。
        byte last = 0;
        var outBuf = new List<byte>();
        ZdleCodec.EscapeByte(0x7F, ref last, outBuf, escapeAllControl: true);
        ZdleCodec.EscapeByte(0xFF, ref last, outBuf, escapeAllControl: true);
        ZdleCodec.EscapeByte((byte)'@', ref last, outBuf, escapeAllControl: false);
        ZdleCodec.EscapeByte(0x0D, ref last, outBuf, escapeAllControl: false);

        CollectionAssert.AreEqual(
            new byte[] { ZModemConstants.ZDLE, ZdleCodec.ZRUB0, ZModemConstants.ZDLE, ZdleCodec.ZRUB1, (byte)'@', ZModemConstants.ZDLE, 0x4D },
            outBuf.ToArray());

        Assert.IsTrue(ZdleCodec.ClassifyEscaped(ZdleCodec.ZRUB0).IsData);
        Assert.AreEqual(0x7F, ZdleCodec.ClassifyEscaped(ZdleCodec.ZRUB0).Value);
        Assert.IsTrue(ZdleCodec.ClassifyEscaped(ZdleCodec.ZRUB1).IsData);
        Assert.AreEqual(0xFF, ZdleCodec.ClassifyEscaped(ZdleCodec.ZRUB1).Value);
    }

    [TestMethod]
    public async Task ZModemFrameWriter_PropagatesEscapeAllControlIntoBinaryHeaders()
    {
        // ZFILE=0x04 是控制字节(Ctrl+D),开启 escapeAllControl 时二进制帧头中必须经 ZDLE 转义。
        var header = new ZModemHeader(ZModemFrameType.ZFILE, 0x03, 0x7F, 0xFF, 0x01);
        byte[] wire = ZModemFrameWriter.Write(header, ZModemHeaderFormat.Binary32, escapeAllControl: true);

        // 跳过前导 ZPAD ZDLE 'C',后续字节中不应出现裸 0x04 / 0x03 / 0x7F / 0xFF。
        byte[] body = wire[3..];
        Assert.DoesNotContain((byte)0x04, body);
        Assert.DoesNotContain((byte)0x03, body);
        Assert.DoesNotContain((byte)0x7F, body);
        Assert.DoesNotContain((byte)0xFF, body);

        (InMemoryDuplex a, InMemoryDuplex b) = InMemoryDuplex.CreatePair();
        await using (a)
        await using (b)
        {
            await a.WriteAsync(wire, CancellationToken.None);
            var reader = new ZModemFrameReader(b);
            ZModemHeaderResult parsed = await reader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemReadStatus.Header, parsed.Status);
            Assert.AreEqual(ZModemHeaderFormat.Binary32, parsed.Format);
            Assert.AreEqual(header, parsed.Header);
        }
    }

    [TestMethod]
    public async Task ZModemSubpacket_HandlesRub0AndRub1InsideCrc32_AndStripsNakedFlowControl()
    {
        // 寻找一个负载使其 CRC32 必然包含 0x7F 或 0xFF,回归验证旧版 ReadCrcBytesAsync 误判 EOF 的致命缺陷。
        byte[]? payloadWith7f = null;
        byte[]? payloadWithFf = null;
        for (int seed = 0; seed < 5000 && (payloadWith7f is null || payloadWithFf is null); seed++)
        {
            byte[] candidate = BitConverter.GetBytes(seed);
            uint crc = Crc32ZModem.UpdateRunning(Crc32ZModem.UpdateRunning(Crc32ZModem.Initial, candidate), ZModemConstants.ZCRCG) ^ 0xFFFFFFFF;
            byte[] crcBytes = BitConverter.GetBytes(crc);
            if (payloadWith7f is null && Array.IndexOf(crcBytes, (byte)0x7F) >= 0)
            {
                payloadWith7f = candidate;
            }
            if (payloadWithFf is null && Array.IndexOf(crcBytes, (byte)0xFF) >= 0)
            {
                payloadWithFf = candidate;
            }
        }

        Assert.IsNotNull(payloadWith7f);
        Assert.IsNotNull(payloadWithFf);

        foreach (byte[] payload in new[] { payloadWith7f, payloadWithFf })
        {
            byte[] wire = ZModemSubpacket.Write(payload, ZModemSubpacketEnd.MoreNoAck, useCrc32: true, escapeAllControl: true);
            // 在中间注入裸 XON(0x11) 和 XOFF(0x13),验证解码层按规范忽略。
            var noisy = new List<byte>(wire.Length + 4);
            noisy.Add(ZModemConstants.XON);
            noisy.AddRange(wire[..2]);
            noisy.Add(ZModemConstants.XOFF);
            noisy.AddRange(wire[2..]);
            noisy.Add(0x91);

            (InMemoryDuplex a, InMemoryDuplex b) = InMemoryDuplex.CreatePair();
            await using (a)
            await using (b)
            {
                await a.WriteAsync(noisy.ToArray(), CancellationToken.None);
                var reader = new ZModemFrameReader(b);
                ZModemSubpacketResult result = await ZModemSubpacket.ReadAsync(reader, useCrc32: true, CancellationToken.None);

                Assert.AreEqual(ZModemSubpacketStatus.Ok, result.Status);
                Assert.AreEqual(ZModemSubpacketEnd.MoreNoAck, result.End);
                CollectionAssert.AreEqual(payload, result.Data);
            }
        }
    }

    [TestMethod]
    public async Task Loopback_All256BytesBinaryFile_EscCtlOnAndOff_SucceedsBitExact()
    {
        // 构造覆盖 0x00..0xFF 全部字节且含 "@\r"、0x7F、0xFF、XON/XOFF、CAN 的 32KB 二进制负载。
        byte[] payload = new byte[32 * 1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }
        payload[100] = (byte)'@';
        payload[101] = 0x0D;
        payload[102] = 0xC0;
        payload[103] = 0x8D;

        foreach (bool escCtl in new[] { false, true })
        {
            (InMemoryDuplex rxSide, InMemoryDuplex txSide) = InMemoryDuplex.CreatePair();
            await using (rxSide)
            await using (txSide)
            {
                var sink = new MemorySink();
                var source = new MemorySource([("all-bytes.bin", payload)]);
                var rxOpt = new ZModemOptions { EscapeAllControl = escCtl };
                var txOpt = new ZModemOptions { EscapeAllControl = escCtl, SubpacketSize = 1024 };

                Task<ZModemSession> rxTask = new ZModemReceiver(rxSide, sink, rxOpt).ReceiveAsync(cancellationToken: CancellationToken.None);
                Task<ZModemSession> txTask = new ZModemSender(txSide, source, txOpt).SendAsync(CancellationToken.None);

                ZModemSession[] sessions = await Task.WhenAll(rxTask, txTask);
                Assert.AreEqual(ZModemState.Completed, sessions[0].Status, $"escCtl={escCtl}");
                Assert.AreEqual(ZModemState.Completed, sessions[1].Status, $"escCtl={escCtl}");
                Assert.IsTrue(sink.Files.ContainsKey("all-bytes.bin"));
                CollectionAssert.AreEqual(payload, sink.Files["all-bytes.bin"]);
            }
        }
    }

    [TestMethod]
    public async Task Receiver_RejectsOutOfOrderZdataAndRecoversViaZrpos()
    {
        (InMemoryDuplex rxSide, InMemoryDuplex peer) = InMemoryDuplex.CreatePair();
        await using (rxSide)
        await using (peer)
        {
            var sink = new MemorySink();
            var receiver = new ZModemReceiver(rxSide, sink, new ZModemOptions { PreferCrc32 = true });
            Task<ZModemSession> rxTask = receiver.ReceiveAsync(cancellationToken: CancellationToken.None);

            var peerReader = new ZModemFrameReader(peer);
            // 1. 收 ZRINIT
            ZModemHeaderResult zrinit = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZRINIT, zrinit.Header.Type);

            // 2. 发 ZFILE
            byte[] part1 = "Hello "u8.ToArray();
            byte[] part2 = "World!"u8.ToArray();
            byte[] full = [.. part1, .. part2];
            await peer.WriteAsync(ZModemFrameWriter.Write(new ZModemHeader(ZModemFrameType.ZFILE, 0, 0, 0, 1), ZModemHeaderFormat.Binary32), CancellationToken.None);
            byte[] info = ZModemFileInfoCodec.Encode("recover.txt", full.Length, null, 0, full.Length);
            await peer.WriteAsync(ZModemSubpacket.Write(info, ZModemSubpacketEnd.EndAck, useCrc32: true), CancellationToken.None);

            // 3. 收 ZRPOS(0)
            ZModemHeaderResult zrpos0 = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZRPOS, zrpos0.Header.Type);
            Assert.AreEqual(0u, zrpos0.Header.Position);

            // 4. 发第一段 ZDATA(0) = "Hello "
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZDATA, 0), ZModemHeaderFormat.Binary32), CancellationToken.None);
            await peer.WriteAsync(ZModemSubpacket.Write(part1, ZModemSubpacketEnd.EndNoAck, useCrc32: true), CancellationToken.None);

            // 5. 故意发送错位 ZDATA(999) — 旧版会盲目追加进文件导致数据损坏!
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZDATA, 999), ZModemHeaderFormat.Binary32), CancellationToken.None);
            await peer.WriteAsync(ZModemSubpacket.Write("GARBAGE"u8, ZModemSubpacketEnd.EndNoAck, useCrc32: true), CancellationToken.None);

            // 6. 接收端必须回 ZRPOS(6) 要求重发
            ZModemHeaderResult zrpos6 = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZRPOS, zrpos6.Header.Type);
            Assert.AreEqual((uint)part1.Length, zrpos6.Header.Position);

            // 7. 重发正确偏移的 ZDATA(6) + ZEOF(12) + ZFIN + CR 0x8A OO + shell 提示符
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZDATA, (uint)part1.Length), ZModemHeaderFormat.Binary32), CancellationToken.None);
            await peer.WriteAsync(ZModemSubpacket.Write(part2, ZModemSubpacketEnd.EndNoAck, useCrc32: true), CancellationToken.None);
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZEOF, (uint)full.Length), ZModemHeaderFormat.Binary32), CancellationToken.None);

            ZModemHeaderResult zrinit2 = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZRINIT, zrinit2.Header.Type);

            // 模拟真实 lrzsz 发出的 ZFIN(以 CR 0x8A 收尾) + "OO" + 紧随其后的 shell 提示符
            byte[] zfinBase = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZFIN), ZModemHeaderFormat.Hex);
            // 把尾部的 0x0A 换成 lrzsz 真实发出的 0x8A
            zfinBase[^1] = ZModemConstants.HighBitLf;
            await peer.WriteAsync(zfinBase, CancellationToken.None);

            ZModemHeaderResult zfinAck = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZFIN, zfinAck.Header.Type);
            await peer.WriteAsync("OOuser@host:~$ "u8.ToArray(), CancellationToken.None);

            ZModemSession session = await rxTask;
            Assert.AreEqual(ZModemState.Completed, session.Status);
            CollectionAssert.AreEqual(full, sink.Files["recover.txt"]);

            // 0x8A 与 "OO" 必须全部消化掉,交还终端的只剩干净提示符!
            string recovered = Encoding.ASCII.GetString(rxSide.DrainAllRemaining());
            Assert.AreEqual("user@host:~$ ", recovered);
        }
    }

    [TestMethod]
    public async Task Sender_RespectsPeerWindowSize_SendsZcrcqAndWaitsForZack()
    {
        (InMemoryDuplex txSide, InMemoryDuplex peer) = InMemoryDuplex.CreatePair();
        await using (txSide)
        await using (peer)
        {
            byte[] payload = new byte[3000];
            Random.Shared.NextBytes(payload);
            var source = new MemorySource([("windowed.bin", payload)]);
            var sender = new ZModemSender(txSide, source, new ZModemOptions { SubpacketSize = 2048 });
            Task<ZModemSession> txTask = sender.SendAsync(CancellationToken.None);

            // 模拟对端通告 1024 字节接收窗口(ZP0=0x00, ZP1=0x04) + CANFDX + CANFC32
            var zrinit = new ZModemHeader(ZModemFrameType.ZRINIT, 0x00, 0x04, 0, ZModemCapabilities.CANFDX | ZModemCapabilities.CANFC32);
            await peer.WriteAsync(ZModemFrameWriter.Write(zrinit, ZModemHeaderFormat.Hex), CancellationToken.None);

            var peerReader = new ZModemFrameReader(peer);
            ZModemHeaderResult zfile = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZFILE, zfile.Header.Type);
            _ = await ZModemSubpacket.ReadAsync(peerReader, useCrc32: true, CancellationToken.None);

            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, 0), ZModemHeaderFormat.Hex), CancellationToken.None);

            ZModemHeaderResult zdata = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZDATA, zdata.Header.Type);

            var received = new MemoryStream();
            int ackRequests = 0;
            while (true)
            {
                ZModemSubpacketResult sub = await ZModemSubpacket.ReadAsync(peerReader, useCrc32: true, CancellationToken.None);
                Assert.AreEqual(ZModemSubpacketStatus.Ok, sub.Status);
                Assert.IsLessThanOrEqualTo(1024, sub.Data.Length, "子包不应超过对端宣告的 1024 字节窗口");
                received.Write(sub.Data);
                if (sub.End == ZModemSubpacketEnd.MoreAck)
                {
                    ackRequests++;
                    await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.WithPosition(ZModemFrameType.ZACK, (uint)received.Length), ZModemHeaderFormat.Hex), CancellationToken.None);
                }
                else if (sub.End == ZModemSubpacketEnd.EndNoAck)
                {
                    break;
                }
            }

            Assert.IsGreaterThanOrEqualTo(2, ackRequests, "3000 字节在 1024 窗口下应至少触发两次 ZCRCQ/ZACK 流控");
            ZModemHeaderResult zeof = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZEOF, zeof.Header.Type);

            await peer.WriteAsync(ZModemFrameWriter.Write(zrinit, ZModemHeaderFormat.Hex), CancellationToken.None);
            ZModemHeaderResult zfin = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZFIN, zfin.Header.Type);
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZFIN), ZModemHeaderFormat.Hex), CancellationToken.None);

            ZModemSession session = await txTask;
            Assert.AreEqual(ZModemState.Completed, session.Status);
            CollectionAssert.AreEqual(payload, received.ToArray());
        }
    }

    [TestMethod]
    public async Task Receiver_SeededWithZrqinit_DoesNotSendDuplicateZrinit()
    {
        (InMemoryDuplex rxSide, InMemoryDuplex peer) = InMemoryDuplex.CreatePair();
        await using (rxSide)
        await using (peer)
        {
            byte[] zrqinit = ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZRQINIT), ZModemHeaderFormat.Hex);
            rxSide.PushInbound(zrqinit);

            var sink = new MemorySink();
            Task<ZModemSession> rxTask = new ZModemReceiver(rxSide, sink).ReceiveAsync(seededWithTrigger: true, cancellationToken: CancellationToken.None);

            var peerReader = new ZModemFrameReader(peer);
            ZModemHeaderResult first = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZRINIT, first.Header.Type);

            // 等待短窗口确认没有发出第二个重复 ZRINIT
            await Task.Delay(80);
            Assert.IsFalse(peer.HasPendingInbound, "seededWithTrigger=true 时不应重复发第二次 ZRINIT");

            // 发 ZFIN 收尾
            await peer.WriteAsync(ZModemFrameWriter.Write(ZModemHeader.Empty(ZModemFrameType.ZFIN), ZModemHeaderFormat.Hex), CancellationToken.None);
            ZModemHeaderResult zfin = await peerReader.ReadHeaderAsync(CancellationToken.None);
            Assert.AreEqual(ZModemFrameType.ZFIN, zfin.Header.Type);
            await peer.WriteAsync("OO"u8.ToArray(), CancellationToken.None);

            ZModemSession session = await rxTask;
            Assert.AreEqual(ZModemState.Completed, session.Status);
        }
    }

    [TestMethod]
    public void ZModemFileInfoCodec_HonorsSessionEncodingForGbkFileNames()
    {
        Encoding gbk = Encoding.GetEncoding("GBK");
        byte[] wire = ZModemFileInfoCodec.Encode("运维日志.log", 2048, null, 0, 2048, gbk);
        ZModemFileMetadata parsed = ZModemFileInfoCodec.Parse(wire, gbk);

        Assert.AreEqual("运维日志.log", parsed.FileName);
        Assert.AreEqual(2048L, parsed.Size);
    }

    [TestMethod]
    public void ZModemSessionSettings_ResolvesGlobalOverridesAndNonSshExclusion()
    {
        var settings = new AppSettings();
        // 出厂默认关闭
        Assert.AreEqual(ZModemSessionPolicy.Disabled, ZModemSessionSettings.Resolve(settings, null));

        var bastion = new SessionProfile
        {
            ConnectionType = ConnectionType.SSH,
            Ssh = new SshSessionOptions { ZModemEnabled = true, ZModemEscapeAllControl = true }
        };
        Assert.AreEqual(new ZModemSessionPolicy(true, true), ZModemSessionSettings.Resolve(settings, bastion));

        // 全局打开但单条连接显式关闭
        settings.Transfer.ZModemEnabled = true;
        settings.Transfer.ZModemEscapeAllControl = true;
        var untrusted = new SessionProfile
        {
            ConnectionType = ConnectionType.SSH,
            Ssh = new SshSessionOptions { ZModemEnabled = false }
        };
        Assert.AreEqual(new ZModemSessionPolicy(false, true), ZModemSessionSettings.Resolve(settings, untrusted));

        // 非 SSH 协议一律禁用
        var pluginProfile = new SessionProfile
        {
            ConnectionType = ConnectionType.Plugin,
            Ssh = new SshSessionOptions { ZModemEnabled = true, ZModemEscapeAllControl = true }
        };
        Assert.AreEqual(ZModemSessionPolicy.Disabled, ZModemSessionSettings.Resolve(settings, pluginProfile));
    }
}
