using System.Text;
using VelaShell.Core.Archives;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Tests.Sftp;

/// <summary>
/// 远端压缩 / 解压的纯函数部分:认格式、默认名、基准目录、引号与转义、缺工具标记与安装命令。
/// 命令在真的 sh 上跑不跑得通见 <see cref="RemoteArchiveShellTests" />。
/// </summary>
[TestClass]
[TestCategory("Sftp")]
public sealed class RemoteArchiveTests
{
    [TestMethod]
    [DataRow("a.zip", RemoteArchiveFormat.Zip)]
    [DataRow("A.ZIP", RemoteArchiveFormat.Zip)]
    [DataRow("a.tar", RemoteArchiveFormat.Tar)]
    [DataRow("site.tar.gz", RemoteArchiveFormat.TarGz)]
    [DataRow("site.tgz", RemoteArchiveFormat.TarGz)]
    [DataRow("x.tar.bz2", RemoteArchiveFormat.TarBz2)]
    [DataRow("x.tbz2", RemoteArchiveFormat.TarBz2)]
    [DataRow("x.tbz", RemoteArchiveFormat.TarBz2)]
    [DataRow("x.tar.xz", RemoteArchiveFormat.TarXz)]
    [DataRow("x.txz", RemoteArchiveFormat.TarXz)]
    [DataRow("x.tar.zst", RemoteArchiveFormat.TarZst)]
    [DataRow("x.TZST", RemoteArchiveFormat.TarZst)]
    public void DetectFormat_RecognisesSuffixes(string name, RemoteArchiveFormat expected) =>
        Assert.AreEqual(expected, RemoteArchive.DetectFormat(name));

    [TestMethod]
    [DataRow("notes.txt")]
    [DataRow("dump.gz")]
    [DataRow("zip")]
    [DataRow("archive.zip.bak")]
    public void DetectFormat_IgnoresOtherNames(string name) => Assert.IsNull(RemoteArchive.DetectFormat(name));

    [TestMethod]
    [DataRow("site.tar.gz", "site")]
    [DataRow("site.TGZ", "site")]
    [DataRow("a.b.zip", "a.b")]
    [DataRow("readme.md", "readme.md")]
    [DataRow(".zip", ".zip")]
    public void StripArchiveExtension_RemovesOnlyTheArchiveSuffix(string name, string expected) =>
        Assert.AreEqual(expected, RemoteArchive.StripArchiveExtension(name));

    [TestMethod]
    public void DefaultArchiveName_FollowsExplorer()
    {
        Assert.AreEqual("logs.zip", RemoteArchive.DefaultArchiveName("logs", isDirectory: true, RemoteArchiveFormat.Zip));
        Assert.AreEqual("v1.2.tar.gz", RemoteArchive.DefaultArchiveName("v1.2", isDirectory: true, RemoteArchiveFormat.TarGz),
            "目录名里的点不是扩展名");
        Assert.AreEqual("report.tar", RemoteArchive.DefaultArchiveName("report.txt", isDirectory: false, RemoteArchiveFormat.Tar));
        Assert.AreEqual(".bashrc.zip", RemoteArchive.DefaultArchiveName(".bashrc", isDirectory: false, RemoteArchiveFormat.Zip),
            "点开头的文件没有扩展名可去");
    }

    [TestMethod]
    public void EnsureExtension_AddsChosenSuffix_ButHonoursATypedOne()
    {
        Assert.AreEqual("/srv/out.zip", RemoteArchive.EnsureExtension("/srv/out", RemoteArchiveFormat.Zip, out RemoteArchiveFormat a));
        Assert.AreEqual(RemoteArchiveFormat.Zip, a);

        Assert.AreEqual("/srv/out.tgz", RemoteArchive.EnsureExtension("/srv/out.tgz", RemoteArchiveFormat.Zip, out RemoteArchiveFormat b));
        Assert.AreEqual(RemoteArchiveFormat.TarGz, b, "写了 .tgz 就按 tar.gz 压");

        Assert.AreEqual("/srv/out.tar.xz.zip", RemoteArchive.EnsureExtension("/srv/out.tar.xz", RemoteArchiveFormat.Zip, out RemoteArchiveFormat c));
        Assert.AreEqual(RemoteArchiveFormat.Zip, c, "只能解压的格式不能拿来压,补上所选格式");
    }

    [TestMethod]
    public void ResolveBase_UsesTheSharedParent_AndGuardsLeadingDashes()
    {
        string baseDir = RemoteArchive.ResolveBase(["/srv/app/logs", "/srv/app/-v.txt", "/srv/app/conf/"], out IReadOnlyList<string> relative);
        Assert.AreEqual("/srv/app", baseDir);
        Assert.AreSequenceEqual(["logs", "./-v.txt", "conf"], relative);
    }

    [TestMethod]
    public void ResolveBase_FallsBackToTheCommonAncestor()
    {
        Assert.AreEqual("/srv", RemoteArchive.ResolveBase(["/srv/a/x", "/srv/b/y"], out IReadOnlyList<string> relative));
        Assert.AreSequenceEqual(["a/x", "b/y"], relative);

        Assert.AreEqual("/", RemoteArchive.ResolveBase(["/etc", "/srv/b"], out IReadOnlyList<string> fromRoot));
        Assert.AreSequenceEqual(["etc", "srv/b"], fromRoot);

        Assert.AreEqual("/srv", RemoteArchive.ResolveBase(["/srv/ab", "/srv/a/c"], out _), "按段比,不按字符前缀");
    }

    [TestMethod]
    public void ResolveBase_RejectsRootAndRelativePaths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.ResolveBase(["/"], out _));
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.ResolveBase(["srv/a"], out _));
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.ResolveBase([], out _));
    }

    /// <summary>用户给的路径一个字节都不进脚本:只出现在 <c>sh -c '脚本' vela-archive</c> 之后的参数里。</summary>
    [TestMethod]
    public void CompressCommand_PassesPathsAsQuotedArguments()
    {
        string command = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Zip, "/srv/it's.zip", ["/srv/$(rm -rf x)", "/srv/a b"], RemoteShellKind.Bash, tempToken: "T")!;

        string[] parts = SplitAfterScript(command);
        Assert.AreSequenceEqual(
            ["'/srv'", "'/srv/.it'\\''s.vela-T.zip'", "'/srv/it'\\''s.zip'", "'/srv'", "'$(rm -rf x)'", "'a b'"],
            parts);
        Assert.Contains("zip -r -q -y \"$t\" \"$@\"", command);
        Assert.Contains("need zip;", command);
        Assert.DoesNotContain("LC_ALL=C", command, "UTF-8 会话不转义参数");
    }

    [TestMethod]
    public void TarZstCompress_PipesThroughZstd()
    {
        string command = RemoteArchive.BuildCompressCommand(RemoteArchiveFormat.TarZst, "/srv/a.tar.zst", ["/srv/a"], RemoteShellKind.PosixSh, tempToken: "t")!;
        Assert.Contains("need tar; need zstd;", command);
        Assert.Contains("tar --use-compress-program=zstd -cf \"$t\" \"$@\"", command);
        Assert.AreSequenceEqual(["'/srv'", "'/srv/.a.vela-t.tar.zst'", "'/srv/a.tar.zst'", "'/srv'", "'a'"], SplitAfterScript(command));
    }

    [TestMethod]
    public void CompressCommand_RejectsFormatsThatCanOnlyBeExtracted() =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            RemoteArchive.BuildCompressCommand(RemoteArchiveFormat.TarXz, "/srv/a.tar.xz", ["/srv/a"], RemoteShellKind.Bash));

    [TestMethod]
    [DataRow(RemoteArchiveFormat.Zip, "need unzip;", "unzip -o \"$1\" -d \"$2\"")]
    [DataRow(RemoteArchiveFormat.Tar, "need tar;", "tar -xf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarGz, "need gzip;", "tar -xzf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarBz2, "need bzip2;", "tar -xjf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarXz, "need xz;", "tar -xJf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarZst, "need zstd;", "zstd -dcq -- \"$1\" | tar -xf - -C \"$2\"")]
    public void ExtractCommand_PicksTheToolForTheFormat(RemoteArchiveFormat format, string check, string work)
    {
        string command = RemoteArchive.BuildExtractCommand(format, "/srv/a", "/srv/out dir", RemoteShellKind.PosixSh)!;
        Assert.Contains(check, command);
        Assert.Contains(work, command);
        Assert.AreSequenceEqual(["'/srv/a'", "'/srv/out dir'"], SplitAfterScript(command));
    }

    [TestMethod]
    public void NonPosixShell_IsRefused()
    {
        Assert.ThrowsExactly<NotSupportedException>(() =>
            RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, "/a.zip", "/a", RemoteShellKind.NonPosix));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            RemoteArchive.BuildCompressCommand(RemoteArchiveFormat.Zip, "/a.zip", ["/a"], RemoteShellKind.Unknown));
    }

    /// <summary>fish 的单引号里 <c>\</c> 与 <c>'</c> 是转义符(规则与 <see cref="RemoteSearch.QuoteFor" /> 相同)。</summary>
    [TestMethod]
    public void FishLoginShell_QuotesWithFishRules()
    {
        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Tar, "/srv/it's\\.tar", "/srv/x", RemoteShellKind.Fish)!;
        Assert.EndsWith("vela-archive '/srv/it\\'s\\\\.tar' '/srv/x'", command);
    }

    /// <summary>GBK 会话:路径编成会话字节、写成八进制,脚本开头还原;编不进去的整次拒绝。</summary>
    [TestMethod]
    public void NonUtf8Session_EscapesArguments_OrRefusesUnencodablePaths()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("GBK");

        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, "/数据.zip", "/a", RemoteShellKind.Bash, gbk)!;
        Assert.Contains("LC_ALL=C", command);
        // 「数」在 GBK 里是 CA FD,「据」是 BE DD。
        Assert.EndsWith("vela-archive '\\057\\312\\375\\276\\335\\056\\172\\151\\160' '\\057\\141'", command);

        Assert.IsNull(RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, "/😀.zip", "/a", RemoteShellKind.Bash, gbk),
            "GBK 里没有的字符:不发命令");
    }

    [TestMethod]
    public void ToolMissingMarker_IsParsed()
    {
        Assert.IsTrue(RemoteArchive.TryParseToolMissing("VELA-ARCHIVE-NO-TOOL zip apt-get root", out RemoteToolMissing full));
        Assert.AreEqual(new RemoteToolMissing("zip", "apt-get", RemoteInstallPrivilege.Root), full);

        Assert.IsTrue(RemoteArchive.TryParseToolMissing("VELA-ARCHIVE-NO-TOOL unzip - su", out RemoteToolMissing noManager));
        Assert.AreEqual(new RemoteToolMissing("unzip", null, RemoteInstallPrivilege.Su), noManager, "- 表示一个包管理器都没找到");

        Assert.IsTrue(RemoteArchive.TryParseToolMissing("VELA-ARCHIVE-NO-TOOL tar dnf", out RemoteToolMissing old));
        Assert.AreEqual(RemoteInstallPrivilege.Sudo, old.Privilege, "没有提权那一段时按 sudo");

        Assert.IsFalse(RemoteArchive.TryParseToolMissing("adding: logs/ (stored 0%)", out _));
        Assert.IsFalse(RemoteArchive.TryParseToolMissing("VELA-ARCHIVE-NO-TOOL", out _));
    }

    /// <summary>各家包管理器的写法:Debian 系先 update、xz 包名是 xz-utils,Alpine 不依赖本地索引,OpenWrt 先 update。</summary>
    [TestMethod]
    [DataRow("zip", "apt-get", "sudo apt-get update && sudo apt-get install -y zip")]
    [DataRow("zstd", "apt-get", "sudo apt-get update && sudo apt-get install -y zstd")]
    [DataRow("zstd", "brew", "brew install zstd")]
    [DataRow("xz", "apt-get", "sudo apt-get update && sudo apt-get install -y xz-utils")]
    [DataRow("xz", "dnf", "sudo dnf install -y xz")]
    [DataRow("zip", "yum", "sudo yum install -y zip")]
    [DataRow("bzip2", "zypper", "sudo zypper install -y bzip2")]
    [DataRow("unzip", "apk", "sudo apk add --no-cache unzip")]
    [DataRow("zip", "pacman", "sudo pacman -S --needed --noconfirm zip")]
    [DataRow("zip", "pkg", "sudo pkg install -y zip")]
    [DataRow("unzip", "opkg", "sudo opkg update && sudo opkg install unzip")]
    public void InstallCommand_MatchesThePackageManager(string tool, string manager, string expected) =>
        Assert.AreEqual(expected, RemoteArchive.InstallCommand(new(tool, manager, RemoteInstallPrivilege.Sudo)));

    /// <summary>7z 的包名各家不同;openSUSE 与 OpenWrt 各版本不一,不给命令。</summary>
    [TestMethod]
    [DataRow("apt-get", "sudo apt-get update && sudo apt-get install -y p7zip-full")]
    [DataRow("dnf", "sudo dnf install -y p7zip p7zip-plugins")]
    [DataRow("yum", "sudo yum install -y p7zip p7zip-plugins")]
    [DataRow("apk", "sudo apk add --no-cache 7zip")]
    [DataRow("pacman", "sudo pacman -S --needed --noconfirm 7zip")]
    [DataRow("brew", "brew install sevenzip")]
    [DataRow("pkg", "sudo pkg install -y 7-zip")]
    [DataRow("zypper", null)]
    [DataRow("opkg", null)]
    public void InstallCommand_SevenZipPackageNames(string manager, string? expected) =>
        Assert.AreEqual(expected, RemoteArchive.InstallCommand(new("7z", manager, RemoteInstallPrivilege.Sudo)));

    [TestMethod]
    public void EncryptedZipCompress_PassesThePasswordAsAnArgument_AndPicksTheTool()
    {
        string aes = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Zip, "/srv/a.zip", ["/srv/a"], RemoteShellKind.PosixSh, tempToken: "t",
            encryption: new ArchiveEncryption("p'w $(x)"))!;
        Assert.Contains("-mem=AES256", aes);
        Assert.Contains("need 7z", aes);
        Assert.Contains("pw=$5; shift 5;", aes);
        Assert.DoesNotContain("p'w", aes[..aes.IndexOf("' vela-archive ", StringComparison.Ordinal)], "密码不进脚本正文,只作位置参数。");
        Assert.AreSequenceEqual(["'/srv'", "'/srv/.a.vela-t.zip'", "'/srv/a.zip'", "'/srv'", @"'p'\''w $(x)'", "'a'"], SplitAfterScript(aes));

        string legacy = RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Zip, "/srv/a.zip", ["/srv/a"], RemoteShellKind.PosixSh,
            encryption: new ArchiveEncryption("pw", ArchiveEncryptionMethod.ZipCrypto))!;
        Assert.Contains("zip -r -q -y -P \"$pw\"", legacy);
        Assert.DoesNotContain("7z", legacy);
    }

    [TestMethod]
    public void EncryptedCompress_RefusesTarAndNonAsciiPasswords()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Tar, "/srv/a.tar", ["/srv/a"], RemoteShellKind.PosixSh, encryption: new ArchiveEncryption("pw")));
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.BuildCompressCommand(
            RemoteArchiveFormat.Zip, "/srv/a.zip", ["/srv/a"], RemoteShellKind.PosixSh, encryption: new ArchiveEncryption("密码")));
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.BuildExtractCommand(
            RemoteArchiveFormat.Zip, "/srv/a.zip", "/srv/a", RemoteShellKind.PosixSh, password: "tab\there"));
    }

    [TestMethod]
    public void ZipExtractWithPassword_PrefersSevenZip_AndTestsBeforeWriting()
    {
        string command = RemoteArchive.BuildExtractCommand(RemoteArchiveFormat.Zip, "/srv/a.zip", "/srv/out", RemoteShellKind.PosixSh, password: "pw")!;
        Assert.IsLessThan(command.IndexOf("\" x -bd", StringComparison.Ordinal), command.IndexOf("\" t -bd", StringComparison.Ordinal), "先 7z t 核对,再 7z x。");
        Assert.Contains("unzip -o -P \"$pw\"", command);
        Assert.AreSequenceEqual(["'/srv/a.zip'", "'/srv/out'", "'pw'"], SplitAfterScript(command));
    }

    [TestMethod]
    public void TryParsePassword_ReadsTheMarker()
    {
        Assert.IsTrue(RemoteArchive.TryParsePassword("VELA-ARCHIVE-PASSWORD required", out bool wrong));
        Assert.IsFalse(wrong);
        Assert.IsTrue(RemoteArchive.TryParsePassword("VELA-ARCHIVE-PASSWORD wrong\r", out wrong));
        Assert.IsTrue(wrong);
        Assert.IsFalse(RemoteArchive.TryParsePassword("inflating: VELA-ARCHIVE-PASSWORD", out _));
    }

    /// <summary>root 不加前缀;没有 sudo 的整串包进 su -c;Homebrew 拒绝以 root 跑,永远不提权。</summary>
    [TestMethod]
    public void InstallCommand_FollowsThePrivilege()
    {
        Assert.AreEqual("apt-get update && apt-get install -y zip",
            RemoteArchive.InstallCommand(new("zip", "apt-get", RemoteInstallPrivilege.Root)));
        Assert.AreEqual("su -c 'apt-get update && apt-get install -y zip'",
            RemoteArchive.InstallCommand(new("zip", "apt-get", RemoteInstallPrivilege.Su)));
        Assert.AreEqual("su -c 'dnf install -y unzip'",
            RemoteArchive.InstallCommand(new("unzip", "dnf", RemoteInstallPrivilege.Su)));
        Assert.AreEqual("brew install zip", RemoteArchive.InstallCommand(new("zip", "brew", RemoteInstallPrivilege.Sudo)));
        Assert.AreEqual("brew install zip", RemoteArchive.InstallCommand(new("zip", "brew", RemoteInstallPrivilege.Root)));
    }

    /// <summary>认不得的包管理器、认不得的工具名(标记来自远端输出,可能被篡改)都不拼命令。</summary>
    [TestMethod]
    public void InstallCommand_RefusesUnknownInput()
    {
        Assert.IsNull(RemoteArchive.InstallCommand(new("zip", null, RemoteInstallPrivilege.Sudo)));
        Assert.IsNull(RemoteArchive.InstallCommand(new("zip", "nix-env", RemoteInstallPrivilege.Sudo)));
        Assert.IsNull(RemoteArchive.InstallCommand(new("zip;rm", "apt-get", RemoteInstallPrivilege.Root)));
        Assert.IsNull(RemoteArchive.InstallCommand(new("sh", "apt-get", RemoteInstallPrivilege.Sudo)));
    }

    /// <summary>
    /// <c>sh -c '脚本' vela-archive</c> 之后的参数(仍带引号)。脚本本体是一个单引号串,内部没有单引号,找到第二个单引号就是它的结尾。
    /// </summary>
    private static string[] SplitAfterScript(string command)
    {
        const string marker = "' vela-archive ";
        int index = command.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsGreaterThan(0, index, command);
        string tail = command[(index + marker.Length)..];
        var parts = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < tail.Length; i++)
        {
            char c = tail[i];
            if (c == ' ' && !quoted)
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }
            if (c == '\\' && !quoted && i + 1 < tail.Length)
            {
                // POSIX 写法 '\'' 中间那个被转义的引号:原样收下,不翻转引号状态。
                current.Append(c).Append(tail[++i]);
                continue;
            }
            if (c == '\'')
            {
                quoted = !quoted;
            }
            current.Append(c);
        }
        parts.Add(current.ToString());
        return [.. parts];
    }
    [TestMethod]
    [DataRow("VELA-ARCHIVE-CONFLICT C sub/a b.txt", true, true, "sub/a b.txt")]
    [DataRow("VELA-ARCHIVE-CONFLICT M logs", true, false, "logs")]
    [DataRow("VELA-ARCHIVE-CONFLICT X logs", false, false, "")]
    [DataRow("VELA-ARCHIVE-CONFLICT C", false, false, "")]
    [DataRow("prefix VELA-ARCHIVE-CONFLICT C a", false, false, "")]
    public void TryParseConflict_ReadsKindAndPath(string line, bool parsed, bool isFile, string relative)
    {
        Assert.AreEqual(parsed, RemoteArchive.TryParseConflict(line, out bool file, out string path));
        Assert.AreEqual((isFile, relative), (file, path));
    }

    /// <summary>合并命令:决定串只认 r / k;路径只作位置参数,不进脚本;只删临时文件夹前缀的目录。</summary>
    [TestMethod]
    public void MergeCommand_TakesDecisionsAsAnArgument_AndRefusesOthers()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.BuildMergeCommand("/d/.vela-x-1", "/d", "ry", RemoteShellKind.Bash));
        Assert.ThrowsExactly<ArgumentException>(() => RemoteArchive.BuildMergeCommand("d/.vela-x-1", "/d", "r", RemoteShellKind.Bash));

        string command = RemoteArchive.BuildMergeCommand("/srv/it's/.vela-x-1", "/srv/it's", "rk", RemoteShellKind.Bash)!;
        Assert.EndsWith(" 'rk'", command);
        Assert.Contains(@"'/srv/it'\''s'", command);
        Assert.Contains(".vela-x-?*) rm -rf", command);
        Assert.AreEqual("/srv/x/.vela-x-ab", RemoteArchive.StagingPath("/srv/x/", "ab"));
    }
}
