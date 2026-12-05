// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 2743 §2.2.1 GSS_Init_sec_context（mutual_req_flag、integ_req_flag、deleg_req_flag）
//   RFC 2743 §2.3.1 GSS_GetMIC
//   RFC 4121 / RFC 1964  Kerberos V5 GSS-API 机制（OID 1.2.840.113554.1.2.2）
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.1、§10.2、§10.5、§10.6

using System.Buffers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Principal;

namespace VelaShell.Ssh.Auth;

/// <summary>经 BCL <see cref="NegotiateAuthentication"/> 的 Kerberos 安全上下文（Windows 上是 SSPI，Linux / macOS 上是系统的 GSSAPI 库）。</summary>
/// <remarks>
/// 〔决策，velashell-docs/zh/ssh/spec/04 §10.1〕包固定为 <c>Kerberos</c>：只做裸 Kerberos V5 机制，不走 SPNEGO / NTLM
/// （OpenSSH 一类服务端只认裸 Kerberos）。不加依赖、不写 GSSAPI 的 P/Invoke —— 平台差异由 BCL 吸收。
/// </remarks>
internal sealed class NegotiateGssApiContext : IGssApiSecurityContext
{
    private const string KerberosPackage = "Kerberos";

    private readonly NegotiateAuthentication _authentication;

    private NegotiateGssApiContext(NegotiateAuthentication authentication) => _authentication = authentication;

    /// <summary>按参数建一个上下文。要的是双向认证与完整性（签名级保护），委派只在使用者打开时请求。</summary>
    /// <remarks>平台没有 GSSAPI 库之类的问题可能在这里就抛出来；认证器把它记为「第一个令牌生成不出来」。</remarks>
    public static IGssApiSecurityContext Create(GssApiContextOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        NegotiateAuthenticationClientOptions client = new()
        {
            Package = KerberosPackage,
            TargetName = options.TargetName,
            RequiredProtectionLevel = ProtectionLevel.Sign,
            RequireMutualAuthentication = true,
        };
        if (options.AllowDelegation)
        {
            // 〔§10.2〕委派默认关：只在使用者明确打开时才请求可转发的票据。
            client.AllowedImpersonationLevel = TokenImpersonationLevel.Delegation;
        }

        return new NegotiateGssApiContext(new NegotiateAuthentication(client));
    }

    /// <inheritdoc />
    public GssApiStepResult Step(ReadOnlySpan<byte> incomingToken)
    {
        byte[]? outgoing;
        NegotiateAuthenticationStatusCode status;
        try
        {
            outgoing = _authentication.GetOutgoingBlob(incomingToken, out status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 平台库缺失、加载失败一类的问题会以异常出现，而不是状态码。
            return new GssApiStepResult(GssApiStepStatus.Failed, Error: ex);
        }

        return status switch
        {
            NegotiateAuthenticationStatusCode.Completed => new GssApiStepResult(GssApiStepStatus.Completed, outgoing),
            NegotiateAuthenticationStatusCode.ContinueNeeded => new GssApiStepResult(GssApiStepStatus.ContinueNeeded, outgoing),
            _ => new GssApiStepResult(GssApiStepStatus.Failed, Error: new AuthenticationException(Describe(status))),
        };
    }

    /// <inheritdoc />
    public bool IsMutuallyAuthenticated => _authentication.IsMutuallyAuthenticated;

    /// <inheritdoc />
    public bool HasIntegrity => _authentication.IsSigned;

    /// <inheritdoc />
    public byte[] ComputeMic(ReadOnlySpan<byte> message)
    {
        ArrayBufferWriter<byte> mic = new();
        _authentication.ComputeIntegrityCheck(message, mic);
        return mic.WrittenSpan.ToArray();
    }

    /// <inheritdoc />
    public void Dispose() => _authentication.Dispose();

    /// <summary>状态码的中文说明（写给开发者与日志）：常见的几种说清是哪一类问题，其余照列状态码。</summary>
    private string Describe(NegotiateAuthenticationStatusCode status) => status switch
    {
        NegotiateAuthenticationStatusCode.UnknownCredentials or NegotiateAuthenticationStatusCode.InvalidCredentials =>
            $"本机没有可用的 Kerberos 票据（{status}）：Windows 上需要域登录，Linux / macOS 上先 kinit。",
        NegotiateAuthenticationStatusCode.CredentialsExpired =>
            $"本机的 Kerberos 票据已过期（{status}），需要重新获取。",
        NegotiateAuthenticationStatusCode.TargetUnknown =>
            $"KDC 里找不到服务主体 {_authentication.TargetName}（{status}）：主机名写错、用了 IP 或别名时常见。",
        NegotiateAuthenticationStatusCode.SecurityQosFailed =>
            $"Kerberos 上下文达不到要求的保护级别（双向认证 + 完整性）（{status}）。",
        _ => $"Kerberos 安全上下文失败（{status}）。",
    };
}
