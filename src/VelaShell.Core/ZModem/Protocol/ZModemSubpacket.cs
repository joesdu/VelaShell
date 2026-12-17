using System.Buffers;

namespace VelaShell.Core.ZModem.Protocol;

/// <summary>数据子包结束后对端应采取的动作(ZCRCE/G/Q/W)。</summary>
public enum ZModemSubpacketEnd
{
    /// <summary>ZCRCE:此帧结束,无需应答。</summary>
    EndNoAck,

    /// <summary>ZCRCG:帧继续,无需应答。</summary>
    MoreNoAck,

    /// <summary>ZCRCQ:帧继续,需回 ZACK。</summary>
    MoreAck,

    /// <summary>ZCRCW:此帧结束,需回 ZACK。</summary>
    EndAck
}

/// <summary>数据子包读取结果的分类。</summary>
public enum ZModemSubpacketStatus
{
    /// <summary>成功读到一个校验通过的数据子包。</summary>
    Ok,

    /// <summary>子包 CRC 校验失败、非法转义或超出长度上限。</summary>
    CrcError,

    /// <summary>读取途中检测到取消序列(连续 5 个 CAN)。</summary>
    Cancelled,

    /// <summary>底层通道结束(EOF)。</summary>
    EndOfStream,

    /// <summary>等待子包字节期间超时。</summary>
    Timeout
}

/// <summary>一次数据子包读取的结果。</summary>
public readonly record struct ZModemSubpacketResult(
    ZModemSubpacketStatus Status,
    byte[] Data,
    ZModemSubpacketEnd End = ZModemSubpacketEnd.EndNoAck);

/// <summary>
/// ZMODEM 数据子包编解码:[转义后载荷…] ZDLE 帧结束符(ZCRCE/G/Q/W) [转义后 CRC]。
/// CRC 覆盖「原始数据字节 + 帧结束符字节」,CRC 字节自身同样参与 ZDLE 转义(含 0x7F/0xFF 的 ZRUB0/ZRUB1)。
/// </summary>
public static class ZModemSubpacket
{
    private const int DrainChunk = 4096;

    private static byte FrameEndByte(ZModemSubpacketEnd end) =>
        end switch
        {
            ZModemSubpacketEnd.EndNoAck => ZModemConstants.ZCRCE,
            ZModemSubpacketEnd.MoreNoAck => ZModemConstants.ZCRCG,
            ZModemSubpacketEnd.MoreAck => ZModemConstants.ZCRCQ,
            ZModemSubpacketEnd.EndAck => ZModemConstants.ZCRCW,
            _ => throw new ArgumentOutOfRangeException(nameof(end))
        };

    private static ZModemSubpacketEnd EndFromToken(ZdleTokenKind kind) =>
        kind switch
        {
            ZdleTokenKind.SubpacketEndNoAck => ZModemSubpacketEnd.EndNoAck,
            ZdleTokenKind.SubpacketMoreNoAck => ZModemSubpacketEnd.MoreNoAck,
            ZdleTokenKind.SubpacketMoreAck => ZModemSubpacketEnd.MoreAck,
            ZdleTokenKind.SubpacketEndAck => ZModemSubpacketEnd.EndAck,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    /// <summary>编码 <paramref name="dataLength" /> 字节载荷所需的最坏情况输出缓冲长度。</summary>
    public static int MaxEncodedLength(int dataLength) => (dataLength * 2) + 16;

    /// <summary>把载荷编码为数据子包并写入调用方缓冲(零分配热路径)。</summary>
    public static int Write(
        ReadOnlySpan<byte> data,
        ZModemSubpacketEnd end,
        bool useCrc32,
        bool escapeAllControl,
        Span<byte> destination)
    {
        if (destination.Length < MaxEncodedLength(data.Length))
        {
            throw new ArgumentException("Destination buffer is too small for the encoded ZMODEM subpacket.", nameof(destination));
        }

        byte frameEnd = FrameEndByte(end);
        int written = 0;
        byte lastWire = 0;

        foreach (byte b in data)
        {
            written += ZdleCodec.EscapeByte(b, ref lastWire, destination[written..], escapeAllControl);
        }

        destination[written++] = ZModemConstants.ZDLE;
        destination[written++] = frameEnd;
        lastWire = frameEnd;

        if (useCrc32)
        {
            uint running = Crc32ZModem.Initial;
            running = Crc32ZModem.UpdateRunning(running, data);
            running = Crc32ZModem.UpdateRunning(running, frameEnd);
            uint crc = running ^ 0xFFFFFFFF;
            written += ZdleCodec.EscapeByte((byte)(crc & 0xFF), ref lastWire, destination[written..], escapeAllControl);
            written += ZdleCodec.EscapeByte((byte)((crc >> 8) & 0xFF), ref lastWire, destination[written..], escapeAllControl);
            written += ZdleCodec.EscapeByte((byte)((crc >> 16) & 0xFF), ref lastWire, destination[written..], escapeAllControl);
            written += ZdleCodec.EscapeByte((byte)((crc >> 24) & 0xFF), ref lastWire, destination[written..], escapeAllControl);
        }
        else
        {
            ushort crc = 0;
            crc = Crc16Xmodem.Update(crc, data);
            crc = Crc16Xmodem.Update(crc, frameEnd);
            written += ZdleCodec.EscapeByte((byte)(crc >> 8), ref lastWire, destination[written..], escapeAllControl);
            written += ZdleCodec.EscapeByte((byte)(crc & 0xFF), ref lastWire, destination[written..], escapeAllControl);
        }
        return written;
    }

    /// <summary>把载荷编码为数据子包并返回新数组。</summary>
    public static byte[] Write(
        ReadOnlySpan<byte> data,
        ZModemSubpacketEnd end,
        bool useCrc32,
        bool escapeAllControl = false)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxEncodedLength(data.Length));
        try
        {
            int written = Write(data, end, useCrc32, escapeAllControl, buffer);
            return buffer.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>从帧读取器增量读取并校验一个数据子包。</summary>
    public static ValueTask<ZModemSubpacketResult> ReadAsync(
        ZModemFrameReader reader,
        bool useCrc32,
        CancellationToken ct = default) =>
        ReadAsync(reader, useCrc32, ZModemOptions.MaxIncomingSubpacketBytes, ct);

    /// <summary>从帧读取器增量读取并校验一个数据子包,可指定最大负载字节上限。</summary>
    public static async ValueTask<ZModemSubpacketResult> ReadAsync(
        ZModemFrameReader reader,
        bool useCrc32,
        int maxPayloadBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        byte[] scratch = ArrayPool<byte>.Shared.Rent(DrainChunk);
        var accumulator = new ArrayBufferWriter<byte>(DrainChunk);
        ushort crc16 = 0;
        uint crc32 = Crc32ZModem.Initial;
        ZModemSubpacketEnd end;
        byte frameEnd;

        try
        {
            while (true)
            {
                int drained = DrainPlainAndAccumulate(reader, scratch, accumulator, useCrc32, ref crc16, ref crc32);
                if (drained > 0)
                {
                    if (accumulator.WrittenCount > maxPayloadBytes)
                    {
                        return new(ZModemSubpacketStatus.CrcError, []);
                    }
                    continue;
                }

                (ZdleToken token, bool eof) = await reader.ReadEscapedByteAsync(ct).ConfigureAwait(false);
                if (eof)
                {
                    return new(ZModemSubpacketStatus.EndOfStream, []);
                }
                if (token.IsData)
                {
                    if (accumulator.WrittenCount >= maxPayloadBytes)
                    {
                        return new(ZModemSubpacketStatus.CrcError, []);
                    }
                    AppendSingleByte(accumulator, token.Value, useCrc32, ref crc16, ref crc32);
                    continue;
                }
                switch (token.Kind)
                {
                    case ZdleTokenKind.SubpacketEndNoAck:
                    case ZdleTokenKind.SubpacketMoreNoAck:
                    case ZdleTokenKind.SubpacketMoreAck:
                    case ZdleTokenKind.SubpacketEndAck:
                        frameEnd = token.Value;
                        end = EndFromToken(token.Kind);
                        break;
                    case ZdleTokenKind.Cancel:
                        return new(ZModemSubpacketStatus.Cancelled, []);
                    default:
                        return new(ZModemSubpacketStatus.CrcError, []);
                }
                break;
            }

            int crcLength = useCrc32 ? 4 : 2;
            (ZModemSubpacketStatus crcStatus, byte[]? crcBytes) =
                await ReadCrcBytesAsync(reader, crcLength, ct).ConfigureAwait(false);
            if (crcStatus != ZModemSubpacketStatus.Ok || crcBytes is null)
            {
                return new(crcStatus, []);
            }

            bool ok;
            if (useCrc32)
            {
                uint expected = (uint)(crcBytes[0] | (crcBytes[1] << 8) | (crcBytes[2] << 16) | (crcBytes[3] << 24));
                uint actual = Crc32ZModem.UpdateRunning(crc32, frameEnd) ^ 0xFFFFFFFF;
                ok = expected == actual;
            }
            else
            {
                ushort expected = (ushort)((crcBytes[0] << 8) | crcBytes[1]);
                ushort actual = Crc16Xmodem.Update(crc16, frameEnd);
                ok = expected == actual;
            }

            return ok
                ? new(ZModemSubpacketStatus.Ok, accumulator.WrittenSpan.ToArray(), end)
                : new(ZModemSubpacketStatus.CrcError, []);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    // 同步辅助方法隔离 Span 操作,确保 runtime-async=on 下不存在 Span 跨 await。
    private static int DrainPlainAndAccumulate(
        ZModemFrameReader reader,
        byte[] scratch,
        ArrayBufferWriter<byte> accumulator,
        bool useCrc32,
        ref ushort crc16,
        ref uint crc32)
    {
        int drained = reader.DrainPlainRun(scratch);
        if (drained <= 0)
        {
            return 0;
        }
        ReadOnlySpan<byte> run = scratch.AsSpan(0, drained);
        accumulator.Write(run);
        if (useCrc32)
        {
            crc32 = Crc32ZModem.UpdateRunning(crc32, run);
        }
        else
        {
            crc16 = Crc16Xmodem.Update(crc16, run);
        }
        return drained;
    }

    private static void AppendSingleByte(
        ArrayBufferWriter<byte> accumulator,
        byte value,
        bool useCrc32,
        ref ushort crc16,
        ref uint crc32)
    {
        accumulator.GetSpan(1)[0] = value;
        accumulator.Advance(1);
        if (useCrc32)
        {
            crc32 = Crc32ZModem.UpdateRunning(crc32, value);
        }
        else
        {
            crc16 = Crc16Xmodem.Update(crc16, value);
        }
    }

    private static async ValueTask<(ZModemSubpacketStatus Status, byte[]? Bytes)> ReadCrcBytesAsync(
        ZModemFrameReader reader,
        int count,
        CancellationToken ct)
    {
        byte[] bytes = new byte[count];
        for (int i = 0; i < count; i++)
        {
            (ZdleToken token, bool eof) = await reader.ReadEscapedByteAsync(ct).ConfigureAwait(false);
            if (eof)
            {
                return (ZModemSubpacketStatus.EndOfStream, null);
            }
            if (token.Kind == ZdleTokenKind.Cancel)
            {
                return (ZModemSubpacketStatus.Cancelled, null);
            }
            // CRC 字节可能本身是 0x7F(ZRUB0) 或 0xFF(ZRUB1),必须用 IsData 判断!
            if (!token.IsData)
            {
                return (ZModemSubpacketStatus.CrcError, null);
            }
            bytes[i] = token.Value;
        }
        return (ZModemSubpacketStatus.Ok, bytes);
    }
}
