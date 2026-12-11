using System.Text;
using NSubstitute;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("CommandSuggest")]
public sealed class DirectoryCompletionServiceTests
{
    private static DirectoryCompletionTarget MakeSshTarget(
        Guid sessionId,
        string? cwd = "/srv",
        string? reportedHost = "web01",
        string? expectedHost = "web01",
        bool fresh = true,
        bool nested = false,
        Guid? profileId = null,
        RemoteShellKind shellKind = RemoteShellKind.Bash,
        Func<string, IReadOnlyList<string>?>? fileBrowser = null) =>
        new(
            SessionKey: sessionId,
            SshSessionId: sessionId,
            ScopeKey: profileId is { } id ? "profile:" + id.ToString("N") : "ssh:root@" + (expectedHost ?? "host") + ":22",
            ProfileId: profileId,
            HostDisplay: "root@" + (expectedHost ?? "host"),
            IsLocal: false,
            Shell: DirectoryCompletionParser.FromRemoteShell(shellKind),
            RemoteShellKind: shellKind,
            IsWindowsFileSystem: shellKind == RemoteShellKind.NonPosix,
            IsCaseSensitive: shellKind != RemoteShellKind.NonPosix,
            CurrentWorkingDirectory: cwd,
            WorkingDirectoryHost: reportedHost,
            ExpectedHostName: expectedHost,
            IsDirectoryContextFresh: fresh,
            IsNestedUserShell: nested,
            FileNameEncoding: null,
            TryReadOpenFileBrowser: fileBrowser);

    [TestMethod]
    public void L0_OpenFileBrowserSnapshot_IsUsedSynchronouslyWithZeroNetworkCalls()
    {
        ISshConnectionService ssh = Substitute.For<ISshConnectionService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        var service = new DirectoryCompletionService(ssh, sftp);
        Guid sessionId = Guid.NewGuid();
        DirectoryCompletionTarget target = MakeSshTarget(
            sessionId,
            cwd: "/srv",
            fileBrowser: path => path == "/srv" ? [".hidden", "zebra", "app"] : null);

        DirectoryCompletionResult? result = service.TrySuggestSync("cd ", target, 16);

        Assert.IsNotNull(result);
        Assert.IsFalse(result.NeedsRemoteFetch);
        Assert.AreSequenceEqual(["cd app/", "cd zebra/"], result.Suggestions.Select(s => s.Text).ToArray());
        // 隐藏目录默认不出现,显式输入 '.' 才出现。
        DirectoryCompletionResult? dotResult = service.TrySuggestSync("cd .", target, 16);
        Assert.IsNotNull(dotResult);
        Assert.AreSequenceEqual(["cd .hidden/"], dotResult.Suggestions.Select(s => s.Text).ToArray());

        _ = sftp.DidNotReceiveWithAnyArgs().TryListSubdirectoryNamesIfConnectedAsync(default, default!, default, default, default);
        _ = ssh.DidNotReceiveWithAnyArgs().GetClient(default);
    }

    [TestMethod]
    public void L0_Frecency_IsIsolatedPerHost_AndBoostsFrequentDirectoryToFirst()
    {
        var service = new DirectoryCompletionService(null, null);
        Guid hostAProfile = Guid.NewGuid();
        Guid hostBProfile = Guid.NewGuid();

        DirectoryCompletionTarget targetA = MakeSshTarget(
            Guid.NewGuid(),
            cwd: "/srv",
            expectedHost: "host-a",
            reportedHost: "host-a",
            profileId: hostAProfile,
            fileBrowser: _ => ["alpha", "deploy", "logs"]);
        DirectoryCompletionTarget targetB = MakeSshTarget(
            Guid.NewGuid(),
            cwd: "/srv",
            expectedHost: "host-b",
            reportedHost: "host-b",
            profileId: hostBProfile,
            fileBrowser: _ => ["alpha", "deploy", "logs"]);

        service.RecordVisit(targetA.ScopeKey, "/srv/logs", isWindows: false);
        service.RecordVisit(targetA.ScopeKey, "/srv/logs", isWindows: false);

        DirectoryCompletionResult? resultA = service.TrySuggestSync("cd ", targetA, 16);
        DirectoryCompletionResult? resultB = service.TrySuggestSync("cd ", targetB, 16);

        Assert.IsNotNull(resultA);
        Assert.IsNotNull(resultB);
        Assert.AreEqual("cd logs/", resultA.Suggestions[0].Text, "主机 A 常去的 logs 应排首位");
        Assert.AreEqual("cd alpha/", resultB.Suggestions[0].Text, "主机 B 不得受到主机 A 访问记录的影响");
    }

    [TestMethod]
    public async Task L1_ExistingSftpChannel_CachesResult_AndInvalidatesOnCommandOrEviction()
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        Guid sessionId = Guid.NewGuid();
        int calls = 0;
        sftp.HasConnectedClient(sessionId).Returns(true);
        sftp.TryListSubdirectoryNamesIfConnectedAsync(sessionId, "/srv", Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;
                return Task.FromResult<RemoteDirectoryListResult?>(new(["beta", "alpha"], false));
            });

        var service = new DirectoryCompletionService(null, sftp);
        DirectoryCompletionTarget target = MakeSshTarget(sessionId);

        DirectoryCompletionResult? first = await service.FetchAndSuggestAsync("cd ", target, 16, CancellationToken.None);
        Assert.IsNotNull(first);
        Assert.AreSequenceEqual(["cd alpha/", "cd beta/"], first.Suggestions.Select(s => s.Text).ToArray());
        Assert.AreEqual(1, calls);

        // 命中缓存:同步路径 0ms 返回且不再调 SFTP。
        DirectoryCompletionResult? cached = service.TrySuggestSync("cd b", target, 16);
        Assert.IsNotNull(cached);
        Assert.IsFalse(cached.NeedsRemoteFetch);
        Assert.AreSequenceEqual(["cd beta/"], cached.Suggestions.Select(s => s.Text).ToArray());
        Assert.AreEqual(1, calls);

        // 定向失效后才重新查询。
        service.InvalidateDirectory(sessionId, "/srv");
        DirectoryCompletionResult? afterInvalidate = await service.FetchAndSuggestAsync("cd ", target, 16, CancellationToken.None);
        Assert.IsNotNull(afterInvalidate);
        Assert.AreEqual(2, calls);

        // 会话驱逐后清空缓存。
        service.EvictSession(sessionId);
        DirectoryCompletionResult? afterEvict = service.TrySuggestSync("cd ", target, 16);
        Assert.IsNotNull(afterEvict);
        Assert.IsTrue(afterEvict.NeedsRemoteFetch);
    }

    [TestMethod]
    public async Task L2_StreamingExecFallback_UsedWhenSftpNotOpen_AndCircuitBreaksOnFailure()
    {
        Guid sessionId = Guid.NewGuid();
        ISftpService sftp = Substitute.For<ISftpService>();
        sftp.TryListSubdirectoryNamesIfConnectedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RemoteDirectoryListResult?>(null));

        ISshClientWrapper client = Substitute.For<ISshClientWrapper>();
        client.IsConnected.Returns(true);
        int execCalls = 0;
        client.StreamCommandRecordsAsync(
                Arg.Any<string>(),
                (byte)0,
                Arg.Any<Func<ReadOnlyMemory<byte>, ValueTask>>(),
                Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                execCalls++;
                Func<ReadOnlyMemory<byte>, ValueTask> onRecord = call.ArgAt<Func<ReadOnlyMemory<byte>, ValueTask>>(2);
                await onRecord(Encoding.UTF8.GetBytes("nginx"));
                await onRecord(Encoding.UTF8.GetBytes("systemd"));
                return new RemoteCommandStreamResult(0, 2);
            });

        ISshConnectionService ssh = Substitute.For<ISshConnectionService>();
        ssh.GetClient(sessionId).Returns(client);

        var service = new DirectoryCompletionService(ssh, sftp);
        DirectoryCompletionTarget target = MakeSshTarget(sessionId, cwd: "/var/log");

        DirectoryCompletionResult? result = await service.FetchAndSuggestAsync("cd ", target, 16, CancellationToken.None);
        Assert.IsNotNull(result);
        Assert.AreSequenceEqual(["cd nginx/", "cd systemd/"], result.Suggestions.Select(s => s.Text).ToArray());
        Assert.AreEqual(1, execCalls);

        // 模拟另一会话 exec 被禁:首次抛异常后熔断,后续不再发 exec。
        Guid brokenSession = Guid.NewGuid();
        ISshClientWrapper brokenClient = Substitute.For<ISshClientWrapper>();
        brokenClient.IsConnected.Returns(true);
        int brokenCalls = 0;
        brokenClient.StreamCommandRecordsAsync(
                Arg.Any<string>(),
                (byte)0,
                Arg.Any<Func<ReadOnlyMemory<byte>, ValueTask>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                brokenCalls++;
                return Task.FromException<RemoteCommandStreamResult>(new InvalidOperationException("exec channel refused"));
            });
        ssh.GetClient(brokenSession).Returns(brokenClient);

        DirectoryCompletionTarget brokenTarget = MakeSshTarget(brokenSession, cwd: "/srv");
        DirectoryCompletionResult? fail1 = await service.FetchAndSuggestAsync("cd ", brokenTarget, 16, CancellationToken.None);
        Assert.IsNotNull(fail1);
        Assert.AreEqual(1, brokenCalls);

        DirectoryCompletionResult? fail2 = service.TrySuggestSync("cd ", brokenTarget, 16);
        Assert.IsNotNull(fail2);
        Assert.IsFalse(fail2.NeedsRemoteFetch, "exec 熔断后不应再请求后台枚举");
        Assert.AreEqual(1, brokenCalls);
    }

    [TestMethod]
    public void UntrustedContexts_HostMismatch_Stale_NestedShell_AndNetworkDrive_AreSkipped()
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        int localEnumCalls = 0;
        var service = new DirectoryCompletionService(
            null,
            sftp,
            localEnumeratorOverride: (_, _, _) =>
            {
                localEnumCalls++;
                return Task.FromResult<RemoteDirectoryListResult?>(new(["docs"], false));
            },
            isLocalDriveAllowedOverride: dir => !dir.StartsWith("Z:", StringComparison.OrdinalIgnoreCase));

        // 1) SSH 嵌套进其他主机(OSC 7 报 web02,连接主机是 web01)
        DirectoryCompletionTarget mismatched = MakeSshTarget(Guid.NewGuid(), reportedHost: "web02", expectedHost: "web01");
        Assert.IsNull(service.TrySuggestSync("cd ", mismatched, 16));

        // 2) 未确认新鲜度(刚提交过命令尚未回到提示符):相对路径拒绝,但未切会话时绝对路径仍可用
        DirectoryCompletionTarget stale = MakeSshTarget(Guid.NewGuid(), fresh: false);
        Assert.IsNull(service.TrySuggestSync("cd ", stale, 16));
        DirectoryCompletionResult? absWhileUnconfirmed = service.TrySuggestSync("cd /var/", stale, 16);
        Assert.IsNotNull(absWhileUnconfirmed, "未切会话时显式绝对路径 cd /var/ 不应被未知 cwd 阻断");

        // 3) 提交过跨会话命令(ssh/docker/python):连绝对路径也必须拦截
        DirectoryCompletionTarget switched = MakeSshTarget(Guid.NewGuid(), fresh: false) with { HasSessionSwitched = true };
        Assert.IsNull(service.TrySuggestSync("cd /var/", switched, 16));

        // 4) 同机 sudo -i / su - 嵌套用户 shell 仍在同一台机器上,可读目录照常提供候选
        DirectoryCompletionTarget nestedSameHost = MakeSshTarget(
            Guid.NewGuid(), cwd: "/etc", nested: true, fileBrowser: _ => ["nginx", "ssh"]);
        DirectoryCompletionResult? nestedRes = service.TrySuggestSync("cd ", nestedSameHost, 16);
        Assert.IsNotNull(nestedRes);
        Assert.AreSequenceEqual(["cd nginx/", "cd ssh/"], nestedRes.Suggestions.Select(x => x.Text).ToArray());

        // 5) 全隐藏目录(如全新 VPS 的 /root 只有 .ssh/.config):空前缀 "cd " 兜底展示隐藏目录
        DirectoryCompletionTarget hiddenOnlyRoot = MakeSshTarget(
            Guid.NewGuid(), cwd: "/root", fileBrowser: _ => [".cache", ".config", ".ssh"]);
        DirectoryCompletionResult? rootRes = service.TrySuggestSync("cd ", hiddenOnlyRoot, 16);
        Assert.IsNotNull(rootRes);
        Assert.AreSequenceEqual(["cd .cache/", "cd .config/", "cd .ssh/"], rootRes.Suggestions.Select(x => x.Text).ToArray());

        // 6) 本地终端网络映射盘 Z:\ 不枚举
        DirectoryCompletionTarget localNetDrive = new(
            SessionKey: Guid.NewGuid(),
            SshSessionId: Guid.Empty,
            ScopeKey: "local:pwsh",
            ProfileId: null,
            HostDisplay: "PowerShell",
            IsLocal: true,
            Shell: DirectoryCompletionShell.PowerShell,
            RemoteShellKind: RemoteShellKind.Unknown,
            IsWindowsFileSystem: true,
            IsCaseSensitive: false,
            CurrentWorkingDirectory: @"Z:\share",
            WorkingDirectoryHost: Environment.MachineName,
            ExpectedHostName: Environment.MachineName,
            IsDirectoryContextFresh: true,
            IsNestedUserShell: false,
            FileNameEncoding: null,
            TryReadOpenFileBrowser: null);
        DirectoryCompletionResult? netResult = service.TrySuggestSync("cd ", localNetDrive, 16);
        Assert.IsNotNull(netResult);
        Assert.IsFalse(netResult.NeedsRemoteFetch, "网络映射盘不得触发本地目录枚举");
        Assert.AreEqual(0, localEnumCalls);
    }
}
