using System.Globalization;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Bridge;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk.Sessions;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Ui;

public partial class CollaborationView
{
    internal sealed class GrantEditor(ChatGrant grant)
    {
        // A chat id is editable and may be blank; it cannot be the repeat key.
        public string Key { get; } = Guid.NewGuid().ToString("N");
        public ChatGrant Grant { get; } = grant;
        public int ModeIndex => Grant.Mode is { } mode ? (int)mode + 1 : 0;
        public int ApprovalIndex => Grant.Approval is { } approval ? (int)approval + 1 : 0;
    }

    internal sealed class ChannelEditModel(ChannelConfig config, string secret)
    {
        public ChannelConfig Config { get; } = config;
        public string Id => Config.Id;
        public bool IsWeCom => Config.Kind == ChannelKind.WeCom;
        public bool IsFeishu => Config.Kind == ChannelKind.Feishu;
        public bool NeedsAppId => Config.Kind != ChannelKind.Telegram;
        public string Name { get; set; } = config.DisplayName;
        public bool Enabled { get; set; } = config.Enabled;
        public string AppId { get; set; } = config.AppId;
        public string AgentId { get; set; } = config.AgentId;
        public bool International { get; set; } = config.International;
        public string Secret { get; set; } = secret;
        public string CallbackToken { get; set; } = "";
        public string AesKey { get; set; } = "";
        public string Port { get; set; } = config.WebhookPort.ToString(CultureInfo.InvariantCulture);
        public string Path { get; set; } = config.WebhookPath;
        public string Users { get; set; } = string.Join('\n', config.AllowedUsers);
        public string Approvers { get; set; } = string.Join('\n', config.Approvers);
        public string Target { get; set; } = config.DefaultTarget;
        public List<GrantEditor> Grants { get; } = [.. config.Grants.Select(g => new GrantEditor(g.Clone()))];
        public bool Testing { get; set; }
        public ChannelProbeResult? Result { get; set; }
        public string InviteQrUrl => Result is { Ok: true, InviteUrl: { Length: > 0 } url } ? url : "";
        public string Title => string.IsNullOrWhiteSpace(Name) ? Config.Kind.ToString() : Name;

        public ChannelConfig ReadConfig() => new()
        {
            Id = Id, Kind = Config.Kind, DisplayName = Name.Trim(), Enabled = Enabled,
            AppId = AppId.Trim(), AgentId = AgentId.Trim(), International = International,
            WebhookPort = ParseInt(Port, Config.WebhookPort, 1024, 65535),
            WebhookPath = "/" + Path.Trim().TrimStart('/'),
            AllowedUsers = Lines(Users), Approvers = Lines(Approvers), DefaultTarget = Target.Trim(),
            // Never carry over AllowedChats: NormalizeGrants would resurrect removed rows.
            Grants = [.. Grants.Where(row => !string.IsNullOrWhiteSpace(row.Grant.ChatId)).Select(row =>
            {
                ChatGrant copy = row.Grant.Clone();
                copy.ChatId = copy.ChatId.Trim();
                return copy;
            })]
        };

        private static List<string> Lines(string value) => [.. value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private static int ParseInt(string text, int fallback, int min, int max)
        => int.TryParse(text, out int n) ? Math.Clamp(n, min, max) : fallback;

    private static readonly ChannelKind[] Kinds = Enum.GetValues<ChannelKind>();
    private string AddLabel(ChannelKind kind) => $"{L("ChannelAdd")} · {kind}";
    private string AppIdLabel(ChannelKind kind) => kind switch
    {
        ChannelKind.DingTalk => L("OAuthClientId") + " (AppKey)",
        ChannelKind.WeCom => "CorpID",
        _ => "App ID"
    };
    private string SecretLabel(ChannelKind kind) => kind switch
    {
        ChannelKind.DingTalk => L("OAuthClientSecret"),
        ChannelKind.Telegram => "Bot Token",
        ChannelKind.Feishu => "App Secret",
        _ => nameof(ChannelEditModel.Secret)
    };

    public void AddChannel(ChannelKind kind)
    {
        _channels.Add(new ChannelEditModel(new ChannelConfig { Kind = kind, DisplayName = kind.ToString() }, ""));
        if (kind == ChannelKind.WeCom) _status.Value = L("ChannelWeComHint");
        InvalidateEditors();
    }

    public void RemoveChannel(string id)
    {
        if (_channels.RemoveAll(c => c.Id == id) == 0) return;
        _removedChannels.Add(id);
        InvalidateEditors();
    }

    private void InvalidateEditors() => _revision.Value = _revision.Peek() + 1;
    private void Edit(Action change)
    {
        change();
        InvalidateEditors();
    }

    private const string AesKeyLabel = "EncodingAESKey";
    private void TestChannel(ChannelEditModel ch) => _ = TestChannelAsync(ch);
    private void EditCredential(ChannelEditModel ch, Action change)
    {
        change();
        ch.Result = null;
        InvalidateEditors();
    }
    private bool HasChannel(PendingChat chat) => Channels.Any(ch => ch.Id == chat.ChannelId);
    private void AllowPending(PendingChat chat) => _ = AllowPendingAsync(chat);
    private List<GrantEditor> GrantRows(ChannelEditModel ch) { _ = _revision.Value; return ch.Grants; }
    private bool IsTesting(ChannelEditModel ch) { _ = _revision.Value; return ch.Testing; }
    private ChannelProbeResult? ProbeResult(ChannelEditModel ch) { _ = _revision.Value; return ch.Result; }
    private string InviteUrl(ChannelEditModel ch) { _ = _revision.Value; return ch.InviteQrUrl; }
    private string GrantLabel(GrantEditor row) => row.Grant.ChatId.Length == 0 ? L("GrantChatId")
        : $"{L(row.Grant.IsGroup ? "GrantIsGroup" : "GrantIsDirect")} {row.Grant.Label}";
    internal void AddGrant(ChannelEditModel ch) => Edit(() => ch.Grants.Add(new GrantEditor(new ChatGrant())));
    internal void RemoveGrant(ChannelEditModel ch, GrantEditor row) => Edit(() => ch.Grants.Remove(row));
    internal void SetGrantMode(GrantEditor row, int index) => Edit(() => row.Grant.Mode = index == 0 ? null : (ChatMode)(index - 1));
    internal void SetGrantApproval(GrantEditor row, int index) => Edit(() => row.Grant.Approval = index == 0 ? null : (ApprovalMode)(index - 1));

    private async Task TestChannelAsync(ChannelEditModel ch)
    {
        if (ch.Testing) return;
        ch.Testing = true;
        ch.Result = null;
        InvalidateEditors();
        ChannelConfig probe = ch.ReadConfig();
        string secret = ch.Secret.Trim(), key = ch.AesKey.Trim();
        try
        {
            ChannelProbeResult result = await ChannelProbe.TestAsync(probe, secret, key, _context.Log, _probeLifetime.Token);
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_disposed || !_channels.Contains(ch)) return;
                if (probe.AppId == ch.AppId.Trim() && probe.AgentId == ch.AgentId.Trim() && probe.International == ch.International
                    && secret == ch.Secret.Trim() && key == ch.AesKey.Trim()) ch.Result = result;
                ch.Testing = false;
                InvalidateEditors();
            });
        }
        catch (OperationCanceledException ex)
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_disposed) return;
                ch.Testing = false;
                ch.Result = new ChannelProbeResult(false, ex.Message, null);
                InvalidateEditors();
            });
        }
    }

    internal sealed record ScopeChoice(string Key, string Value, string Label, bool Group)
    {
        public bool Selected(SessionScope scope) => Group
            ? scope.Groups.Contains(Value, StringComparer.OrdinalIgnoreCase)
            : scope.SavedIds.Contains(Value, StringComparer.Ordinal);
    }

    internal IReadOnlyList<ScopeChoice> ScopeChoices
    {
        get { _ = _revision.Value; return field; }
        private set;
    } = [];
    internal SessionScope PairScope { get; } = new() { Kind = ScopeKind.Limited };
    internal SessionScope McpScope { get; private set; } = new();
    private IReadOnlyList<ArcSegmentedOption> ScopeKinds => [new("all", L("ScopeAll")), new("limited", L("ScopeLimited"))];
    private IReadOnlyList<ArcSegmentedOption> Modes => [new("chat", ModeChatLabel), new("plan", ModePlanLabel), new("agent", ModeAgentLabel)];
    private IReadOnlyList<ArcSegmentedOption> Approvals => [new("ask", ApprovalAskLabel), new("read", ApprovalReadOnlyLabel), new("all", ApprovalBypassLabel)];
    private IReadOnlyList<ArcSegmentedOption> GrantModes => [new("global", L("GrantFollowGlobal")), .. Modes];
    private IReadOnlyList<ArcSegmentedOption> GrantApprovals => [new("global", L("GrantFollowGlobal")), .. Approvals];

    private static List<ScopeChoice> Choices(IReadOnlyList<SavedSessionInfo> saved) =>
    [
        .. saved.Select(s => s.Group).OfType<string>().Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCulture).Select(g => new ScopeChoice("g:" + g, g, g, true)),
        .. saved.OrderBy(s => s.Name, StringComparer.CurrentCulture)
            .Select(s => new ScopeChoice("s:" + s.SavedSessionId, s.SavedSessionId, $"{s.Name} ({s.Host})", false))
    ];

    private string ChoiceLabel(ScopeChoice option) => option.Group ? $"{L("ScopeGroups")} · {option.Label}" : option.Label;
    private string ScopeHint(SessionScope scope)
    {
        _ = _revision.Value;
        if (ScopeChoices.Count == 0) return L("ScopeNoSaved");
        return ScopeChoices.Any(o => o.Selected(scope)) ? "" : L(scope == McpScope ? "McpScopeEmptyWarning" : "ScopeEmptyWarning");
    }
    private bool Limited(SessionScope scope) { _ = _revision.Value; return !scope.IsUnrestricted; }
    private bool Selected(SessionScope scope, ScopeChoice choice) { _ = _revision.Value; return choice.Selected(scope); }
    internal void SetLimited(SessionScope scope, int index) => Edit(() => scope.Kind = index == 1 ? ScopeKind.Limited : ScopeKind.All);
    internal void SetScopeChoice(SessionScope scope, ScopeChoice choice, bool selected)
    {
        List<string> values = choice.Group ? scope.Groups : scope.SavedIds;
        values.RemoveAll(s => string.Equals(s, choice.Value, choice.Group ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (selected) values.Add(choice.Value);
        InvalidateEditors();
    }

    internal void IssueSelfPairCode() => IssuePairCode(null);
    internal void IssueGroupPairCode() => IssuePairCode(new ChatGrant { IsGroup = true, Scope = PairScope.Clone() });
    private void IssuePairCode(ChatGrant? template)
    {
        if (_bridge is null) { _status.Value = L("PairNeedsBridge"); return; }
        _bridge.Pairing.Issue(template);
        RefreshPairingState();
    }

    private readonly ArcScopedState<string> _expires = new("");
    private readonly ArcScopedState<IReadOnlyList<PendingChat>> _pending = new([]);
    internal IReadOnlyList<PendingChat> Pending => _pending.Value;
    private string PendingTitle(PendingChat chat) => $"{Channels.FirstOrDefault(c => c.Id == chat.ChannelId)?.Title ?? chat.ChannelId} · {L(chat.IsGroup ? "PairGroup" : "PairDirect")} · {chat.UserName}";

    internal void RefreshPairingState()
    {
        if (_disposed || _bridge is null) return;
        TimeSpan left = _bridge.Pairing.ExpiresAt - DateTimeOffset.UtcNow;
        _pairCode.Value = left > TimeSpan.Zero ? _bridge.Pairing.Code ?? "" : "";
        _expires.Value = _pairCode.Peek().Length == 0 ? "" : Lf("PairExpiresIn", (int)left.TotalMinutes, left.Seconds);
        IReadOnlyList<PendingChat> pending = _bridge.Pairing.Pending();
        if (!pending.SequenceEqual(_pending.Peek())) _pending.Value = pending;
    }

    internal void IgnorePending(PendingChat chat)
    {
        _bridge?.Pairing.Forget(chat.ChannelId, chat.ChatId);
        RefreshPairingState();
    }

    internal async Task AllowPendingAsync(PendingChat chat)
    {
        if (_bridge is null || _busy.Peek() || !_channels.Any(c => c.Id == chat.ChannelId)) return;
        _busy.Value = true;
        try
        {
            await _bridge.AllowAsync(chat);
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_disposed) return;
                if (_channels.Find(c => c.Id == chat.ChannelId) is { } ch && !ch.Grants.Any(r => r.Grant.ChatId.Trim() == chat.ChatId))
                {
                    ch.Grants.Add(new GrantEditor(new ChatGrant { ChatId = chat.ChatId, IsGroup = chat.IsGroup, Label = chat.UserName }));
                    InvalidateEditors();
                }
                _status.Value = Lf("PairAllowed", chat.ChatId);
                RefreshPairingState();
            });
        }
        catch (Exception ex) { ShowError(ex); }
        finally { EndBusy(); }
    }
}
