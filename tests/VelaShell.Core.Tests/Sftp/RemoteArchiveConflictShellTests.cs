using System.Diagnostics;
using System.Text;
using NSubstitute;
using VelaShell.Core.Archives;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Tests.Sftp;

/// <summary>
/// 远端解到已存在的文件夹:先解进临时文件夹、扫描同名、逐个问、再合并。服务的每条命令都交给<b>真的 sh</b> 跑
/// (假的 SSH 客户端把命令转给本机 sh),从探测、解压、扫描到合并整条路都是真的。
/// </summary>
/// <remarks>没有 sh 时记 Inconclusive(<c>[SKIP]</c>)。</remarks>
[TestClass]
[TestCategory("Sftp")]
[DoNotParallelize]
public sealed class RemoteArchiveConflictShellTests
{
    private const string PosixAnswer = "vela-posix-42ok:5.2.21(1)-release:\n";

    private static string? _sh;
    private static string _workDir = string.Empty;
    private string _root = string.Empty;

    [ClassInitialize]
    public static void FindShell(TestContext _)
    {
        _sh = RemoteSearchShellTests.FindSh();
        if (_sh is not null)
        {
            _workDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"vela-archive-merge-cwd-{Guid.NewGuid():N}")).FullName;
        }
    }

    [ClassCleanup]
    public static void RemoveWorkDir()
    {
        if (_workDir.Length > 0)
        {
            try
            {
                Directory.Delete(_workDir, recursive: true);
            }
            catch (IOException)
            {
                // 删不掉不影响断言。
            }
        }
    }

    /// <summary>
    /// 夹具:<c>pack.tar</c> 里有 same.txt、keep.txt、.env、sub/inner.txt、sub/added.txt、clash/x.txt、fresh/f.txt;
    /// 目标 <c>dest/</c> 里已有 same.txt、keep.txt、.env、sub/inner.txt,以及与包里文件夹同名的<b>文件</b> clash。
    /// </summary>
    [TestInitialize]
    public async Task CreateFixture()
    {
        if (_sh is null)
        {
            Assert.Inconclusive("[SKIP] 本机没有 POSIX sh(Windows 上要 Git for Windows)。");
        }
        RemoteShellProbe.ClearCache();
        (string output, string error, int exit) = await Run(
            "d=$(mktemp -d) && cd \"$d\" && mkdir -p pack/sub pack/clash pack/fresh dest/sub && " +
            "printf new > pack/same.txt && printf theirs > pack/keep.txt && printf theirs-env > pack/.env && " +
            "printf new-inner > pack/sub/inner.txt && printf added > pack/sub/added.txt && printf x > pack/clash/x.txt && printf f > pack/fresh/f.txt && " +
            "(cd pack && tar -cf ../pack.tar .) && " +
            "printf old > dest/same.txt && printf mine > dest/keep.txt && printf mine-env > dest/.env && " +
            "printf old-inner > dest/sub/inner.txt && printf file > dest/clash && echo \"$d\"");
        Assert.AreEqual(0, exit, output + error);
        _root = output.Trim();
    }

    [TestCleanup]
    public async Task RemoveFixture()
    {
        RemoteShellProbe.ClearCache();
        if (_sh is not null && _root.StartsWith('/'))
        {
            await Run("rm -rf " + RemoteSha256.Quote(_root));
        }
    }

    /// <summary>
    /// 逐个问到的就是三处同名文件(按名字顺序,点开头的在后),文件夹对文件夹不问、合并进去;
    /// 跳过的保留原样,替换的换成包里的,文件夹对文件的同名项不动并报出来,临时文件夹不剩。
    /// </summary>
    [TestMethod]
    public async Task ExistingFolder_AsksPerFile_ThenMergesTheAnswers()
    {
        var asked = new List<ArchiveConflict>();
        RemoteArchiveOutcome outcome = await Service().ExtractAsync(
            Guid.Empty, RemoteArchiveFormat.Tar, _root + "/pack.tar", _root + "/dest",
            resolveConflict: (conflict, _) =>
            {
                asked.Add(conflict);
                return Task.FromResult(conflict.RelativePath == "keep.txt" ? ArchiveConflictChoice.Skip : ArchiveConflictChoice.Replace);
            });

        Assert.AreEqual(RemoteArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreSequenceEqual(["keep.txt", "same.txt", "sub/inner.txt", ".env"], [.. asked.Select(static c => c.RelativePath)]);
        Assert.AreEqual(_root + "/dest/keep.txt", asked[0].ExistingPath);
        Assert.StartsWith(_root + "/dest/" + RemoteArchive.StagingPrefix, asked[0].IncomingPath);
        Assert.IsNotNull(outcome.Merge);
        Assert.AreEqual((3, 1), (outcome.Merge.Replaced, outcome.Merge.Kept));
        Assert.AreSequenceEqual(["clash"], outcome.Merge.Mismatched);

        Assert.AreEqual("mine", await Cat("dest/keep.txt"), "跳过的保留现有的。");
        Assert.AreEqual("new", await Cat("dest/same.txt"));
        Assert.AreEqual("theirs-env", await Cat("dest/.env"));
        Assert.AreEqual("new-inner", await Cat("dest/sub/inner.txt"));
        Assert.AreEqual("added", await Cat("dest/sub/added.txt"), "文件夹对文件夹:合并进去。");
        Assert.AreEqual("f", await Cat("dest/fresh/f.txt"));
        Assert.AreEqual("file", await Cat("dest/clash"), "一边文件夹一边文件:不动。");
        Assert.AreSequenceEqual([".env", "clash", "fresh", "keep.txt", "same.txt", "sub"], await List("dest"), "临时文件夹不剩。");
    }

    /// <summary>「全部跳过」之后不再问;取消则目标一个文件都不变,临时文件夹删掉。</summary>
    [TestMethod]
    public async Task SkipAll_StopsAsking_AndCancel_TouchesNothing()
    {
        int asks = 0;
        RemoteArchiveOutcome skipped = await Service().ExtractAsync(
            Guid.Empty, RemoteArchiveFormat.Tar, _root + "/pack.tar", _root + "/dest",
            resolveConflict: (_, _) =>
            {
                asks++;
                return Task.FromResult(ArchiveConflictChoice.SkipAll);
            });
        Assert.AreEqual(RemoteArchiveStatus.Completed, skipped.Status, skipped.Detail);
        Assert.AreEqual(1, asks);
        Assert.AreEqual(new ArchiveMergeSummary(0, 4, skipped.Merge!.Mismatched), skipped.Merge);
        Assert.AreEqual("old", await Cat("dest/same.txt"));
        Assert.AreEqual("added", await Cat("dest/sub/added.txt"), "不冲突的照样解出来。");

        await Run("rm -rf " + RemoteSha256.Quote(_root + "/dest/fresh") + " " + RemoteSha256.Quote(_root + "/dest/sub/added.txt"));
        RemoteArchiveOutcome cancelled = await Service().ExtractAsync(
            Guid.Empty, RemoteArchiveFormat.Tar, _root + "/pack.tar", _root + "/dest",
            resolveConflict: (conflict, _) => Task.FromResult(conflict.RelativePath == "same.txt" ? ArchiveConflictChoice.Cancel : ArchiveConflictChoice.Replace));
        Assert.AreEqual(RemoteArchiveStatus.Cancelled, cancelled.Status);
        Assert.AreEqual("mine", await Cat("dest/keep.txt"), "取消前答过「替换」的也没动:问完才合并。");
        Assert.AreSequenceEqual([".env", "clash", "keep.txt", "same.txt", "sub"], await List("dest"), "没有新文件、临时文件夹删掉。");
        Assert.AreSequenceEqual(["inner.txt"], await List("dest/sub"));
    }

    /// <summary>目标还不存在:不问、不经临时文件夹,直接解。</summary>
    [TestMethod]
    public async Task NewFolder_ExtractsWithoutAsking()
    {
        RemoteArchiveOutcome outcome = await Service().ExtractAsync(
            Guid.Empty, RemoteArchiveFormat.Tar, _root + "/pack.tar", _root + "/unpacked",
            resolveConflict: (_, _) => throw new AssertFailedException("新文件夹没有同名文件。"));
        Assert.AreEqual(RemoteArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.IsNull(outcome.Merge);
        Assert.AreEqual("new", await Cat("unpacked/same.txt"));
    }

    /// <summary>问完之后目标多了一处同名(个数对不上):一个文件都不搬,报「目标被改过」,临时文件夹删掉。</summary>
    [TestMethod]
    public async Task Merge_RefusesWhenTheDestinationChanged()
    {
        string staging = RemoteArchive.StagingPath(_root + "/dest", "test");
        await Run("mkdir -p " + RemoteSha256.Quote(staging) + " && tar -xf " + RemoteSha256.Quote(_root + "/pack.tar") + " -C " + RemoteSha256.Quote(staging));

        // 四处同名只给了三个决定。
        string command = RemoteArchive.BuildMergeCommand(staging, _root + "/dest", "rrr", RemoteShellKind.PosixSh)!;
        (string output, _, int exit) = await Run(command);

        Assert.AreEqual(6, exit);
        Assert.AreEqual(RemoteArchive.ChangedMarker, output.Trim());
        Assert.AreEqual("old", await Cat("dest/same.txt"));
        Assert.AreSequenceEqual([".env", "clash", "keep.txt", "same.txt", "sub"], await List("dest"));
    }

    /// <summary>删临时文件夹的命令只认 <see cref="RemoteArchive.StagingPrefix" /> 起名的文件夹。</summary>
    [TestMethod]
    public async Task RemoveStaging_OnlyRemovesStagingFolders()
    {
        (_, _, int exit) = await Run(RemoteArchive.BuildRemoveStagingCommand(_root + "/dest", RemoteShellKind.PosixSh)!);
        Assert.AreEqual(0, exit);
        Assert.AreEqual("old", await Cat("dest/same.txt"), "名字不对的文件夹不删。");
    }

    /// <summary>服务背后接一个把命令转给本机 sh 的假 SSH 客户端。</summary>
    private static RemoteArchiveService Service()
    {
        ISshClientWrapper client = Substitute.For<ISshClientWrapper>();
        client.IsConnected.Returns(true);
        client.RunCommandDetailedAsync(RemoteShellProbe.PosixProbeCommand, Arg.Any<CancellationToken>())
              .Returns(new RemoteCommandResult(PosixAnswer, "", 0));
        client.StreamCommandAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<bool, string, ValueTask>>(), Arg.Any<CancellationToken>())
              .Returns(async call =>
              {
                  (string output, string error, int exit) = await Run(call.ArgAt<string>(0));
                  Func<bool, string, ValueTask> onLine = call.Arg<Func<bool, string, ValueTask>>();
                  string[] outLines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                  string[] errLines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                  foreach (string line in outLines)
                  {
                      await onLine(false, line.TrimEnd('\r'));
                  }
                  foreach (string line in errLines)
                  {
                      await onLine(true, line.TrimEnd('\r'));
                  }
                  return new RemoteCommandStreamResult(exit, outLines.Length + errLines.Length);
              });
        ISshConnectionService connections = Substitute.For<ISshConnectionService>();
        connections.GetClient(Arg.Any<Guid>()).Returns(client);
        connections.GetSession(Arg.Any<Guid>()).Returns((Core.Models.SshSession?)null);
        return new RemoteArchiveService(connections);
    }

    private async Task<string> Cat(string relative)
    {
        (string output, string error, int exit) = await Run("cat " + RemoteSha256.Quote(_root + "/" + relative));
        Assert.AreEqual(0, exit, error);
        return output;
    }

    private async Task<string[]> List(string relative)
    {
        (string output, _, _) = await Run("ls -A " + RemoteSha256.Quote(_root + "/" + relative));
        string[] names = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    /// <summary>像 sshd 那样:登录 shell <c>-c</c> 整行命令。PATH 先放 /usr/bin,Windows 上才不会撞到 System32 的 tar.exe。</summary>
    private static async Task<(string Output, string Error, int ExitCode)> Run(string commandLine)
    {
        var start = new ProcessStartInfo(_sh!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _workDir,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("PATH=/usr/bin:/bin:$PATH; export PATH; " + commandLine);
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        string error = await stderr;
        return (await stdout, error, process.ExitCode);
    }
}
