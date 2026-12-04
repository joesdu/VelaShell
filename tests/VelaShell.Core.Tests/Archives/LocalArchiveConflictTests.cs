using System.IO.Compression;
using VelaShell.Core.Archives;

namespace VelaShell.Core.Tests.Archives;

/// <summary>
/// 本机解到已有内容的文件夹:先解进目标里的临时文件夹,逐个问同名文件,问完才合并。
/// 用真的 zip 与真的磁盘;引擎走 .NET(各引擎在这一步走同一条路)。
/// </summary>
[TestClass]
public sealed class LocalArchiveConflictTests
{
    private string _root = string.Empty;
    private string _archive = string.Empty;
    private string _destination = string.Empty;

    /// <summary>
    /// 包里:same.txt、keep.txt、sub/inner.txt、sub/added.txt、clash/x.txt、fresh/f.txt;
    /// 目标里已有 same.txt、keep.txt、sub/inner.txt,以及与包里文件夹同名的<b>文件</b> clash。
    /// </summary>
    [TestInitialize]
    public void CreateFixture()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vela-archive-conflict-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        _archive = Path.Combine(_root, "pack.zip");
        using (ZipArchive zip = ZipFile.Open(_archive, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in new[]
                     {
                         ("same.txt", "new"), ("keep.txt", "theirs"), ("sub/inner.txt", "new-inner"),
                         ("sub/added.txt", "added"), ("clash/x.txt", "x"), ("fresh/f.txt", "f"),
                     })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        _destination = Directory.CreateDirectory(Path.Combine(_root, "dest")).FullName;
        Directory.CreateDirectory(Path.Combine(_destination, "sub"));
        File.WriteAllText(Path.Combine(_destination, "same.txt"), "old");
        File.WriteAllText(Path.Combine(_destination, "keep.txt"), "mine");
        File.WriteAllText(Path.Combine(_destination, "sub", "inner.txt"), "old-inner");
        File.WriteAllText(Path.Combine(_destination, "clash"), "file");
    }

    [TestCleanup]
    public void RemoveFixture() => Directory.Delete(_root, recursive: true);

    private static LocalArchiveService Managed() => new(() => new LocalArchiveEnvironment(OperatingSystem.IsWindows(), null, null, null));

    private string Read(string relative) => File.ReadAllText(Path.Combine(_destination, relative));

    private string[] Names(string relative = "") =>
        [.. new DirectoryInfo(Path.Combine(_destination, relative)).EnumerateFileSystemInfos().Select(static i => i.Name).Order(StringComparer.Ordinal)];

    /// <summary>
    /// 问到的正是三处同名文件,带着两边的大小与时间;跳过的保留,替换的换掉,文件夹合并,
    /// 文件夹对文件的同名项不动并报出来,临时文件夹不剩。
    /// </summary>
    [TestMethod]
    public async Task ExistingFolder_AsksPerFile_ThenMergesTheAnswers()
    {
        var asked = new List<ArchiveConflict>();
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(_archive, _destination, resolveConflict: (conflict, _) =>
        {
            asked.Add(conflict);
            return Task.FromResult(conflict.RelativePath == "keep.txt" ? ArchiveConflictChoice.Skip : ArchiveConflictChoice.Replace);
        });

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreSequenceEqual(["keep.txt", "same.txt", "sub/inner.txt"], [.. asked.Select(static c => c.RelativePath)]);
        ArchiveConflict first = asked[0];
        Assert.AreEqual(Path.Combine(_destination, "keep.txt"), first.ExistingPath);
        Assert.AreEqual(4, first.Existing?.Size, "现有文件 mine 是 4 字节。");
        Assert.AreEqual(6, first.Incoming?.Size, "包里的 theirs 是 6 字节。");
        Assert.IsNotNull(outcome.Merge);
        Assert.AreEqual((2, 1), (outcome.Merge.Replaced, outcome.Merge.Kept));
        Assert.AreSequenceEqual(["clash"], outcome.Merge.Mismatched);

        Assert.AreEqual("mine", Read("keep.txt"));
        Assert.AreEqual("new", Read("same.txt"));
        Assert.AreEqual("new-inner", Read(Path.Combine("sub", "inner.txt")));
        Assert.AreEqual("added", Read(Path.Combine("sub", "added.txt")));
        Assert.AreEqual("f", Read(Path.Combine("fresh", "f.txt")));
        Assert.AreEqual("file", Read("clash"));
        Assert.AreSequenceEqual(["clash", "fresh", "keep.txt", "same.txt", "sub"], Names(), "临时文件夹不剩。");
    }

    /// <summary>「全部替换」只问一次;之后的同名文件照样替换。</summary>
    [TestMethod]
    public async Task ReplaceAll_AsksOnce()
    {
        int asks = 0;
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(_archive, _destination, resolveConflict: (_, _) =>
        {
            asks++;
            return Task.FromResult(ArchiveConflictChoice.ReplaceAll);
        });

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual(1, asks);
        Assert.AreEqual((3, 0), (outcome.Merge!.Replaced, outcome.Merge.Kept));
        Assert.AreEqual("theirs", Read("keep.txt"));
        Assert.AreEqual("new-inner", Read(Path.Combine("sub", "inner.txt")));
    }

    /// <summary>问到一半取消:先前答过「替换」的也没动,没有新文件,临时文件夹删掉。</summary>
    [TestMethod]
    public async Task Cancel_LeavesTheDestinationExactlyAsItWas()
    {
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(_archive, _destination, resolveConflict: (conflict, _) =>
            Task.FromResult(conflict.RelativePath == "same.txt" ? ArchiveConflictChoice.Cancel : ArchiveConflictChoice.Replace));

        Assert.AreEqual(LocalArchiveStatus.Cancelled, outcome.Status);
        Assert.AreEqual("mine", Read("keep.txt"));
        Assert.AreEqual("old", Read("same.txt"));
        Assert.AreSequenceEqual(["clash", "keep.txt", "same.txt", "sub"], Names());
        Assert.AreSequenceEqual(["inner.txt"], Names("sub"));
    }

    /// <summary>目标不存在或是空的:不问,直接解(不经临时文件夹)。</summary>
    [TestMethod]
    public async Task EmptyOrNewFolder_ExtractsWithoutAsking()
    {
        string fresh = Path.Combine(_root, "fresh-dest");
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(_archive, fresh,
            resolveConflict: (_, _) => throw new AssertFailedException("新文件夹没有同名文件。"));

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.IsNull(outcome.Merge);
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(fresh, "same.txt")));
    }

    /// <summary>不给回调:与原来一样直接覆盖(调用方没接弹窗时的口径)。</summary>
    [TestMethod]
    public async Task NoResolver_OverwritesAsBefore()
    {
        File.Delete(Path.Combine(_destination, "clash")); // 旧路径遇到「文件对文件夹」整次失败,与这条无关。
        LocalArchiveOutcome outcome = await Managed().ExtractAsync(_archive, _destination);

        Assert.AreEqual(LocalArchiveStatus.Completed, outcome.Status, outcome.Detail);
        Assert.AreEqual("theirs", Read("keep.txt"));
    }

    /// <summary>有密码而没给:返回「要密码」,目标不动、临时文件夹不剩。</summary>
    [TestMethod]
    public async Task PasswordRequired_LeavesNoStagingFolder()
    {
        string locked = Path.Combine(_root, "locked.zip");
        LocalArchiveOutcome made = await Managed().CompressAsync(LocalArchiveFormat.Zip, locked,
            [Path.Combine(_destination, "same.txt")], new ArchiveEncryption("pw", ArchiveEncryptionMethod.Aes256));
        Assert.AreEqual(LocalArchiveStatus.Completed, made.Status, made.Detail);

        LocalArchiveOutcome outcome = await Managed().ExtractAsync(locked, _destination, resolveConflict: (_, _) => Task.FromResult(ArchiveConflictChoice.Replace));

        Assert.AreEqual(LocalArchiveStatus.PasswordRequired, outcome.Status);
        Assert.AreSequenceEqual(["clash", "keep.txt", "same.txt", "sub"], Names());
    }
}
