using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.ZModem;
using VelaShell.Services.ZModem;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("ZModem")]
public sealed class ZModemFolderSinkTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void Init()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"velashell-zmodem-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [TestMethod]
    public void SanitizeFileName_BlocksTraversalReservedDeviceNamesAndTrailingDotsSpaces()
    {
        Assert.AreEqual("evil.txt", ZModemFolderSink.SanitizeFileName("../../etc/evil.txt"));
        Assert.AreEqual("evil.txt", ZModemFolderSink.SanitizeFileName(@"..\..\Windows\evil.txt"));
        Assert.AreEqual(string.Empty, ZModemFolderSink.SanitizeFileName(".."));
        Assert.AreEqual(string.Empty, ZModemFolderSink.SanitizeFileName("."));
        Assert.AreEqual(string.Empty, ZModemFolderSink.SanitizeFileName("...   "));
        Assert.AreEqual("_CON", ZModemFolderSink.SanitizeFileName("CON"));
        Assert.AreEqual("_nul.txt", ZModemFolderSink.SanitizeFileName("nul.txt"));
        Assert.AreEqual("_COM1.log", ZModemFolderSink.SanitizeFileName("COM1.log"));
        Assert.AreEqual("report", ZModemFolderSink.SanitizeFileName("report. . "));
    }

    [TestMethod]
    public async Task Sink_CommitsAtomicallyViaPartFile_AndDeletesPartOnFailure()
    {
        var settings = new AppSettings();
        settings.Transfer.ConflictPolicy = "overwrite";
        settings.Transfer.PreserveTimestamps = true;

        int pickerCalls = 0;
        await using var sink = new ZModemFolderSink(
            (_, _) =>
            {
                pickerCalls++;
                return Task.FromResult<string?>(_tempDir);
            },
            () => Task.FromResult(settings));

        // 1. 正常完成:写入期间目标文件尚不存在(数据在 .part 里),CompleteAsync 后原子落位并恢复时间戳。
        var mtime = new DateTimeOffset(2025, 6, 1, 8, 30, 0, TimeSpan.Zero);
        var item1 = new ZModemItem { FileName = "ok.bin", Size = 5 };
        var meta1 = new ZModemFileMetadata { FileName = "ok.bin", Size = 5, ModifiedUtc = mtime };
        (ZModemDisposition disp1, _) = await sink.OnFileOfferedAsync(meta1, item1, CancellationToken.None);
        Assert.AreEqual(ZModemDisposition.Accept, disp1);

        await sink.WriteAsync(item1, "HELLO"u8.ToArray(), CancellationToken.None);
        string finalPath1 = Path.Combine(_tempDir, "ok.bin");
        Assert.IsFalse(File.Exists(finalPath1), "收到 ZEOF 提交前目标文件不应暴露半成品");

        await sink.CompleteAsync(item1, CancellationToken.None);
        Assert.IsTrue(File.Exists(finalPath1));
        Assert.AreEqual("HELLO", await File.ReadAllTextAsync(finalPath1));
        Assert.AreEqual(mtime.UtcDateTime, File.GetLastWriteTimeUtc(finalPath1));
        Assert.IsEmpty(Directory.GetFiles(_tempDir, "*.velashell.part"));

        // 2. 失败路径:同一会话复用目录(不再弹框),FailAsync 清理 .part 且不留坏目标文件。
        var item2 = new ZModemItem { FileName = "broken.bin", Size = 10 };
        var meta2 = new ZModemFileMetadata { FileName = "broken.bin", Size = 10 };
        (ZModemDisposition disp2, _) = await sink.OnFileOfferedAsync(meta2, item2, CancellationToken.None);
        Assert.AreEqual(ZModemDisposition.Accept, disp2);
        Assert.AreEqual(1, pickerCalls, "同一次会话只应弹一次目录选择框");

        await sink.WriteAsync(item2, "PART"u8.ToArray(), CancellationToken.None);
        await sink.FailAsync(item2, new IOException("interrupted"), CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "broken.bin")));
        Assert.IsEmpty(Directory.GetFiles(_tempDir, "*.velashell.part"));
    }

    [TestMethod]
    public async Task Sink_DirectoryCollisionUnderOverwrite_RenamesSafelyInsteadOfThrowing()
    {
        string collidingDir = Path.Combine(_tempDir, "logs");
        Directory.CreateDirectory(collidingDir);

        var settings = new AppSettings();
        settings.Transfer.ConflictPolicy = "overwrite";
        await using var sink = new ZModemFolderSink(
            (_, _) => Task.FromResult<string?>(_tempDir),
            () => Task.FromResult(settings));

        var item = new ZModemItem { FileName = "logs", Size = 4 };
        (ZModemDisposition disp, _) = await sink.OnFileOfferedAsync(
            new ZModemFileMetadata { FileName = "logs", Size = 4 },
            item,
            CancellationToken.None);
        Assert.AreEqual(ZModemDisposition.Accept, disp);
        await sink.WriteAsync(item, "DATA"u8.ToArray(), CancellationToken.None);
        await sink.CompleteAsync(item, CancellationToken.None);

        string renamed = Path.Combine(_tempDir, "logs (1)");
        Assert.IsTrue(File.Exists(renamed));
        Assert.AreEqual("DATA", await File.ReadAllTextAsync(renamed));
    }

    [TestMethod]
    public async Task Sink_CancelOnce_AbortsWithoutReprompting()
    {
        int calls = 0;
        await using var sink = new ZModemFolderSink(
            (_, _) =>
            {
                calls++;
                return Task.FromResult<string?>(null);
            },
            () => Task.FromResult(new AppSettings()));

        (ZModemDisposition d1, _) = await sink.OnFileOfferedAsync(
            new ZModemFileMetadata { FileName = "a.txt" },
            new ZModemItem { FileName = "a.txt" },
            CancellationToken.None);
        (ZModemDisposition d2, _) = await sink.OnFileOfferedAsync(
            new ZModemFileMetadata { FileName = "b.txt" },
            new ZModemItem { FileName = "b.txt" },
            CancellationToken.None);

        Assert.AreEqual(ZModemDisposition.Abort, d1);
        Assert.AreEqual(ZModemDisposition.Abort, d2);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task ConnectionProfileViewModel_SshZModemOverrides_RoundTripAndNullWhenDefault()
    {
        var vm = new ConnectionProfileViewModel
        {
            Name = "bastion",
            Host = "10.0.0.1",
            Username = "ops",
            SshZModemEnabledIndex = 1, // 启用
            SshZModemEscapeAllControlIndex = 1 // 启用
        };

        Assert.IsTrue(vm.IsSshOptionsSectionModified);
        SessionProfile? saved = await vm.SaveCommand.Execute().FirstAsync();
        Assert.IsNotNull(saved);
        Assert.IsNotNull(saved.Ssh);
        Assert.AreEqual(true, saved.Ssh.ZModemEnabled);
        Assert.AreEqual(true, saved.Ssh.ZModemEscapeAllControl);

        // 回载编辑验证
        var reloaded = new ConnectionProfileViewModel(saved);
        Assert.AreEqual(1, reloaded.SshZModemEnabledIndex);
        Assert.AreEqual(1, reloaded.SshZModemEscapeAllControlIndex);
        Assert.IsTrue(reloaded.IsSshOptionsSectionModified);

        // 切回「跟随全局」时 Ssh 对象归 null(不留冗余配置)
        reloaded.SshZModemEnabledIndex = 0;
        reloaded.SshZModemEscapeAllControlIndex = 0;
        Assert.IsFalse(reloaded.IsSshOptionsSectionModified);
        SessionProfile? cleared = await reloaded.SaveCommand.Execute().FirstAsync();
        Assert.IsNotNull(cleared);
        Assert.IsNull(cleared.Ssh);

        // 切到 SFTP 协议时不保存 ZMODEM 覆盖
        await vm.SelectConnectionTypeCommand.Execute(ConnectionType.SFTP).FirstAsync();
        Assert.IsFalse(vm.IsSshOptionsSectionModified);
        SessionProfile? sftpSaved = await vm.SaveCommand.Execute().FirstAsync();
        Assert.IsNotNull(sftpSaved);
        Assert.IsNull(sftpSaved.Ssh);
    }
}
