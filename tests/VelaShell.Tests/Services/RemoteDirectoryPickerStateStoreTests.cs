using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class RemoteDirectoryPickerStateStoreTests
{
    [TestMethod]
    public async Task SavedConnections_RestoreAcrossInstances_AndKeepSeparateDirectories()
    {
        var disk = new UploadMemoryStore();
        var first = new RemoteDirectoryPickerStateStore(disk);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        await first.SaveAsync(a, Guid.NewGuid(), "/备份 /folder ");
        await first.SaveAsync(b, Guid.NewGuid(), "/other");
        var restarted = new RemoteDirectoryPickerStateStore(disk);
        string? restoredA = await restarted.LoadAsync(a, Guid.NewGuid());
        string? restoredB = await restarted.LoadAsync(b, Guid.NewGuid());
        string? missing = await restarted.LoadAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.AreEqual("/备份 /folder ", restoredA);
        Assert.AreEqual("/other", restoredB);
        Assert.IsNull(missing);
    }

    [TestMethod]
    public async Task TemporaryConnections_AreSessionScoped_AndNeverWrittenToDisk()
    {
        var disk = new UploadMemoryStore();
        var store = new RemoteDirectoryPickerStateStore(disk);
        Guid session = Guid.NewGuid();
        await store.SaveAsync(null, session, "/temporary");
        string? same = await store.LoadAsync(null, session);
        string? other = await store.LoadAsync(null, Guid.NewGuid());
        string? restarted = await new RemoteDirectoryPickerStateStore(disk).LoadAsync(null, session);
        List<RemoteCopyDirectory> rows = await disk.GetAllAsync<RemoteCopyDirectory>("remoteCopyDirectories");
        Assert.AreEqual("/temporary", same);
        Assert.IsNull(other);
        Assert.IsNull(restarted);
        Assert.IsEmpty(rows);
        await store.ForgetSessionAsync(session);
        string? forgotten = await store.LoadAsync(null, session);
        Assert.IsNull(forgotten);
    }

    [TestMethod]
    public async Task ConcurrentSaves_AreSerialized_AndLatestConfirmationWins()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disk = new UploadMemoryStore { BeforeWrite = () => { started.TrySetResult(); return release.Task; } };
        var store = new RemoteDirectoryPickerStateStore(disk);
        Guid profile = Guid.NewGuid();
        Task first = store.SaveAsync(profile, Guid.NewGuid(), "/first");
        await started.Task;
        Task second = store.SaveAsync(profile, Guid.NewGuid(), "/second");
        Assert.IsFalse(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
        string? remembered = await new RemoteDirectoryPickerStateStore(disk).LoadAsync(profile, Guid.NewGuid());
        Assert.AreEqual("/second", remembered);
    }

    [TestMethod]
    public async Task StorageFailures_KeepMemory_AndDoNotOverwriteOtherConnections()
    {
        IAppDataStore disk = Substitute.For<IAppDataStore>();
        disk.GetAsync<RemoteCopyDirectory>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RemoteCopyDirectory?>(new IOException("read failed")));
        disk.UpsertAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<RemoteCopyDirectory>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("write failed")));
        var store = new RemoteDirectoryPickerStateStore(disk);
        Guid profile = Guid.NewGuid();
        string? missing = await store.LoadAsync(profile, Guid.NewGuid());
        bool saved = await store.SaveAsync(profile, Guid.NewGuid(), "/memory");
        string? remembered = await store.LoadAsync(profile, Guid.NewGuid());
        Assert.IsNull(missing);
        Assert.IsFalse(saved);
        Assert.AreEqual("/memory", remembered);
        await disk.Received(1).UpsertAsync("remoteCopyDirectories", profile.ToString("N"),
            Arg.Is<RemoteCopyDirectory>(value => value.Path == "/memory"), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task FailedWriteDoesNotRestoreAnOlderDiskValueOnTheNextOpen()
    {
        var disk = new UploadMemoryStore();
        Guid profile = Guid.NewGuid();
        await new RemoteDirectoryPickerStateStore(disk).SaveAsync(profile, Guid.NewGuid(), "/old");
        var store = new RemoteDirectoryPickerStateStore(disk);
        string? initial = await store.LoadAsync(profile, Guid.NewGuid());
        Assert.AreEqual("/old", initial);
        disk.BeforeWrite = () => Task.FromException(new IOException("read-only storage"));
        bool saved = await store.SaveAsync(profile, Guid.NewGuid(), "/latest");
        string? current = await store.LoadAsync(profile, Guid.NewGuid());
        string? persisted = await new RemoteDirectoryPickerStateStore(disk).LoadAsync(profile, Guid.NewGuid());
        Assert.IsFalse(saved);
        Assert.AreEqual("/latest", current);
        Assert.AreEqual("/old", persisted);
    }
}
