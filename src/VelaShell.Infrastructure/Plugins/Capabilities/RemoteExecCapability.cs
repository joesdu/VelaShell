using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.RemoteExec;

namespace VelaShell.Infrastructure.Plugins.Capabilities;

/// <summary>
/// <see cref="IRemoteExecApi" /> 的桥接实现:复用宿主既有连接,经独立 exec 通道执行
/// (<see cref="ISshClientWrapper.RunCommandDetailedAsync" />),不进用户终端、不碰输入串行化队列,
/// 并向宿主 <see cref="RemoteExecActivityService" /> 实时上报命令进度、输出流与退出状态。
/// <para>
/// 实例是**按插件/worker**创建的(见 <c>PluginContext</c>),因此
/// <see cref="IRemoteExecApi.MaxConcurrentStreams" /> 这个并发上限天然就是按上下文计的。
/// </para>
/// </summary>
internal sealed class RemoteExecCapability(
    ISshConnectionService connections,
    string sourcePluginId = "",
    ISudoPrompt? sudoPrompt = null,
    CancellationToken shutdown = default,
    bool isWorker = false,
    RemoteExecActivityService? activity = null,
    McpServerRuntimeTracker? mcpTracker = null) : IRemoteExecApi
{
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    /// <summary>当前在飞的流式执行条数(每实例)。</summary>
    private int _activeStreams;

    internal int ActiveStreams => Volatile.Read(ref _activeStreams);

    public async Task<ExecResult> RunAsync(string sessionId, string command, ExecOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        (Guid parsedId, ISshClientWrapper client, string endpoint) = ResolveWithEndpoint(sessionId);
        TimeSpan timeout = options?.Timeout is { } t && t > TimeSpan.Zero && t <= MaxTimeout ? t : TimeSpan.FromSeconds(30);
        using RemoteExecActivityService.ActiveJobScope? job = BeginTrackedJob(
            parsedId, sessionId, endpoint, command, isElevated: false, RemoteExecJobStatus.Running, cancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job?.Token ?? cancellationToken, shutdown);
        cts.CancelAfter(timeout);
        try
        {
            RemoteCommandResult result = await client.RunCommandDetailedAsync(command, cts.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(result.StandardOutput))
            {
                job?.Append("stdout", result.StandardOutput);
            }
            if (!string.IsNullOrEmpty(result.StandardError))
            {
                job?.Append("stderr", result.StandardError);
            }
            job?.Complete(
                result.ExitCode == 0 ? RemoteExecJobStatus.Succeeded : RemoteExecJobStatus.Failed,
                result.ExitCode);
            return new(result.StandardOutput)
            {
                Error = result.StandardError,
                ExitCode = result.ExitCode
            };
        }
        catch (OperationCanceledException) when (job is { IsUserCancelled: true })
        {
            job.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            job?.Complete(RemoteExecJobStatus.TimedOut);
            throw new TimeoutException($"Remote command timed out after {timeout.TotalSeconds:0}s: {command}");
        }
        catch (OperationCanceledException)
        {
            job?.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            job?.Append("stderr", ex.Message);
            job?.Complete(RemoteExecJobStatus.Failed);
            throw;
        }
    }

    public async Task<ExecStreamResult> StreamAsync(string sessionId, string command, ExecStreamOptions? options,
        IProgress<ExecOutput> output, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(output);
        (Guid parsedId, ISshClientWrapper client, string endpoint) = ResolveWithEndpoint(sessionId);
        // 先占坑再干活:流是不限时的,每条占一个 SSH 通道。忘了取消的插件不该有能力
        // 把对端的 MaxSessions 耗光 —— 那时坏掉的是用户的连接,不只是这个插件。
        if (Interlocked.Increment(ref _activeStreams) > IRemoteExecApi.MaxConcurrentStreams)
        {
            Interlocked.Decrement(ref _activeStreams);
            throw new InvalidOperationException(
                $"This plugin already has {IRemoteExecApi.MaxConcurrentStreams} streaming commands in flight; cancel one before starting another.");
        }
        bool includeStandardError = options?.IncludeStandardError ?? true;
        using RemoteExecActivityService.ActiveJobScope? job = BeginTrackedJob(
            parsedId, sessionId, endpoint, command, isElevated: false, RemoteExecJobStatus.Running, cancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job?.Token ?? cancellationToken, shutdown);
        if (options?.Timeout is { } timeout && timeout > TimeSpan.Zero)
        {
            cts.CancelAfter(timeout);
        }
        try
        {
            RemoteCommandStreamResult result = await client.StreamCommandAsync(
                command,
                includeStandardError,
                (isError, line) =>
                {
                    job?.Append(isError ? "stderr" : "stdout", line);
                    return Deliver(output, new(isError ? ExecStream.StandardError : ExecStream.StandardOutput, line), cts.Token);
                },
                cts.Token).ConfigureAwait(false);
            job?.Complete(
                result.ExitCode == 0 ? RemoteExecJobStatus.Succeeded : RemoteExecJobStatus.Failed,
                result.ExitCode);
            return new(result.ExitCode, result.Lines);
        }
        catch (OperationCanceledException) when (job is { IsUserCancelled: true })
        {
            job.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            job?.Complete(RemoteExecJobStatus.TimedOut);
            throw new TimeoutException($"Streaming remote command timed out: {command}");
        }
        catch (OperationCanceledException)
        {
            job?.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            job?.Append("stderr", ex.Message);
            job?.Complete(RemoteExecJobStatus.Failed);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _activeStreams);
        }
    }

    public async Task<SudoExecResult> StreamSudoAsync(string sessionId, string command, SudoExecOptions? options,
        IProgress<SudoExecEvent> progress, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(progress);
        (Guid parsedId, ISshClientWrapper client, string endpoint) = ResolveWithEndpoint(sessionId);
        if (sudoPrompt is null || string.IsNullOrWhiteSpace(sourcePluginId))
        {
            return new(SudoExecOutcome.NotSupported);
        }
        if (Interlocked.Increment(ref _activeStreams) > IRemoteExecApi.MaxConcurrentStreams)
        {
            Interlocked.Decrement(ref _activeStreams);
            throw new InvalidOperationException("This plugin has reached its streaming command limit.");
        }
        using RemoteExecActivityService.ActiveJobScope? job = BeginTrackedJob(
            parsedId, sessionId, endpoint, command, isElevated: true, RemoteExecJobStatus.AwaitingApproval, cancellationToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(job?.Token ?? cancellationToken, shutdown);
        if (options?.Timeout is { } timeout && timeout > TimeSpan.Zero)
        {
            lifetime.CancelAfter(timeout);
        }
        try
        {
            var initialContext = new SudoExecutionContext(sourcePluginId, endpoint);
            SudoExecutionResult result = await client.StreamSudoCommandAsync(command,
                initialContext, sudoPrompt, entry =>
                {
                    if (entry.State is { } state)
                    {
                        switch (state)
                        {
                            case SudoExecutionState.AwaitingApproval:
                                job?.ReportState(RemoteExecJobStatus.AwaitingApproval);
                                break;
                            case SudoExecutionState.AwaitingAuthentication:
                                job?.ReportState(RemoteExecJobStatus.AwaitingAuthentication);
                                break;
                            case SudoExecutionState.Running:
                                // 检查宿主 SudoPromptDialogService 是否走了限时免批自动放行。
                                bool autoAuth = CheckAutoApproved(client, endpoint);
                                job?.ReportState(RemoteExecJobStatus.Running, autoAuth);
                                break;
                        }
                        return Deliver(progress, new(SudoExecEventKind.State, state switch
                        {
                            SudoExecutionState.AwaitingApproval => SudoExecState.AwaitingApproval,
                            SudoExecutionState.AwaitingAuthentication => SudoExecState.AwaitingAuthentication,
                            SudoExecutionState.Running => SudoExecState.Running,
                            _ => throw new InvalidOperationException("Unknown sudo state.")
                        }), lifetime.Token);
                    }
                    if (entry.Text is { } text)
                    {
                        job?.Append("stdout", text);
                        return Deliver(progress, new(SudoExecEventKind.Output, Text: text), lifetime.Token);
                    }
                    return ValueTask.CompletedTask;
                }, lifetime.Token).ConfigureAwait(false);
            SudoExecOutcome outcome = result.Outcome switch
            {
                SudoExecutionOutcome.Exited when result.ExitCode.HasValue => SudoExecOutcome.Exited,
                SudoExecutionOutcome.AuthenticationCancelled => SudoExecOutcome.AuthenticationCancelled,
                SudoExecutionOutcome.AuthenticationFailed => SudoExecOutcome.AuthenticationFailed,
                SudoExecutionOutcome.NotSupported => SudoExecOutcome.NotSupported,
                _ => SudoExecOutcome.Unknown
            };
            RemoteExecJobStatus jobFinal = job is { IsUserCancelled: true }
                ? RemoteExecJobStatus.Cancelled
                : outcome switch
                {
                    SudoExecOutcome.Exited => result.ExitCode == 0 ? RemoteExecJobStatus.Succeeded : RemoteExecJobStatus.Failed,
                    SudoExecOutcome.AuthenticationCancelled => RemoteExecJobStatus.Cancelled,
                    SudoExecOutcome.AuthenticationFailed or SudoExecOutcome.NotSupported => RemoteExecJobStatus.Failed,
                    _ => RemoteExecJobStatus.Unknown,
                };
            job?.Complete(jobFinal, result.ExitCode);
            return new(outcome, result.ExitCode, result.OutputChunks);
        }
        catch (OperationCanceledException) when (job is { IsUserCancelled: true })
        {
            job.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            job?.Complete(RemoteExecJobStatus.TimedOut);
            throw new TimeoutException("The sudo command exceeded its execution deadline.");
        }
        catch (OperationCanceledException)
        {
            job?.Complete(RemoteExecJobStatus.Cancelled);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _activeStreams);
        }
    }

    private RemoteExecActivityService.ActiveJobScope? BeginTrackedJob(
        Guid parsedSessionId,
        string rawSessionId,
        string endpoint,
        string command,
        bool isElevated,
        RemoteExecJobStatus initialStatus,
        CancellationToken cancellationToken)
    {
        if (activity is null)
        {
            return null;
        }
        RemoteExecSourceKind sourceKind = isWorker ? RemoteExecSourceKind.ExternalMcp : RemoteExecSourceKind.AiAssistant;
        string clientName = isWorker ? (mcpTracker?.ResolveActiveClientName(rawSessionId) ?? "") : "";
        return activity.BeginJob(
            sourceKind,
            clientName,
            sourcePluginId,
            parsedSessionId,
            endpoint,
            command,
            isElevated,
            initialStatus,
            cancellationToken);
    }

    private bool CheckAutoApproved(ISshClientWrapper client, string endpoint)
    {
        if (sudoPrompt is null)
        {
            return false;
        }
        if (client is Ssh.VelaSshClientWrapper vela && vela.CurrentConnectionKey is { Length: > 0 } key)
        {
            return sudoPrompt.WasLastAutoApproved(new SudoExecutionContext(sourcePluginId, endpoint, key));
        }
        return false;
    }

    /// <summary>
    /// 能背压的接收方(隔离插件的 RPC 通知)逐条等它入队;进程内插件的接收方同步转发,行序照旧由调用线程保证。
    /// </summary>
    private static ValueTask Deliver<T>(IProgress<T> progress, T value, CancellationToken cancellationToken)
    {
        if (progress is IFlowControlledProgress<T> flowControlled)
        {
            return flowControlled.ReportAsync(value, cancellationToken);
        }
        progress.Report(value);
        return ValueTask.CompletedTask;
    }

    private (Guid Id, ISshClientWrapper Client, string Endpoint) ResolveWithEndpoint(string sessionId)
    {
        if (!Guid.TryParse(sessionId, out Guid id) || connections.GetClient(id) is not { IsConnected: true } client)
        {
            throw new PluginSessionNotFoundException(sessionId);
        }
        string endpoint = connections.GetSession(id)?.ConnectionInfo is { } info
            ? $"{info.Username}@{HostAddress.FormatEndPoint(info.Host, info.Port)}"
            : sessionId;
        return (id, client, endpoint);
    }
}
