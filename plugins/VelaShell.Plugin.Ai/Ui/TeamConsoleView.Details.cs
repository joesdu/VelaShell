using System.Globalization;
using VelaShell.Plugin.Ai.Agent;
using WowUI.ArcDesign;
using WowUI.Core;

namespace VelaShell.Plugin.Ai.Ui;

public sealed partial class TeamConsoleView
{
    private sealed record Detail(string? Member = null, string? TaskId = null, string? From = null, string? To = null, TeamMessageInfo? Focus = null);
    private sealed record MessageRow(int Index, TeamMessageInfo Message, string Heading, string Summary, string Task);
    private readonly Stack<Detail> _history = [];
    private readonly ArcScopedState<Detail?> _detail = new(null);
    private readonly ArcScopedState<string> _actionResult = new("");
    private readonly ArcScopedState<string> _rail = new("roster");
    private readonly ArcScopedState<string> _party = new("all");
    private readonly ArcScopedState<string> _kind = new("all");
    private readonly ArcScopedState<string> _query = new("");
    private static readonly string[] Kinds = ["assign", "report", "handoff", "review", "peer", "system"];
    private string? _cancelledRun;
    private TeamTaskInfo? _retrying;

    private string Party(string id) => id switch
    {
        TeamConsoleModel.Lead => _loc["TeamLead"], "all" => _loc["TeamAll"], "system" or "engine" => _loc["TeamEngine"], _ => id
    };

    private string MessageKind(string kind) => _loc[kind switch
    {
        "assign" => "TeamMsgAssign", "report" => "TeamMsgReport", "handoff" => "TeamMsgHandoff",
        "review" => "TeamMsgReview", "peer" => "TeamMsgPeer", _ => "TeamMsgSystem"
    }];

    private TeamTaskInfo? FindTask(string? id) => Team.Tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
    private string Refer(string id) => FindTask(id) is { } task ? ChatFormatting.OneLine(task.Title, 32) : "#" + id;
    private string Heading(TeamMessageInfo m) => $"{m.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · {Party(m.From)} → {Party(m.To)} · {MessageKind(m.Kind)}";
    private List<MessageRow> Rows(IEnumerable<TeamMessageInfo> messages) => [.. messages.Select((m, i) =>
        new MessageRow(i, m, Heading(m), ChatFormatting.OneLine(m.Text, 128), m.TaskId is { } id ? Refer(id) : ""))];

    private IReadOnlyList<ArcTabItem> RailTabs => [new("roster", _loc["TeamRailRoster"]), new("feed", $"{_loc["TeamRailFeed"]} · {MessagesCountText}")];
    private IReadOnlyList<ArcTabItem> KindTabs => [new("all", _loc["TeamFeedAllKinds"]), .. Kinds.Select(k => new ArcTabItem(k, MessageKind(k)))];
    private IReadOnlyList<ArcTabItem> PartyTabs => [new("all", _loc["TeamFeedAllMembers"]), new("lead", Party("lead")), .. Team.Members.Select(m => new ArcTabItem(m.Name, m.Name))];
    internal void ShowRail(string page) => _rail.Value = page;
    internal void SetFeedParty(string party) => _party.Value = party;
    internal void SetFeedKind(string kind) => _kind.Value = kind;
    internal void SetFeedQuery(string query) => _query.Value = query;
    internal IEnumerable<TeamMessageInfo> FilteredMessages
    {
        get
        {
            string party = _party.Value, kind = _kind.Value, search = _query.Value.Trim();
            return Team.Messages.Reverse().Where(m => (party == "all" || TeamConsoleModel.Involves(m, party))
                && (kind == "all" || m.Kind == kind || (kind == "system" && !Kinds.Contains(m.Kind)))
                && m.Text.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
    }
    private List<MessageRow> FeedRows => Rows(FilteredMessages.Take(200));
    private TeamMessageInfo? LatestMessage => Team.Messages.Count == 0 ? null : Team.Messages[^1];
    private string Ticker => LatestMessage is { } m ? $"{Heading(m)} · {ChatFormatting.OneLine(m.Text, 72)}" : _loc["TeamTickerEmpty"];
    private void OpenLatest()
    {
        if (LatestMessage is { } m) OpenMessage(m);
    }

    private void Navigate(Detail next)
    {
        if (_detail.Peek() is { } current)
        {
            if (current == next) return;
            _history.Push(current);
        }
        _actionResult.Value = "";
        _detail.Value = next;
    }

    public void SelectMember(string name) => Navigate(new(Member: name));
    internal void SelectTask(string id) => Navigate(new(TaskId: id));
    private void OpenMessage(TeamMessageInfo m) => Navigate(new(From: m.From, To: m.To, Focus: m));
    private void OpenPair(string a, string b) => Navigate(new(From: a, To: b));
    internal void DrawerBack()
    {
        _actionResult.Value = "";
        _detail.Value = _history.TryPop(out Detail? previous) ? previous : null;
    }
    internal void CloseDrawer()
    {
        _history.Clear();
        _detail.Value = null;
        _actionResult.Value = "";
    }
    private void HandleKeyDown(RoutedEvent e)
    {
        if (_detail.Peek() is null || e.KeyCode != (int)VirtualKey.Escape) return;
        e.PreventDefault();
        e.StopPropagation();
        CloseDrawer();
    }

    public string SelectedMemberTitle => _detail.Value?.Member ?? "";
    private MemberRow? SelectedMember => Members.FirstOrDefault(m => m.Id == SelectedMemberTitle);
    private TeamTaskInfo? SelectedTask => FindTask(_detail.Value?.TaskId);
    private SubagentSnapshot? SelectedRun => SelectedTask is { } t ? TeamConsoleModel.RunOf(t, Runs) : null;
    public string SelectedMemberSummary => SelectedMember?.Activity ?? "";
    private string DrawerTitle => _detail.Value switch
    {
        { Member: { } member } => Party(member),
        { TaskId: { } id } => Refer(id),
        { From: { } a, To: { } b } => _loc.F("TeamPairTitle", Party(a), Party(b)),
        _ => ""
    };
    private bool HasBack { get { _ = _detail.Value; return _history.Count > 0; } }
    private string TaskReport => SelectedRun?.Output is { Length: > 0 } output ? output : SelectedTask?.Report ?? "";
    private string TaskErrors => SelectedRun is { Errors.Count: > 0 } r ? string.Join(Environment.NewLine, r.Errors) : "";
    private bool PartialReport => SelectedRun is { Status: "failed" or "timed_out" or "cancelled", Output.Length: > 0 };
    private string DetailDescription
    {
        get
        {
            if (SelectedMember is { } member)
                return $"{member.Role} · {member.Model} · {member.State}\n{member.Activity}";
            if (SelectedTask is { } task)
                return $"{TaskLabel(task)} · {Timing(task)}\n{TaskNote(task)}";
            return "";
        }
    }
    private string DetailUsage
    {
        get
        {
            if (SelectedMember is { Usage: { } u } selected)
            {
                int sent = Team.Messages.Count(m => m.From == SelectedMemberTitle);
                int received = Team.Messages.Count(m => m.From != SelectedMemberTitle && TeamConsoleModel.Involves(m, SelectedMemberTitle));
                return $"{TokenLine(u.Input, u.Cached, u.Output)} · {selected.Context}\n{_loc["TeamCellSentReceived"]}: {sent} / {received}";
            }
            return SelectedRun is { } r ? $"{ModelLine(r.ModelId)} · {TokenLine(r.InputTokens, r.CachedInputTokens, r.OutputTokens)}" : "";
        }
    }
    private string DetailTools => string.Join(" · ", (SelectedMember?.Usage?.Tools ?? SelectedRun?.ToolsUsed ?? []).Select(t => $"{t.Name} ×{t.Count}"));
    private string DetailTaskLabel => _detail.Value?.Member is not null ? _loc["TeamSecOwned"] : _loc["TeamSecUpstream"];
    private List<TeamTaskInfo> RelatedTasks => _detail.Value switch
    {
        { Member: { } member } => [.. Team.Tasks.Where(t => member == TeamConsoleModel.Lead || t.Assignee == member)],
        { TaskId: { } id } when FindTask(id) is { } t => [.. t.DependsOn.Select(FindTask).OfType<TeamTaskInfo>()],
        _ => []
    };
    private sealed record Contact(string Id, string Label);
    private List<Contact> Contacts
    {
        get
        {
            List<Contact> result = [];
            if (SelectedTask is { } task)
            {
                result.Add(new(task.Assignee, $"{_loc["TeamSecOwner"]} · {Party(task.Assignee)}"));
                if (Team.Tasks.FirstOrDefault(t => string.Equals(t.Verifies, task.Id, StringComparison.OrdinalIgnoreCase)) is { } review && review.Assignee != task.Assignee)
                    result.Add(new(review.Assignee, $"{_loc["TeamSecReviewer"]} · {Party(review.Assignee)}"));
            }
            else if (_detail.Value?.Member is { } name)
            {
                foreach (MemberRow member in Members.Where(m => m.Id != name))
                {
                    int count = TeamConsoleModel.Between(Team, name, member.Id).Count();
                    if (count > 0) result.Add(new(member.Id, $"{member.Name} · {_loc.F("TeamMessageCount", count)}"));
                }
            }
            return result;
        }
    }
    private void OpenContact(Contact contact)
    {
        if (_detail.Peek()?.Member is { } id) OpenPair(id, contact.Id);
        else SelectMember(contact.Id);
    }
    private bool Conversation => _detail.Value?.From is not null;
    private List<MessageRow> RelatedMessages => _detail.Value switch
    {
        { Member: { } member } => Rows(Team.Messages.Reverse().Where(m => TeamConsoleModel.Involves(m, member)).Take(20)),
        { TaskId: { } id } => Rows(Team.Messages.Reverse().Where(m => string.Equals(m.TaskId, id, StringComparison.OrdinalIgnoreCase))),
        { From: { } a, To: { } b } => Rows(TeamConsoleModel.Between(Team, a, b)),
        _ => []
    };
    private bool IsFocus(MessageRow row) => _detail.Value?.Focus == row.Message;
    internal bool CanCancel => _session.Cancel is not null && SelectedTask?.Status == "running"
        && SelectedRun is { IsTerminal: false } run && run.SubagentId != _cancelledRun;
    internal bool CanRetry => _session.Retry is not null && SelectedTask is { Status: "failed" or "cancelled" or "blocked" or "timed_out" } task && task != _retrying;
    private string RetryHint => _loc[SelectedTask?.Status == "blocked" ? "TeamRetryHintBlocked" : "TeamRetryHint"];
    private List<TeamMemberInfo> Replacements => [.. Team.Members.Where(m => m.Name != SelectedTask?.Assignee)];
    internal void CancelSelected()
    {
        if (!CanCancel || SelectedRun is not { } run || _session.Cancel is not { } cancel) return;
        _cancelledRun = run.SubagentId;
        cancel(run.SubagentId);
        Refresh();
    }
    internal void RetrySelected(string? assignee)
    {
        if (!CanRetry || SelectedTask is not { } task || _session.Retry is not { } retry) return;
        string answer = retry(task.Id, assignee);
        bool accepted = answer.StartsWith("Retrying", StringComparison.Ordinal);
        _retrying = accepted ? task : null;
        _actionResult.Value = accepted ? "" : answer;
        Refresh();
    }
}
