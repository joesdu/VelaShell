using NSubstitute;
using VelaShell.Core.Ssh;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 输出洪流下的每帧解析预算与读线程背压。
/// </summary>
[TestClass]
[TestCategory("TerminalBridge")]
public sealed class TerminalBridgeFloodTests
{
    private sealed class FeedLog
    {
        public List<int> Lengths { get; } = [];
        public long Total { get; private set; }

        public void Record(int length)
        {
            Lengths.Add(length);
            Total += length;
        }
    }

    private static IShellStreamWrapper FloodStream(long totalBytes, Action<int> onEmit)
    {
        long remaining = totalBytes;
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CanWrite.Returns(true);
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (remaining <= 0)
                {
                    return Task.FromResult(0);
                }
                byte[] buffer = call.ArgAt<byte[]>(0);
                int offset = call.ArgAt<int>(1);
                int count = call.ArgAt<int>(2);
                int n = (int)Math.Min(Math.Min(16 * 1024, count), remaining);
                buffer.AsSpan(offset, n).Fill((byte)'x');
                remaining -= n;
                onEmit(n);
                return Task.FromResult(n);
            });
        return stream;
    }

    private static async Task<(FeedLog Fed, long PeakPending, long Emitted)> FloodAsync(long totalBytes)
    {
        FeedLog fed = new();
        long emitted = 0;
        ITerminalEmulator emulator = Substitute.For<ITerminalEmulator>();
        emulator.When(e => e.Feed(Arg.Any<byte[]>()))
            .Do(call => fed.Record(call.ArgAt<byte[]>(0).Length));
        IShellStreamWrapper stream = FloodStream(totalBytes, n => emitted += n);
        long peak = 0;

        var dispatcher = new UiDispatcher();
        await using var bridge = new SshTerminalBridge(emulator, stream, dispatcher);
        bridge.Start();

        int idle = 0;
        bool started = false;
        for (int i = 0; i < 20_000 && idle < 50; i++)
        {
            long pending = bridge.PendingBytesForTest;
            peak = Math.Max(peak, pending);
            long before = fed.Total;
            dispatcher.DrainPending();
            started |= fed.Total > 0 || pending > 0;
            idle = started && fed.Total == before && pending == 0 ? idle + 1 : 0;
            if (idle < 50)
            {
                Thread.Sleep(1);
            }
        }

        return (fed, peak, emitted);
    }

    [TestMethod]
    public async Task NoSingleFeedExceedsTheBudget()
    {
        (FeedLog fed, _, _) = await FloodAsync(24L * 1024 * 1024);

        Assert.IsNotEmpty(fed.Lengths);
        int budget = 1 << 20;
        foreach (int length in fed.Lengths)
        {
            Assert.IsLessThanOrEqualTo(budget, length,
                $"单次 Feed 交了 {length} 字节，超过每帧预算 {budget}。");
        }
    }

    [TestMethod]
    public async Task BacklogStaysUnderTheHighWaterMark()
    {
        (_, long peak, _) = await FloodAsync(24L * 1024 * 1024);

        long highWater = 8L << 20;
        Assert.IsLessThanOrEqualTo(highWater + (2 * 16 * 1024), peak,
            $"积压峰值 {peak} 字节，超过高水位 {highWater} 两块以上 —— 背压没生效。");
    }

    [TestMethod]
    public async Task EveryByteStillArrives()
    {
        (FeedLog fed, _, long emitted) = await FloodAsync(8L * 1024 * 1024);
        Assert.AreEqual(emitted, fed.Total);
    }

    [TestMethod]
    public async Task ASmallBurstStillArrivesInOneFeed()
    {
        (FeedLog fed, _, long emitted) = await FloodAsync(32 * 1024);
        Assert.AreEqual(emitted, fed.Total);
        Assert.IsLessThanOrEqualTo(3, fed.Lengths.Count, "几十 KB 的输出被切成了很多次 Feed。");
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(2);
        }
        return condition();
    }

    [TestMethod]
    public async Task DisposeReleasesAReadLoopWaitingOnBackpressure()
    {
        ITerminalEmulator emulator = Substitute.For<ITerminalEmulator>();
        IShellStreamWrapper stream = FloodStream(64L * 1024 * 1024, static _ => { });
        var dispatcher = new UiDispatcher();
        var bridge = new SshTerminalBridge(emulator, stream, dispatcher);
        bridge.Start();
        dispatcher.DrainPending();

        Assert.IsTrue(
            WaitUntil(() => bridge.PendingBytesForTest > SshTerminalBridge.HighWaterBytesForTest,
                TimeSpan.FromSeconds(20)),
            $"20 秒内积压没能越过高水位（现为 {bridge.PendingBytesForTest} 字节，高水位 {SshTerminalBridge.HighWaterBytesForTest}）。");

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await bridge.DisposeAsync();
        elapsed.Stop();

        Assert.IsLessThan(1500, elapsed.ElapsedMilliseconds,
            $"Dispose 花了 {elapsed.ElapsedMilliseconds}ms —— 读线程一直挂在背压闸上等到超时。");
    }
}
