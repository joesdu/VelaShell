// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 被测规格：velashell-docs/zh/ssh/spec/09-dialing.md，BatchMode。

using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Config;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Keys;
using VelaShell.Ssh.Protocol;
using VelaShell.Ssh.Session;
using VelaShell.Ssh.Tests.TestKit;

namespace VelaShell.Ssh.Tests.Session;

public sealed partial class ConnectionTests
{
    [TestMethod]
    [DataRow("BatchMode yes", 0)]
    [DataRow("BatchMode no", 1)]
    [DataRow("", 1)]
    public async Task BatchMode只在开启时拒绝需要确认的主机(string directive, int expectedPrompts)
    {
        await using FakeServer server = new();
        int prompts = 0;
        SshConnectionOptions options = await SshConfigFile.CreateConnectionOptionsAsync(SshConfigFile.Parse($"""
            Host target
                {directive}
                HostKeyAlias alias
                StrictHostKeyChecking ask
                UserKnownHostsFile none
            """), "target", new()
        {
            AskUnknownHost = (_, _) => { prompts++; return ValueTask.FromResult(true); },
            Credentials = [new PasswordCredential("hunter2")],
            Configure = o => o with { Dialer = server.CreateDialer() },
        });
        if (expectedPrompts == 0)
        {
            SshConnectException error = await Assert.ThrowsExactlyAsync<SshConnectException>(async () => await SshConnection.ConnectAsync(options));
            Assert.AreEqual(SshFailureReason.HostKeyRejected, error.Reason);
            Assert.IsNull(server.AuthObservation);
        }
        else
        {
            await using SshConnection connection = await SshConnection.ConnectAsync(options);
            Assert.AreEqual(SshProtocolNames.AuthPassword, connection.AuthenticationMethod);
        }
        Assert.AreEqual(expectedPrompts, prompts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BatchMode接受已知主机但不会用其覆盖自定义策略(bool hasCustomPolicy)
    {
        using var hostKey = TestHostKey.Create(SshAlgorithmNames.SshEd25519);
        string identity = Path.Combine(AppContext.BaseDirectory, "Keys", "Fixtures", "ed25519-plain");
        using InMemorySshSigner allowed = await SshPrivateKeyFile.LoadAsync(identity);
        await using FakeServer server = new(serverOptions: new() { HostKey = hostKey }, authPolicy: new()
        {
            RequiredMethods = [SshProtocolNames.AuthPublicKey],
            AcceptedPublicKeys = [allowed.PublicKey.Blob.ToArray()],
        });
        var custom = new CountingTrustPolicy();
        string file = Path.Combine(AppContext.BaseDirectory, $"known-hosts-{Guid.NewGuid():N}");
        try
        {
            // 即使配置的文件接受这把钥，ask 下的裁决者仍是调用方，不是那份文件。
            await KnownHostsFile.AppendAsync("alias", 22, SshPublicKey.Decode(hostKey.PublicKeyBlob), file);
            SshConnectionOptions options = await SshConfigFile.CreateConnectionOptionsAsync(SshConfigFile.Parse($"""
                Host target
                    BatchMode yes
                    HostKeyAlias alias
                    IdentityFile "{identity}"
                    UserKnownHostsFile "{file}"
                    StrictHostKeyChecking ask
                """), "target", new()
            {
                HostKeyPolicy = hasCustomPolicy ? custom : null,
                Configure = o => o with { Dialer = server.CreateDialer() },
            });
            using var loaded = (InMemorySshSigner)((PublicKeyCredential)options.Credentials.Single()).Signer;
            if (hasCustomPolicy)
            {
                SshConnectException error = await Assert.ThrowsExactlyAsync<SshConnectException>(async () => await SshConnection.ConnectAsync(options));
                Assert.AreEqual(SshFailureReason.HostKeyRejected, error.Reason);
                Assert.AreEqual(0, custom.Asked);
            }
            else
            {
                await using SshConnection connection = await SshConnection.ConnectAsync(options);
                Assert.AreEqual(SshProtocolNames.AuthPublicKey, connection.AuthenticationMethod);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BatchMode跳过需要人回答的凭据且不妨碍无人值守的密码(bool useVault)
    {
        await using FakeServer server = new(authPolicy: new()
        {
            OfferedMethods = [SshProtocolNames.AuthKeyboardInteractive, SshProtocolNames.AuthPassword],
            AcceptPassword = "hunter2",
        });
        int prompts = 0;
        int vaultReads = 0;
        PasswordCredential usable = useVault
            ? new PasswordCredential(_ => { vaultReads++; return ValueTask.FromResult("hunter2"); }) { CanAuthenticateWithoutInteraction = true }
            : new PasswordCredential("hunter2");
        string locked = Path.Combine(AppContext.BaseDirectory, "Keys", "Fixtures", "ed25519-aes256ctr");
        SshConnectionOptions options = await SshConfigFile.CreateConnectionOptionsAsync(SshConfigFile.Parse($"""
            Host target
                BatchMode yes
                IdentityFile "{locked}"
                StrictHostKeyChecking accept-new
                UserKnownHostsFile none
            """), "target", new()
        {
            PassphraseProvider = (_, _) => { prompts++; return ValueTask.FromResult<string?>(null); },
            Credentials = [
                new KeyboardInteractiveCredential((_, _) => { prompts++; return ValueTask.FromResult<IReadOnlyList<string>>([]); }),
                new PasswordCredential(_ => { prompts++; return ValueTask.FromResult("wrong"); }),
                usable,
            ],
            Configure = o => o with { Dialer = server.CreateDialer() },
        });
        await using SshConnection connection = await SshConnection.ConnectAsync(options);
        Assert.AreSequenceEqual([SshProtocolNames.AuthNone, SshProtocolNames.AuthPassword], server.AuthObservation!.RequestedMethods);
        Assert.AreEqual(0, prompts);
        Assert.AreEqual(useVault ? 1 : 0, vaultReads);
    }

    [TestMethod]
    [DataRow(false, SshFailureReason.AuthenticationMethodExhausted)]
    [DataRow(true, SshFailureReason.PasswordExpired)]
    public async Task BatchMode没有可用凭据时按认证失败处理(bool expired, SshFailureReason expected)
    {
        await using FakeServer server = new(authPolicy: new() { AcceptPassword = "hunter2", RequestPasswordChange = expired });
        int prompts = 0;
        SshConnectionOptions options = new("user@target")
        {
            BatchMode = true,
            Dialer = server.CreateDialer(),
            HostKeyPolicy = new DangerousAcceptAnyHostKeyPolicy(),
            Credentials = expired
                ? [new PasswordCredential("hunter2") { NewPasswordProvider = (_, _) => { prompts++; return ValueTask.FromResult<string?>("replacement"); } }]
                : [new PasswordCredential(_ => { prompts++; return ValueTask.FromResult("hunter2"); })],
        };
        SshAuthenticationException error = await Assert.ThrowsExactlyAsync<SshAuthenticationException>(async () => await SshConnection.ConnectAsync(options));
        Assert.AreEqual(expected, error.Reason);
        Assert.AreEqual(0, prompts);
        Assert.IsEmpty(server.AuthObservation!.PasswordChanges);
    }
}
