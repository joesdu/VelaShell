using System.Globalization;
using ReactiveUI;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.ViewModels;

/// <summary>命令历史窗口里的一行(包着一条 <see cref="GlobalCommandHistoryEntry" />;格式化只在绑定取值时做)。</summary>
/// <param name="entry">历史条目。</param>
public sealed class CommandHistoryRowViewModel(GlobalCommandHistoryEntry entry)
{
    /// <summary>底下的条目。</summary>
    public GlobalCommandHistoryEntry Entry { get; } = entry;

    /// <summary>提交时刻(本地时间)。</summary>
    public string Time => Entry.SubmittedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>主机。</summary>
    public string Host => Entry.Host;

    /// <summary>工作目录;未知时为空。</summary>
    public string Directory => Entry.WorkingDirectory ?? string.Empty;

    /// <summary>命令行。</summary>
    public string Command => Entry.Command;

    /// <summary>退出码;未知时为「—」。</summary>
    public string ExitCode => Entry.ExitCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "—";

    /// <summary>退出码已知且非 0(用错误色显示)。</summary>
    public bool IsFailure => Entry.IsFailure;

    /// <summary>耗时;未知时为空。</summary>
    public string Duration => Entry.DurationMs is { } ms ? SshConnectionInfoViewModel.Duration(TimeSpan.FromMilliseconds(ms)) : string.Empty;
}

/// <summary>
/// 命令历史窗口(命令面板「命令历史」/ 全局快捷键):搜索、按主机与成败筛选全局命令历史,复制或插入到当前终端。
/// </summary>
/// <remarks>
/// <para>
/// 搜索不区分大小写,空格隔开的每个词都得命中(命令、主机、目录任一处含它即算);最新的在最上面。
/// </para>
/// <para>
/// 历史变了(新命令、补上退出码)就当场重筛,选中的那一行按序号保住。窗口关掉时调 <see cref="Dispose" /> 退订。
/// 全部成员在 UI 线程访问(与 <see cref="GlobalCommandHistoryService" /> 同一条线程契约)。
/// </para>
/// </remarks>
public sealed class CommandHistoryViewModel : ReactiveObject, IDisposable
{
    /// <summary>主机筛选:全部主机。</summary>
    public const int ScopeAllHosts = 0;

    /// <summary>主机筛选:只看当前会话的主机。</summary>
    public const int ScopeCurrentHost = 1;

    private readonly GlobalCommandHistoryService _history;
    private readonly Func<CommandOrigin?> _currentSession;
    private readonly Func<string, bool> _insert;
    private bool _disposed;

    /// <summary>构造。</summary>
    /// <param name="history">全局命令历史。</param>
    /// <param name="currentSession">当前会话的来源(没有活动终端时返回 null),「当前会话的主机」筛选用。</param>
    /// <param name="insert">把命令写进当前终端(不回车);写不进去返回 false。</param>
    public CommandHistoryViewModel(GlobalCommandHistoryService history, Func<CommandOrigin?> currentSession, Func<string, bool> insert)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _currentSession = currentSession ?? throw new ArgumentNullException(nameof(currentSession));
        _insert = insert ?? throw new ArgumentNullException(nameof(insert));
        _history.Changed += Refresh;
        Refresh();
    }

    /// <summary>搜索词(空格隔开的多个词须全部命中)。</summary>
    public string SearchText
    {
        get;
        set
        {
            if (field != value)
            {
                this.RaiseAndSetIfChanged(ref field, value);
                Refresh();
            }
        }
    } = string.Empty;

    /// <summary>主机筛选:<see cref="ScopeAllHosts" /> 或 <see cref="ScopeCurrentHost" />。</summary>
    public int ScopeIndex
    {
        get;
        set
        {
            if (field != value)
            {
                this.RaiseAndSetIfChanged(ref field, value);
                Refresh();
            }
        }
    }

    /// <summary>只看失败的(退出码已知且非 0)。</summary>
    public bool OnlyFailed
    {
        get;
        set
        {
            if (field != value)
            {
                this.RaiseAndSetIfChanged(ref field, value);
                Refresh();
            }
        }
    }

    /// <summary>筛出来的行,最新的在前。</summary>
    public IReadOnlyList<CommandHistoryRowViewModel> Rows
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// <summary>选中的那一行。</summary>
    public CommandHistoryRowViewModel? SelectedRow
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasSelection));
        }
    }

    /// <summary>有选中的行(复制 / 插入按钮据此启用)。</summary>
    public bool HasSelection => SelectedRow is not null;

    /// <summary>历史里有东西(「清空」据此启用)。</summary>
    public bool HasAnyHistory => _history.Entries.Count > 0;

    /// <summary>一条都没筛出来。</summary>
    public bool IsEmpty => Rows.Count == 0;

    /// <summary>空列表时的说明:历史本来就是空的,还是筛没了。</summary>
    public string EmptyText => Strings.Get(HasAnyHistory ? "CommandHistory_NoMatch" : "CommandHistory_Empty");

    /// <summary>底部状态行:筛出几条 / 共几条,或者上一次操作的回执。</summary>
    public string StatusText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>把选中的命令写进当前终端(不回车)。没有可写的终端时在状态行说一声。</summary>
    /// <returns>写进去了为 true。</returns>
    public bool InsertSelected()
    {
        if (SelectedRow is not { } row)
        {
            return false;
        }
        bool sent = _insert(row.Command);
        StatusText = Strings.Get(sent ? "CommandHistory_Inserted" : "CommandHistory_NoTerminal");
        return sent;
    }

    /// <summary>复制之后在状态行回执一句(复制本身由视图做,它拿得到剪贴板)。</summary>
    public void NoteCopied() => StatusText = Strings.Get("CommandHistory_Copied");

    /// <summary>清空全部历史(确认由视图先问过)。</summary>
    public Task ClearAllAsync() => _history.ClearAsync();

    /// <summary>按当前的搜索词与筛选重筛一遍。</summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }
        string[] terms = SearchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        CommandOrigin? scope = ScopeIndex == ScopeCurrentHost ? _currentSession() : null;
        bool scopeUnavailable = ScopeIndex == ScopeCurrentHost && scope is null;
        IReadOnlyList<GlobalCommandHistoryEntry> entries = _history.Entries;
        var rows = new List<CommandHistoryRowViewModel>();
        if (!scopeUnavailable)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                GlobalCommandHistoryEntry entry = entries[i];
                if ((!OnlyFailed || entry.IsFailure)
                    && (scope is not { } origin || SameHost(entry, origin))
                    && Matches(entry, terms))
                {
                    rows.Add(new(entry));
                }
            }
        }
        long? selected = SelectedRow?.Entry.Seq;
        Rows = rows;
        SelectedRow = selected is { } seq ? rows.Find(row => row.Entry.Seq == seq) : null;
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(HasAnyHistory));
        this.RaisePropertyChanged(nameof(EmptyText));
        StatusText = scopeUnavailable
            ? Strings.Get("CommandHistory_NoCurrentSession")
            : Strings.Format("CommandHistory_Count", rows.Count, entries.Count);
    }

    /// <summary>每个词都要在命令、主机或目录里出现(不区分大小写)。</summary>
    internal static bool Matches(GlobalCommandHistoryEntry entry, IReadOnlyList<string> terms)
    {
        foreach (string term in terms)
        {
            if (!entry.Command.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !entry.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !(entry.WorkingDirectory?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>同一台主机:有连接配置的按配置认,本地终端按 shell 名认。</summary>
    internal static bool SameHost(GlobalCommandHistoryEntry entry, CommandOrigin origin) =>
        origin.ProfileId is { } id
            ? entry.ProfileId == id
            : entry.ProfileId is null && string.Equals(entry.Host, origin.Host, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _history.Changed -= Refresh;
    }
}
