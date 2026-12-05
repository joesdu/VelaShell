using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using VelaShell.Core.Models;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.Keys;
using VelaShell.Ssh.Transport;

namespace VelaShell.Core.Tests.Ssh;

/// <summary>
/// 「自动加载密钥到 Agent」(<see cref="SshAgentKeyLoader" />):什么时候加、加过的不再加、
/// agent 出任何问题都只是「没加上」,不抛到连接那边去。
/// </summary>
/// <remarks>
/// 报文层面对不对(私钥字段顺序、约束编码)由 SSH 库的 <c>AgentAddIdentityTests</c> 盯着,
/// 这里的假 agent 只数请求、不解析私钥。
/// </remarks>
[TestClass]
[TestCategory("Ssh")]
public sealed class SshAgentKeyLoaderTests
{
    /// <summary>只懂「列身份」与「加钥」两条请求的假 agent。</summary>
    private sealed class FakeAgent
    {
        private readonly List<byte[]> _blobs = [];

        public int AddRequests { get; private set; }

        public bool RejectAdditions { get; init; }

        public void Hold(InMemorySshSigner key) => _blobs.Add(key.PublicKey.Blob.ToArray());

        public void Hold(byte[] blob) => _blobs.Add(blob);

        /// <summary>最近一次加钥报文里的密钥类型串。</summary>
        public string? LastAddedKeyType { get; private set; }

        public ValueTask<SshAgentClient> ConnectAsync(CancellationToken cancellationToken)
        {
            // 令牌只管「连」这一步(同真的连接);连上之后就交给连接自己的生命周期。
            cancellationToken.ThrowIfCancellationRequested();
            (InMemoryDuplexStream ours, InMemoryDuplexStream theirs) = InMemoryTransport.CreatePair();
            // 服务端跟着连接走,不跟着调用方的令牌走:客户端释放时流会读到结尾。
            _ = Task.Run(() => ServeAsync(theirs, CancellationToken.None), CancellationToken.None);
            return ValueTask.FromResult(SshAgentClient.FromStream(ours, "(假 agent)"));
        }

        private async Task ServeAsync(Stream stream, CancellationToken cancellationToken)
        {
            byte[] header = new byte[4];
            try
            {
                while (true)
                {
                    await stream.ReadExactlyAsync(header, cancellationToken);
                    byte[] request = new byte[BinaryPrimitives.ReadUInt32BigEndian(header)];
                    await stream.ReadExactlyAsync(request, cancellationToken);

                    byte[] response = request[0] switch
                    {
                        11 => Identities(),
                        17 or 25 => Add(request),
                        _ => [5],
                    };

                    BinaryPrimitives.WriteUInt32BigEndian(header, (uint)response.Length);
                    await stream.WriteAsync(header, cancellationToken);
                    await stream.WriteAsync(response, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException)
            {
                // 客户端走了。
            }
        }

        /// <summary>最近一次加钥报文的消息号:17 不带约束,25 带约束。</summary>
        public byte? LastAddMessage { get; private set; }

        private byte[] Add(byte[] request)
        {
            AddRequests++;
            LastAddMessage = request[0];
            int typeLength = (int)BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(1));
            LastAddedKeyType = Encoding.ASCII.GetString(request, 5, typeLength);
            return RejectAdditions ? [5] : [6];
        }

        private byte[] Identities()
        {
            ArrayBufferWriter<byte> buffer = new();
            Write(buffer, [12]);
            WriteUInt32(buffer, (uint)_blobs.Count);
            foreach (byte[] blob in _blobs)
            {
                WriteUInt32(buffer, (uint)blob.Length);
                Write(buffer, blob);
                byte[] comment = Encoding.UTF8.GetBytes("held");
                WriteUInt32(buffer, (uint)comment.Length);
                Write(buffer, comment);
            }
            return buffer.WrittenSpan.ToArray();
        }

        private static void WriteUInt32(ArrayBufferWriter<byte> buffer, uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buffer.GetSpan(4), value);
            buffer.Advance(4);
        }

        private static void Write(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> bytes) => buffer.Write(bytes);
    }

    [TestMethod]
    public async Task AddsTheKeyWhenTheAgentDoesNotHoldIt()
    {
        FakeAgent agent = new();
        using var key = InMemorySshSigner.GenerateEd25519();

        SshAgentKeyLoader.Outcome outcome = await SshAgentKeyLoader.AddAsync(key, "~/.ssh/id_ed25519", agent.ConnectAsync);

        Assert.AreEqual(SshAgentKeyLoader.Outcome.Added, outcome);
        Assert.AreEqual(1, agent.AddRequests);
    }

    /// <summary>
    /// 「只许用于登录加它的那台主机」:约束是一跳 —— 从本机出发、以连接的用户名登到这台主机,按这次核实过的主机钥认;
    /// 主机名不合约束写法时拼不出约束(调用方就不加这把钥)。
    /// </summary>
    [TestMethod]
    public void DestinationConstraint_IsOneHopFromHereToTheVerifiedHostKey()
    {
        using var hostKey = InMemorySshSigner.GenerateEd25519();
        ConnectionInfo info = new() { Host = "prod.example.com", Port = 22, Username = "deploy", AuthMethod = AuthMethod.PrivateKey };

        SshAgentKeyConstraints? constraints = SshAgentKeyLoader.DestinationConstraint(info, hostKey.PublicKey);

        Assert.IsNotNull(constraints);
        SshAgentHop hop = constraints.AllowedHops!.Single();
        Assert.IsNull(hop.Via, "从本机出发");
        Assert.AreEqual("deploy", hop.UserName);
        Assert.AreEqual("prod.example.com", hop.Destination.Name);
        Assert.IsTrue(hop.Destination.HostKeys.Single().Blob.Span.SequenceEqual(hostKey.PublicKey.Blob.Span));
        Assert.IsNull(constraints.Lifetime);
        Assert.IsFalse(constraints.IsConfirmationRequired);

        Assert.IsNull(SshAgentKeyLoader.DestinationConstraint(
            new ConnectionInfo { Host = "bad host", Port = 22, Username = "deploy", AuthMethod = AuthMethod.PrivateKey }, hostKey.PublicKey), "主机名带空白:拼不出约束");
    }

    /// <summary>带约束加钥发的是 25 号;agent 拒收时报「没加上」,而且绝不去掉约束再加一次。</summary>
    [TestMethod]
    public async Task ConstrainedAdd_IsNeverRetriedWithoutTheConstraint()
    {
        FakeAgent agent = new() { RejectAdditions = true };
        using var key = InMemorySshSigner.GenerateEd25519();
        using var hostKey = InMemorySshSigner.GenerateEd25519();
        ConnectionInfo info = new() { Host = "prod.example.com", Port = 22, Username = "deploy", AuthMethod = AuthMethod.PrivateKey };
        SshAgentKeyConstraints constraints = SshAgentKeyLoader.DestinationConstraint(info, hostKey.PublicKey)!;

        SshAgentKeyLoader.Outcome outcome = await SshAgentKeyLoader.AddAsync(key, "~/.ssh/id_ed25519", agent.ConnectAsync, constraints);

        Assert.AreEqual(SshAgentKeyLoader.Outcome.Failed, outcome);
        Assert.AreEqual(1, agent.AddRequests, "被拒之后不去掉约束重加");
        Assert.AreEqual((byte)25, agent.LastAddMessage);
    }

    /// <summary>每连一次就往 agent 里写一次私钥没有必要:先列一遍,有了就不加。</summary>
    [TestMethod]
    public async Task SkipsAKeyTheAgentAlreadyHolds()
    {
        FakeAgent agent = new();
        using var key = InMemorySshSigner.GenerateEd25519();
        using var other = InMemorySshSigner.GenerateEd25519();
        agent.Hold(other);
        agent.Hold(key);

        SshAgentKeyLoader.Outcome outcome = await SshAgentKeyLoader.AddAsync(key, "k", agent.ConnectAsync);

        Assert.AreEqual(SshAgentKeyLoader.Outcome.AlreadyPresent, outcome);
        Assert.AreEqual(0, agent.AddRequests);
    }

    [TestMethod]
    public async Task AnAgentThatRefusesIsReportedNotThrown()
    {
        FakeAgent agent = new() { RejectAdditions = true };
        using var key = InMemorySshSigner.GenerateEd25519();

        SshAgentKeyLoader.Outcome outcome = await SshAgentKeyLoader.AddAsync(key, "k", agent.ConnectAsync);

        Assert.AreEqual(SshAgentKeyLoader.Outcome.Failed, outcome);
        Assert.AreEqual(1, agent.AddRequests);
    }

    /// <summary>agent 没在跑是最常见的情形(Windows 上服务默认不启动),不能因此抛出。</summary>
    [TestMethod]
    public async Task AnUnreachableAgentIsReportedNotThrown()
    {
        using var key = InMemorySshSigner.GenerateEd25519();

        SshAgentKeyLoader.Outcome notRunning = await SshAgentKeyLoader.AddAsync(
            key, "k", _ => throw new SshAgentException(SshFailureReason.AgentUnavailable, "连不上"));
        SshAgentKeyLoader.Outcome timedOut = await SshAgentKeyLoader.AddAsync(
            key, "k", _ => throw new OperationCanceledException());

        Assert.AreEqual(SshAgentKeyLoader.Outcome.Failed, notRunning);
        Assert.AreEqual(SshAgentKeyLoader.Outcome.Failed, timedOut);
    }

    /// <summary>
    /// 意料之外的异常同样只报失败、不抛:调用方是丢进 Task.Run 不等的,抛出去就成了没人观察的任务异常。
    /// 曾经只接 agent / 取消 / IO / 已释放这几种。
    /// </summary>
    [TestMethod]
    public async Task AnUnexpectedFailureIsReportedNotThrown()
    {
        using var key = InMemorySshSigner.GenerateEd25519();

        SshAgentKeyLoader.Outcome outcome = await SshAgentKeyLoader.AddAsync(
            key, "k", _ => throw new InvalidOperationException("连接器里的意外"));

        Assert.AreEqual(SshAgentKeyLoader.Outcome.Failed, outcome);
    }

    /// <summary>
    /// 证书登录:给出的是证书签名器,加进 agent 的是「证书 + 私钥」(17 报文里的类型串是证书的),
    /// agent 里已有这张证书时不再加。样本是真 ssh-keygen 签的那一份(借 SSH 库测试的 Keys/Fixtures)。
    /// </summary>
    [TestMethod]
    public async Task CertificateLoginAddsTheCertificateTogetherWithItsKey()
    {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        InMemorySshSigner key = await SshPrivateKeyFile.LoadAsync(Path.Combine(fixtures, "cert-ed25519"));
        OpenSshCertificate certificate = await OpenSshCertificate.LoadAsync(Path.Combine(fixtures, "cert-ed25519-cert.pub"));
        using var signer = SshCertificateSigner.Create(certificate, key);
        ConnectionInfo info = new()
        {
            Host = "h",
            Username = "u",
            AuthMethod = AuthMethod.Certificate,
            PrivateKeyPath = "C:/keys/id_ed25519",
        };

        Assert.IsTrue(SshAgentKeyLoader.TryGetKeyToAdd(info, [new PublicKeyCredential(signer)], out ISshSigner offered, out string comment));
        Assert.AreSame(signer, offered);
        Assert.AreEqual("C:/keys/id_ed25519", comment);

        FakeAgent agent = new();
        Assert.AreEqual(SshAgentKeyLoader.Outcome.Added, await SshAgentKeyLoader.AddAsync(signer, comment, agent.ConnectAsync));
        Assert.AreEqual("ssh-ed25519-cert-v01@openssh.com", agent.LastAddedKeyType);

        agent.Hold(signer.PublicKey.Blob.ToArray());
        Assert.AreEqual(SshAgentKeyLoader.Outcome.AlreadyPresent, await SshAgentKeyLoader.AddAsync(signer, comment, agent.ConnectAsync));
    }

    [TestMethod]
    public void OnlyKeyAndCertificateAuthenticationOfferAKey()
    {
        using var key = InMemorySshSigner.GenerateEd25519();
        ConnectionInfo privateKey = new()
        {
            Host = "h",
            Username = "u",
            AuthMethod = AuthMethod.PrivateKey,
            PrivateKeyPath = "C:/keys/id_ed25519",
        };

        Assert.IsTrue(SshAgentKeyLoader.TryGetKeyToAdd(
            privateKey, [new PublicKeyCredential(key, "C:/keys/id_ed25519")], out ISshSigner offered, out string comment));
        Assert.AreSame(key, offered);
        Assert.AreEqual("C:/keys/id_ed25519", comment, "注释写私钥文件路径,与 ssh-add 一致");

        // 钥后面跟着一条 keyboard-interactive(钥 + 动态码的第二步)时照样认得出那把钥 ——
        // 曾经按「恰好一条凭据」匹配,接上动态码之后「自动加钥」会静默失效。
        KeyboardInteractiveCredential secondFactor = new((_, _) => ValueTask.FromResult<IReadOnlyList<string>>([]));
        Assert.IsTrue(SshAgentKeyLoader.TryGetKeyToAdd(
            privateKey, [new PublicKeyCredential(key, "C:/keys/id_ed25519"), secondFactor], out offered, out _));
        Assert.AreSame(key, offered);

        // 密码:没有钥。
        ConnectionInfo password = new() { Host = "h", Username = "u", AuthMethod = AuthMethod.Password };
        Assert.IsFalse(SshAgentKeyLoader.TryGetKeyToAdd(password, [new PasswordCredential("pw")], out _, out _));
    }

    /// <summary>
    /// 系统密钥库配了证书时凭据也是一个证书签名器,但钥在密钥库里导不出来:照样不往 agent 里加
    /// (按认证方式判断,而不是看签名器长什么样)。这里拿 ssh-keygen 签的样本站在密钥库那把钥的位置上。
    /// </summary>
    [TestMethod]
    public async Task KeyStoreAuthenticationWithACertificateOffersNoKey()
    {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        InMemorySshSigner key = await SshPrivateKeyFile.LoadAsync(Path.Combine(fixtures, "cert-ed25519"));
        OpenSshCertificate certificate = await OpenSshCertificate.LoadAsync(Path.Combine(fixtures, "cert-ed25519-cert.pub"));
        using var signer = SshCertificateSigner.Create(certificate, key);
        ConnectionInfo info = new()
        {
            Host = "h",
            Username = "u",
            AuthMethod = AuthMethod.KeyStore,
            KeyStoreKey = new SystemKeyReference { Provider = SystemKeyReference.PlatformProvider, KeyName = "deploy" },
            CertificatePath = "C:/certs/deploy-cert.pub",
        };

        Assert.IsFalse(SshAgentKeyLoader.TryGetKeyToAdd(info, [new PublicKeyCredential(signer, info.CertificatePath)], out _, out _));
    }
}
