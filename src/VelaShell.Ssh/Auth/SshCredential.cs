// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 4252 §5.2  none
//   RFC 4252 §7    publickey
//   RFC 4252 §8    password
//   RFC 4256       keyboard-interactive
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §2、§4、§5、§6

namespace VelaShell.Ssh.Auth;

/// <summary>一条认证凭据。</summary>
/// <remarks>
/// <para>
/// 〔决策，velashell-docs/zh/ssh/spec/04 §2.2〕<b>使用者配置的凭据列表就是全部，不做任何隐式回退。</b>
/// 不自动读 <c>~/.ssh/id_*</c>，不自动连 ssh-agent —— 除非使用者显式加了对应凭据。
/// </para>
/// <para>
/// 理由很具体：隐式回退在桌面客户端里是实打实的问题。用户在界面上选了「密码」，
/// 库却先拿某把默认私钥去试，于是服务器日志里出现莫名其妙的失败记录；
/// Windows 上 <c>SSH_AUTH_SOCK</c> 常指向 msys/WSL 的 Unix 套接字，
/// 自动连 agent 每次都撞一发异常。
/// </para>
/// </remarks>
public abstract class SshCredential
{
    /// <summary>只有库里的几种凭据。</summary>
    /// <remarks>
    /// 〔velashell-docs/zh/ssh/spec/04 §2.2〕<c>private protected</c>：认证器只认识库里的几种（口令、公钥、键盘交互、Kerberos），
    /// 外部的子类曾经能写、也能放进凭据列表，却会被当成「取不到材料」静默跳过 —— 写了一条永远不会生效的凭据，没有任何提示。
    /// </remarks>
    private protected SshCredential(bool canAuthenticateWithoutInteraction = false)
    {
        CanAuthenticateWithoutInteraction = canAuthenticateWithoutInteraction;
    }

    /// <summary>这条凭据取值、签名或应答时不用询问用户，可在 <c>BatchMode</c> 下尝试。</summary>
    /// <remarks>回调默认按可能询问处理；确定是无人值守的回调（例如只读保险库）可以明确打开。改密码的回调仍不调用。</remarks>
    public bool CanAuthenticateWithoutInteraction { get; init; }

    /// <summary>这条凭据用哪种认证方法。</summary>
    public abstract string MethodName { get; }

    /// <summary>
    /// 给使用者看的标签，进认证尝试记录。
    /// </summary>
    /// <remarks><b>禁止包含任何密钥材料</b> —— 它会进异常、日志与诊断面板。</remarks>
    public virtual string Label => MethodName;
}

