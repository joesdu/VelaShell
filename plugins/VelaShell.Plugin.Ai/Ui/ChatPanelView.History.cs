using VelaShell.Plugin.Ai.Chat;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private readonly ArcScopedState<bool> _confirmClear = new(false);
    private readonly ArcScopedState<string> _renamingId = new("");
    private readonly ArcScopedState<string> _renameText = new("");
    private NodeId _streamNode = NodeId.None;
    private int _historyLoadVersion;
    private readonly ArcScopedState<bool> _showJump = new(false);
    private bool ShowJump => _showJump.Value && !IsHistoryOpen && !ShowEmptyState;
    private string JumpTip => T("ScrollToBottom");

    private void BindStream(NodeArena arena, NodeId root, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        Conversation? last = null;
        bool scheduled = false;
        bool disposed = false;
        void ReadScroll()
        {
            if (disposed || !arena.IsAlive(_streamNode)) return;
            NodeScrollState scroll = LayoutStyleTable.GetScrollState(arena, _streamNode);
            _showJump.Value = scroll.MaxScrollY - scroll.ScrollOffsetY > 12f;
        }
        void OnScroll(RoutedEvent evt)
        {
            for (NodeId id = evt.Target; !id.IsNone && arena.IsAlive(id); id = arena.GetTopology(id).Parent)
            {
                if (id != _streamNode) continue;
                scheduler.PostToFrame(ReadScroll);
                break;
            }
        }
        arena.AddEventListener(root, EventKind.Scroll, OnScroll, useCapture: true);
        disposables.Add(new ActionDisposable(() =>
        {
            disposed = true;
            if (arena.IsAlive(root)) arena.RemoveEventListener(root, EventKind.Scroll, OnScroll, useCapture: true);
        }));
        disposables.Add(new ReactiveEffect(() =>
        {
            _ = _revision.Value;
            if (IsHistoryOpen || ShowEmptyState)
            {
                last = null;
                return;
            }
            if (!ReferenceEquals(last, ActiveConversation)) _showJump.Value = false;
            last = ActiveConversation;
            if (scheduled || _showJump.Peek()) return;
            scheduled = true;
            // The new extent isn't available until layout has run. Coalesce streaming updates.
            scheduler.PostToFrame(() =>
            {
                scheduled = false;
                if (!disposed && !_showJump.Peek() && !_historyOpen.Peek()) JumpToLatest();
            });
        }, scheduler));
    }

    internal void JumpToLatest()
    {
        if (MountedArena is not { } arena || !arena.IsAlive(_streamNode)) return;
        NodeScrollState scroll = LayoutStyleTable.GetScrollState(arena, _streamNode);
        LayoutStyleTable.SetScrollOffset(arena, _streamNode, 0, scroll.MaxScrollY);
        _showJump.Value = false;
    }

    private string HistoryHeading => T("HistoryHeader");
    private string RenameTip => T("Rename");
    private string DeleteTip => T("Delete");
    private string CopyTip => T("CopyReply");
    private string TeamTitle => T("TeamConsoleTitle");
    private void OpenMessageTeam(MessageItem message)
    {
        if (message.Team is { } session) _ = OpenTeamConsoleAsync(session);
    }
    private bool CanRememberApproval => !string.IsNullOrWhiteSpace(PendingApproval?.Request.RepeatKey);
    private bool HistoryIsEmpty { get { _ = _revision.Value; return _historySessions.Count == 0; } }
    private string RenamingId => _renamingId.Value;
    private string RenameText => _renameText.Value;
    private string HistoryCountText
    {
        get
        {
            _ = _revision.Value;
            return string.IsNullOrWhiteSpace(HistorySearchText) ? _loc.F("HistoryCount", _historySessions.Count)
                : _loc.F("HistoryFiltered", HistoryRows.Count, _historySessions.Count);
        }
    }

    private string PhaseLabel(MessageItem item) => _loc[PendingApproval is not null ? "PhaseWaiting"
        : item.ToolCalls.Any(t => t.Status == ArcAgentStepStatus.Running) ? "PhaseTool"
        : item.Content.Length > 0 ? "PhaseWriting" : "PhaseThinking"];

    internal void CopyTextToClipboard(string text) => _ = CopyMessageAsync(text);

    private void CopyMessage(MessageItem item) => _ = CopyMessageAsync(item.Content);

    private async Task CopyMessageAsync(string text)
    {
        try
        {
            await _context.Clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            SetStatusSafe($"{_loc["Error"]}: {ex.Message}");
        }
    }

    internal void BeginRename(HistoryRowItem row)
    {
        _confirmClear.Value = false;
        _renameText.Value = row.Title;
        _renamingId.Value = row.ConversationId;
    }

    private void CancelRename() => _renamingId.Value = "";
    private void OnRenameChanged(string value) => _renameText.Value = value;
    private void CommitRename() => _ = RenameAsync(_renameText.Peek());

    internal async Task RenameAsync(string text)
    {
        string id = _renamingId.Peek();
        ChatSessionSummary? summary = _historySessions.Find(s => s.Id == id);
        if (summary is null || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            await _historyStore.RenameAsync(id, text.Trim(), summary.CreatedAt, summary.MessageCount);
            if (_renamingId.Peek() == id) CancelRename();
            await RefreshHistoryListAsync();
        }
        catch (Exception ex)
        {
            SetStatusSafe($"{_loc["Error"]}: {ex.Message}");
        }
    }

    private MessageItem RestoreMessage(ChatEntry row, bool user)
    {
        ChatTurnMeta? meta = row.Meta;
        string author = user ? _loc["You"] : meta is { Model.Length: > 0 } ? meta.Model : _loc["AssistantRole"];
        string time = row.At.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (user)
        {
            return new MessageItem
            {
                Id = Guid.NewGuid().ToString("N"),
                IsUser = true,
                Author = author,
                Content = row.Text,
                MetaText = time
            };
        }

        TimeSpan? elapsed = meta is { ElapsedMs: > 0 } ? TimeSpan.FromMilliseconds(meta.ElapsedMs) : null;
        string footer = meta is { Model.Length: > 0 }
            ? (elapsed is { } span ? $"{time} · {meta.Model} · {ChatFormatting.Duration(span)}" : $"{time} · {meta.Model}")
            : (elapsed is { } span2 ? $"{time} · {ChatFormatting.Duration(span2)}" : time);
        var item = new MessageItem
        {
            Id = Guid.NewGuid().ToString("N"),
            IsUser = false,
            Author = author,
            Team = meta?.Team is { } team ? new TeamConsoleSession(team, meta.Subagents ?? []) : null,
            MetaText = footer
        };
        if (meta?.Thinking is { Length: > 0 } thinking)
        {
            AppendAssistantReasoning(item, thinking);
            item.ThinkingElapsed = TimeSpan.FromMilliseconds(Math.Max(0, meta.ThinkingMs));
            item.ReasoningSeconds = item.ThinkingElapsed.Value.TotalSeconds;
        }
        if (meta?.Tools is { } tools)
        {
            foreach (ChatToolCall tool in tools)
            {
                string id = Guid.NewGuid().ToString("N");
                AddAssistantToolCall(item, id, tool.Name, tool.Arguments, isHistoryReplay: true);
                CompleteAssistantToolCall(item, id, tool.Result, isHistoryReplay: true);
            }
        }
        if (!string.IsNullOrEmpty(row.Text))
        {
            AppendAssistantText(item, row.Text);
        }
        FinishAssistantMessage(item, cancelled: false, elapsed);
        return item;
    }
}
