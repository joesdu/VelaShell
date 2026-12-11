using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Rpc;

namespace VelaShell.Infrastructure.Plugins.Isolated;

/// <summary>
/// 一个隔离插件的宿主侧进程句柄:创建命名管道(随机名 + 一次性令牌,仅当前用户可连)、
/// 拉起 VelaShell.PluginHost、完成握手、发起激活/停用,并观察进程意外退出。
/// 凭据永不出主进程:插件进程只拿到管道名与令牌。
/// </summary>
internal sealed class PluginProcessClient : IPluginWorkerClient
{
    private static readonly ILogger Log = AppLog.For("PluginManager");

    private readonly Process _process;
    private readonly RpcConnection _connection;
    private readonly PluginCapabilityRouter _router;
    private int _shuttingDown;
    private int _disposed;
    private int _processDisposed;

    /// <summary>worker 退出时撤宿主侧能力实例的回调(仅 worker 进程有,恰好执行一次)。</summary>
    private Action? _workerCleanup;

    /// <summary>进程仍在运行且句柄未释放。</summary>
    public bool IsRunning => Volatile.Read(ref _disposed) == 0;

    private PluginProcessClient(Process process, RpcConnection connection, PluginCapabilityRouter router)
    {
        _process = process;
        ProcessId = process.Id;
        _connection = connection;
        _router = router;
    }

    /// <summary>子进程 id(测试与诊断用)。</summary>
    public int ProcessId { get; }

    /// <summary>worker 调用在宿主侧最多等多久;超时与调用方取消一样终止整个 worker。</summary>
    internal static readonly TimeSpan WorkerInvokeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 调用 worker 的业务操作。只有<b>本侧</b>的取消与超时才终止进程:worker 业务代码自己抛出的
    /// <see cref="TimeoutException" /> / <see cref="OperationCanceledException" /> 经 RPC 还原成同类型异常,
    /// 不能据此杀掉一个健康的 worker,所以超时用本地令牌计时,而不交给 RPC 层的超时参数。
    /// </summary>
    public async Task<System.Text.Json.JsonElement> InvokeAsync(string method, System.Text.Json.JsonElement? payload = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        cancellationToken.ThrowIfCancellationRequested();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(WorkerInvokeTimeout);
        try
        {
            return await _connection.RequestAsync<System.Text.Json.JsonElement>(PluginRpc.WorkerInvoke,
                new PluginWorkerInvocation(method, payload), Timeout.InfiniteTimeSpan, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            // 请求可能已在 worker 里执行了一半:不能让它在调用方放弃之后继续产生副作用。
            TryKill(_process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            throw new TimeoutException(
                $"Worker operation '{method}' did not finish within {WorkerInvokeTimeout.TotalSeconds:0}s; the worker was terminated.");
        }
    }

    /// <summary>进程在停用流程之外退出时触发一次(崩溃/被杀)。</summary>
    public event Action? Crashed;

    /// <summary>插件发起了一次 RPC 往来(空闲回收的活跃信号,转发自路由器)。</summary>
    public event Action? Activity;

    /// <summary>插件进程打开面板数变化(转发自路由器)。</summary>
    public event Action<int>? SurfacesChanged;

    /// <summary>包括无输出的长执行;只阻止自动空闲回收,不阻止用户停用。</summary>
    internal bool IsBusy => _router.ActiveExecutions > 0;

    /// <summary>
    /// 启动心跳:周期 ping,连续两次失败(超时/异常,断连除外——断连走进程退出路径)
    /// 判定插件进程挂死并强杀,由 Exited 事件统一进入崩溃处置。
    /// </summary>
    public void StartHeartbeat(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            int misses = 0;
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
                {
                    if (_shuttingDown != 0 || _disposed != 0)
                    {
                        return;
                    }
                    try
                    {
                        await _connection.RequestAsync<string>("ping", null, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        misses = 0;
                    }
                    catch (RpcDisconnectedException)
                    {
                        return; // 连接没了 = 进程退出路径接管
                    }
                    catch
                    {
                        if (++misses >= 2)
                        {
                            Log.LogWarning("Heartbeat lost twice; killing hung plugin process.");
                            TryKill(_process); // Exited → Crashed 处置
                            return;
                        }
                    }
                }
            }
            catch
            {
                // 心跳自身绝不成为故障源。
            }
        });
    }

    /// <summary>
    /// 管道名的长度上限。
    /// </summary>
    /// <remarks>
    /// <b>这个名字必须短。</b>Unix 上 .NET 把命名管道实现成一个 Unix 域套接字,路径是
    /// <c>$TMPDIR/CoreFxPipe_&lt;名字&gt;</c>,而 <b>macOS 的 sun_path 上限只有 104 字节</b>。
    /// macOS 的每用户临时目录形如
    /// <c>/var/folders/d8/hvxvltxn0fl4rmnd52sncbth0000gn/T/</c> —— 光它就占了 48,
    /// 再加 <c>CoreFxPipe_</c> 的 11,留给名字的只剩 45。
    /// <para>
    /// 原来的名字是 <c>velashell-plugin-</c> + 32 位 GUID = 49,<b>刚好越界</b>:macOS 上
    /// 隔离插件一个都起不来,报 <c>invalid length for use with domain sockets</c>。
    /// Windows 的命名管道与 Linux 的 108 字节上限都容得下,所以这条一直没被发现,
    /// 直到 CI 加上 macOS。
    /// </para>
    /// <para>
    /// 认证靠的是握手令牌(另一个完整 GUID),名字只需要唯一 —— 24 位十六进制(96 位)绰绰有余。
    /// </para>
    /// </remarks>
    internal const int MaxPipeNameLength = 32;

    /// <summary>生成一个够短、够唯一的管道名(见 <see cref="MaxPipeNameLength" />)。</summary>
    internal static string CreatePipeName() => "vsp-" + Guid.NewGuid().ToString("N")[..24];

    /// <summary>
    /// 建管道 → 拉起进程 → 握手 → 激活。任何一步失败都抛出,并保证进程与管道被回收。
    /// </summary>
    public static async Task<PluginProcessClient> StartAsync(PluginManifest manifest, string entryPath,
        PluginContext context, string hostVersion, string dataDirectory,
        TimeSpan activationTimeout, TimeSpan startupTimeout, CancellationToken cancellationToken,
        Func<Task<IReadOnlyList<ThemeTokenDto>>>? themeTokens = null,
        IPluginEmbedHost? embedHost = null, bool waitForDebugger = false,
        Action<bool, string>? processOutput = null, string? workerType = null, Action? workerCleanup = null)
    {
        // 启动预算按阶段递减地花:连上占多少,握手就少多少。两段各给一个满额的常数,
        // 等于把上限悄悄翻了一倍,超时判定也就说不清自己在守什么。
        var startup = Stopwatch.StartNew();
        string pipeName = CreatePipeName();
        string token = Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? process = null;
        RpcConnection? connection = null;
        PluginCapabilityRouter? router = null;
        try
        {
            process = Launch(manifest, entryPath, pipeName, token, dataDirectory, waitForDebugger, processOutput, workerType);

            // 等连接与等进程夭折二选一:PluginHost 起不来(缺运行时/被杀软拦)时不干等满预算。
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(startupTimeout);
            Task connect = pipe.WaitForConnectionAsync(connectCts.Token);
            Task exited = process.WaitForExitAsync(connectCts.Token);
            await Task.WhenAny(connect, exited).ConfigureAwait(false);
            // 落败的那条支路只会以取消/管道释放收场,且没人会 await 它:显式吞掉,
            // 否则它的异常在 GC 时以未观察任务异常的形式冒出来(调试器里一条无源头的噪声)。
            Observe(connect);
            Observe(exited);
            // 判据是 HasExited 而不是"哪条支路先完成":预算到点时两条支路一起被取消,
            // 而被取消的 exited 与真的退出长得一模一样,这时去读 ExitCode 只会撞上
            // 「进程尚未退出」的异常,把一次超时报成一句风马牛不相及的错。
            if (process.HasExited)
            {
                throw new InvalidOperationException($"Plugin host process exited before connecting (exit code {process.ExitCode}).");
            }
            try
            {
                await connect.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 把"连接阶段超时"说成它自己。原先这里逸出一个裸 OperationCanceledException,
                // 被 PluginManager 一律记成「Activation timed out after <激活超时>s」——
                // 报出来的秒数既不是这一段的预算、也不是实际等过的时间,查起来全是错的方向。
                throw new TimeoutException(
                    $"Plugin host process {process.Id} did not connect to the host pipe within "
                    + $"{startupTimeout.TotalSeconds:0}s (cold process start, or the machine is loaded).");
            }
            long connectedMs = startup.ElapsedMilliseconds;

            connection = new(pipe);
            router = new(context, connection, token, hostVersion, themeTokens, embedHost);
            connection.SetRequestHandler(router.HandleRequestAsync);
            connection.SetNotificationHandler(router.HandleNotification);
            connection.Start();

            // 握手用启动预算里剩下的那部分;连接已经花掉多少就减多少,但至少留 5 秒
            // ——连都连上了,握手只是一次往返,给它一个不至于因四舍五入变成 0 的下限。
            TimeSpan handshakeBudget = Max(startupTimeout - startup.Elapsed, TimeSpan.FromSeconds(5));
            try
            {
                await router.HandshakeCompleted.WaitAsync(handshakeBudget, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"Plugin host process {process.Id} connected but did not complete the handshake within "
                    + $"{handshakeBudget.TotalSeconds:0}s.");
            }
            // 这两个数是隔离插件启动慢时唯一能分清"慢在哪一段"的证据:连接慢 = 进程冷启动
            // (运行时 + Avalonia),握手慢 = 插件进程起来了但线程被什么占着。
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("'{Id}' host process {Id2} connected in {ConnectedMs}ms, handshake done at {ElapsedMilliseconds}ms.", manifest.Id, process.Id, connectedMs, startup.ElapsedMilliseconds);
            }
            // 激活前先下发主题令牌:插件在 Activate 里就开面板也能拿到宿主配色。
            await router.PushThemeTokensAsync().ConfigureAwait(false);
            await connection.RequestAsync<object>(PluginRpc.PluginActivate, new ActivateRequest("startup"),
                activationTimeout, cancellationToken).ConfigureAwait(false);

            var client = new PluginProcessClient(process, connection, router) { _workerCleanup = workerCleanup };
            router.Activity += () => client.Activity?.Invoke();
            router.SurfacesChanged += count => client.SurfacesChanged?.Invoke(count);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => client.OnExited();
            if (process.HasExited)
            {
                client.OnExited(); // 挂事件前已退出的竞态补偿
            }
            return client;
        }
        catch
        {
            try
            {
                router?.Dispose();
                try
                {
                    if (connection is not null)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (router is not null) { await router.DrainExecutionsAsync().ConfigureAwait(false); }
                }
            }
            finally
            {
                TryKill(process);
                process?.Dispose();
                workerCleanup?.Invoke();
            }
            throw;
        }
    }

    /// <summary>两个时长里较大的那个(启动预算减到 0 时的兜底)。</summary>
    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    /// <summary>标记一个无人 await 的任务为"已观察",使其异常不再进入未观察任务异常通道。</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static Process Launch(PluginManifest manifest, string entryPath, string pipeName, string token,
        string dataDirectory, bool waitForDebugger = false, Action<bool, string>? processOutput = null,
        string? workerType = null)
    {
        string baseDir = AppContext.BaseDirectory;
        string exeName = OperatingSystem.IsWindows() ? "VelaShell.PluginHost.exe" : "VelaShell.PluginHost";
        string exePath = Path.Combine(baseDir, exeName);
        string dllPath = Path.Combine(baseDir, "VelaShell.PluginHost.dll");
        ProcessStartInfo startInfo = File.Exists(exePath)
            ? new(exePath)
            : File.Exists(dllPath)
                ? new("dotnet") { ArgumentList = { dllPath } } // apphost 缺席时的开发/特殊平台退路
                : throw new FileNotFoundException($"VelaShell.PluginHost not found next to the application ({baseDir}).");
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.Environment["VELA_PLUGIN_PIPE"] = pipeName;
        startInfo.Environment["VELA_PLUGIN_TOKEN"] = token;
        startInfo.Environment["VELA_PLUGIN_ID"] = manifest.Id;
        startInfo.Environment["VELA_PLUGIN_VERSION"] = manifest.Version;
        startInfo.Environment["VELA_PLUGIN_ENTRY"] = entryPath;
        startInfo.Environment["VELA_PLUGIN_DATA_DIR"] = dataDirectory;
        startInfo.Environment["VELA_PARENT_PID"] = Environment.ProcessId.ToString();
        startInfo.Environment.Remove("VELA_PLUGIN_WORKER_TYPE");
        if (workerType is not null) startInfo.Environment["VELA_PLUGIN_WORKER_TYPE"] = workerType;
        // 刻意不设 KillOnParentExit:Windows 上它是随本进程关闭的作业对象,会连插件经 Process.Start 拉起的
        // 外部程序(编辑器、浏览器)一起杀掉(实测孙进程同样被结束)。插件宿主靠 VELA_PARENT_PID 自己盯父进程退场。
        if (waitForDebugger)
        {
            // 子进程据此在装载插件程序集之前挂起等附加(见 VelaShell.PluginHost/Program.cs)。
            startInfo.Environment["VELA_PLUGIN_WAIT_DEBUGGER"] = "1";
        }
        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start VelaShell.PluginHost process.");
        }
        // stdout/stderr 落宿主诊断日志(类别 PluginHost:插件 id;设计稿 02 §6:插件进程输出重定向);
        // 给了 processOutput 就交给它 —— 宿主再按插件 id 另落一份(插件管理页「查看日志」)。
        Drain(process.StandardOutput, manifest.Id, isError: false, processOutput);
        Drain(process.StandardError, manifest.Id, isError: true, processOutput);
        return process;
    }

    private static void Drain(StreamReader reader, string pluginId, bool isError, Action<bool, string>? processOutput) =>
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    try
                    {
                        if (processOutput is not null)
                        {
                            processOutput(isError, line);
                        }
                        else
                        {
                            ILogger hostLog = AppLog.For($"PluginHost:{pluginId}");
                            if (hostLog.IsEnabled(LogLevel.Information))
                            {
                                hostLog.LogInformation("{Line}", line);
                            }
                        }
                    }
                    catch
                    {
                        // A logging callback must not stop draining the child pipe.
                    }
                }
            }
            catch
            {
                // 进程退出即结束。
            }
        });

    private void OnExited()
    {
        if (_shuttingDown == 0 && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // Exited 是同步事件回调,不能在这里阻塞等管道回收;交给后台任务并吞掉异常,
            // 既满足"ValueTask 只消费一次"(CA2012),也不留未观察任务异常。
            _ = DisposeConnectionAsync();
            _router.Dispose();
            Interlocked.Exchange(ref _workerCleanup, null)?.Invoke();
            try
            {
                Crashed?.Invoke();
            }
            catch
            {
                // 崩溃回调不扩散。
            }
        }
    }

    private async Task DisposeConnectionAsync()
    {
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            await _router.DrainExecutionsAsync().ConfigureAwait(false);
        }
        catch
        {
            // 进程已退出,管道回收失败无处上报也无需上报。
        }
    }

    /// <summary>
    /// 释放进程句柄,恰好一次。崩溃路径(<see cref="OnExited" />)先占了 <c>_disposed</c>,
    /// 之后的 <see cref="DisposeAsync" /> 只走这里 —— 不在 Exited 回调里释放,停用流程可能还在等它退出。
    /// </summary>
    private void DisposeProcessOnce()
    {
        if (Interlocked.Exchange(ref _processDisposed, 1) == 0)
        {
            _process.Dispose();
        }
    }

    /// <summary>请求插件停用并回收进程:限时等待干净退出,超时强杀。</summary>
    public async Task DeactivateAsync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _shuttingDown, 1);
        try
        {
            await _connection.RequestAsync<object>(PluginRpc.PluginDeactivate, null, timeout).ConfigureAwait(false);
        }
        catch
        {
            // 插件停用失败/超时/已断开:照样回收进程。
        }
        // 停用应答已收到 → 先断管道:PluginHost 的读循环读到干净 EOF 即自行退场
        // (Program.cs 的 connection.Disconnected → ExitCode)。此前是"先干等再断管道",
        // 退出只能靠子进程自己那 100ms 定时器,一旦它没能按时收摊,这里就等满 2 秒再强杀
        // ——每次退出应用都多花 2 秒,并在调试器里留下一条 WaitForExitAsync 的取消异常。
        await _connection.DisposeAsync().ConfigureAwait(false);
        bool exited;
        try
        {
            exited = await WaitForExitAsync(_process, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            exited = true; // 并发的释放已经回收了句柄:进程早已退出
        }
        if (!exited)
        {
            TryKill(_process);
        }
        await DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 限时等待进程退出,超时返回 false。刻意不抛超时异常:
    /// <see cref="Process.WaitForExitAsync(CancellationToken)" /> 与 <c>WaitAsync(timeout)</c>
    /// 超时都会抛(TaskCanceled/Timeout),而"子进程没在期限内退出"是预期内的常规分支,
    /// 不该在调试器里刷首发异常。因此仍走 WhenAny,但给 Task.Delay 配取消令牌:
    /// 进程先退出时立刻取消,不把定时器留到超时(CA2027)。
    /// </summary>
    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var delayCts = new CancellationTokenSource();
        Task exited = process.WaitForExitAsync(delayCts.Token);
        // 取消的 Task.Delay 落在 Canceled 而非 Faulted,不会进未观察任务异常通道,无需 Observe。
        var delay = Task.Delay(timeout, delayCts.Token);
        bool exitedFirst = await Task.WhenAny(exited, delay).ConfigureAwait(false) == exited;
        await delayCts.CancelAsync().ConfigureAwait(false);
        if (exitedFirst)
        {
            await exited.ConfigureAwait(false);
        }
        else
        {
            // Timeout won. Cancel and join the outstanding waiter before disposing its process.
            await exited.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return exitedFirst;
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 已退出或无权限:尽力而为。
        }
    }

    /// <summary>断连、杀进程、释放句柄(幂等)。</summary>
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _shuttingDown, 1);
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            DisposeProcessOnce(); // 崩溃路径只回收了管道与路由,句柄留到这里
            return;
        }
        try
        {
            _router.Dispose();
            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await _router.DrainExecutionsAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            // 新增执行收尾失败也不能留下本宿主启动的孤儿进程。
            TryKill(_process);
            DisposeProcessOnce();
            Interlocked.Exchange(ref _workerCleanup, null)?.Invoke();
        }
    }
}
