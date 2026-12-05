// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 2743 §2.2.1 GSS_Init_sec_context 的主状态（COMPLETE / CONTINUE_NEEDED / 失败）
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.5

namespace VelaShell.Ssh.Auth;

/// <summary>安全上下文走了一步之后的状态。</summary>
/// <remarks>零值是 <see cref="Failed"/>：没填的结果不能被当成「上下文已建立」。</remarks>
internal enum GssApiStepStatus
{
    /// <summary>本机安全上下文失败了，原因在 <see cref="GssApiStepResult.Error"/>。</summary>
    Failed = 0,

    /// <summary>还要服务端再给一个令牌。</summary>
    ContinueNeeded,

    /// <summary>上下文已建立。</summary>
    Completed,
}
