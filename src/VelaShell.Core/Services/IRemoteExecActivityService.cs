namespace VelaShell.Core.Services;

/// <summary>远端或受控命令执行的发起方类别。</summary>
public enum RemoteExecSourceKind
{
    /// <summary>进程内 AI 助手面板、子任务或 IM 桥接。</summary>
    AiAssistant,

    /// <summary>对外 MCP 服务端接入的外部客户端(如 Codex、Claude Code)。</summary>
    ExternalMcp,
}

/// <summary>一条命令在宿主侧观测到的生命周期状态。</summary>
public enum RemoteExecJobStatus
{
    /// <summary>等待用户批准 root 提权。</summary>
    AwaitingApproval,

    /// <summary>等待用户输入或验证 sudo 密码。</summary>
    AwaitingAuthentication,

    /// <summary>远端通道已建立并正在运行。</summary>
    Running,

    /// <summary>进程已结束且退出码为 0。</summary>
    Succeeded,

    /// <summary>进程退出码非 0、认证被拒或执行出错。</summary>
    Failed,

    /// <summary>由用户或调用方取消终止。</summary>
    Cancelled,

    /// <summary>达到执行超时上限。</summary>
    TimedOut,

    /// <summary>通道中断等无法确认最终退出码的状态。</summary>
    Unknown,
}

/// <summary>实时命令监视器里的一行有界流式输出。</summary>
public sealed record RemoteExecOutputLine(
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Kind,
    string Text);

/// <summary>一条 AI / MCP 远端命令的不可变快照。</summary>
public sealed record RemoteExecJobSnapshot(
    string JobId,
    RemoteExecSourceKind SourceKind,
    string SourceClientName,
    string PluginId,
    Guid SessionId,
    string EndpointDisplay,
    string Command,
    bool IsElevated,
    bool WasAutoAuthenticated,
    RemoteExecJobStatus Status,
    int? ExitCode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyList<RemoteExecOutputLine> Lines)
{
    /// <summary>该命令是否仍处于活动(未终结)状态。</summary>
    public bool IsActive => Status is RemoteExecJobStatus.AwaitingApproval
        or RemoteExecJobStatus.AwaitingAuthentication
        or RemoteExecJobStatus.Running;
}

/// <summary>宿主级 AI 与对外 MCP 命令实时活动流契约。</summary>
public interface IRemoteExecActivityService
{
    /// <summary>当前正在执行(未终结)的命令条数。</summary>
    int ActiveCount { get; }

    /// <summary>活动列表新增、状态变化或收到新输出行时触发(可在任意线程触发)。</summary>
    event Action? Changed;

    /// <summary>按启动时间倒序返回最近命令快照。</summary>
    IReadOnlyList<RemoteExecJobSnapshot> GetSnapshots();

    /// <summary>请求立即取消并终止指定的在途命令。</summary>
    bool CancelJob(string jobId);

    /// <summary>清空已结束的历史记录(保留仍在运行的条目)。</summary>
    void ClearCompleted();
}
