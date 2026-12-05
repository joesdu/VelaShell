// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   RFC 4462 §3.1  gssapi-with-mic 的上下文建立参数
//   RFC 2743 §2.2.1 GSS_Init_sec_context（双向认证、完整性、委派这几个请求标志）
//   行为规格:      velashell-docs/zh/ssh/spec/04-authentication.md §10.5、§10.6

namespace VelaShell.Ssh.Auth;

/// <summary>建一个 Kerberos 安全上下文要的参数（认证器交给 <see cref="IGssApiSecurityContext"/> 的工厂）。</summary>
/// <param name="TargetName">服务主体，SSPI 的写法 <c>host/名字</c>（GSS-API 基于主机的服务名 <c>host@名字</c> 的等价写法，§10.6）。</param>
/// <param name="AllowDelegation">是否请求委派（<see cref="GssApiCredential.AllowDelegation"/>）。</param>
/// <remarks>双向认证与完整性保护总是要求的（§10.5 第 5 条），所以不是参数。</remarks>
internal sealed record GssApiContextOptions(string TargetName, bool AllowDelegation);
