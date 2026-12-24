using System.Collections.Concurrent;
using VelaShell.Plugin.Ai.Ui;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Single-threaded headless WowUI + ArcDesign test host wrapping <see cref="WowUIDesktopApplication"/>
/// (<c>Headless = true</c>), <see cref="NodeArena"/>, <see cref="FlexLayoutEngine"/>, and a pumping
/// <see cref="SynchronizationContext"/> so every <c>await</c> continuation, reactive signal write,
/// and <see cref="WowUIDesktopSession.Dispose"/> executes on the owning UI thread.
/// </summary>
internal sealed class WowUiHeadlessHost
{
    private readonly WowUIDesktopSession _session;
    private readonly StyleSheetCache _cache = new();

    private WowUiHeadlessHost(WowUIDesktopSession session)
    {
        _session = session;
    }

    public NodeArena Arena => _session.Arena;
    public NodeId Root => _session.Context.Root;
    public ReactiveScheduler Scheduler => _session.Scheduler;
    public FlexLayoutEngine Layout => _session.Context.Layout;
    public IUiDispatcher Dispatcher => _session.Dispatcher;
    public WowUIDesktopSession Session => _session;

    /// <summary>Runs an asynchronous UI test body on a dedicated single-threaded WowUI headless UI thread.</summary>
    public static Task RunAsync(Func<WowUiHeadlessHost, Task> body, float width = 960f, float height = 680f, ArcThemeConfig? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            using var queue = new BlockingCollection<Action>();
            var syncContext = new PumpSynchronizationContext(queue);
            SynchronizationContext? prevSync = SynchronizationContext.Current;
            IUiDispatcher? prevDispatcher = UiThreadDispatcher.Current;

            WowUIDesktopApplication? app = null;
            WowUIDesktopSession? session = null;
            try
            {
                WowUIDesktopApplicationBuilder builder = WowUIDesktopApplication.CreateBuilder(["--headless"]);
                builder.Window.Headless = true;
                builder.Window.Width = (int)width;
                builder.Window.Height = (int)height;
                builder.Window.AutoExitAfterFrames = 0;
                builder.UseArcDesign(o => o.Theme = theme ?? ArcThemeConfig.DarkCompact);

                app = builder.Build();
                session = app.CreateSession();
                SynchronizationContext.SetSynchronizationContext(syncContext);
                var pumpDispatcher = new PumpUiDispatcher(Environment.CurrentManagedThreadId, queue, session.Scheduler);
                UiThreadDispatcher.Current = pumpDispatcher;

                var host = new WowUiHeadlessHost(session);
                Task testTask = InvokeBodyAsync(body, host, queue);

                while (!testTask.IsCompleted)
                {
                    if (queue.TryTake(out Action? work, millisecondsTimeout: 10))
                    {
                        work();
                        session.Scheduler.FlushFrame();
                    }
                    else
                    {
                        session.Scheduler.FlushFrame();
                    }
                }

                // Drain any remaining queued callbacks before disposing the session on the owning UI thread.
                while (queue.TryTake(out Action? remaining))
                {
                    remaining();
                }
                session.Scheduler.FlushFrame();
                testTask.GetAwaiter().GetResult();
                done.TrySetResult();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
            finally
            {
                try { session?.Dispose(); }
                catch (Exception disposeEx) { done.TrySetException(disposeEx); }
                try { app?.Dispose(); }
                catch (Exception disposeEx) { done.TrySetException(disposeEx); }
                UiThreadDispatcher.Current = prevDispatcher;
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        })
        {
            IsBackground = true,
            Name = "WowUI-Headless-Test"
        };

        thread.Start();
        return done.Task;
    }

    /// <summary>Runs a synchronous UI test body on a dedicated single-threaded WowUI headless UI thread.</summary>
    public static void Run(Action<WowUiHeadlessHost> body, float width = 960f, float height = 680f, ArcThemeConfig? theme = null)
        => RunAsync(host => { body(host); return Task.CompletedTask; }, width, height, theme).GetAwaiter().GetResult();

    private static async Task InvokeBodyAsync(Func<WowUiHeadlessHost, Task> body, WowUiHeadlessHost host, BlockingCollection<Action> queue)
    {
        try
        {
            await body(host);
        }
        finally
        {
            // Wake the pump loop immediately upon completion.
            try { queue.Add(static () => { }); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    /// <summary>Mounts <paramref name="component"/> under the headless root, applies ArcDesign theme, and computes layout.</summary>
    public T Mount<T>(T component, float width = 960f, float height = 680f) where T : ArcComponentBase
    {
        component.Mount(Arena, Root);
        Assert.IsFalse(component.RootNode.IsNone, $"{typeof(T).Name} did not produce a RootNode.");
        ResolvedTheme dark = ArcThemeConfig.DarkCompact.Resolve();
        component.ApplyTheme(Arena, in dark, _cache);
        Pump(width, height);
        return component;
    }

    /// <summary>Verifies Light, Dark, and Compact theme switches plus layout on <paramref name="component"/>.</summary>
    public void VerifyThemesAndLayout(ArcComponentBase component, float width = 960f, float height = 680f)
    {
        ResolvedTheme light = ArcThemeConfig.LightDefault.Resolve();
        ResolvedTheme dark = ArcThemeConfig.DarkDefault.Resolve();
        ResolvedTheme compact = ArcThemeConfig.DarkCompact.Resolve();

        component.ApplyTheme(Arena, in light, _cache);
        Pump(width, height);
        component.ApplyTheme(Arena, in dark, _cache);
        Pump(width, height);
        component.ApplyTheme(Arena, in compact, _cache);
        Pump(width, height);
    }

    /// <summary>Unmounts <paramref name="component"/>, disposes it, flushes the scheduler, and asserts zero leaked nodes.</summary>
    public void UnmountAndAssertZeroLeaks(WowComponent component, int expectedBaselineNodes = -1)
    {
        component.Unmount(Arena);
        component.Dispose();
        Scheduler.FlushFrame();
        if (expectedBaselineNodes >= 0)
        {
            Assert.AreEqual(expectedBaselineNodes, Arena.ActiveCount,
                $"{component.GetType().Name} leaked Arena nodes on unmount (expected {expectedBaselineNodes}, got {Arena.ActiveCount}).");
        }
    }

    /// <summary>Flushes queued reactive effects and computes layout + renders a headless frame.</summary>
    public void Pump(float width = 960f, float height = 680f)
    {
        Scheduler.FlushFrame();
        StyleResolver.ResolveDirtyTree(Arena, Root);
        Layout.ComputeLayout(Arena, Root, width, height);
        _session.RenderFrame(16.0);
    }

    /// <summary>Pumps asynchronous tasks and UI frames until <paramref name="condition"/> becomes true.</summary>
    public async Task PumpUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, "Condition did not become true within timeout.");
            Pump();
            await Task.Delay(10);
        }
        Pump();
    }

    private sealed class PumpSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class PumpUiDispatcher(int uiThreadId, BlockingCollection<Action> queue, ReactiveScheduler scheduler) : IUiDispatcher
    {
        public int UiThreadId => uiThreadId;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;
        public void VerifyAccess()
        {
            if (!CheckAccess()) throw new InvalidOperationException("UI access from non-UI thread.");
        }

        public void Post(Action action)
        {
            if (CheckAccess())
            {
                action();
                scheduler.FlushFrame();
                return;
            }
            try { queue.Add(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public ValueTask InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

        public ValueTask<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckAccess()) return ValueTask.FromResult(func());
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return new ValueTask<T>(tcs.Task);
        }

        public ValueTask InvokeAsync(Func<Task> asyncAction, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckAccess()) return new ValueTask(asyncAction());
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async () =>
            {
                try { await asyncAction(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return new ValueTask(tcs.Task);
        }

        public ValueTask<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckAccess()) return new ValueTask<T>(asyncFunc());
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async () =>
            {
                try { tcs.TrySetResult(await asyncFunc()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return new ValueTask<T>(tcs.Task);
        }
    }
}
