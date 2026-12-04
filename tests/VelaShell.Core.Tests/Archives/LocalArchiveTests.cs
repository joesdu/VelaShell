using System.Text;
using VelaShell.Core.Archives;
using VelaShell.Core.Sftp;

namespace VelaShell.Core.Tests.Archives;

/// <summary>本机压缩 / 解压的纯函数:格式、默认名、工具路由、给外部工具的参数、条目名安全、zip 名字编码。</summary>
[TestClass]
[TestCategory("LocalArchive")]
public sealed class LocalArchiveTests
{
    private static readonly LocalArchiveEnvironment WindowsBare = new(true, null, @"C:\Windows\System32\tar.exe", null);
    private static readonly LocalArchiveEnvironment WindowsWithRar = new(true, @"C:\Program Files\WinRAR\WinRAR.exe", @"C:\Windows\System32\tar.exe", null);
    private static readonly LocalArchiveEnvironment WindowsNoTools = new(true, null, null, null);
    private static readonly LocalArchiveEnvironment Posix = new(false, null, null, "/bin/sh");

    [TestMethod]
    [DataRow("a.zip", LocalArchiveFormat.Zip)]
    [DataRow("A.TAR.GZ", LocalArchiveFormat.TarGz)]
    [DataRow("a.tgz", LocalArchiveFormat.TarGz)]
    [DataRow("a.tar.bz2", LocalArchiveFormat.TarBz2)]
    [DataRow("a.txz", LocalArchiveFormat.TarXz)]
    [DataRow("a.tar.zst", LocalArchiveFormat.TarZst)]
    [DataRow("A.TZST", LocalArchiveFormat.TarZst)]
    [DataRow("a.part1.rar", LocalArchiveFormat.Rar)]
    [DataRow("a.7z", LocalArchiveFormat.SevenZip)]
    public void DetectFormat_ByTheSuffix(string name, LocalArchiveFormat expected) =>
        Assert.AreEqual(expected, LocalArchive.DetectFormat(name));

    [TestMethod]
    [DataRow("a.gz")]
    [DataRow("a.txt")]
    [DataRow("zip")]
    public void DetectFormat_IgnoresOtherNames(string name) => Assert.IsNull(LocalArchive.DetectFormat(name));

    [TestMethod]
    public void Names_FollowTheRemotePane()
    {
        Assert.AreEqual("site", LocalArchive.StripArchiveExtension("site.tar.gz"));
        Assert.AreEqual("site", LocalArchive.StripArchiveExtension("site.tar.zst"));
        Assert.AreEqual(".rar", LocalArchive.StripArchiveExtension(".rar"), "去掉后为空就不去。");
        Assert.AreEqual("report.rar", LocalArchive.DefaultArchiveName("report.txt", false, LocalArchiveFormat.Rar));
        Assert.AreEqual("v1.2.zip", LocalArchive.DefaultArchiveName("v1.2", true, LocalArchiveFormat.Zip), "文件夹名里的点不当扩展名。");
    }

    [TestMethod]
    public void EnsureExtension_KeepsATypedSuffixOnlyWhenItCanBeBuiltHere()
    {
        LocalArchiveFormat[] creatable = [LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz];

        Assert.AreEqual("out.tgz", LocalArchive.EnsureExtension("out.tgz", LocalArchiveFormat.Zip, creatable, out LocalArchiveFormat typed));
        Assert.AreEqual(LocalArchiveFormat.TarGz, typed);

        Assert.AreEqual("out.rar.zip", LocalArchive.EnsureExtension("out.rar", LocalArchiveFormat.Zip, creatable, out LocalArchiveFormat chosen),
            "没装 WinRAR 时写 .rar 也建不出 RAR:按所选格式补后缀,而不是建一个名不副实的包。");
        Assert.AreEqual(LocalArchiveFormat.Zip, chosen);
    }

    [TestMethod]
    public void CompressFormats_DependOnWhatIsInstalled()
    {
        Assert.AreSequenceEqual([LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst], [.. LocalArchive.CompressFormats(WindowsBare)]);
        Assert.Contains(LocalArchiveFormat.Rar, [.. LocalArchive.CompressFormats(WindowsWithRar)]);
        Assert.DoesNotContain(LocalArchiveFormat.Rar, [.. LocalArchive.CompressFormats(Posix)]);
        Assert.AreSequenceEqual(
            [LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst], [.. LocalArchive.CompressFormats(new LocalArchiveEnvironment(false, null, null, null))], "zip / tar / tar.gz / tar.zst 走 .NET:没有 sh、没装 zip 与 zstd 也建得了。");
    }

    [TestMethod]
    public void Engines_OnWindows()
    {
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.CompressEngine(LocalArchiveFormat.Zip, WindowsWithRar), "装了 WinRAR 也不让它建 zip(名字不是 UTF-8)。");
        Assert.AreEqual(LocalArchiveEngine.WinRar, LocalArchive.CompressEngine(LocalArchiveFormat.Rar, WindowsWithRar));
        Assert.IsNull(LocalArchive.CompressEngine(LocalArchiveFormat.Rar, WindowsBare));
        Assert.IsNull(LocalArchive.CompressEngine(LocalArchiveFormat.TarXz, WindowsWithRar), "tar.xz 只解不建。");

        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.ExtractEngine(LocalArchiveFormat.TarGz, WindowsWithRar));
        Assert.AreEqual(LocalArchiveEngine.WinRar, LocalArchive.ExtractEngine(LocalArchiveFormat.SevenZip, WindowsWithRar));
        Assert.AreEqual(LocalArchiveEngine.WindowsTar, LocalArchive.ExtractEngine(LocalArchiveFormat.Rar, WindowsBare), "没装 WinRAR 时退给系统 tar.exe。");
        Assert.IsNull(LocalArchive.ExtractEngine(LocalArchiveFormat.TarBz2, WindowsNoTools));
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.ExtractEngine(LocalArchiveFormat.Zip, WindowsNoTools));
    }

    [TestMethod]
    public void Engines_OnLinuxAndMac_AreDotNet_ExceptBz2AndXzExtraction()
    {
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.CompressEngine(LocalArchiveFormat.Zip, Posix), "不依赖本机的 zip。");
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.CompressEngine(LocalArchiveFormat.TarGz, Posix));
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.ExtractEngine(LocalArchiveFormat.Zip, Posix), "不依赖本机的 unzip。");
        Assert.AreEqual(LocalArchiveEngine.Managed, LocalArchive.ExtractEngine(LocalArchiveFormat.Tar, Posix));
        Assert.AreEqual(LocalArchiveEngine.PosixShell, LocalArchive.ExtractEngine(LocalArchiveFormat.TarBz2, Posix), ".NET 没有 bzip2 / xz 解压器。");
        Assert.AreEqual(LocalArchiveEngine.PosixShell, LocalArchive.ExtractEngine(LocalArchiveFormat.TarXz, Posix));
        Assert.IsNull(LocalArchive.ExtractEngine(LocalArchiveFormat.TarXz, new LocalArchiveEnvironment(false, null, null, null)));
        Assert.IsNull(LocalArchive.ExtractEngine(LocalArchiveFormat.Rar, Posix), "Linux / macOS 不认 rar / 7z。");
        Assert.IsNull(LocalArchive.ExtractEngine(LocalArchiveFormat.SevenZip, Posix));
    }

    [TestMethod]
    public void WinRarArguments()
    {
        Assert.AreSequenceEqual(
            ["a", "-r", "-ep1", "-ibck", "-y", "-scul", "--", "out.rar", "@list.lst"], [.. LocalArchive.WinRarCompressArguments("out.rar", "list.lst")]);
        IReadOnlyList<string> extract = LocalArchive.WinRarExtractArguments("a.rar", Path.Combine("x", "dest"));
        Assert.AreSequenceEqual(["x", "-ibck", "-y", "-o+", "-p-", "--", "a.rar"], [.. extract.Take(7)]);
        Assert.AreEqual(Path.Combine("x", "dest") + Path.DirectorySeparatorChar, extract[7], "目标以分隔符结尾,WinRAR 才把它当目录。");
        Assert.AreEqual(Path.Combine("x", "dest") + Path.DirectorySeparatorChar,
            LocalArchive.WinRarExtractArguments("a.rar", Path.Combine("x", "dest") + Path.DirectorySeparatorChar)[7], "不重复补分隔符。");
    }

    [TestMethod]
    public void FitsAnsiCodePage_RejectsCharactersOutsideIt()
    {
        Encoding gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        Assert.IsTrue(LocalArchive.FitsAnsiCodePage(gbk, @"C:\下载\a.rar", @"C:\下载"));
        Assert.IsFalse(LocalArchive.FitsAnsiCodePage(gbk, @"C:\한글\a.rar"));
        Assert.IsFalse(LocalArchive.FitsAnsiCodePage(gbk, @"C:\x\😀.7z"));
        Assert.IsTrue(LocalArchive.FitsAnsiCodePage(Encoding.UTF8, @"C:\😀.7z"), "系统开了 UTF-8 代码页时什么都编得进。");
        Assert.IsTrue(LocalArchive.FitsAnsiCodePage(null, "anything"));
    }

    [TestMethod]
    public void ChooseZipNameEncoding()
    {
        Encoding gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        string utf8Raw = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("测试/文件.txt"));
        string gbkRaw = Encoding.Latin1.GetString(gbk.GetBytes("测试/文件.txt"));

        Assert.AreSame(Encoding.UTF8, LocalArchive.ChooseZipNameEncoding(["plain.txt", utf8Raw], gbk), "不打标记的 UTF-8(Linux 上的 Info-ZIP)按 UTF-8。");
        Assert.AreSame(gbk, LocalArchive.ChooseZipNameEncoding(["plain.txt", gbkRaw], gbk), "资源管理器按 GBK 写的名字退回 OEM 代码页。");
        Assert.AreSame(Encoding.UTF8, LocalArchive.ChooseZipNameEncoding(["😀 already decoded"], gbk), "打了 UTF-8 标记的条目不参与判断。");
    }

    [TestMethod]
    [DataRow("dir/file.txt", true)]
    [DataRow("dir\\sub\\file.txt", true)]
    [DataRow("./a//b.txt", true)]
    [DataRow("../escape.txt", false)]
    [DataRow("dir/../../escape.txt", false)]
    [DataRow("/etc/passwd", false)]
    [DataRow("\\Windows\\x", false)]
    [DataRow("C:/x.txt", false)]
    [DataRow("file.txt:stream", false)]
    [DataRow("dir/CON", false)]
    [DataRow("lpt1.txt", false)]
    [DataRow("trailing. ", false)]
    [DataRow("a?.txt", false)]
    [DataRow("", false)]
    [DataRow("./", false)]
    public void SafeEntryPath_OnWindowsRules(string entry, bool allowed)
    {
        string root = Path.Combine(Path.GetTempPath(), "dest");
        string? resolved = LocalArchive.SafeEntryPath(root, entry, isWindows: true);
        if (!allowed)
        {
            Assert.IsNull(resolved, entry);
            return;
        }
        Assert.IsNotNull(resolved, entry);
        Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, resolved);
    }

    [TestMethod]
    public void SafeEntryPath_OnPosixRules_AllowsWhatLinuxAllows()
    {
        string root = Path.Combine(Path.GetTempPath(), "dest");
        Assert.IsNotNull(LocalArchive.SafeEntryPath(root, "con", isWindows: false));
        Assert.IsNull(LocalArchive.SafeEntryPath(root, "../x", isWindows: false));
    }

    [TestMethod]
    public void ToRemoteFormat_MapsWhatTheScriptKnows()
    {
        Assert.AreEqual(RemoteArchiveFormat.TarXz, LocalArchive.ToRemoteFormat(LocalArchiveFormat.TarXz));
        Assert.IsNull(LocalArchive.ToRemoteFormat(LocalArchiveFormat.Rar));
    }
}
