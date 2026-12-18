using ReactiveUI;
using VelaShell.Core.Services;

namespace VelaShell.ViewModels;

/// <summary>资源面板中的一行磁盘信息(多磁盘主机逐盘显示)。</summary>
public sealed class DiskRowViewModel(string label, string text, double percent)
{
    /// <summary>磁盘挂载点标签(如 “Disk /home”),显示在行首。</summary>
    public string Label { get; } = label;

    /// <summary>该盘用量的展示文本(已用 / 总量 GB 及百分比)。</summary>
    public string Text { get; } = text;

    /// <summary>该盘使用率百分比,用于进度条与阈值着色。</summary>
    public double Percent { get; } = percent;

    /// <summary>使用率处于警告区间(>70% 且 ≤90%)时为 true。</summary>
    public bool Warn => Percent is > 70 and <= 90;

    /// <summary>使用率处于危险区间(>90%)时为 true。</summary>
    public bool Crit => Percent > 90;
}

/// <summary>
/// 支撑标签页悬停资源面板(设计 EP3Gd,规范 §11):在面板可见期间
/// 轮询得到的会话主机 CPU / RAM / 磁盘 / 系统信息的实时快照。
/// </summary>
public class ResourceMonitorViewModel(ISessionMetricsService metricsService, Guid sessionId, string hostName) : ReactiveObject
{
    private readonly ISessionMetricsService _metricsService = metricsService ?? throw new ArgumentNullException(nameof(metricsService));
    private Display _display = new("CPU", "--", 0, "--", 0, "--", 0, [], "--", "--");
    private Task? _refresh;

    /// <summary>该面板所监控会话的唯一标识。</summary>
    public Guid SessionId { get; } = sessionId;

    /// <summary>会话主机名,显示在面板标题处。</summary>
    public string HostName
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = hostName;

    /// <summary>标签标题变更(配置改名或手动重命名)时同步刷新悬停卡片标题。</summary>
    internal void UpdateHostName(string hostName) => HostName = hostName;

    /// <summary>为 false 时显示 "数据不可用" 占位符(已断开连接 / 非 Linux 主机)。</summary>
    public bool IsAvailable
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>CPU 区块标签,含核心数(如 “CPU (8 cores)”)。</summary>
    public string CpuLabel => _display.CpuLabel;

    /// <summary>CPU 使用率展示文本(百分比),无数据时为 “--”。</summary>
    public string CpuText => _display.CpuText;

    /// <summary>CPU 使用率百分比,用于进度条与阈值着色。</summary>
    public double CpuPercent => _display.CpuPercent;

    /// <summary>内存使用展示文本(已用 / 总量 GB),无数据时为 “--”。</summary>
    public string RamText => _display.RamText;

    /// <summary>内存使用率百分比,用于进度条与阈值着色。</summary>
    public double RamPercent => _display.RamPercent;

    /// <summary>根分区磁盘使用展示文本(已用 / 总量 GB 及百分比),无数据时为 “--”。</summary>
    public string DiskText => _display.DiskText;

    /// <summary>根分区磁盘使用率百分比,用于进度条与阈值着色。</summary>
    public double DiskPercent => _display.DiskPercent;

    /// <summary>
    /// 逐盘行:探针拿到完整磁盘列表时一盘一行(按挂载点标注);
    /// 老主机/BusyBox 拿不到列表时退回原来的根分区单行。
    /// </summary>
    public IReadOnlyList<DiskRowViewModel> Disks => _display.Disks;

    /// <summary>操作系统发行版信息,无数据时为 “--”。</summary>
    public string OsVersion => _display.OsVersion;

    /// <summary>内核版本(以 “Linux ” 前缀展示),无数据时为 “--”。</summary>
    public string Kernel => _display.Kernel;

    // 阈值着色按 §11:正常 / >70% 警告 / >90% 危险。
    /// <summary>CPU 使用率处于警告区间(>70% 且 ≤90%)时为 true。</summary>
    public bool CpuWarn => CpuPercent is > 70 and <= 90;

    /// <summary>CPU 使用率处于危险区间(>90%)时为 true。</summary>
    public bool CpuCrit => CpuPercent > 90;

    /// <summary>内存使用率处于警告区间(>70% 且 ≤90%)时为 true。</summary>
    public bool RamWarn => RamPercent is > 70 and <= 90;

    /// <summary>内存使用率处于危险区间(>90%)时为 true。</summary>
    public bool RamCrit => RamPercent > 90;

    /// <summary>磁盘使用率处于警告区间(>70% 且 ≤90%)时为 true。</summary>
    public bool DiskWarn => DiskPercent is > 70 and <= 90;

    /// <summary>磁盘使用率处于危险区间(>90%)时为 true。</summary>
    public bool DiskCrit => DiskPercent > 90;

    /// <summary>合并在途采样,只通知实际变化的展示属性;主机不可达时置为不可用。</summary>
    public Task RefreshAsync() => _refresh is { IsCompleted: false } pending ? pending : _refresh = RefreshCoreAsync();

    private async Task RefreshCoreAsync()
    {
        SessionMetrics? metrics = await _metricsService.GetMetricsAsync(SessionId);
        Display previous = _display;
        string diskText = metrics is { } disk
            ? $"{FormatGb(disk.DiskUsedBytes)} / {FormatGb(disk.DiskTotalBytes)} GB ({disk.DiskPercent:F0}%)" : "--";
        IReadOnlyList<DiskRowViewModel> rows = metrics is null ? [] : metrics.Disks.Count > 0
            ? [.. metrics.Disks.Select(d => new DiskRowViewModel($"Disk {d.MountPoint}",
                $"{FormatGb(d.UsedBytes)} / {FormatGb(d.TotalBytes)} GB ({d.Percent:F0}%)", d.Percent))]
            : [new DiskRowViewModel("Disk", diskText, metrics.DiskPercent)];
        if (rows.Count == previous.Disks.Count && rows.Zip(previous.Disks).All(pair =>
                pair.First.Label == pair.Second.Label && pair.First.Text == pair.Second.Text && pair.First.Percent == pair.Second.Percent))
        {
            rows = previous.Disks;
        }
        Display next = new(
            metrics is { } cpu ? $"CPU ({cpu.CpuCores} cores)" : "CPU",
            metrics is { } percent ? $"{percent.CpuPercent:F0}%" : "--", metrics?.CpuPercent ?? 0,
            metrics is { } ram ? $"{FormatGb(ram.MemUsedBytes)} / {FormatGb(ram.MemTotalBytes)} GB" : "--",
            metrics?.MemPercent ?? 0, diskText, metrics?.DiskPercent ?? 0, rows,
            metrics?.OsVersion is { Length: > 0 } os ? os : "--",
            metrics?.Kernel is { Length: > 0 } kernel ? $"Linux {kernel}" : "--");
        _display = next;
        IsAvailable = metrics is not null;
        NotifyIfChanged(nameof(CpuLabel), previous.CpuLabel, next.CpuLabel);
        NotifyIfChanged(nameof(CpuText), previous.CpuText, next.CpuText);
        NotifyIfChanged(nameof(CpuPercent), previous.CpuPercent, next.CpuPercent);
        NotifyIfChanged(nameof(RamText), previous.RamText, next.RamText);
        NotifyIfChanged(nameof(RamPercent), previous.RamPercent, next.RamPercent);
        NotifyIfChanged(nameof(DiskText), previous.DiskText, next.DiskText);
        NotifyIfChanged(nameof(DiskPercent), previous.DiskPercent, next.DiskPercent);
        NotifyIfChanged(nameof(Disks), previous.Disks, next.Disks);
        NotifyIfChanged(nameof(OsVersion), previous.OsVersion, next.OsVersion);
        NotifyIfChanged(nameof(Kernel), previous.Kernel, next.Kernel);
        NotifyIfChanged(nameof(CpuWarn), Warn(previous.CpuPercent), CpuWarn);
        NotifyIfChanged(nameof(CpuCrit), previous.CpuPercent > 90, CpuCrit);
        NotifyIfChanged(nameof(RamWarn), Warn(previous.RamPercent), RamWarn);
        NotifyIfChanged(nameof(RamCrit), previous.RamPercent > 90, RamCrit);
        NotifyIfChanged(nameof(DiskWarn), Warn(previous.DiskPercent), DiskWarn);
        NotifyIfChanged(nameof(DiskCrit), previous.DiskPercent > 90, DiskCrit);
    }

    private static bool Warn(double percent) => percent is > 70 and <= 90;

    private void NotifyIfChanged<T>(string property, T previous, T current)
    {
        if (!EqualityComparer<T>.Default.Equals(previous, current)) this.RaisePropertyChanged(property);
    }

    private sealed record Display(string CpuLabel, string CpuText, double CpuPercent, string RamText,
        double RamPercent, string DiskText, double DiskPercent, IReadOnlyList<DiskRowViewModel> Disks,
        string OsVersion, string Kernel);

    private static string FormatGb(long bytes) => (bytes / 1024.0 / 1024.0 / 1024.0).ToString("F1");
}
