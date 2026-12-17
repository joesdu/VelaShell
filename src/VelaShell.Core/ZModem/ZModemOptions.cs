using System.Text;

namespace VelaShell.Core.ZModem;

/// <summary>ZMODEM 协议引擎的可调参数。默认值偏稳健与堡垒机兼容性,而非盲目追求单包吞吐。</summary>
public sealed class ZModemOptions
{
    /// <summary>发送方单子包下限(字节)。</summary>
    public const int MinSubpacketSize = 256;

    /// <summary>发送方单子包上限(字节)。</summary>
    public const int MaxSubpacketSize = 8192;

    /// <summary>接收方单个数据子包的防御上限(64 KiB),避免缺失终止符导致内存无限增长。</summary>
    public const int MaxIncomingSubpacketBytes = 64 * 1024;

    /// <summary>是否优先协商 CRC32(接收方在 ZRINIT 中通告 <c>CANFC32</c>)。默认 <c>true</c>。</summary>
    public bool PreferCrc32 { get; init; } = true;

    /// <summary>
    /// 是否转义全部控制字符(<c>ESCCTL</c>):0x00–0x1F、0x80–0x9F、0x7F、0xFF 及 @ 后 CR。
    /// 堡垒机或对控制字符敏感的链路打开此项可显著降低断传与乱码概率。默认 <c>false</c>。
    /// </summary>
    public bool EscapeAllControl { get; init; }

    /// <summary>
    /// 发送方每个数据子包的最大负载字节数。默认 1024(标准 ZMODEM 子包尺寸,兼容所有 lrzsz 与堡垒机代理)。
    /// 对端在 ZRINIT 中通告非零缓冲窗口时会自动钳制到窗口上限以内。
    /// </summary>
    public int SubpacketSize
    {
        get;
        init => field = Math.Clamp(value, MinSubpacketSize, MaxSubpacketSize);
    } = 1024;

    /// <summary>流式发数据期间,发现对端插话后读取那一帧的时间预算。默认 500 毫秒。</summary>
    public TimeSpan StreamInterjectTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>数据阶段等待下一帧或子包的超时。默认 30 秒。</summary>
    public TimeSpan FrameTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>连续超时、CRC 错误或原地回退的最大重试次数。默认 10。</summary>
    public int MaxRetries { get; init; } = 10;

    /// <summary>握手阶段(未收到任何文件帧前)等待对端的超时。默认 5 秒。</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>握手阶段最大重试次数。默认 3。</summary>
    public int HandshakeRetries { get; init; } = 3;

    /// <summary>收尾或取消阶段等待对端应答的空闲步长。默认 700 毫秒。</summary>
    public TimeSpan PostCancelDrainIdle { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>收尾或取消阶段等待对端结束的最长时间。默认 3 秒。</summary>
    public TimeSpan PostCancelDrainMax { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 会话文本编码(用于 <c>ZFILE</c> 文件名解码回退与上传文件名编码);<see langword="null" /> 表示 UTF-8。
    /// </summary>
    public Encoding? FileNameEncoding { get; init; }

    /// <summary>默认参数实例。</summary>
    public static ZModemOptions Default { get; } = new();
}
