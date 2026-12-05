// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 假的 Kerberos 安全上下文：按剧本一步步交出结果，记下喂进来的令牌与要算 MIC 的字节。
// 认证器只经 IGssApiSecurityContext 调安全上下文（velashell-docs/zh/ssh/spec/04 §10.1），所以单元测试不需要 KDC。

using System.Security.Cryptography;
using VelaShell.Ssh.Auth;

namespace VelaShell.Ssh.Tests.TestKit;

/// <summary>按剧本回放的安全上下文。</summary>
internal sealed class FakeGssApiContext(params GssApiStepResult[] steps) : IGssApiSecurityContext
{
    private readonly Queue<GssApiStepResult> _steps = new(steps);

    /// <summary>每一步喂进来的令牌（第一步是空的）。</summary>
    public List<byte[]> Incoming { get; } = [];

    /// <summary>交给 <see cref="ComputeMic"/> 的字节。</summary>
    public List<byte[]> MicInputs { get; } = [];

    public bool IsMutuallyAuthenticated { get; set; } = true;

    public bool HasIntegrity { get; set; } = true;

    /// <summary>设了就让 <see cref="ComputeMic"/> 抛它。</summary>
    public Exception? MicFailure { get; set; }

    public bool Disposed { get; private set; }

    /// <summary>假 MIC：0xAA 加上输入的 SHA-256 —— 服务端剧本据此核对客户端算的是哪段字节。</summary>
    public static byte[] MicOf(ReadOnlySpan<byte> input) => [0xAA, .. SHA256.HashData(input)];

    public static GssApiStepResult Continue(params byte[] token) => new(GssApiStepStatus.ContinueNeeded, token);

    public static GssApiStepResult Complete(params byte[] token) => new(GssApiStepStatus.Completed, token);

    public static GssApiStepResult Fail(string message) =>
        new(GssApiStepStatus.Failed, Error: new System.Security.Authentication.AuthenticationException(message));

    public GssApiStepResult Step(ReadOnlySpan<byte> incomingToken)
    {
        Incoming.Add(incomingToken.ToArray());
        return _steps.Count > 0 ? _steps.Dequeue() : Fail("假上下文的剧本走完了。");
    }

    public byte[] ComputeMic(ReadOnlySpan<byte> message)
    {
        MicInputs.Add(message.ToArray());
        return MicFailure is { } failure ? throw failure : MicOf(message);
    }

    public void Dispose() => Disposed = true;
}
