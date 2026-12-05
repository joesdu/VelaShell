using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.Transport;

namespace VelaShell.Infrastructure.Tests.Ssh;

/// <summary>
/// 「经 TLS 连接」(<see cref="SshTlsHop" />)对着本机环回上一个用自签证书的 TLS 服务端:
/// 没钉指纹按系统规则拒绝、报错里带证书指纹;钉对了指纹放行;钉错了说「对不上」;对方不说 TLS 时如实报握手失败。
/// </summary>
[TestClass]
public sealed class SshTlsHopTests
{
    [TestMethod]
    public async Task SelfSignedCertificate_IsRefusedWithoutPin_AndTheErrorCarriesItsFingerprint()
    {
        using X509Certificate2 certificate = SelfSigned("tls.velashell.test");
        await using TlsServer server = TlsServer.Start(certificate);
        SshTlsHop hop = SshTlsHop.For(Info(server.Port, new SshSessionOptions { TlsTunnel = true }))!;

        SshConnectException failure = await Assert.ThrowsExactlyAsync<SshConnectException>(() => DialAsync(hop, server.Port));

        Assert.IsTrue(SshTlsHop.IsHandshakeFailure(failure), failure.ToString());
        SshConnectException described = hop.Describe(failure);
        Assert.AreEqual(SshFailureReason.TlsFailed, described.Reason);
        Assert.Contains(TlsCertificatePin.Format(SHA256.HashData(certificate.RawData)), described.Message);
        Assert.Contains(Strings.Get("SshErr_TlsChainUntrusted"), described.Message);
    }

    [TestMethod]
    public async Task PinnedFingerprint_AcceptsThatCertificate_RegardlessOfChainAndName()
    {
        using X509Certificate2 certificate = SelfSigned("other-name.velashell.test");
        await using TlsServer server = TlsServer.Start(certificate);
        string pin = "SHA256:" + Convert.ToBase64String(SHA256.HashData(certificate.RawData)).TrimEnd('=');
        SshTlsHop hop = SshTlsHop.For(Info(server.Port, new SshSessionOptions { TlsTunnel = true, TlsCertificateFingerprint = pin }))!;

        await using Stream stream = await DialAsync(hop, server.Port);

        Assert.IsInstanceOfType<SslStream>(stream);
        await stream.WriteAsync("SSH-2.0-test\r\n"u8.ToArray());
        await stream.FlushAsync();
        Assert.AreEqual("SSH-2.0-test", await server.ReceivedLineAsync);
    }

    [TestMethod]
    public async Task WrongPin_IsReportedAsAMismatch_WithTheFingerprintThePeerPresented()
    {
        using X509Certificate2 certificate = SelfSigned("tls.velashell.test");
        await using TlsServer server = TlsServer.Start(certificate);
        string wrong = TlsCertificatePin.Format(new byte[32]);
        SshTlsHop hop = SshTlsHop.For(Info(server.Port, new SshSessionOptions { TlsTunnel = true, TlsCertificateFingerprint = wrong }))!;

        SshConnectException failure = await Assert.ThrowsExactlyAsync<SshConnectException>(() => DialAsync(hop, server.Port));
        string message = hop.Describe(failure).Message;

        string presented = TlsCertificatePin.Format(SHA256.HashData(certificate.RawData));
        Assert.AreEqual(Strings.Format("SshErr_TlsPinMismatch", $"127.0.0.1:{server.Port}", presented), message);
    }

    [TestMethod]
    public async Task PeerThatDoesNotSpeakTls_IsAHandshakeFailure_WithoutAFingerprint()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serve = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream raw = client.GetStream();
            await raw.WriteAsync("SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray());
            await Task.Delay(200);
        });
        try
        {
            SshTlsHop hop = SshTlsHop.For(Info(port, new SshSessionOptions { TlsTunnel = true }))!;
            SshConnectException failure = await Assert.ThrowsExactlyAsync<SshConnectException>(() => DialAsync(hop, port));

            Assert.IsTrue(SshTlsHop.IsHandshakeFailure(failure), failure.ToString());
            string message = hop.Describe(failure).Message;
            Assert.StartsWith(Strings.Format("SshErr_TlsHandshakeFailed", $"127.0.0.1:{port}", "").TrimEnd(), message);
        }
        finally
        {
            listener.Stop();
            await serve.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }

    [TestMethod]
    public void TlsOff_GivesNoHop_AndAMalformedPinIsAConfigurationError()
    {
        Assert.IsNull(SshTlsHop.For(Info(22, null)));
        Assert.IsNull(SshTlsHop.For(Info(22, new SshSessionOptions { TlsCertificateFingerprint = "zz" })), "TLS 关着时指纹不起作用");

        SshConnectException bad = Assert.ThrowsExactly<SshConnectException>(
            () => SshTlsHop.For(Info(22, new SshSessionOptions { TlsTunnel = true, TlsCertificateFingerprint = "zz" })));
        Assert.AreEqual(SshFailureReason.InvalidConfiguration, bad.Reason);
    }

    private static ConnectionInfo Info(int port, SshSessionOptions? ssh) => new() { Host = "127.0.0.1", Port = port, Username = "u", AuthMethod = AuthMethod.Password, Ssh = ssh };

    private static async Task<Stream> DialAsync(SshTlsHop hop, int port)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        return await hop.Wrap(DialerChain.Tcp).DialAsync(SshDialTarget.Direct("127.0.0.1", port), timeout.Token);
    }

    private static X509Certificate2 SelfSigned(string name)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder san = new();
        san.AddDnsName(name);
        request.CertificateExtensions.Add(san.Build());
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // SslStream 在 Windows 上要能导出私钥的证书,从 PFX 重新载入一次。
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    /// <summary>环回上的一次性 TLS 服务端:收一条连接、握 TLS、读一行。</summary>
    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _serve;
        private readonly TaskCompletionSource<string> _line = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TlsServer(X509Certificate2 certificate)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serve = Task.Run(() => ServeAsync(certificate));
        }

        public int Port { get; }

        public Task<string> ReceivedLineAsync => _line.Task.WaitAsync(TimeSpan.FromSeconds(20));

        public static TlsServer Start(X509Certificate2 certificate) => new(certificate);

        private async Task ServeAsync(X509Certificate2 certificate)
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                await using SslStream tls = new(client.GetStream());
                await tls.AuthenticateAsServerAsync(certificate);
                using StreamReader reader = new(tls);
                _line.TrySetResult(await reader.ReadLineAsync() ?? "");
            }
            catch (Exception ex)
            {
                _line.TrySetException(ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _serve.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }
}
