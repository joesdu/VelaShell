namespace VelaShell.Core.ZModem;

/// <summary>ZMODEM 传输方向(从本地客户端视角)。</summary>
public enum ZModemDirection
{
    /// <summary>接收:远端 <c>sz</c> → 本地保存。</summary>
    Receive,

    /// <summary>发送:本地文件 → 远端 <c>rz</c>。</summary>
    Send
}

/// <summary>ZMODEM 会话或单个文件项的生命周期状态。</summary>
public enum ZModemState
{
    /// <summary>等待握手或开始。</summary>
    Pending,

    /// <summary>正在收发数据。</summary>
    Transferring,

    /// <summary>已成功完成。</summary>
    Completed,

    /// <summary>已被跳过(如目标已存在且策略为 skip,或对端回 ZSKIP)。</summary>
    Skipped,

    /// <summary>被用户或对端取消。</summary>
    Cancelled,

    /// <summary>因协议错误、超时或 I/O 失败中止。</summary>
    Failed
}

/// <summary>接收方对远端通告的单个文件的处置决定。</summary>
public enum ZModemDisposition
{
    /// <summary>接受并开始写入(可附带续传偏移)。</summary>
    Accept,

    /// <summary>跳过该文件(回 ZSKIP),继续等待批内后续文件。</summary>
    Skip,

    /// <summary>中止整次接收会话(对每个文件回 ZSKIP 促使对端干净发 ZFIN 收尾)。</summary>
    Abort
}

/// <summary>一次 ZMODEM 会话在当前连接上实际生效的策略。</summary>
/// <param name="Enabled">是否允许 ZMODEM 传输(关闭时不嗅探输出流、拒绝手动启动)。</param>
/// <param name="EscapeAllControl">是否默认启用全部控制字符转义(<c>ESCCTL</c>,用于堡垒机/对控制字符敏感的链路)。</param>
public readonly record struct ZModemSessionPolicy(bool Enabled, bool EscapeAllControl)
{
    /// <summary>出厂默认策略:禁用 ZMODEM,避免不可信输出被动触发及非必要开销。</summary>
    public static ZModemSessionPolicy Disabled { get; } = new(false, false);
}

/// <summary>远端 <c>ZFILE</c> 子包里解析出的文件元数据。</summary>
public sealed class ZModemFileMetadata
{
    /// <summary>远端声明的文件名(尚未经本地安全归一)。</summary>
    public required string FileName { get; init; }

    /// <summary>远端声明的文件字节数;未提供时为 <see langword="null" />。</summary>
    public long? Size { get; init; }

    /// <summary>远端声明的修改时间(UTC);未提供或为 0 时为 <see langword="null" />。</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>远端声明的 Unix 权限位;未提供时为 <see langword="null" />。</summary>
    public int? UnixMode { get; init; }

    /// <summary>批内当前文件之后剩余的文件数;未提供时为 <see langword="null" />。</summary>
    public int? FilesRemaining { get; init; }

    /// <summary>元数据尾段的原始文本(诊断用)。</summary>
    public string? RawMetadata { get; init; }
}

/// <summary>待经 ZMODEM 上传的一个本地文件描述。</summary>
/// <param name="LocalPath">本地文件的绝对路径。</param>
/// <param name="RemoteName">通告给远端的纯文件名(不含目录)。</param>
/// <param name="Size">文件字节数。</param>
/// <param name="ModifiedUtc">最后修改时间(UTC);未知时为 <see langword="null" />。</param>
public sealed record ZModemOutgoingFile(
    string LocalPath,
    string RemoteName,
    long Size,
    DateTimeOffset? ModifiedUtc);

/// <summary>一次 ZMODEM 会话里的单个文件进度记录。</summary>
public sealed class ZModemItem
{
    /// <summary>唯一标识(用于映射宿主传输面板的条目)。</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>文件名。</summary>
    public required string FileName { get; init; }

    /// <summary>文件总字节数;接收端对端未报大小时为 <see langword="null" />。</summary>
    public long? Size { get; set; }

    /// <summary>已收发的字节数。</summary>
    public long BytesTransferred { get; set; }

    /// <summary>本地落盘或源文件路径。</summary>
    public string? LocalPath { get; set; }

    /// <summary>当前文件项状态。</summary>
    public ZModemState Status { get; set; } = ZModemState.Pending;

    /// <summary>失败或跳过原因(可选)。</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>一次完整的 ZMODEM 传输会话状态汇总。</summary>
public sealed class ZModemSession
{
    private readonly List<ZModemItem> _items = [];

    /// <summary>会话唯一标识。</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>传输方向。</summary>
    public ZModemDirection Direction { get; init; }

    /// <summary>会话当前状态。</summary>
    public ZModemState Status { get; set; } = ZModemState.Pending;

    /// <summary>会话涉及的文件项清单(按处理顺序)。</summary>
    public IReadOnlyList<ZModemItem> Items => _items;

    /// <summary>记录一个新的文件项。</summary>
    public void AddItem(ZModemItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _items.Add(item);
    }
}
