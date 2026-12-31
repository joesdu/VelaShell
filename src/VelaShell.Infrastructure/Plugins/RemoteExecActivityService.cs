using System.Text.RegularExpressions;
using VelaShell.Core.Services;

namespace VelaShell.Infrastructure.Plugins;

/// <summary>
/// 宿主侧 AI 助手与对外 MCP 命令实时活动流实现:有界环形缓冲、实时流式输出广播与单任务强停取消。
/// </summary>
public sealed partial class RemoteExecActivityService : IRemoteExecActivityService
{
    private const int MaxRetainedJobs = 120;
    private const int MaxLinesPerJob = 500;
    private const int MaxCharsPerLine = 1600;

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07]*\x07", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapePattern();

    private readonly Lock _gate = new();
    private readonly List<JobEntry> _jobs = [];
    private long _jobCounter;

    /// <inheritdoc />
    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Count(j => j.IsActive);
            }
        }
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public IReadOnlyList<RemoteExecJobSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            return [.. _jobs.Select(j => j.ToSnapshot())];
        }
    }

    /// <inheritdoc />
    public bool CancelJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            JobEntry? entry = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
            if (entry is { IsActive: true })
            {
                entry.UserCancellationRequested = true;
                cts = entry.CancelSource;
            }
        }
        if (cts is null)
        {
            return false;
        }
        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void ClearCompleted()
    {
        bool removed;
        lock (_gate)
        {
            removed = _jobs.RemoveAll(j => !j.IsActive) > 0;
        }
        if (removed)
        {
            RaiseChanged();
        }
    }

    /// <summary>登记一条即将启动的远端命令,返回带独立取消令牌的跟踪句柄。</summary>
    public ActiveJobScope BeginJob(
        RemoteExecSourceKind sourceKind,
        string sourceClientName,
        string pluginId,
        Guid sessionId,
        string endpointDisplay,
        string command,
        bool isElevated,
        RemoteExecJobStatus initialStatus,
        CancellationToken outerToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        string jobId = $"exec-{Interlocked.Increment(ref _jobCounter)}";
        var entry = new JobEntry(
            jobId,
            sourceKind,
            sourceClientName,
            pluginId,
            sessionId,
            endpointDisplay,
            command,
            isElevated,
            initialStatus,
            linked);

        lock (_gate)
        {
            _jobs.Insert(0, entry);
            if (_jobs.Count > MaxRetainedJobs)
            {
                // 优先淘汰最老的已终结记录,不误删仍在跑的长驻命令。
                for (int i = _jobs.Count - 1; i >= 0 && _jobs.Count > MaxRetainedJobs; i--)
                {
                    if (!_jobs[i].IsActive)
                    {
                        _jobs[i].DisposeCancel();
                        _jobs.RemoveAt(i);
                    }
                }
            }
        }
        RaiseChanged();
        return new ActiveJobScope(this, entry);
    }

    private void UpdateState(JobEntry entry, RemoteExecJobStatus status, bool? wasAutoAuthenticated)
    {
        lock (_gate)
        {
            if (!entry.IsActive)
            {
                return;
            }
            entry.Status = status;
            if (wasAutoAuthenticated == true)
            {
                entry.WasAutoAuthenticated = true;
            }
        }
        RaiseChanged();
    }

    private void AppendOutput(JobEntry entry, string kind, string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return;
        }
        string cleaned = AnsiEscapePattern().Replace(rawText, string.Empty);
        bool added = false;
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (string rawLine in cleaned.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                int cr = line.LastIndexOf('\r');
                if (cr >= 0)
                {
                    line = line[(cr + 1)..];
                }
                if (line.Length == 0)
                {
                    continue;
                }
                string sanitized = new([.. line.Where(c => c == '\t' || !char.IsControl(c))]);
                if (sanitized.Length == 0)
                {
                    continue;
                }
                if (sanitized.Length > MaxCharsPerLine)
                {
                    sanitized = sanitized[..MaxCharsPerLine] + " …";
                }
                entry.Lines.Add(new RemoteExecOutputLine(++entry.LineSequence, now, kind, sanitized));
                added = true;
            }
            if (entry.Lines.Count > MaxLinesPerJob)
            {
                entry.Lines.RemoveRange(0, entry.Lines.Count - MaxLinesPerJob);
            }
        }
        if (added)
        {
            RaiseChanged();
        }
    }

    private void CompleteJob(JobEntry entry, RemoteExecJobStatus finalStatus, int? exitCode, string? note)
    {
        lock (_gate)
        {
            if (!entry.IsActive)
            {
                return;
            }
            if (entry.UserCancellationRequested && finalStatus is not RemoteExecJobStatus.Succeeded)
            {
                finalStatus = RemoteExecJobStatus.Cancelled;
            }
            entry.Status = finalStatus;
            entry.ExitCode = exitCode;
            entry.CompletedAtUtc = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(note))
            {
                entry.Lines.Add(new RemoteExecOutputLine(++entry.LineSequence, entry.CompletedAtUtc.Value, "meta", note));
            }
            entry.DisposeCancel();
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch { /* 界面订阅异常不阻断远端执行。 */ }
    }

    /// <summary>一条活动命令的生命周期写入与取消句柄。</summary>
    public sealed class ActiveJobScope : IDisposable
    {
        private readonly RemoteExecActivityService _owner;
        private readonly JobEntry _entry;

        internal ActiveJobScope(RemoteExecActivityService owner, JobEntry entry)
        {
            _owner = owner;
            _entry = entry;
        }

        /// <summary>绑定了用户强停信号的取消令牌。</summary>
        public CancellationToken Token => _entry.Token;

        /// <summary>是否由用户在监视器里发起了手动停止。</summary>
        public bool IsUserCancelled => _entry.UserCancellationRequested;

        /// <summary>更新命令当前状态。</summary>
        public void ReportState(RemoteExecJobStatus status, bool? wasAutoAuthenticated = null) =>
            _owner.UpdateState(_entry, status, wasAutoAuthenticated);

        /// <summary>追加一段实时输出。</summary>
        public void Append(string kind, string text) =>
            _owner.AppendOutput(_entry, kind, text);

        /// <summary>标记命令执行收尾。</summary>
        public void Complete(RemoteExecJobStatus status, int? exitCode = null, string? note = null) =>
            _owner.CompleteJob(_entry, status, exitCode, note);

        /// <inheritdoc />
        public void Dispose()
        {
            if (_entry.IsActive)
            {
                _owner.CompleteJob(_entry, RemoteExecJobStatus.Unknown, null, null);
            }
            _entry.DisposeCancel();
        }
    }

    internal sealed class JobEntry(
        string jobId,
        RemoteExecSourceKind sourceKind,
        string sourceClientName,
        string pluginId,
        Guid sessionId,
        string endpointDisplay,
        string command,
        bool isElevated,
        RemoteExecJobStatus status,
        CancellationTokenSource cancelSource)
    {
        public string JobId { get; } = jobId;
        public RemoteExecSourceKind SourceKind { get; } = sourceKind;
        public string SourceClientName { get; } = sourceClientName;
        public string PluginId { get; } = pluginId;
        public Guid SessionId { get; } = sessionId;
        public string EndpointDisplay { get; } = endpointDisplay;
        public string Command { get; } = command;
        public bool IsElevated { get; } = isElevated;
        public bool WasAutoAuthenticated { get; set; }
        public RemoteExecJobStatus Status { get; set; } = status;
        public int? ExitCode { get; set; }
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public List<RemoteExecOutputLine> Lines { get; } = [];
        public long LineSequence { get; set; }
        public CancellationTokenSource? CancelSource { get; private set; } = cancelSource;
        public CancellationToken Token { get; } = cancelSource.Token;
        public volatile bool UserCancellationRequested;

        public bool IsActive => Status is RemoteExecJobStatus.AwaitingApproval
            or RemoteExecJobStatus.AwaitingAuthentication
            or RemoteExecJobStatus.Running;

        public RemoteExecJobSnapshot ToSnapshot() => new(
            JobId,
            SourceKind,
            SourceClientName,
            PluginId,
            SessionId,
            EndpointDisplay,
            Command,
            IsElevated,
            WasAutoAuthenticated,
            Status,
            ExitCode,
            StartedAtUtc,
            CompletedAtUtc,
            [.. Lines]);

        public void DisposeCancel()
        {
            CancellationTokenSource? cts = CancelSource;
            CancelSource = null;
            cts?.Dispose();
        }
    }
}
