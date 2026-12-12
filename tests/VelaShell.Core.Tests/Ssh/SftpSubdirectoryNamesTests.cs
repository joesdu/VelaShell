using VelaShell.Core.Sftp;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Crypto;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Session;
using VelaShell.Ssh.Sftp;
using VelaShell.Ssh.Tests.TestKit;
using VelaShell.Ssh.Transport;

namespace VelaShell.Core.Tests.Ssh;

/// <summary>
/// 终端 <c>cd</c> 补全只要子目录名:经宿主的 SFTP 包装在内存服务端上列,
/// 指向目录的链接算子目录,看到上限就停(不把大目录整份读完),停下时目录句柄关掉。
/// </summary>
[TestClass]
[TestCategory("Sftp")]
public sealed class SftpSubdirectoryNamesTests
{
    private const string Home = "/home/joe";

    [TestMethod]
    public async Task ListsDirectoriesAndLinksToDirectories_NotFiles()
    {
        await using Harness harness = await Harness.StartAsync();
        harness.Server.AddDirectory($"{Home}/src");
        harness.Server.AddDirectory($"{Home}/docs");
        harness.Server.AddFile($"{Home}/readme.md", "hi"u8.ToArray());
        harness.Server.AddSymbolicLink($"{Home}/current", $"{Home}/src");
        harness.Server.AddSymbolicLink($"{Home}/notes", $"{Home}/readme.md");

        RemoteSubdirectoryNames result = await harness.Sftp.ListSubdirectoryNamesAsync(Home, 100);

        CollectionAssert.AreEquivalent(new[] { "src", "docs", "current" }, result.Names.ToArray());
        Assert.IsFalse(result.Truncated);
        Assert.AreEqual(0, harness.Server.OpenHandleCount, "列完要关目录句柄");
    }

    [TestMethod]
    public async Task StopsAtTheEntryLimit_AndClosesTheHandle()
    {
        await using Harness harness = await Harness.StartAsync();
        for (int i = 0; i < 40; i++)
        {
            harness.Server.AddDirectory($"{Home}/d{i:00}");
        }

        RemoteSubdirectoryNames result = await harness.Sftp.ListSubdirectoryNamesAsync(Home, 5);

        Assert.IsTrue(result.Truncated);
        Assert.HasCount(5, result.Names);
        // 每批 2 项:看满 5 项、确认还有第 6 项只要 3 批左右,外加一批预取 —— 远少于读完 40 项要的 20 批。
        Assert.IsLessThan(8, harness.Server.ReadDirRequests, "到上限就该停,不再继续 READDIR");
        await WaitUntilAsync(() => harness.Server.OpenHandleCount == 0);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }
        Assert.IsTrue(condition());
    }

    /// <summary>握手 → 认证 → 通道 → SFTP 全在内存里跑。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly TestSshServer _server;
        private readonly TestChannelServer _channelServer;
        private readonly Task _serverChannels;
        private readonly SshConnection _connection;
        private readonly CancellationTokenSource _cts;

        private Harness(TestSshServer server, TestChannelServer channelServer, Task serverChannels,
            SshConnection connection, TestSftpServer sftpServer, VelaSftpClientWrapper sftp, CancellationTokenSource cts)
        {
            _server = server;
            _channelServer = channelServer;
            _serverChannels = serverChannels;
            _connection = connection;
            Server = sftpServer;
            Sftp = sftp;
            _cts = cts;
        }

        public TestSftpServer Server { get; }

        public VelaSftpClientWrapper Sftp { get; }

        public static async Task<Harness> StartAsync()
        {
            (InMemoryDuplexStream clientStream, InMemoryDuplexStream serverStream) = InMemoryTransport.CreatePair();
            TestSshServer server = new(serverStream);
            SshPacketTransport clientTransport = new(clientStream);
            CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

            Task<TestSshServerHandshake> serverHandshake = server.HandshakeAsync(cts.Token);
            SshVersionExchangeResult versions = await SshVersionExchange.ExchangeAsync(clientTransport, cancellationToken: cts.Token);
            SshKeyExchangeRunner runner = new(clientTransport, SshAlgorithmSet.Default, new DangerousAcceptAnyHostKeyPolicy());
            SshKeyExchangeResult kex = await runner.RunAsync(versions, "test.invalid", 22, cancellationToken: cts.Token);
            TestSshServerHandshake handshake = await serverHandshake;

            TestAuthServer authServer = new(server.Transport, handshake.ExchangeHash, new TestAuthPolicy { AcceptPassword = "hunter2" });
            Task<bool> serverAuth = authServer.RunAsync(cts.Token);
            SshAuthenticator authenticator = new(clientTransport, "joe", kex.SessionId);
            await authenticator.AuthenticateAsync([new PasswordCredential("hunter2")], cts.Token);
            await serverAuth;

            TestSftpServer sftpServer = new(new TestSftpOptions { WorkingDirectory = Home });
            TestChannelServer channelServer = new(server.Transport, new TestChannelScript { SubsystemHandler = sftpServer.RunAsync });
            Task serverChannels = channelServer.RunAsync(cts.Token);
            SshConnection connection = new(clientTransport, kex);
            connection.Start();
            var sftp = new VelaSftpClientWrapper(ct => SftpFileSystem.ConnectAsync(connection, null, ct));
            await sftp.ConnectAsync(cts.Token);
            return new Harness(server, channelServer, serverChannels, connection, sftpServer, sftp, cts);
        }

        public async ValueTask DisposeAsync()
        {
            await Sftp.DisposeAsync();
            await _cts.CancelAsync();
            await _connection.DisposeAsync();
            try
            {
                await _serverChannels;
            }
            catch (Exception)
            {
                // 收尾时被取消是预期的。
            }
            _channelServer.Dispose();
            await _server.DisposeAsync();
            _cts.Dispose();
        }
    }
}
