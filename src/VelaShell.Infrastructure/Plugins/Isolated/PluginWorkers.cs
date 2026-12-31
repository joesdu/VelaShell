using System.Collections.Concurrent;
using System.Text.Json;
using VelaShell.PluginSdk.Hosting;

namespace VelaShell.Infrastructure.Plugins.Isolated;

/// <summary>
/// 一个进程内插件名下的 worker 集合(<see cref="IPluginWorkers" /> 的宿主实现)。
/// 插件停用时 <see cref="DisposeAsync" /> 回收全部 worker;worker 自己退出后不自动重启,也不重放调用。
/// </summary>
/// <param name="start">拉起并激活一个 worker 进程。</param>
/// <param name="heartbeatInterval">worker 心跳间隔;零或负值关闭心跳。</param>
/// <param name="lifetime">所属插件的停机令牌:插件停用时取消进行中的启动。</param>
internal sealed class PluginWorkers(Func<string, CancellationToken, Task<PluginProcessClient>> start,
    TimeSpan heartbeatInterval, CancellationToken lifetime) : IPluginWorkers, IAsyncDisposable
{
    /// <summary>每个插件同时运行的 worker 上限。</summary>
    internal const int MaxRunningWorkers = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<PluginProcessClient, byte> _clients = new();
    private bool _disposed;

    /// <summary>名下是否还有运行中的 worker(空闲回收据此判忙)。</summary>
    internal bool HasRunningWorkers => _clients.Keys.Any(static client => client.IsRunning);

    /// <summary>向该插件名下当前运行中的 worker 广播调用一个方法(如对外 MCP 会话主动断连)。</summary>
    internal async Task<bool> TryInvokeOnRunningWorkersAsync(string method, JsonElement payload,
        CancellationToken cancellationToken = default)
    {
        bool invoked = false;
        foreach (PluginProcessClient client in _clients.Keys.Where(static c => c.IsRunning))
        {
            try
            {
                await client.InvokeAsync(method, payload, cancellationToken).ConfigureAwait(false);
                invoked = true;
            }
            catch
            {
                // 单个 worker 不响应此方法时忽略。
            }
        }
        return invoked;
    }

    /// <inheritdoc />
    public async Task<IPluginWorkerClient> StartAsync(string entryType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryType);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (PluginProcessClient exited in _clients.Keys.Where(static client => !client.IsRunning))
            {
                _clients.TryRemove(exited, out _);
            }
            if (_clients.Count >= MaxRunningWorkers)
            {
                throw new InvalidOperationException($"A plugin can own at most {MaxRunningWorkers} running workers.");
            }
            PluginProcessClient client = await start(entryType, linked.Token).ConfigureAwait(false);
            _clients.TryAdd(client, 0);
            client.StartHeartbeat(heartbeatInterval);
            return new WorkerHandle(this, client);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>回收全部 worker(幂等;单个 worker 收尾失败不影响其余)。</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            await Task.WhenAll(_clients.Keys.Select(StopAsync)).ConfigureAwait(false);
            _clients.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>限时停用,失败或超时强杀;收尾异常只吞掉 —— 这里在插件停用与宿主退出的路径上。</summary>
    private static async Task StopAsync(PluginProcessClient client)
    {
        try
        {
            if (client.IsRunning)
            {
                await client.DeactivateAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch
        {
            // DeactivateAsync 失败也要走到下面的强制回收。
        }
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 回收尽力而为。
        }
    }

    /// <summary>交给插件的句柄:释放即停止对应 worker,不影响同一插件的其它 worker。</summary>
    private sealed class WorkerHandle(PluginWorkers owner, PluginProcessClient process) : IPluginWorkerClient
    {
        private int _disposed;

        public int ProcessId => process.ProcessId;

        public bool IsRunning => Volatile.Read(ref _disposed) == 0 && process.IsRunning;

        public Task<JsonElement> InvokeAsync(string method, JsonElement? payload = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return process.InvokeAsync(method, payload, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await StopAsync(process).ConfigureAwait(false);
                owner._clients.TryRemove(process, out _);
            }
        }
    }
}
