using System.Collections.Concurrent;
using VelaShell.Core.Models;
using VelaShell.Tests.TestSupport;
using WowUI.Core;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// ViewModel 测试专用的 WowUI 无头 UI 线程泵与节点/组件树辅助：
/// 在单线程上创建 <see cref="WowUiTestSession" />，安装独立的 UI 线程同步上下文，
/// 并在异步测试体挂起期间持续排空同步上下文队列与 <see cref="WowUI.Reactive.ReactiveScheduler" /> 帧队列，
/// 保证 <c>VelaUiDispatcher.Post</c>、<c>IProgress&lt;T&gt;</c> 与 <c>await</c> 续体都在同一条 UI 线程上顺序执行，
/// 且异步续体永远不会重入到 <c>ReactiveScheduler.FlushFrame()</c> 内部。
/// </summary>
internal static class ViewModelUiHost
{
    [ThreadStatic]
    private static PumpSynchronizationContext? _currentPumpContext;

    public static Task RunOnUiAsync(
        Func<WowUiTestSession, Task> body,
        int width = 1280,
        int height = 800,
        UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Task.Run(() => HeadlessUi.RunOnUi(session => Pump(session, () => body(session)), width, height, theme));
    }

    public static Task RunOnUiAsync(
        Func<Task> body,
        int width = 1280,
        int height = 800,
        UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return RunOnUiAsync(_ => body(), width, height, theme);
    }

    public static Task RunOnUiAsync(
        Action<WowUiTestSession> body,
        int width = 1280,
        int height = 800,
        UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return RunOnUiAsync(
            session =>
            {
                body(session);
                return Task.CompletedTask;
            },
            width,
            height,
            theme);
    }

    public static Task RunOnUiAsync(
        Action body,
        int width = 1280,
        int height = 800,
        UiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return RunOnUiAsync(
            _ =>
            {
                body();
                return Task.CompletedTask;
            },
            width,
            height,
            theme);
    }

    /// <summary>同步排空当前 UI 线程同步上下文、UI 调度器与响应式帧队列上的全部待执行回调。</summary>
    public static int DrainUi(WowUiTestSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        int total = 0;
        using var scope = session.Session.Scheduler.EnterScope();
        for (int pass = 0; pass < 64; pass++)
        {
            int ran = 0;
            if (_currentPumpContext is { } pumpCtx)
            {
                ran += pumpCtx.DrainAll();
            }
            if (session.Session.Dispatcher is UiDispatcher dispatcher)
            {
                ran += dispatcher.DrainPending();
            }
            if (!session.Session.Scheduler.IsFlushing)
            {
                ran += session.Session.Scheduler.FlushFrame();
            }
            if (ran <= 0 && !session.Session.Scheduler.HasPendingFrameActions)
            {
                break;
            }
            total += Math.Max(ran, 1);
            if (ran <= 0 && session.Session.Scheduler.HasPendingFrameActions && !session.Session.IsClosed)
            {
                _ = session.RenderFrame(0.0);
            }
        }
        return total;
    }

    /// <summary>排空 UI 调度队列并渲染一帧（同步触发布局与响应式重绘）。</summary>
    public static void DrainAndRender(WowUiTestSession session, double deltaMs = 16.0)
    {
        ArgumentNullException.ThrowIfNull(session);
        DrainUi(session);
        if (!session.Session.IsClosed)
        {
            _ = session.RenderFrame(deltaMs);
        }
        DrainUi(session);
    }

    /// <summary>先序遍历组件子树（含根组件本身）。</summary>
    public static IEnumerable<WowComponent> DescendantsAndSelf(WowComponent root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var stack = new Stack<WowComponent>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            WowComponent current = stack.Pop();
            yield return current;
            IReadOnlyList<WowComponent> children = current.MountedChildren;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    /// <summary>先序遍历节点子树（含根节点本身）。</summary>
    public static IEnumerable<NodeId> NodesAndSelf(NodeArena arena, NodeId root)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (root.IsNone || !arena.IsAlive(root))
        {
            yield break;
        }
        var stack = new Stack<NodeId>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            NodeId current = stack.Pop();
            yield return current;
            ref readonly TreeTopology topology = ref arena.GetTopology(current);
            NodeId child = topology.LastChild;
            while (!child.IsNone)
            {
                stack.Push(child);
                child = arena.GetTopology(child).PrevSibling;
            }
        }
    }

    /// <summary>收集节点子树内全部非空文本节点内容。</summary>
    public static List<string> CollectTexts(NodeArena arena, NodeId root)
    {
        var texts = new List<string>();
        foreach (NodeId node in NodesAndSelf(arena, root))
        {
            string? text = arena.GetText(node);
            if (!string.IsNullOrEmpty(text))
            {
                texts.Add(text);
            }
        }
        return texts;
    }

    private static void Pump(WowUiTestSession session, Func<Task> body)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        PumpSynchronizationContext? previousPump = _currentPumpContext;
        var pumpContext = new PumpSynchronizationContext(Environment.CurrentManagedThreadId);
        _currentPumpContext = pumpContext;
        SynchronizationContext.SetSynchronizationContext(pumpContext);
        using var schedulerScope = session.Session.Scheduler.EnterScope();
        try
        {
            Task task = body();
            while (!task.IsCompleted)
            {
                if (DrainUi(session) == 0 && !task.IsCompleted)
                {
                    Thread.Sleep(1);
                }
            }
            DrainUi(session);
            task.GetAwaiter().GetResult();
        }
        finally
        {
            _currentPumpContext = previousPump;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class PumpSynchronizationContext(int uiThreadId) : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            ArgumentNullException.ThrowIfNull(d);
            _queue.Enqueue((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            ArgumentNullException.ThrowIfNull(d);
            if (Environment.CurrentManagedThreadId == uiThreadId)
            {
                d(state);
                return;
            }
            using var done = new ManualResetEventSlim(false);
            Exception? captured = null;
            _queue.Enqueue((
                s =>
                {
                    try
                    {
                        d(s);
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                },
                state));
            done.Wait();
            if (captured is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(captured);
            }
        }

        public int DrainAll()
        {
            int count = 0;
            while (_queue.TryDequeue(out (SendOrPostCallback Callback, object? State) item))
            {
                item.Callback(item.State);
                count++;
            }
            return count;
        }
    }
}

/// <summary>供插件文档/AI 区域等测试使用的轻量 <see cref="WowComponent" /> 占位组件。</summary>
internal sealed class StubWowComponent : WowComponent
{
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        ctx.CreateElement(ElementTag.Div, "StubWowComponent");
}
