using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("Update")]
public sealed class StoreUpdateServiceTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_directory, true);

    [TestMethod]
    public async Task ChecksRespectBothRollingLimitsAcrossRestarts()
    {
        int calls = 0;
        async Task Check(int minute, StoreUpdateResult expected)
        {
            _clock.Now = DateTimeOffset.UnixEpoch.AddMinutes(minute);
            var store = new StoreUpdateService(_directory, _ =>
            {
                calls++;
                return Task.FromResult<StoreOffer?>(null);
            }, _clock);
            var result = await store.RunAsync(1, false);
            Assert.AreEqual(expected, result);
        }
        await Check(0, StoreUpdateResult.Current);
        await Check(29, StoreUpdateResult.Limited);
        for (int i = 1; i < 10; i++)
        {
            await Check(i * 30, StoreUpdateResult.Current);
        }
        await Check(1439, StoreUpdateResult.Limited);
        await Check(1440, StoreUpdateResult.Current);
        await Check(1469, StoreUpdateResult.Limited);
        await Check(1470, StoreUpdateResult.Current);
        Assert.AreEqual(12, calls);
    }

    [TestMethod]
    public async Task QueryDoesNotInstallAndRetryUsesNewOwnerWithoutRechecking()
    {
        var updates = Substitute.For<IUpdateService>();
        updates.IsStoreManaged.Returns(true);
        SettingsViewModel vm = new(Substitute.For<ISettingsService>(), Substitute.For<IThemeService>(), updateService: updates);
        var owners = new List<nint>();
        var pending = new TaskCompletionSource<StoreOffer?>();
        var store = new StoreUpdateService(_directory, _ => pending.Task, _clock);
        Task checking = vm.RunStoreUpdateAsync(store, 1, false);
        var concurrent = await store.RunAsync(1, false);
        Assert.AreEqual(StoreUpdateResult.Busy, concurrent);
        pending.SetResult(owner =>
        {
            owners.Add(owner);
            return Task.FromResult(owners.Count == 1 ? StoreUpdateResult.Canceled : StoreUpdateResult.Completed);
        });
        await checking;
        Assert.IsTrue(vm.StoreUpdateAvailable);
        Assert.IsEmpty(owners);
        await vm.RunStoreUpdateAsync(store, 2, true);
        Assert.IsTrue(vm.StoreUpdateAvailable);
        Assert.AreEqual(Strings.Get("SetAbout_StoreCanceled"), vm.UpdateStatus);
        await vm.RunStoreUpdateAsync(store, 3, false);
        Assert.IsTrue(vm.StoreUpdateAvailable);
        await vm.RunStoreUpdateAsync(store, 3, true);
        CollectionAssert.AreEqual(new nint[] { 2, 3 }, owners);
        Assert.IsFalse(vm.StoreUpdateAvailable);
        Assert.IsFalse(vm.IsUpdating);
        await updates.DidNotReceive().CheckForUpdateAsync();
        updates.DidNotReceive().ApplyUpdateAndRestart();
    }

    [TestMethod]
    public async Task InvalidOwnerDoesNotSpendQuotaButFailedQueryDoes()
    {
        int calls = 0;
        var store = new StoreUpdateService(_directory, _ =>
        {
            calls++;
            throw new IOException();
        }, _clock);
        var invalid = await store.RunAsync(0, false);
        Assert.AreEqual(StoreUpdateResult.Failed, invalid);
        await Assert.ThrowsExactlyAsync<IOException>(() => store.RunAsync(1, false));
        var retry = await store.RunAsync(1, false);
        Assert.AreEqual(StoreUpdateResult.Limited, retry);
        Assert.AreEqual(DateTimeOffset.UnixEpoch.AddMinutes(30), store.NextCheck);
        Assert.AreEqual(1, calls);
    }
}
