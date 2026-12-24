using WowUI.Core;
using WowUI.Reactive;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// UI-thread dispatch helper bridging background AI/agent tasks to the active WowUI
/// <see cref="IUiDispatcher"/> or <see cref="ReactiveScheduler"/>.
/// </summary>
internal static class UiThreadDispatcher
{
    private static volatile IUiDispatcher? s_dispatcher;
    private static volatile SynchronizationContext? s_syncContext;
    private static volatile ReactiveScheduler? s_scheduler;
    private static int s_uiThreadId;

    /// <summary>Optional active dispatcher registered by the host or headless test harness.</summary>
    public static IUiDispatcher? Current
    {
        get
        {
            if (SynchronizationContext.Current is UiSynchronizationContext uiSync)
            {
                s_dispatcher = uiSync.Dispatcher;
                s_syncContext = uiSync;
                s_uiThreadId = Environment.CurrentManagedThreadId;
                return uiSync.Dispatcher;
            }
            return s_dispatcher;
        }
        set
        {
            s_dispatcher = value;
            if (value is null)
            {
                s_syncContext = null;
                s_scheduler = null;
                Volatile.Write(ref s_uiThreadId, 0);
            }
            else
            {
                Volatile.Write(ref s_uiThreadId, value.UiThreadId);
            }
        }
    }

    /// <summary>
    /// Captures the active UI thread's dispatcher, synchronization context, and reactive scheduler so background
    /// callbacks (timers, theme switches, session events, async continuations) always marshal back onto the UI thread
    /// even when the host does not explicitly assign <see cref="Current"/>.
    /// </summary>
    public static void CaptureCurrent()
    {
        if (SynchronizationContext.Current is UiSynchronizationContext uiSync)
        {
            s_dispatcher = uiSync.Dispatcher;
            s_syncContext = uiSync;
            Volatile.Write(ref s_uiThreadId, uiSync.Dispatcher.UiThreadId);
        }
        else if (SynchronizationContext.Current is { } syncCtx && s_syncContext is null)
        {
            s_syncContext = syncCtx;
        }

        if (ReactiveScheduler.Current is { } scheduler)
        {
            s_scheduler = scheduler;
            if (Volatile.Read(ref s_uiThreadId) == 0)
            {
                Volatile.Write(ref s_uiThreadId, Environment.CurrentManagedThreadId);
            }
        }
    }

    /// <summary>Returns true when running on the owning UI thread (or when no explicit dispatcher is bound).</summary>
    public static bool CheckAccess()
    {
        if (Current is { } dispatcher)
        {
            return dispatcher.CheckAccess();
        }
        int uiThreadId = Volatile.Read(ref s_uiThreadId);
        if (uiThreadId != 0)
        {
            return Environment.CurrentManagedThreadId == uiThreadId;
        }
        return true;
    }

    /// <summary>Executes <paramref name="action"/> immediately when already on the UI thread, otherwise posts it.</summary>
    public static void RunOnUi(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess())
        {
            action();
            return;
        }
        Post(action);
    }

    /// <summary>Posts <paramref name="action"/> to the UI thread (or invokes inline when already on UI thread / detached).</summary>
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Current is { } dispatcher)
        {
            dispatcher.Post(action);
            return;
        }

        if (s_syncContext is { } syncCtx)
        {
            syncCtx.Post(static state => ((Action)state!)(), action);
            return;
        }

        if (s_scheduler is { } capturedScheduler)
        {
            capturedScheduler.PostToFrame(action);
            return;
        }

        if (ReactiveScheduler.Current is { } scheduler)
        {
            scheduler.PostToFrame(action);
            return;
        }

        action();
    }

    /// <summary>Executes <paramref name="action"/> on the UI thread.</summary>
    public static ValueTask InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Current is { } dispatcher)
        {
            return dispatcher.InvokeAsync(action, cancellationToken);
        }

        if (CheckAccess())
        {
            action();
            return ValueTask.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return new ValueTask(tcs.Task);
    }

    /// <summary>Executes an asynchronous delegate on the UI thread.</summary>
    public static ValueTask InvokeAsync(Func<Task> asyncAction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        if (Current is { } dispatcher)
        {
            return dispatcher.InvokeAsync(asyncAction, cancellationToken);
        }

        if (CheckAccess())
        {
            return new ValueTask(asyncAction());
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try { await asyncAction(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return new ValueTask(tcs.Task);
    }
}

/// <summary>Lightweight UI-thread periodic timer backed by <see cref="Timer"/> and <see cref="UiThreadDispatcher"/>.</summary>
internal sealed class UiTimer : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Action _tick;
    private Timer? _timer;
    private bool _running;
    private bool _disposed;

    public UiTimer(TimeSpan interval, Action tick)
    {
        _interval = interval > TimeSpan.Zero ? interval : TimeSpan.FromMilliseconds(50);
        _tick = tick ?? throw new ArgumentNullException(nameof(tick));
    }

    public bool IsEnabled => _running && !_disposed;

    public void Start()
    {
        if (_disposed) return;
        _running = true;
        _timer ??= new Timer(OnTimer, null, _interval, _interval);
        _timer.Change(_interval, _interval);
    }

    public void Stop()
    {
        _running = false;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer(object? state)
    {
        if (!_running || _disposed) return;
        UiThreadDispatcher.Post(() =>
        {
            if (!_running || _disposed) return;
            _tick();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _timer?.Dispose();
        _timer = null;
    }
}
