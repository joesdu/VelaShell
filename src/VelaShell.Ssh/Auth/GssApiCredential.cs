// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 4462 §3    gssapi-with-mic 用户认证
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.2、§10.6

using VelaShell.Ssh.Protocol;

namespace VelaShell.Ssh.Auth;

/// <summary>Kerberos 单点登录（<c>gssapi-with-mic</c>）：用当前系统用户已有的票据登录，不要口令也不要私钥。</summary>
/// <remarks>
/// <para>
/// 票据来自操作系统：Windows 上是域登录，Linux / macOS 上是 <c>kinit</c> 之后的票据缓存。
/// 本库不替用户向 KDC 要票据 —— 那要用户的口令，是系统和用户自己的事（velashell-docs/zh/ssh/spec/04 §10.1）。
/// 只用缓存里的票据、从不询问用户，所以 <see cref="SshCredential.CanAuthenticateWithoutInteraction"/> 总是 <see langword="true"/>。
/// </para>
/// <para>
/// 本机生成不出第一个令牌（没有票据、KDC 不通、没有这个服务主体、平台没有 GSSAPI 库）时，
/// 这条凭据记为 <see cref="SshAuthOutcome.SkippedNoMaterial"/>，而且<b>不发请求</b>，不白耗服务端的尝试次数（§10.3）。
/// </para>
/// </remarks>
public sealed class GssApiCredential : SshCredential
{
    /// <summary>用目标主机名构造。</summary>
    /// <param name="targetHostName">
    /// 拼服务主体 <c>host@名字</c> 用的主机名。<see langword="null"/> 或空串时用这一跳拨号时的主机名，
    /// <b>原样使用、不做反向 DNS 规范化</b>（§10.6）：反查出来的名字取决于 PTR 记录，控制 DNS 的人就能让客户端去要另一台主机的票据。
    /// 需要别名映射的环境在这里显式写上真正的主机名。
    /// </param>
    public GssApiCredential(string? targetHostName = null)
        : base(canAuthenticateWithoutInteraction: true)
    {
        TargetHostName = string.IsNullOrEmpty(targetHostName) ? null : targetHostName;
    }

    /// <summary>拼服务主体用的主机名；<see langword="null"/> 表示用这一跳拨号时的主机名。</summary>
    public string? TargetHostName { get; }

    /// <summary>是否把可转发的票据交给服务端（委派），好让从它再往外的 ssh、文件共享也不用口令。默认关。</summary>
    /// <remarks>
    /// 〔决策，velashell-docs/zh/ssh/spec/04 §10.2〕<b>默认关闭。</b>委派等于把一张能以用户身份访问别的服务的票据交给目标主机，
    /// 目标主机上的 root 可以拿它冒充用户。只有使用者明确打开时才请求委派。
    /// </remarks>
    public bool AllowDelegation { get; init; }

    /// <inheritdoc />
    public override string MethodName => SshProtocolNames.AuthGssApiWithMic;

    /// <inheritdoc />
    public override string Label => "Kerberos";
}
