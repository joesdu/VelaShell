using VelaShell.Core.Sftp;

namespace VelaShell.Core.Tests.Sftp;

[TestClass]
public sealed class SourcePolledStreamTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EitherCancellationToken_StopsABlockedRead(bool cancelRelay)
    {
        using var relay = new CancellationTokenSource();
        using var read = new CancellationTokenSource();
        using var stream = new SourcePolledStream("/source", relay.Token);
        Task<int> pending = stream.ReadAsync(new byte[8], read.Token).AsTask();
        await (cancelRelay ? relay : read).CancelAsync();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => pending);
    }

    [TestMethod]
    public async Task RepeatedReads_WithTheRelayToken_DoNotAllocateCancellationLinks()
    {
        using var relay = new CancellationTokenSource();
        using var stream = new SourcePolledStream("/source", relay.Token);
        byte[] payload = new byte[512 * 1024];
        payload[^1] = 42;
        await stream.Writer.WriteAsync(payload);
        await stream.Writer.CompleteAsync();
        byte[] buffer = new byte[1024];
        // Warm the async machinery before recording the steady-state allocation.
        Assert.AreEqual(buffer.Length, await stream.ReadAsync(buffer, relay.Token));
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i < 512; i++)
        {
            Assert.AreEqual(buffer.Length, await stream.ReadAsync(buffer, relay.Token));
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.IsLessThan(16_384L, allocated, "顺序中转不应为每个数据块创建取消链接。");
        Assert.AreEqual((byte)42, buffer[^1]);
        Assert.AreEqual((long)payload.Length, stream.DeliveredBytes);
        Assert.AreEqual(0, await stream.ReadAsync(buffer, relay.Token));
        await relay.CancelAsync();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => { _ = await stream.ReadAsync(buffer, relay.Token); });
    }
}
