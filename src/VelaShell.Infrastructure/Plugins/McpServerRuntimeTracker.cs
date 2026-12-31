using System.Text.Json;
using VelaShell.Core.Services;
using VelaShell.PluginSdk.Storage;

namespace VelaShell.Infrastructure.Plugins;

/// <summary>
/// 宿主侧对外 MCP 服务端实时连接状态跟踪器。
/// 通过拦截插件对约定内存键 <c>mcp-server:runtime-live</c> 的写入获取毫秒级推送,不落盘、不轮询、不扣留插件程序集引用。
/// </summary>
public sealed class McpServerRuntimeTracker : IMcpServerRuntimeTracker
{
    /// <summary>与 <c>VelaShell.Plugin.Ai.Interop.McpEndpoint.RuntimeStateStorageKey</c> 一致的内存通道键。</summary>
    public const string RuntimeStorageKey = "mcp-server:runtime-live";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly Lock _gate = new();
    private McpServerRuntimeSnapshot _current = McpServerRuntimeSnapshot.Stopped;
    private Func<string, CancellationToken, Task<bool>>? _disconnectHandler;

    /// <inheritdoc />
    public McpServerRuntimeSnapshot Current
    {
        get { lock (_gate) { return _current; } }
    }

    /// <inheritdoc />
    public event Action<McpServerRuntimeSnapshot>? Changed;

    /// <summary>由 <see cref="PluginManager" /> 注入向活跃 MCP worker 发送断连指令的委托。</summary>
    internal void SetDisconnectHandler(Func<string, CancellationToken, Task<bool>>? handler)
    {
        lock (_gate)
        {
            _disconnectHandler = handler;
        }
    }

    /// <summary>更新最新快照并广播事件。</summary>
    public void Update(McpServerRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            _current = snapshot;
        }
        RaiseChanged(snapshot);
    }

    /// <summary>插件停用或宿主关闭时复位为未监听状态。</summary>
    public void Clear() => Update(McpServerRuntimeSnapshot.Stopped);

    /// <summary>根据目标 SSH 会话推断当前正在调用工具的外部 MCP 客户端友好名称(如 Codex)。</summary>
    public string? ResolveActiveClientName(string? sshSessionId)
    {
        McpServerRuntimeSnapshot snapshot = Current;
        if (snapshot.Clients.Count == 0)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(sshSessionId))
        {
            McpClientSessionInfo? matchedExecuting = snapshot.Clients.FirstOrDefault(c =>
                c.IsExecuting && string.Equals(c.SelectedSessionId, sshSessionId, StringComparison.OrdinalIgnoreCase));
            if (matchedExecuting is not null)
            {
                return matchedExecuting.DisplayName;
            }
        }
        McpClientSessionInfo? anyExecuting = snapshot.Clients.FirstOrDefault(c => c.IsExecuting);
        if (anyExecuting is not null)
        {
            return anyExecuting.DisplayName;
        }
        if (!string.IsNullOrWhiteSpace(sshSessionId))
        {
            McpClientSessionInfo? matchedIdle = snapshot.Clients.FirstOrDefault(c =>
                string.Equals(c.SelectedSessionId, sshSessionId, StringComparison.OrdinalIgnoreCase));
            if (matchedIdle is not null)
            {
                return matchedIdle.DisplayName;
            }
        }
        return snapshot.Clients.Count == 1 ? snapshot.Clients[0].DisplayName : snapshot.Clients[0].DisplayName;
    }

    /// <inheritdoc />
    public async Task<bool> DisconnectClientAsync(string mcpSessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mcpSessionId))
        {
            return false;
        }
        Func<string, CancellationToken, Task<bool>>? handler;
        lock (_gate)
        {
            handler = _disconnectHandler;
        }
        return handler is not null && await handler(mcpSessionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>尝试从插件写入的对象或 JsonElement 解析出 <see cref="McpServerRuntimeSnapshot" />。</summary>
    internal bool TryIngestPayload<T>(T value)
    {
        try
        {
            JsonElement element = value is JsonElement je
                ? je
                : JsonSerializer.SerializeToElement(value, JsonOptions);
            PayloadDto? dto = element.Deserialize<PayloadDto>(JsonOptions);
            if (dto is null)
            {
                return false;
            }
            McpClientSessionInfo[] clients =
            [
                .. (dto.Clients ?? []).Select(c => new McpClientSessionInfo(
                    c.SessionId ?? "",
                    string.IsNullOrWhiteSpace(c.DisplayName) ? "MCP Client" : c.DisplayName,
                    c.RawName ?? "",
                    c.Version ?? "",
                    c.SelectedSessionId ?? "",
                    c.Target ?? "",
                    c.LastTool ?? "",
                    c.IsExecuting,
                    c.ConnectedAtUtc,
                    c.LastActivityUtc))
            ];
            Update(new McpServerRuntimeSnapshot(
                dto.IsRunning,
                dto.Port > 0 ? dto.Port : 8391,
                string.IsNullOrWhiteSpace(dto.Mode) ? "Plan" : dto.Mode,
                clients));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>包装插件存储:对实时内存键就地拦截转发,其余键原样穿透到底层持久化存储。</summary>
    internal IPluginStorage WrapStorage(IPluginStorage inner) => new ObservingStorage(inner, this);

    private void RaiseChanged(McpServerRuntimeSnapshot snapshot)
    {
        try { Changed?.Invoke(snapshot); }
        catch { /* 订阅方 UI 异常不回灌给插件调用方。 */ }
    }

    private sealed class PayloadDto
    {
        public bool IsRunning { get; set; }
        public int Port { get; set; }
        public string? Mode { get; set; }
        public List<ClientDto>? Clients { get; set; }
    }

    private sealed class ClientDto
    {
        public string? SessionId { get; set; }
        public string? DisplayName { get; set; }
        public string? RawName { get; set; }
        public string? Version { get; set; }
        public string? SelectedSessionId { get; set; }
        public string? Target { get; set; }
        public string? LastTool { get; set; }
        public bool IsExecuting { get; set; }
        public DateTimeOffset ConnectedAtUtc { get; set; }
        public DateTimeOffset LastActivityUtc { get; set; }
    }

    private sealed class ObservingStorage(IPluginStorage inner, McpServerRuntimeTracker tracker) : IPluginStorage
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            string.Equals(key, RuntimeStorageKey, StringComparison.Ordinal)
                ? Task.FromResult<T?>(default)
                : inner.GetAsync<T>(key, cancellationToken);

        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            if (string.Equals(key, RuntimeStorageKey, StringComparison.Ordinal))
            {
                tracker.TryIngestPayload(value);
                return Task.CompletedTask;
            }
            return inner.SetAsync(key, value, cancellationToken);
        }

        public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            if (string.Equals(key, RuntimeStorageKey, StringComparison.Ordinal))
            {
                tracker.Clear();
                return Task.FromResult(true);
            }
            return inner.RemoveAsync(key, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetKeysAsync(CancellationToken cancellationToken = default) =>
            inner.GetKeysAsync(cancellationToken);
    }
}
