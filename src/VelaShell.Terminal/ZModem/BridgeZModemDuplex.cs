using System.Threading.Channels;
using VelaShell.Core.ZModem;

namespace VelaShell.Terminal.ZModem;

/// <summary>
/// 将 <see cref="SshTerminalBridge" /> 的读写管线适配为 <see cref="IZModemDuplex" />:
/// <list type="bullet">
///   <item>入站字节由桥的唯一读循环经 <see cref="Push" /> 投入无界通道;</item>
///   <item>出站字节经宿主注入的单写者委托(<paramref name="writeOutboundAsync" />)走桥的唯一写循环写出,
///     彻底满足 <c>VelaShell.Ssh</c> 的 <c>PipeWriter</c> 单写者约束。</item>
/// </list>
/// </summary>
public sealed class BridgeZModemDuplex(
    Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeOutboundAsync) : IZModemDuplex
{
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _writeOutboundAsync =
        writeOutboundAsync ?? throw new ArgumentNullException(nameof(writeOutboundAsync));

    // 不设 SingleReader:单消费者通道不支持 Reader.Count,而 HasPendingInbound 需要查询它。
    // 不设 SingleWriter:读循环 Push 与取消路径 CompleteInbound 来自不同线程。
    private readonly Channel<ReadOnlyMemory<byte>> _inbound = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
    private readonly List<ReadOnlyMemory<byte>> _unread = [];
    private readonly Lock _unreadGate = new();

    /// <inheritdoc />
    public bool HasPendingInbound => _inbound.Reader.Count > 0;

    /// <summary>由路由器在读循环线程投入一段协议入站字节(调用方须确保内存不会被 ArrayPool 复用覆写)。</summary>
    public void Push(ReadOnlyMemory<byte> data)
    {
        if (!data.IsEmpty)
        {
            _inbound.Writer.TryWrite(data);
        }
    }

    /// <inheritdoc />
    public void Unread(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }
        lock (_unreadGate)
        {
            _unread.Add(data);
        }
    }

    /// <summary>取走会话结束时引擎未消费的残余字节(含 Unread 退回部分),用于交还终端显示提示符。</summary>
    public byte[] DrainPending()
    {
        var chunks = new List<ReadOnlyMemory<byte>>();
        lock (_unreadGate)
        {
            chunks.AddRange(_unread);
            _unread.Clear();
        }
        while (_inbound.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
        {
            chunks.Add(chunk);
        }
        int total = 0;
        foreach (ReadOnlyMemory<byte> c in chunks)
        {
            total += c.Length;
        }
        if (total == 0)
        {
            return [];
        }
        byte[] merged = new byte[total];
        int offset = 0;
        foreach (ReadOnlyMemory<byte> chunk in chunks)
        {
            chunk.Span.CopyTo(merged.AsSpan(offset));
            offset += chunk.Length;
        }
        return merged;
    }

    /// <summary>标记入站结束,使阻塞在读上的引擎得到 EOF。</summary>
    public void CompleteInbound() => _inbound.Writer.TryComplete();

    /// <inheritdoc />
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                && _inbound.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
            {
                return chunk;
            }
        }
        catch (ChannelClosedException)
        {
            // 归一化为 EOF。
        }
        return ReadOnlyMemory<byte>.Empty;
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        data.IsEmpty ? ValueTask.CompletedTask : _writeOutboundAsync(data, cancellationToken);

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _inbound.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
