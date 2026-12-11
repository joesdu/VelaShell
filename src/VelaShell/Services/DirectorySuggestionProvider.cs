using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;

namespace VelaShell.Services;

/// <summary>
/// 列目录时的「这一次没列成,但不是来源坏了」:本机枚举还卡在上一个目录上(离线网络盘)等。
/// 不缓存失败,也不计入停用来源的失败次数,下一次按键再试。
/// </summary>
public sealed class DirectorySourceBusyException(string message) : Exception(message);

/// <summary>
/// 终端里 <c>cd</c> 参数的目录候选(VS Code 终端补全的做法):按 shell 上报的当前目录列出子目录,
/// 每个标签一份。逐字符过滤只在内存里做,不逐字符访问文件系统。
/// </summary>
/// <remarks>
/// <para><b>开销上限。</b></para>
/// <list type="bullet">
/// <item>一个目录列一次:结果按名称排好序存下来(列表在后台线程上排,不占 UI 线程),
/// 之后每次按键二分查到前缀区间,只看区间里的那几项。</item>
/// <item>最多看 <see cref="MaxScannedEntries" /> 个条目、存 <see cref="MaxNames" /> 个名字;
/// 每个标签最多留 <see cref="Capacity" /> 个目录的结果,超出按最久未用淘汰。名称在入缓存前就按白名单筛过,
/// 不能当候选的不占内存。</item>
/// <item>同一时刻一个标签只有一次在途枚举:换了目录就取消上一次;同一目录的并发请求共用一次。</item>
/// <item>结果在回车提交命令时作废(命令可能刚建了 / 删了目录),另外最长只留 <see cref="MaxAge" />。</item>
/// <item>某个目录读不了(不存在、没权限)只记住这一个目录读不了;来源本身连着失败 <see cref="MaxConsecutiveFailures" /> 次
/// (例如对端禁用了 SFTP)就停用,直到 <see cref="Reset" />(重连),不每次按键都去开通道。</item>
/// </list>
/// </remarks>
/// <param name="context">当前的终端状态;返回 null 表示此刻不该列(没上报目录、目录已过时、主机对不上、功能关着)。</param>
/// <param name="list">列出一个目录下的子目录名(<see cref="DirectoryQuery.Parent" /> 的写法,由调用方换成本机 / SFTP 路径)。</param>
public sealed class DirectorySuggestionProvider(
    Func<DirectoryCompletionContext?> context,
    Func<string, DirectoryCompletionContext, CancellationToken, Task<RemoteSubdirectoryNames>> list) : IDisposable
{
    /// <summary>一个目录最多看多少个条目(文件也算)。</summary>
    public const int MaxScannedEntries = 20_000;

    /// <summary>一个目录最多存多少个子目录名。</summary>
    public const int MaxNames = 5_000;

    /// <summary>每个标签最多留几个目录的结果。</summary>
    public const int Capacity = 4;

    /// <summary>来源连着失败几次就停用。</summary>
    public const int MaxConsecutiveFailures = 3;

    /// <summary>结果最长留多久(别人在对端建的目录也能在这之后出现)。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private static readonly ILogger Log = AppLog.For("Suggest");

    private static readonly StringComparer NameOrder = new OrdinalIgnoreCaseThenOrdinal();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private CancellationTokenSource? _loading;
    private string? _loadingKey;
    private int _generation;
    private int _failures;
    private bool _disabled;
    private bool _disposed;

    /// <summary>解析一行输入;此刻不该列或这不是 <c>cd</c> 参数时返回 null。</summary>
    public DirectoryQuery? Parse(string input)
    {
        if (context() is not { } current)
        {
            return null;
        }
        lock (_gate)
        {
            if (_disabled || _disposed)
            {
                return null;
            }
        }
        return DirectoryCompletionSyntax.Parse(input, current);
    }

    /// <summary>
    /// 目录已经列好时同步给出候选(返回 true):<paramref name="items" /> 为 null 表示这个目录列不出来(调用方退回命令历史)。
    /// 还没列好时返回 false,并在后台开始列。
    /// </summary>
    public bool TryGetSuggestions(DirectoryQuery query, int max, out IReadOnlyList<CommandSuggestion>? items)
    {
        Task<string[]?> pending = Load(query);
        if (!pending.IsCompleted)
        {
            items = null;
            return false;
        }
        items = pending.IsCompletedSuccessfully && pending.Result is { } names ? Build(query, names, max) : null;
        return true;
    }

    /// <summary>等目录列好再给出候选;列不出来时为 null。</summary>
    public async Task<IReadOnlyList<CommandSuggestion>?> GetSuggestionsAsync(DirectoryQuery query, int max, CancellationToken cancellationToken)
    {
        string[]? names = await Load(query).WaitAsync(cancellationToken).ConfigureAwait(false);
        return names is null ? null : Build(query, names, max);
    }

    /// <summary>作废已列的结果与在途枚举(回车提交了命令、上报目录的主机变了)。</summary>
    public void Invalidate()
    {
        CancellationTokenSource? loading;
        lock (_gate)
        {
            ++_generation;
            _entries.Clear();
            loading = _loading;
            _loading = null;
            _loadingKey = null;
        }
        loading?.Cancel();
        loading?.Dispose();
    }

    /// <summary>连同失败计数与停用一起清掉(断线 / 重连)。</summary>
    public void Reset()
    {
        Invalidate();
        lock (_gate)
        {
            _failures = 0;
            _disabled = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Invalidate();
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private Task<string[]?> Load(DirectoryQuery query)
    {
        string key = query.Parent;
        CancellationTokenSource? previous = null;
        Task<string[]?> task;
        lock (_gate)
        {
            if (_disposed || _disabled)
            {
                return Task.FromResult<string[]?>(null);
            }
            if (_entries.TryGetValue(key, out Entry? existing)
                && (!existing.Task.IsCompleted || DateTime.UtcNow - existing.LoadedAt < MaxAge))
            {
                existing.LastUsed = DateTime.UtcNow;
                return existing.Task;
            }
            if (_loadingKey is not null && _loadingKey != key)
            {
                previous = _loading;
                if (_loadingKey is { } abandoned && _entries.TryGetValue(abandoned, out Entry? stale) && !stale.Task.IsCompleted)
                {
                    _entries.Remove(abandoned);
                }
            }
            _loading = new CancellationTokenSource();
            _loadingKey = key;
            CancellationToken token = _loading.Token;
            int generation = _generation;
            var entry = new Entry();
            task = entry.Task = Task.Run(() => LoadAsync(key, query.Context, entry, generation, token), CancellationToken.None);
            _entries[key] = entry;
            Evict();
        }
        previous?.Cancel();
        previous?.Dispose();
        return task;
    }

    private async Task<string[]?> LoadAsync(string key, DirectoryCompletionContext current, Entry entry, int generation, CancellationToken token)
    {
        try
        {
            RemoteSubdirectoryNames result = await list(key, current, token).ConfigureAwait(false);
            string[] names = [.. result.Names
                .Where(name => DirectoryCompletionSyntax.IsOfferable(name, current.Style))
                .Distinct(StringComparer.Ordinal)
                .Take(MaxNames)];
            Array.Sort(names, NameOrder);
            lock (_gate)
            {
                entry.LoadedAt = DateTime.UtcNow;
                if (generation == _generation)
                {
                    _failures = 0;
                    ReleaseLoading(key);
                }
            }
            if (result.Truncated && Log.IsEnabled(LogLevel.Debug))
            {
                Log.LogDebug("[dir] listing truncated after {Max} entries, kept {Count} names", MaxScannedEntries, names.Length);
            }
            return names;
        }
        catch (Exception ex) when (ex is OperationCanceledException or DirectorySourceBusyException)
        {
            // 被下一次请求顶掉、或者本机枚举还卡在上一个目录:不记成「这个目录读不了」,下次再试。
            Forget(key, entry, generation);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or VelaShell.Core.Ssh.VelaSftpOperationException)
        {
            // 这一个目录读不了(不存在、没权限、不是本机路径、路径写法本机不认):记住它读不了,直到作废,不影响来源本身。
            MarkLoaded(entry, key, generation);
            if (Log.IsEnabled(LogLevel.Debug))
            {
                Log.LogDebug("[dir] directory unavailable: {Error}", ex.Message);
            }
            return null;
        }
        catch (Exception ex)
        {
            MarkLoaded(entry, key, generation);
            lock (_gate)
            {
                if (generation == _generation && ++_failures >= MaxConsecutiveFailures)
                {
                    _disabled = true;
                }
            }
            Log.LogDebug("[dir] directory source failed ({Failures}): {Error}", _failures, ex.Message);
            return null;
        }
    }

    private void MarkLoaded(Entry entry, string key, int generation)
    {
        lock (_gate)
        {
            entry.LoadedAt = DateTime.UtcNow;
            if (generation == _generation)
            {
                ReleaseLoading(key);
            }
        }
    }

    private void Forget(string key, Entry entry, int generation)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(key);
            }
            if (generation == _generation)
            {
                ReleaseLoading(key);
            }
        }
    }

    /// <summary>在锁内调用:这一次枚举结束了,不再是「在途」。</summary>
    private void ReleaseLoading(string key)
    {
        if (_loadingKey != key)
        {
            return;
        }
        _loading?.Dispose();
        _loading = null;
        _loadingKey = null;
    }

    /// <summary>在锁内调用:超出 <see cref="Capacity" /> 时淘汰最久未用的已完成结果。</summary>
    private void Evict()
    {
        while (_entries.Count > Capacity)
        {
            string? oldest = null;
            DateTime oldestUse = DateTime.MaxValue;
            foreach ((string key, Entry entry) in _entries)
            {
                if (entry.Task.IsCompleted && entry.LastUsed < oldestUse)
                {
                    oldest = key;
                    oldestUse = entry.LastUsed;
                }
            }
            if (oldest is null)
            {
                return;
            }
            _entries.Remove(oldest);
        }
    }

    /// <summary>
    /// 在排好序的名称里二分查到前缀区间,按大小写规则与隐藏目录规则筛出候选(最多 <paramref name="max" /> 条)。
    /// 候选正文 = 整行输入 + 名称的剩余部分 + 分隔符:保留用户已键入的部分(含大小写),接受后就能接着补下一层。
    /// </summary>
    internal static IReadOnlyList<CommandSuggestion> Build(DirectoryQuery query, string[] names, int max)
    {
        string prefix = query.Name;
        bool showHidden = prefix.StartsWith('.');
        string source = Strings.Get("Svc_DirectorySuggestions");
        var items = new List<CommandSuggestion>();
        for (int i = LowerBound(names, prefix); i < names.Length && items.Count < max; i++)
        {
            string name = names[i];
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if ((!query.Context.IgnoreCase && !name.StartsWith(prefix, StringComparison.Ordinal))
                || (!showHidden && name.StartsWith('.')))
            {
                continue;
            }
            items.Add(new(query.Input + name[prefix.Length..] + query.Context.Separator, null, source, Label: name + query.Context.Separator));
        }
        return items;
    }

    /// <summary>第一个按 <see cref="NameOrder" /> 不小于 <paramref name="prefix" /> 的位置(不区分大小写的前缀区间从这里开始)。</summary>
    private static int LowerBound(string[] names, string prefix)
    {
        int low = 0;
        int high = names.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (string.Compare(names[middle], prefix, StringComparison.OrdinalIgnoreCase) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }

    private sealed class Entry
    {
        public Task<string[]?> Task { get; set; } = null!;
        public DateTime LoadedAt { get; set; } = DateTime.MinValue;
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
    }

    /// <summary>先不分大小写排(前缀区间连续),同名不同大小写再按序数排(结果稳定)。</summary>
    private sealed class OrdinalIgnoreCaseThenOrdinal : StringComparer
    {
        public override int Compare(string? x, string? y)
        {
            int order = string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            return order != 0 ? order : string.CompareOrdinal(x, y);
        }

        public override bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);

        public override int GetHashCode(string obj) => obj.GetHashCode(StringComparison.Ordinal);
    }
}
