namespace VelaShell.Core.ZModem.Protocol;

/// <summary>ZDLE(0x18)转义序列中,紧跟 ZDLE 的字节所代表的语义。</summary>
public enum ZdleTokenKind
{
    /// <summary>普通数据字节(未转义或 <c>following ^ 0x40</c>)。</summary>
    DataByte,

    /// <summary>被转义的 0x7F(ZRUB0,<c>'l'</c>)。</summary>
    Rub0,

    /// <summary>被转义的 0xFF(ZRUB1,<c>'m'</c>)。</summary>
    Rub1,

    /// <summary>子包结束、帧结束、无需应答(ZCRCE)。</summary>
    SubpacketEndNoAck,

    /// <summary>子包继续、无需应答(ZCRCG)。</summary>
    SubpacketMoreNoAck,

    /// <summary>子包继续、需要应答(ZCRCQ)。</summary>
    SubpacketMoreAck,

    /// <summary>子包结束、需要应答(ZCRCW)。</summary>
    SubpacketEndAck,

    /// <summary>收到连续取消序列(5 个 CAN)。</summary>
    Cancel,

    /// <summary>非法转义字节。</summary>
    Invalid
}

/// <summary>一次 ZDLE 解码得到的标记与字节值。</summary>
public readonly record struct ZdleToken(ZdleTokenKind Kind, byte Value)
{
    /// <summary>
    /// 该标记是否为有效数据字节(含普通数据、<c>ZRUB0</c> 0x7F 与 <c>ZRUB1</c> 0xFF)。
    /// 二进制帧头、子包载荷与 CRC 字节均须使用本判定,不能只认 <see cref="ZdleTokenKind.DataByte" />。
    /// </summary>
    public bool IsData => Kind is ZdleTokenKind.DataByte or ZdleTokenKind.Rub0 or ZdleTokenKind.Rub1;
}

/// <summary>
/// ZMODEM 的 ZDLE(0x18) 编解码(对齐 Chuck Forsberg 规范与 lrzsz <c>zsendline</c>/<c>zdlread</c>):
/// <list type="bullet">
///   <item>常规模式必转义:ZDLE(0x18)、DLE(0x10)、XON(0x11)、XOFF(0x13)、0x90/0x91/0x93,以及 <c>@</c>(0x40/0xC0) 后的 CR(0x0D/0x8D);</item>
///   <item><c>escapeAllControl</c>(<c>ESCCTL</c>)模式额外转义全部控制字符 <c>(b &amp; 0x60) == 0</c>,并把 0x7F/0xFF 编为 <c>ZDLE 'l'</c>/<c>ZDLE 'm'</c>;</item>
///   <item>接收端解码时应忽略线上裸 <c>XON</c>/<c>XOFF</c>(0x11/0x13/0x91/0x93)。</item>
/// </list>
/// </summary>
public static class ZdleCodec
{
    /// <summary>被转义的 0x7F 跟随字节 <c>'l'</c>(ZRUB0)。</summary>
    public const byte ZRUB0 = 0x6C;

    /// <summary>被转义的 0xFF 跟随字节 <c>'m'</c>(ZRUB1)。</summary>
    public const byte ZRUB1 = 0x6D;

    /// <summary>判断某原始字节是否是线上需在解码阶段静默忽略的流控字节(裸 XON/XOFF 及其高位变体)。</summary>
    public static bool IsIgnoredWireFlowControl(byte value) =>
        value is ZModemConstants.XON or ZModemConstants.XOFF or 0x91 or 0x93;

    /// <summary>判断待发送的原始字节是否需要经 ZDLE 转义。</summary>
    /// <param name="value">当前要发送的原始字节。</param>
    /// <param name="previousWireByte">前一个已发送的线上字节(用于识别 <c>@</c> 后跟 CR 的经典转义)。</param>
    /// <param name="escapeAllControl">是否启用全控制字符转义(<c>ESCCTL</c>)。</param>
    public static bool NeedsEscape(byte value, byte previousWireByte = 0, bool escapeAllControl = false)
    {
        switch (value)
        {
            case ZModemConstants.ZDLE:
            case 0x10:
            case ZModemConstants.XON:
            case ZModemConstants.XOFF:
            case 0x90:
            case 0x91:
            case 0x93:
                return true;
            case 0x0D:
            case 0x8D:
                // 规范与 lrzsz zsendline:前一个字节是 '@' (0x40 或 0xC0) 时必须转义 CR,
                // 避免触发 Telenet / 堡垒机 / 终端网关的逃逸序列。
                if (escapeAllControl || (previousWireByte & 0x7F) == (byte)'@')
                {
                    return true;
                }
                return false;
            case 0x7F:
            case 0xFF:
                return escapeAllControl;
            default:
                return escapeAllControl && (value & 0x60) == 0;
        }
    }

    /// <summary>
    /// 将单个字节按需 ZDLE 转义写入 <paramref name="destination" />,更新 <paramref name="lastWireByte" />,
    /// 返回写入字节数(1 或 2)。
    /// </summary>
    public static int EscapeByte(byte value, ref byte lastWireByte, Span<byte> destination, bool escapeAllControl = false)
    {
        if (!NeedsEscape(value, lastWireByte, escapeAllControl))
        {
            destination[0] = value;
            lastWireByte = value;
            return 1;
        }
        destination[0] = ZModemConstants.ZDLE;
        byte escaped = value switch
        {
            0x7F => ZRUB0,
            0xFF => ZRUB1,
            _ => (byte)(value ^ 0x40)
        };
        destination[1] = escaped;
        lastWireByte = escaped;
        return 2;
    }

    /// <summary>将单个字节按需 ZDLE 转义追加到列表,并更新 <paramref name="lastWireByte" />。</summary>
    public static void EscapeByte(byte value, ref byte lastWireByte, List<byte> output, bool escapeAllControl = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!NeedsEscape(value, lastWireByte, escapeAllControl))
        {
            output.Add(value);
            lastWireByte = value;
            return;
        }
        output.Add(ZModemConstants.ZDLE);
        byte escaped = value switch
        {
            0x7F => ZRUB0,
            0xFF => ZRUB1,
            _ => (byte)(value ^ 0x40)
        };
        output.Add(escaped);
        lastWireByte = escaped;
    }

    /// <summary>解析紧跟 <see cref="ZModemConstants.ZDLE" /> 的一字节(已剥离线上 XON/XOFF)。</summary>
    public static ZdleToken ClassifyEscaped(byte following) =>
        following switch
        {
            ZModemConstants.ZCRCE => new(ZdleTokenKind.SubpacketEndNoAck, following),
            ZModemConstants.ZCRCG => new(ZdleTokenKind.SubpacketMoreNoAck, following),
            ZModemConstants.ZCRCQ => new(ZdleTokenKind.SubpacketMoreAck, following),
            ZModemConstants.ZCRCW => new(ZdleTokenKind.SubpacketEndAck, following),
            ZRUB0 => new(ZdleTokenKind.Rub0, 0x7F),
            ZRUB1 => new(ZdleTokenKind.Rub1, 0xFF),
            ZModemConstants.ZDLE => new(ZdleTokenKind.Cancel, following),
            _ when (following & 0x60) == 0x40 => new(ZdleTokenKind.DataByte, (byte)(following ^ 0x40)),
            _ => new(ZdleTokenKind.Invalid, following)
        };
}
