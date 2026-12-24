using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>嵌入式资源监控视图:挂载可见时每秒轮询刷新 CPU/内存/磁盘与系统信息。</summary>
public partial class ResourceMonitorView
{
    internal readonly record struct DiskItem(string Key, DiskRowViewModel Row, ArcStatus Status);

    private readonly ArcScopedState<int> _rev = new(0);
    private ResourceMonitorViewModel? _observed;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public ResourceMonitorViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal string HostName { get { _ = _rev.Value; return ViewModel?.HostName ?? string.Empty; } }
    internal bool IsAvailable { get { _ = _rev.Value; return ViewModel?.IsAvailable == true; } }
    internal string CpuLabel { get { _ = _rev.Value; return ViewModel?.CpuLabel ?? "CPU"; } }
    internal string CpuText { get { _ = _rev.Value; return ViewModel?.CpuText ?? string.Empty; } }
    internal float CpuPercent { get { _ = _rev.Value; return (float)(ViewModel?.CpuPercent ?? 0d); } }
    internal ArcStatus CpuStatus { get { _ = _rev.Value; return ResolveStatus(ViewModel?.CpuWarn == true, ViewModel?.CpuCrit == true, ArcStatus.Info); } }

    internal string RamText { get { _ = _rev.Value; return ViewModel?.RamText ?? string.Empty; } }
    internal float RamPercent { get { _ = _rev.Value; return (float)(ViewModel?.RamPercent ?? 0d); } }
    internal ArcStatus RamStatus { get { _ = _rev.Value; return ResolveStatus(ViewModel?.RamWarn == true, ViewModel?.RamCrit == true, ArcStatus.Default); } }

    internal string OsVersion { get { _ = _rev.Value; return ViewModel?.OsVersion ?? string.Empty; } }
    internal string Kernel { get { _ = _rev.Value; return ViewModel?.Kernel ?? string.Empty; } }

    internal static string UnavailableText => LocalizedStrings.Instance["Monitor_Unavailable"];
    internal static string OsVersionLabel => LocalizedStrings.Instance["Monitor_OsVersion"];
    internal static string KernelLabel => LocalizedStrings.Instance["Monitor_Kernel"];

    internal IReadOnlyList<DiskItem> DiskRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Disks.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<DiskItem>(vm.Disks.Count);
            for (int i = 0; i < vm.Disks.Count; i++)
            {
                DiskRowViewModel row = vm.Disks[i];
                list.Add(new DiskItem($"disk-{i}-{row.Label}", row, ResolveStatus(row.Warn, row.Crit, ArcStatus.Success)));
            }
            return list;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));

        Refresh();
        disposables.Add(VelaUiDispatcher.StartPeriodic(TimeSpan.FromSeconds(1), Refresh));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void BindViewModel(ResourceMonitorViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Disks is INotifyCollectionChanged oldDisks)
            {
                oldDisks.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Disks is INotifyCollectionChanged newDisks)
            {
                newDisks.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void Refresh()
    {
        if (ViewModel is { } vm)
        {
            _ = vm.RefreshAsync();
        }
    }

    private static ArcStatus ResolveStatus(bool warn, bool crit, ArcStatus normal) =>
        crit ? ArcStatus.Danger : warn ? ArcStatus.Warning : normal;
}
