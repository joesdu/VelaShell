using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Rpc;
using WowUI.ArcDesign;
using WowUI.Desktop;
using WowUI.Platform.Desktop;

namespace VelaShell.PluginHost;

/// <summary>
/// 隔离插件宿主进程入口(设计稿 04):由主程序拉起,经环境变量携带管道名与一次性令牌,
/// 连接 → 握手 → 装载插件(可收集 ALC)→ 应答激活/停用 → 随连接断开或父进程退出而终结。
/// 主线程运行本进程内建的 WowUI + ArcDesign 协调循环 —— 按需经 <see cref="IWowUIWindowManager" />
/// 开独立插件窗口;RPC 与插件逻辑在后台线程。
/// 一个进程恰好承载一个插件;进程退出即卸载,无程序集卸载残留。
/// </summary>
internal static class Program
{
    private static readonly TaskCompletionSource<int> ExitCode = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// worker 模式要装载的类型完整名(宿主经 <c>VELA_PLUGIN_WORKER_TYPE</c> 传入);普通隔离插件为 null。
    /// worker 进程不建 WowUI,也不按 <see cref="VelaPluginAttribute" /> 找入口。
    /// </summary>
    internal static string? WorkerType { get; } = Environment.GetEnvironmentVariable("VELA_PLUGIN_WORKER_TYPE");

    /// <summary>本进程是否承载 worker。</summary>
    internal static bool IsWorker => WorkerType is not null;

    [STAThread]
    private static int Main(string[] args)
    {
        // 全部启动参数经环境变量传递(令牌不进命令行,避免进程列表泄漏)。
        string pipeName = Require("VELA_PLUGIN_PIPE");
        string token = Require("VELA_PLUGIN_TOKEN");
        string pluginId = Require("VELA_PLUGIN_ID");
        string pluginVersion = Require("VELA_PLUGIN_VERSION");
        string entryPath = Require("VELA_PLUGIN_ENTRY");
        string dataDirectory = Require("VELA_PLUGIN_DATA_DIR");

        // 父进程守望:主程序没了(崩溃/被杀,来不及发 deactivate),本进程绝不孤儿常驻。
        if (int.TryParse(Environment.GetEnvironmentVariable("VELA_PARENT_PID"), out int parentPid))
        {
            WatchParent(parentPid);
        }

        // ★ 管道先连,WowUI 宿主后建 —— 顺序不能反。
        // 连接是纯 IO,不依赖 UI 线程:先发起异步连接,让宿主尽快拿到连入信号,
        // 握手与其余 RPC 仍在 WowUI 协调循环就绪之后再开始执行。
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task connected = pipe.ConnectAsync(ConnectTimeoutMilliseconds);
        if (IsWorker)
        {
            // worker 没有界面:不建 WowUI,主线程直接跑 RPC 直到退出信号。
            int workerExit = RunAsync(pipe, connected, token, pluginId, pluginVersion, entryPath, dataDirectory)
                .GetAwaiter().GetResult();
            Environment.Exit(workerExit);
            return workerExit;
        }

        // 无窗口主协调会话:无面板打开时不创建原生 OS 窗口、不初始化 GPU 后端,
        // 既避免弹出空白窗口,也能在无显示服务的 CI 环境里稳定跑通纯后台插件;
        // 插件调用 ShowPanelAsync 时再按需经 IWowUIWindowManager 打开真实原生窗口。
        WowUIDesktopApplicationBuilder builder = WowUIDesktopApplication.CreateSlimBuilder(args);
        builder.Window.Title = $"VelaShell Plugin Host ({pluginId})";
        builder.Window.Headless = true;
        builder.Window.AutoExitAfterFrames = 0;
        builder.Window.IdleWaitMs = 25;
        builder.UseArcDesign(static options => options.Theme = ArcThemeConfig.DarkDefault);

        using WowUIDesktopApplication app = builder.Build();
        // Build() 会为 Headless 自动填 3 帧退出阈值;这里由自定义协调循环接管生命周期。
        app.Options.AutoExitAfterFrames = 0;

        ILogger logger = app.Services.GetService<ILoggerFactory>()?.CreateLogger("VelaShell.PluginHost")
            ?? NullLogger.Instance;

        int exitCode = app.Run(coordinatorSession =>
            RunCoordinatorLoop(
                app,
                coordinatorSession,
                pipe,
                connected,
                token,
                pluginId,
                pluginVersion,
                entryPath,
                dataDirectory,
                logger));

        // 硬退而不是 return:插件是第三方代码,可能起了前台线程;Main 返回后运行时会等它们,
        // 进程于是赖着不走。协调循环都停了,这里没有任何理由再等谁。
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static int RunCoordinatorLoop(
        WowUIDesktopApplication app,
        WowUIDesktopSession coordinatorSession,
        NamedPipeClientStream pipe,
        Task connected,
        string token,
        string pluginId,
        string pluginVersion,
        string entryPath,
        string dataDirectory,
        ILogger logger)
    {
        IWowUIWindowManager windowManager = app.Windows;
        ArcConfigProvider themeProvider = app.Services.GetRequiredService<ArcConfigProvider>();

        var nativeWindowsGate = new Lock();
        var nativeSecondaryWindows = new List<INativeDesktopWindow>(2);

        using var wakeEvent = new AutoResetEvent(false);
        using var loopCancel = new CancellationTokenSource();

        void WakeCoordinator()
        {
            try
            {
                wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            INativeDesktopWindow[]? snapshot = null;
            lock (nativeWindowsGate)
            {
                if (nativeSecondaryWindows.Count > 0)
                {
                    snapshot = [.. nativeSecondaryWindows];
                }
            }
            if (snapshot is not null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    INativeDesktopWindow win = snapshot[i];
                    if (!win.IsClosing)
                    {
                        win.PostWakeUp();
                    }
                }
            }
        }

        void OnWindowOpened(WowUIDesktopSession opened)
        {
            if (ReferenceEquals(opened, coordinatorSession))
            {
                return;
            }
            opened.Scheduler.FrameWorkEnqueued += WakeCoordinator;
            if (opened.Window is not HeadlessDesktopWindow)
            {
                lock (nativeWindowsGate)
                {
                    if (!nativeSecondaryWindows.Contains(opened.Window))
                    {
                        nativeSecondaryWindows.Add(opened.Window);
                    }
                }
            }
            WakeCoordinator();
        }

        void OnWindowClosed(WowUIDesktopSession closed)
        {
            if (ReferenceEquals(closed, coordinatorSession))
            {
                return;
            }
            closed.Scheduler.FrameWorkEnqueued -= WakeCoordinator;
            if (closed.Window is not HeadlessDesktopWindow)
            {
                lock (nativeWindowsGate)
                {
                    nativeSecondaryWindows.Remove(closed.Window);
                }
            }
            WakeCoordinator();
        }

        coordinatorSession.Scheduler.FrameWorkEnqueued += WakeCoordinator;
        windowManager.WindowOpened += OnWindowOpened;
        windowManager.WindowClosed += OnWindowClosed;

        PluginHostApp.Attach(coordinatorSession, windowManager, themeProvider, WakeCoordinator, logger);

        // RPC 与插件逻辑全部转后台;主线程专职跑派发与多窗口循环直至退出信号。
        Task<int> run = Task.Run(() => RunAsync(pipe, connected, token, pluginId, pluginVersion, entryPath, dataDirectory));
        _ = run.ContinueWith(
            _ =>
            {
                try
                {
                    loopCancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 协调循环已收尾。
                }
                WakeCoordinator();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        WaitHandle[] idleWaitHandles = [wakeEvent, loopCancel.Token.WaitHandle];
        long lastTick = Stopwatch.GetTimestamp();

        try
        {
            while (!loopCancel.IsCancellationRequested && !coordinatorSession.IsClosed)
            {
                int flushed = coordinatorSession.Scheduler.FlushFrame();

                long now = Stopwatch.GetTimestamp();
                double deltaMs = Math.Clamp(Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds, 0.0, 50.0);
                lastTick = now;

                int secondaryActivity = windowManager.TickSecondaryWindows(deltaMs);

                if (loopCancel.IsCancellationRequested)
                {
                    break;
                }
                if (flushed > 0 || coordinatorSession.Scheduler.HasPendingFrameActions)
                {
                    continue;
                }

                INativeDesktopWindow? activeNativeWindow = null;
                bool anySecondaryNeedsFrame = false;
                bool hasSecondaryWindows = false;

                IReadOnlyList<WowUIDesktopSession> open = windowManager.OpenWindows;
                for (int i = 0; i < open.Count; i++)
                {
                    WowUIDesktopSession session = open[i];
                    if (ReferenceEquals(session, coordinatorSession) || session.IsClosed)
                    {
                        continue;
                    }
                    hasSecondaryWindows = true;
                    if (activeNativeWindow is null && session.Window is not HeadlessDesktopWindow)
                    {
                        activeNativeWindow = session.Window;
                    }
                    if (!session.Window.IsMinimized && session.Window.LogicalWidth > 0f && session.Window.LogicalHeight > 0f)
                    {
                        if (session.Context.IsThemeInvalidated
                            || session.Pipeline.NeedsFrame(
                                session.Context.Root,
                                session.Window.LogicalWidth,
                                session.Window.LogicalHeight,
                                session.Window.ScaleFactor))
                        {
                            anySecondaryNeedsFrame = true;
                        }
                    }
                }

                if (secondaryActivity > 0 || anySecondaryNeedsFrame)
                {
                    if (activeNativeWindow is not null)
                    {
                        if (OperatingSystem.IsWindows() && activeNativeWindow is Win32NativeWindow)
                        {
                            Win32NativeWindow.WaitForVsync();
                        }
                        else
                        {
                            _ = WaitHandle.WaitAny(idleWaitHandles, 8);
                        }
                    }
                    continue;
                }

                if (activeNativeWindow is not null)
                {
                    int waitMs = Math.Clamp(app.Options.IdleWaitMs, 10, 50);
                    _ = activeNativeWindow.WaitForEvents(waitMs);
                }
                else
                {
                    int waitMs = hasSecondaryWindows ? 16 : Timeout.Infinite;
                    _ = WaitHandle.WaitAny(idleWaitHandles, waitMs);
                }
            }
        }
        finally
        {
            PluginHostApp.Detach(coordinatorSession);
            coordinatorSession.Scheduler.FrameWorkEnqueued -= WakeCoordinator;
            windowManager.WindowOpened -= OnWindowOpened;
            windowManager.WindowClosed -= OnWindowClosed;

            IReadOnlyList<WowUIDesktopSession> remaining = windowManager.OpenWindows;
            for (int i = remaining.Count - 1; i >= 0; i--)
            {
                WowUIDesktopSession session = remaining[i];
                if (!ReferenceEquals(session, coordinatorSession) && !session.IsClosed)
                {
                    session.Scheduler.FrameWorkEnqueued -= WakeCoordinator;
                    session.Dispose();
                }
            }

            lock (nativeWindowsGate)
            {
                nativeSecondaryWindows.Clear();
            }
        }

        return run.IsCompletedSuccessfully ? run.Result : 1;
    }

    /// <summary>连接宿主管道的时限:管道在进程被拉起之前就已在监听,连不上就是宿主没了。</summary>
    private const int ConnectTimeoutMilliseconds = 10_000;

    /// <param name="pipe">已在 <see cref="Main" /> 里发起连接的管道。</param>
    /// <param name="connected">那次连接的进行中任务(见 Main 里"管道先连"的说明)。</param>
    /// <param name="token">握手令牌。</param>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="pluginVersion">插件版本。</param>
    /// <param name="entryPath">入口程序集路径。</param>
    /// <param name="dataDirectory">本插件的数据目录。</param>
    private static async Task<int> RunAsync(NamedPipeClientStream pipe, Task connected, string token,
        string pluginId, string pluginVersion, string entryPath, string dataDirectory)
    {
        await connected.ConfigureAwait(false);

        using var shutdownSource = new CancellationTokenSource();
        var connection = new RpcConnection(pipe);
        RemotePluginContext? context = null;
        IVelaPlugin? plugin = null;

        // 上下文要等握手往返完成才建得出来(它需要握手应答里的主题身份),而
        // connection.Start() 一调用就开始收请求 —— 中间这段窗口里到达的 PluginActivate
        // 原先直接把 null 传给插件(context! 的那个 ! 就是在掩盖这件事),
        // 表现为插件激活抛 "Value cannot be null. (Parameter 'context')",而且只在机器忙的时候偶发。
        // 用一个就绪信号把这段窗口堵上:激活请求等上下文备好再往下走。
        var contextReady = new TaskCompletionSource<RemotePluginContext>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        connection.SetNotificationHandler((method, payload) => DispatchNotification(context, method, payload));
        // 仅执行事件在读泵同步派发,保证回调完成后才消费终态应答。
        // 接收器须快速非阻塞,不得在回调中同步等待同一连接的 RPC。
        connection.SetOrderedNotificationHandler(PluginRpc.ExecOutput,
            payload => DispatchNotification(context, PluginRpc.ExecOutput, payload));
        connection.SetOrderedNotificationHandler(PluginRpc.ExecSudoEvent,
            payload => DispatchNotification(context, PluginRpc.ExecSudoEvent, payload));
        connection.SetRequestHandler(async (method, payload, lifetimeToken) =>
        {
            _ = lifetimeToken; // 生命周期取消由 shutdownSource 表达

            switch (method)
            {
                case PluginRpc.PluginActivate:
                    {
                        // 调试内环:VELA_PLUGIN_WAIT_DEBUGGER=1 时先等调试器附上再装载插件程序集,
                        // 这样插件 ActivateAsync 的第一行断点也能命中(附加得晚就只能错过它)。
                        WaitForDebugger(pluginId);
                        // 等上下文备好。正常情况下握手早就完成、这里立即返回;
                        // 只有"宿主抢在握手应答之前发来激活"的那一小段窗口才真的等一下。
                        RemotePluginContext ready = await contextReady.Task
                            .WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None)
                            .ConfigureAwait(false);
                        // 装载与激活合并在此:失败以错误应答回宿主(那边标 Failed 并回收本进程)。
                        var loadContext = new PluginAssemblyLoadContext(pluginId, entryPath);
                        Assembly assembly = loadContext.LoadFromAssemblyPath(entryPath);
                        plugin = (IVelaPlugin)Activator.CreateInstance(ResolveEntryType(assembly))!;
                        await plugin.ActivateAsync(ready, shutdownSource.Token).ConfigureAwait(false);
                        return null;
                    }
                case PluginRpc.PluginDeactivate:
                    {
                        // try/finally 是硬要求:DeactivateAsync 是第三方代码,抛异常(或被上面那句
                        // CancelAsync 撞出 OperationCanceledException)就会跳过下面的关窗与退出信号,
                        // 本进程从此挂在 ExitCode.Task 上不走 —— 主程序退出后它就是个孤儿宿主,
                        // 白占内存不说,还锁着 bin 里的插件 dll 让下次编译直接失败。
                        try
                        {
                            await shutdownSource.CancelAsync().ConfigureAwait(false);
                            if (plugin is not null)
                            {
                                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                await plugin.DeactivateAsync(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            context?.Dispose(); // 关掉本插件的全部窗口
                                                // 先应答再退出:让宿主拿到干净的完成信号。
                                                // 显式 None:这条退出信号必须发出,不受请求生命周期取消影响。
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                                ExitCode.TrySetResult(0);
                            }, CancellationToken.None);
                        }
                        return null;
                    }
                case PluginRpc.WorkerInvoke:
                    {
                        if (plugin is not IPluginWorker worker)
                        {
                            throw new InvalidOperationException("No active worker.");
                        }
                        PluginWorkerInvocation request = Deserialize<PluginWorkerInvocation>(payload)
                                                         ?? throw new ArgumentException("Missing worker invocation.");
                        return await worker.InvokeAsync(request.Method, request.Payload, shutdownSource.Token).ConfigureAwait(false);
                    }
                case "ping":
                    return "pong";
                default:
                    throw new InvalidOperationException($"Unknown method '{method}'.");
            }
        });
        connection.Disconnected += () => ExitCode.TrySetResult(2); // 管道断 = 宿主没了,自行退场
        connection.Start();

        // 握手:第一帧带令牌自证身份;失败(令牌/版本不符)宿主直接拒绝。
        HandshakeResponse hello = await connection.RequestAsync<HandshakeResponse>(PluginRpc.Handshake,
                                      new HandshakeRequest(token, pluginId, pluginVersion, [VelaPluginApi.Level]),
                                      TimeSpan.FromSeconds(10)).ConfigureAwait(false)
                                  ?? throw new InvalidOperationException("Empty handshake response.");
        // 构造上下文时即按握手带来的主题身份把明暗基底贴好(见 RemotePluginContext)。
        context = new(connection, pluginId, pluginVersion, dataDirectory, hello, shutdownSource.Token);
        // 放行可能已经在等的激活请求(见上面 contextReady 的说明)。
        contextReady.TrySetResult(context);

        int code = await ExitCode.Task.ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
        return code;
    }

    private static void DispatchNotification(RemotePluginContext? context, string method, JsonElement? payload)
    {
        // 主题状态在激活流程前就会下发(宿主握手后立即推送),令牌那一半不依赖上下文。
        if (method == PluginRpc.ThemeTokens && Deserialize<ThemeTokensNotification>(payload) is { } theme)
        {
            if (!IsWorker) // 令牌是给 WowUI 主题系统的,worker 进程没有
            {
                PluginHostThemeTokens.Apply(theme);
            }
            // 身份那一半要有上下文才有处安放;握手前那一发只有令牌有意义,
            // 身份的初值本来就在握手应答里。
            context?.ThemeHub.OnThemeState(theme);
            return;
        }
        if (context is null)
        {
            return; // 握手完成前不接受其它通知
        }
        switch (method)
        {
            case PluginRpc.CommandExecute when Deserialize<CommandRef>(payload) is { } command:
                context.CommandsProxy.OnExecute(command.Id);
                break;
            case PluginRpc.TerminalBlockActionInvoke when Deserialize<TerminalCommandBlockInvocation>(payload) is { } invocation:
                context.TerminalProxy.OnBlockAction(invocation);
                break;
            case PluginRpc.UiStatusAction when Deserialize<UiStatusActionInvocation>(payload) is { } invocation:
                context.UiLocal.OnStatusAction(invocation);
                break;
            case PluginRpc.HostEvent when Deserialize<HostEventNotification>(payload) is { } hostEvent:
                context.EventsHub.OnHostEvent(hostEvent);
                break;
            case PluginRpc.FsProgress when Deserialize<FsProgressNotification>(payload) is { } progress:
                context.RemoteFsProxy.OnProgress(progress);
                break;
            case PluginRpc.ExecSudoEvent when Deserialize<ExecSudoEventNotification>(payload) is { } sudoEvent:
                context.RemoteExecProxy.OnSudoEvent(sudoEvent);
                break;
            case PluginRpc.ExecOutput when Deserialize<ExecOutputNotification>(payload) is { } line:
                context.RemoteExecProxy.OnOutput(line);
                break;
        }
    }

    /// <summary>
    /// 本进程要实例化的入口类型。worker 只认入口程序集里公开、非抽象、实现 <see cref="IPluginWorker" /> 的类型
    /// —— 类型名来自插件自己,但只能落在它自己的程序集里,不能借此实例化任意类型。
    /// </summary>
    private static Type ResolveEntryType(Assembly assembly)
    {
        if (WorkerType is not { } workerType)
        {
            return PluginEntryLocator.FindEntryType(assembly);
        }
        Type? entry = assembly.GetType(workerType, throwOnError: false);
        return entry is { IsPublic: true, IsAbstract: false } && typeof(IPluginWorker).IsAssignableFrom(entry)
            ? entry
            : throw new InvalidOperationException(
                $"Worker '{workerType}' must be a public, non-abstract IPluginWorker in the plugin entry assembly.");
    }

    private static T? Deserialize<T>(JsonElement? payload) where T : class
        => payload is { } element ? element.Deserialize<T>() : null;

    private static string Require(string variable)
        => Environment.GetEnvironmentVariable(variable)
           ?? throw new InvalidOperationException($"Missing required environment variable {variable}. " +
                                                  "VelaShell.PluginHost is an internal process launched by VelaShell.");

    /// <summary>
    /// 调试等待:置 <c>VELA_PLUGIN_WAIT_DEBUGGER=1</c> 时,在装载插件程序集之前挂起本进程,
    /// 直到调试器附加(上限 10 分钟,与宿主放宽后的激活超时对齐)。进程 id 打到 stderr,
    /// 宿主会把它转进诊断日志,于是"附加到哪个进程"一目了然。
    /// <para>
    /// 之所以等在这里而不是 <c>Main</c> 开头:宿主给管道连接与握手各留 10 秒,
    /// 在那之前干等会让整条启动直接判失败。
    /// </para>
    /// </summary>
    private static void WaitForDebugger(string pluginId)
    {
        if (Environment.GetEnvironmentVariable("VELA_PLUGIN_WAIT_DEBUGGER") is not "1")
        {
            return;
        }
        Console.Error.WriteLine(
            $"Waiting for a debugger to attach to process {Environment.ProcessId} (plugin '{pluginId}')...");
        long deadline = Environment.TickCount64 + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        while (!Debugger.IsAttached && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(200);
        }
        Console.Error.WriteLine(Debugger.IsAttached
            ? "Debugger attached; loading the plugin assembly."
            : "No debugger attached within 10 minutes; loading the plugin assembly anyway.");
    }

    private static void WatchParent(int parentPid)
    {
        _ = Task.Run(async () =>
        {
            // 拿不到父进程 = 已经没了。
            if (Process.TryGetProcessById(parentPid, out Process? parent))
            {
                using (parent)
                {
                    try
                    {
                        await parent.WaitForExitAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // 句柄打不开(权限)之类,同样按父进程已不在处理。
                    }
                }
            }
            ExitCode.TrySetResult(3);

            // 父进程没了之后再给优雅收尾两秒就地兜底硬退:此时管道多半是半开的,
            // RPC 拆解可能永远等不到对端,而"父进程都不在了"这件事已经没有任何回旋余地。
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            Environment.Exit(3);
        });
    }
}
