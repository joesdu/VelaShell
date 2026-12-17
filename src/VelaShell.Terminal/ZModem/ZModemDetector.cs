using VelaShell.Core.ZModem.Protocol;

namespace VelaShell.Terminal.ZModem;

/// <summary>检测到的 ZMODEM 自动引导方向。</summary>
public enum ZModemTrigger
{
    /// <summary>未命中。</summary>
    None,

    /// <summary>命中 ZRQINIT:远端跑了 <c>sz</c>,本地进入接收(下载)。</summary>
    Receive,

    /// <summary>命中 ZRINIT:远端跑了 <c>rz</c>,本地进入发送(上传)。</summary>
    Send
}

/// <summary>一次 ZMODEM 输出流扫描的结果。</summary>
/// <param name="TerminalBytes">引导前且尚未喂入终端的普通输出字节。</param>
/// <param name="Trigger">命中的方向;<see cref="ZModemTrigger.None" /> 表示未命中。</param>
/// <param name="ProtocolBytes">命中时从引导帧头起应转交协议引擎的字节。</param>
public readonly record struct ZModemDetectResult(
    byte[] TerminalBytes,
    ZModemTrigger Trigger,
    byte[] ProtocolBytes)
{
    /// <summary>是否命中有效引导。</summary>
    public bool Detected => Trigger != ZModemTrigger.None;
}

/// <summary>
/// 零扣留 ZMODEM 自动启动检测器:
/// <list type="bullet">
///   <item>绝不扣留普通输出字节(仅保留 ≤21 字节尾部副本做跨分片拼接),避免逐字回显 <c>*</c> 卡顿;</item>
///   <item>不仅校验 18 字节十六进制帧头格式,还同步校验 CRC16,将日志/二进制巧合误报概率压低 65536 倍;</item>
///   <item>常态要求帧头后为干净边界(CR / LF / 0x8A / XON 后到分片尾或紧跟 ZPAD),敲过 <c>rz</c>/<c>sz</c> 的短窗内可放宽。</item>
/// </list>
/// </summary>
public sealed class ZModemDetector
{
    private const int HexHeaderLength = 18;
    private const int MaxTrailerLength = 3;
    private const int MaxCarry = HexHeaderLength + MaxTrailerLength;

    private static readonly byte[] ReceiveSignature = ZModemConstants.ReceiveInitSignature.ToArray();
    private static readonly byte[] SendSignature = ZModemConstants.SendInitSignature.ToArray();
    private static readonly int SignatureLength = ReceiveSignature.Length;
    private static readonly byte[] CommonPrefix = ReceiveSignature[..^1];

    private readonly List<byte> _carry = [];

    /// <summary>用户刚提交 <c>rz</c>/<c>sz</c> 后放宽尾锚定判据。</summary>
    public bool AcceptUnanchoredHeader { get; set; }

    /// <summary>零拷贝快路径:无跨片待续且块内不含引导前缀、块尾也不与前缀重叠时直接放行。</summary>
    public bool CanPassThrough(ReadOnlySpan<byte> incoming) =>
        _carry.Count == 0
        && incoming.IndexOf(CommonPrefix) < 0
        && LongestPrefixSuffix(incoming) == 0;

    /// <summary>扫描新到达的原始输出分片。</summary>
    public ZModemDetectResult Process(ReadOnlySpan<byte> incoming)
    {
        int fedOffset = _carry.Count;
        byte[] window = new byte[fedOffset + incoming.Length];
        _carry.CopyTo(window);
        incoming.CopyTo(window.AsSpan(fedOffset));
        _carry.Clear();

        (int idx, ZModemTrigger trigger, int pendingFrom) = Scan(window);
        if (idx >= 0)
        {
            return new(idx > fedOffset ? window[fedOffset..idx] : [], trigger, window[idx..]);
        }

        int carryFrom = pendingFrom >= 0
            ? pendingFrom
            : window.Length - LongestPrefixSuffix(window);
        carryFrom = Math.Max(carryFrom, window.Length - MaxCarry);
        if (carryFrom < window.Length)
        {
            _carry.AddRange(window.AsSpan(carryFrom));
        }
        return new(fedOffset == 0 ? window : window[fedOffset..], ZModemTrigger.None, []);
    }

    /// <summary>清除跨分片匹配状态(策略切换或会话收尾时调用)。</summary>
    public void Reset() => _carry.Clear();

    private (int Index, ZModemTrigger Trigger, int PendingFrom) Scan(ReadOnlySpan<byte> window)
    {
        int offset = 0;
        while (offset <= window.Length - CommonPrefix.Length)
        {
            int hit = window[offset..].IndexOf(CommonPrefix);
            if (hit < 0)
            {
                break;
            }
            int abs = offset + hit;

            if (abs + SignatureLength > window.Length)
            {
                return (-1, ZModemTrigger.None, abs);
            }
            ZModemTrigger trigger = window[abs + CommonPrefix.Length] switch
            {
                var d when d == ReceiveSignature[^1] => ZModemTrigger.Receive,
                var d when d == SendSignature[^1] => ZModemTrigger.Send,
                _ => ZModemTrigger.None
            };
            if (trigger == ZModemTrigger.None)
            {
                offset = abs + 1;
                continue;
            }
            if (abs + HexHeaderLength > window.Length)
            {
                return (-1, ZModemTrigger.None, abs);
            }

            // 严格解析 14 位十六进制并验证 CRC16,杜绝伪造/巧合字节序列误触发。
            if (!TryVerifyHexHeaderCrc(window[(abs + 4)..(abs + HexHeaderLength)]))
            {
                offset = abs + 1;
                continue;
            }

            if (!AcceptUnanchoredHeader && !IsFrameBoundary(window[(abs + HexHeaderLength)..]))
            {
                offset = abs + 1;
                continue;
            }
            return (abs, trigger, -1);
        }
        return (-1, ZModemTrigger.None, -1);
    }

    private static bool TryVerifyHexHeaderCrc(ReadOnlySpan<byte> hex14)
    {
        if (hex14.Length != 14)
        {
            return false;
        }
        Span<byte> raw = stackalloc byte[7];
        for (int i = 0; i < 7; i++)
        {
            if (!ZModemFrameWriter.TryParseHexByte(hex14[i * 2], hex14[(i * 2) + 1], out raw[i]))
            {
                return false;
            }
        }
        ushort expected = (ushort)((raw[5] << 8) | raw[6]);
        ushort actual = Crc16Xmodem.Compute(raw[..5]);
        return expected == actual;
    }

    private static bool IsFrameBoundary(ReadOnlySpan<byte> span)
    {
        int i = 0;
        while (i < span.Length && span[i] is 0x0D or 0x0A or ZModemConstants.HighBitLf or ZModemConstants.XON)
        {
            i++;
        }
        return i == span.Length || span[i] == ZModemConstants.ZPAD;
    }

    private static int LongestPrefixSuffix(ReadOnlySpan<byte> window)
    {
        int max = Math.Min(SignatureLength - 1, window.Length);
        for (int len = max; len > 0; len--)
        {
            if (window[^len..].SequenceEqual(CommonPrefix.AsSpan(0, len)))
            {
                return len;
            }
        }
        return 0;
    }
}
