namespace VelaShell.Services;

/// <summary>一条命令是在哪儿提交的:会话显示名、连接配置 Id(本地终端为 null)、当时的工作目录。</summary>
/// <param name="Host">会话显示名(<c>用户@主机</c> 或本地 shell 名)。</param>
/// <param name="ProfileId">连接配置 Id;本地终端为 null。</param>
/// <param name="WorkingDirectory">工作目录;未知为 null。</param>
public readonly record struct CommandOrigin(string Host, Guid? ProfileId, string? WorkingDirectory);

/// <summary>
/// 一个终端标签的命令配对器:把「提交了一行」与 OSC 133 的「开始执行(C)」「结束(D)」配成一条
/// 带退出码与耗时的全局命令历史(<see cref="GlobalCommandHistoryService" />)。
/// </summary>
/// <remarks>
/// <para>
/// <b>先记后补</b>:提交的那一刻就记下(窗口里立刻看得到),C 记下开始时刻,D 补上退出码与耗时。
/// 没装 shell 集成的会话没有 C / D,条目就只有命令、退出码一直是「未知」—— 不当成功。
/// 下一行提交时上一条还没等到 D,上一条照样留着,退出码未知。
/// </para>
/// <para>
/// <b>D 只认有 C 在前的</b>:bash 的集成每画一次提示符都发 <c>D;$?</c>(空回车也发、报的是上一条的退出码),
/// 嵌套进一台没装集成的机器时外层 shell 的 D 也会在里面的命令之后才到。所以一条命令没见过 C,
/// 来了 D 也不算它的 —— 除非这个标签从来没见过 C(老 bash 没有 PS0,集成只发 A / D):
/// 那时 D 就是它的结束,耗时从提交算起。
/// </para>
/// <para>
/// <b>C / D 跑到提交前面</b>:回显校验失败时提交要晚 200ms 才报(见 <c>TerminalTabViewModel</c>),
/// 快的命令这时已经跑完。没有待配对的条目时收到的 C / D 先存着,提交在 <see cref="OrphanWindow" /> 之内到来就认领。
/// </para>
/// <para>线程:全部在 UI 线程上调用(宿主从标签的 UI 线程事件接进来)。</para>
/// </remarks>
/// <param name="history">记到哪里。</param>
/// <param name="origin">提交那一刻的来源(主机、配置、目录)。</param>
public sealed class CommandRunTracker(GlobalCommandHistoryService history, Func<CommandOrigin> origin)
{
    /// <summary>提交之前到的 C / D 最多早多久还认作这一行的(覆盖回显校验那 200ms 的延迟,留足余量)。</summary>
    public static readonly TimeSpan OrphanWindow = TimeSpan.FromSeconds(1);

    private Pending? _pending;
    private DateTimeOffset? _orphanStart;
    private (int? ExitCode, DateTimeOffset At)? _orphanFinish;
    private bool _hasSeenStart;

    /// <summary>提交了一行(已过回显校验与凭据过滤)。</summary>
    /// <param name="command">命令行原文(含行首空白)。</param>
    /// <param name="at">提交时刻。</param>
    public void OnSubmitted(string command, DateTimeOffset at)
    {
        // 上一条还在等 D:就此放下,条目留着(退出码未知)。
        _pending = null;
        CommandOrigin source = origin();
        GlobalCommandHistoryEntry? entry = history.Record(command, source.Host, source.ProfileId, source.WorkingDirectory, at);
        // 不记的那一行(行首空格……)也占住配对位:它自己的 C / D 不能被下一条认领。
        var pending = new Pending(entry, at);
        _pending = pending;
        if (_orphanStart is { } start && at - start <= OrphanWindow && start <= at)
        {
            pending.StartedAt = start;
            if (_orphanFinish is { } finish)
            {
                Finish(pending, finish.ExitCode, finish.At);
            }
        }
        _orphanStart = null;
        _orphanFinish = null;
    }

    /// <summary>收到 C(命令开始执行)。</summary>
    /// <param name="at">收到的时刻。</param>
    public void OnStarted(DateTimeOffset at)
    {
        _hasSeenStart = true;
        if (_pending is { StartedAt: null } pending)
        {
            pending.StartedAt = at;
            return;
        }
        // 没有等着开始的条目:可能是提交晚到(见类注释),先存着。
        _orphanStart = at;
        _orphanFinish = null;
    }

    /// <summary>收到 D(或 A 补发的结束)。</summary>
    /// <param name="exitCode">退出码;未知为 null。</param>
    /// <param name="at">收到的时刻。</param>
    public void OnFinished(int? exitCode, DateTimeOffset at)
    {
        if (_pending is { } pending)
        {
            if (pending.StartedAt is not null || !_hasSeenStart)
            {
                Finish(pending, exitCode, at);
            }
            return;
        }
        if (_orphanStart is not null && _orphanFinish is null)
        {
            _orphanFinish = (exitCode, at);
        }
    }

    private void Finish(Pending pending, int? exitCode, DateTimeOffset at)
    {
        if (ReferenceEquals(_pending, pending))
        {
            _pending = null;
        }
        if (pending.Entry is not { } entry)
        {
            return;
        }
        DateTimeOffset from = pending.StartedAt ?? pending.SubmittedAt;
        history.Complete(entry, exitCode, at >= from ? at - from : TimeSpan.Zero);
    }

    /// <summary>等着配对的那一条(<see cref="Entry" /> 为 null:那一行没记,只占位)。</summary>
    private sealed class Pending(GlobalCommandHistoryEntry? entry, DateTimeOffset submittedAt)
    {
        public GlobalCommandHistoryEntry? Entry { get; } = entry;

        public DateTimeOffset SubmittedAt { get; } = submittedAt;

        public DateTimeOffset? StartedAt { get; set; }
    }
}
