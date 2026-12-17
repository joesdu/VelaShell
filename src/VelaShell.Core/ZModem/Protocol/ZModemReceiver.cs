using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// ZMODEM 接收方状态机:驱动「远端 <c>sz</c> → 本地落地」的完整批量接收流程。
/// </summary>
public sealed class ZModemReceiver(
    IZModemDuplex duplex,
    IZModemSink sink,
    ZModemOptions? options = null,
    IZModemObserver? observer = null)
{
    private static readonly ILogger Log = AppLog.For("ZModem");
    private static readonly TimeSpan OverAndOutTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DialogStaleDrainTimeout = TimeSpan.FromMilliseconds(50);

    private readonly IZModemDuplex _duplex = duplex ?? throw new ArgumentNullException(nameof(duplex));
    private readonly IZModemSink _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    private readonly ZModemOptions _options = options ?? ZModemOptions.Default;
    private readonly IZModemObserver? _observer = observer;
    private readonly ZModemFrameReader _reader = new(duplex);

    private bool _useCrc32;

    /// <summary>执行完整的 ZMODEM 接收会话。</summary>
    /// <param name="seededWithTrigger">
    /// 为 <see langword="true" /> 时表示路由器已把远端首帧 <c>ZRQINIT</c> 塞进通道,
    /// 状态机先消费该帧再回一次 <c>ZRINIT</c>,避免重复发出两份 <c>ZRINIT</c>。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ZModemSession> ReceiveAsync(bool seededWithTrigger = false, CancellationToken cancellationToken = default)
    {
        var session = new ZModemSession { Direction = ZModemDirection.Receive };
        if (Log.IsEnabled(LogLevel.Debug))
        {
            Log.LogDebug("Receiver start seeded={Seeded} escctl={EscCtl} crc32={Crc32}",
                seededWithTrigger, _options.EscapeAllControl, _options.PreferCrc32);
        }
        _observer?.OnSessionStarted(session);
        session.Status = ZModemState.Transferring;

        try
        {
            if (!seededWithTrigger)
            {
                await SendZrinitAsync(cancellationToken).ConfigureAwait(false);
            }

            int handshakeRetries = 0;
            bool handshakeDone = false;

            while (true)
            {
                ZModemHeaderResult frame = await ReadHeaderAsync(
                        handshakeDone ? null : _options.HandshakeTimeout,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (Log.IsEnabled(LogLevel.Debug))
                {
                    if (frame.Status == ZModemReadStatus.Header)
                    {
                        Log.LogDebug("Recv frame {Type} fmt={Format} pos={Pos}", frame.Header.Type, frame.Format, frame.Header.Position);
                    }
                    else
                    {
                        Log.LogDebug("Recv frame status={Status}", frame.Status);
                    }
                }

                switch (frame.Status)
                {
                    case ZModemReadStatus.Cancelled:
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return session;
                    case ZModemReadStatus.EndOfStream:
                        Finish(session);
                        return session;
                    case ZModemReadStatus.Timeout:
                        if (++handshakeRetries > (handshakeDone ? _options.MaxRetries : _options.HandshakeRetries))
                        {
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM handshake timed out"));
                            await TrySendCancelAsync().ConfigureAwait(false);
                            return session;
                        }
                        await SendZrinitAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    case ZModemReadStatus.CrcError:
                        await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZNAK), ct: cancellationToken).ConfigureAwait(false);
                        continue;
                }
                handshakeRetries = 0;

                switch (frame.Header.Type)
                {
                    case ZModemFrameType.ZRQINIT:
                        await SendZrinitAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case ZModemFrameType.ZSINIT:
                        _useCrc32 = frame.Format == ZModemHeaderFormat.Binary32;
                        await ConsumeZsinitAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case ZModemFrameType.ZFILE:
                        handshakeDone = true;
                        _useCrc32 = frame.Format == ZModemHeaderFormat.Binary32;
                        bool cont = await ReceiveFileAsync(session, cancellationToken).ConfigureAwait(false);
                        if (!cont)
                        {
                            return session;
                        }
                        break;

                    case ZModemFrameType.ZFIN:
                        await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZFIN), ct: cancellationToken).ConfigureAwait(false);
                        await ConsumeOverAndOutAsync(cancellationToken).ConfigureAwait(false);
                        Finish(session);
                        return session;

                    case ZModemFrameType.ZABORT:
                    case ZModemFrameType.ZCAN:
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return session;

                    case ZModemFrameType.ZCOMPL:
                    case ZModemFrameType.ZSKIP:
                        break;

                    default:
                        // 安全起见绝不执行 ZCOMMAND 等远端命令帧,直接忽略。
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            session.Status = ZModemState.Cancelled;
            _observer?.OnSessionFailed(session, null);
            await TrySendCancelAsync().ConfigureAwait(false);
            return session;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "ZMODEM receive failed");
            session.Status = ZModemState.Failed;
            _observer?.OnSessionFailed(session, ex);
            await TrySendCancelAsync().ConfigureAwait(false);
            return session;
        }
        finally
        {
            _duplex.Unread(_reader.DrainBuffered());
        }
    }

    private async Task ConsumeZsinitAsync(CancellationToken ct)
    {
        ZModemSubpacketResult attn = await ReadSubpacketAsync(ct).ConfigureAwait(false);
        if (attn.Status is ZModemSubpacketStatus.Cancelled or ZModemSubpacketStatus.EndOfStream)
        {
            return;
        }
        await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZACK), ct: ct).ConfigureAwait(false);
    }

    private async Task<bool> ReceiveFileAsync(ZModemSession session, CancellationToken ct)
    {
        ZModemSubpacketResult info = await ReadSubpacketAsync(ct).ConfigureAwait(false);
        if (info.Status != ZModemSubpacketStatus.Ok)
        {
            if (info.Status == ZModemSubpacketStatus.Cancelled)
            {
                session.Status = ZModemState.Cancelled;
                _observer?.OnSessionFailed(session, null);
                return false;
            }
            if (info.Status is ZModemSubpacketStatus.Timeout or ZModemSubpacketStatus.EndOfStream)
            {
                session.Status = ZModemState.Failed;
                _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM ZFILE subpacket timed out"));
                await TrySendCancelAsync().ConfigureAwait(false);
                return false;
            }
            await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZNAK), ct: ct).ConfigureAwait(false);
            return true;
        }

        ZModemFileMetadata metadata = ZModemFileInfoCodec.Parse(info.Data, _options.FileNameEncoding);
        var item = new ZModemItem { FileName = metadata.FileName, Size = metadata.Size };
        session.AddItem(item);

        // 32 位偏移天花板:对端声明超过 4 GiB 时明确拒绝,防止 uint 回绕导致截断损坏。
        if (metadata.Size is > uint.MaxValue)
        {
            item.Status = ZModemState.Failed;
            item.ErrorMessage = "File exceeds the 4 GiB ZMODEM 32-bit offset limit.";
            _observer?.OnFileSkipped(item);
            await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZSKIP), ct: ct).ConfigureAwait(false);
            return true;
        }

        (ZModemDisposition disposition, long resumeOffset) =
            await _sink.OnFileOfferedAsync(metadata, item, ct).ConfigureAwait(false);

        // 弹窗选目录期间对端可能因超时发来了 CAN 或重复 ZFILE:
        // 先快检入站队列,若对端已取消/断开,绝不再往 shell 写 ZRPOS。
        ZModemReadStatus postPromptStatus = await DrainStaleInboundAfterPromptAsync(ct).ConfigureAwait(false);
        if (postPromptStatus == ZModemReadStatus.Cancelled)
        {
            await FailItemAsync(item, null, ct).ConfigureAwait(false);
            session.Status = ZModemState.Cancelled;
            _observer?.OnSessionFailed(session, null);
            return false;
        }
        if (postPromptStatus == ZModemReadStatus.EndOfStream)
        {
            await FailItemAsync(item, null, ct).ConfigureAwait(false);
            Finish(session);
            return false;
        }

        switch (disposition)
        {
            case ZModemDisposition.Skip:
                item.Status = ZModemState.Skipped;
                _observer?.OnFileSkipped(item);
                await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZSKIP), ct: ct).ConfigureAwait(false);
                return true;
            case ZModemDisposition.Abort:
                item.Status = ZModemState.Cancelled;
                session.Status = ZModemState.Cancelled;
                _observer?.OnFileSkipped(item);
                await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZSKIP), ct: ct).ConfigureAwait(false);
                return true;
        }

        if (resumeOffset is < 0 or > uint.MaxValue)
        {
            resumeOffset = 0;
        }

        item.Status = ZModemState.Transferring;
        item.BytesTransferred = resumeOffset;
        _observer?.OnFileStarted(item);

        await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)resumeOffset), ct: ct).ConfigureAwait(false);
        return await ReceiveFileDataAsync(session, item, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 排空用户操作对话框期间积压在入站里的重复 ZFILE/ZRQINIT,并捕获对端发出的 CAN/EOF。
    /// </summary>
    private async Task<ZModemReadStatus> DrainStaleInboundAfterPromptAsync(CancellationToken ct)
    {
        while (_duplex.HasPendingInbound)
        {
            ZModemHeaderResult stale = await ReadHeaderAsync(DialogStaleDrainTimeout, ct).ConfigureAwait(false);
            if (stale.Status == ZModemReadStatus.Cancelled)
            {
                return ZModemReadStatus.Cancelled;
            }
            if (stale.Status == ZModemReadStatus.EndOfStream)
            {
                return ZModemReadStatus.EndOfStream;
            }
            if (stale.Status != ZModemReadStatus.Header)
            {
                break;
            }
            if (stale.Header.Type is ZModemFrameType.ZABORT or ZModemFrameType.ZCAN)
            {
                return ZModemReadStatus.Cancelled;
            }
            if (stale.Header.Type == ZModemFrameType.ZFILE)
            {
                bool use32 = stale.Format == ZModemHeaderFormat.Binary32;
                ZModemSubpacketResult skipped = await ReadSubpacketWithCrcAsync(use32, DialogStaleDrainTimeout, ct)
                    .ConfigureAwait(false);
                if (skipped.Status == ZModemSubpacketStatus.Cancelled)
                {
                    return ZModemReadStatus.Cancelled;
                }
                if (skipped.Status == ZModemSubpacketStatus.EndOfStream)
                {
                    return ZModemReadStatus.EndOfStream;
                }
            }
        }
        return ZModemReadStatus.Header;
    }

    private async Task<bool> ReceiveFileDataAsync(ZModemSession session, ZModemItem item, CancellationToken ct)
    {
        int dataRetries = 0;
        int eofMismatches = 0;
        int posMismatches = 0;

        while (true)
        {
            ZModemHeaderResult frame = await ReadHeaderAsync(ct: ct).ConfigureAwait(false);
            switch (frame.Status)
            {
                case ZModemReadStatus.Cancelled:
                    await FailItemAsync(item, null, ct).ConfigureAwait(false);
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return false;
                case ZModemReadStatus.EndOfStream:
                    await FailItemAsync(item, null, ct).ConfigureAwait(false);
                    Finish(session);
                    return false;
                case ZModemReadStatus.Timeout:
                    if (++dataRetries > _options.MaxRetries)
                    {
                        await FailItemAsync(item, null, ct).ConfigureAwait(false);
                        session.Status = ZModemState.Failed;
                        _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM data transfer timed out"));
                        await TrySendCancelAsync().ConfigureAwait(false);
                        return false;
                    }
                    await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)item.BytesTransferred), ct: ct)
                        .ConfigureAwait(false);
                    continue;
                case ZModemReadStatus.CrcError:
                    if (++dataRetries > _options.MaxRetries)
                    {
                        await FailItemAsync(item, null, ct).ConfigureAwait(false);
                        session.Status = ZModemState.Failed;
                        _observer?.OnSessionFailed(session, new InvalidDataException("ZMODEM frame header CRC error limit exceeded"));
                        await TrySendCancelAsync().ConfigureAwait(false);
                        return false;
                    }
                    await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)item.BytesTransferred), ct: ct)
                        .ConfigureAwait(false);
                    continue;
            }
            dataRetries = 0;

            switch (frame.Header.Type)
            {
                case ZModemFrameType.ZDATA:
                    // 严格校验 ZDATA 起始偏移:错位帧绝不能盲目追加写盘,而是请求对端从当前已收偏移重发。
                    if (frame.Header.Position != (uint)item.BytesTransferred)
                    {
                        if (Log.IsEnabled(LogLevel.Debug))
                        {
                            Log.LogDebug("ZDATA offset mismatch: peer={PeerPos} expected={ExpectedPos} -> ZRPOS",
                                frame.Header.Position, item.BytesTransferred);
                        }
                        if (++posMismatches > _options.MaxRetries)
                        {
                            await FailItemAsync(item, null, ct).ConfigureAwait(false);
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, new InvalidDataException("ZMODEM ZDATA offset mismatch limit exceeded"));
                            await TrySendCancelAsync().ConfigureAwait(false);
                            return false;
                        }
                        await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)item.BytesTransferred), ct: ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    posMismatches = 0;
                    _useCrc32 = frame.Format == ZModemHeaderFormat.Binary32;
                    bool dataOk = await ReceiveDataSubpacketsAsync(session, item, ct).ConfigureAwait(false);
                    if (!dataOk)
                    {
                        return false;
                    }
                    break;

                case ZModemFrameType.ZEOF:
                    if (frame.Header.Position != (uint)item.BytesTransferred)
                    {
                        if (Log.IsEnabled(LogLevel.Debug))
                        {
                            Log.LogDebug("ZEOF length mismatch: peer={PeerPos} received={Received} -> ZRPOS",
                                frame.Header.Position, item.BytesTransferred);
                        }
                        if (++eofMismatches > _options.MaxRetries)
                        {
                            await FailItemAsync(item, null, ct).ConfigureAwait(false);
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(
                                session,
                                new InvalidDataException("ZMODEM ZEOF length does not match received bytes."));
                            await TrySendCancelAsync().ConfigureAwait(false);
                            return false;
                        }
                        await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)item.BytesTransferred), ct: ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    await _sink.CompleteAsync(item, ct).ConfigureAwait(false);
                    item.Status = ZModemState.Completed;
                    _observer?.OnFileCompleted(item);
                    await SendZrinitAsync(ct).ConfigureAwait(false);
                    return true;

                case ZModemFrameType.ZABORT:
                case ZModemFrameType.ZCAN:
                    await FailItemAsync(item, null, ct).ConfigureAwait(false);
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return false;

                default:
                    break;
            }
        }
    }

    private async Task<bool> ReceiveDataSubpacketsAsync(ZModemSession session, ZModemItem item, CancellationToken ct)
    {
        while (true)
        {
            ZModemSubpacketResult sub = await ReadSubpacketAsync(ct).ConfigureAwait(false);
            switch (sub.Status)
            {
                case ZModemSubpacketStatus.Cancelled:
                    await FailItemAsync(item, null, ct).ConfigureAwait(false);
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return false;
                case ZModemSubpacketStatus.EndOfStream:
                    await FailItemAsync(item, null, ct).ConfigureAwait(false);
                    Finish(session);
                    return false;
                case ZModemSubpacketStatus.Timeout:
                case ZModemSubpacketStatus.CrcError:
                    await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZRPOS, (uint)item.BytesTransferred), ct: ct)
                        .ConfigureAwait(false);
                    return true;
            }

            if (sub.Data.Length > 0)
            {
                if (item.BytesTransferred + sub.Data.Length > uint.MaxValue)
                {
                    var overflow = new InvalidDataException("Received bytes exceed the 4 GiB ZMODEM 32-bit offset limit.");
                    await FailItemAsync(item, overflow, ct).ConfigureAwait(false);
                    session.Status = ZModemState.Failed;
                    _observer?.OnSessionFailed(session, overflow);
                    await TrySendCancelAsync().ConfigureAwait(false);
                    return false;
                }
                try
                {
                    await _sink.WriteAsync(item, sub.Data, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await FailItemAsync(item, ex, ct).ConfigureAwait(false);
                    session.Status = ZModemState.Failed;
                    _observer?.OnSessionFailed(session, ex);
                    await TrySendCancelAsync().ConfigureAwait(false);
                    return false;
                }
                item.BytesTransferred += sub.Data.Length;
                _observer?.OnFileProgress(item);
            }

            switch (sub.End)
            {
                case ZModemSubpacketEnd.MoreNoAck:
                    continue;
                case ZModemSubpacketEnd.MoreAck:
                    await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZACK, (uint)item.BytesTransferred), ct: ct)
                        .ConfigureAwait(false);
                    continue;
                case ZModemSubpacketEnd.EndAck:
                    await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZACK, (uint)item.BytesTransferred), ct: ct)
                        .ConfigureAwait(false);
                    return true;
                case ZModemSubpacketEnd.EndNoAck:
                default:
                    return true;
            }
        }
    }

    private async Task SendZrinitAsync(CancellationToken ct)
    {
        byte flags = ZModemCapabilities.CANFDX | ZModemCapabilities.CANOVIO;
        if (_options.PreferCrc32)
        {
            flags |= ZModemCapabilities.CANFC32;
        }
        if (_options.EscapeAllControl)
        {
            flags |= ZModemCapabilities.ESCCTL;
        }
        var header = new ZModemHeader(ZModemFrameType.ZRINIT, 0, 0, 0, flags);
        await SendHeaderAsync(header, ZModemHeaderFormat.Hex, ct).ConfigureAwait(false);
    }

    private async Task<ZModemHeaderResult> ReadHeaderAsync(TimeSpan? budget = null, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget ?? _options.FrameTimeout);
        try
        {
            return await _reader.ReadHeaderAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ZModemReadStatus.Timeout);
        }
    }

    private Task<ZModemSubpacketResult> ReadSubpacketAsync(CancellationToken ct) =>
        ReadSubpacketWithCrcAsync(_useCrc32, _options.FrameTimeout, ct);

    private async Task<ZModemSubpacketResult> ReadSubpacketWithCrcAsync(bool useCrc32, TimeSpan budget, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        try
        {
            return await ZModemSubpacket.ReadAsync(_reader, useCrc32, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ZModemSubpacketStatus.Timeout, []);
        }
    }

    private async Task SendHeaderAsync(ZModemHeader header, ZModemHeaderFormat? format = null, CancellationToken ct = default)
    {
        ZModemHeaderFormat fmt = format ?? ZModemHeaderFormat.Hex;
        byte[] wire = ZModemFrameWriter.Write(header, fmt, _options.EscapeAllControl);
        await _duplex.WriteAsync(wire, ct).ConfigureAwait(false);
        await _duplex.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task ConsumeOverAndOutAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OverAndOutTimeout);
        try
        {
            int seen = 0;
            while (seen < 2)
            {
                int raw = await _reader.ReadRawByteAsync(timeout.Token).ConfigureAwait(false);
                if (raw < 0)
                {
                    return;
                }
                byte b = (byte)raw;
                // lrzsz 的十六进制 ZFIN 以 CR + 0x8A(LF|0x80) 收尾,再跟 "OO";漏掉 0x8A 会把 \x8aOO 吐回终端。
                if (b is 0x0D or 0x0A or ZModemConstants.HighBitLf or ZModemConstants.XON)
                {
                    continue;
                }
                if (b == ZModemConstants.OverAndOut)
                {
                    seen++;
                    continue;
                }
                _reader.Seed([b]);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // 收尾阶段的超时/取消无害。
        }
    }

    private async Task FailItemAsync(ZModemItem item, Exception? error, CancellationToken ct)
    {
        try
        {
            await _sink.FailAsync(item, error, ct).ConfigureAwait(false);
        }
        catch
        {
            // 清理失败不掩盖原始错误。
        }
        item.Status = ZModemState.Failed;
    }

    private async Task TrySendCancelAsync()
    {
        try
        {
            await _duplex.WriteAsync(ZModemConstants.CancelSequence.ToArray(), CancellationToken.None).ConfigureAwait(false);
            await _duplex.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 传输可能已断开。
        }
    }

    private static void Finish(ZModemSession session)
    {
        if (session.Status is ZModemState.Cancelled or ZModemState.Failed)
        {
            return;
        }
        session.Status = ZModemState.Completed;
    }
}
