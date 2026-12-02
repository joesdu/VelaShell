using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;

namespace VelaShell.Services;

/// <summary>
/// 全局命令历史里的一条:在哪台主机、哪个目录、什么时候跑了什么,退出码与耗时(装了 shell 集成才有)。
/// </summary>
/// <remarks>
/// 既是内存里的条目,也是落盘的形状(SonnetDB 文档,camelCase JSON)。<see cref="ExitCode" /> 为 null
/// 表示<b>不知道</b>(没装 shell 集成、集成不报退出码、或者还没跑完就被下一条顶掉了),不等于成功。
/// </remarks>
public sealed class GlobalCommandHistoryEntry
{
    /// <summary>单调递增的序号:决定先后,也决定落在哪一段文档里。</summary>
    public long Seq { get; set; }

    /// <summary>提交的命令行(行尾空白已去掉)。</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>会话的显示名:SSH 等远程会话是 <c>用户@主机</c>,本地终端是 shell 名。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>连接配置的 Id;本地终端为 null。</summary>
    public Guid? ProfileId { get; set; }

    /// <summary>提交时 shell 上报的工作目录;没上报过为 null。</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>提交的时刻(UTC)。</summary>
    public DateTimeOffset SubmittedAt { get; set; }

    /// <summary>退出码;未知为 null(见类注释)。</summary>
    public int? ExitCode { get; set; }

    /// <summary>耗时(毫秒);未知为 null。</summary>
    public long? DurationMs { get; set; }

    /// <summary>退出码已知且非 0。</summary>
    [JsonIgnore]
    public bool IsFailure => ExitCode is { } code && code != 0;
}

/// <summary>
/// 全局命令历史(Atuin 风格):每条命令连同主机、目录、提交时刻、退出码与耗时一起记下来,跨会话、跨重启可搜。
/// </summary>
/// <remarks>
/// <para>
/// 与补全用的 <see cref="CommandHistoryService" />(500 条去重字符串)分开:那一份只管「敲过什么」,
/// 这一份是不去重的流水账。采集与配对(OSC 133 的 C / D)见 <c>ViewModels.CommandRunTracker</c>。
/// </para>
/// <para>
/// <b>只存本机</b>:文档集合 <see cref="Collection" /> 不在云同步(<c>GistSyncService</c> 只认它点名的几个集合)
/// 与会话导出的载荷里。封顶 <see cref="MaxEntries" /> 条,超出删最旧的。
/// </para>
/// <para>
/// <b>分段落盘</b>:整份历史切成每 <see cref="ChunkSize" /> 条一份文档(按序号分段,同传输队列
/// <c>TransferQueueJournal</c> 的写法),改动攒 <see cref="FlushDelay" /> 再落一次盘,只重写变过的段 ——
/// 新命令只会落在最后一段,封顶删旧只会碰最前一段,一万条也不必每次整份重写。
/// 最坏情况是进程在攒着的那一秒里被杀掉,丢的就是这一秒里的几条。
/// </para>
/// <para>
/// <b>线程契约</b>:与 <see cref="CommandHistoryService" /> 一样,所有成员都在 UI 线程访问;
/// <see cref="Changed" /> 也在 UI 线程上触发。落盘时在 UI 线程上取段的快照,再交给存储(存储自己在线程池上跑)。
/// </para>
/// <para>
/// 读写失败只记日志,不影响终端本身。读失败时本次运行只在内存里记、不落盘 ——
/// 读不出来就不知道盘上已经有哪些段,贸然写进去可能把读不出来的那份历史盖掉。
/// </para>
/// </remarks>
public sealed class GlobalCommandHistoryService
{
    private static readonly ILogger Log = AppLog.For("CommandHistory");

    /// <summary>文档集合名(用到时由引擎按需创建)。</summary>
    public const string Collection = "command_log";

    /// <summary>最多留多少条;超出删最旧的。</summary>
    public const int MaxEntries = 10_000;

    /// <summary>一份文档装多少条。</summary>
    public const int ChunkSize = 500;

    /// <summary>超过这个长度的命令行不记(多半是粘贴进来的大段文本,不是一条命令)。</summary>
    public const int MaxCommandLength = 8192;

    private const string DocumentIdPrefix = "chunk-";

    private readonly IAppDataStore? _store;
    private readonly List<GlobalCommandHistoryEntry> _entries = [];
    private readonly HashSet<long> _dirty = [];
    private readonly HashSet<long> _persisted = [];
    private readonly HashSet<string> _orphans = [with(StringComparer.Ordinal)];
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private long _nextSeq;
    private bool _loaded;
    private bool _flushScheduled;

    /// <summary>以给定的存储构造;<paramref name="store" /> 为 null 时只在内存里记。</summary>
    /// <param name="store">文档存储。</param>
    /// <param name="flushDelay">改动攒多久落一次盘;null = 1 秒。<see cref="Timeout.InfiniteTimeSpan" /> = 不自动落盘(测试里手动调 <see cref="FlushAsync" />)。</param>
    public GlobalCommandHistoryService(IAppDataStore? store, TimeSpan? flushDelay = null)
    {
        _store = store;
        FlushDelay = flushDelay ?? TimeSpan.FromSeconds(1);
        // 没有存储就没有要读的东西:一开始就算读完了。
        _loaded = store is null;
    }

    /// <summary>改动攒多久落一次盘。</summary>
    public TimeSpan FlushDelay { get; }

    /// <summary>全部条目,最旧的在前。</summary>
    public IReadOnlyList<GlobalCommandHistoryEntry> Entries => _entries;

    /// <summary>条目增删改之后触发(UI 线程)。</summary>
    public event Action? Changed;

    /// <summary>
    /// 从存储读出历史(启动时调一次)。读之前已经记下的条目接在读出来的后面;读不出来的文档下次落盘时删掉。
    /// </summary>
    public async Task LoadAsync()
    {
        if (_store is null || _loaded)
        {
            return;
        }
        List<ChunkDocument> chunks;
        List<string> unreadable = [];
        try
        {
            if (_store is ITolerantAppDataStore tolerant)
            {
                (chunks, unreadable) = await tolerant.GetAllReadableAsync<ChunkDocument>(Collection);
            }
            else
            {
                chunks = await _store.GetAllAsync<ChunkDocument>(Collection);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LogWarning("Global command history could not be read; this session keeps it in memory only: {Error}", ex.Message);
            return;
        }

        foreach (string id in unreadable)
        {
            Log.LogWarning("Global command history document {Id} is unreadable; discarding it.", id);
            _orphans.Add(id);
        }

        List<GlobalCommandHistoryEntry> early = [.. _entries];
        var bySeq = new SortedDictionary<long, GlobalCommandHistoryEntry>();
        foreach (ChunkDocument chunk in chunks)
        {
            _persisted.Add(chunk.Chunk);
            foreach (GlobalCommandHistoryEntry entry in chunk.Entries ?? [])
            {
                if (entry.Seq < 0 || string.IsNullOrEmpty(entry.Command))
                {
                    _dirty.Add(chunk.Chunk);
                    continue;
                }
                bySeq.TryAdd(entry.Seq, entry);
                // 段号与条目对不上(手改过、或以后的版本换了分段):两段都按现状重写,条目归到它该在的段。
                if (ChunkOf(entry.Seq) != chunk.Chunk)
                {
                    _dirty.Add(chunk.Chunk);
                    _dirty.Add(ChunkOf(entry.Seq));
                }
            }
        }

        _entries.Clear();
        _entries.AddRange(bySeq.Values);
        _nextSeq = _entries.Count == 0 ? 0 : _entries[^1].Seq + 1;
        // 读之前就记下的(启动早期开的终端):换成接在后面的序号 —— 它们还没落过盘(读完之前不落盘)。
        foreach (GlobalCommandHistoryEntry entry in early)
        {
            entry.Seq = _nextSeq++;
            _entries.Add(entry);
            _dirty.Add(ChunkOf(entry.Seq));
        }
        _loaded = true;
        Prune();
        Changed?.Invoke();
        if (_dirty.Count > 0 || _orphans.Count > 0)
        {
            ScheduleFlush();
        }
    }

    /// <summary>
    /// 记一条刚提交的命令,返回记下的条目(之后由 <see cref="Complete" /> 补上退出码与耗时);不记时返回 null。
    /// </summary>
    /// <remarks>
    /// 不记的:空行、行首带空格的(bash <c>HISTCONTROL=ignorespace</c> 惯例 —— 用户特意不让进历史)、
    /// 超过 <see cref="MaxCommandLength" /> 的。凭据占位填进去的那几行在上游(<c>TerminalTabViewModel.KeepOutOfCommandHistory</c>)
    /// 就挡掉了,到不了这里。
    /// </remarks>
    /// <param name="command">提交的命令行(原样,含行首空白)。</param>
    /// <param name="host">会话显示名。</param>
    /// <param name="profileId">连接配置 Id;本地终端为 null。</param>
    /// <param name="workingDirectory">工作目录;未知为 null。</param>
    /// <param name="submittedAt">提交时刻。</param>
    public GlobalCommandHistoryEntry? Record(string command, string host, Guid? profileId, string? workingDirectory, DateTimeOffset submittedAt)
    {
        if (!ShouldRecord(command))
        {
            return null;
        }
        var entry = new GlobalCommandHistoryEntry
        {
            Seq = _nextSeq++,
            Command = command.TrimEnd(),
            Host = host,
            ProfileId = profileId,
            WorkingDirectory = string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory,
            SubmittedAt = submittedAt,
        };
        _entries.Add(entry);
        _dirty.Add(ChunkOf(entry.Seq));
        Prune();
        Changed?.Invoke();
        ScheduleFlush();
        return entry;
    }

    /// <summary>这一行该不该记(见 <see cref="Record" /> 的说明)。</summary>
    public static bool ShouldRecord(string command) =>
        !string.IsNullOrWhiteSpace(command)
        && !char.IsWhiteSpace(command[0])
        && command.Length <= MaxCommandLength;

    /// <summary>给一条已记下的命令补上退出码与耗时;条目已经被删(封顶、清空)时什么都不做。</summary>
    /// <param name="entry"><see cref="Record" /> 返回的条目。</param>
    /// <param name="exitCode">退出码;未知为 null。</param>
    /// <param name="duration">耗时;未知为 null。</param>
    public void Complete(GlobalCommandHistoryEntry entry, int? exitCode, TimeSpan? duration)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Contains(entry))
        {
            return;
        }
        entry.ExitCode = exitCode;
        entry.DurationMs = duration is { } d ? Math.Max(0, (long)d.TotalMilliseconds) : null;
        _dirty.Add(ChunkOf(entry.Seq));
        Changed?.Invoke();
        ScheduleFlush();
    }

    /// <summary>清空全部历史。用户显式操作,立即落盘不防抖。</summary>
    public Task ClearAsync()
    {
        foreach (GlobalCommandHistoryEntry entry in _entries)
        {
            _dirty.Add(ChunkOf(entry.Seq));
        }
        _dirty.UnionWith(_persisted);
        _entries.Clear();
        Changed?.Invoke();
        return FlushAsync();
    }

    /// <summary>
    /// 把攒着的改动落盘(只写变过的段)。读完之前、或者读失败的这次运行里不落盘(见类注释)。
    /// 写失败只记日志,那几段记回去,下一次改动时再写。
    /// </summary>
    public async Task FlushAsync()
    {
        _flushScheduled = false;
        if (_store is null || !_loaded)
        {
            return;
        }
        await _flushLock.WaitAsync();
        try
        {
            // 在 UI 线程上取快照(本类的线程契约);之后的写入交给存储。
            List<(long Chunk, ChunkDocument? Document)> work = [.. _dirty.Order().Select(chunk => (chunk, BuildChunk(chunk)))];
            List<string> orphans = [.. _orphans];
            _dirty.Clear();
            _orphans.Clear();
            List<long> failed = [];
            foreach ((long chunk, ChunkDocument? document) in work)
            {
                try
                {
                    if (document is null)
                    {
                        if (_persisted.Contains(chunk))
                        {
                            await _store.DeleteAsync(Collection, DocumentId(chunk));
                            _persisted.Remove(chunk);
                        }
                    }
                    else
                    {
                        await _store.UpsertAsync(Collection, DocumentId(chunk), document);
                        _persisted.Add(chunk);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.LogWarning("Global command history write failed for chunk {Chunk}: {Error}", chunk, ex.Message);
                    failed.Add(chunk);
                }
            }
            foreach (string id in orphans)
            {
                try
                {
                    await _store.DeleteAsync(Collection, id);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.LogWarning("Global command history could not delete {Id}: {Error}", id, ex.Message);
                    _orphans.Add(id);
                }
            }
            // 记回去,等下一次改动再写 —— 不立刻重排:存储坏着的时候每秒重试一遍只会刷屏日志。
            _dirty.UnionWith(failed);
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>某个序号落在哪一段。</summary>
    public static long ChunkOf(long seq) => seq / ChunkSize;

    /// <summary>某一段的文档 Id。</summary>
    public static string DocumentId(long chunk) => DocumentIdPrefix + chunk.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);

    private bool Contains(GlobalCommandHistoryEntry entry)
    {
        int index = IndexOfSeq(entry.Seq);
        return index >= 0 && ReferenceEquals(_entries[index], entry);
    }

    /// <summary>按序号二分查找(条目按序号升序);找不到返回负数。</summary>
    private int IndexOfSeq(long seq)
    {
        int lo = 0, hi = _entries.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            long value = _entries[mid].Seq;
            if (value == seq)
            {
                return mid;
            }
            if (value < seq)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return -1;
    }

    /// <summary>超出上限的最旧那些删掉,它们所在的段记脏。</summary>
    private void Prune()
    {
        int excess = _entries.Count - MaxEntries;
        if (excess <= 0)
        {
            return;
        }
        for (int i = 0; i < excess; i++)
        {
            _dirty.Add(ChunkOf(_entries[i].Seq));
        }
        _entries.RemoveRange(0, excess);
    }

    /// <summary>某一段此刻该写成什么;这一段已经没有条目时返回 null(删掉这份文档)。</summary>
    private ChunkDocument? BuildChunk(long chunk)
    {
        long first = chunk * ChunkSize;
        long end = first + ChunkSize;
        List<GlobalCommandHistoryEntry> items = [.. _entries.Where(entry => entry.Seq >= first && entry.Seq < end).Select(Copy)];
        return items.Count == 0 ? null : new ChunkDocument { Chunk = chunk, Entries = items };
    }

    /// <summary>落盘用的副本:写入在 UI 线程之外进行,条目本身之后还会被 <see cref="Complete" /> 改。</summary>
    private static GlobalCommandHistoryEntry Copy(GlobalCommandHistoryEntry entry) => new()
    {
        Seq = entry.Seq,
        Command = entry.Command,
        Host = entry.Host,
        ProfileId = entry.ProfileId,
        WorkingDirectory = entry.WorkingDirectory,
        SubmittedAt = entry.SubmittedAt,
        ExitCode = entry.ExitCode,
        DurationMs = entry.DurationMs,
    };

    private void ScheduleFlush()
    {
        if (_store is null || !_loaded || _flushScheduled || FlushDelay == Timeout.InfiniteTimeSpan)
        {
            return;
        }
        _flushScheduled = true;
        _ = FlushAfterQuietPeriodAsync();
    }

    private async Task FlushAfterQuietPeriodAsync()
    {
        try
        {
            // 无 ConfigureAwait(false):延迟结束后回到 UI 线程再取快照(本类的线程契约)。
            await Task.Delay(FlushDelay);
            await FlushAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LogWarning("Global command history flush failed: {Error}", ex.Message);
        }
    }

    /// <summary>落盘的一段:<see cref="ChunkSize" /> 条一份。</summary>
    public sealed class ChunkDocument
    {
        /// <summary>段号(= 序号 / <see cref="ChunkSize" />)。</summary>
        public long Chunk { get; set; }

        /// <summary>这一段里的条目,按序号升序。</summary>
        public List<GlobalCommandHistoryEntry>? Entries { get; set; }
    }
}
