namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// 将 <see cref="ZModemHeader" /> 序列化为线协议字节。
/// 十六进制帧头用于控制/握手帧(CRC16 大端),二进制帧头用于数据类帧(CRC16 大端 / CRC32 小端),
/// 二进制帧头按需应用 <c>escapeAllControl</c> 全控制字符转义。
/// </summary>
public static class ZModemFrameWriter
{
    private static readonly byte[] HexDigits = "0123456789abcdef"u8.ToArray();

    /// <summary>将帧头序列化为指定编码形态的链路字节。</summary>
    /// <param name="header">要发送的帧头。</param>
    /// <param name="format">帧头编码形态。</param>
    /// <param name="escapeAllControl">二进制帧头是否启用全部控制字符转义(<c>ESCCTL</c>)。</param>
    public static byte[] Write(ZModemHeader header, ZModemHeaderFormat format, bool escapeAllControl = false) =>
        format switch
        {
            ZModemHeaderFormat.Hex => WriteHex(header),
            ZModemHeaderFormat.Binary16 => WriteBinary16(header, escapeAllControl),
            ZModemHeaderFormat.Binary32 => WriteBinary32(header, escapeAllControl),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

    private static byte[] WriteHex(ZModemHeader header)
    {
        Span<byte> core = [(byte)header.Type, header.P0, header.P1, header.P2, header.P3];
        ushort crc = Crc16Xmodem.Compute(core);

        var output = new List<byte>(24)
        {
            ZModemConstants.ZPAD,
            ZModemConstants.ZPAD,
            ZModemConstants.ZDLE,
            ZModemConstants.ZHEX
        };
        foreach (byte b in core)
        {
            AppendHexByte(output, b);
        }
        AppendHexByte(output, (byte)(crc >> 8));
        AppendHexByte(output, (byte)(crc & 0xFF));

        // 十六进制帧头以 CR LF 收尾;除 ZACK/ZFIN 外额外补 XON(0x11) 释放可能的软件流控暂停。
        output.Add(0x0D);
        output.Add(0x0A);
        if (header.Type is not ZModemFrameType.ZACK and not ZModemFrameType.ZFIN)
        {
            output.Add(ZModemConstants.XON);
        }
        return [.. output];
    }

    private static byte[] WriteBinary16(ZModemHeader header, bool escapeAllControl)
    {
        Span<byte> core = [(byte)header.Type, header.P0, header.P1, header.P2, header.P3];
        ushort crc = Crc16Xmodem.Compute(core);

        var output = new List<byte>(24)
        {
            ZModemConstants.ZPAD,
            ZModemConstants.ZDLE,
            ZModemConstants.ZBIN
        };
        byte lastWire = ZModemConstants.ZBIN;
        foreach (byte b in core)
        {
            ZdleCodec.EscapeByte(b, ref lastWire, output, escapeAllControl);
        }
        ZdleCodec.EscapeByte((byte)(crc >> 8), ref lastWire, output, escapeAllControl);
        ZdleCodec.EscapeByte((byte)(crc & 0xFF), ref lastWire, output, escapeAllControl);
        return [.. output];
    }

    private static byte[] WriteBinary32(ZModemHeader header, bool escapeAllControl)
    {
        Span<byte> core = [(byte)header.Type, header.P0, header.P1, header.P2, header.P3];
        uint crc = Crc32ZModem.Compute(core);

        var output = new List<byte>(28)
        {
            ZModemConstants.ZPAD,
            ZModemConstants.ZDLE,
            ZModemConstants.ZBIN32
        };
        byte lastWire = ZModemConstants.ZBIN32;
        foreach (byte b in core)
        {
            ZdleCodec.EscapeByte(b, ref lastWire, output, escapeAllControl);
        }
        // CRC32 小端(低字节在前)。
        ZdleCodec.EscapeByte((byte)(crc & 0xFF), ref lastWire, output, escapeAllControl);
        ZdleCodec.EscapeByte((byte)((crc >> 8) & 0xFF), ref lastWire, output, escapeAllControl);
        ZdleCodec.EscapeByte((byte)((crc >> 16) & 0xFF), ref lastWire, output, escapeAllControl);
        ZdleCodec.EscapeByte((byte)((crc >> 24) & 0xFF), ref lastWire, output, escapeAllControl);
        return [.. output];
    }

    private static void AppendHexByte(List<byte> output, byte value)
    {
        output.Add(HexDigits[(value >> 4) & 0x0F]);
        output.Add(HexDigits[value & 0x0F]);
    }

    /// <summary>解析两位 ASCII 十六进制字符为一个字节。</summary>
    public static bool TryParseHexByte(byte high, byte low, out byte value)
    {
        value = 0;
        if (!TryHexNibble(high, out int hi) || !TryHexNibble(low, out int lo))
        {
            return false;
        }
        value = (byte)((hi << 4) | lo);
        return true;
    }

    private static bool TryHexNibble(byte c, out int nibble)
    {
        char ch = char.ToLowerInvariant((char)c);
        if (ch is >= '0' and <= '9')
        {
            nibble = ch - '0';
            return true;
        }
        if (ch is >= 'a' and <= 'f')
        {
            nibble = 10 + (ch - 'a');
            return true;
        }
        nibble = 0;
        return false;
    }
}
