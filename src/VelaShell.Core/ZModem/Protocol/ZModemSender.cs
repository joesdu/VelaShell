using System.Buffers;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// ZMODEM 发送方状态机:驱动「本地文件 → 远端 <c>rz</c>」的完整批量发送流程。
/// 支持对端 <c>ZRINIT</c> 窗口流控(<c>ZP0/ZP1</c> + <c>ZCRCQ/ZACK</c>)、半双工回退(<c>ZCRCW</c>)、
/// 全控制字符转义(<c>ESCCTL</c> + <c>ZSINIT</c>)与二进制帧头转义透传。
/// </summary>
public sealed class ZModemSender(
    IZModemDuplex duplex,
    IZModemSource source,
    ZModemOptions? options = null,
    IZModemObserver? observer = null)
{
    private const byte ZCBIN = 0x01;
    private static readonly ILogger Log = AppLog.For("ZModem");
    private static readonly TimeSpan DialogStaleDrainTimeout = TimeSpan.FromMilliseconds(50);

    private readonly IZModemDuplex _duplex = duplex ?? throw new ArgumentNullException(nameof(duplex));
    private readonly IZModemSource _source = source ?? throw new ArgumentNullException(nameof(source));
    private readonly ZModemOptions _options = options ?? ZModemOptions.Default;
    private readonly IZModemObserver? _observer = observer;
    private readonly ZModemFrameReader _reader = new(duplex);

    private bool _useCrc32;
    private bool _escapeAllControl;
    private bool _peerEscapeAllControl;
    private bool _canFullDuplex = true;
    private int _peerBufferSize;

    /// <summary>执行完整的 ZMODEM 上传会话。</summary>
    public async Task<ZModemSession> SendAsync(CancellationToken cancellationToken)
    {
        var session = new ZModemSession { Direction = ZModemDirection.Send };
        _observer?.OnSessionStarted(session);
        session.Status = ZModemState.Transferring;

        try
        {
            if (!await WaitForZrinitAsync(session, cancellationToken).ConfigureAwait(false))
            {
                return session;
            }

            IReadOnlyList<ZModemOutgoingFile> files =
                await _source.GetFilesAsync(cancellationToken).ConfigureAwait(false);

            // 文件选择框可能开了几十秒:期间对端 rz 可能重发了 ZRINIT 或已超时发 CAN 退出。
            ZModemReadStatus postPrompt = await DrainStaleInboundAfterPromptAsync(cancellationToken).ConfigureAwait(false);
            if (postPrompt is ZModemReadStatus.Cancelled or ZModemReadStatus.EndOfStream)
            {
                session.Status = postPrompt == ZModemReadStatus.Cancelled ? ZModemState.Cancelled : ZModemState.Failed;
                _observer?.OnSessionFailed(session, null);
                return session;
            }

            if (files.Count == 0)
            {
                session.Status = ZModemState.Cancelled;
                await FinishSessionAsync(session, cancellationToken).ConfigureAwait(false);
                _observer?.OnSessionFailed(session, null);
                return session;
            }

            // 若本地要求全控转义而对端 ZRINIT 尚未宣告 ESCCTL,发 ZSINIT(TESCCTL) 告知对端。
            if (_escapeAllControl && !_peerEscapeAllControl)
            {
                if (!await SendZsinitAsync(session, cancellationToken).ConfigureAwait(false))
                {
                    return session;
                }
            }

            for (int i = 0; i < files.Count; i++)
            {
                if (!await SendFileAsync(session, files[i], files.Count - i - 1, cancellationToken).ConfigureAwait(false))
                {
                    return session;
                }
            }

            await FinishSessionAsync(session, cancellationToken).ConfigureAwait(false);
            return session;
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
            Log.LogWarning(ex, "ZMODEM send failed");
            session.Status = ZModemState.Failed;
            _observer?.OnSessionFailed(session, ex);
            await TrySendCancelAsync().ConfigureAwait(false);
            return session;
        }
        finally
        {
            if (Log.IsEnabled(LogLevel.Debug))
            {
                Log.LogDebug("Sender end status={Status} crc32={Crc32} escctl={EscCtl} fdx={Fdx} peerBuf={PeerBuf}",
                    session.Status, _useCrc32, _escapeAllControl, _canFullDuplex, _peerBufferSize);
            }
            _duplex.Unread(_reader.DrainBuffered());
        }
    }

    private async Task<bool> WaitForZrinitAsync(ZModemSession session, CancellationToken ct)
    {
        int retries = 0;
        while (true)
        {
            ZModemHeaderResult frame = await ReadHeaderAsync(_options.HandshakeTimeout, ct).ConfigureAwait(false);
            switch (frame.Status)
            {
                case ZModemReadStatus.Cancelled:
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return false;
                case ZModemReadStatus.EndOfStream:
                    session.Status = ZModemState.Failed;
                    _observer?.OnSessionFailed(session, null);
                    return false;
                case ZModemReadStatus.Timeout:
                case ZModemReadStatus.CrcError:
                    if (++retries > _options.HandshakeRetries)
                    {
                        session.Status = ZModemState.Failed;
                        _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM ZRINIT handshake timed out"));
                        await TrySendCancelAsync().ConfigureAwait(false);
                        return false;
                    }
                    await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZRQINIT), ct: ct).ConfigureAwait(false);
                    continue;
            }

            if (frame.Header.Type == ZModemFrameType.ZRINIT)
            {
                ApplyPeerCapabilities(frame.Header);
                return true;
            }

            if (frame.Header.Type is ZModemFrameType.ZABORT or ZModemFrameType.ZCAN)
            {
                session.Status = ZModemState.Cancelled;
                _observer?.OnSessionFailed(session, null);
                return false;
            }

            if (++retries > _options.MaxRetries)
            {
                session.Status = ZModemState.Failed;
                _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM peer never sent ZRINIT"));
                await TrySendCancelAsync().ConfigureAwait(false);
                return false;
            }
        }
    }

    private void ApplyPeerCapabilities(ZModemHeader zrinit)
    {
        byte flags = zrinit.P3;
        _useCrc32 = _options.PreferCrc32 && (flags & ZModemCapabilities.CANFC32) != 0;
        _peerEscapeAllControl = (flags & ZModemCapabilities.ESCCTL) != 0;
        _escapeAllControl = _options.EscapeAllControl || _peerEscapeAllControl;
        _canFullDuplex = (flags & ZModemCapabilities.CANFDX) != 0;
        _peerBufferSize = zrinit.ReceiveBufferSize;
    }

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
            if (stale.Header.Type == ZModemFrameType.ZRINIT)
            {
                ApplyPeerCapabilities(stale.Header);
            }
        }
        return ZModemReadStatus.Header;
    }

    private async Task<bool> SendZsinitAsync(ZModemSession session, CancellationToken ct)
    {
        int retries = 0;
        while (true)
        {
            var header = new ZModemHeader(ZModemFrameType.ZSINIT, 0, 0, 0, ZModemCapabilities.TESCCTL);
            await SendHeaderAsync(header, DataHeaderFormat, ct).ConfigureAwait(false);

            // 空 Attn 串(单 NUL 字节),以 ZCRCW 收尾并等 ZACK。
            byte[] attn = ZModemSubpacket.Write([0], ZModemSubpacketEnd.EndAck, _useCrc32, _escapeAllControl);
            await _duplex.WriteAsync(attn, ct).ConfigureAwait(false);
            await _duplex.FlushAsync(ct).ConfigureAwait(false);

            ZModemHeaderResult reply = await ReadHeaderAsync(_options.HandshakeTimeout, ct).ConfigureAwait(false);
            if (reply.Status == ZModemReadStatus.Header && reply.Header.Type == ZModemFrameType.ZACK)
            {
                return true;
            }
            if (reply.Status == ZModemReadStatus.Cancelled
                || (reply.Status == ZModemReadStatus.Header && reply.Header.Type is ZModemFrameType.ZABORT or ZModemFrameType.ZCAN))
            {
                session.Status = ZModemState.Cancelled;
                _observer?.OnSessionFailed(session, null);
                return false;
            }
            if (reply.Status == ZModemReadStatus.EndOfStream)
            {
                session.Status = ZModemState.Failed;
                _observer?.OnSessionFailed(session, null);
                return false;
            }
            if (++retries > _options.HandshakeRetries)
            {
                // 部分极简实现不回 ZSINIT 的 ZACK:继续进入 ZFILE 仍比卡死好。
                return true;
            }
        }
    }

    private async Task<bool> SendFileAsync(
        ZModemSession session,
        ZModemOutgoingFile file,
        int filesRemaining,
        CancellationToken ct)
    {
        var item = new ZModemItem
        {
            FileName = file.RemoteName,
            Size = file.Size,
            LocalPath = file.LocalPath
        };
        session.AddItem(item);

        if (file.Size > uint.MaxValue)
        {
            item.Status = ZModemState.Failed;
            item.ErrorMessage = "File exceeds the 4 GiB ZMODEM 32-bit offset limit.";
            _observer?.OnFileSkipped(item);
            return true;
        }

        Stream stream;
        try
        {
            stream = await _source.OpenReadAsync(file, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            item.Status = ZModemState.Failed;
            item.ErrorMessage = ex.Message;
            _observer?.OnFileSkipped(item);
            return true;
        }

        await using (stream.ConfigureAwait(false))
        {
            int retries = 0;
            while (true)
            {
                await SendZfileAsync(file, filesRemaining, ct).ConfigureAwait(false);

                ZModemHeaderResult frame = await ReadHeaderAsync(ct: ct).ConfigureAwait(false);
                switch (frame.Status)
                {
                    case ZModemReadStatus.Cancelled:
                        item.Status = ZModemState.Cancelled;
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return false;
                    case ZModemReadStatus.EndOfStream:
                        item.Status = ZModemState.Failed;
                        session.Status = ZModemState.Failed;
                        _observer?.OnSessionFailed(session, null);
                        return false;
                    case ZModemReadStatus.Timeout:
                    case ZModemReadStatus.CrcError:
                        if (++retries > _options.MaxRetries)
                        {
                            item.Status = ZModemState.Failed;
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM ZFILE was never acknowledged"));
                            await TrySendCancelAsync().ConfigureAwait(false);
                            return false;
                        }
                        continue;
                }

                switch (frame.Header.Type)
                {
                    case ZModemFrameType.ZSKIP:
                        item.Status = ZModemState.Skipped;
                        _observer?.OnFileSkipped(item);
                        return true;

                    case ZModemFrameType.ZRPOS:
                        item.Status = ZModemState.Transferring;
                        _observer?.OnFileStarted(item);
                        return await SendFileDataAsync(session, item, stream, frame.Header.Position, ct)
                            .ConfigureAwait(false);

                    case ZModemFrameType.ZRINIT:
                        if (++retries > _options.MaxRetries)
                        {
                            item.Status = ZModemState.Failed;
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, null);
                            return false;
                        }
                        continue;

                    case ZModemFrameType.ZFIN:
                    case ZModemFrameType.ZABORT:
                    case ZModemFrameType.ZCAN:
                        item.Status = ZModemState.Cancelled;
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return false;

                    default:
                        if (++retries > _options.MaxRetries)
                        {
                            item.Status = ZModemState.Failed;
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, null);
                            return false;
                        }
                        continue;
                }
            }
        }
    }

    private async Task<bool> SendFileDataAsync(
        ZModemSession session,
        ZModemItem item,
        Stream stream,
        uint startOffset,
        CancellationToken ct)
    {
        int retries = 0;
        long offset = startOffset;
        long lastRewind = -1;

        // 遵守对端 ZRINIT 窗口上限:若对端声明了有限缓冲(如 1024/2048),子包不得超过它。
        int payloadSize = _options.SubpacketSize;
        if (_peerBufferSize > 0)
        {
            payloadSize = Math.Min(payloadSize, Math.Max(64, _peerBufferSize));
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(payloadSize);
        byte[] wire = ArrayPool<byte>.Shared.Rent(ZModemSubpacket.MaxEncodedLength(payloadSize));
        try
        {
            while (true)
            {
                if (!TrySeek(stream, offset, item))
                {
                    _observer?.OnFileSkipped(item);
                    return false;
                }
                await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZDATA, (uint)offset), DataHeaderFormat, ct)
                    .ConfigureAwait(false);

                long pos = offset;
                int unackedBytes = 0;
                bool restartFrame = false;
                bool endOfFile = false;

                while (!restartFrame && !endOfFile)
                {
                    int read;
                    try
                    {
                        read = await stream
                            .ReadAtLeastAsync(buffer.AsMemory(0, payloadSize), payloadSize, throwOnEndOfStream: false, ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Status = ZModemState.Failed;
                        item.ErrorMessage = ex.Message;
                        _observer?.OnFileSkipped(item);
                        return false;
                    }

                    bool last = read < payloadSize;
                    bool needFrameBreakAck = !last && !_canFullDuplex;
                    bool needWindowAck = !last && _canFullDuplex && _peerBufferSize > 0 && unackedBytes + read >= _peerBufferSize;

                    ZModemSubpacketEnd end = last
                        ? ZModemSubpacketEnd.EndNoAck
                        : needFrameBreakAck
                            ? ZModemSubpacketEnd.EndAck
                            : needWindowAck
                                ? ZModemSubpacketEnd.MoreAck
                                : ZModemSubpacketEnd.MoreNoAck;

                    int encoded = EncodeSubpacket(buffer, read, end, _useCrc32, _escapeAllControl, wire);
                    await _duplex.WriteAsync(wire.AsMemory(0, encoded), ct).ConfigureAwait(false);
                    pos += read;
                    unackedBytes += read;
                    item.BytesTransferred = pos;
                    _observer?.OnFileProgress(item);

                    if (last)
                    {
                        endOfFile = true;
                        break;
                    }

                    if (needFrameBreakAck || needWindowAck)
                    {
                        await _duplex.FlushAsync(ct).ConfigureAwait(false);
                        (AckOutcome outcome, uint rewindPos) =
                            await WaitForSubpacketAckAsync(session, item, pos, ct).ConfigureAwait(false);
                        switch (outcome)
                        {
                            case AckOutcome.Acked:
                                unackedBytes = 0;
                                if (needFrameBreakAck)
                                {
                                    // ZCRCW 结束了当前 ZDATA 帧:从新 pos 开启下一个 ZDATA。
                                    offset = pos;
                                    restartFrame = true;
                                }
                                continue;
                            case AckOutcome.Rewind:
                                if (!NoteRewind(rewindPos, ref lastRewind, ref retries))
                                {
                                    return FailSession(session, item);
                                }
                                offset = rewindPos;
                                item.BytesTransferred = offset;
                                restartFrame = true;
                                continue;
                            case AckOutcome.SkipFile:
                                return true;
                            case AckOutcome.AbortSession:
                                return false;
                        }
                    }

                    if (!_duplex.HasPendingInbound)
                    {
                        continue;
                    }
                    ZModemHeaderResult interject =
                        await ReadHeaderAsync(_options.StreamInterjectTimeout, ct).ConfigureAwait(false);
                    switch (interject.Status)
                    {
                        case ZModemReadStatus.Cancelled:
                            item.Status = ZModemState.Cancelled;
                            session.Status = ZModemState.Cancelled;
                            _observer?.OnSessionFailed(session, null);
                            return false;
                        case ZModemReadStatus.EndOfStream:
                            return FailSession(session, item);
                        case ZModemReadStatus.Timeout:
                        case ZModemReadStatus.CrcError:
                            continue;
                    }

                    switch (interject.Header.Type)
                    {
                        case ZModemFrameType.ZRPOS:
                            if (!NoteRewind(interject.Header.Position, ref lastRewind, ref retries))
                            {
                                return FailSession(session, item);
                            }
                            offset = interject.Header.Position;
                            item.BytesTransferred = offset;
                            restartFrame = true;
                            break;

                        case ZModemFrameType.ZSKIP:
                            item.Status = ZModemState.Skipped;
                            _observer?.OnFileSkipped(item);
                            return true;

                        case ZModemFrameType.ZFIN:
                        case ZModemFrameType.ZABORT:
                        case ZModemFrameType.ZCAN:
                            item.Status = ZModemState.Cancelled;
                            session.Status = ZModemState.Cancelled;
                            _observer?.OnSessionFailed(session, null);
                            return false;

                        default:
                            break;
                    }
                }

                if (restartFrame)
                {
                    continue;
                }

                await _duplex.FlushAsync(ct).ConfigureAwait(false);
                await SendHeaderAsync(ZModemHeader.WithPosition(ZModemFrameType.ZEOF, (uint)pos), DataHeaderFormat, ct)
                    .ConfigureAwait(false);

                ZModemHeaderResult frame = await ReadHeaderAsync(ct: ct).ConfigureAwait(false);
                switch (frame.Status)
                {
                    case ZModemReadStatus.Cancelled:
                        item.Status = ZModemState.Cancelled;
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return false;
                    case ZModemReadStatus.EndOfStream:
                        return FailSession(session, item);
                    case ZModemReadStatus.Timeout:
                    case ZModemReadStatus.CrcError:
                        if (++retries > _options.MaxRetries)
                        {
                            item.Status = ZModemState.Failed;
                            session.Status = ZModemState.Failed;
                            _observer?.OnSessionFailed(session, new TimeoutException("ZMODEM ZEOF was never acknowledged"));
                            await TrySendCancelAsync().ConfigureAwait(false);
                            return false;
                        }
                        continue;
                }

                switch (frame.Header.Type)
                {
                    case ZModemFrameType.ZRINIT:
                        item.Status = ZModemState.Completed;
                        _observer?.OnFileCompleted(item);
                        return true;

                    case ZModemFrameType.ZRPOS:
                        if (!NoteRewind(frame.Header.Position, ref lastRewind, ref retries))
                        {
                            return FailSession(session, item);
                        }
                        offset = frame.Header.Position;
                        item.BytesTransferred = offset;
                        continue;

                    case ZModemFrameType.ZSKIP:
                        item.Status = ZModemState.Skipped;
                        _observer?.OnFileSkipped(item);
                        return true;

                    case ZModemFrameType.ZFIN:
                    case ZModemFrameType.ZABORT:
                    case ZModemFrameType.ZCAN:
                        item.Status = ZModemState.Cancelled;
                        session.Status = ZModemState.Cancelled;
                        _observer?.OnSessionFailed(session, null);
                        return false;

                    default:
                        if (++retries > _options.MaxRetries)
                        {
                            return FailSession(session, item);
                        }
                        continue;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(wire);
        }
    }

    private enum AckOutcome
    {
        Acked,
        Rewind,
        SkipFile,
        AbortSession
    }

    private async Task<(AckOutcome Outcome, uint RewindPos)> WaitForSubpacketAckAsync(
        ZModemSession session,
        ZModemItem item,
        long expectedPos,
        CancellationToken ct)
    {
        while (true)
        {
            ZModemHeaderResult reply = await ReadHeaderAsync(ct: ct).ConfigureAwait(false);
            switch (reply.Status)
            {
                case ZModemReadStatus.Cancelled:
                    item.Status = ZModemState.Cancelled;
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return (AckOutcome.AbortSession, 0);
                case ZModemReadStatus.EndOfStream:
                    FailSession(session, item);
                    return (AckOutcome.AbortSession, 0);
                case ZModemReadStatus.Timeout:
                case ZModemReadStatus.CrcError:
                    return (AckOutcome.Rewind, (uint)Math.Max(0, expectedPos - _options.SubpacketSize));
            }

            switch (reply.Header.Type)
            {
                case ZModemFrameType.ZACK:
                    if (reply.Header.Position == (uint)expectedPos || reply.Header.Position == 0)
                    {
                        return (AckOutcome.Acked, 0);
                    }
                    // 过时 ZACK:继续等当前位置的 ZACK。
                    continue;
                case ZModemFrameType.ZRPOS:
                    return (AckOutcome.Rewind, reply.Header.Position);
                case ZModemFrameType.ZSKIP:
                    item.Status = ZModemState.Skipped;
                    _observer?.OnFileSkipped(item);
                    return (AckOutcome.SkipFile, 0);
                case ZModemFrameType.ZFIN:
                case ZModemFrameType.ZABORT:
                case ZModemFrameType.ZCAN:
                    item.Status = ZModemState.Cancelled;
                    session.Status = ZModemState.Cancelled;
                    _observer?.OnSessionFailed(session, null);
                    return (AckOutcome.AbortSession, 0);
                default:
                    continue;
            }
        }
    }

    private bool FailSession(ZModemSession session, ZModemItem item)
    {
        item.Status = ZModemState.Failed;
        session.Status = ZModemState.Failed;
        _observer?.OnSessionFailed(session, null);
        return false;
    }

    private static int EncodeSubpacket(
        byte[] buffer,
        int read,
        ZModemSubpacketEnd end,
        bool useCrc32,
        bool escapeAllControl,
        byte[] wire) =>
        ZModemSubpacket.Write(buffer.AsSpan(0, read), end, useCrc32, escapeAllControl, wire);

    private bool NoteRewind(uint position, ref long lastRewind, ref int retries)
    {
        if (position > lastRewind)
        {
            retries = 0;
        }
        lastRewind = position;
        return ++retries <= _options.MaxRetries;
    }

    private static bool TrySeek(Stream stream, long offset, ZModemItem item)
    {
        if (stream.CanSeek)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            return true;
        }
        if (offset == 0)
        {
            return true;
        }
        item.Status = ZModemState.Failed;
        item.ErrorMessage = "Stream is not seekable; cannot satisfy ZRPOS.";
        return false;
    }

    private async Task SendZfileAsync(ZModemOutgoingFile file, int filesRemaining, CancellationToken ct)
    {
        await SendHeaderAsync(new(ZModemFrameType.ZFILE, 0, 0, 0, ZCBIN), DataHeaderFormat, ct).ConfigureAwait(false);

        byte[] info = ZModemFileInfoCodec.Encode(
            file.RemoteName,
            file.Size,
            file.ModifiedUtc,
            filesRemaining,
            file.Size,
            _options.FileNameEncoding);

        byte[] wire = ZModemSubpacket.Write(info, ZModemSubpacketEnd.EndAck, _useCrc32, _escapeAllControl);
        await _duplex.WriteAsync(wire, ct).ConfigureAwait(false);
        await _duplex.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task FinishSessionAsync(ZModemSession session, CancellationToken ct)
    {
        bool peerAcknowledged = false;
        await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZFIN), ct: ct).ConfigureAwait(false);

        DateTimeOffset deadline = DateTimeOffset.UtcNow + _options.PostCancelDrainMax;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ZModemHeaderResult frame = await ReadHeaderAsync(_options.PostCancelDrainIdle, ct).ConfigureAwait(false);
            if (frame.Status == ZModemReadStatus.Header && frame.Header.Type == ZModemFrameType.ZFIN)
            {
                peerAcknowledged = true;
                try
                {
                    await _duplex.WriteAsync("OO"u8.ToArray(), ct).ConfigureAwait(false);
                    await _duplex.FlushAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // "OO" 尽力而为。
                }
                break;
            }
            if (frame.Status == ZModemReadStatus.EndOfStream)
            {
                peerAcknowledged = true;
                break;
            }
            if (frame.Status == ZModemReadStatus.Timeout)
            {
                await SendHeaderAsync(ZModemHeader.Empty(ZModemFrameType.ZFIN), ct: ct).ConfigureAwait(false);
            }
        }

        if (!peerAcknowledged)
        {
            await TrySendCancelAsync().ConfigureAwait(false);
        }

        if (session.Status is not (ZModemState.Cancelled or ZModemState.Failed))
        {
            session.Status = ZModemState.Completed;
            _observer?.OnSessionCompleted(session);
        }
    }

    private ZModemHeaderFormat DataHeaderFormat =>
        _useCrc32 ? ZModemHeaderFormat.Binary32 : ZModemHeaderFormat.Binary16;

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

    private async Task SendHeaderAsync(ZModemHeader header, ZModemHeaderFormat? format = null, CancellationToken ct = default)
    {
        byte[] wire = ZModemFrameWriter.Write(header, format ?? ZModemHeaderFormat.Hex, _escapeAllControl);
        await _duplex.WriteAsync(wire, ct).ConfigureAwait(false);
        await _duplex.FlushAsync(ct).ConfigureAwait(false);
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
            // 尽力而为。
        }
    }
}
