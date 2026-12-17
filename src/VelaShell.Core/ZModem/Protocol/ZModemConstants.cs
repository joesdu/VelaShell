namespace VelaShell.Core.ZModem.Protocol;

/// <summary>ZMODEM 线协议帧类型编号(Chuck Forsberg 规范与 lrzsz <c>zmodem.h</c>)。</summary>
public enum ZModemFrameType : byte
{
    /// <summary>发送方请求接收方初始化(远端 <c>sz</c> 启动引导)。</summary>
    ZRQINIT = 0,

    /// <summary>接收方通告能力位与缓冲窗口(远端 <c>rz</c> 启动引导,或接收方就绪应答)。</summary>
    ZRINIT = 1,

    /// <summary>发送方通告转义策略与 Attn 序列(附带一个数据子包,接收方须回 ZACK)。</summary>
    ZSINIT = 2,

    /// <summary>对上一个帧或数据子包的确认。</summary>
    ZACK = 3,

    /// <summary>开始发送单个文件(后跟文件元数据子包)。</summary>
    ZFILE = 4,

    /// <summary>接收方跳过当前文件。</summary>
    ZSKIP = 5,

    /// <summary>否定应答(头或子包校验失败)。</summary>
    ZNAK = 6,

    /// <summary>中止会话。</summary>
    ZABORT = 7,

    /// <summary>结束批量传输。</summary>
    ZFIN = 8,

    /// <summary>接收方要求发送方从指定 32 位偏移重新开始发数据。</summary>
    ZRPOS = 9,

    /// <summary>文件数据帧(位置字段为起始偏移,后跟一个或多个数据子包)。</summary>
    ZDATA = 10,

    /// <summary>文件数据结束(位置字段为发送方声称的总字节数)。</summary>
    ZEOF = 11,

    /// <summary>致命错误。</summary>
    ZFERR = 12,

    /// <summary>请求计算远端文件 CRC。</summary>
    ZCRC = 13,

    /// <summary>质询。</summary>
    ZCHALLENGE = 14,

    /// <summary>批处理完成。</summary>
    ZCOMPL = 15,

    /// <summary>取消帧。</summary>
    ZCAN = 16,

    /// <summary>查询可用磁盘空间。</summary>
    ZFREECNT = 17,

    /// <summary>远端命令(客户端不执行以防安全风险)。</summary>
    ZCOMMAND = 18
}

/// <summary>ZMODEM 帧头编码形态。</summary>
public enum ZModemHeaderFormat
{
    /// <summary>十六进制帧头(ZPAD ZPAD ZDLE 'B' + 14 ASCII hex,CRC16)。</summary>
    Hex,

    /// <summary>二进制 CRC16 帧头(ZPAD ZDLE 'A')。</summary>
    Binary16,

    /// <summary>二进制 CRC32 帧头(ZPAD ZDLE 'C')。</summary>
    Binary32
}

/// <summary>ZRINIT / ZSINIT 能力位常量。</summary>
public static class ZModemCapabilities
{
    /// <summary>接收方支持全双工同时收发。</summary>
    public const byte CANFDX = 0x01;

    /// <summary>接收方可在写盘同时收数据。</summary>
    public const byte CANOVIO = 0x02;

    /// <summary>接收方支持发送 Break。</summary>
    public const byte CANBRK = 0x04;

    /// <summary>接收方支持 32 位 CRC。</summary>
    public const byte CANFC32 = 0x20;

    /// <summary>接收方要求发送方转义全部控制字符(ZF0 bit 6)。</summary>
    public const byte ESCCTL = 0x40;

    /// <summary>接收方要求转义第 8 位字符(ZF0 bit 7)。</summary>
    public const byte ESC8 = 0x80;

    /// <summary>ZSINIT 的 ZF0 标志:发送方声明已启用全部控制字符转义。</summary>
    public const byte TESCCTL = 0x40;
}

/// <summary>ZMODEM 线协议控制字节常量与标准引导签名。</summary>
public static class ZModemConstants
{
    /// <summary>帧填充字符 <c>'*'</c>(0x2A)。</summary>
    public const byte ZPAD = 0x2A;

    /// <summary>ZMODEM 转义前缀兼取消字节 <c>CAN</c>(0x18)。</summary>
    public const byte ZDLE = 0x18;

    /// <summary>取消字节 <c>CAN</c>(同 <see cref="ZDLE" />)。</summary>
    public const byte CAN = 0x18;

    /// <summary>ASCII 退格 <c>BS</c>(0x08),规范取消序列后跟 10 个 BS 清屏。</summary>
    public const byte BS = 0x08;

    /// <summary>软件流控 XON(0x11,Ctrl+Q)。</summary>
    public const byte XON = 0x11;

    /// <summary>软件流控 XOFF(0x13,Ctrl+S)。</summary>
    public const byte XOFF = 0x13;

    /// <summary>二进制 CRC16 帧头标记 <c>'A'</c>。</summary>
    public const byte ZBIN = (byte)'A';

    /// <summary>十六进制 CRC16 帧头标记 <c>'B'</c>。</summary>
    public const byte ZHEX = (byte)'B';

    /// <summary>二进制 CRC32 帧头标记 <c>'C'</c>。</summary>
    public const byte ZBIN32 = (byte)'C';

    /// <summary>数据子包结束、帧结束、无需应答 <c>'h'</c>。</summary>
    public const byte ZCRCE = (byte)'h';

    /// <summary>数据子包继续、无需应答 <c>'i'</c>。</summary>
    public const byte ZCRCG = (byte)'i';

    /// <summary>数据子包继续、需要回 ZACK <c>'j'</c>。</summary>
    public const byte ZCRCQ = (byte)'j';

    /// <summary>数据子包结束、需要回 ZACK <c>'k'</c>。</summary>
    public const byte ZCRCW = (byte)'k';

    /// <summary>会话正常收尾的 <c>'O'</c>(连发两次 <c>"OO"</c>)。</summary>
    public const byte OverAndOut = (byte)'O';

    /// <summary>lrzsz 在十六进制帧头末尾实际发出的高位 LF(<c>0x0A | 0x80</c>)。</summary>
    public const byte HighBitLf = 0x8A;

    /// <summary>远端 <c>sz</c> 启动引导前缀(<c>** ZDLE B 0 0</c>,ZRQINIT)。</summary>
    public static ReadOnlySpan<byte> ReceiveInitSignature => [ZPAD, ZPAD, ZDLE, ZHEX, (byte)'0', (byte)'0'];

    /// <summary>远端 <c>rz</c> 启动引导前缀(<c>** ZDLE B 0 1</c>,ZRINIT)。</summary>
    public static ReadOnlySpan<byte> SendInitSignature => [ZPAD, ZPAD, ZDLE, ZHEX, (byte)'0', (byte)'1'];

    /// <summary>规范 ZMODEM 中止序列:8 个 CAN + 10 个 BS + 终止 0(lrzsz <c>canit</c> 约定的最小集合)。</summary>
    public static ReadOnlySpan<byte> CancelSequence =>
    [
        CAN, CAN, CAN, CAN, CAN, CAN, CAN, CAN,
        BS, BS, BS, BS, BS, BS, BS, BS, BS, BS
    ];
}
