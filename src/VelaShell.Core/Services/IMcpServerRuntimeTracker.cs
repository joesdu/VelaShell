namespace VelaShell.Core.Services;

/// <summary>一个已连接进来的外部 MCP 客户端会话快照。</summary>
public sealed record McpClientSessionInfo(
    string SessionId,
    string DisplayName,
    string RawName,
    string Version,
    string SelectedSessionId,
    string Target,
    string LastTool,
    bool IsExecuting,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset LastActivityUtc);

/// <summary>对外 MCP 服务端的实时运行与客户端连接快照。</summary>
public sealed record McpServerRuntimeSnapshot(
    bool IsRunning,
    int Port,
    string Mode,
    IReadOnlyList<McpClientSessionInfo> Clients)
{
    /// <summary>未运行时的空快照。</summary>
    public static McpServerRuntimeSnapshot Stopped { get; } = new(false, 8391, "Plan", []);
}

/// <summary>宿主侧跟踪对外 MCP 服务端运行状态与已连接客户端的只读与断连契约。</summary>
public interface IMcpServerRuntimeTracker
{
    /// <summary>当前快照。</summary>
    McpServerRuntimeSnapshot Current { get; }

    /// <summary>快照变更时触发(可在任意线程触发)。</summary>
    event Action<McpServerRuntimeSnapshot>? Changed;

    /// <summary>请求主动断开指定的外部 MCP 客户端会话。</summary>
    Task<bool> DisconnectClientAsync(string mcpSessionId, CancellationToken cancellationToken = default);
}
