using System.Text;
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
    public void CompressCommand_RejectsFormatsThatCanOnlyBeExtracted() =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            RemoteArchive.BuildCompressCommand(RemoteArchiveFormat.TarXz, "/srv/a.tar.xz", ["/srv/a"], RemoteShellKind.Bash));

    [TestMethod]
    [DataRow(RemoteArchiveFormat.Zip, "need unzip;", "unzip -o -q \"$1\" -d \"$2\"")]
    [DataRow(RemoteArchiveFormat.Tar, "need tar;", "tar -xf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarGz, "need gzip;", "tar -xzf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarBz2, "need bzip2;", "tar -xjf \"$1\" -C \"$2\"")]
    [DataRow(RemoteArchiveFormat.TarXz, "need xz;", "tar -xJf \"$1\" -C \"$2\"")]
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
}
