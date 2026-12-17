using System.Buffers;

namespace VelaShell.Core.ZModem.Protocol;

/// <summary>帧头读取结果的分类。</summary>
public enum ZModemReadStatus
{
    /// <summary>成功读到一个校验通过的帧头。</summary>
    Header,

    /// <summary>检测到取消序列(连续 5 个 CAN),应中止会话。</summary>
    Cancelled,

    /// <summary>底层通道结束(EOF),无更多数据。</summary>
    EndOfStream,

    /// <summary>帧头格式或 CRC 校验失败。</summary>
    CrcError,

    /// <summary>等待帧头期间超时。</summary>
    Timeout
}

/// <summary>一次帧头读取的结果。</summary>
public readonly record struct ZModemHeaderResult(
    ZModemReadStatus Status,
    ZModemHeader Header = default,
    ZModemHeaderFormat Format = ZModemHeaderFormat.Binary16);

/// <summary>
/// 增量式 ZMODEM 帧读取器:从 <see cref="IZModemDuplex" /> 拉取字节并缓冲,
/// 提供 ZDLE 感知的原语:
/// <list type="bullet">
///   <item>解码数据流时按规范忽略未转义的软件流控字节(<c>0x11/0x13/0x91/0x93</c>);</item>
///   <item>二进制帧头接受 <c>ZRUB0</c>(0x7F) 与 <c>ZRUB1</c>(0xFF);</item>
///   <item>帧头扫描要求 <c>ZPAD</c> 前导,同时在任意位置识别连续 5 个 <c>CAN</c> 取消序列。</item>
/// </list>
/// </summary>
public sealed class ZModemFrameReader(IZModemDuplex duplex)
{
    private static readonly SearchValues<byte> PlainRunStopBytes =
        SearchValues.Create([ZModemConstants.ZDLE, ZModemConstants.XON, ZModemConstants.XOFF, 0x91, 0x93]);

    private readonly IZModemDuplex _duplex = duplex ?? throw new ArgumentNullException(nameof(duplex));
    private byte[] _buffer = [];
    private int _pos;
    private bool _eof;

    /// <summary>把一段字节预置到内部缓冲区最前(用于退回多读的尾字节或预置引导字节)。</summary>
    public void Seed(ReadOnlySpan<byte> seed)
    {
        if (seed.IsEmpty)
        {
            return;
        }
        int remaining = _buffer.Length - _pos;
        byte[] merged = new byte[remaining + seed.Length];
        seed.CopyTo(merged);
        Array.Copy(_buffer, _pos, merged, seed.Length, remaining);
        _buffer = merged;
        _pos = 0;
    }

    /// <summary>
    /// 从已缓冲数据中批量搬走连续的普通数据字节(不含 ZDLE 及线上裸 XON/XOFF),
    /// 返回搬走的字节数;0 表示缓冲空或下一字节需走逐字节反转义路径。
    /// </summary>
    public int DrainPlainRun(Span<byte> destination)
    {
        if (destination.IsEmpty || _pos >= _buffer.Length)
        {
            return 0;
        }
        ReadOnlySpan<byte> available = _buffer.AsSpan(_pos, Math.Min(destination.Length, _buffer.Length - _pos));
        int stop = available.IndexOfAny(PlainRunStopBytes);
        int take = stop < 0 ? available.Length : stop;
        if (take == 0)
        {
            return 0;
        }
        available[..take].CopyTo(destination);
        _pos += take;
        return take;
    }

    /// <summary>取走并清空当前缓冲里尚未消费的字节(用于会话结束时交还给终端)。</summary>
    public ReadOnlyMemory<byte> DrainBuffered()
    {
        if (_pos >= _buffer.Length)
        {
            return ReadOnlyMemory<byte>.Empty;
        }
        byte[] rest = _buffer.AsSpan(_pos).ToArray();
        _pos = _buffer.Length;
        return rest;
    }

    /// <summary>直接读取下一个原始字节(不做 ZDLE 或 XON/XOFF 过滤);EOF 返回 <c>-1</c>。</summary>
    public async ValueTask<int> ReadRawByteAsync(CancellationToken ct)
    {
        while (_pos >= _buffer.Length)
        {
            if (_eof)
            {
                return -1;
            }
            ReadOnlyMemory<byte> chunk = await _duplex.ReadAsync(ct).ConfigureAwait(false);
            if (chunk.IsEmpty)
            {
                _eof = true;
                return -1;
            }
            _buffer = chunk.ToArray();
            _pos = 0;
        }
        return _buffer[_pos++];
    }

    /// <summary>
    /// 读取下一个经 ZDLE 解码的字节标记(对齐 lrzsz <c>zdlread</c>):
    /// 静默跳过未转义的裸 XON/XOFF(0x11/0x13/0x91/0x93),并在遇到连续 5 个 CAN 时返回 <see cref="ZdleTokenKind.Cancel" />。
    /// </summary>
    public async ValueTask<(ZdleToken Token, bool EndOfStream)> ReadEscapedByteAsync(CancellationToken ct)
    {
        while (true)
        {
            int raw = await ReadRawByteAsync(ct).ConfigureAwait(false);
            if (raw < 0)
            {
                return (new ZdleToken(ZdleTokenKind.Invalid, 0), true);
            }
            byte b = (byte)raw;
            if (ZdleCodec.IsIgnoredWireFlowControl(b))
            {
                continue;
            }
            if (b != ZModemConstants.ZDLE)
            {
                return (new ZdleToken(ZdleTokenKind.DataByte, b), false);
            }

            // 读到 ZDLE(0x18):跳过夹杂的裸 XON/XOFF,检查后续字节。
            int canCount = 1;
            while (true)
            {
                int next = await ReadRawByteAsync(ct).ConfigureAwait(false);
                if (next < 0)
                {
                    return (new ZdleToken(ZdleTokenKind.Invalid, 0), true);
                }
                byte following = (byte)next;
                if (ZdleCodec.IsIgnoredWireFlowControl(following))
                {
                    continue;
                }
                if (following == ZModemConstants.CAN)
                {
                    if (++canCount >= 5)
                    {
                        return (new ZdleToken(ZdleTokenKind.Cancel, following), false);
                    }
                    continue;
                }
                if (canCount > 1)
                {
                    // 出现 2–4 个 CAN 但未凑够 5 个即断开:非合法数据也非取消,按非法转义触发重传。
                    return (new ZdleToken(ZdleTokenKind.Invalid, following), false);
                }
                return (ZdleCodec.ClassifyEscaped(following), false);
            }
        }
    }

    /// <summary>
    /// 扫描并读取下一个帧头:跳过帧前噪声,要求至少一个 <c>ZPAD</c> 后紧跟 <c>ZDLE</c> + 格式字节,
    /// 并在任意位置识别连续 5 个 <c>CAN</c> 中止序列。
    /// </summary>
    public async ValueTask<ZModemHeaderResult> ReadHeaderAsync(CancellationToken ct)
    {
        int can = 0;
        bool seenZpad = false;
        while (true)
        {
            int raw = await ReadRawByteAsync(ct).ConfigureAwait(false);
            if (raw < 0)
            {
                return new(ZModemReadStatus.EndOfStream);
            }
            byte b = (byte)raw;
            if (ZdleCodec.IsIgnoredWireFlowControl(b))
            {
                continue;
            }
            if (b == ZModemConstants.ZPAD)
            {
                seenZpad = true;
                can = 0;
                continue;
            }
            if (b != ZModemConstants.ZDLE)
            {
                seenZpad = false;
                can = 0;
                continue;
            }

            // 命中 0x18(ZDLE 或 CAN):累计取消计数。
            if (++can >= 5)
            {
                return new(ZModemReadStatus.Cancelled);
            }
            if (!seenZpad)
            {
                // 前面没有 ZPAD:只可能是在走取消序列,绝不把它当帧头入口。
                continue;
            }

            // 已见过 ZPAD 且读到 ZDLE:窥视格式字节(忽略夹杂的裸流控字节)。
            int kindRaw;
            do
            {
                kindRaw = await ReadRawByteAsync(ct).ConfigureAwait(false);
                if (kindRaw < 0)
                {
                    return new(ZModemReadStatus.EndOfStream);
                }
            } while (ZdleCodec.IsIgnoredWireFlowControl((byte)kindRaw));

            switch ((byte)kindRaw)
            {
                case ZModemConstants.ZHEX:
                    return await ReadHexHeaderAsync(ct).ConfigureAwait(false);
                case ZModemConstants.ZBIN:
                    return await ReadBinaryHeaderAsync(ZModemHeaderFormat.Binary16, ct).ConfigureAwait(false);
                case ZModemConstants.ZBIN32:
                    return await ReadBinaryHeaderAsync(ZModemHeaderFormat.Binary32, ct).ConfigureAwait(false);
                case ZModemConstants.CAN:
                    seenZpad = false;
                    if (++can >= 5)
                    {
                        return new(ZModemReadStatus.Cancelled);
                    }
                    continue;
                case ZModemConstants.ZPAD:
                    seenZpad = true;
                    can = 0;
                    continue;
                default:
                    seenZpad = false;
                    can = 0;
                    continue;
            }
        }
    }

    private async ValueTask<ZModemHeaderResult> ReadHexHeaderAsync(CancellationToken ct)
    {
        byte[] raw = new byte[7];
        for (int i = 0; i < 7; i++)
        {
            int hi = await ReadNextHexCharAsync(ct).ConfigureAwait(false);
            int lo = await ReadNextHexCharAsync(ct).ConfigureAwait(false);
            if (hi < 0 || lo < 0)
            {
                return new(ZModemReadStatus.EndOfStream);
            }
            if (!ZModemFrameWriter.TryParseHexByte((byte)hi, (byte)lo, out byte value))
            {
                return new(ZModemReadStatus.CrcError);
            }
            raw[i] = value;
        }

        ushort expected = (ushort)((raw[5] << 8) | raw[6]);
        ushort actual = ComputeHeaderCrc16(raw);
        if (expected != actual)
        {
            return new(ZModemReadStatus.CrcError);
        }
        return new(
            ZModemReadStatus.Header,
            new((ZModemFrameType)raw[0], raw[1], raw[2], raw[3], raw[4]),
            ZModemHeaderFormat.Hex);
    }

    private async ValueTask<int> ReadNextHexCharAsync(CancellationToken ct)
    {
        while (true)
        {
            int b = await ReadRawByteAsync(ct).ConfigureAwait(false);
            if (b < 0)
            {
                return -1;
            }
            if (ZdleCodec.IsIgnoredWireFlowControl((byte)b))
            {
                continue;
            }
            return b;
        }
    }

    private async ValueTask<ZModemHeaderResult> ReadBinaryHeaderAsync(ZModemHeaderFormat format, CancellationToken ct)
    {
        int crcLen = format == ZModemHeaderFormat.Binary32 ? 4 : 2;
        int total = 5 + crcLen;
        byte[] raw = new byte[9];
        for (int i = 0; i < total; i++)
        {
            (ZdleToken token, bool eof) = await ReadEscapedByteAsync(ct).ConfigureAwait(false);
            if (eof)
            {
                return new(ZModemReadStatus.EndOfStream);
            }
            if (token.Kind == ZdleTokenKind.Cancel)
            {
                return new(ZModemReadStatus.Cancelled);
            }
            // 必须用 IsData(同时接受 DataByte、ZRUB0 0x7F、ZRUB1 0xFF)。
            if (!token.IsData)
            {
                return new(ZModemReadStatus.CrcError);
            }
            raw[i] = token.Value;
        }

        if (format == ZModemHeaderFormat.Binary32)
        {
            uint expected = (uint)(raw[5] | (raw[6] << 8) | (raw[7] << 16) | (raw[8] << 24));
            if (ComputeHeaderCrc32(raw) != expected)
            {
                return new(ZModemReadStatus.CrcError);
            }
        }
        else
        {
            ushort expected = (ushort)((raw[5] << 8) | raw[6]);
            if (ComputeHeaderCrc16(raw) != expected)
            {
                return new(ZModemReadStatus.CrcError);
            }
        }
        return new(
            ZModemReadStatus.Header,
            new((ZModemFrameType)raw[0], raw[1], raw[2], raw[3], raw[4]),
            format);
    }

    // 拆成同步辅助方法,彻底杜绝 async 状态机内出现任何 Span 局部量。
    private static ushort ComputeHeaderCrc16(byte[] raw) => Crc16Xmodem.Compute(raw.AsSpan(0, 5));

    private static uint ComputeHeaderCrc32(byte[] raw) => Crc32ZModem.Compute(raw.AsSpan(0, 5));
}
