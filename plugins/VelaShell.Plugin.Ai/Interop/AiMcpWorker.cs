using System.Text.Json;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;

namespace VelaShell.Plugin.Ai.Interop;

/// <summary>
/// 跑在 worker 进程里的对外 MCP 服务端:监听与工具执行都在这里,配置界面留在主进程。
/// 由 <see cref="AiMcpWorkerClient" /> 按类型名拉起;不标 <see cref="VelaPluginAttribute" />。
/// </summary>
/// <remarks>
/// 操作:<c>reload</c> 按当前设置重启监听,<c>status</c> 报告进程与监听状态。
/// 设置与令牌存在宿主侧存储里,两边读到的是同一份,不用经调用传参。
/// </remarks>
public sealed class AiMcpWorker : IPluginWorker
{
    private McpEndpoint? _endpoint;

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _endpoint = new McpEndpoint(context, new McpServerSettingsStore(context), new AiSettingsStore(context));
        await _endpoint.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        McpEndpoint endpoint = _endpoint ?? throw new InvalidOperationException("MCP worker is not active.");
        switch (method)
        {
            case "reload":
                await endpoint.ReloadAsync(cancellationToken).ConfigureAwait(false);
                break;
            case "disconnect":
                if (payload is { ValueKind: JsonValueKind.Object } obj
                    && obj.TryGetProperty("sessionId", out JsonElement sid)
                    && sid.ValueKind == JsonValueKind.String
                    && sid.GetString() is { Length: > 0 } sessionId)
                {
                    await endpoint.DisconnectSessionAsync(sessionId).ConfigureAwait(false);
                }
                break;
            case "status":
                break;
            default:
                throw new ArgumentException($"Unknown MCP worker operation '{method}'.", nameof(method));
        }
        return JsonSerializer.SerializeToElement(new AiMcpWorkerStatus(Environment.ProcessId, endpoint.IsRunning, endpoint.Url));
    }

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        if (_endpoint is { } endpoint)
        {
            await endpoint.DisposeAsync().ConfigureAwait(false);
        }
        _endpoint = null;
    }
}

/// <summary><see cref="AiMcpWorker" /> 的 <c>status</c> 结果。</summary>
/// <param name="ProcessId">worker 进程 id。</param>
/// <param name="IsRunning">此刻是否在监听。</param>
/// <param name="Url">接入地址;没在监听时为 null。</param>
internal sealed record AiMcpWorkerStatus(int ProcessId, bool IsRunning, string? Url);

/// <summary>
/// 主进程一侧的对外 MCP 服务端入口:按设置启停 <see cref="AiMcpWorker" />。
/// </summary>
/// <remarks>
/// 设置关着时不起进程;开着时起一个 worker,之后的重载复用它,worker 退出了下次重载再起一个。
/// 宿主不支持 worker(旧宿主、隔离模式、无宿主的测试)时退回进程内的 <see cref="McpEndpoint" />,
/// 行为与迁移前一致 —— 对外接口不该因为宿主少一项能力就整个消失。
/// </remarks>
/// <param name="context">插件上下文。</param>
/// <param name="aiStore">进程内退路使用的 AI 设置存储;null 时自建一份。</param>
public sealed class AiMcpWorkerClient(IPluginContext context, AiSettingsStore? aiStore = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPluginWorkerClient? _worker;
    private McpEndpoint? _inProcess;
    private bool _disposed;

    /// <summary>按当前设置把服务端调到该有的样子:启动、重载或停掉 worker。</summary>
    /// <param name="cancellationToken">取消等待;插件停用时同样取消。</param>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.Shutdown, cancellationToken);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_inProcess is { } endpoint)
            {
                await endpoint.ReloadAsync(linked.Token).ConfigureAwait(false);
                return;
            }
            McpServerSettings settings = await new McpServerSettingsStore(context).LoadAsync(linked.Token).ConfigureAwait(false);
            if (!settings.Enabled)
            {
                await StopWorkerAsync().ConfigureAwait(false);
                return;
            }
            if (_worker is { IsRunning: false })
            {
                await StopWorkerAsync().ConfigureAwait(false);
            }
            if (_worker is { } worker)
            {
                await worker.InvokeAsync("reload", cancellationToken: linked.Token).ConfigureAwait(false);
                return;
            }
            try
            {
                // 新进程激活时自己读设置并开始监听,不必再发一次 reload。
                _worker = await context.Workers.StartAsync(typeof(AiMcpWorker).FullName!, linked.Token).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                context.Log.Info("Plugin workers are unavailable; the MCP server runs inside the host process.");
                _inProcess = new McpEndpoint(context, new McpServerSettingsStore(context), aiStore ?? new AiSettingsStore(context));
                await _inProcess.ReloadAsync(linked.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>停掉服务端(worker 或进程内退路)。</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await StopWorkerAsync().ConfigureAwait(false);
            if (_inProcess is { } endpoint)
            {
                await endpoint.DisposeAsync().ConfigureAwait(false);
                _inProcess = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>主动断开指定的外部 MCP 客户端会话(兼容 worker 与进程内退路)。</summary>
    public async Task<bool> DisconnectSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.Shutdown, cancellationToken);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }
            if (_inProcess is { } endpoint)
            {
                return await endpoint.DisconnectSessionAsync(sessionId).ConfigureAwait(false);
            }
            if (_worker is { IsRunning: true } worker)
            {
                await worker.InvokeAsync(
                    "disconnect",
                    JsonSerializer.SerializeToElement(new { sessionId }),
                    linked.Token).ConfigureAwait(false);
                return true;
            }
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopWorkerAsync()
    {
        if (_worker is { } worker)
        {
            _worker = null;
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }
}
