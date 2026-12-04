using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using VelaShell.Core.Archives;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Tests.Sftp;

/// <summary>
/// 拼出来的压缩 / 解压命令在<b>真的 sh</b> 上跑:像 sshd 那样把整行交给 <c>sh -c</c>,看包里有什么、解出来对不对、
/// 名字里的命令替换有没有被执行、失败时有没有留下半截文件。
/// </summary>
/// <remarks>
/// 本机有什么就用什么(Windows 用 Git for Windows 带的 sh 与 GNU tar);没有 sh 时记 Inconclusive(<c>[SKIP]</c>)。
/// zip / unzip 本机没有时(Git for Windows 默认不带),验的是「缺工具」那条路。
/// </remarks>
[TestClass]
[TestCategory("Sftp")]
public sealed class RemoteArchiveShellTests
{
    /// <summary>名字里带着引号、命令替换、反引号与分隔符 —— 要原样进包、原样解出来,而不是被执行。</summary>
    private const string NastyName = "it's $(touch PWNED) `touch PWNED2` ;& x.txt";

    private static string? _sh;
    private static string _workDir = string.Empty;
    private string _root = string.Empty;

    [ClassInitialize]
    public static void FindShell(TestContext _)
    {
        _sh = RemoteSearchShellTests.FindSh();
        if (_sh is not null)
        {
            _workDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"vela-archive-cwd-{Guid.NewGuid():N}")).FullName;
        }
    }

    [ClassCleanup]
    public static void RemoveWorkDir()
    {
        if (_workDir.Length == 0)
        {
            return;
        }
        try
        {
            Directory.Delete(_workDir, recursive: true);
        }
        catch (IOException)
        {
            // 删不掉不影响断言。
        }
    }

    /// <summary>每条用例一份夹具:<c>src/</c> 下一个目录、一个普通文件、一个名字很脏的文件。夹具由 sh 自己建,路径就是 sh 眼里的路径。</summary>
    [TestInitialize]
    public async Task CreateFixture()
    {
        RequireSh();
        (string output, _, int exit) = await Run(
            "sh -c 'd=$(mktemp -d) && mkdir -p \"$d/src/dir1/deep\" && printf \"alpha\\n\" > \"$d/src/dir1/deep/a.txt\" && " +
            "printf \"bravo\\n\" > \"$d/src/b.txt\" && printf \"nasty\\n\" > \"$d/src/$1\" && echo \"$d\"' fixture " +
            RemoteSha256.Quote(NastyName));
        Assert.AreEqual(0, exit, output);
        _root = output.Trim();
    }

    [TestCleanup]
    public async Task RemoveFixture()
    {
        if (_sh is not null && _root.StartsWith('/'))
        {
            await Run("rm -rf " + RemoteSha256.Quote(_root));
        }
    }

    /// <summary>混选(目录 + 文件)压成 tar.gz 落进还不存在的目录,再解到同名文件夹:内容一字不差,没有临时文件剩下。</summary>
    [TestMethod]
    public async Task TarGz_MixedSelection_RoundTrips()
    {
        string archive = _root + "/out/pack.tar.gz";
        await Compress(RemoteArchiveFormat.TarGz, archive, _root + "/src/dir1", _root + "/src/b.txt", _root + "/src/" + NastyName);

        string destination = _root + "/out/" + RemoteArchive.StripArchiveExtension("pack.tar.gz");
        await Extract(RemoteArchiveFormat.TarGz, archive, destination);

        Assert.AreEqual("alpha", await Cat(destination + "/dir1/deep/a.txt"));
        Assert.AreEqual("bravo", await Cat(destination + "/b.txt"));
        Assert.AreEqual("nasty", await Cat(destination + "/" + NastyName));
        Assert.AreSequenceEqual(["pack", "pack.tar.gz"], await List(_root + "/out"), "临时文件改名后不剩");
        await AssertNothingExecuted();
    }

    /// <summary>tar 解到当前文件夹:与压缩包同一目录,条目直接落在旁边。</summary>
    [TestMethod]
    public async Task Tar_ExtractsHere()
    {
        string archive = _root + "/src/b.tar";
        await Compress(RemoteArchiveFormat.Tar, archive, _root + "/src/b.txt");
        await Run("rm -f " + RemoteSha256.Quote(_root + "/src/b.txt"));

        await Extract(RemoteArchiveFormat.Tar, archive, _root + "/src");

        Assert.AreEqual("bravo", await Cat(_root + "/src/b.txt"));
    }

    /// <summary>压缩失败(条目不存在):已有的同名压缩包原封不动,临时文件被删掉。</summary>
    [TestMethod]
    public async Task FailedCompression_LeavesTheExistingArchiveAlone()
    {
        string archive = _root + "/src/keep.tar";
        await Run("printf old > " + RemoteSha256.Quote(archive));

        string command = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Tar, archive, [_root + "/src/missing"], RemoteShellKind.PosixSh)!;
        (_, _, int exit) = await Run(command);

        Assert.AreNotEqual(0, exit);
        Assert.AreEqual("old", await Cat(archive));
        Assert.DoesNotContain(name => name.Contains(".vela-", StringComparison.Ordinal), await List(_root + "/src"), "临时文件被清掉");
    }

    /// <summary>远端没有 tar:打印缺工具标记(带上找到的包管理器,这里一个都没有)、退出码 3,什么都不建。</summary>
    [TestMethod]
    public async Task MissingTool_PrintsTheMarker_AndTouchesNothing()
    {
        string empty = _root + "/empty-path";
        await Run("mkdir -p " + RemoteSha256.Quote(empty));
        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Tar, _root + "/src/b.tar", _root + "/never", RemoteShellKind.PosixSh)!;

        // PATH 只剩一个空目录:command -v 是内建的,照样答得出「没有」。sh 本身按绝对路径叫(Git for Windows 上 /bin 映射到 /usr/bin)。
        Assert.StartsWith("sh -c ", command);
        (string output, _, int exit) = await Run(
            "PATH=" + RemoteSha256.Quote(empty) + "; export PATH; /bin/" + command, overridePath: true);

        Assert.AreEqual(3, exit, output);
        Assert.IsTrue(RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missing), output);
        Assert.AreEqual("tar", missing.Tool);
        Assert.IsNull(missing.PackageManager);
        // PATH 里没有 id 也没有 sudo:读不出 uid 按非 root,没有 sudo 就只能 su。
        Assert.AreEqual(RemoteInstallPrivilege.Su, missing.Privilege);
        Assert.DoesNotContain("never", await List(_root));
    }

    /// <summary>
    /// 提权方式由脚本探:uid 是 0 就是 root(哪怕也有 sudo);不是 root 而有 sudo 就是 sudo。
    /// 用 PATH 上的假 <c>id</c> / <c>sudo</c> 顶替,PATH 里没有 tar,所以一定走到缺工具那一步。
    /// </summary>
    [TestMethod]
    [DataRow("0", true, "root")]
    [DataRow("1000", true, "sudo")]
    public async Task MissingTool_ReportsHowToGainPrivilege(string uid, bool withSudo, string expected)
    {
        string shim = _root + "/shim-" + expected;
        (string created, _, int made) = await Run(
            "sh -c 'mkdir -p \"$1\" && printf \"#!/bin/sh\\necho %s\\n\" \"$2\" > \"$1/id\" && chmod +x \"$1/id\" && " +
            "if [ \"$3\" = yes ]; then printf \"#!/bin/sh\\nexit 0\\n\" > \"$1/sudo\" && chmod +x \"$1/sudo\"; fi' shim " +
            RemoteSha256.Quote(shim) + " " + uid + " " + (withSudo ? "yes" : "no"));
        Assert.AreEqual(0, made, created);
        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Tar, _root + "/src/b.tar", _root + "/never", RemoteShellKind.PosixSh)!;

        (string output, _, int exit) = await Run(
            "PATH=" + RemoteSha256.Quote(shim) + "; export PATH; /bin/" + command, overridePath: true);

        Assert.AreEqual(3, exit, output);
        Assert.IsTrue(RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missing), output);
        Assert.AreEqual(expected == "root" ? RemoteInstallPrivilege.Root : RemoteInstallPrivilege.Sudo, missing.Privilege);
    }

    /// <summary>zip / unzip 都在就验往返;不在就验「缺 zip」的提示(Git for Windows 默认不带 zip)。</summary>
    [TestMethod]
    public async Task Zip_RoundTrips_OrReportsTheMissingTool()
    {
        string archive = _root + "/src/pack.zip";
        string compress = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Zip, archive, [_root + "/src/dir1", _root + "/src/" + NastyName], RemoteShellKind.PosixSh)!;
        (string output, string error, int exit) = await Run(compress);
        if (RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missingTool))
        {
            Assert.AreEqual(3, exit);
            Assert.AreEqual("zip", missingTool.Tool);
            Assert.DoesNotContain("pack.zip", await List(_root + "/src"));
            return;
        }
        Assert.AreEqual(0, exit, error);

        string extract = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, archive, _root + "/unzipped", RemoteShellKind.PosixSh)!;
        (output, error, exit) = await Run(extract);
        if (RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missingUnzip))
        {
            Assert.AreEqual("unzip", missingUnzip.Tool);
            return;
        }
        Assert.AreEqual(0, exit, error);
        Assert.AreEqual("alpha", await Cat(_root + "/unzipped/dir1/deep/a.txt"));
        Assert.AreEqual("nasty", await Cat(_root + "/unzipped/" + NastyName));
        await AssertNothingExecuted();
    }

    /// <summary>zstd 在就验 tar.zst 往返(包里路径、脏名字原样);不在就验「缺 zstd」的提示、不留包。</summary>
    [TestMethod]
    public async Task TarZst_RoundTrips_OrReportsTheMissingTool()
    {
        string archive = _root + "/src/pack.tar.zst";
        string compress = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.TarZst, archive, [_root + "/src/dir1", _root + "/src/" + NastyName], RemoteShellKind.PosixSh)!;
        (string output, string error, int exit) = await Run(compress);
        if (RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missing))
        {
            Assert.AreEqual(3, exit);
            Assert.AreEqual("zstd", missing.Tool);
            Assert.DoesNotContain("pack.tar.zst", await List(_root + "/src"));
            return;
        }
        Assert.AreEqual(0, exit, output + error);

        await Extract(RemoteArchiveFormat.TarZst, archive, _root + "/out");
        Assert.AreEqual("alpha", await Cat(_root + "/out/dir1/deep/a.txt"));
        Assert.AreEqual("nasty", await Cat(_root + "/out/" + NastyName));
        await AssertNothingExecuted();
    }

    /// <summary>
    /// 别处做出来的 zip(这里由 .NET 现做,本机没有 zip 时也验得到解压那一边):解到目标目录,目录层级与内容不变。
    /// </summary>
    [TestMethod]
    public async Task Unzip_ExtractsAnArchiveMadeElsewhere()
    {
        // 夹具路径是 sh 眼里的路径;Windows 上要翻成本机路径 .NET 才写得进去。
        (string native, _, int converted) = await Run(
            (OperatingSystem.IsWindows() ? "cygpath -w " : "printf %s ") + RemoteSha256.Quote(_root));
        Assert.AreEqual(0, converted);
        using (ZipArchive zip = ZipFile.Open(Path.Combine(native.Trim(), "made.zip"), ZipArchiveMode.Create))
        {
            await using Stream entry = await zip.CreateEntry("docs/readme.txt").OpenAsync();
            await entry.WriteAsync("hello\n"u8.ToArray());
        }

        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, _root + "/made.zip", _root + "/made", RemoteShellKind.PosixSh)!;
        (string output, string error, int exit) = await Run(command);
        if (RemoteArchive.TryParseToolMissing(output.Trim(), out RemoteToolMissing missingTool))
        {
            Assert.AreEqual("unzip", missingTool.Tool);
            return;
        }
        Assert.AreEqual(0, exit, output + error);
        Assert.AreEqual("hello", await Cat(_root + "/made/docs/readme.txt"));
    }

    /// <summary>
    /// 加密 zip(这里由 VelaShell 自己建传统加密的包,unzip 与 7z 都认):不给密码 → 要密码标记、目标目录不留;
    /// 错密码 → wrong 标记;对的密码 → 解开。远端有 7z 时走 7z,没有走 unzip -P,两条路结论一样。
    /// </summary>
    [TestMethod]
    public async Task EncryptedZip_AsksForThePassword_ThenExtracts()
    {
        (string native, _, int converted) = await Run(
            (OperatingSystem.IsWindows() ? "cygpath -w " : "printf %s ") + RemoteSha256.Quote(_root));
        Assert.AreEqual(0, converted);
        string nativeRoot = native.Trim();
        File.WriteAllText(Path.Combine(nativeRoot, "secret.txt"), "hidden\n");
        var local = new LocalArchiveService(() => new LocalArchiveEnvironment(OperatingSystem.IsWindows(), null, null, null));
        LocalArchiveOutcome made = await local.CompressAsync(
            LocalArchiveFormat.Zip, Path.Combine(nativeRoot, "enc.zip"), [Path.Combine(nativeRoot, "secret.txt")],
            new ArchiveEncryption("Remote-Pw1", ArchiveEncryptionMethod.ZipCrypto));
        Assert.AreEqual(LocalArchiveStatus.Completed, made.Status, made.Detail);

        string archive = _root + "/enc.zip";
        string destination = _root + "/out";
        (string output, string error, int exit) = await Run(RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, archive, destination, RemoteShellKind.PosixSh)!);
        if (RemoteArchive.TryParseToolMissing(output.Trim(), out _))
        {
            Assert.Inconclusive("[SKIP] 本机没有 unzip。");
        }
        Assert.IsTrue(RemoteArchive.TryParsePassword(output.Trim(), out bool wrong), output + error);
        Assert.IsFalse(wrong);
        Assert.AreEqual(4, exit);
        Assert.DoesNotContain("out", await List(_root), "要密码时不留新建的空目录。");

        (output, error, exit) = await Run(RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, archive, destination, RemoteShellKind.PosixSh, password: "nope")!);
        Assert.IsTrue(RemoteArchive.TryParsePassword(output.Trim(), out wrong), output + error);
        Assert.IsTrue(wrong);
        Assert.AreEqual(5, exit);

        (output, error, exit) = await Run(RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, archive, destination, RemoteShellKind.PosixSh, password: "Remote-Pw1")!);
        Assert.AreEqual(0, exit, output + error);
        Assert.AreEqual("hidden", await Cat(destination + "/secret.txt"));
    }

    private static async Task Compress(RemoteArchiveFormat format, string archive, params string[] items)
    {
        string command = RemoteArchive.BuildCompressCommand(format, archive, items, RemoteShellKind.PosixSh)!;
        (string output, string error, int exit) = await Run(command);
        Assert.AreEqual(0, exit, output + error);
    }

    private static async Task Extract(RemoteArchiveFormat format, string archive, string destination)
    {
        string command = RemoteArchive.BuildExtractCommand(format, archive, destination, RemoteShellKind.PosixSh)!;
        (string output, string error, int exit) = await Run(command);
        Assert.AreEqual(0, exit, output + error);
    }

    private async Task AssertNothingExecuted()
    {
        Assert.IsFalse(File.Exists(Path.Combine(_workDir, "PWNED")));
        Assert.IsFalse(File.Exists(Path.Combine(_workDir, "PWNED2")));
        foreach (string directory in new[] { _root, _root + "/src" })
        {
            string[] names = await List(directory);
            Assert.DoesNotContain("PWNED", names);
            Assert.DoesNotContain("PWNED2", names);
        }
    }

    private static async Task<string> Cat(string path)
    {
        (string output, string error, int exit) = await Run("cat " + RemoteSha256.Quote(path));
        Assert.AreEqual(0, exit, error);
        return output.TrimEnd('\n', '\r');
    }

    private static async Task<string[]> List(string directory)
    {
        (string output, _, _) = await Run("ls -A " + RemoteSha256.Quote(directory));
        string[] names = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    private static void RequireSh()
    {
        if (_sh is null)
        {
            Assert.Inconclusive("[SKIP] 本机没有 POSIX sh(Windows 上要 Git for Windows)。");
        }
    }

    /// <summary>像 sshd 那样:登录 shell <c>-c</c> 整行命令。PATH 先放 /usr/bin,Windows 上才不会撞到 System32 的 tar.exe。</summary>
    private static async Task<(string Output, string Error, int ExitCode)> Run(string commandLine, bool overridePath = false)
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
        start.ArgumentList.Add(overridePath ? commandLine : "PATH=/usr/bin:/bin:$PATH; export PATH; " + commandLine);
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        string error = await stderr;
        return (await stdout, error, process.ExitCode);
    }
}
