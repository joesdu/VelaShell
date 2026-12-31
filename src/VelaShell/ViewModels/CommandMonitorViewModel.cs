using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Presentation.ViewModels;

namespace VelaShell.ViewModels;

/// <summary>实时命令监视器左侧列表里的单行视图模型。</summary>
internal sealed class CommandMonitorJobItem(
    RemoteExecJobSnapshot snapshot,
    string hostLabel,
    string sourceBadge,
    string rootBadge,
    string statusText)
{
    public RemoteExecJobSnapshot Snapshot { get; } = snapshot;
    public string JobId => Snapshot.JobId;
    public Guid SessionId => Snapshot.SessionId;
    public string HostLabel { get; } = hostLabel;
    public string EndpointDisplay => Snapshot.EndpointDisplay;
    public string Command => Snapshot.Command;
    public string SourceBadgeText { get; } = sourceBadge;
    public bool IsMcpSource => Snapshot.SourceKind == RemoteExecSourceKind.ExternalMcp;
    public bool IsAiSource => Snapshot.SourceKind == RemoteExecSourceKind.AiAssistant;
    public bool IsElevated => Snapshot.IsElevated;
    public string RootBadgeText { get; } = rootBadge;
    public string StatusText { get; } = statusText;
    public bool IsActive => Snapshot.IsActive;
    public bool IsSucceeded => Snapshot.Status == RemoteExecJobStatus.Succeeded;
    public bool IsFailed => !Snapshot.IsActive && Snapshot.Status != RemoteExecJobStatus.Succeeded;
}

/// <summary>实时命令监视器右侧输出区里的一行。</summary>
internal sealed record CommandMonitorOutputRow(
    string TimestampText,
    string Text,
    bool IsError,
    bool IsMeta)
{
    public bool IsStandard => !IsError && !IsMeta;
}

/// <summary>
/// AI 助手与对外 MCP 远端命令实时执行与服务器性能态势监视窗口视图模型。
/// </summary>
internal sealed class CommandMonitorViewModel : ReactiveObject, IDisposable
{
    private readonly IRemoteExecActivityService _activity;
    private readonly ISessionMetricsService? _metricsService;
    private readonly Func<Guid, string?>? _sessionNameResolver;
    private readonly DispatcherTimer? _clock;
    private string _filterMode = "all";
    private string? _selectedJobId;
    private bool _refreshQueued;
    private bool _pollingMetrics;
    private int _tickCount;
    private Guid _metricsSessionId;
    private bool _disposed;

    /// <summary>供设计期与无参窗口构造占位的默认构造函数。</summary>
    public CommandMonitorViewModel()
        : this(new NullActivityService(), null, null, startTimers: false)
    {
    }

    public CommandMonitorViewModel(
        IRemoteExecActivityService activity,
        ISessionMetricsService? metricsService = null,
        Func<Guid, string?>? sessionNameResolver = null,
        bool startTimers = true)
    {
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _metricsService = metricsService;
        _sessionNameResolver = sessionNameResolver;

        SetFilterCommand = ReactiveCommand.Create<string>(SetFilter);
        StopJobCommand = ReactiveCommand.Create<string>(id =>
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                _activity.CancelJob(id);
            }
        });
        StopSelectedCommand = ReactiveCommand.Create(() =>
        {
            if (SelectedJob is { IsActive: true } current)
            {
                _activity.CancelJob(current.JobId);
            }
        });
        ClearCompletedCommand = ReactiveCommand.Create(() => _activity.ClearCompleted());
        CopyOutputCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (CopyToClipboard is { } copy && !string.IsNullOrEmpty(SelectedPlainOutput))
            {
                await copy(SelectedPlainOutput);
            }
        });

        _activity.Changed += OnActivityChanged;
        RebuildList();

        if (startTimers && Application.Current is not null)
        {
            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, OnClockTick);
            _clock.Start();
            _ = PollServerMetricsAsync();
        }
    }

    /// <summary>由窗口视图注入的剪贴板写入回调。</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    /// <summary>过滤后的命令列表。</summary>
    public ObservableCollection<CommandMonitorJobItem> Jobs { get; } = [];

    /// <summary>右侧输出行列表。</summary>
    public ObservableCollection<CommandMonitorOutputRow> OutputRows { get; } = [];

    /// <summary>当前筛选模式:all / ai / mcp / sudo。</summary>
    public string FilterMode
    {
        get => _filterMode;
        private set
        {
            if (_filterMode == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref _filterMode, value);
            this.RaisePropertyChanged(nameof(IsFilterAll));
            this.RaisePropertyChanged(nameof(IsFilterAi));
            this.RaisePropertyChanged(nameof(IsFilterMcp));
            this.RaisePropertyChanged(nameof(IsFilterSudo));
            RebuildList();
        }
    }

    public bool IsFilterAll => FilterMode == "all";
    public bool IsFilterAi => FilterMode == "ai";
    public bool IsFilterMcp => FilterMode == "mcp";
    public bool IsFilterSudo => FilterMode == "sudo";

    /// <summary>当前选中的命令条目。</summary>
    public CommandMonitorJobItem? SelectedJob
    {
        get;
        set
        {
            if (ReferenceEquals(field, value))
            {
                return;
            }
            Guid previousSession = field?.SessionId ?? Guid.Empty;
            this.RaiseAndSetIfChanged(ref field, value);
            _selectedJobId = value?.JobId;
            UpdateSelectedJobDetail();
            if ((value?.SessionId ?? Guid.Empty) != previousSession)
            {
                ResetMetricsForSession(value);
                _ = PollServerMetricsAsync();
            }
        }
    }

    public bool HasJobs => Jobs.Count > 0;
    public bool HasSelectedJob => SelectedJob is not null;
    public bool CanStopSelected => SelectedJob is { IsActive: true };

    public string SummaryText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string SelectedHeaderSource
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string SelectedHeaderTarget
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string SelectedHeaderCommand
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string SelectedPlainOutput { get; private set; } = string.Empty;

    // ---- 目标服务器实时态势 ----

    public bool HasServerTarget
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ServerHostText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "--";

    public double ServerCpuPercent
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ServerCpuText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "--";

    public double ServerMemPercent
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ServerMemText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "--";

    public string ServerDiskText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "--";

    public string ServerNetText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "--";

    public ReactiveCommand<string, RxVoid> SetFilterCommand { get; }
    public ReactiveCommand<string, RxVoid> StopJobCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> StopSelectedCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ClearCompletedCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> CopyOutputCommand { get; }

    public void RefreshNow()
    {
        RebuildList();
        _ = PollServerMetricsAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _activity.Changed -= OnActivityChanged;
        _clock?.Stop();
    }

    private void SetFilter(string? mode)
    {
        if (mode is "all" or "ai" or "mcp" or "sudo")
        {
            FilterMode = mode;
        }
    }

    private void OnActivityChanged()
    {
        if (_disposed || _refreshQueued)
        {
            return;
        }
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (!_disposed)
            {
                RebuildList();
            }
        }, DispatcherPriority.Background);
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        if (_activity.ActiveCount > 0)
        {
            RebuildList();
        }
        if (++_tickCount % 2 == 0)
        {
            _ = PollServerMetricsAsync();
        }
    }

    private void RebuildList()
    {
        IReadOnlyList<RemoteExecJobSnapshot> all = _activity.GetSnapshots();
        int running = all.Count(j => j.IsActive);
        SummaryText = running > 0
            ? Strings.Format("AiMon_SummaryRunning", running, all.Count)
            : Strings.Format("AiMon_SummaryIdle", all.Count);

        IEnumerable<RemoteExecJobSnapshot> filtered = FilterMode switch
        {
            "ai" => all.Where(j => j.SourceKind == RemoteExecSourceKind.AiAssistant),
            "mcp" => all.Where(j => j.SourceKind == RemoteExecSourceKind.ExternalMcp),
            "sudo" => all.Where(j => j.IsElevated),
            _ => all,
        };

        string? keepId = _selectedJobId;
        List<CommandMonitorJobItem> mapped = [.. filtered.Select(BuildItem)];
        Jobs.Clear();
        foreach (CommandMonitorJobItem item in mapped)
        {
            Jobs.Add(item);
        }
        this.RaisePropertyChanged(nameof(HasJobs));

        CommandMonitorJobItem? nextSelected = keepId is not null
            ? mapped.FirstOrDefault(i => i.JobId == keepId) ?? mapped.FirstOrDefault()
            : mapped.FirstOrDefault();
        SelectedJob = nextSelected;
        UpdateSelectedJobDetail();
    }

    private CommandMonitorJobItem BuildItem(RemoteExecJobSnapshot snap)
    {
        string? friendly = _sessionNameResolver?.Invoke(snap.SessionId);
        string hostLabel = !string.IsNullOrWhiteSpace(friendly)
            ? friendly
            : snap.EndpointDisplay;

        string sourceBadge = snap.SourceKind == RemoteExecSourceKind.ExternalMcp
            ? string.IsNullOrWhiteSpace(snap.SourceClientName)
                ? Strings.Get("AiMon_SourceMcp")
                : $"MCP · {snap.SourceClientName}"
            : Strings.Get("AiMon_SourceAi");

        string rootBadge = !snap.IsElevated
            ? string.Empty
            : snap.WasAutoAuthenticated
                ? Strings.Get("AiMon_RootAutoBadge")
                : "ROOT";

        TimeSpan elapsed = (snap.CompletedAtUtc ?? DateTimeOffset.UtcNow) - snap.StartedAtUtc;
        string duration = FormatDuration(elapsed);
        string statusText = snap.Status switch
        {
            RemoteExecJobStatus.AwaitingApproval => Strings.Get("AiMon_StatusAwaitingApproval"),
            RemoteExecJobStatus.AwaitingAuthentication => Strings.Get("AiMon_StatusAwaitingAuth"),
            RemoteExecJobStatus.Running => Strings.Format("AiMon_StatusRunning", duration),
            RemoteExecJobStatus.Succeeded => $"✓ Exit 0 · {duration}",
            RemoteExecJobStatus.Failed => snap.ExitCode is { } code
                ? $"✕ Exit {code} · {duration}"
                : $"{Strings.Get("AiMon_StatusFailed")} · {duration}",
            RemoteExecJobStatus.Cancelled => Strings.Get("AiMon_StatusCancelled"),
            RemoteExecJobStatus.TimedOut => Strings.Get("AiMon_StatusTimedOut"),
            _ => Strings.Get("AiMon_StatusUnknown"),
        };

        return new CommandMonitorJobItem(snap, hostLabel, sourceBadge, rootBadge, statusText);
    }

    private void UpdateSelectedJobDetail()
    {
        this.RaisePropertyChanged(nameof(HasSelectedJob));
        this.RaisePropertyChanged(nameof(CanStopSelected));

        if (SelectedJob is not { } job)
        {
            SelectedHeaderSource = string.Empty;
            SelectedHeaderTarget = string.Empty;
            SelectedHeaderCommand = string.Empty;
            SelectedPlainOutput = string.Empty;
            OutputRows.Clear();
            HasServerTarget = false;
            return;
        }

        RemoteExecJobSnapshot snap = job.Snapshot;
        SelectedHeaderSource = job.SourceBadgeText;
        SelectedHeaderTarget = job.HostLabel == snap.EndpointDisplay
            ? snap.EndpointDisplay
            : $"{job.HostLabel} ({snap.EndpointDisplay})";
        SelectedHeaderCommand = snap.IsElevated ? $"$ sudo {snap.Command}" : $"$ {snap.Command}";
        HasServerTarget = snap.SessionId != Guid.Empty;
        if (_metricsSessionId != snap.SessionId)
        {
            ResetMetricsForSession(job);
        }

        OutputRows.Clear();
        var plain = new System.Text.StringBuilder();
        foreach (RemoteExecOutputLine line in snap.Lines)
        {
            string ts = line.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
            OutputRows.Add(new CommandMonitorOutputRow(
                ts,
                line.Text,
                IsError: line.Kind == "stderr",
                IsMeta: line.Kind == "meta"));
            plain.Append('[').Append(ts).Append("] ").AppendLine(line.Text);
        }
        if (OutputRows.Count == 0)
        {
            OutputRows.Add(new CommandMonitorOutputRow(
                snap.StartedAtUtc.ToLocalTime().ToString("HH:mm:ss"),
                snap.IsActive ? Strings.Get("AiMon_WaitingOutput") : Strings.Get("AiMon_NoOutput"),
                IsError: false,
                IsMeta: true));
        }
        SelectedPlainOutput = plain.ToString();
    }

    private void ResetMetricsForSession(CommandMonitorJobItem? job)
    {
        _metricsSessionId = job?.SessionId ?? Guid.Empty;
        ServerHostText = job?.HostLabel ?? "--";
        ServerCpuPercent = 0;
        ServerCpuText = "--";
        ServerMemPercent = 0;
        ServerMemText = "--";
        ServerDiskText = "--";
        ServerNetText = "--";
    }

    private async Task PollServerMetricsAsync()
    {
        if (_disposed || _pollingMetrics || _metricsService is null || SelectedJob is not { SessionId: var sid } job || sid == Guid.Empty)
        {
            return;
        }
        _pollingMetrics = true;
        try
        {
            SessionMetrics? m = await _metricsService.GetMetricsAsync(sid);
            if (_disposed || SelectedJob?.SessionId != sid || m is null)
            {
                return;
            }
            ServerHostText = job.HostLabel;
            ServerCpuPercent = Math.Clamp(m.CpuPercent, 0, 100);
            ServerCpuText = $"{m.CpuPercent:F0}%";
            ServerMemPercent = Math.Clamp(m.MemPercent, 0, 100);
            double usedGb = m.MemUsedBytes / 1024.0 / 1024.0 / 1024.0;
            double totalGb = m.MemTotalBytes / 1024.0 / 1024.0 / 1024.0;
            ServerMemText = m.MemTotalBytes > 0 ? $"{usedGb:F1}/{totalGb:F1}G" : $"{m.MemPercent:F0}%";
            ServerDiskText = m.DiskTotalBytes > 0 ? $"{m.DiskPercent:F0}%" : "--";
            ServerNetText = m.HasNetRates
                ? $"↓{StatusBarViewModel.FormatRate(m.NetRxBytesPerSec)} ↑{StatusBarViewModel.FormatRate(m.NetTxBytesPerSec)}"
                : "--";
        }
        catch
        {
            // 远端不支持 /proc 或已断线时保留占位值。
        }
        finally
        {
            _pollingMetrics = false;
        }
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 60)
        {
            return $"{Math.Max(0, elapsed.TotalSeconds):F1}s";
        }
        return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s";
    }

    private sealed class NullActivityService : IRemoteExecActivityService
    {
        public int ActiveCount => 0;
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<RemoteExecJobSnapshot> GetSnapshots() => [];
        public bool CancelJob(string jobId) => false;
        public void ClearCompleted() { }
    }
}
