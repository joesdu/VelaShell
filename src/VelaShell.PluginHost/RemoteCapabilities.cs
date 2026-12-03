using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Commands;
using VelaShell.PluginSdk.Events;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.RemoteExec;
using VelaShell.PluginSdk.RemoteFs;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Sessions;

namespace VelaShell.PluginHost;

/// <summary>PluginHost 侧的日志:转发到宿主日志管道,同时落本进程 Trace 兜底。</summary>
internal sealed class RpcLogger(RpcConnection rpc, string pluginId) : IPluginLogger
{
    public void Write(PluginLogLevel level, string message, Exception? exception = null)
    {
        Trace.WriteLine(exception is null
            ? $"[Plugin:{pluginId}] [{level}] {message}"
            : $"[Plugin:{pluginId}] [{level}] {message} — {exception}");
        _ = rpc.NotifyAsync(PluginRpc.LogWrite, new LogNotification(level, message, exception?.ToString()));
    }
}

/// <summary>宿主信息:握手快照 + 事件驱动的语言/主题热更新。</summary>
internal sealed class RemoteHostInfo(HandshakeResponse hello) : IHostInfo
{
    public string AppVersion => hello.HostVersion;
    public int ApiLevel => hello.ApiLevel;
    public string Locale { get; internal set; } = hello.Locale;
    public string Theme { get; internal set; } = hello.Theme;
}

/// <summary>会话能力的 RPC 代理。</summary>
internal sealed class RpcSessions(RpcConnection rpc) : ISessionsApi
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 打开会话的超时。<b>不能用上面那 30 秒</b>:这一条中间夹着一个给用户看的确认框,
    /// 后面还有真正的建连(带跳板链时更慢)。按普通能力调用的档位给,结果是用户还没抬头
    /// 看见确认框,插件这边就已经把请求判死了 —— 而宿主那边的连接照开不误,
    /// 于是留下一条谁都不认领的会话。所以按"人要看一眼再点"来给。
    /// </summary>
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<SessionInfo[]>(PluginRpc.SessionsList, null, Timeout, cancellationToken)
               .ConfigureAwait(false) ?? [];

    public Task<SessionInfo?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<SessionInfo?>(PluginRpc.SessionsGet, new SessionRef(sessionId), Timeout, cancellationToken);

    public async Task<IReadOnlyList<SavedSessionInfo>> ListSavedAsync(CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<SavedSessionInfo[]>(PluginRpc.SessionsListSaved, null, Timeout, cancellationToken)
               .ConfigureAwait(false) ?? [];

    public async Task<SessionInfo> OpenAsync(string savedSessionId, SessionOpenOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // 宿主的拒绝(permission-denied)与连不上(session-open-failed)在应答里各有错误码,
        // RpcConnection 还原成对应异常抛出 —— 这里不需要也不应该把它们抹平。
        return await rpc.RequestAsync<SessionInfo>(PluginRpc.SessionsOpen,
                   new SessionOpenRequest(savedSessionId, options.Reason, options.ReuseConnected),
                   OpenTimeout, cancellationToken).ConfigureAwait(false)
               ?? throw new PluginSessionOpenException(savedSessionId, "The host returned no session.");
    }

    public Task CloseAsync(string sessionId, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.SessionsClose, new SessionRef(sessionId), Timeout, cancellationToken);
}

/// <summary>执行代理:新宿主使用操作 id 取消及有序输出,旧宿主普通流保留原有限死线。</summary>
internal sealed class RpcRemoteExec(RpcConnection rpc, bool supportsExecutionOperations = false,
    CancellationToken shutdown = default) : IRemoteExecApi
{
    private static readonly TimeSpan LegacyStreamTimeout = TimeSpan.FromHours(2);
    private readonly ConcurrentDictionary<string, ExecutionEventReceiver<ExecOutput>> _outputSinks = new();
    private readonly ConcurrentDictionary<string, ExecutionEventReceiver<SudoExecEvent>> _sudoSinks = new();

    /// <summary>宿主输出通知入口。</summary>
    internal void OnOutput(ExecOutputNotification notification)
    {
        if (_outputSinks.TryGetValue(notification.OutputToken, out ExecutionEventReceiver<ExecOutput>? sink))
        {
            sink.Report(notification.Sequence,
                new(notification.IsStandardError ? ExecStream.StandardError : ExecStream.StandardOutput, notification.Line));
        }
    }

    public async Task<ExecResult> RunAsync(string sessionId, string command, ExecOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan execTimeout = options?.Timeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(30);
        return await rpc.RequestAsync<ExecResult>(PluginRpc.ExecRun,
                   new ExecRunRequest(sessionId, command, execTimeout.TotalSeconds),
                   execTimeout + TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false)
               ?? new("");
    }

    public async Task<ExecStreamResult> StreamAsync(string sessionId, string command, ExecStreamOptions? options,
        IProgress<ExecOutput> output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
        lifetime.Token.ThrowIfCancellationRequested();
        TimeSpan? deadline = options?.Timeout;
        if (!supportsExecutionOperations) { deadline ??= LegacyStreamTimeout; }
        string id = Guid.NewGuid().ToString("N");
        var receiver = new ExecutionEventReceiver<ExecOutput>(output, () => Cancel(id), supportsExecutionOperations);
        _outputSinks[id] = receiver;
        using CancellationTokenRegistration registration = lifetime.Token.Register(() => Cancel(id));
        try
        {
            ExecStreamResult result = await AwaitRequestAsync(rpc.RequestAsync<ExecStreamResult>(PluginRpc.ExecStream,
                new ExecStreamRequest(sessionId, command, id, deadline?.TotalSeconds ?? 0,
                    options?.IncludeStandardError ?? true)
                { OperationId = supportsExecutionOperations ? id : null },
                deadline is { } timeout ? timeout + TimeSpan.FromSeconds(15) : Timeout.InfiniteTimeSpan,
                // 旧宿主收不到取消:还没发出去的请求就别再发了,免得留下一条谁都停不了的命令。
                supportsExecutionOperations ? CancellationToken.None : lifetime.Token), lifetime.Token).ConfigureAwait(false)
                ?? throw new IOException("Host returned no execution result.");
            if (supportsExecutionOperations) { receiver.ValidateOutputCount(result.Lines); }
            return result;
        }
        catch
        {
            Cancel(id);
            throw;
        }
        finally
        {
            _outputSinks.TryRemove(id, out _);
            receiver.ThrowIfFailed();
        }
    }

    internal void OnSudoEvent(ExecSudoEventNotification notification)
    {
        if (_sudoSinks.TryGetValue(notification.OperationId, out ExecutionEventReceiver<SudoExecEvent>? receiver))
        {
            receiver.Report(notification.Sequence, notification.Event);
        }
    }

    public async Task<SudoExecResult> StreamSudoAsync(string sessionId, string command, SudoExecOptions? options,
        IProgress<SudoExecEvent> progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!supportsExecutionOperations)
        {
            throw new NotSupportedException("The connected host does not support sudo execution operations.");
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
        lifetime.Token.ThrowIfCancellationRequested();
        string id = Guid.NewGuid().ToString("N");
        var receiver = new ExecutionEventReceiver<SudoExecEvent>(progress, () => Cancel(id),
            isOutput: value => value.Kind is SudoExecEventKind.Output);
        _sudoSinks[id] = receiver;
        using CancellationTokenRegistration registration = lifetime.Token.Register(() => Cancel(id));
        try
        {
            SudoExecResult result = await AwaitRequestAsync(rpc.RequestAsync<SudoExecResult>(PluginRpc.ExecSudoStream,
                new ExecSudoStreamRequest(sessionId, command, id, options?.Timeout?.TotalSeconds ?? 0),
                options?.Timeout is { } timeout ? timeout + TimeSpan.FromSeconds(15) : Timeout.InfiniteTimeSpan,
                CancellationToken.None), lifetime.Token).ConfigureAwait(false)
                ?? new(SudoExecOutcome.Unknown);
            receiver.ValidateOutputCount(result.OutputChunks);
            // 即使对端遗漏/损坏退出码,也不能把默认值当退出成功。
            return result.Outcome is SudoExecOutcome.Exited && result.ExitCode is null
                ? new(SudoExecOutcome.Unknown, OutputChunks: result.OutputChunks)
                : result;
        }
        catch
        {
            Cancel(id);
            throw;
        }
        finally
        {
            _sudoSinks.TryRemove(id, out _);
            receiver.ThrowIfFailed();
        }
    }

    /// <summary>
    /// 带操作 id 的请求帧不随调用方取消,取消只停止等待。否则请求在写闸前排队时被取消就根本没发出去,
    /// 取消通知却照发 —— 宿主把这个永远等不到请求的 id 记进早到取消,攒满上限即停用本插件的全部执行。
    /// 请求总会发出,随后的取消要么先于登记到达(登记时立即取消),要么取消一条已登记的操作 —— 两种都有着落。
    /// </summary>
    private static async Task<T?> AwaitRequestAsync<T>(Task<T?> request, CancellationToken cancellationToken)
    {
        try
        {
            return await request.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 不再等的请求仍会收到宿主应答(通常是取消错误):观察掉,不留未观察异常。
            _ = request.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private void Cancel(string operationId)
    {
        if (supportsExecutionOperations)
        {
            _ = SendCancellationAsync(operationId);
        }
    }

    private async Task SendCancellationAsync(string operationId)
    {
        try { await rpc.NotifyAsync(PluginRpc.ExecCancel, new ExecCancelNotification(operationId)).ConfigureAwait(false); }
        catch { /* 连接断开时宿主按连接生命周期取消;这里不产生未观察异常。 */ }
    }
}

/// <summary>远程文件能力的 RPC 代理。传输走同机文件路径,进度经通知回流。</summary>
internal sealed class RpcRemoteFs(RpcConnection rpc, bool supportsTransferOperations = false, bool supportsDownloadOperations = false,
    bool supportsTransferWithdraw = false) : IRemoteFsApi
{
    public bool SupportsTransferOperations => supportsTransferOperations;
    public bool SupportsDownloadOperations => supportsDownloadOperations;

    /// <summary>握手宣告了 <see cref="HandshakeResponse.SupportsTransferWithdraw" /> 才支持;缺席即旧宿主。</summary>
    public bool SupportsTransferWithdraw => supportsTransferWithdraw;

    private async Task<RemoteTransferSnapshot> TransferRequestAsync(string method, object request, CancellationToken ct, bool requiresDownload = false)
    {
        bool supported = method is PluginRpc.FsTransferGet or PluginRpc.FsTransferWait or PluginRpc.FsTransferCancel
            ? SupportsTransferOperations || SupportsDownloadOperations
            : requiresDownload ? SupportsDownloadOperations : SupportsTransferOperations;
        if (!supported) throw new NotSupportedException("This host does not implement the requested transfer operation.");
        return await SendTransferRequestAsync<RemoteTransferSnapshot>(method, request, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Host did not return a transfer snapshot.");
    }

    private async Task<T?> SendTransferRequestAsync<T>(string method, object request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 短请求帧不随等待者取消,避免取消写半帧;回执等待可取消,后台请求有固定超时并观察异常。
        Task<T?> pending = rpc.RequestAsync<T>(method, request, TimeSpan.FromSeconds(45), CancellationToken.None);
        try
        {
            return await pending.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = pending.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// 条件撤回经 <see cref="PluginRpc.FsTransferWithdraw" /> 交给宿主,判定与撤下在宿主那边同一步完成。
    /// 握手没宣告的宿主上在本进程直接抛不支持、一个请求都不发 —— 不改发无条件的 <see cref="PluginRpc.FsTransferCancel" />。
    /// 令牌只取消本次等待;宿主已经登记的撤回不回滚,回执丢了就原样再调一次(同一代次的结论不变)。
    /// </summary>
    public async Task<RemoteTransferWithdrawResult> WithdrawPendingTransferAsync(string transferId, long expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsTransferWithdraw) throw new NotSupportedException("This host does not implement conditional transfer withdrawal.");
        return await SendTransferRequestAsync<RemoteTransferWithdrawResult>(PluginRpc.FsTransferWithdraw,
                new FsTransferWithdrawRequest(transferId, expectedGeneration), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Host did not return a transfer withdrawal result.");
    }

    public Task<RemoteTransferSnapshot> StartUploadAsync(string sessionId, string localPath, string remotePath,
        RemoteUploadOptions options, CancellationToken cancellationToken = default)
        => TransferRequestAsync(PluginRpc.FsTransferStartUpload, new FsTransferStartUploadRequest(sessionId, localPath, remotePath, options), cancellationToken);

    public Task<RemoteTransferSnapshot> StartDownloadAsync(string sessionId, string remotePath, string localPath,
        RemoteDownloadOptions options, CancellationToken cancellationToken = default)
        => TransferRequestAsync(PluginRpc.FsTransferStartDownload,
            new FsTransferStartDownloadRequest(sessionId, remotePath, localPath, options), cancellationToken, requiresDownload: true);

    public Task<RemoteTransferSnapshot> GetTransferAsync(string transferId, CancellationToken cancellationToken = default)
        => TransferRequestAsync(PluginRpc.FsTransferGet, new FsTransferRef(transferId), cancellationToken);

    public Task<RemoteTransferSnapshot> WaitTransferAsync(string transferId, long afterSequence, TimeSpan waitTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        if (waitTimeout < TimeSpan.Zero || waitTimeout > TimeSpan.FromSeconds(IRemoteFsApi.MaxTransferWaitSeconds))
            throw new ArgumentOutOfRangeException(nameof(waitTimeout));
        return TransferRequestAsync(PluginRpc.FsTransferWait, new FsTransferWaitRequest(transferId, afterSequence, waitTimeout.TotalSeconds), cancellationToken);
    }

    public Task<RemoteTransferSnapshot> CancelTransferAsync(string transferId, long expectedGeneration, CancellationToken cancellationToken = default)
        => TransferRequestAsync(PluginRpc.FsTransferCancel, new FsTransferCancelRequest(transferId, expectedGeneration), cancellationToken);

    public Task<RemoteTransferSnapshot> ResumeTransferAsync(string transferId, RemoteTransferResumeOptions options, CancellationToken cancellationToken = default)
        => TransferRequestAsync(PluginRpc.FsTransferResume, new FsTransferResumeRequest(transferId, options), cancellationToken);

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Transfer = TimeSpan.FromHours(2);

    /// <summary>在途传输的进度接收器(progressToken → 回调)。</summary>
    internal ConcurrentDictionary<string, IProgress<RemoteTransferProgress>> ProgressSinks { get; } = new();

    /// <summary>宿主进度通知入口。</summary>
    internal void OnProgress(FsProgressNotification notification)
    {
        if (ProgressSinks.TryGetValue(notification.ProgressToken, out IProgress<RemoteTransferProgress>? sink))
        {
            sink.Report(new(notification.TransferredBytes, notification.TotalBytes));
        }
    }

    public async Task<IReadOnlyList<RemoteFileEntry>> ListDirectoryAsync(string sessionId, string path,
        CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<RemoteFileEntry[]>(PluginRpc.FsList, new FsPathRequest(sessionId, path), Short, cancellationToken)
               .ConfigureAwait(false) ?? [];

    public Task<RemoteFileEntry?> StatAsync(string sessionId, string path, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<RemoteFileEntry?>(PluginRpc.FsStat, new FsPathRequest(sessionId, path), Short, cancellationToken);

    public async Task<bool> ExistsAsync(string sessionId, string path, CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<bool>(PluginRpc.FsExists, new FsPathRequest(sessionId, path), Short, cancellationToken)
            .ConfigureAwait(false);

    public async Task<string> GetWorkingDirectoryAsync(string sessionId, CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<string>(PluginRpc.FsWorkingDirectory, new SessionRef(sessionId), Short, cancellationToken)
               .ConfigureAwait(false) ?? "/";

    public Task DownloadFileAsync(string sessionId, string remotePath, string localPath,
        IProgress<RemoteTransferProgress>? progress = null, CancellationToken cancellationToken = default)
        => TransferAsync(PluginRpc.FsDownload, sessionId, remotePath, localPath, progress, cancellationToken);

    public Task UploadFileAsync(string sessionId, string localPath, string remotePath,
        IProgress<RemoteTransferProgress>? progress = null, CancellationToken cancellationToken = default)
        => TransferAsync(PluginRpc.FsUpload, sessionId, remotePath, localPath, progress, cancellationToken);

    private async Task TransferAsync(string method, string sessionId, string remotePath, string localPath,
        IProgress<RemoteTransferProgress>? progress, CancellationToken cancellationToken)
    {
        string? token = null;
        if (progress is not null)
        {
            token = Guid.NewGuid().ToString("N");
            ProgressSinks[token] = progress;
        }
        try
        {
            await rpc.RequestAsync<object>(method, new FsTransferRequest(sessionId, remotePath, localPath, token),
                Transfer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (token is not null)
            {
                ProgressSinks.TryRemove(token, out _);
            }
        }
    }

    public async Task<Stream> OpenReadAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default)
    {
        FsOpenReadResponse response = await rpc.RequestAsync<FsOpenReadResponse>(PluginRpc.FsOpenRead,
                                          new FsPathRequest(sessionId, remotePath), Short, cancellationToken).ConfigureAwait(false)
                                      ?? throw new InvalidOperationException("Host did not return a stream id.");
        return new RemoteReadStream(rpc, response.StreamId, response.Length);
    }

    public async Task<byte[]> ReadAllBytesAsync(string sessionId, string remotePath, int maxBytes = 16 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        string base64 = await rpc.RequestAsync<string>(PluginRpc.FsReadAll,
                            new FsReadAllRequest(sessionId, remotePath, maxBytes),
                            TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false) ?? "";
        return Convert.FromBase64String(base64);
    }

    public Task WriteAllBytesAsync(string sessionId, string remotePath, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.FsWriteAll,
            new FsWriteAllRequest(sessionId, remotePath, Convert.ToBase64String(content.Span)),
            TimeSpan.FromMinutes(10), cancellationToken);

    public Task DeleteAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.FsDelete, new FsPathRequest(sessionId, remotePath), Transfer, cancellationToken);

    public Task CreateDirectoryAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.FsCreateDirectory, new FsPathRequest(sessionId, remotePath), Short, cancellationToken);

    public Task EnsureDirectoryAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.FsEnsureDirectory, new FsPathRequest(sessionId, remotePath), Short, cancellationToken);

    public Task RenameAsync(string sessionId, string oldPath, string newPath, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.FsRename, new FsRenameRequest(sessionId, oldPath, newPath), Short, cancellationToken);
}

/// <summary>命令能力的 RPC 代理:注册表在宿主,命令体留在本进程,触发经通知回流。</summary>
internal sealed class RpcCommands(RpcConnection rpc, IPluginLogger log) : ICommandsApi
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task>> _callbacks = new();

    public IDisposable Register(PluginCommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _callbacks[command.Id] = command.ExecuteAsync;
        try
        {
            rpc.RequestAsync<object>(PluginRpc.CommandsRegister,
                new CommandRegistration(command.Id, command.Title, command.Category), Timeout).GetAwaiter().GetResult();
        }
        catch
        {
            _callbacks.TryRemove(command.Id, out _);
            throw;
        }
        return new Registration(this, command.Id);
    }

    public bool TryExecute(string commandId)
    {
        try
        {
            return rpc.RequestAsync<bool>(PluginRpc.CommandsTryExecute, new CommandRef(commandId), Timeout)
                      .GetAwaiter().GetResult();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>宿主的命令触发通知入口。</summary>
    internal void OnExecute(string commandId)
    {
        if (!_callbacks.TryGetValue(commandId, out Func<CancellationToken, Task>? callback))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await callback(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.Error($"Command '{commandId}' threw.", ex);
            }
        });
    }

    private void Unregister(string commandId)
    {
        if (_callbacks.TryRemove(commandId, out _))
        {
            _ = rpc.NotifyAsync(PluginRpc.CommandsUnregister, new CommandRef(commandId));
        }
    }

    private sealed class Registration(RpcCommands owner, string id) : IDisposable
    {
        public void Dispose() => owner.Unregister(id);
    }
}

/// <summary>宿主事件的接收枢纽:通知 → 本地事件,逐处理器守卫。</summary>
internal sealed class RemoteEventHub(IPluginLogger log) : IHostEvents
{
    public event Action<SessionInfo>? SessionConnected;
    public event Action<SessionInfo>? SessionDisconnected;
    public event Action<string>? ThemeChanged;
    public event Action<string>? LocaleChanged;

    /// <summary>宿主事件通知入口(已在线程池上)。</summary>
    internal void OnHostEvent(HostEventNotification notification)
    {
        switch (notification.Kind)
        {
            case "sessionConnected" when notification.Session is { } connected:
                Forward(SessionConnected, connected);
                break;
            case "sessionDisconnected" when notification.Session is { } disconnected:
                Forward(SessionDisconnected, disconnected);
                break;
            case "themeChanged" when notification.Value is { } theme:
                Forward(ThemeChanged, theme);
                break;
            case "localeChanged" when notification.Value is { } locale:
                Forward(LocaleChanged, locale);
                break;
        }
    }

    private void Forward<T>(Action<T>? handlers, T payload)
    {
        if (handlers is null)
        {
            return;
        }
        foreach (Action<T> handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try
            {
                handler(payload);
            }
            catch (Exception ex)
            {
                log.Error("Event handler threw.", ex);
            }
        }
    }
}

/// <summary>机密能力的 RPC 代理:机密只存宿主侧,值仅在本机管道上瞬时传输。</summary>
internal sealed class RpcSecrets(RpcConnection rpc) : PluginSdk.Secrets.ISecretsApi
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public Task<string?> GetAsync(string name, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<string?>(PluginRpc.SecretsGet, new SecretRef(name), Timeout, cancellationToken);

    public Task SetAsync(string name, string value, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.SecretsSet, new SecretSetRequest(name, value), Timeout, cancellationToken);

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<bool>(PluginRpc.SecretsDelete, new SecretRef(name), Timeout, cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>剪贴板能力的 RPC 代理:经宿主主窗口执行,与进程内语义一致。</summary>
internal sealed class RpcClipboard(RpcConnection rpc) : PluginSdk.Clipboard.IClipboardApi
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
        => rpc.RequestAsync<string?>(PluginRpc.ClipboardGetText, null, Timeout, cancellationToken);

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.ClipboardSetText, new ClipboardSetRequest(text), Timeout, cancellationToken);
}

/// <summary>
/// KV 存储的 RPC 代理:数据落宿主 SonnetDB(按插件 id 命名空间隔离,卸载整体清除),
/// 隔离进程不落本地文件。
/// </summary>
internal sealed class RpcStorage(RpcConnection rpc) : PluginSdk.Storage.IPluginStorage
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        JsonElement? value = await rpc.RequestAsync<JsonElement?>(
            PluginRpc.StorageGet, new StorageKeyRef(key), Timeout, cancellationToken).ConfigureAwait(false);
        return value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } element
            ? element.Deserialize<T>()
            : default;
    }

    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return rpc.RequestAsync<object>(PluginRpc.StorageSet,
            new StorageSetRequest(key, JsonSerializer.SerializeToElement(value)), Timeout, cancellationToken);
    }

    public async Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return await rpc.RequestAsync<bool>(PluginRpc.StorageRemove, new StorageKeyRef(key), Timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetKeysAsync(CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<string[]>(PluginRpc.StorageKeys, null, Timeout, cancellationToken)
               .ConfigureAwait(false) ?? [];
}

/// <summary>
/// 时序能力的 RPC 代理:句柄按 measurement 短名寻址(宿主侧记住已打开的实例),
/// 数据落宿主 SonnetDB,隔离进程不落本地文件。
/// </summary>
internal sealed class RpcTimeSeries(RpcConnection rpc) : PluginSdk.TimeSeries.ITimeSeriesApi
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task<PluginSdk.TimeSeries.ITimeSeries> OpenAsync(
        PluginSdk.TimeSeries.TimeSeriesDefinition definition, CancellationToken cancellationToken = default)
    {
        PluginSdk.TimeSeries.TimeSeriesValidation.RequireDefinition(definition);
        TimeSeriesNameRef? response = await rpc.RequestAsync<TimeSeriesNameRef>(PluginRpc.TimeSeriesOpen,
            new TimeSeriesOpenRequest(definition), Timeout, cancellationToken).ConfigureAwait(false);
        return new RpcSeries(rpc, response?.Name ?? definition.Name);
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<string[]>(PluginRpc.TimeSeriesList, null, Timeout, cancellationToken)
               .ConfigureAwait(false) ?? [];

    public async Task<bool> DropAsync(string name, CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<bool>(PluginRpc.TimeSeriesDrop, new TimeSeriesNameRef(name), Timeout, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>单个 measurement 的 RPC 句柄。</summary>
    private sealed class RpcSeries(RpcConnection rpc, string name) : PluginSdk.TimeSeries.ITimeSeries
    {
        public string Name => name;

        public Task WriteAsync(PluginSdk.TimeSeries.TimeSeriesPoint point, CancellationToken cancellationToken = default)
            => WriteManyAsync([point], cancellationToken);

        public Task WriteManyAsync(IEnumerable<PluginSdk.TimeSeries.TimeSeriesPoint> points,
            CancellationToken cancellationToken = default)
            => rpc.RequestAsync<object>(PluginRpc.TimeSeriesWrite,
                new TimeSeriesWriteRequest(name, [.. points]), Timeout, cancellationToken);

        public async Task<IReadOnlyList<PluginSdk.TimeSeries.TimeSeriesPoint>> QueryAsync(
            PluginSdk.TimeSeries.TimeSeriesQuery query, CancellationToken cancellationToken = default)
            => await rpc.RequestAsync<PluginSdk.TimeSeries.TimeSeriesPoint[]>(PluginRpc.TimeSeriesQuery,
                   new TimeSeriesQueryRequest(name, query), Timeout, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<long> CountAsync(string field, PluginSdk.TimeSeries.TimeSeriesQuery query,
            CancellationToken cancellationToken = default)
            => await rpc.RequestAsync<long>(PluginRpc.TimeSeriesCount,
                new TimeSeriesCountRequest(name, field, query), Timeout, cancellationToken).ConfigureAwait(false);

        public async Task<IReadOnlyList<string>> DistinctTagValuesAsync(string tag, CancellationToken cancellationToken = default)
            => await rpc.RequestAsync<string[]>(PluginRpc.TimeSeriesDistinct,
                   new TimeSeriesDistinctRequest(name, tag), Timeout, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<int> DeleteAsync(IReadOnlyDictionary<string, string>? tags = null,
            CancellationToken cancellationToken = default)
            => await rpc.RequestAsync<int>(PluginRpc.TimeSeriesDelete,
                new TimeSeriesDeleteRequest(name, tags?.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal)),
                Timeout, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// 隔离模式的远端文件只读流:经 RPC 顺序分块拉取(不支持 Seek),
/// 读尽或释放时通知宿主关闭底层 SFTP 流。
/// </summary>
internal sealed class RemoteReadStream(RpcConnection rpc, string streamId, long length) : Stream
{
    private static readonly TimeSpan ChunkTimeout = TimeSpan.FromMinutes(2);
    private const int ChunkSize = 256 * 1024;

    private byte[] _buffer = [];
    private int _bufferOffset;
    private long _position;
    private bool _eof;
    private bool _disposed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length >= 0 ? length : throw new NotSupportedException("Stream length is unknown.");
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bufferOffset >= _buffer.Length && !_eof)
        {
            FsStreamReadResponse? chunk = await rpc.RequestAsync<FsStreamReadResponse>(PluginRpc.FsStreamRead,
                new FsStreamReadRequest(streamId, ChunkSize), ChunkTimeout, cancellationToken).ConfigureAwait(false);
            _buffer = chunk is null ? [] : Convert.FromBase64String(chunk.DataBase64);
            _bufferOffset = 0;
            _eof = chunk?.Eof ?? true;
        }
        int available = _buffer.Length - _bufferOffset;
        if (available <= 0)
        {
            return 0;
        }
        int count = Math.Min(available, destination.Length);
        _buffer.AsSpan(_bufferOffset, count).CopyTo(destination.Span);
        _bufferOffset += count;
        _position += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (!_eof)
            {
                // 提前弃读:通知宿主释放底层流(读尽的流宿主已自动释放)。
                _ = rpc.NotifyAsync(PluginRpc.FsStreamClose, new FsStreamRef(streamId));
            }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// 终端能力的 RPC 代理:读取/搜索/回写全部路由到宿主(授权对话框在宿主弹)。
/// 命令块动作与命令同一个形状:登记表在宿主,回调留在本进程,用户点了之后经
/// <see cref="PluginRpc.TerminalBlockActionInvoke" /> 通知回流(<see cref="OnBlockAction" />)。
/// </summary>
internal sealed class RpcTerminal(RpcConnection rpc, IPluginLogger log, bool supportsCommandBlockActions = false)
    : PluginSdk.Terminal.ITerminalApi
{
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, BlockActionRegistration> _blockActions = new(StringComparer.Ordinal);

    /// <summary>宿主握手宣告了(<see cref="HandshakeResponse.SupportsCommandBlockActions" />)才支持。</summary>
    public bool SupportsCommandBlockActions => supportsCommandBlockActions;

    public IDisposable RegisterCommandBlockAction(PluginSdk.Terminal.CommandBlockActionDescriptor action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!supportsCommandBlockActions)
        {
            // 旧宿主不认这条请求:不发,在本进程里直接说不支持。
            throw new NotSupportedException("Command block actions are not supported by this host.");
        }
        var registration = new BlockActionRegistration(this, action);
        _blockActions.TryGetValue(action.Id, out BlockActionRegistration? previous);
        _blockActions[action.Id] = registration;
        try
        {
            rpc.RequestAsync<object>(PluginRpc.TerminalBlockActionRegister,
                new CommandBlockActionRegistration(action.Id, action.Title, action.FailedTitle), RegisterTimeout)
               .GetAwaiter().GetResult();
        }
        catch
        {
            // 宿主拒了(id 不归本插件、文字为空……):本地也不留,原先那份(若有)放回去。
            if (previous is null)
            {
                _blockActions.TryRemove(new(action.Id, registration));
            }
            else
            {
                _blockActions.TryUpdate(action.Id, previous, registration);
            }
            throw;
        }
        return registration;
    }

    /// <summary>宿主的命令块动作通知入口:交给登记时的回调(后台线程,异常记日志)。</summary>
    internal void OnBlockAction(TerminalCommandBlockInvocation invocation)
    {
        if (!_blockActions.TryGetValue(invocation.ActionId, out BlockActionRegistration? registration))
        {
            return;
        }
        PluginSdk.Terminal.TerminalCommandBlock block = invocation.ToBlock();
        _ = Task.Run(async () =>
        {
            try
            {
                await registration.Action.ExecuteAsync(block, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.Error($"Command block action '{invocation.ActionId}' threw.", ex);
            }
        });
    }

    private void Unregister(BlockActionRegistration registration)
    {
        // 只撤自己这一份:被同 id 的新登记替换之后,旧句柄释放什么都不动。
        if (_blockActions.TryRemove(new(registration.Action.Id, registration)))
        {
            _ = rpc.NotifyAsync(PluginRpc.TerminalBlockActionUnregister, new CommandRef(registration.Action.Id));
        }
    }

    private sealed class BlockActionRegistration(RpcTerminal owner, PluginSdk.Terminal.CommandBlockActionDescriptor action) : IDisposable
    {
        public PluginSdk.Terminal.CommandBlockActionDescriptor Action { get; } = action;

        public void Dispose() => owner.Unregister(this);
    }

    // 回写可能等用户在对话框上做选择,给足时间。
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(5);

    public async Task<string> GetOutputAsync(string sessionId, int maxLines = 1000, CancellationToken cancellationToken = default)
        => await rpc.RequestAsync<string>(PluginRpc.TerminalGetOutput,
               new TerminalGetOutputRequest(sessionId, maxLines), ReadTimeout, cancellationToken).ConfigureAwait(false) ?? "";

    public async Task<IReadOnlyList<PluginSdk.Terminal.TerminalMatch>> SearchOutputAsync(string sessionId,
        string pattern, bool isRegex = false, int maxMatches = 100, CancellationToken cancellationToken = default)
    {
        TerminalMatchDto[] hits = await rpc.RequestAsync<TerminalMatchDto[]>(PluginRpc.TerminalSearch,
            new TerminalSearchRequest(sessionId, pattern, isRegex, maxMatches), ReadTimeout, cancellationToken)
            .ConfigureAwait(false) ?? [];
        return [.. hits.Select(h => new PluginSdk.Terminal.TerminalMatch(h.Line, h.Text))];
    }

    public Task WriteAsync(string sessionId, string input, CancellationToken cancellationToken = default)
        => rpc.RequestAsync<object>(PluginRpc.TerminalWrite,
            new TerminalWriteRequest(sessionId, input), WriteTimeout, cancellationToken);
}
