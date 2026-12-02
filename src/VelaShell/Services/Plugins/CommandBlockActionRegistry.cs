using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Terminal;
using VelaShell.Terminal.Semantics;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 插件登记的终端命令块动作(SDK 2.2.2 <see cref="ITerminalApi.RegisterCommandBlockAction" />)的宿主注册表:
/// 终端侧栏右键一条命令块时按这里列出,用户点了之后把那一块的快照交给登记它的插件。
/// </summary>
/// <remarks>
/// <para>
/// 全进程一份,由每插件一个的 <see cref="HostTerminal" /> 代为登记(它负责校验 id 归属、插件停用时撤下)。
/// 按登记先后排列;同 id 再登记替换前一份、位置不变(插件切换语言时改文字),先前那份的句柄释放时不碰后来的。
/// </para>
/// <para>
/// 插件拿到的只有用户点过的那一块,不能自己枚举命令块;快照在宿主这边已剔掉看不见的字(<see cref="CommandBlocks.OutputOf" />)。
/// </para>
/// </remarks>
public sealed class CommandBlockActionRegistry
{
    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = [];

    /// <summary>登记的动作变了(增、删、改文字)。</summary>
    public event Action? Changed;

    /// <summary>此刻登记着的动作,按登记先后。</summary>
    public IReadOnlyList<CommandBlockMenuAction> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries.Select(e => new CommandBlockMenuAction(e.Action.Id, e.Action.Title, e.Action.FailedTitle))];
        }
    }

    /// <summary>此刻登记着的动作属于哪个插件;没登记返回 null。</summary>
    public string? OwnerOf(string actionId)
    {
        lock (_gate)
        {
            return _entries.Find(e => e.Action.Id == actionId)?.PluginId;
        }
    }

    /// <summary>
    /// 登记一项动作;返回的句柄释放即撤下(只撤这一份,被同 id 的新登记替换之后再释放什么都不动)。
    /// </summary>
    /// <param name="pluginId">登记方插件 id(调用方已核对 <see cref="CommandBlockActionDescriptor.Id" /> 以它开头)。</param>
    /// <param name="action">动作。</param>
    /// <param name="log">登记方插件的日志,动作抛出的异常记在这里。</param>
    internal IDisposable Register(string pluginId, CommandBlockActionDescriptor action, IPluginLogger log)
    {
        var entry = new Entry(pluginId, action, log);
        lock (_gate)
        {
            int index = _entries.FindIndex(e => e.Action.Id == action.Id);
            if (index >= 0)
            {
                _entries[index] = entry;
            }
            else
            {
                _entries.Add(entry);
            }
        }
        Changed?.Invoke();
        return new Handle(this, entry);
    }

    /// <summary>
    /// 把命令块交给登记了 <paramref name="actionId" /> 的插件(后台线程上执行,异常记入插件日志)。
    /// 动作已经不在(插件刚停用)时返回 false。
    /// </summary>
    public bool Invoke(string actionId, TerminalCommandBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        Entry? entry;
        lock (_gate)
        {
            entry = _entries.Find(e => e.Action.Id == actionId);
        }
        if (entry is null)
        {
            return false;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await entry.Action.ExecuteAsync(block, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                entry.Log.Error($"Command block action '{actionId}' threw.", ex);
            }
        });
        return true;
    }

    private void Remove(Entry entry)
    {
        bool removed;
        lock (_gate)
        {
            removed = _entries.Remove(entry);
        }
        if (removed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>一份登记。按引用比较:同一个描述符再登记一次也是新的一份,旧句柄撤不掉它。</summary>
    private sealed class Entry(string pluginId, CommandBlockActionDescriptor action, IPluginLogger log)
    {
        public string PluginId { get; } = pluginId;
        public CommandBlockActionDescriptor Action { get; } = action;
        public IPluginLogger Log { get; } = log;
    }

    private sealed class Handle(CommandBlockActionRegistry owner, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(entry);
            }
        }
    }
}
