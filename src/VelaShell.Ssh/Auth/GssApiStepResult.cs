// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 2743 §2.2.1 GSS_Init_sec_context 的输出（output_token 与主状态）
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.5

namespace VelaShell.Ssh.Auth;

/// <summary>安全上下文走一步的结果。</summary>
/// <param name="Status">走完这一步的状态。</param>
/// <param name="Token">要发给服务端的令牌；没有时为 <see langword="null"/> 或空。</param>
/// <param name="Error">失败的原因（<see cref="GssApiStepStatus.Failed"/> 时），进尝试记录的 <see cref="SshAuthDetail.Error"/>。</param>
internal readonly record struct GssApiStepResult(GssApiStepStatus Status, byte[]? Token = null, Exception? Error = null);
