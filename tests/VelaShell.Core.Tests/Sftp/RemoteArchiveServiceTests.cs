using NSubstitute;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Tests.Sftp;

/// <summary>
/// 远端压缩 / 解压服务的收场口径:先判 POSIX、判否一条命令都不发;缺工具、失败、取消、成功各报各的。
/// </summary>
[TestClass]
[TestCategory("Sftp")]
[DoNotParallelize]
public sealed class RemoteArchiveServiceTests
{
    private const string PosixAnswer = "vela-posix-42ok:5.2.21(1)-release:\n";

    private readonly ISshConnectionService _connections = Substitute.For<ISshConnectionService>();
    private readonly ISshClientWrapper _client = Substitute.For<ISshClientWrapper>();
    private readonly Guid _session = Guid.NewGuid();

    [TestInitialize]
    public void Setup()
    {
        RemoteShellProbe.ClearCache();
        _client.IsConnected.Returns(true);
        _connections.GetClient(_session).Returns(_client);
        // GetSession 不配:没有主机名就不进探针缓存,用例之间互不串味。
        _connections.GetSession(Arg.Any<Guid>()).Returns((Core.Models.SshSession?)null);
    }

    [TestCleanup]
    public void Cleanup() => RemoteShellProbe.ClearCache();

    /// <summary>Windows 的 cmd.exe 把探针原样回显:判成非 POSIX,压缩命令一条都不发。</summary>
    [TestMethod]
    public async Task NonPosixRemote_SendsNoCommand()
    {
        _client.RunCommandDetailedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(new RemoteCommandResult("printf 'vela-posix-%s%s:%s:%s\\n' ...\r\n", "", 1));

        RemoteArchiveOutcome outcome = await Service().CompressAsync(_session, RemoteArchiveFormat.Zip, "/srv/a.zip", ["/srv/a"]);

        Assert.AreEqual(RemoteArchiveStatus.NotPosix, outcome.Status);
        await _client.DidNotReceive().StreamCommandAsync(
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<bool, string, ValueTask>>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task UnknownShell_SendsNoCommand()
    {
        _client.RunCommandDetailedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns<Task<RemoteCommandResult>>(_ => throw new InvalidOperationException("exec refused"));

        RemoteArchiveOutcome outcome = await Service().ExtractAsync(_session, RemoteArchiveFormat.Tar, "/srv/a.tar", "/srv");

        Assert.AreEqual(RemoteArchiveStatus.ShellUnknown, outcome.Status);
    }

    [TestMethod]
    public async Task NoSshClient_IsNoSession_AndNotAvailable()
    {
        var other = Guid.NewGuid();
        _connections.GetClient(other).Returns((ISshClientWrapper?)null);

        Assert.IsFalse(Service().IsAvailable(other));
        Assert.IsTrue(Service().IsAvailable(_session));
        Assert.AreEqual(RemoteArchiveStatus.NoSession,
            (await Service().ExtractAsync(other, RemoteArchiveFormat.Zip, "/a.zip", "/a")).Status);
    }

    [TestMethod]
    public async Task Success_SendsTheBuiltCommand()
    {
        PosixProbe();
        string? sent = null;
        Stream(command => sent = command, 0, (false, "ok"));

        RemoteArchiveOutcome outcome = await Service().ExtractAsync(_session, RemoteArchiveFormat.TarGz, "/srv/site.tgz", "/srv/site");

        Assert.AreEqual(RemoteArchiveStatus.Completed, outcome.Status);
        Assert.AreEqual(RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.TarGz, "/srv/site.tgz", "/srv/site", RemoteShellKind.Bash), sent);
    }

    /// <summary>脚本打印的缺工具标记:交出工具名与包管理器,界面据此给安装命令。</summary>
    [TestMethod]
    public async Task ToolMissingMarker_BecomesToolMissing()
    {
        PosixProbe();
        Stream(_ => { }, 3, (false, "VELA-ARCHIVE-NO-TOOL unzip dnf su"));

        RemoteArchiveOutcome outcome = await Service().ExtractAsync(_session, RemoteArchiveFormat.Zip, "/a.zip", "/a");

        Assert.AreEqual(RemoteArchiveStatus.ToolMissing, outcome.Status);
        Assert.AreEqual(new RemoteToolMissing("unzip", "dnf", RemoteInstallPrivilege.Su), outcome.Missing);
    }

    /// <summary>非零退出:带回标准错误原文(只取标准错误,标准输出里的进度不算)。</summary>
    [TestMethod]
    public async Task Failure_CarriesStandardError()
    {
        PosixProbe();
        Stream(_ => { }, 2, (false, "noise"), (true, "tar: /srv/missing: Cannot stat: No such file or directory"), (true, "  "));

        RemoteArchiveOutcome outcome = await Service().CompressAsync(_session, RemoteArchiveFormat.Tar, "/srv/a.tar", ["/srv/missing"]);

        Assert.AreEqual(RemoteArchiveStatus.Failed, outcome.Status);
        Assert.AreEqual("tar: /srv/missing: Cannot stat: No such file or directory", outcome.Detail);
    }

    [TestMethod]
    public async Task Cancellation_IsCancelled()
    {
        PosixProbe();
        using var cts = new CancellationTokenSource();
        _client.StreamCommandAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<bool, string, ValueTask>>(), Arg.Any<CancellationToken>())
               .Returns<Task<RemoteCommandStreamResult>>(_ =>
               {
                   cts.Cancel();
                   throw new OperationCanceledException(cts.Token);
               });

        RemoteArchiveOutcome outcome = await Service().CompressAsync(_session, RemoteArchiveFormat.Zip, "/srv/a.zip", ["/srv/a"], cancellationToken: cts.Token);

        Assert.AreEqual(RemoteArchiveStatus.Cancelled, outcome.Status);
    }

    private RemoteArchiveService Service() => new(_connections);

    private void PosixProbe() =>
        _client.RunCommandDetailedAsync(RemoteShellProbe.PosixProbeCommand, Arg.Any<CancellationToken>())
               .Returns(new RemoteCommandResult(PosixAnswer, "", 0));

    private void Stream(Action<string> onCommand, int exitCode, params (bool IsError, string Line)[] lines) =>
        _client.StreamCommandAsync(Arg.Any<string>(), true, Arg.Any<Func<bool, string, ValueTask>>(), Arg.Any<CancellationToken>())
               .Returns(async call =>
               {
                   onCommand(call.ArgAt<string>(0));
                   Func<bool, string, ValueTask> onLine = call.Arg<Func<bool, string, ValueTask>>();
                   foreach ((bool isError, string line) in lines)
                   {
                       await onLine(isError, line);
                   }
                   return new RemoteCommandStreamResult(exitCode, lines.Length);
               });
}
