// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 被测规格: velashell-docs/zh/ssh/spec/04-authentication.md §10（gssapi-with-mic，RFC 4462 §3）
//
// ⚠️ 这一条要一个真的 MIT Kerberos KDC、一台开了 GSSAPIAuthentication 的真 OpenSSH sshd（带 keytab），
//    以及客户端这边已经 kinit 过的票据缓存 —— Windows 主机拿不到 MIT 域的票据，
//    所以客户端也跑在 Linux 容器里。没配好环境时它**跳过**（TestContext 里写一行 [SKIP]）。
//
// 跑法（需要 docker）：
//   pwsh scripts/ssh/interop/kerberos/Run-KerberosInterop.ps1
//
// 环境变量（容器里由 run-test.sh 设好）：
//   VELASHELL_SSH_KRB5_INTEROP=1        打开这条用例
//   VELASHELL_SSH_KRB5_HOST             sshd 的主机名，默认 sshd.velashell.test（服务主体 host/<它>）
//   VELASHELL_SSH_KRB5_PORT             默认 22
//   VELASHELL_SSH_KRB5_USER             默认 velashell

using System.Globalization;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Channels;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Protocol;
using VelaShell.Ssh.Session;

namespace VelaShell.Ssh.Tests.Interop;

[TestClass]
[TestCategory("Interop")]
public sealed class KerberosInteropTests
{
    public TestContext TestContext { get; set; } = null!;

    private static string Host => Environment.GetEnvironmentVariable("VELASHELL_SSH_KRB5_HOST") ?? "sshd.velashell.test";

    private static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("VELASHELL_SSH_KRB5_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)
            ? port
            : 22;

    private static string User => Environment.GetEnvironmentVariable("VELASHELL_SSH_KRB5_USER") ?? "velashell";

    /// <summary>环境没配好就跳过：写一行 [SKIP] 再记为未决（MSTest 把它显示为跳过）。</summary>
    private bool SkipUnlessConfigured()
    {
        if (Environment.GetEnvironmentVariable("VELASHELL_SSH_KRB5_INTEROP") == "1")
        {
            return false;
        }

        TestContext.WriteLine(
            "[SKIP] Kerberos 互操作用例需要 KDC、带 keytab 的 sshd 与已 kinit 的票据缓存；" +
            "设 VELASHELL_SSH_KRB5_INTEROP=1 并用 scripts/ssh/interop/kerberos/Run-KerberosInterop.ps1 跑。");
        return true;
    }

    [TestMethod]
    public async Task 用缓存的Kerberos票据登录真OpenSSH()
    {
        if (SkipUnlessConfigured())
        {
            Assert.Inconclusive("没有 Kerberos 互操作环境。");
            return;
        }

        SshConnectionOptions options = new(User, Host, Port)
        {
            HostKeyPolicy = new DangerousAcceptAnyHostKeyPolicy(),
            Credentials = [new GssApiCredential()],
            ConnectTimeout = TimeSpan.FromSeconds(30),
            BatchMode = true,   // 只用票据：不许有任何需要询问的凭据混进来
        };

        await using SshConnection connection = await SshConnection.ConnectAsync(options, TestContext.CancellationToken);
        Assert.AreEqual(SshProtocolNames.AuthGssApiWithMic, connection.AuthenticationMethod);

        SshCommandResult result = await connection.RunAsync("id -un", cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.StandardError);
        Assert.AreEqual(User, result.StandardOutput.Trim());
        TestContext.WriteLine($"gssapi-with-mic 登录成功：{result.StandardOutput.Trim()}@{Host}");
    }

    [TestMethod]
    public async Task 目标主机名对不上服务主体时记为SkippedNoMaterial且不发请求()
    {
        if (SkipUnlessConfigured())
        {
            Assert.Inconclusive("没有 Kerberos 互操作环境。");
            return;
        }

        SshConnectionOptions options = new(User, Host, Port)
        {
            HostKeyPolicy = new DangerousAcceptAnyHostKeyPolicy(),
            // KDC 里没有这个服务主体：第一个令牌就生成不出来（spec/04 §10.3）。
            Credentials = [new GssApiCredential("no-such-host.velashell.test")],
            ConnectTimeout = TimeSpan.FromSeconds(30),
        };

        SshAuthenticationException error = await Assert.ThrowsExactlyAsync<SshAuthenticationException>(
            async () => await SshConnection.ConnectAsync(options, TestContext.CancellationToken));

        SshAuthAttempt attempt = error.Attempts.Single(a => a.Method == SshProtocolNames.AuthGssApiWithMic);
        Assert.AreEqual(SshAuthOutcome.SkippedNoMaterial, attempt.Outcome, attempt.Detail);
        Assert.AreEqual(SshAuthDetailKind.GssApiUnavailable, attempt.Details.Single().Kind);
        TestContext.WriteLine($"本机原因：{attempt.Detail}");
    }
}
