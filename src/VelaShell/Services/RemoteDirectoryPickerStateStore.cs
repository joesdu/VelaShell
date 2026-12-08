using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;

namespace VelaShell.Services;

internal sealed class RemoteCopyDirectory
{
    public string Path { get; set; } = string.Empty;
}

/// <summary>复制目标的本机记忆。按已保存连接隔离;临时连接仅按会话在内存中记忆。</summary>
internal sealed class RemoteDirectoryPickerStateStore(IAppDataStore? store)
{
    private static readonly ILogger Log = AppLog.For("FileBrowser");
    private const string Collection = "remoteCopyDirectories";
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, string> _profiles = [];
    private readonly Dictionary<Guid, string> _sessions = [];
    private Task _pending = Task.CompletedTask;

    public Task<string?> LoadAsync(Guid? profileId, Guid sessionId, CancellationToken ct = default) => Enqueue(async () =>
    {
        ct.ThrowIfCancellationRequested();
        if (profileId is not { } id)
        {
            return _sessions.GetValueOrDefault(sessionId);
        }
        if (_profiles.TryGetValue(id, out string? cached)) { return cached; }
        try
        {
            if (store is not null)
            {
                RemoteCopyDirectory? saved = await store.GetAsync<RemoteCopyDirectory>(Collection, id.ToString("N"), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(saved?.Path))
                {
                    _profiles[id] = saved.Path;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.LogWarning(ex, "Read copy directory for {ProfileId} failed", id);
        }
        return _profiles.GetValueOrDefault(id);
    });

    public Task<bool> SaveAsync(Guid? profileId, Guid sessionId, string path, CancellationToken ct = default) => Enqueue(async () =>
    {
        ct.ThrowIfCancellationRequested();
        if (profileId is not { } id)
        {
            _sessions[sessionId] = path;
            return true;
        }
        _profiles[id] = path;
        try
        {
            if (store is not null)
            {
                await store.UpsertAsync(Collection, id.ToString("N"), new RemoteCopyDirectory { Path = path }, ct).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.LogWarning(ex, "Save copy directory for {ProfileId} failed", id);
            return false;
        }
    });

    public Task ForgetSessionAsync(Guid sessionId) => Enqueue(() => Task.FromResult(_sessions.Remove(sessionId)));

    private Task<T> Enqueue<T>(Func<Task<T>> operation)
    {
        lock (_sync)
        {
            Task<T> next = RunAfterAsync(_pending, operation);
            _pending = next;
            return next;
        }
    }

    private static async Task<T> RunAfterAsync<T>(Task previous, Func<Task<T>> operation)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return await operation().ConfigureAwait(false);
    }
}
