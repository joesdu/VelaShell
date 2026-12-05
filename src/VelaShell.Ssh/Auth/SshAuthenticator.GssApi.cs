// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 4462 §3.2  USERAUTH_REQUEST(gssapi-with-mic) 与机制 OID 列表
//   RFC 4462 §3.3  SSH_MSG_USERAUTH_GSSAPI_RESPONSE(60)
//   RFC 4462 §3.4  SSH_MSG_USERAUTH_GSSAPI_TOKEN(61)
//   RFC 4462 §3.5  MIC 的输入与 SSH_MSG_USERAUTH_GSSAPI_MIC(66)
//   RFC 4462 §3.8  SSH_MSG_USERAUTH_GSSAPI_ERROR(65)
//   RFC 4462 §3.9  SSH_MSG_USERAUTH_GSSAPI_ERRTOK(64)（本端从不发）
//   RFC 4252 §5    客户端随时可以发新请求，服务端放弃上一轮
//   RFC 1964 §1    Kerberos V5 机制 OID 1.2.840.113554.1.2.2
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Authentication;
using System.Text;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.Protocol;

namespace VelaShell.Ssh.Auth;

internal sealed partial class SshAuthenticator
{
    // gssapi-with-mic 在 60–79 里的报文号（RFC 4462 §3）。与 PK_OK / INFO_REQUEST 同号，只在这个方法进行中按这里解。
    private const byte GssApiResponse = 60;          // SSH_MSG_USERAUTH_GSSAPI_RESPONSE，服务端 → 客户端
    private const byte GssApiToken = 61;             // SSH_MSG_USERAUTH_GSSAPI_TOKEN，双向
    private const byte GssApiExchangeComplete = 63;  // SSH_MSG_USERAUTH_GSSAPI_EXCHANGE_COMPLETE，只有客户端能发 —— 本端从不发
    private const byte GssApiErrorToken = 64;        // SSH_MSG_USERAUTH_GSSAPI_ERRTOK，只有客户端能发 —— 本端从不发
    private const byte GssApiError = 65;             // SSH_MSG_USERAUTH_GSSAPI_ERROR，服务端 → 客户端
    private const byte GssApiMic = 66;               // SSH_MSG_USERAUTH_GSSAPI_MIC，只有客户端能发

    /// <summary>〔spec/04 §10.8〕一次 gssapi-with-mic 里服务端最多发几个令牌。</summary>
    /// <remarks>正常的 Kerberos 交换只有一个来回（AP-REQ / AP-REP）；无限发令牌是拿 CPU 做的拒绝服务。</remarks>
    public const int MaxGssApiTokens = 16;

    /// <summary>〔spec/04 §10.8〕单个令牌的上限。</summary>
    public const int MaxGssApiTokenBytes = 64 * 1024;

    /// <summary>〔spec/04 §10.8〕一次 gssapi-with-mic 里最多收几个 <c>GSSAPI_ERROR</c>。</summary>
    public const int MaxGssApiErrors = 16;

    /// <summary>〔spec/04 §10.8〕<c>GSSAPI_ERROR</c> 的消息进记录之前截到多少字节（UTF-8）。超了只截断，不报错。</summary>
    public const int MaxGssApiErrorTextBytes = 4 * 1024;

    /// <summary>Kerberos V5 机制 OID 1.2.840.113554.1.2.2 的 DER 编码（含标签 0x06 与长度字节，§10.3）。</summary>
    private static ReadOnlySpan<byte> KerberosMechanismOid => [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02];

    /// <summary>这一跳拨号时的主机名：<see cref="GssApiCredential"/> 没写目标主机名时用它拼服务主体（spec/04 §10.6）。</summary>
    /// <remarks>原样使用，不做反向 DNS 规范化。建连代码给出；没给（只跑认证的测试）时，没写目标主机名的 Kerberos 凭据按「生成不出第一个令牌」跳过。</remarks>
    internal string? TargetHostName { get; init; }

    /// <summary>建 Kerberos 安全上下文的工厂。默认走 BCL；单元测试换成假的。</summary>
    internal Func<GssApiContextOptions, IGssApiSecurityContext> GssApiContextFactory { get; init; } = NegotiateGssApiContext.Create;

    /// <summary>gssapi-with-mic 交换走到了哪一步。</summary>
    private enum GssApiStage
    {
        /// <summary>请求已发，等 <c>GSSAPI_RESPONSE</c>。</summary>
        AwaitingResponse,

        /// <summary>令牌来回中。</summary>
        Exchanging,

        /// <summary>MIC 已发，等结论。</summary>
        AwaitingResult,
    }

    /// <summary>交换期间收到的一条方法专用报文，在读报文的回调里就解开（载荷不带出回调）。</summary>
    private sealed record GssApiInbound(byte Number, byte[] Data, string? Text = null);

    private async ValueTask<AuthStepResult> TryGssApiAsync(GssApiCredential credential, CancellationToken cancellationToken)
    {
        // ① 先在本机生成第一个令牌，再发请求（§10.3）：这一步就失败（没票据、KDC 不通、没这个服务主体）的话，
        //    记为 SkippedNoMaterial 且不发请求 —— 不耗服务端的 MaxAuthTries，记录里写的是本机的真实原因。
        string? host = credential.TargetHostName ?? (string.IsNullOrEmpty(TargetHostName) ? null : TargetHostName);
        if (host is null)
        {
            return GssApiUnavailable(new AuthenticationException("没有目标主机名，拼不出 Kerberos 服务主体（凭据没写，也不知道这一跳拨号时的主机名）。"));
        }

        IGssApiSecurityContext context;
        try
        {
            context = GssApiContextFactory(new GssApiContextOptions($"host/{host}", credential.AllowDelegation));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return GssApiUnavailable(ex);
        }

        try
        {
            GssApiStepResult first = context.Step(default);
            if (first.Status == GssApiStepStatus.Failed || first.Token is not { Length: > 0 } firstToken)
            {
                return GssApiUnavailable(first.Error ?? new AuthenticationException("Kerberos 安全上下文没有产出第一个令牌。"));
            }

            return await RunGssApiExchangeAsync(context, firstToken, first.Status == GssApiStepStatus.Completed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            context.Dispose();
        }
    }

    private static AuthStepResult GssApiUnavailable(Exception error) =>
        new(SshAuthOutcome.SkippedNoMaterial, [new SshAuthDetail(SshAuthDetailKind.GssApiUnavailable) { Error = error }]);

    private async ValueTask<AuthStepResult> RunGssApiExchangeAsync(
        IGssApiSecurityContext context, byte[] firstToken, bool established, CancellationToken cancellationToken)
    {
        // ② 请求：恒为一个机制，Kerberos V5（§10.3）。
        ArrayBufferWriter<byte> request = new();
        SshDataWriter writer = new(request);
        WriteRequestHeader(ref writer, SshProtocolNames.AuthGssApiWithMic);
        writer.WriteUInt32(1);
        writer.WriteString(KerberosMechanismOid);
        _transport.WritePacket(request.WrittenSpan);
        await _transport.FlushAsync(cancellationToken).ConfigureAwait(false);

        // 服务端的 GSSAPI_ERROR 随时可能插进来，只是补充诊断：逐条记下，接着等下一个报文（§10.5 第 4 条）。
        List<SshAuthDetail> serverErrors = [];
        GssApiStage stage = GssApiStage.AwaitingResponse;
        int tokensReceived = 0;

        while (true)
        {
            GssApiInbound? inbound = null;
            AuthStepResult outcome = await ReadAuthOutcomeAsync(
                onMethodSpecific: (number, payload) =>
                {
                    inbound = ParseGssApiInbound(number, payload);
                    return new AuthStepResult(SshAuthOutcome.PartialSuccess);   // 占位：真正的结论看 inbound
                },
                cancellationToken).ConfigureAwait(false);

            if (inbound is null)
            {
                // SUCCESS / FAILURE：这一步有了结论（§10.5 第 6、7 条）。
                // 一上来就 FAILURE：服务端不接受 Kerberos 机制，或者不许这个用户用它。
                List<SshAuthDetail> details = stage == GssApiStage.AwaitingResponse && outcome.Outcome == SshAuthOutcome.Failure
                    ? [new SshAuthDetail(SshAuthDetailKind.GssApiMechanismRefused), .. serverErrors]
                    : serverErrors;
                return outcome with { Details = details.Count == 0 ? null : details };
            }

            switch (inbound.Number)
            {
                case GssApiError:
                    if (serverErrors.Count >= MaxGssApiErrors)
                    {
                        throw new SshProtocolException(
                            SshPhase.Authenticating, $"gssapi-with-mic 期间服务端发了超过 {MaxGssApiErrors} 个 GSSAPI_ERROR。");
                    }
                    serverErrors.Add(new SshAuthDetail(SshAuthDetailKind.GssApiServerError) { ServerText = inbound.Text });
                    continue;

                case GssApiResponse:
                    if (stage != GssApiStage.AwaitingResponse)
                    {
                        throw new SshProtocolException(
                            SshPhase.Authenticating, "gssapi-with-mic 期间服务端又发了一次 GSSAPI_RESPONSE。");
                    }

                    // 第 1 条：我们只给了一个机制，服务端不可能挑别的。
                    if (!inbound.Data.AsSpan().SequenceEqual(KerberosMechanismOid))
                    {
                        throw new SshProtocolException(
                            SshPhase.Authenticating,
                            $"服务端在 GSSAPI_RESPONSE 里选的机制（{Convert.ToHexString(inbound.Data.AsSpan(0, Math.Min(inbound.Data.Length, 32)))}）" +
                            "不是我们给的 Kerberos V5 —— 我们只给了这一个。");
                    }

                    // 第 2 条：第一个令牌在发请求之前就生成好了，立刻发。
                    await SendGssApiTokenAsync(firstToken, cancellationToken).ConfigureAwait(false);
                    stage = GssApiStage.Exchanging;
                    if (!established)
                    {
                        continue;
                    }
                    break;

                case GssApiToken:
                    if (stage == GssApiStage.AwaitingResponse)
                    {
                        throw new SshProtocolException(
                            SshPhase.Authenticating, "服务端在 GSSAPI_RESPONSE 之前就发了 GSSAPI_TOKEN。");
                    }
                    if (stage == GssApiStage.AwaitingResult)
                    {
                        // 第 3 条：上下文已经建立之后又来令牌。
                        throw new SshProtocolException(
                            SshPhase.Authenticating, "Kerberos 上下文已经建立，服务端又发来了 GSSAPI_TOKEN。");
                    }
                    if (++tokensReceived > MaxGssApiTokens)
                    {
                        throw new SshProtocolException(
                            SshPhase.Authenticating, $"gssapi-with-mic 期间服务端发了超过 {MaxGssApiTokens} 个令牌。");
                    }

                    GssApiStepResult step = context.Step(inbound.Data);
                    if (step.Status == GssApiStepStatus.Failed)
                    {
                        // 〔§10.5 唯一的中途放弃〕此时轮到我们说话、服务端没有应答在途：本机放弃这一次，
                        // 下一条凭据的请求让服务端放弃这一轮（RFC 4252 §5）。不发 ERRTOK（64）。
                        return GssApiFailure(
                            new SshAuthDetail(SshAuthDetailKind.GssApiExchangeFailed)
                            {
                                Error = step.Error ?? new AuthenticationException("Kerberos 安全上下文在交换中途失败。"),
                            },
                            serverErrors);
                    }
                    if (step.Token is { Length: > 0 } reply)
                    {
                        await SendGssApiTokenAsync(reply, cancellationToken).ConfigureAwait(false);
                    }
                    if (step.Status != GssApiStepStatus.Completed)
                    {
                        continue;
                    }
                    break;

                default:
                    throw new UnreachableException($"ParseGssApiInbound 放过了报文号 {inbound.Number}。");
            }

            // 上下文建立了。第 5 条：必须完成了双向认证、而且有完整性保护，否则本机放弃（记 Failure）。
            // 〔决策〕不发 EXCHANGE_COMPLETE（63）：那条路的结论不绑定 session_id，中间人可以把别处的 Kerberos 交换拼到这条连接上。
            if (!context.IsMutuallyAuthenticated || !context.HasIntegrity)
            {
                return GssApiFailure(new SshAuthDetail(SshAuthDetailKind.GssApiProtectionUnavailable), serverErrors);
            }

            byte[] mic;
            try
            {
                mic = context.ComputeMic(BuildGssApiMicInput());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 同样是轮到我们说话的时候：放弃这一次不会让应答错位。
                return GssApiFailure(new SshAuthDetail(SshAuthDetailKind.GssApiExchangeFailed) { Error = ex }, serverErrors);
            }

            // 第 6 条：发 MIC，然后按通用规则读结论。
            ArrayBufferWriter<byte> micMessage = new();
            SshDataWriter micWriter = new(micMessage);
            micWriter.WriteByte(GssApiMic);
            micWriter.WriteString(mic);
            _transport.WritePacket(micMessage.WrittenSpan);
            await _transport.FlushAsync(cancellationToken).ConfigureAwait(false);
            stage = GssApiStage.AwaitingResult;
        }
    }

    private static AuthStepResult GssApiFailure(SshAuthDetail reason, List<SshAuthDetail> serverErrors) =>
        new(SshAuthOutcome.Failure, [reason, .. serverErrors]);

    private async ValueTask SendGssApiTokenAsync(byte[] token, CancellationToken cancellationToken)
    {
        ArrayBufferWriter<byte> message = new();
        SshDataWriter writer = new(message);
        writer.WriteByte(GssApiToken);
        writer.WriteString(token);
        _transport.WritePacket(message.WrittenSpan);
        await _transport.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>MIC 的输入（§10.7，RFC 4462 §3.5）：<b>带长度前缀</b>的 session_id，再是一段与认证请求同样开头的字节。这段字节从不发送。</summary>
    internal byte[] BuildGssApiMicInput()
    {
        ArrayBufferWriter<byte> input = new();
        SshDataWriter writer = new(input);
        writer.WriteString(_sessionId);
        WriteRequestHeader(ref writer, SshProtocolNames.AuthGssApiWithMic);
        return input.WrittenSpan.ToArray();
    }

    /// <summary>解交换期间的一条方法专用报文；不该出现的报文号当场报协议错误（§10.5 第 8 条）。</summary>
    private static GssApiInbound ParseGssApiInbound(byte number, ReadOnlyMemory<byte> payload) => number switch
    {
        GssApiResponse => ParseGssApiResponse(payload),
        GssApiToken => ParseGssApiToken(payload),
        GssApiError => ParseGssApiError(payload),
        GssApiExchangeComplete or GssApiErrorToken or GssApiMic => throw new SshProtocolException(
            SshPhase.Authenticating, $"gssapi-with-mic 期间服务端发了只有客户端才能发的报文 {number}。"),
        _ => throw new SshProtocolException(
            SshPhase.Authenticating, $"gssapi-with-mic 期间收到不属于这个方法的报文 {number}。"),
    };

    private static GssApiInbound ParseGssApiResponse(ReadOnlyMemory<byte> payload)
    {
        SshDataReader reader = new(new ReadOnlySequence<byte>(payload));
        reader.ReadByte();
        return new GssApiInbound(GssApiResponse, reader.ReadStringAsArray(MaxFieldBytes));
    }

    private static GssApiInbound ParseGssApiToken(ReadOnlyMemory<byte> payload)
    {
        // 按声明的长度先拦（§10.8）：说清是超了令牌上限，而不是笼统的「格式非法」。
        if (payload.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(payload.Span[1..5]) is var declared and > MaxGssApiTokenBytes)
        {
            throw new SshProtocolException(
                SshPhase.Authenticating, $"服务端的 GSSAPI_TOKEN 长 {declared} 字节，超过上限 {MaxGssApiTokenBytes}。");
        }

        SshDataReader reader = new(new ReadOnlySequence<byte>(payload));
        reader.ReadByte();
        return new GssApiInbound(GssApiToken, reader.ReadStringAsArray(MaxGssApiTokenBytes));
    }

    private static GssApiInbound ParseGssApiError(ReadOnlyMemory<byte> payload)
    {
        SshDataReader reader = new(new ReadOnlySequence<byte>(payload));
        reader.ReadByte();
        _ = reader.ReadUInt32();   // major_status
        _ = reader.ReadUInt32();   // minor_status
        byte[] message = reader.ReadStringAsArray(MaxFieldBytes);
        _ = reader.ReadStringAsArray(MaxFieldBytes);   // 语言标记，忽略
        return new GssApiInbound(GssApiError, [], DecodeTruncatedUtf8(message, MaxGssApiErrorTextBytes));
    }

    /// <summary>按 UTF-8 解码，超过 <paramref name="maxBytes"/> 字节的截掉 —— 截在字符边界上，不留半个字符。</summary>
    private static string DecodeTruncatedUtf8(byte[] bytes, int maxBytes)
    {
        int length = bytes.Length;
        if (length > maxBytes)
        {
            length = maxBytes;
            while (length > 0 && (bytes[length] & 0xC0) == 0x80)
            {
                length--;   // bytes[length] 是被截掉的第一个字节：它是续字节，就说明切在了一个字符中间
            }
        }
        return Encoding.UTF8.GetString(bytes, 0, length);
    }
}
