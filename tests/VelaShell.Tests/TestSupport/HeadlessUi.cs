using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Localization;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Hosting;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Tests.TestSupport;

/// <summary>
/// WowUI + ArcDesign 无头测试会话：在单线程 UI 调度器上创建轻量无头桌面会话，
/// 挂接 <see cref="VelaUiHost" /> 与 <see cref="VelaThemeState" />，供 UI/视图模型/主题测试复用。
/// </summary>
internal sealed class WowUiTestSession : IDisposable
{
    private readonly WowUIDesktopApplication _app;
    private readonly WowUIDesktopSession _session;
    private readonly UiDispatcher _uiDispatcher;
    private readonly ReactiveScheduler _scheduler;
    private readonly InMemoryClipboard _clipboard = new();
    private readonly InMemoryFileDialogService _fileDialogs = new();
    private readonly List<WowComponent> _mounted = [];
    private readonly SynchronizationContext? _previousSyncContext;
    private bool _disposed;

    private WowUiTestSession(int width, int height, UiTheme? theme)
    {
        _previousSyncContext = SynchronizationContext.Current;
        _scheduler = HeadlessUi.TryGetSharedSchedulerForCurrentThread() ?? new ReactiveScheduler();
        UiTheme activeTheme = theme ?? UiThemeCatalog.DefaultDark;
        var builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Headless = true;
        builder.Window.Width = width;
        builder.Window.Height = height;
        builder.Window.FileDialogs = _fileDialogs;
        builder.Services.AddSingleton(_scheduler);
        builder.UseArcDesign(o => o.Theme = VelaThemeBridge.BuildArcTheme(activeTheme).ArcConfig);
        builder.Services.AddSingleton<IWowUIDesignSystem, VelaCursorDesignSystem>();
        builder.Services.AddSingleton(sp => new VelaThemeState(
            activeTheme,
            customAccentHex: null,
            arcProvider: sp.GetService<ArcConfigProvider>(),
            scheduler: _scheduler));

        _app = builder.Build();
        using (_scheduler.EnterScope())
        {
            _session = _app.CreateSession();
        }
        // CreateSession 会安装绑到未泵送主循环的 UiSynchronizationContext，立即恢复先前上下文，
        // 避免无头测试中的 await 续体被挂死。
        SynchronizationContext.SetSynchronizationContext(_previousSyncContext);

        _uiDispatcher = _session.Dispatcher as UiDispatcher ?? new UiDispatcher();
        ArcConfig = _app.Services.GetRequiredService<ArcConfigProvider>();
        ThemeState = _app.Services.GetRequiredService<VelaThemeState>();
        using (_scheduler.EnterScope())
        {
            _ = ThemeState.ApplyTheme(activeTheme);
        }

        var desktopServices = _app.Services.GetRequiredService<IWowUIDesktopServices>();
        VelaUiHost.Attach(_app.Services, desktopServices, _session, ArcConfig, ThemeState);
        VelaUiDispatcher.Attach(_uiDispatcher);
        VelaUiHost.SetTestOverrides(_clipboard, _fileDialogs);
    }

    public static WowUiTestSession Create(int width = 1280, int height = 800, UiTheme? theme = null)
        => new(width, height, theme);

    public WowUIDesktopSession Session => _session;
    public NodeArena Arena => _session.Arena;
    public RenderFramePipeline Pipeline => _session.Pipeline;
    public UiDispatcher Dispatcher => _uiDispatcher;
    public ArcConfigProvider ArcConfig { get; }
    public VelaThemeState ThemeState { get; }
    public InMemoryClipboard Clipboard => _clipboard;
    public InMemoryFileDialogService FileDialogs => _fileDialogs;

    public TComponent Mount<TComponent>(TComponent component) where TComponent : WowComponent
    {
        ArgumentNullException.ThrowIfNull(component);
        using var scope = _scheduler.EnterScope();
        component.Mount(_session.Arena, _session.Context.Root);
        if (component is IArcThemedComponent arc)
        {
            arc.ApplyTheme(_session.Arena, ArcConfig);
        }
        _mounted.Add(component);
        _ = _session.RenderFrame(16.0);
        return component;
    }

    public FrameMetrics RenderFrame(double deltaMs = 16.0)
    {
        using var scope = _scheduler.EnterScope();
        _uiDispatcher.DrainPending();
        _scheduler.FlushFrame();
        _session.Scheduler.FlushFrame();
        FrameMetrics metrics = _session.RenderFrame(deltaMs);
        _uiDispatcher.DrainPending();
        return metrics;
    }

    public void PumpPending()
    {
        using var scope = _scheduler.EnterScope();
        _uiDispatcher.DrainPending();
        _scheduler.FlushFrame();
        _session.Scheduler.FlushFrame();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        using (_scheduler.EnterScope())
        {
            for (int i = _mounted.Count - 1; i >= 0; i--)
            {
                _mounted[i].Unmount(_session.Arena);
            }
            _mounted.Clear();
            _uiDispatcher.DrainPending();
            _scheduler.FlushFrame();
        }
        VelaUiHost.SetTestOverrides(null, null);
        VelaUiHost.Detach();
        _session.Dispose();
        _app.Dispose();
        SynchronizationContext.SetSynchronizationContext(_previousSyncContext);
    }
}

/// <summary>
/// 无头 UI 线程派发辅助入口：在单一持久化无头 UI 线程上顺序执行全部 UI 测试，
/// 让进程级响应式单例（如 <see cref="LocalizedStrings.Instance" />）与每个测试会话共享同一
/// <see cref="ReactiveScheduler" /> 与单线程泵送上下文。
/// </summary>
internal static class HeadlessUi
{
    private static readonly Lazy<UiThreadRunner> Runner = new(static () => new UiThreadRunner());

    /// <summary>提前启动无头 UI 线程并初始化共享 <see cref="ReactiveScheduler" /> 与 <see cref="LocalizedStrings" />。</summary>
    public static void EnsureInitialized() => _ = Runner.Value;

    /// <summary>若当前正处于持久化无头 UI 线程，则返回其共享 <see cref="ReactiveScheduler" />；否则返回 null。</summary>
    internal static ReactiveScheduler? TryGetSharedSchedulerForCurrentThread() =>
        Runner.IsValueCreated && Runner.Value.IsCurrentThread ? Runner.Value.Scheduler : null;

    public static Task RunOnUiAsync(Func<WowUiTestSession, Task> body, int width = 1280, int height = 800, UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Runner.Value.RunAsync(body, width, height, theme);
    }

    public static void RunOnUi(Action<WowUiTestSession> body, int width = 1280, int height = 800, UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        Runner.Value.Run(body, width, height, theme);
    }

    private sealed class UiThreadRunner
    {
        private readonly ConcurrentQueue<Action> _work = new();
        private readonly PumpingSynchronizationContext _syncContext = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private int _threadId;
        private ReactiveScheduler _scheduler = null!;

        public UiThreadRunner()
        {
            _thread = new Thread(ThreadLoop)
            {
                IsBackground = true,
                Name = "WowUiHeadlessTestThread",
            };
            _thread.Start();
            _ready.Wait();
        }

        public bool IsCurrentThread => Environment.CurrentManagedThreadId == _threadId;
        public ReactiveScheduler Scheduler => _scheduler;

        public void Run(Action<WowUiTestSession> body, int width, int height, UiTheme? theme)
        {
            if (IsCurrentThread)
            {
                using var session = WowUiTestSession.Create(width, height, theme);
                body(session);
                return;
            }
            var done = new ManualResetEventSlim(false);
            Exception? error = null;
            Enqueue(() =>
            {
                try
                {
                    using var session = WowUiTestSession.Create(width, height, theme);
                    body(session);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait();
            if (error is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        public Task RunAsync(Func<WowUiTestSession, Task> body, int width, int height, UiTheme? theme)
        {
            if (IsCurrentThread)
            {
                return RunInlineAsync(body, width, height, theme);
            }
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(() =>
            {
                try
                {
                    using var session = WowUiTestSession.Create(width, height, theme);
                    Task task = body(session);
                    _ = task.ContinueWith(_ => Wake(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    while (!task.IsCompleted)
                    {
                        _syncContext.DrainAll();
                        session.PumpPending();
                        if (!task.IsCompleted)
                        {
                            _wake.WaitOne(5);
                        }
                    }
                    _syncContext.DrainAll();
                    session.PumpPending();
                    task.GetAwaiter().GetResult();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        private static async Task RunInlineAsync(Func<WowUiTestSession, Task> body, int width, int height, UiTheme? theme)
        {
            using var session = WowUiTestSession.Create(width, height, theme);
            await body(session);
        }

        private void Enqueue(Action work)
        {
            _work.Enqueue(work);
            Wake();
        }

        private void Wake()
        {
            try
            {
                _wake.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ThreadLoop()
        {
            _threadId = Environment.CurrentManagedThreadId;
            _syncContext.SetWake(Wake);
            SynchronizationContext.SetSynchronizationContext(_syncContext);

            // 在持久化 UI 线程上建立共享调度器并触发 LocalizedStrings 单例初始化，
            // 确保其内部 Signal<int> 永久归属于本 UI 线程的同一 ReactiveScheduler。
            _scheduler = ReactiveScheduler.Current;
            using (_scheduler.EnterScope())
            {
                LocalizedStrings.Instance.Attach(new VelaShell.Core.Localization.LocalizationService());
            }
            _ready.Set();

            while (true)
            {
                bool didWork = false;
                while (_work.TryDequeue(out Action? item))
                {
                    didWork = true;
                    item();
                }
                if (_syncContext.DrainAll())
                {
                    didWork = true;
                }
                if (!didWork)
                {
                    _ = _wake.WaitOne(10);
                }
            }
        }
    }

    private sealed class PumpingSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private Action? _wake;

        public void SetWake(Action wake) => _wake = wake;

        public override void Post(SendOrPostCallback d, object? state)
        {
            _queue.Enqueue((d, state));
            _wake?.Invoke();
        }

        public bool DrainAll()
        {
            bool ran = false;
            while (_queue.TryDequeue(out (SendOrPostCallback Callback, object? State) item))
            {
                ran = true;
                item.Callback(item.State);
            }
            return ran;
        }
    }
}
