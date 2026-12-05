// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 2743 §2.2.1 GSS_Init_sec_context
//   RFC 2743 §2.3.1 GSS_GetMIC
//   RFC 4462 §3    gssapi-with-mic
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.1、§10.5、§10.7

namespace VelaShell.Ssh.Auth;

/// <summary>认证器看到的 Kerberos 安全上下文（客户端一侧）。</summary>
/// <remarks>
/// 〔决策，velashell-docs/zh/ssh/spec/04 §10.1〕真实现走 BCL 的 <c>NegotiateAuthentication</c>（<see cref="NegotiateGssApiContext"/>）；
/// 认证器只通过这个接口调它，单元测试换上假的上下文，不需要 KDC。
/// 所有方法都是同步的：它们不碰网络（向 KDC 要服务票据是系统库的事），认证器在两次网络往返之间调用。
/// </remarks>
internal interface IGssApiSecurityContext : IDisposable
{
    /// <summary>走一步：喂进服务端的令牌（第一步喂空），拿出要发给服务端的令牌。</summary>
    /// <param name="incomingToken">服务端发来的令牌；第一步为空。</param>
    /// <returns>这一步的结果。实现不抛异常：失败一律装进 <see cref="GssApiStepResult.Error"/>。</returns>
    GssApiStepResult Step(ReadOnlySpan<byte> incomingToken);

    /// <summary>双向认证已经完成（服务端也证明了它是 <c>host@名字</c>）。上下文建立之后才有意义。</summary>
    bool IsMutuallyAuthenticated { get; }

    /// <summary>有完整性保护（能算 MIC）。上下文建立之后才有意义。</summary>
    bool HasIntegrity { get; }

    /// <summary>对 <paramref name="message"/> 算完整性校验值（<c>GSS_GetMIC</c>，默认保护质量）。</summary>
    /// <param name="message">要保护的字节。</param>
    /// <returns>MIC。</returns>
    byte[] ComputeMic(ReadOnlySpan<byte> message);
}
