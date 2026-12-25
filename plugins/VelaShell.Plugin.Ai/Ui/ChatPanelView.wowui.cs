using System.Globalization;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Ui;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>顶栏会话选择项。</summary>
public sealed record SessionNavItem(string Text, bool Connected, string? SessionId = null)
{
    public string Key => SessionId ?? "__local__";
    public bool IsSelected { get; init; }
}

/// <summary>输入框旁边的本地工作区选择项。</summary>
public sealed record WorkspaceNavItem(string? Id, string Text, bool IsAdd)
{
    public bool CanRemove => !IsAdd && Id is not null;
}

/// <summary>审批方式选择项。</summary>
public sealed record ApprovalNavItem(string Text, ArcIconName Icon, ArcStatus Tone);

/// <summary>聊天模式选择项。</summary>
public sealed record ModeNavItem(string Text, ArcIconName Icon);

/// <summary>
/// Main AI chat panel built on WowUI + ArcDesign (<see cref="ChatProse"/>, <see cref="ArcTextarea"/>,
/// <see cref="ArcToolCall"/>, <see cref="ArcReasoningBlock"/>, <see cref="ArcStarterPrompts"/>,
/// <see cref="ArcContextWindow"/>, <see cref="ArcDiffEditor"/>, <see cref="ArcAgentStatus"/>).
/// </summary>
public partial class ChatPanelView
{
    public enum ToolStatusKind
    {
        Running,
        Ok,
        Warn,
        MutedAlert
    }

    public enum CommandMetaTone
    {
        None,
        Muted,
        Accent,
        Warning
    }

    public enum TimelineEntryKind
    {
        Thinking,
        Prose,
        ToolGroup,
        StandaloneTool,
        Steering,
        Compaction
    }

    public sealed class ToolCallItem
    {
        private ToolStatusKind? _statusIconOverride;
        private bool _diffComputedFromArgs;

        public required string Id { get; init; }
        public required string Name { get; init; }
        public string Arguments { get; set; } = "";
        public string? Result { get; set; }
        public ArcAgentStepStatus Status { get; set; } = ArcAgentStepStatus.Running;
        public int DurationMs { get; set; }
        public bool Expanded { get; set; }
        public string? DiffPath { get; set; }
        public string? DiffBefore { get; set; }
        public string? DiffAfter { get; set; }

        public long CreatedAtMs { get; init; } = Environment.TickCount64;
        public bool IsFailed { get; set; }
        public bool IsStandalone { get; set; }
        public string StatusTooltip { get; set; } = "";
        public string CommandMeta { get; set; } = "";
        public CommandMetaTone CommandMetaTone { get; set; } = CommandMetaTone.None;
        public bool ForegroundRunning { get; set; }
        public bool IsTrackingBackgroundCommand { get; set; }
        public string CommandTaskId { get; set; } = "";
        public long CommandCursor { get; set; }
        public DateTimeOffset BackgroundSince { get; set; }
        public bool BackgroundPolling { get; set; }
        public bool StoppingBackground { get; set; }
        internal CommandJobRunScope? CommandRun { get; set; }
        public List<string> BackgroundTailLines { get; } = [];
        internal FileChange? FileChange { get; set; }
        internal ToolFileDiff? Diff { get; set; }

        public ToolStatusKind StatusIcon
        {
            get => _statusIconOverride ?? Status switch
            {
                ArcAgentStepStatus.Running => ToolStatusKind.Running,
                ArcAgentStepStatus.Failed => ToolStatusKind.Warn,
                _ => IsFailed ? ToolStatusKind.Warn : ToolStatusKind.Ok
            };
            set => _statusIconOverride = value;
        }

        internal ToolFileDiff? ResolveDiff()
        {
            if (Diff is not null) return Diff;
            if (!_diffComputedFromArgs)
            {
                _diffComputedFromArgs = true;
                Diff = ToolDiff.FromArguments(Name, Arguments);
            }
            if (Diff is null && DiffBefore is not null && DiffAfter is not null)
            {
                Diff = ToolDiff.FromTexts(DiffPath ?? Name, DiffBefore, DiffAfter, FileChangeKind.Modified);
            }
            return Diff;
        }

        public bool MatchesPath(string path, string? oldPath)
            => ToolDiff.PathsOf(Arguments).Any(p => ToolDiff.SamePath(p, path)
                || (oldPath is { Length: > 0 } && ToolDiff.SamePath(p, oldPath)));
    }

    public sealed class ToolGroupItem
    {
        public const int PeekCount = 2;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public List<ToolCallItem> Cards { get; } = [];
        public bool Expanded { get; set; }
        public bool Sealed { get; set; }
        public bool IsGrouped => Cards.Count >= 2;

        public IReadOnlyList<ToolCallItem> VisibleCards()
        {
            int count = Cards.Count;
            if (count == 0) return [];
            if (!IsGrouped || Expanded) return Cards;
            if (Sealed) return [];
            int start = Math.Max(0, count - PeekCount);
            return Cards.GetRange(start, count - start);
        }

        public ToolStatusKind StatusKind
        {
            get
            {
                if (!Sealed && Cards.Any(c => c.Status == ArcAgentStepStatus.Running))
                    return ToolStatusKind.Running;
                if (Cards.Any(c => c.IsFailed || c.Status == ArcAgentStepStatus.Failed))
                    return ToolStatusKind.Warn;
                return ToolStatusKind.Ok;
            }
        }
    }

    public sealed class TimelineEntry
    {
        public required string Id { get; init; }
        public required TimelineEntryKind Kind { get; init; }
        public System.Text.StringBuilder ProseBuffer { get; } = new();
        public string ProseText => ProseBuffer.ToString();
        public ToolGroupItem? Group { get; init; }
        public ToolCallItem? Tool { get; init; }
        public string? SteeringText { get; init; }
        public string? CompactionTitle { get; init; }
        public string? CompactionBody { get; init; }
        public bool CompactionExpanded { get; set; }
    }

    public sealed class ProcessFoldState
    {
        public required int Actions { get; init; }
        public TimeSpan? Elapsed { get; init; }
        public bool Expanded { get; set; }
        public List<TimelineEntry> Entries { get; } = [];
    }

    public sealed class MessageItem
    {
        public required string Id { get; init; }
        public required bool IsUser { get; init; }
        public required string Author { get; set; }
        public string ProviderHint { get; set; } = "";
        public string ModeHint { get; set; } = "";
        public string StatusHint { get; set; } = "";
        public string Content { get; set; } = "";
        public string Reasoning { get; set; } = "";
        public double ReasoningSeconds { get; set; }
        public int ReasoningTokens { get; set; }
        public bool ReasoningExpanded { get; set; }
        public bool ThinkingUserToggled { get; set; }
        public long ThinkingStartedAtMs { get; set; }
        public TimeSpan? ThinkingElapsed { get; set; }
        public bool IsStreaming { get; set; }
        public bool Cancelled { get; set; }
        public int StepCount { get; set; }
        public string MetaText { get; set; } = "";
        public string ErrorText { get; set; } = "";
        internal TeamConsoleSession? Team { get; init; }
        internal CommandJobRunScope? CommandRun { get; set; }
        public HashSet<string> SeenToolCalls { get; } = [with(StringComparer.Ordinal)];
        public System.Text.StringBuilder LeadingWhitespace { get; } = new();
        public List<ResponseStep> Steps { get; } = [];
        public List<TimelineEntry> Timeline { get; } = [];
        public ProcessFoldState? ProcessFold { get; set; }
        public IEnumerable<ToolCallItem> ToolCalls => Steps.Select(step => step.Tool).OfType<ToolCallItem>();

        // WowUI's keyed list skips equal items. Only the streaming row needs fresh bindings each frame.
        public MessageItem ForDisplay() => IsStreaming ? (MessageItem)MemberwiseClone() : this;
    }

    public sealed record ResponseStep(string Id, ToolCallItem? Tool, string? SteeringText = null);

    internal sealed record LocalAttachment(string Id, string Name, string Path, byte[] Bytes, string? InlineText = null);
    internal sealed record HistoryRowItem(string ConversationId, string Title, string GroupLabel, string TimeLabel);
    internal sealed record SubagentStatusRow(string SubagentId, string Name, ArcAgentPhase Phase, string Activity);
    internal sealed record ChangedFileChip(string Key, string Label, ChangedFileEntry Entry);
    internal sealed record PendingApprovalItem(ApprovalRequest Request, TaskCompletionSource<bool> Decision);

    internal sealed class Conversation
    {
        public required string SessionKey { get; init; }
        public string ConversationId { get; set; } = ChatHistoryStore.NewConversationId();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public List<ChatMessage> History { get; } = [];
        public List<MessageItem> Messages { get; } = [];
        public HashSet<string> AlwaysApproved { get; } = [with(StringComparer.Ordinal)];
        public PendingApprovalItem? PendingApproval { get; set; }
        public ChangedFileList ChangedFiles { get; } = new();
        public bool FilesExpanded { get; set; }
        public string Draft { get; set; } = "";
        public string? OverrideModelId { get; set; }
        public ReasoningLevel? ReasoningOverride { get; set; }
        public ContextBreakdown? Breakdown { get; set; }
        public string Status { get; set; } = "";
        public List<LocalAttachment> Attachments { get; } = [];
        public SteeringQueue SteeringQueue { get; } = new();
        public List<QueuedDraft> Queued { get; } = [];
        public Task Preparing { get; set; } = Task.CompletedTask;
        public CancellationTokenSource? Cts { get; set; }
        public bool Busy => Cts is not null;
        public int PersistedCount { get; set; }
        public int DroppedFromContext { get; set; }
        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
        public long TotalReasoningTokens { get; set; }
        public long LastInputTokens { get; set; }
        public long LastCachedInputTokens { get; set; }
        public long LastCacheWriteTokens { get; set; }
        public long TotalCachedInputTokens { get; set; }
        public long TotalCacheWriteTokens { get; set; }
        public string ContextSummary { get; set; } = "";
        public int SummarizedThrough { get; set; }
        public string RuntimeStatus { get; set; } = "";
        public TimeSpan RuntimeElapsed { get; set; }
        public int RuntimeToolCalls { get; set; }
        public int RuntimeSuccessfulToolCalls { get; set; }
        public int RuntimeFailedToolCalls { get; set; }
        public List<string> FollowUpSuggestions { get; } = [];
        public RunCheckpoint? ResumeCheckpoint { get; set; }
        public bool ResumeInjectSteps { get; set; }
        public List<SubagentSnapshot> Subagents { get; } = [];
    }

    private const int MaxLocalAttachments = GeneratedImageStore.MaxImagesPerTurn;

    private readonly IPluginContext _context;
    private readonly AiSettingsStore _store;
    private readonly ProviderHealth _health = new();
    private readonly Loc _loc;
    private readonly McpManager _mcp;
    private readonly ChatHistoryStore _historyStore;
    private readonly GeneratedImageStore _generatedImages;
    private readonly Dictionary<string, Conversation> _conversations = [with(StringComparer.Ordinal)];
    private readonly AsyncLocal<Conversation?> _turnScope = new();
    private List<LocalAttachment> Attachments => ActiveConversation.Attachments;
    private readonly List<ChatSessionSummary> _historySessions = [];
    private readonly Task _initTask;
    private readonly Action<SessionInfo> _sessionHandler;
    private readonly Action<string> _localeHandler;
    private int _historyListVersion;
    private IDisposable? _themeSub;
    private ResolvedStyleSheet? _chatGlobalSheet;
    private NodeArena? _chatGlobalSheetArena;

    private AiSettings _settings = new();
    private List<ResolvedModel> _providers = [];
    private List<SessionInfo> _sessions = [];
    private bool _detached;

    private readonly ArcScopedState<string> _inputText = new("");
    private readonly ArcScopedState<bool> _historyOpen = new(false);
    private readonly ArcScopedState<string> _historySearch = new("");
    private readonly ArcScopedState<int> _revision = new(0);

    internal Func<TimeSpan, CancellationToken, Task>? RetryDelayOverride { get; set; }

    internal Conversation ActiveConversation { get; private set; }
    private Conversation Cur => _turnScope.Value ?? ActiveConversation;
    private bool IsForeground => _turnScope.Value is null || ReferenceEquals(_turnScope.Value, ActiveConversation);

    public ChatPanelView(IPluginContext context, AiSettingsStore store)
    {
        _context = context;
        _store = store;
        _loc = new Loc(context.Host.Locale);
        _historyStore = new ChatHistoryStore(context);
        _generatedImages = new GeneratedImageStore(context.DataDirectory);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);

        ActiveConversation = new Conversation { SessionKey = "" };
        _conversations[""] = ActiveConversation;

        _mcp = new McpManager(context);

        _sessionHandler = session => UiThreadDispatcher.Post(() => { _ = RefreshSessionsAsync(); });
        _localeHandler = locale => UiThreadDispatcher.Post(() =>
        {
            if (_detached) return;
            _loc.Switch(locale);
            NotifyUiChanged();
        });
        context.Events.SessionConnected += _sessionHandler;
        context.Events.SessionDisconnected += _sessionHandler;
        context.Events.LocaleChanged += _localeHandler;

        _initTask = InitAsync();
    }

    private string T(string key)
    {
        _ = _revision.Value;
        return _loc[key];
    }

    public AiSettings Settings => _settings;
    public bool IsBusy
    {
        get { _ = _revision.Value; return ActiveConversation.Busy; }
    }
    public bool IsHistoryOpen => _historyOpen.Value;
    public string InputText => _inputText.Value;
    public string StatusText
    {
        get { _ = _revision.Value; return ActiveConversation.Status; }
    }
    public string HistorySearchText => _historySearch.Value;
    public string HistorySearchPlaceholder => T("SearchHistory");
    public string ClearHistoryLabel => T(_confirmClear.Value ? "ConfirmClear" : "ClearHistory");
    public string EmptyHistoryText => T("NoHistory");
    public string InputPlaceholder => T(IsBusy ? "InputPlaceholderBusy" : "InputPlaceholder");
    public string SendTip => T(IsBusy ? "Stop" : "Send");
    public string InterjectedLabel => T("Interjected");
    public string RemoveAttachmentTip => T("RemoveAttachment");
    public string EmptyTitle => T(NeedsProviderSetup ? "EmptyTitle" : "ReadyTitle");
    public string EmptySubtitle => T(NeedsProviderSetup ? "EmptyBody" : "ReadyBody");
    public string AddProviderLabel => T("EmptyAction");
    public string StartersTitle => T(NeedsProviderSetup ? "EmptyExamples" : "ReadyExamples");
    public string HistoryTip => T("History");
    public string NewChatTip => T("NewChat");
    public string CollaborationTip => T("Collaboration");
    public string SettingsTip => T("Settings");
    public string ToolsTip => T("ToolsNavTools");
    public string UsageTip => T("ContextDetailTitle");
    public string ReasoningTitle => T("Thinking");
    public string ApproveLabel => T("Approve");
    public string ApproveAlwaysLabel => T("ApproveAlways");
    public string RejectLabel => T("Deny");
    public string ResumeTitle => T("ResumeTitle");
    public string ResumeContinueLabel => T("ResumeContinue");
    public string ResumeDismissLabel => T("ResumeDismiss");
    public bool NeedsProviderSetup
    {
        get { _ = _revision.Value; return _providers.Count == 0; }
    }

    public bool ShowEmptyState
    {
        get { _ = _revision.Value; return ActiveConversation.Messages.Count == 0; }
    }

    internal PendingApprovalItem? PendingApproval
    {
        get { _ = _revision.Value; return ActiveConversation.PendingApproval; }
    }
    public string PendingApprovalTitle => T("ApprovalTitle");
    public string PendingApprovalDetail => PendingApproval?.Request.Summary ?? "";

    public bool HasResumeCheckpoint
    {
        get { _ = _revision.Value; return ActiveConversation.ResumeCheckpoint is not null; }
    }

    public string ResumeDetail
    {
        get
        {
            _ = _revision.Value;
            if (ActiveConversation.ResumeCheckpoint is not { } cp) return "";
            return _loc.F("ResumeDetail", cp.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), cp.ToolCalls);
        }
    }

    public IReadOnlyList<ArcStarterPrompt> StarterPromptItems =>
    [
        new("s1", T("Starter1"), T("Starter1"), Icon: ArcIconName.Terminal),
        new("s2", T("Starter2"), T("Starter2"), Icon: ArcIconName.Activity),
        new("s3", T("Starter3"), T("Starter3"), Icon: ArcIconName.Search),
        new("s4", T("Starter4"), T("Starter4"), Icon: ArcIconName.Shield)
    ];

    public IReadOnlyList<SessionNavItem> SessionNavItems
    {
        get
        {
            _ = _revision.Value;
            string activeKey = ActiveConversation.SessionKey;
            var items = new List<SessionNavItem>(_sessions.Count + 1);
            foreach (SessionInfo s in _sessions)
            {
                string label = string.IsNullOrWhiteSpace(s.Username) ? s.Host : $"{s.Username}@{s.Host}";
                items.Add(new SessionNavItem(label, s.State == SessionState.Connected, s.SessionId)
                {
                    IsSelected = string.Equals(activeKey, s.SessionId, StringComparison.Ordinal)
                });
            }
            items.Add(new(_loc["LocalWorkspace"], false) { IsSelected = string.IsNullOrEmpty(activeKey) });
            return items;
        }
    }

    public IReadOnlyList<ApprovalNavItem> ApprovalItems =>
    [
        new(T("ApprovalAsk"), ArcIconName.Shield, ArcStatus.Default),
        new(T("ApprovalReadOnly"), ArcIconName.ShieldCheck, ArcStatus.Warning),
        new(T("ApprovalBypass"), ArcIconName.TriangleAlert, ArcStatus.Danger)
    ];

    public IReadOnlyList<ModeNavItem> ModeItems =>
    [
        new(T("ModeChat"), ArcIconName.MessageSquare),
        new(T("ModePlan"), ArcIconName.ListTodo),
        new(T("ModeAgent"), ArcIconName.Zap)
    ];

    public string CurrentModeLabel
    {
        get { _ = _revision.Value; return ModeItems[(int)Math.Clamp((int)_settings.Mode, 0, 2)].Text; }
    }

    public ArcIconName CurrentModeIcon
    {
        get { _ = _revision.Value; return ModeItems[(int)Math.Clamp((int)_settings.Mode, 0, 2)].Icon; }
    }

    public string CurrentApprovalLabel
    {
        get { _ = _revision.Value; return ApprovalItems[(int)Math.Clamp((int)_settings.Approval, 0, 2)].Text; }
    }

    public ArcIconName CurrentApprovalIcon
    {
        get { _ = _revision.Value; return ApprovalItems[(int)Math.Clamp((int)_settings.Approval, 0, 2)].Icon; }
    }

    public ResolvedModel? ActiveProvider
    {
        get
        {
            _ = _revision.Value;
            return _providers.FirstOrDefault(m => m.Id == _settings.ActiveModelId) ?? _providers.FirstOrDefault();
        }
    }

    public string ActiveModelLabel => ActiveProvider is { } m ? $"{m.Provider.Name}·{m.Name}" : _loc["Model"];

    internal IReadOnlyList<MessageItem> VisibleMessages
    {
        get { _ = _revision.Value; return ActiveConversation.Messages; }
    }

    private IEnumerable<MessageItem> MessageRows => VisibleMessages.Select(m => m.ForDisplay());

    public IReadOnlyList<ArcChatAttachment> ComposerAttachments
    {
        get
        {
            _ = _revision.Value;
            var list = new ArcChatAttachment[Attachments.Count];
            for (int i = 0; i < Attachments.Count; i++)
            {
                LocalAttachment a = Attachments[i];
                list[i] = new ArcChatAttachment(a.Id, a.Name, a.Bytes.Length > 0 ? $"{a.Bytes.Length} B" : null);
            }
            return list;
        }
    }

    internal IReadOnlyList<HistoryRowItem> HistoryRows
    {
        get
        {
            _ = _revision.Value;
            string q = _historySearch.Value.Trim();
            var rows = new List<HistoryRowItem>();
            DateTime today = DateTime.Today;
            string? previous = null;
            foreach (ChatSessionSummary s in _historySessions)
            {
                string title = string.IsNullOrWhiteSpace(s.Title) ? _loc["Untitled"] : s.Title;
                if (q.Length > 0 && !title.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                DateTime local = s.UpdatedAt.ToLocalTime().DateTime;
                string group = local.Date == today ? _loc["HistToday"]
                    : local.Date == today.AddDays(-1) ? _loc["HistYesterday"]
                    : _loc["HistEarlier"];
                rows.Add(new HistoryRowItem(s.Id, title, previous == group ? "" : group, local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)));
                previous = group;
            }
            return rows;
        }
    }

    internal IReadOnlyList<SubagentStatusRow> ActiveSubagents
    {
        get
        {
            _ = _revision.Value;
            var rows = new List<SubagentStatusRow>();
            foreach (SubagentSnapshot snap in ActiveConversation.Subagents)
            {
                ArcAgentPhase phase = snap.Status switch
                {
                    "running" => ArcAgentPhase.Running,
                    "completed" => ArcAgentPhase.Done,
                    "failed" or "cancelled" => ArcAgentPhase.Error,
                    _ => ArcAgentPhase.Idle
                };
                rows.Add(new SubagentStatusRow(snap.SubagentId, snap.Role, phase, snap.Activity ?? snap.Status));
            }
            return rows;
        }
    }

    internal IReadOnlyList<ChangedFileChip> ChangedFiles
    {
        get
        {
            _ = _revision.Value;
            return [.. ActiveConversation.ChangedFiles.Entries.Select(e => new ChangedFileChip(ChangedFileList.KeyOf(e.Location, e.Path), Path.GetFileName(e.Path), e))];
        }
    }

    private bool FilesExpanded { get { _ = _revision.Value; return ActiveConversation.FilesExpanded; } }
    private string AddedSummary { get { _ = _revision.Value; return $"+{ActiveConversation.ChangedFiles.Entries.Sum(e => e.Added)}"; } }
    private string RemovedSummary { get { _ = _revision.Value; return $"−{ActiveConversation.ChangedFiles.Entries.Sum(e => e.Removed)}"; } }
    private void ToggleFiles()
    {
        ActiveConversation.FilesExpanded = !ActiveConversation.FilesExpanded;
        NotifyUiChanged();
    }

    public string ChangedFilesSummary
    {
        get
        {
            _ = _revision.Value;
            int count = ActiveConversation.ChangedFiles.Entries.Count;
            return count == 1 ? _loc["ChangedFilesOne"] : _loc.F("ChangedFilesMany", count);
        }
    }

    public string UsageShortText
    {
        get
        {
            _ = _revision.Value;
            long used = ActiveConversation.LastInputTokens;
            if (used <= 0) return "";
            int window = ActiveProvider?.MaxInputTokens ?? 0;
            return window > 0
                ? $"{ChatFormatting.Compact(used)} / {ChatFormatting.Compact(window)}"
                : ChatFormatting.Compact(used);
        }
    }

    public Task DetachAsync()
    {
        Detach();
        return _mcp.DisposeAsync().AsTask();
    }

    public void Detach()
    {
        if (_detached) return;
        CloseUsageOverlays();
        DisposeCompletionPicker();
        DisposeCommandClock();
        DisposeFollowUpSuggestions();
        _detached = true;
        _context.Events.SessionConnected -= _sessionHandler;
        _context.Events.SessionDisconnected -= _sessionHandler;
        _context.Events.LocaleChanged -= _localeHandler;
        foreach (Conversation conv in _conversations.Values)
        {
            DiscardTurn(conv);
        }
    }

    public void SendExternal(string text)
        => UiThreadDispatcher.Post(() => _ = SendAsync(text, fromUser: false));

    public void AttachCommandBlock(string name, string body, string question)
        => UiThreadDispatcher.Post(() =>
        {
            if (_detached) return;
            if (Attachments.Count >= MaxLocalAttachments)
            {
                SetStatusSafe(_loc.F("CommandBlockFull", MaxLocalAttachments));
                return;
            }
            Attachments.Add(new LocalAttachment(Guid.NewGuid().ToString("N"), name, "", [], body));
            if (string.IsNullOrWhiteSpace(_inputText.Peek()))
            {
                _inputText.Value = question;
            }
            NotifyUiChanged();
        });

    public static void RememberPanelWidth(int percent)
    {
        _ = percent;
    }

    public void SetMode(ChatMode mode)
    {
        _settings.Mode = mode;
        NotifyUiChanged();
        _ = PersistSettingsAsync();
    }

    public void SetApprovalMode(ApprovalMode mode)
    {
        _settings.Approval = mode;
        NotifyUiChanged();
        _ = PersistSettingsAsync();
    }

    public void SetInputText(string text) => _inputText.Value = text ?? "";

    public void RemoveAttachment(string id)
    {
        Attachments.RemoveAll(a => a.Id == id);
        NotifyUiChanged();
    }

    public void StartNewChat()
    {
        // A cancelled stream can still be unwinding. Never reuse its history, queue or cancellation source.
        ClearFollowUpSuggestions();
        CloseCompletionPicker();
        string key = ActiveConversation.SessionKey;
        DiscardTurn(ActiveConversation);
        ActiveConversation = _conversations[key] = new Conversation { SessionKey = key };
        _inputText.Value = "";
        _historyOpen.Value = false;
        NotifyUiChanged();
    }

    public void SwitchConversation(string sessionKey)
    {
        ClearFollowUpSuggestions();
        CloseCompletionPicker();
        if (!_conversations.TryGetValue(sessionKey, out Conversation? target))
        {
            target = new Conversation { SessionKey = sessionKey };
            _conversations[sessionKey] = target;
        }
        ActiveConversation.Draft = _inputText.Peek();
        ActiveConversation = target;
        _inputText.Value = target.Draft;
        _historyOpen.Value = false;
        NotifyUiChanged();
    }

    public void ToggleHistory()
    {
        CloseCompletionPicker();
        _confirmClear.Value = false;
        CancelRename();
        bool next = !_historyOpen.Peek();
        if (!next) ++_historyLoadVersion;
        _historyOpen.Value = next;
        if (next)
        {
            _ = RefreshHistoryListAsync();
        }
    }

    internal string? CurrentToolSessionId()
    {
        string key = Cur.SessionKey;
        return string.IsNullOrEmpty(key) ? null : key;
    }

    internal static double? EstimateCost(ResolvedModel model, long input, long cached, long output)
    {
        if (model.InputPricePerMillion <= 0 && model.OutputPricePerMillion <= 0)
        {
            return null;
        }
        double cachedPrice = model.CachedInputPricePerMillion > 0
            ? model.CachedInputPricePerMillion
            : model.InputPricePerMillion;
        cached = Math.Clamp(cached, 0, Math.Max(0, input));
        long freshInput = Math.Max(0, input - cached);
        return ((freshInput * model.InputPricePerMillion)
                + (cached * cachedPrice)
                + (output * model.OutputPricePerMillion)) / 1_000_000d;
    }

    internal static string FormatCost(double cost) => "≈" + cost.ToString(
        cost is > 0 and < 0.01 ? "0.####" : "0.##",
        CultureInfo.InvariantCulture);

    internal static ChatOptions CreateRequestOptions(ResolvedModel current, string conversationId)
    {
        var options = new ChatOptions
        {
            MaxOutputTokens = current.MaxTokens,
            Temperature = current.Temperature,
            TopP = current.TopP,
            StopSequences = SplitLines(current.StopSequences)
        };
        AiSettingsStore.ApplyReasoning(options, current);
        AiSettingsStore.ApplyEndpointQuirks(options, current);
        OpenAiPromptAffinity.Apply(options, current, conversationId);
        return options;
    }

    internal static bool HasMeaningfulOutput(List<ChatResponseUpdate> updates)
    {
        foreach (ChatResponseUpdate update in updates)
        {
            foreach (AIContent content in update.Contents)
            {
                if (content is TextContent { Text.Length: > 0 } or FunctionCallContent or DataContent)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static string? GetLocalLinkPath(Uri uri)
    {
        string href = uri.OriginalString;
        if (OperatingSystem.IsWindows() && href.StartsWith('/') && Path.IsPathFullyQualified(href[1..]) && char.IsAsciiLetter(href[1]))
        {
            return Uri.UnescapeDataString(href[1..]);
        }
        return !href.StartsWith('/') && uri.IsAbsoluteUri && uri.IsFile ? uri.LocalPath : null;
    }

    internal static DirectoryInfo? GetLocalLinkFolder(string path)
        => Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path).Directory : null;

    internal static string BuildResumePrompt(RunCheckpoint checkpoint, string earlierSteps)
        => RunCheckpointStore.BuildResumePrompt(checkpoint, earlierSteps);

    internal static void HookEscape(WowComponent view, Func<IPluginPanel?> panel)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(panel);
        // Escape key dismissal is hooked once the view mounts into a NodeArena (see HookEscapeOnArena).
        s_escapeHooks.AddOrUpdate(view, panel);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WowComponent, Func<IPluginPanel?>> s_escapeHooks = new();

    internal static void DispatchEscapeIfHooked(WowComponent view, NodeArena arena, RoutedEvent evt)
    {
        _ = arena;
        if ((VirtualKey)evt.KeyCode == VirtualKey.Escape
            && s_escapeHooks.TryGetValue(view, out Func<IPluginPanel?>? getPanel)
            && getPanel() is { IsOpen: true } target)
        {
            evt.PreventDefault();
            _ = target.CloseAsync();
        }
    }

    private static string[]? SplitLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines : null;
    }

    private void NotifyUiChanged() => UiThreadDispatcher.RunOnUi(() =>
    {
        if (!_detached)
        {
            _revision.Value = _revision.Peek() + 1;
        }
    });

    private void SetStatusSafe(string text)
    {
        Conversation conv = Cur;
        UiThreadDispatcher.RunOnUi(() =>
        {
            conv.Status = text;
            if (ReferenceEquals(conv, ActiveConversation)) NotifyUiChanged();
        });
    }

    private async Task InitAsync()
    {
        try
        {
            _settings = await _store.LoadAsync();
            _providers = _settings.ResolveModels();
            await _historyStore.InitAsync();
            await RefreshSessionsAsync();
            NotifyUiChanged();
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Initializing AI chat panel failed: {ex.Message}");
        }
    }

    private int _sessionVersion;
    private async Task RefreshSessionsAsync()
    {
        int version = ++_sessionVersion;
        try
        {
            IReadOnlyList<SessionInfo> all = await _context.Sessions.ListAsync();
            if (_detached || version != _sessionVersion) return;
            _sessions = [.. all.Where(s => s.State == SessionState.Connected)];
            if (ActiveConversation.SessionKey.Length > 0 && !_sessions.Exists(s => s.SessionId == ActiveConversation.SessionKey))
                SwitchConversation("");
            else
                NotifyUiChanged();
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Listing sessions failed: {ex.Message}");
        }
    }

    private async Task RefreshHistoryListAsync()
    {
        try
        {
            int version = ++_historyListVersion;
            await _initTask;
            IReadOnlyList<ChatSessionSummary> list = await _historyStore.ListSessionsAsync();
            if (_detached || version != _historyListVersion) return;
            _historySessions.Clear();
            _historySessions.AddRange(list);
            NotifyUiChanged();
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Loading chat history failed: {ex.Message}");
        }
    }

    internal async Task LoadHistoryAsync(string conversationId)
    {
        Conversation target = ActiveConversation;
        int request = ++_historyLoadVersion;
        try
        {
            await _initTask;
            IReadOnlyList<ChatEntry> rows = await _historyStore.LoadAsync(conversationId);
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                if (_detached || request != _historyLoadVersion || !ReferenceEquals(target, ActiveConversation)) return;
                StartNewChat();
                ActiveConversation.ConversationId = conversationId;
                foreach (ChatEntry row in rows)
                {
                    bool isUser = string.Equals(row.Role, "user", StringComparison.OrdinalIgnoreCase);
                    ActiveConversation.History.Add(RestoreHistoryMessage(ActiveConversation, row));
                    ActiveConversation.Messages.Add(RestoreMessage(row, isUser));
                }
                ActiveConversation.PersistedCount = rows.Count;
                ActiveConversation.Status = _loc.F("HistoryLoaded", rows.Count);
                RunCheckpointStore checkpoints = new(_context.DataDirectory);
                if (checkpoints.Load(conversationId) is { } cp)
                {
                    ActiveConversation.ResumeCheckpoint = cp;
                    ActiveConversation.ResumeInjectSteps = true;
                }
                _historyOpen.Value = false;
                NotifyUiChanged();
            });
        }
        catch (Exception ex)
        {
            SetStatusSafe($"{_loc["Error"]}: {ex.Message}");
        }
    }

    private async Task DeleteHistoryAsync(string conversationId)
    {
        ++_historyLoadVersion;
        await DeleteHistoryWithImagesAsync(conversationId);
        new RunCheckpointStore(_context.DataDirectory).Delete(conversationId);
        await RefreshHistoryListAsync();
    }

    private async Task ClearHistoryAsync()
    {
        ++_historyLoadVersion;
        await ClearHistoryWithImagesAsync();
        await RefreshHistoryListAsync();
    }

    private async Task PersistSettingsAsync()
    {
        try
        {
            await _store.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving chat settings failed: {ex.Message}");
        }
    }

    internal void OnInputChanged(string text)
    {
        _inputText.Value = text;
        TriggerCompletionRefresh();
    }
    private void OnHistorySearchChanged(string text)
    {
        _confirmClear.Value = false;
        _historySearch.Value = text;
    }
    private void HandleLoadHistory(string id) => _ = LoadHistoryAsync(id);
    private void HandleDeleteHistory(string id) => _ = DeleteHistoryAsync(id);
    internal void HandleClearHistory()
    {
        if (HistoryIsEmpty) return;
        if (!_confirmClear.Peek())
        {
            _confirmClear.Value = true;
            return;
        }
        _confirmClear.Value = false;
        _ = ClearHistoryAsync();
    }
    private void OpenCollaboration() => _context.Commands.TryExecute($"{_context.PluginId}.collaboration");

    private void HandleStarterSelected(ArcStarterPrompt starter)
    {
        if (NeedsProviderSetup)
        {
            _inputText.Value = starter.Prompt;
            if (MountedArena is { } arena && _composer is { } editor && arena.IsAlive(editor.InputNode))
                WowUI.Controls.PortalOverlayManager.TryGetForArena(arena)?.FocusManager?.Focus(editor.InputNode);
            return;
        }
        _ = SendAsync(starter.Prompt, fromUser: true);
    }


    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _inputText.Attach(ref disposables);
        _historyOpen.Attach(ref disposables);
        _showJump.Attach(ref disposables);
        _historySearch.Attach(ref disposables);
        _confirmClear.Attach(ref disposables);
        _renamingId.Attach(ref disposables);
        _renameText.Attach(ref disposables);
        _contextPopupOpen.Attach(ref disposables);
        _pickerOpen.Attach(ref disposables);
        _pickerSelectedIndex.Attach(ref disposables);
        _pickerRevision.Attach(ref disposables);
        _revision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ApplyRootSemantics(ctx.Arena, rootNode, role: SemanticsRole.Group, name: _loc["Title"]);
        BindComposer(ctx.Arena, rootNode, ref disposables);
        BindAttachmentDrop(ctx.Arena, rootNode, ref disposables);
        BindUsageOverlays(ref disposables);
        disposables.Add(new ActionDisposable(RemoveChatGlobalStyles));
        BindStream(ctx.Arena, rootNode, ref disposables);
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    private void UpdateChatGlobalStyles(NodeArena arena, in ArcGlobalToken token)
    {
        RemoveChatGlobalStyles();
        // Arc children have independent style scopes. Keep the editor and toolbar inside one outline,
        // and let inline code wrap as a unit rather than splitting into the next flex row.
        var styles = new StyleSheetBuilder(scopeId: 0);
        styles.Rule(".ai-chat-input-wrap .arc-textarea-box")
            .BorderWidth(0f)
            .BoxShadow(BoxShadowToken.None)
            .Padding(8f, 12f);
        styles.Rule(".ai-chat-input-wrap .arc-textarea-box.arc-textarea-focused")
            .BorderWidth(0f)
            .BoxShadow(BoxShadowToken.None);
        ResolvedStyleSheet sheet = styles.Build();
        StyleResolver.AddGlobalStyleSheet(arena, sheet);
        _chatGlobalSheet = sheet;
        _chatGlobalSheetArena = arena;
    }

    private void RemoveChatGlobalStyles()
    {
        if (_chatGlobalSheet is { } sheet && _chatGlobalSheetArena is { } arena)
        {
            StyleResolver.RemoveGlobalStyleSheet(arena, sheet);
        }
        _chatGlobalSheet = null;
        _chatGlobalSheetArena = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            RemoveChatGlobalStyles();
            Detach();
            _themeSub?.Dispose();
            _themeSub = null;
        }
        base.Dispose(disposing);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
        UpdateChatGlobalStyles(arena, in token);
    }
}
