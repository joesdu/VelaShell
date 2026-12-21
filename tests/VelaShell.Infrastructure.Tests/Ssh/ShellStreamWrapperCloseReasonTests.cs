using VelaShell.Core.Ssh;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Ssh.Channels;

namespace VelaShell.Infrastructure.Tests.Ssh;

/// <summary>
/// 终端流读到头时的关闭原因判定:结合通道关闭原因、退出状态(<c>exit-status</c> / <c>exit-signal</c>)
/// 与底层连接故障状态,区分「用户主动 <c>exit</c>」(#383)与「断链 / 信号杀死 / 堡垒机强关通道」(#934)。
/// </summary>
[TestClass]
[TestCategory("Ssh")]
public sealed class ShellStreamWrapperCloseReasonTests
{
    [TestMethod]
    public void ClassifyClose_DistinguishesCleanExitFromUnexpectedDisconnects()
    {
        // 只有「对端正常关闭 + 报出退出码 + 非信号杀死 + 底层会话仍存活」才算远端 shell 自己退出(#383)。
        Assert.AreEqual(
            ShellCloseReason.RemoteExited,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedByPeer, new SshExitStatus(0)));
        Assert.AreEqual(
            ShellCloseReason.RemoteExited,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedByPeer, new SshExitStatus(1)));

        // 本地主动拆除。
        Assert.AreEqual(
            ShellCloseReason.LocalTeardown,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedLocally, default));

        // 以下均不应被误判成用户主动 exit,须交由自动重连处理(#934)。
        Assert.AreEqual(
            ShellCloseReason.ConnectionLost,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.SessionClosed, default),
            "会话断链");
        Assert.AreEqual(
            ShellCloseReason.ConnectionLost,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedByPeer, new SshExitStatus(0), sessionFaulted: true),
            "CHANNEL_CLOSE 紧接着 DISCONNECT / 对端断链");
        Assert.AreEqual(
            ShellCloseReason.ConnectionLost,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedByPeer, new SshExitStatus(null, "HUP")),
            "被信号杀死(exit-signal)");
        Assert.AreEqual(
            ShellCloseReason.ConnectionLost,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.ClosedByPeer, default),
            "堡垒机/代理关通道未报退出码");
        Assert.AreEqual(
            ShellCloseReason.ConnectionLost,
            ShellStreamWrapper.ClassifyClose(SshChannelCloseReason.Unknown, default),
            "仅收到 EOF 尚未收到 CHANNEL_CLOSE");
    }

    [TestMethod]
    public async Task ResolveCloseReason_WaitsBrieflyAfterEof_SoTrailingSessionDisconnectIsNotMisclassified()
    {
        SshChannelCloseReason channelReason = SshChannelCloseReason.Unknown;
        ShellCloseReason resolved = await ShellStreamWrapper.ResolveCloseReasonAsync(
            async ct =>
            {
                await Task.Delay(15, ct);
                channelReason = SshChannelCloseReason.SessionClosed;
                return default;
            },
            () => channelReason,
            () => true,
            TimeSpan.FromMilliseconds(200),
            CancellationToken.None);

        Assert.AreEqual(ShellCloseReason.ConnectionLost, resolved, "EOF 后紧跟着到达的会话断开不能被抢判为 RemoteExited");
    }

    [TestMethod]
    public async Task ResolveCloseReason_WaitsBrieflyAfterEof_AndRecognizesCleanPeerExit()
    {
        SshChannelCloseReason channelReason = SshChannelCloseReason.Unknown;
        ShellCloseReason resolved = await ShellStreamWrapper.ResolveCloseReasonAsync(
            async ct =>
            {
                await Task.Delay(15, ct);
                channelReason = SshChannelCloseReason.ClosedByPeer;
                return new SshExitStatus(0);
            },
            () => channelReason,
            () => false,
            TimeSpan.FromMilliseconds(200),
            CancellationToken.None);

        Assert.AreEqual(ShellCloseReason.RemoteExited, resolved);
    }

    [TestMethod]
    public async Task ResolveCloseReason_WhenGraceExpiresWithoutChannelClose_ReturnsConnectionLost()
    {
        ShellCloseReason resolved = await ShellStreamWrapper.ResolveCloseReasonAsync(
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return default;
            },
            () => SshChannelCloseReason.Unknown,
            () => false,
            TimeSpan.FromMilliseconds(30),
            CancellationToken.None);

        Assert.AreEqual(ShellCloseReason.ConnectionLost, resolved);
    }

    [TestMethod]
    public async Task ResolveCloseReason_WhenCallerCancels_ReturnsLocalTeardown()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();

        ShellCloseReason resolved = await ShellStreamWrapper.ResolveCloseReasonAsync(
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return default;
            },
            () => SshChannelCloseReason.Unknown,
            () => false,
            TimeSpan.FromSeconds(1),
            cts.Token);

        Assert.AreEqual(ShellCloseReason.LocalTeardown, resolved);
    }
}
