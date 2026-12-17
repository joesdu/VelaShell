namespace VelaShell.Core.ZModem;

/// <summary>
/// ZMODEM 协议引擎依赖的原始字节双工通道。
/// 出站写必须由宿主保证单写者串行化,避免与终端其余出站路径并发踩踏底层流。
/// </summary>
public interface IZModemDuplex : IAsyncDisposable
{
    /// <summary>入站缓冲里此刻是否有尚未被引擎消费的字节(用于发送流式阶段快速探测对端插话)。</summary>
    bool HasPendingInbound { get; }

    /// <summary>读取下一块入站原始字节;通道关闭或会话取消时返回空段。</summary>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken);

    /// <summary>写出一段协议字节并等待底层落入传输队列。</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>冲刷已写出的协议字节。</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken);

    /// <summary>把会话收尾时读过头、其实属于后续 shell 输出的字节退回通道,由路由器交还终端。</summary>
    void Unread(ReadOnlyMemory<byte> data);
}

/// <summary>ZMODEM 接收方落地接口(选目录、安全校验、临时文件写入、原子提交)。</summary>
public interface IZModemSink
{
    /// <summary>远端发来 <c>ZFILE</c> 元数据时询问处置方式与起始偏移。</summary>
    ValueTask<(ZModemDisposition Disposition, long ResumeOffset)> OnFileOfferedAsync(
        ZModemFileMetadata metadata,
        ZModemItem item,
        CancellationToken cancellationToken);

    /// <summary>追加写入一段已反转义、已通过 CRC 校验的文件数据。</summary>
    ValueTask WriteAsync(ZModemItem item, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>收到匹配的 <c>ZEOF</c> 后提交当前文件(刷盘、原子改名、按配置恢复时间戳)。</summary>
    ValueTask CompleteAsync(ZModemItem item, CancellationToken cancellationToken);

    /// <summary>当前文件失败或被取消时的清理动作(释放句柄并清理未完成的临时文件)。</summary>
    ValueTask FailAsync(ZModemItem item, Exception? error, CancellationToken cancellationToken);
}

/// <summary>ZMODEM 发送方文件来源接口(选文件与打开可定位只读流)。</summary>
public interface IZModemSource
{
    /// <summary>获取本次要上传的文件清单;返回空列表表示用户取消上传。</summary>
    ValueTask<IReadOnlyList<ZModemOutgoingFile>> GetFilesAsync(CancellationToken cancellationToken);

    /// <summary>打开指定文件的只读流(需支持 <see cref="Stream.CanSeek" /> 以响应对端 <c>ZRPOS</c>)。</summary>
    ValueTask<Stream> OpenReadAsync(ZModemOutgoingFile file, CancellationToken cancellationToken);
}

/// <summary>ZMODEM 会话进度与状态观察者(供宿主桥接到传输面板)。</summary>
public interface IZModemObserver
{
    /// <summary>会话开始。</summary>
    void OnSessionStarted(ZModemSession session);

    /// <summary>单个文件开始收发。</summary>
    void OnFileStarted(ZModemItem item);

    /// <summary>单个文件进度推进(热路径:实现方应做节流)。</summary>
    void OnFileProgress(ZModemItem item);

    /// <summary>单个文件成功完成。</summary>
    void OnFileCompleted(ZModemItem item);

    /// <summary>单个文件被跳过或放弃。</summary>
    void OnFileSkipped(ZModemItem item);

    /// <summary>会话全部成功结束。</summary>
    void OnSessionCompleted(ZModemSession session);

    /// <summary>会话失败或被取消。</summary>
    void OnSessionFailed(ZModemSession session, Exception? error);
}
