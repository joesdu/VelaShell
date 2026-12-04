using NSubstitute;
using VelaShell.Core.Services;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

[TestClass]
public sealed class ResourceMonitorSnapshotTests
{
    private const string Sample = "__P__\n8\n__L__\n0.96 0.80 0.70\n__M__\n17179869184 4509715660\n__D__\n549755813888 128849018880\n__O__\nLinux\n__K__\n6.8\n";

    [TestMethod]
    public async Task ConcurrentRefreshesShareOneProbe_AndUnchangedSamplesDoNotRelayoutDisks()
    {
        var service = Substitute.For<ISessionMetricsService>();
        var pending = new TaskCompletionSource<SessionMetrics?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GetMetricsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        var vm = new ResourceMonitorViewModel(service, Guid.NewGuid(), "server");
        Task first = vm.RefreshAsync();
        Assert.AreSame(first, vm.RefreshAsync());
        _ = service.Received(1).GetMetricsAsync(vm.SessionId, Arg.Any<CancellationToken>());
        pending.SetResult(SessionMetrics.Parse(Sample));
        await first;

        IReadOnlyList<DiskRowViewModel> disks = vm.Disks;
        Assert.AreSame(disks, vm.Disks);
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        service.GetMetricsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(SessionMetrics.Parse(Sample)));
        await vm.RefreshAsync();
        Assert.IsEmpty(changes, "相同采样不应触发布局与计算属性重绑。");
        Assert.AreSame(disks, vm.Disks);

        SessionMetrics metrics = SessionMetrics.Parse(Sample)!;
        metrics.CpuPercent = 80;
        service.GetMetricsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<SessionMetrics?>(metrics));
        await vm.RefreshAsync();
        Assert.AreSequenceEqual([nameof(vm.CpuPercent), nameof(vm.CpuText), nameof(vm.CpuWarn)], changes, SequenceOrder.InAnyOrder);
        Assert.IsTrue(vm.CpuWarn);
        Assert.AreSame(disks, vm.Disks);
        changes.Clear();
        metrics.CpuPercent = 95;
        await vm.RefreshAsync();
        Assert.IsTrue(vm.CpuCrit);
        Assert.IsFalse(vm.CpuWarn);
        Assert.Contains(nameof(vm.CpuCrit), changes);

        service.GetMetricsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<SessionMetrics?>(null));
        await vm.RefreshAsync();
        Assert.IsFalse(vm.IsAvailable);
        Assert.AreEqual("--", vm.CpuText);
        Assert.IsEmpty(vm.Disks);
    }
}
