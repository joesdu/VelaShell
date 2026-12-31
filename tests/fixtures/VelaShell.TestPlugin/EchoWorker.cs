using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Sessions;

namespace VelaShell.TestPlugin;

/// <summary>
/// worker 用例的夹具:回显参数、经宿主能力代理数会话、模拟挂起与失败,用来断言进程边界与生命周期。
/// 刻意不标 <see cref="VelaPluginAttribute" /> —— worker 不是插件发现的入口。
/// </summary>
public sealed class EchoWorker : IPluginWorker
{
    private IPluginContext? _context;
    private bool _alcUnloading;

    /// <inheritdoc />
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _alcUnloading = false;
        if (AssemblyLoadContext.GetLoadContext(typeof(EchoWorker).Assembly) is { } alc)
        {
            alc.Unloading += _ => _alcUnloading = true;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        IPluginContext context = _context ?? throw new InvalidOperationException("Worker is not active.");
        switch (method)
        {
            case "status":
                IReadOnlyList<SessionInfo> sessions = await context.Sessions.ListAsync(cancellationToken);
                return JsonSerializer.SerializeToElement(new { Environment.ProcessId, Sessions = sessions.Count });
            case "echo":
                return payload?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null);
            case "wait":
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return JsonSerializer.SerializeToElement(false);
            case "ui":
                await context.Ui.ShowPanelAsync(new() { Title = "worker" }, static () => new object(), cancellationToken);
                return JsonSerializer.SerializeToElement(false);
            case "business-timeout":
                throw new TimeoutException("A business operation inside the worker timed out.");
            case "gc-and-lazy-load":
                string assemblyPath = payload?.GetProperty("Path").GetString()
                    ?? throw new ArgumentException("Missing assembly path.");
                for (int i = 0; i < 3; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                AssemblyLoadContext loadContext = AssemblyLoadContext.GetLoadContext(typeof(EchoWorker).Assembly)
                    ?? throw new InvalidOperationException("Worker assembly is not in an AssemblyLoadContext.");
                Assembly loaded = loadContext.LoadFromAssemblyPath(assemblyPath);
                return JsonSerializer.SerializeToElement(new
                {
                    Unloading = _alcUnloading,
                    LoadedName = loaded.GetName().Name
                });
            default:
                throw new ArgumentException($"Unknown worker operation '{method}'.");
        }
    }

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken cancellationToken)
    {
        _context = null;
        return Task.CompletedTask;
    }
}
