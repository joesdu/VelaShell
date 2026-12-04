using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using VelaShell.Core.Archives;

namespace VelaShell.Core.Tests.Archives;

/// <summary>
/// 本机压缩 / 解压在真实磁盘上跑:名字(中日韩、emoji)原样往返、zip 名字打 UTF-8 标记、替换与取消不留半截文件、
/// 解压拦下越界与不合法的条目、读得懂资源管理器按 GBK 写的 zip;装了 WinRAR / 有系统 tar.exe / 有 POSIX sh 时各验一遍。
/// </summary>
[TestClass]
[TestCategory("LocalArchive")]
public sealed class LocalArchiveServiceTests
{
    /// <summary>韩文与 emoji 在中文系统的 ANSI 代码页之外:正是系统 tar.exe 崩溃的那类名字。</summary>
    private static readonly string[] UnicodeNames = ["测试.txt", "한글.txt", "😀.txt", "-dash.txt"];

    private string _root = string.Empty;

    [TestInitialize]
    public void CreateRoot() =>
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vela-local-archive-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    [TestCleanup]
    public void RemoveRoot()
    {
        foreach (FileInfo file in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>只有 .NET 这条路(没有 WinRAR、没有 tar.exe、没有 sh),按当前平台的文件名规则。</summary>
    private static LocalArchiveEnvironment ManagedOnly => new(OperatingSystem.IsWindows(), null, null, null);

    private static LocalArchiveService Managed(Encoding? zipFallback = null) => new(() => ManagedOnly, zipFallback);

    /// <summary>src/目录 dir/{名字…}、src/目录 dir/empty/、src/single.txt。</summary>
    private (string Folder, string Single) Fixture()
    {
        string src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(src, "目录 dir")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        foreach (string name in UnicodeNames)
        {
            File.WriteAllText(Path.Combine(folder, name), "content of " + name);
        }
        string single = Path.Combine(src, "single.txt");
        File.WriteAllText(single, "single");
        return (folder, single);
    }

    private static void AssertExtracted(string destination)
    {
        foreach (string name in UnicodeNames)
        {
            Assert.AreEqual("content of " + name, File.ReadAllText(Path.Combine(destination, "目录 dir", name)), name);
        }
        Assert.IsTrue(Directory.Exists(Path.Combine(destination, "目录 dir", "empty")), "空文件夹也要进包。");
        Assert.AreEqual("single", File.ReadAllText(Path.Combine(destination, "single.txt")));
    }

    private void AssertNoTempFiles() =>
        Assert.IsEmpty(Directory.EnumerateFiles(_root, "*.vela-*", SearchOption.AllDirectories).ToList(), "临时文件不能留下。");

    [TestMethod]
    [DataRow(LocalArchiveFormat.Zip)]
    [DataRow(LocalArchiveFormat.Tar)]
    [DataRow(LocalArchiveFormat.TarGz)]
    [DataRow(LocalArchiveFormat.TarZst)]
    public async Task Managed_RoundTripsAMixedSelection_WithUnicodeNames(LocalArchiveFormat format)
    {
        (string folder, string single) = Fixture();
        string output = Path.Combine(_root, "out" + LocalArchive.Extension(format));

        LocalArchiveOutcome compressed = await Managed().CompressAsync(format, output, [folder, single]);
        Assert.AreEqual(LocalArchiveStatus.Completed, compressed.Status, compressed.Detail);

        string destination = Path.Combine(_root, "x", "新 目录");
        LocalArchiveOutcome extracted = await Managed().ExtractAsync(output, destination);
        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        Assert.IsEmpty(extracted.Skipped ?? []);
        AssertExtracted(destination);
        AssertNoTempFiles();
    }

    [TestMethod]
    public async Task Managed_Zip_StoresUtf8NamesWithTheFlag()
    {
        (string folder, _) = Fixture();
        string output = Path.Combine(_root, "out.zip");
        await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [folder]);

        // 用 Latin-1 打开:只有打了 UTF-8 标记的条目还能读出正确的名字 —— 服务器上的 unzip 认的就是这个标记。
        using ZipArchive zip = ZipFile.Open(output, ZipArchiveMode.Read, Encoding.Latin1);
        CollectionAssert.IsSubsetOf(
            UnicodeNames.Select(n => "目录 dir/" + n).ToArray(),
            zip.Entries.Select(e => e.FullName).ToArray());
    }

    [TestMethod]
    public async Task Compress_ReplacesAnExistingArchive_AndCancelLeavesItAlone()
    {
        (_, string single) = Fixture();
        string output = Path.Combine(_root, "out.zip");
        File.WriteAllText(output, "old");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        LocalArchiveOutcome outcome = await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [single], cancellationToken: cancelled.Token);
        Assert.AreEqual(LocalArchiveStatus.Cancelled, outcome.Status);
        Assert.AreEqual("old", File.ReadAllText(output), "取消时旧包原封不动。");
        AssertNoTempFiles();

        outcome = await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [single]);
        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status);
        using ZipArchive zip = ZipFile.OpenRead(output);
        Assert.AreEqual("single.txt", zip.Entries.Single().FullName, "替换,而不是往旧包里追加。");
    }

    [TestMethod]
    public async Task Compress_RefusesAFolderAsTheOutput()
    {
        (_, string single) = Fixture();
        string output = Directory.CreateDirectory(Path.Combine(_root, "taken.zip")).FullName;

        LocalArchiveOutcome outcome = await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [single]);

        Assert.AreEqual(LocalArchiveStatus.Failed, outcome.Status);
        Assert.IsTrue(Directory.Exists(output));
    }

    [TestMethod]
    public async Task Compress_Rar_WithoutWinRar_IsUnsupported()
    {
        (_, string single) = Fixture();
        LocalArchiveOutcome outcome = await Managed().CompressAsync(LocalArchiveFormat.Rar, Path.Combine(_root, "a.rar"), [single]);
        Assert.AreEqual(LocalArchiveStatus.Unsupported, outcome.Status);
    }

    [TestMethod]
    public async Task Managed_ZipExtraction_SkipsEntriesThatWouldEscapeOrAreIllegalHere()
    {
        string archive = Path.Combine(_root, "evil.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "ok.txt", "../escape.txt", "dir/../../escape2.txt", "/abs.txt", "fine/inner.txt" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        }
        string destination = Path.Combine(_root, "dest");

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("ok.txt", File.ReadAllText(Path.Combine(destination, "ok.txt")));
        Assert.AreEqual("fine/inner.txt", File.ReadAllText(Path.Combine(destination, "fine", "inner.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(_root, "escape.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(_root, "escape2.txt")));
        Assert.AreSequenceEqual(["../escape.txt", "dir/../../escape2.txt", "/abs.txt"], [.. outcome.Skipped!], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task Managed_ZipExtraction_ReadsGbkNamesWithoutTheUtf8Flag()
    {
        Encoding gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        string archive = Path.Combine(_root, "explorer.zip");
        // 指定非 UTF-8 编码建包时 .NET 按它写名字、不打 UTF-8 标记:与中文系统上资源管理器建的包一样。
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create, gbk))
        {
            using var writer = new StreamWriter(zip.CreateEntry("报告/第一季度.txt").Open());
            writer.Write("q1");
        }
        string destination = Path.Combine(_root, "dest");

        LocalArchiveOutcome outcome = await Managed(gbk).ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("q1", File.ReadAllText(Path.Combine(destination, "报告", "第一季度.txt")));
    }

    [TestMethod]
    public async Task Managed_Extraction_OverwritesReadOnlyFiles()
    {
        (_, string single) = Fixture();
        string archive = Path.Combine(_root, "a.zip");
        await Managed().CompressAsync(LocalArchiveFormat.Zip, archive, [single]);
        string destination = Directory.CreateDirectory(Path.Combine(_root, "dest")).FullName;
        string existing = Path.Combine(destination, "single.txt");
        File.WriteAllText(existing, "stale");
        File.SetAttributes(existing, FileAttributes.ReadOnly);

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("single", File.ReadAllText(existing));
    }

    [TestMethod]
    public async Task Managed_TarExtraction_CopiesHardLinks_AndCreatesSymlinksOnlyOffWindows()
    {
        string archive = Path.Combine(_root, "links.tar");
        await using (FileStream file = File.Create(archive))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax))
        {
            var regular = new PaxTarEntry(TarEntryType.RegularFile, "real.txt") { DataStream = new MemoryStream("real"u8.ToArray()) };
            await tar.WriteEntryAsync(regular);
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "real.txt" });
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.HardLink, "hard.txt") { LinkName = "real.txt" });
        }
        string destination = Path.Combine(_root, "dest");

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("real", File.ReadAllText(Path.Combine(destination, "real.txt")));
        Assert.AreEqual("real", File.ReadAllText(Path.Combine(destination, "hard.txt")), ".NET 建不了硬链接:复制一份内容。");
        if (OperatingSystem.IsWindows())
        {
            Assert.IsFalse(Path.Exists(Path.Combine(destination, "link")), "Windows 上建符号链接要开发者模式或管理员:不建。");
            Assert.AreSequenceEqual(["link"], [.. outcome.Skipped!]);
        }
        else
        {
            Assert.AreEqual("real.txt", new FileInfo(Path.Combine(destination, "link")).LinkTarget);
            Assert.IsEmpty(outcome.Skipped!);
        }
    }

    [TestMethod]
    public async Task Managed_TarExtraction_NeverWritesThroughALinkFromTheArchive()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string archive = Path.Combine(_root, "evil.tar");
        await using (FileStream file = File.Create(archive))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax))
        {
            // 先放一个指向目标目录之外的链接,再放一个「经由它」的文件。
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, "evil") { LinkName = outside });
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "evil/planted.txt") { DataStream = new MemoryStream("x"u8.ToArray()) });
        }

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, Path.Combine(_root, "dest"));

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.IsFalse(File.Exists(Path.Combine(outside, "planted.txt")), "不能经由包里的链接写出目标目录。");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("evil/planted.txt", [.. outcome.Skipped!]);
        }
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Managed_FileOverADanglingLink_ReplacesTheLink_NotItsTarget()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string victim = Path.Combine(outside, "victim.txt");
        string archive = Path.Combine(_root, "dangling.tar");
        await using (FileStream file = File.Create(archive))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax))
        {
            // 先建一个指向外面、目标还不存在的链接,再放一个同名的普通文件:必须替换链接,不能顺着它在外面建出 victim.txt。
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, "dangling") { LinkName = victim });
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "dangling") { DataStream = new MemoryStream("inside"u8.ToArray()) });
        }
        string destination = Path.Combine(_root, "dest");

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.IsFalse(File.Exists(victim), "不能经由失效的链接在目标目录之外建文件。");
        var replaced = new FileInfo(Path.Combine(destination, "dangling"));
        Assert.IsNull(replaced.LinkTarget, "链接被替换成了普通文件。");
        Assert.AreEqual("inside", File.ReadAllText(replaced.FullName));
    }

    /// <summary>WinRAR 建的加密 zip(AES 与传统加密):没给密码要密码、什么都不写;错密码再要;对了才解。</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Managed_ReadsWinRarEncryptedZip_AskingForThePasswordFirst(bool legacy)
    {
        string? winRar = LocalArchiveEnvironment.Detect().WinRarPath;
        if (winRar is null)
        {
            Assert.Inconclusive("[SKIP] 需要 WinRAR 建加密 zip。");
            return;
        }
        string source = Directory.CreateDirectory(Path.Combine(_root, "secret")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello-secret");
        string archive = Path.Combine(_root, "enc.zip");
        string[] arguments = legacy
            ? ["a", "-afzip", "-mezl", "-ibck", "-y", "-pSecret123", "-ep1", archive, Path.Combine(source, "a.txt")]
            : ["a", "-afzip", "-ibck", "-y", "-pSecret123", "-ep1", archive, Path.Combine(source, "a.txt")];
        using (Process make = Process.Start(new ProcessStartInfo(winRar, arguments) { UseShellExecute = false })!)
        {
            await make.WaitForExitAsync();
            Assert.AreEqual(0, make.ExitCode);
        }
        string destination = Path.Combine(_root, "dest");

        Assert.AreEqual(LocalArchiveStatus.PasswordRequired, (await Managed().ExtractAsync(archive, destination)).Status);
        Assert.IsFalse(Directory.Exists(destination), "问密码之前不建目标文件夹。");
        Assert.AreEqual(LocalArchiveStatus.WrongPassword, (await Managed().ExtractAsync(archive, destination, "nope")).Status);
        Assert.IsFalse(Directory.Exists(destination), "密码错也不留空文件夹。");

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, destination, "Secret123");
        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("hello-secret", File.ReadAllText(Path.Combine(destination, "a.txt")));
    }

    [TestMethod]
    [DataRow(ArchiveEncryptionMethod.Aes256)]
    [DataRow(ArchiveEncryptionMethod.ZipCrypto)]
    public async Task Managed_EncryptedZip_RoundTrips_WithANonAsciiPassword(ArchiveEncryptionMethod method)
    {
        (string folder, string single) = Fixture();
        // 一个比内部块大的文件,让加密跨块走一遍。
        File.WriteAllBytes(Path.Combine(folder, "big.bin"), [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31))]);
        string output = Path.Combine(_root, "enc.zip");

        LocalArchiveOutcome compressed = await Managed().CompressAsync(
            LocalArchiveFormat.Zip, output, [folder, single], new ArchiveEncryption("Pässwörd 密码", method));
        Assert.AreEqual(LocalArchiveStatus.Completed, compressed.Status, compressed.Detail);
        AssertNoTempFiles();

        using (ZipArchive zip = await ZipFile.OpenReadAsync(output))
        {
            Assert.IsTrue(zip.Entries.Where(e => e.Length > 0).All(e => e.IsEncrypted), "每个有内容的文件都加密。");
        }

        string destination = Path.Combine(_root, "x");
        Assert.AreEqual(LocalArchiveStatus.PasswordRequired, (await Managed().ExtractAsync(output, destination)).Status);
        Assert.AreEqual(LocalArchiveStatus.WrongPassword, (await Managed().ExtractAsync(output, destination, "Passwörd 密码")).Status);
        LocalArchiveOutcome extracted = await Managed().ExtractAsync(output, destination, "Pässwörd 密码");
        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        AssertExtracted(destination);
        Assert.AreSequenceEqual(
            File.ReadAllBytes(Path.Combine(folder, "big.bin")), File.ReadAllBytes(Path.Combine(destination, "目录 dir", "big.bin")));
    }

    /// <summary>AES 包的数据被改过:密码核对过了,但认证码对不上,报失败、不留半截文件。</summary>
    [TestMethod]
    public async Task Managed_AesZip_TamperedData_FailsAuthentication()
    {
        string source = Path.Combine(_root, "a.txt");
        File.WriteAllText(source, new string('x', 4096));
        string output = Path.Combine(_root, "enc.zip");
        Assert.AreEqual(LocalArchiveStatus.Completed, (await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [source], new ArchiveEncryption("pw"))).Status);
        byte[] bytes = File.ReadAllBytes(output);
        // 本地头 30 字节 + 名字 5 + AES 扩展 11 + 盐 16 + 校验 2 之后就是密文。
        bytes[30 + 5 + 11 + 16 + 2 + 10] ^= 0x55;
        File.WriteAllBytes(output, bytes);

        string destination = Path.Combine(_root, "x");
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(output, destination, "pw");

        Assert.AreEqual(LocalArchiveStatus.Failed, outcome.Status);
        Assert.IsFalse(File.Exists(Path.Combine(destination, "a.txt")), "认证失败的文件删掉。");
    }

    [TestMethod]
    public async Task Compress_EncryptionOnTar_IsUnsupported()
    {
        (_, string single) = Fixture();
        LocalArchiveOutcome outcome = await Managed().CompressAsync(LocalArchiveFormat.Tar, Path.Combine(_root, "a.tar"), [single], new ArchiveEncryption("pw"));
        Assert.AreEqual(LocalArchiveStatus.Unsupported, outcome.Status);
        Assert.IsFalse(File.Exists(Path.Combine(_root, "a.tar")));
    }

    /// <summary>我们建的加密 zip,别家工具解得开:WinRAR(AES 与传统),Windows 自带的 tar.exe(libarchive)。</summary>
    [TestMethod]
    [DataRow(ArchiveEncryptionMethod.Aes256)]
    [DataRow(ArchiveEncryptionMethod.ZipCrypto)]
    public async Task EncryptedZip_OpensInWinRarAndWindowsTar(ArchiveEncryptionMethod method)
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WinRarPath is null && detected.WindowsTarPath is null)
        {
            Assert.Inconclusive("[SKIP] 本机既没有 WinRAR 也没有 tar.exe。");
            return;
        }
        (string folder, string single) = Fixture();
        string output = Path.Combine(_root, "enc.zip");
        Assert.AreEqual(LocalArchiveStatus.Completed,
            (await Managed().CompressAsync(LocalArchiveFormat.Zip, output, [folder, single], new ArchiveEncryption("Interop-Pw1", method))).Status);

        if (detected.WinRarPath is { } winRar)
        {
            string byRar = Path.Combine(_root, "rar");
            using Process rar = Process.Start(new ProcessStartInfo(winRar, ["x", "-ibck", "-y", "-o+", "-pInterop-Pw1", output, byRar + Path.DirectorySeparatorChar]) { UseShellExecute = false })!;
            await rar.WaitForExitAsync();
            Assert.AreEqual(0, rar.ExitCode, "WinRAR 解我们的加密 zip");
            AssertExtracted(byRar);
        }
        if (detected.WindowsTarPath is { } tar)
        {
            // tar.exe 会跳过系统代码页以外的名字并以 1 退出(与加密无关,见 WindowsTar 用例):另建一个只有 ASCII 名字的包。
            string ascii = Path.Combine(_root, "enc-ascii.zip");
            Assert.AreEqual(LocalArchiveStatus.Completed,
                (await Managed().CompressAsync(LocalArchiveFormat.Zip, ascii, [single], new ArchiveEncryption("Interop-Pw1", method))).Status);
            string byTar = Directory.CreateDirectory(Path.Combine(_root, "tar")).FullName;
            using Process bsd = Process.Start(new ProcessStartInfo(tar, ["-xf", ascii, "-C", byTar, "--passphrase", "Interop-Pw1"])
            { UseShellExecute = false, RedirectStandardError = true })!;
            string error = await bsd.StandardError.ReadToEndAsync();
            await bsd.WaitForExitAsync();
            Assert.AreEqual(0, bsd.ExitCode, "tar.exe 解我们的加密 zip:" + error);
            Assert.AreEqual("single", File.ReadAllText(Path.Combine(byTar, "single.txt")));
        }
    }

    /// <summary>tar.zst 与 Windows 自带的 tar.exe(libarchive 带 libzstd)两个方向都通;帧带校验和。</summary>
    [TestMethod]
    public async Task TarZst_InteropsWithWindowsTar()
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WindowsTarPath is not { } tar)
        {
            Assert.Inconclusive("[SKIP] 需要 Windows 自带的 tar.exe。");
            return;
        }
        string source = Directory.CreateDirectory(Path.Combine(_root, "pack")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        string ours = Path.Combine(_root, "ours.tar.zst");
        Assert.AreEqual(LocalArchiveStatus.Completed, (await Managed().CompressAsync(LocalArchiveFormat.TarZst, ours, [source])).Status);
        byte[] head = File.ReadAllBytes(ours)[..5];
        Assert.AreSequenceEqual(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }, head[..4], "zstd 帧魔数");
        Assert.AreEqual(0x04, head[4] & 0x04, "帧头的 Content_Checksum_flag:带校验和,与 zstd 命令行默认一致。");

        string byTar = Directory.CreateDirectory(Path.Combine(_root, "by-tar")).FullName;
        Assert.AreEqual(0, await RunAsync(tar, ["-xf", ours, "-C", byTar]));
        Assert.AreEqual("alpha", File.ReadAllText(Path.Combine(byTar, "pack", "a.txt")));

        string theirs = Path.Combine(_root, "theirs.tar.zst");
        Assert.AreEqual(0, await RunAsync(tar, ["--zstd", "-cf", theirs, "-C", _root, "pack"]));
        string destination = Path.Combine(_root, "x");
        LocalArchiveOutcome extracted = await Managed().ExtractAsync(theirs, destination);
        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        Assert.AreEqual("alpha", File.ReadAllText(Path.Combine(destination, "pack", "a.txt")));
    }

    [TestMethod]
    public async Task TarZst_CorruptFrame_Fails()
    {
        (string folder, _) = Fixture();
        string output = Path.Combine(_root, "a.tar.zst");
        Assert.AreEqual(LocalArchiveStatus.Completed, (await Managed().CompressAsync(LocalArchiveFormat.TarZst, output, [folder])).Status);
        byte[] bytes = File.ReadAllBytes(output);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(output, bytes);

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(output, Path.Combine(_root, "x"));
        Assert.AreEqual(LocalArchiveStatus.Failed, outcome.Status);
    }

    private static async Task<int> RunAsync(string program, string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardError = true })!;
        await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    /// <summary>WinRAR 建加密 RAR(-hp,连文件名一起加密):没密码要密码,错了报错,对了解开。</summary>
    [TestMethod]
    public async Task WinRar_EncryptedRar_RoundTrips()
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WinRarPath is null)
        {
            Assert.Inconclusive("[SKIP] 本机没有装 WinRAR。");
            return;
        }
        var service = new LocalArchiveService(() => detected);
        (string folder, string single) = Fixture();
        string output = Path.Combine(_root, "enc.rar");
        LocalArchiveOutcome compressed = await service.CompressAsync(LocalArchiveFormat.Rar, output, [folder, single], new ArchiveEncryption("Rar-Pw1"));
        Assert.AreEqual(LocalArchiveStatus.Completed, compressed.Status, compressed.Detail);

        string destination = Path.Combine(_root, "x");
        Assert.AreEqual(LocalArchiveStatus.PasswordRequired, (await service.ExtractAsync(output, destination)).Status);
        Assert.IsFalse(Directory.Exists(destination), "问密码前留下的空文件夹要删掉。");
        Assert.AreEqual(LocalArchiveStatus.WrongPassword, (await service.ExtractAsync(output, destination, "nope")).Status);
        LocalArchiveOutcome extracted = await service.ExtractAsync(output, destination, "Rar-Pw1");
        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        AssertExtracted(destination);
    }
    [TestMethod]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Managed_OnUnix_KeepsPermissionsAndSymlinks()
    {
        string src = Directory.CreateDirectory(Path.Combine(_root, "src", "app")).FullName;
        string script = Path.Combine(src, "run.sh");
        File.WriteAllText(script, "#!/bin/sh\necho hi\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        File.CreateSymbolicLink(Path.Combine(src, "latest"), "run.sh");
        string locked = Directory.CreateDirectory(Path.Combine(src, "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "inside.txt"), "in");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            foreach (LocalArchiveFormat format in new[] { LocalArchiveFormat.Zip, LocalArchiveFormat.TarGz })
            {
                string output = Path.Combine(_root, "out" + LocalArchive.Extension(format));
                LocalArchiveOutcome compressed = await Managed().CompressAsync(format, output, [src]);
                Assert.AreEqual(LocalArchiveStatus.Completed, compressed.Status, compressed.Detail);

                string destination = Path.Combine(_root, "x-" + format);
                LocalArchiveOutcome extracted = await Managed().ExtractAsync(output, destination);
                Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
                Assert.IsEmpty(extracted.Skipped!, format.ToString());

                string restored = Path.Combine(destination, "app", "run.sh");
                Assert.AreEqual(File.GetUnixFileMode(script), File.GetUnixFileMode(restored), $"{format}:可执行位不丢。");
                Assert.AreEqual("run.sh", new FileInfo(Path.Combine(destination, "app", "latest")).LinkTarget, $"{format}:链接存成链接,不跟进去。");
                string restoredLocked = Path.Combine(destination, "app", "locked");
                Assert.AreEqual("in", File.ReadAllText(Path.Combine(restoredLocked, "inside.txt")), $"{format}:只读文件夹的权限最后才设,子项照样写得进去。");
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(restoredLocked) & (UnixFileMode)0x1FF);
                File.SetUnixFileMode(restoredLocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    public async Task Extract_UnknownFormat_IsUnsupported()
    {
        string file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "x");
        Assert.AreEqual(LocalArchiveStatus.Unsupported, (await Managed().ExtractAsync(file, _root)).Status);
        LocalArchiveCapabilities capabilities = Managed().GetCapabilities();
        Assert.IsFalse(capabilities.CanExtract("a.7z"), "没有 WinRAR 也没有 tar.exe 时不认 7z。");
        Assert.IsTrue(capabilities.CanExtract("a.ZIP"));
        Assert.IsTrue(new LocalArchiveService(() => new(true, @"C:\WinRAR.exe", null, null)).GetCapabilities().CanExtract("a.7z"));
    }

    [TestMethod]
    public async Task Managed_CorruptArchive_Fails()
    {
        string archive = Path.Combine(_root, "bad.zip");
        File.WriteAllText(archive, "not a zip");
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(archive, Path.Combine(_root, "dest"));
        Assert.AreEqual(LocalArchiveStatus.Failed, outcome.Status);
        Assert.IsFalse(string.IsNullOrEmpty(outcome.Detail));
    }

    // ── 外部工具:本机有才跑 ─────────────────────────────────

    [TestMethod]
    public async Task WinRar_RoundTripsRar_WithUnicodeNames()
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WinRarPath is null)
        {
            Assert.Inconclusive("[SKIP] 本机没有装 WinRAR。");
        }
        var service = new LocalArchiveService(() => detected);
        (string folder, string single) = Fixture();
        string output = Path.Combine(_root, "out.rar");

        LocalArchiveOutcome compressed = await service.CompressAsync(LocalArchiveFormat.Rar, output, [folder, single]);
        Assert.AreEqual(LocalArchiveStatus.Completed, compressed.Status, compressed.Detail);

        string destination = Path.Combine(_root, "x");
        LocalArchiveOutcome extracted = await service.ExtractAsync(output, destination);
        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        Assert.AreEqual("content of 😀.txt", File.ReadAllText(Path.Combine(destination, "目录 dir", "😀.txt")));
        Assert.AreEqual("single", File.ReadAllText(Path.Combine(destination, "single.txt")));
        AssertNoTempFiles();
    }

    [TestMethod]
    public async Task WinRar_CorruptArchive_ReportsTheExitCode()
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WinRarPath is null)
        {
            Assert.Inconclusive("[SKIP] 本机没有装 WinRAR。");
        }
        string archive = Path.Combine(_root, "bad.rar");
        File.WriteAllText(archive, "not a rar");

        LocalArchiveOutcome outcome = await new LocalArchiveService(() => detected).ExtractAsync(archive, Path.Combine(_root, "dest"));

        Assert.AreEqual(LocalArchiveStatus.Failed, outcome.Status);
        Assert.Contains("WinRAR exit code", outcome.Detail);
    }

    [TestMethod]
    public async Task WindowsTar_ExtractsTarXz_AndRefusesPathsOutsideTheAnsiCodePage()
    {
        var detected = LocalArchiveEnvironment.Detect();
        if (detected.WindowsTarPath is null)
        {
            Assert.Inconclusive("[SKIP] 只在有系统 tar.exe 的 Windows 上跑。");
        }
        string src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        File.WriteAllText(Path.Combine(src, "plain.txt"), "plain");
        string archive = Path.Combine(_root, "a.tar.xz");
        using (Process make = Process.Start(new ProcessStartInfo(detected.WindowsTarPath, ["-cJf", archive, "plain.txt"]) { WorkingDirectory = src, UseShellExecute = false, CreateNoWindow = true })!)
        {
            await make.WaitForExitAsync();
            Assert.AreEqual(0, make.ExitCode);
        }
        Encoding gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var service = new LocalArchiveService(() => detected with { WinRarPath = null }, ansiCodePage: gbk);

        LocalArchiveOutcome outcome = await service.ExtractAsync(archive, Path.Combine(_root, "dest"));
        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("plain", File.ReadAllText(Path.Combine(_root, "dest", "plain.txt")));

        outcome = await service.ExtractAsync(archive, Path.Combine(_root, "한글"));
        Assert.AreEqual(LocalArchiveStatus.Unsupported, outcome.Status, "韩文编不进 GBK:不交给会崩的 tar.exe。");
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "한글")));
    }

    [TestMethod]
    public async Task PosixShell_ExtractsTarBz2_ThroughTheRemoteScript()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            Assert.Inconclusive("[SKIP] 本机脚本只在 Linux / macOS 上用。");
        }
        (string folder, string single) = Fixture();
        string archive = Path.Combine(_root, "archive.tar.bz2");
        using (Process make = Process.Start(new ProcessStartInfo("tar", ["-cjf", archive, "-C", Path.GetDirectoryName(folder)!, Path.GetFileName(folder), Path.GetFileName(single)])
        { UseShellExecute = false, RedirectStandardError = true })!)
        {
            await make.WaitForExitAsync();
            if (make.ExitCode != 0)
            {
                Assert.Inconclusive("[SKIP] 本机的 tar 建不了 tar.bz2(没有 bzip2)。");
            }
        }
        var service = new LocalArchiveService(LocalArchiveEnvironment.Detect);

        string destination = Path.Combine(_root, "x");
        LocalArchiveOutcome extracted = await service.ExtractAsync(archive, destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, extracted.Status, extracted.Detail);
        AssertExtracted(destination);
    }
}
