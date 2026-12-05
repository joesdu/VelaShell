// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 被测规格: velashell-docs/zh/ssh/spec/04-authentication.md §10（gssapi-with-mic，RFC 4462 §3）
//
// 安全上下文换成按剧本回放的假货（FakeGssApiContext），服务端一侧由每条用例的剧本逐条发、逐条收（TestGssApiExchange）。
// 最值得看的几条：MIC 的输入逐字节核对（session_id 带长度前缀）；本机第一个令牌生成不出来时根本不发请求；
// 上下文建立了却没有双向认证 / 完整性时本机放弃、绝不发 EXCHANGE_COMPLETE（63）。

using System.Buffers.Binary;
using System.Text;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Crypto;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Protocol;
using VelaShell.Ssh.Session;
using VelaShell.Ssh.Tests.TestKit;
using VelaShell.Ssh.Transport;

namespace VelaShell.Ssh.Tests.Auth;

[TestClass]
[TestCategory("Auth")]
public sealed class GssApiAuthenticationTests
{
    private const string Gss = SshProtocolNames.AuthGssApiWithMic;

    private sealed record GssRun(
        SshAuthenticationResult? Result,
        SshException? Error,
        TestAuthObservation Observation,
        Exception? ServerFault,
        List<GssApiContextOptions> ContextRequests,
        byte[] SessionId)
    {
        public SshAuthenticationResult Succeeded =>
            Result ?? throw new AssertFailedException(
                $"认证本应成功，却失败了：{Error?.Message}{Environment.NewLine}{(Error as SshAuthenticationException)?.DescribeAttempts()}");

        public SshAuthenticationException Exhausted =>
            Error as SshAuthenticationException ?? throw new AssertFailedException($"本应以「方法用尽」失败，实际：{Error?.GetType().Name} {Error?.Message}");

        public SshProtocolException ProtocolError =>
            Error as SshProtocolException ?? throw new AssertFailedException($"本应是协议错误，实际：{Error?.GetType().Name} {Error?.Message}");

        public TestGssApiExchange Exchange => Observation.GssApiExchanges.Single();
    }

    /// <summary>握手 + 认证，两侧都收工。服务端剧本里的异常收进 <see cref="GssRun.ServerFault"/>，不打断用例。</summary>
    private static async Task<GssRun> RunAsync(
        IReadOnlyList<SshCredential> credentials,
        TestAuthPolicy policy,
        Func<GssApiContextOptions, IGssApiSecurityContext> contextFactory,
        string? targetHostName = "dial.example",
        string userName = "joe")
    {
        (InMemoryDuplexStream clientStream, InMemoryDuplexStream serverStream) = InMemoryTransport.CreatePair();

        await using TestSshServer server = new(serverStream);
        SshPacketTransport clientTransport = new(clientStream);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        List<GssApiContextOptions> requests = [];

        try
        {
            Task<TestSshServerHandshake> serverHandshake = server.HandshakeAsync(cts.Token);
            SshVersionExchangeResult versions = await SshVersionExchange.ExchangeAsync(clientTransport, cancellationToken: cts.Token);
            SshKeyExchangeRunner runner = new(clientTransport, SshAlgorithmSet.Default, new DangerousAcceptAnyHostKeyPolicy());
            SshKeyExchangeResult kex = await runner.RunAsync(versions, "test.invalid", 22, cancellationToken: cts.Token);
            TestSshServerHandshake handshake = await serverHandshake;

            TestAuthServer authServer = new(server.Transport, handshake.ExchangeHash, policy);
            Task<bool> serverAuth = authServer.RunAsync(cts.Token);

            SshAuthenticator authenticator = new(clientTransport, userName, kex.SessionId)
            {
                TargetHostName = targetHostName,
                GssApiContextFactory = options =>
                {
                    requests.Add(options);
                    return contextFactory(options);
                },
            };

            SshAuthenticationResult? result = null;
            SshException? error = null;
            try
            {
                result = await authenticator.AuthenticateAsync(credentials, cts.Token);
            }
            catch (SshException ex)
            {
                error = ex;
            }

            await clientTransport.DisposeAsync();
            Exception? serverFault = null;
            try
            {
                _ = await serverAuth;
            }
            catch (Exception ex)
            {
                serverFault = ex;
            }

            return new GssRun(result, error, authServer.Observation, serverFault, requests, kex.SessionId);
        }
        finally
        {
            await clientTransport.DisposeAsync();
        }
    }

    private static TestAuthPolicy Policy(Func<TestGssApiExchange, CancellationToken, Task<bool>> script) => new()
    {
        OfferedMethods = [Gss, SshProtocolNames.AuthPassword],
        RequiredMethods = [Gss],
        GssApi = script,
    };

    /// <summary>标准的一个来回：回 RESPONSE、收第一个令牌、回一个令牌、收 MIC。</summary>
    private static async Task<(byte[] FirstToken, byte[] Mic)> StandardRoundAsync(TestGssApiExchange x, CancellationToken ct)
    {
        await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
        byte[] first = await x.ExpectTokenAsync(ct);
        await x.SendTokenAsync([0x09, 0x09], ct);
        byte[] mic = await x.ExpectMicAsync(ct);
        return (first, mic);
    }

    /// <summary>独立于实现、按 RFC 4462 §3.5 手拼的 MIC 输入。</summary>
    private static byte[] ExpectedMicInput(byte[] sessionId, string userName)
    {
        List<byte> bytes = [];
        void String(byte[] value)
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
            bytes.AddRange(length);
            bytes.AddRange(value);
        }

        String(sessionId);
        bytes.Add(50);   // SSH_MSG_USERAUTH_REQUEST
        String(Encoding.UTF8.GetBytes(userName));
        String("ssh-connection"u8.ToArray());
        String("gssapi-with-mic"u8.ToArray());
        return [.. bytes];
    }

    private static SshAuthAttempt GssAttempt(IReadOnlyList<SshAuthAttempt> attempts) => attempts.Last(a => a.Method == Gss);

    private static void AssertKinds(SshAuthAttempt attempt, params SshAuthDetailKind[] kinds)
    {
        Assert.AreSequenceEqual(kinds, attempt.Details.Select(static d => d.Kind).ToArray(), $"记录的说明种类不对：{attempt.Detail}");
        Assert.AreEqual(SshAuthDetail.Render(attempt.Details), attempt.Detail);
    }

    // ------------------------------------------------------------ 成功路径

    [TestMethod]
    public async Task 一个来回之后发出逐字节正确的MIC并成功()
    {
        FakeGssApiContext context = new(FakeGssApiContext.Continue(1, 2, 3), FakeGssApiContext.Complete());
        byte[]? firstToken = null;
        byte[]? mic = null;

        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            (firstToken, mic) = await StandardRoundAsync(x, ct);
            return true;
        }), _ => context, userName: "张三");

        Assert.AreEqual(Gss, run.Succeeded.Method);
        Assert.IsNull(run.ServerFault);

        // 请求：恰好一个机制，Kerberos V5 的 DER 编码。
        Assert.AreEqual(1u, run.Exchange.MechanismCount);
        Assert.AreSequenceEqual(TestGssApiExchange.KerberosOid, run.Exchange.Mechanisms.Single());

        // 第一个令牌是请求之前在本机生成的那个；服务端的令牌原样喂进了上下文。
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3 }, firstToken!);
        Assert.HasCount(2, context.Incoming);
        Assert.IsEmpty(context.Incoming[0], "第一步喂的是空令牌");
        Assert.AreSequenceEqual((byte[])[9, 9], context.Incoming[1]);

        // MIC 的输入：带长度前缀的 session_id ‖ 50 ‖ 用户名 ‖ "ssh-connection" ‖ "gssapi-with-mic"。
        byte[] expected = ExpectedMicInput(run.SessionId, "张三");
        Assert.AreSequenceEqual(expected, context.MicInputs.Single());
        Assert.AreSequenceEqual(FakeGssApiContext.MicOf(expected), mic!, "服务端收到的 MIC 应当是对那段输入算的");

        // 只发了令牌与 MIC，从不发 63 / 64。
        Assert.AreSequenceEqual((List<byte>)[61, 66], run.Exchange.ClientMessageNumbers);
        Assert.IsTrue(context.Disposed, "上下文用完要释放");

        SshAuthAttempt attempt = GssAttempt(run.Succeeded.Attempts);
        Assert.AreEqual(SshAuthOutcome.Success, attempt.Outcome);
        Assert.AreEqual("Kerberos", attempt.CredentialLabel);
    }

    [TestMethod]
    public async Task 第一步就建立的上下文在RESPONSE之后连发令牌与MIC()
    {
        FakeGssApiContext context = new(FakeGssApiContext.Complete(7));
        byte[]? mic = null;

        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            mic = await x.ExpectMicAsync(ct);
            return true;
        }), _ => context);

        Assert.AreEqual(Gss, run.Succeeded.Method);
        Assert.AreSequenceEqual(FakeGssApiContext.MicOf(ExpectedMicInput(run.SessionId, "joe")), mic!);
    }

    // ------------------------------------------------------------ 本机生成不出第一个令牌

    [TestMethod]
    public async Task 第一个令牌生成不出来时记为SkippedNoMaterial且不发请求()
    {
        GssRun run = await RunAsync(
            [new GssApiCredential(), new PasswordCredential("pw")],
            new TestAuthPolicy
            {
                OfferedMethods = [Gss, SshProtocolNames.AuthPassword],
                RequiredMethods = [SshProtocolNames.AuthPassword],
                AcceptPassword = "pw",
                GssApi = (_, _) => throw new InvalidOperationException("不该收到 gssapi-with-mic 请求"),
            },
            _ => new FakeGssApiContext(FakeGssApiContext.Fail("本机没有可用的 Kerberos 票据")));

        Assert.AreEqual(SshProtocolNames.AuthPassword, run.Succeeded.Method);
        Assert.AreSequenceEqual([SshProtocolNames.AuthNone, SshProtocolNames.AuthPassword], run.Observation.RequestedMethods);
        Assert.IsEmpty(run.Observation.GssApiExchanges);

        SshAuthAttempt attempt = GssAttempt(run.Succeeded.Attempts);
        Assert.AreEqual(SshAuthOutcome.SkippedNoMaterial, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiUnavailable);
        Assert.Contains("本机没有可用的 Kerberos 票据", attempt.Detail!);
    }

    [TestMethod]
    public async Task 建不了上下文或第一个令牌为空时同样不发请求()
    {
        foreach (Func<GssApiContextOptions, IGssApiSecurityContext> factory in new Func<GssApiContextOptions, IGssApiSecurityContext>[]
                 {
                     _ => throw new PlatformNotSupportedException("这个平台没有 GSSAPI 库"),
                     _ => new FakeGssApiContext(FakeGssApiContext.Continue()),
                 })
        {
            GssRun run = await RunAsync([new GssApiCredential()], Policy((_, _) => Task.FromResult(true)), factory);

            Assert.AreEqual(SshFailureReason.AuthenticationMethodExhausted, run.Exhausted.Reason);
            Assert.IsEmpty(run.Observation.GssApiExchanges);
            SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
            Assert.AreEqual(SshAuthOutcome.SkippedNoMaterial, attempt.Outcome);
            AssertKinds(attempt, SshAuthDetailKind.GssApiUnavailable);
        }
    }

    [TestMethod]
    public async Task 不知道主机名时不建上下文()
    {
        GssRun run = await RunAsync(
            [new GssApiCredential()], Policy((_, _) => Task.FromResult(true)),
            _ => throw new InvalidOperationException("不该建上下文"), targetHostName: null);

        Assert.IsEmpty(run.ContextRequests);
        SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
        Assert.AreEqual(SshAuthOutcome.SkippedNoMaterial, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiUnavailable);
    }

    // ------------------------------------------------------------ 服务端拒绝 / 违规

    [TestMethod]
    public async Task 请求之后直接FAILURE记为机制被拒()
    {
        GssRun run = await RunAsync(
            [new GssApiCredential()], Policy((_, _) => Task.FromResult(false)),
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)));

        Assert.AreEqual(SshFailureReason.AuthenticationMethodExhausted, run.Exhausted.Reason);
        SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
        Assert.AreEqual(SshAuthOutcome.Failure, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiMechanismRefused);
        Assert.IsEmpty(run.Exchange.ClientMessageNumbers, "服务端没回 RESPONSE，客户端不该发令牌");
    }

    [TestMethod]
    public async Task RESPONSE里的OID不是我们给的那个是协议错误()
    {
        byte[] spnego = [0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(spnego, ct);
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
        Assert.IsEmpty(run.Exchange.ClientMessageNumbers);
    }

    [TestMethod]
    public async Task 交错的GSSAPI_ERROR逐条记下_清洗并截到4KiB()
    {
        string longText = new('中', 2000);   // 6000 字节 UTF-8，截到 4 KiB 要截在字符边界上
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendErrorAsync("before\u001b[2J", ct);
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            await x.SendErrorAsync(longText, ct);
            await x.SendTokenAsync([2], ct);
            _ = await x.ExpectMicAsync(ct);
            return true;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        SshAuthAttempt attempt = GssAttempt(run.Succeeded.Attempts);
        AssertKinds(attempt, SshAuthDetailKind.GssApiServerError, SshAuthDetailKind.GssApiServerError);

        // 参数是对端原文（未清洗）；Detail 里的那一份清洗过。
        Assert.AreEqual("before\u001b[2J", attempt.Details[0].ServerText);
        Assert.DoesNotContain("\u001b", attempt.Detail!);
        Assert.Contains("before?[2J", attempt.Detail!);

        string truncated = attempt.Details[1].ServerText!;
        Assert.IsLessThanOrEqualTo(SshAuthenticator.MaxGssApiErrorTextBytes, Encoding.UTF8.GetByteCount(truncated));
        Assert.AreEqual(new string('中', SshAuthenticator.MaxGssApiErrorTextBytes / 3), truncated, "应截在字符边界上，不留半个字符");
    }

    [TestMethod]
    public async Task 第17个服务端令牌是协议错误()
    {
        GssApiStepResult[] steps = [FakeGssApiContext.Continue(1), .. Enumerable.Repeat(FakeGssApiContext.Continue(), 16)];
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            for (int i = 0; i < SshAuthenticator.MaxGssApiTokens + 1; i++)
            {
                await x.SendTokenAsync([(byte)i], ct);
            }
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => new FakeGssApiContext(steps));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
        Assert.Contains($"{SshAuthenticator.MaxGssApiTokens}", run.ProtocolError.Message);
    }

    [TestMethod]
    public async Task 超过64KiB的令牌是协议错误()
    {
        byte[] oversized = new byte[1 + 4 + 3];
        oversized[0] = 61;
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(1), SshAuthenticator.MaxGssApiTokenBytes + 1);

        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            await x.SendRawAsync(oversized, ct);
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
        Assert.Contains($"{SshAuthenticator.MaxGssApiTokenBytes}", run.ProtocolError.Message);
    }

    [TestMethod]
    public async Task 第17个GSSAPI_ERROR是协议错误()
    {
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            for (int i = 0; i < SshAuthenticator.MaxGssApiErrors + 1; i++)
            {
                await x.SendErrorAsync($"error {i}", ct);
            }
            while (await x.ReadAsync(ct) is not null)
            {
            }
            return false;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
    }

    [TestMethod]
    public async Task 上下文建立之后再来令牌是协议错误()
    {
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            _ = await StandardRoundAsync(x, ct);
            await x.SendTokenAsync([3], ct);
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
    }

    [TestMethod]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(66)]
    [DataRow(70)]
    public async Task 交换期间不该出现的报文号是协议错误(int number)
    {
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            await x.SendRawAsync([(byte)number], ct);
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        Assert.AreEqual(SshFailureReason.ProtocolError, run.ProtocolError.Reason);
    }

    // ------------------------------------------------------------ 本机放弃

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task 没有双向认证或完整性时本机放弃且不发63也不发MIC(bool mutual, bool integrity)
    {
        FakeGssApiContext context = new(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete())
        {
            IsMutuallyAuthenticated = mutual,
            HasIntegrity = integrity,
        };
        byte[]? afterToken = [0xFF];

        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            await x.SendTokenAsync([2], ct);
            afterToken = await x.ReadAsync(ct);
            return false;
        }), _ => context);

        Assert.AreEqual(SshFailureReason.AuthenticationMethodExhausted, run.Exhausted.Reason);
        SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
        Assert.AreEqual(SshAuthOutcome.Failure, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiProtectionUnavailable);

        Assert.IsNull(afterToken, "客户端放弃之后不该再发任何 gssapi 报文");
        Assert.AreSequenceEqual((List<byte>)[61], run.Exchange.ClientMessageNumbers);
        Assert.IsEmpty(context.MicInputs);
        Assert.IsTrue(context.Disposed);
    }

    [TestMethod]
    public async Task 交换中途本机失败记为Failure且下一条凭据的应答不错位()
    {
        GssRun run = await RunAsync(
            [new GssApiCredential(), new PasswordCredential("pw")],
            new TestAuthPolicy
            {
                OfferedMethods = [Gss, SshProtocolNames.AuthPassword],
                RequiredMethods = [SshProtocolNames.AuthPassword],
                AcceptPassword = "pw",
                GssApi = async (x, ct) =>
                {
                    await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
                    _ = await x.ExpectTokenAsync(ct);
                    await x.SendErrorAsync("Unspecified GSS failure", ct);
                    await x.SendTokenAsync([2], ct);
                    // 客户端放弃这一轮，下一条就是 password 的请求（RFC 4252 §5：服务端放弃上一轮，只回新请求）。
                    byte[]? next = await x.ReadAsync(ct);
                    Assert.AreEqual((byte)SshMessageNumber.UserAuthRequest, next![0]);
                    return false;
                },
            },
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Fail("AP-REP 校验失败")));

        Assert.AreEqual(SshProtocolNames.AuthPassword, run.Succeeded.Method);
        Assert.IsNull(run.ServerFault);
        Assert.AreSequenceEqual([SshProtocolNames.AuthNone, Gss, SshProtocolNames.AuthPassword], run.Observation.RequestedMethods);

        SshAuthAttempt attempt = GssAttempt(run.Succeeded.Attempts);
        Assert.AreEqual(SshAuthOutcome.Failure, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiExchangeFailed, SshAuthDetailKind.GssApiServerError);
        Assert.Contains("AP-REP 校验失败", attempt.Detail!);
        Assert.Contains("Unspecified GSS failure", attempt.Detail!);
    }

    [TestMethod]
    public async Task 算MIC失败同样本机放弃()
    {
        FakeGssApiContext context = new(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete())
        {
            MicFailure = new InvalidOperationException("GSS_GetMIC 失败"),
        };

        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            await x.SendResponseAsync(TestGssApiExchange.KerberosOid, ct);
            _ = await x.ExpectTokenAsync(ct);
            await x.SendTokenAsync([2], ct);
            _ = await x.ReadAsync(ct);
            return false;
        }), _ => context);

        SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
        Assert.AreEqual(SshAuthOutcome.Failure, attempt.Outcome);
        AssertKinds(attempt, SshAuthDetailKind.GssApiExchangeFailed);
        Assert.AreSequenceEqual((List<byte>)[61], run.Exchange.ClientMessageNumbers);
    }

    [TestMethod]
    public async Task MIC被拒记为Failure()
    {
        GssRun run = await RunAsync([new GssApiCredential()], Policy(async (x, ct) =>
        {
            _ = await StandardRoundAsync(x, ct);
            return false;   // .k5login 不许这个主体
        }), _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        SshAuthAttempt attempt = GssAttempt(run.Exhausted.Attempts);
        Assert.AreEqual(SshAuthOutcome.Failure, attempt.Outcome);
        Assert.IsEmpty(attempt.Details);
    }

    // ------------------------------------------------------------ 部分成功

    [TestMethod]
    public async Task Kerberos作为第一步通过后重扫到口令()
    {
        GssRun run = await RunAsync(
            [new PasswordCredential("pw"), new GssApiCredential()],
            new TestAuthPolicy
            {
                OfferedMethods = [Gss],
                RequiredMethods = [Gss, SshProtocolNames.AuthPassword],
                AcceptPassword = "pw",
                GssApi = async (x, ct) =>
                {
                    _ = await StandardRoundAsync(x, ct);
                    return true;
                },
            },
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        Assert.AreEqual(SshProtocolNames.AuthPassword, run.Succeeded.Method);
        Assert.AreEqual(SshAuthOutcome.PartialSuccess, GssAttempt(run.Succeeded.Attempts).Outcome);
        Assert.AreSequenceEqual([SshProtocolNames.AuthNone, Gss, SshProtocolNames.AuthPassword], run.Observation.RequestedMethods);
    }

    [TestMethod]
    public async Task Kerberos作为第二步()
    {
        GssRun run = await RunAsync(
            [new GssApiCredential(), new PasswordCredential("pw")],
            new TestAuthPolicy
            {
                OfferedMethods = [SshProtocolNames.AuthPassword],
                RequiredMethods = [SshProtocolNames.AuthPassword, Gss],
                AcceptPassword = "pw",
                GssApi = async (x, ct) =>
                {
                    _ = await StandardRoundAsync(x, ct);
                    return true;
                },
            },
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1), FakeGssApiContext.Complete()));

        Assert.AreEqual(Gss, run.Succeeded.Method);
        Assert.AreEqual(SshAuthOutcome.SkippedNotOffered, run.Succeeded.Attempts.First(a => a.Method == Gss).Outcome);
        Assert.AreEqual(SshAuthOutcome.Success, GssAttempt(run.Succeeded.Attempts).Outcome);
    }

    // ------------------------------------------------------------ 上下文参数

    [TestMethod]
    public async Task 委派只在打开时才请求()
    {
        foreach (bool allow in new[] { false, true })
        {
            GssRun run = await RunAsync(
                [new GssApiCredential { AllowDelegation = allow }], Policy((_, _) => Task.FromResult(false)),
                _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)));

            Assert.AreEqual(allow, run.ContextRequests.Single().AllowDelegation);
        }
    }

    [TestMethod]
    public async Task 服务主体默认用拨号主机名_凭据写了就用凭据的()
    {
        GssRun byDefault = await RunAsync(
            [new GssApiCredential()], Policy((_, _) => Task.FromResult(false)),
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)), targetHostName: "Dial.Example");
        Assert.AreEqual("host/Dial.Example", byDefault.ContextRequests.Single().TargetName, "原样使用，不改大小写、不反查");

        GssRun explicitName = await RunAsync(
            [new GssApiCredential("alias.example")], Policy((_, _) => Task.FromResult(false)),
            _ => new FakeGssApiContext(FakeGssApiContext.Continue(1)), targetHostName: "Dial.Example");
        Assert.AreEqual("host/alias.example", explicitName.ContextRequests.Single().TargetName);
    }

    [TestMethod]
    public async Task 建连时把这一跳的主机名交给认证器()
    {
        (InMemoryDuplexStream clientStream, InMemoryDuplexStream serverStream) = InMemoryTransport.CreatePair();
        await using TestSshServer server = new(serverStream);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        List<GssApiContextOptions> requests = [];

        Task serverSide = Task.Run(async () =>
        {
            TestSshServerHandshake handshake = await server.HandshakeAsync(cts.Token);
            TestAuthServer auth = new(server.Transport, handshake.ExchangeHash, Policy((_, _) => Task.FromResult(false)));
            try
            {
                await auth.RunAsync(cts.Token);
            }
            catch (Exception)
            {
                // 客户端认证失败后断开，服务端读到什么都无所谓。
            }
        });

        SshConnectionOptions options = new("joe@kerberos-host.example:22")
        {
            Dialer = new OneShotDialer(clientStream),
            HostKeyPolicy = new DangerousAcceptAnyHostKeyPolicy(),
            Credentials = [new GssApiCredential()],
            GssApiContextFactory = o =>
            {
                requests.Add(o);
                return new FakeGssApiContext(FakeGssApiContext.Continue(1));
            },
        };

        SshAuthenticationException error = await Assert.ThrowsExactlyAsync<SshAuthenticationException>(
            async () => await SshConnection.ConnectAsync(options, cts.Token));
        await serverSide;

        Assert.AreEqual("host/kerberos-host.example", requests.Single().TargetName);
        AssertKinds(GssAttempt(error.Attempts), SshAuthDetailKind.GssApiMechanismRefused);
    }

    private sealed class OneShotDialer(Stream stream) : ISshTransportDialer
    {
        public ValueTask<Stream> DialAsync(SshDialTarget target, CancellationToken cancellationToken) => ValueTask.FromResult(stream);
    }

    // ------------------------------------------------------------ 凭据

    [TestMethod]
    public void 凭据的形状()
    {
        GssApiCredential credential = new();
        Assert.AreEqual(Gss, credential.MethodName);
        Assert.AreEqual("Kerberos", credential.Label);
        Assert.IsTrue(credential.CanAuthenticateWithoutInteraction, "只用缓存的票据、从不询问");
        Assert.IsFalse(credential.AllowDelegation, "委派默认关");
        Assert.IsNull(credential.TargetHostName);
        Assert.IsNull(new GssApiCredential("").TargetHostName, "空串等于没写");
        Assert.AreEqual("h.example", new GssApiCredential("h.example").TargetHostName);
    }
}
