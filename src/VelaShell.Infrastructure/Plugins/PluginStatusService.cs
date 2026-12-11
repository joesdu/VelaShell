using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Infrastructure.Plugins;

/// <summary>插件管理那一行此刻该显示的状态(只有字符串与数字,不带插件的回调)。</summary>
/// <param name="Text">状态文字(一行纯文本)。</param>
/// <param name="Level">轻重。</param>
/// <param name="IsLive">插件这一次激活里自己设的为真;为假是上次留下的那句(插件没激活,或激活后还没设过),灰显。</param>
/// <param name="ActionLabel">按钮文字;<see langword="null" /> = 没有按钮。</param>
/// <param name="IsActionRunning">按钮的回调正在跑(这时按钮不可用)。</param>
/// <param name="Revision">这一份状态的序号,点按钮时带回(见 <see cref="PluginStatusService.RunActionAsync" />)。</param>
public sealed record PluginStatusSnapshot(
    string Text,
    PluginStatusLevel Level,
    bool IsLive,
    string? ActionLabel = null,
    bool IsActionRunning = false,
    long Revision = 0);

/// <summary>
/// 插件在「插件管理」自己那一行上显示的状态(SDK 的 <see cref="IUiApi.SetPluginStatusAsync" /> 与隔离模式的 <c>ui/status</c>)
/// 在宿主这边的唯一入口:每个插件至多一条,一句文字外加至多一个按钮。
/// 进程内(<c>PluginUiApi</c>)与隔离(<c>PluginCapabilityRouter</c> 经插件上下文的界面能力)走的是同一个实例。
/// </summary>
/// <remarks>
/// <para>
/// 文字与级别按插件记、跨重启保留(<see cref="IAppDataStore" /> 的 <c>app_config/plugin_statuses</c>),卸载插件时删。
/// 按钮的回调是插件的委托,只活在插件这一次激活的 <see cref="PluginStatusSession" /> 里:停用、重载、崩溃时随会话丢掉,
/// 不扣住插件的可收集 ALC。
/// </para>
/// </remarks>
public sealed class PluginStatusService(IAppDataStore? store = null)
{
    private const string Collection = "app_config";
    private const string StatusesDocument = "plugin_statuses";

    private static readonly ILogger Log = AppLog.For("PluginStatus");

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _storeGate = new(1, 1);

    /// <summary>每插件最后一次的文字与级别;值为 null 是「这次运行里清掉了」,读盘时不许再冒出来。</summary>
    private readonly Dictionary<string, SavedStatus?> _saved = [with(StringComparer.Ordinal)];

    /// <summary>这一次激活里设过状态、还没停用的插件。</summary>
    private readonly Dictionary<string, PluginStatusSession> _live = [with(StringComparer.Ordinal)];
    private long _revision;
    private bool _loaded;
    private bool _dirty;

    private sealed record SavedStatus(string Text, PluginStatusLevel Level);

    private sealed record StatusesDoc(Dictionary<string, SavedStatus> Plugins);

    /// <summary>某插件的状态变了(插件管理页据此刷新那一行);在任意线程触发。</summary>
    public event Action<string>? Changed;

    /// <summary>为插件的这一次激活开一份会话;插件停用时释放它。</summary>
    /// <param name="pluginId">宿主确认的插件 id。</param>
    /// <param name="log">插件日志(按钮回调的异常记在这里)。</param>
    public PluginStatusSession Open(string pluginId, IPluginLogger log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(log);
        return new(this, pluginId, log);
    }

    /// <summary>某插件此刻该显示的状态;没有为 <see langword="null" />。上次留下的要先 <see cref="LoadAsync" /> 过才看得到。</summary>
    public PluginStatusSnapshot? Get(string pluginId)
    {
        lock (_gate)
        {
            if (_saved.GetValueOrDefault(pluginId) is not { } saved)
            {
                return null;
            }
            return _live.TryGetValue(pluginId, out PluginStatusSession? session)
                ? new(saved.Text, saved.Level, IsLive: true, session.Action?.Label,
                    session.Action is { } action && session.Running.Contains(action.Label), session.Revision)
                : new(saved.Text, saved.Level, IsLive: false);
        }
    }

    /// <summary>
    /// 用户点了状态旁边的按钮:在后台线程调插件的回调,异常记进插件日志。
    /// <paramref name="revision" /> 已经不是当前那一份、没有按钮、或同一个按钮的上一次还没跑完时什么都不做。
    /// </summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="revision">用户看到的那一份的 <see cref="PluginStatusSnapshot.Revision" />:点在旧按钮上不能跑新按钮的动作。</param>
    public async Task RunActionAsync(string pluginId, long revision)
    {
        PluginStatusSession? session;
        PluginStatusAction? action;
        lock (_gate)
        {
            if (!_live.TryGetValue(pluginId, out session)
                || session.Revision != revision
                || session.Action is not { } current
                // 按按钮文字防重入,而不是整条状态:「登录」还在跑时插件换上的「取消」得点得动。
                || !session.Running.Add(current.Label))
            {
                return;
            }
            action = current;
        }
        RaiseChanged(pluginId);
        CancellationToken stopping = session.Stopping;
        try
        {
            await Task.Run(() => action.ExecuteAsync(stopping), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // 插件停用了:不是它的错。
        }
        catch (Exception ex)
        {
            session.Log.Error($"Plugin status action '{action.Label}' threw.", ex);
        }
        finally
        {
            lock (_gate)
            {
                session.Running.Remove(action.Label);
            }
            RaiseChanged(pluginId);
        }
    }

    /// <summary>插件被卸载:删掉它的状态。</summary>
    public async Task ForgetPluginAsync(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        lock (_gate)
        {
            _live.Remove(pluginId);
            _saved[pluginId] = null;
            _dirty = true;
        }
        RaiseChanged(pluginId);
        await SaveAsync().ConfigureAwait(false);
    }

    /// <summary>启动清扫:不在 <paramref name="installed" /> 中的插件(目录在宿主没运行时被删掉)的状态一并删掉。</summary>
    public async Task SweepUninstalledAsync(IReadOnlySet<string> installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        await LoadAsync().ConfigureAwait(false);
        string[] orphans;
        lock (_gate)
        {
            orphans = [.. _saved.Where(pair => pair.Value is not null && !installed.Contains(pair.Key)).Select(pair => pair.Key)];
        }
        foreach (string pluginId in orphans)
        {
            await ForgetPluginAsync(pluginId).ConfigureAwait(false);
        }
    }

    /// <summary>把上次留下的状态读进来(只读一次)。</summary>
    public async Task LoadAsync()
    {
        if (Volatile.Read(ref _loaded))
        {
            return;
        }
        await _storeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LoadCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>设置或清除状态。第一个 await 之前就已生效,之后只剩落盘:先调用的不会盖掉后调用的。</summary>
    internal async Task SetAsync(PluginStatusSession session, PluginStatus? status, CancellationToken cancellationToken)
    {
        status = status?.Normalize();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(session.IsClosed, session);
            SavedStatus? saved = status is null ? null : new(status.Text, status.Level);
            if (!_saved.TryGetValue(session.PluginId, out SavedStatus? previous) || previous != saved)
            {
                _saved[session.PluginId] = saved;
                _dirty = true;
            }
            session.Action = status?.Action;
            session.Revision = ++_revision;
            if (status is null)
            {
                _live.Remove(session.PluginId);
            }
            else
            {
                _live[session.PluginId] = session;
            }
        }
        RaiseChanged(session.PluginId);
        // 令牌只取消这一次请求,不撤回已经设好的状态,所以落盘不跟它走。
        await SaveAsync().ConfigureAwait(false);
    }

    /// <summary>插件停用:丢掉回调,那一行变回「上次那句」。返回 false 是早就关过了。</summary>
    internal bool Close(PluginStatusSession session)
    {
        lock (_gate)
        {
            if (session.IsClosed)
            {
                return false;
            }
            session.IsClosed = true;
            session.Action = null;
            if (_live.GetValueOrDefault(session.PluginId) == session)
            {
                _live.Remove(session.PluginId);
            }
        }
        RaiseChanged(session.PluginId);
        return true;
    }

    private void RaiseChanged(string pluginId)
    {
        try
        {
            Changed?.Invoke(pluginId);
        }
        catch (Exception ex)
        {
            // 订阅方(界面)的异常不回灌给插件的调用。
            Log.LogWarning("Plugin status change handler threw: {Error}", ex.Message);
        }
    }

    /// <summary>调用方握着 <see cref="_storeGate" />。</summary>
    private async Task LoadCoreAsync()
    {
        if (_loaded)
        {
            return;
        }
        StatusesDoc? doc = null;
        if (store is not null)
        {
            try
            {
                doc = await store.GetAsync<StatusesDoc>(Collection, StatusesDocument).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 读不出来就当没有:丢的只是几句灰字,插件下次激活会重新设。
                Log.LogWarning("Could not read plugin statuses: {Error}", ex.Message);
            }
        }
        lock (_gate)
        {
            foreach ((string pluginId, SavedStatus status) in doc?.Plugins ?? [])
            {
                // TryAdd:这次运行里已经设过或清掉的,以这次的为准。
                _saved.TryAdd(pluginId, status);
            }
        }
        Volatile.Write(ref _loaded, true);
    }

    private async Task SaveAsync()
    {
        if (store is null)
        {
            return;
        }
        await _storeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 先并上盘里的,免得整份覆盖时把还没激活的插件的那几句抹掉。
            await LoadCoreAsync().ConfigureAwait(false);
            StatusesDoc snapshot;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return; // 排队期间已由前一个一并写进去了。
                }
                _dirty = false;
                snapshot = new(_saved.Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal));
            }
            await store.UpsertAsync(Collection, StatusesDocument, snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 落盘失败只影响下次启动;这次运行里照样显示。
            Log.LogWarning("Could not save plugin statuses: {Error}", ex.Message);
        }
        finally
        {
            _storeGate.Release();
        }
    }
}

/// <summary>某插件一次激活期间的状态会话(见 <see cref="PluginStatusService.Open" />);插件的按钮回调只存在这里。</summary>
public sealed class PluginStatusSession : IDisposable
{
    private readonly PluginStatusService _owner;

    // 只用来发停用信号,没有定时器也没有联动注册,不必释放;释放了反而让插件手里的令牌一碰就抛。
    private readonly CancellationTokenSource _stopping = new();

    internal PluginStatusSession(PluginStatusService owner, string pluginId, IPluginLogger log)
    {
        _owner = owner;
        PluginId = pluginId;
        Log = log;
    }

    internal string PluginId { get; }

    internal IPluginLogger Log { get; }

    internal CancellationToken Stopping => _stopping.Token;

    // 以下几项都由 PluginStatusService 在它的锁里读写。
    internal bool IsClosed { get; set; }

    internal PluginStatusAction? Action { get; set; }

    internal long Revision { get; set; }

    /// <summary>回调正在跑的按钮(按文字记)。</summary>
    internal HashSet<string> Running { get; } = [with(StringComparer.Ordinal)];

    /// <summary>设置或清除状态(<see cref="IUiApi.SetPluginStatusAsync" /> 的实现)。</summary>
    /// <exception cref="ArgumentException">状态不合格。</exception>
    /// <exception cref="ObjectDisposedException">插件已经停用。</exception>
    public Task SetAsync(PluginStatus? status, CancellationToken cancellationToken = default) =>
        _owner.SetAsync(this, status, cancellationToken);

    /// <summary>插件停用:丢掉按钮回调,并取消还在跑的那一个。</summary>
    public void Dispose()
    {
        if (!_owner.Close(this))
        {
            return;
        }
        try
        {
            _stopping.Cancel();
        }
        catch (Exception ex)
        {
            // 插件挂在令牌上的回调抛的。
            Log.Error("A plugin status action threw while being cancelled.", ex);
        }
    }
}
