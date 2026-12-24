using System.Globalization;
using System.Text.Json;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Bridge;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Interop;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Collaboration access view: IM Bridge channels (Feishu, DingTalk, Telegram, WeCom with <see cref="ArcQrCode"/>),
/// pairing codes, and External MCP Server configuration with <see cref="ArcTabs"/> and <see cref="ArcCodeBlock"/>.
/// </summary>
public partial class CollaborationView
{
    private readonly ArcScopedState<bool> _busy = new(true);
    private readonly ArcScopedState<int> _language = new(0);
    private readonly ArcScopedState<string?> _model = new(null);
    private readonly Task _initialLoad;
    private bool _loaded;
    private bool _disposed;
    private IReadOnlyList<ResolvedModel> _models = [];
    private string? _removedModelId;
    private readonly HashSet<string> _removedChannels = [];
    private readonly CancellationTokenSource _probeLifetime = new();

    private readonly IPluginContext _context;
    private readonly BridgeSettingsStore _bridgeStore;
    private readonly McpServerSettingsStore _mcpStore;
    private readonly Loc _loc;
    private readonly Func<Task> _restart;
    private readonly BridgeService? _bridge;
    private readonly UiTimer _refresh;
    private readonly List<ChannelEditModel> _channels = [];
    private BridgeSettings _settings = new();
    private McpServerSettings _mcp = new();
    private IDisposable? _themeSub;

    private readonly ArcScopedState<bool> _bridgeEnabled = new(false);
    private readonly ArcScopedState<int> _bridgeMode = new(1);
    private readonly ArcScopedState<int> _bridgeApproval = new(0);
    private readonly ArcScopedState<bool> _allowEscalation = new(false);
    private readonly ArcScopedState<string> _turnTimeout = new("300");
    private readonly ArcScopedState<string> _approvalTimeout = new("120");
    private readonly ArcScopedState<string> _concurrency = new("2");
    private readonly ArcScopedState<string> _pairCode = new("");
    private readonly ArcScopedState<bool> _mcpEnabled = new(true);
    private readonly ArcScopedState<string> _mcpPort = new("8391");
    private readonly ArcScopedState<int> _mcpMode = new(1);
    private readonly ArcScopedState<int> _mcpApproval = new(0);
    private readonly ArcScopedState<bool> _mcpAutoDownloads = new(false);
    private readonly ArcScopedState<bool> _mcpAutoUploads = new(false);
    private readonly ArcScopedState<string> _mcpToken = new("");
    private readonly ArcScopedState<string> _mcpFormatTab = new("claude");
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<int> _revision = new(0);

    public CollaborationView(IPluginContext context, Loc loc, Func<Task> restart, BridgeService? bridge = null)
    {
        _context = context;
        _loc = loc;
        _restart = restart;
        _bridge = bridge;
        _bridgeStore = new BridgeSettingsStore(context);
        _mcpStore = new McpServerSettingsStore(context);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);
        _refresh = new UiTimer(TimeSpan.FromSeconds(3), RefreshPairingState);
        _initialLoad = LoadCoreAsync();
    }

    public string SectionBridgeTitle => L("SecBridge");
    public string BridgeEnabledLabel => L("BridgeEnabled");
    public string BridgeEnabledHint => L("BridgeEnabledHint");
    public string BridgeModeLabel => L("BridgeMode");
    public string BridgeApprovalLabel => L("BridgeApproval");
    public string ModeChatLabel => L("ModeChat");
    public string ModePlanLabel => L("ModePlan");
    public string ModeAgentLabel => L("ModeAgent");
    public string ApprovalAskLabel => L("ApprovalAsk");
    public string ApprovalReadOnlyLabel => L("ApprovalReadOnly");
    public string ApprovalBypassLabel => L("ApprovalBypass");
    public string EscalationLabel => L("BridgeEscalation");
    public string EscalationHint => L("BridgeEscalationHint");
    public string TurnTimeoutLabel => L("BridgeTurnTimeout");
    public string ApprovalTimeoutLabel => L("BridgeApprovalTimeout");
    public string ConcurrencyLabel => L("BridgeConcurrency");
    public string SectionChannelsTitle => L("SecChannels");
    public string NoChannelsHint => L("ChannelNone");
    public string NameLabel => L("Name");
    public string DeleteLabel => L("Delete");
    public string SectionPairingTitle => L("SecPairing");
    public string PairSelfLabel => L("PairForSelf");
    public string PairGroupLabel => L("PairForGroup");
    public string SectionMcpTitle => L("SecMcpServer");
    public string McpEnabledLabel => L("McpServerEnabled");
    public string McpEnabledHint => L("McpServerEnabledHint");
    public string McpPortLabel => L("McpServerPort");
    public string McpTokenLabel => L("McpServerToken");
    public string CopyLabel => L("Copy");
    public string RotateTokenLabel => L("McpServerRotate");
    public string McpAutoDownloadsLabel => L("McpAutoApproveDownloads");
    public string McpAutoUploadsLabel => L("McpAutoApproveUploads");
    public string SaveLabel => L("Save");

    public bool BridgeEnabled => _bridgeEnabled.Value;
    public int BridgeModeIndex => _bridgeMode.Value;
    public int BridgeApprovalIndex => _bridgeApproval.Value;
    public bool AllowEscalation => _allowEscalation.Value;
    public string TurnTimeoutText => _turnTimeout.Value;
    public string ApprovalTimeoutText => _approvalTimeout.Value;
    public string ConcurrencyText => _concurrency.Value;
    public string ActivePairCode => _pairCode.Value;
    public bool McpEnabled => _mcpEnabled.Value;
    public string McpPortText => _mcpPort.Value;
    public int McpModeIndex => _mcpMode.Value;
    public int McpApprovalIndex => _mcpApproval.Value;
    public bool McpAutoApproveDownloads => _mcpAutoDownloads.Value;
    public bool McpAutoApproveUploads => _mcpAutoUploads.Value;
    public string McpTokenText => _mcpToken.Value;
    public string ActiveMcpFormatTab => _mcpFormatTab.Value;
    public string StatusText => _status.Value;

    internal IReadOnlyList<ChannelEditModel> Channels
    {
        get
        {
            _ = _revision.Value;
            return _channels;
        }
    }

    public IReadOnlyList<ArcTabItem> McpFormatTabs =>
    [
        new("claude", L("McpClaudeTab")),
        new("codex", L("McpCodexTab")),
        new("copilot", L("McpCopilotTab")),
        new("json", L("McpJsonTab"))
    ];

    private string L(string key) { _ = _language.Value; return _loc[key]; }
    private string Lf(string key, params object[] args) { _ = _language.Value; return _loc.F(key, args); }
    private bool Busy => _busy.Value;
    internal string? SelectedModelId => _model.Value;
    internal bool RemovedModelSelected => _model.Value is { } id && id == _removedModelId;
    internal sealed record ModelOption(string Key, string? Id, string Name);
    internal IReadOnlyList<ModelOption> ModelOptions
    {
        get
        {
            _ = _revision.Value;
            List<ModelOption> items = [new("follow", null, L("BridgeModelFollow"))];
            items.AddRange(_models.Select(m => new ModelOption("id:" + m.Id, m.Id, $"{m.ProviderName} / {m.Name}")));
            if (_removedModelId is { } id) items.Add(new("removed", id, L("BridgeModelRemoved")));
            return items;
        }
    }
    internal void SelectModel(string? id) => _model.Value = id;
    public string ActiveMcpConfigLanguage => ActiveMcpFormatTab switch { "codex" => "toml", "json" or "copilot" => "json", _ => "bash" };
    private string ClientHint => L(ActiveMcpFormatTab switch
    {
        "codex" => "McpCodexHint", "copilot" => "McpCopilotHint", "json" => "McpJsonHint", _ => "McpClaudeHint"
    });
    private static readonly JsonSerializerOptions ConfigFormat = new() { WriteIndented = true };
    public string ActiveMcpConfigSnippet
    {
        get
        {
            int port = ParseInt(McpPortText, _mcp.Port, 1024, 65535);
            string url = $"http://127.0.0.1:{port}/mcp";
            string auth = $"Bearer {McpTokenText}";
            var headers = new { Authorization = auth };
            return ActiveMcpFormatTab switch
            {
                "codex" => $"[mcp_servers.velashell]\nurl = \"{url}\"\nhttp_headers = {{ Authorization = \"{auth}\" }}",
                "copilot" => JsonSerializer.Serialize(new { servers = new { velashell = new { type = "http", url, headers } } }, ConfigFormat),
                "json" => JsonSerializer.Serialize(new { mcpServers = new { velashell = new { url, headers } } }, ConfigFormat),
                _ => $"claude mcp add --transport http velashell {url} --header \"Authorization: {auth}\""
            };
        }
    }

    public void ApplyLoc()
    {
        _language.Value = _language.Peek() + 1;
        InvalidateEditors();
        RefreshPairingState();
    }

    public Task LoadAsync() => _initialLoad;

    private async Task LoadCoreAsync()
    {
        try
        {
            _settings = await _bridgeStore.LoadAsync();
            _mcp = await _mcpStore.LoadAsync();
            string token = await _mcpStore.TokenAsync();
            var saved = await _context.Sessions.ListSavedAsync();
            _mcp.NormalizeScope(saved);
            AiSettings ai = await new AiSettingsStore(_context).LoadAsync();
            List<ChannelEditModel> loaded = [];
            foreach (ChannelConfig cfg in _settings.Channels)
            {
                string? secret = await _bridgeStore.GetSecretAsync(cfg.Id, "secret");
                loaded.Add(new ChannelEditModel(cfg, secret ?? ""));
            }
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                ScopeChoices = Choices(saved);
                McpScope = _mcp.Scope?.Clone() ?? new();
                _models = ai.ResolveModels();
                string? pinned = string.IsNullOrWhiteSpace(_settings.ModelId) ? null : _settings.ModelId;
                _removedModelId = _models.Any(m => m.Id == pinned) ? null : pinned;
                _model.Value = pinned;
                _bridgeEnabled.Value = _settings.Enabled;
                _bridgeMode.Value = (int)_settings.Mode;
                _bridgeApproval.Value = (int)_settings.Approval;
                _allowEscalation.Value = _settings.AllowModeEscalation;
                _turnTimeout.Value = _settings.TurnTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
                _approvalTimeout.Value = _settings.ApprovalTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
                _concurrency.Value = _settings.MaxConcurrentTurns.ToString(CultureInfo.InvariantCulture);
                _mcpEnabled.Value = _mcp.Enabled;
                _mcpPort.Value = _mcp.Port.ToString(CultureInfo.InvariantCulture);
                _mcpMode.Value = (int)_mcp.Mode;
                _mcpApproval.Value = (int)_mcp.Approval;
                _mcpAutoDownloads.Value = _mcp.AutoApproveDownloads;
                _mcpAutoUploads.Value = _mcp.AutoApproveUploads;
                _mcpToken.Value = token;
                _channels.AddRange(loaded);
                _loaded = true;
                RefreshPairingState();
                InvalidateEditors();
            });
        }
        catch (Exception ex) { ShowError(ex); }
        finally { EndBusy(); }
    }

    public async Task SaveAsync()
    {
        if (!_loaded || _busy.Peek() || _disposed) return;
        _busy.Value = true;
        try
        {
            _settings.Enabled = _bridgeEnabled.Peek();
            _settings.Mode = (ChatMode)Math.Clamp(_bridgeMode.Peek(), 0, 2);
            _settings.Approval = (ApprovalMode)Math.Clamp(_bridgeApproval.Peek(), 0, 2);
            _settings.AllowModeEscalation = _allowEscalation.Peek();
            _settings.TurnTimeoutSeconds = ParseInt(_turnTimeout.Peek(), _settings.TurnTimeoutSeconds, 30, 3600);
            _settings.ApprovalTimeoutSeconds = ParseInt(_approvalTimeout.Peek(), _settings.ApprovalTimeoutSeconds, 10, 3600);
            _settings.MaxConcurrentTurns = ParseInt(_concurrency.Peek(), _settings.MaxConcurrentTurns, 1, 16);
            _settings.ModelId = _model.Peek();
            _mcp.Enabled = _mcpEnabled.Peek();
            _mcp.Port = ParseInt(_mcpPort.Peek(), _mcp.Port, 1024, 65535);
            _mcp.Mode = (ChatMode)Math.Clamp(_mcpMode.Peek(), 0, 2);
            _mcp.Approval = (ApprovalMode)Math.Clamp(_mcpApproval.Peek(), 0, 2);
            _mcp.Scope = McpScope.Clone();
            _mcp.AutoApproveDownloads = _mcpAutoDownloads.Peek();
            _mcp.AutoApproveUploads = _mcpAutoUploads.Peek();

            var rows = _channels.Select(ch => (Channel: ch.ReadConfig(), ch.Secret, ch.CallbackToken, ch.AesKey)).ToArray();
            string[] removed = [.. _removedChannels];
            List<(string Id, ChatGrant Grant)> redeemed = [];
            BridgeSettings current = await _bridgeStore.LoadAsync();
            _settings.ChatBindings = current.ChatBindings;
            foreach (var row in rows)
            {
                string id = row.Channel.Id;
                // Pair codes can be redeemed on the phone while this editor is open.
                // Merge only additions, not grants that the user deliberately removed.
                ChannelConfig? original = _settings.Channels.Find(c => c.Id == id);
                if (current.Channels.Find(c => c.Id == id) is { } live)
                {
                    foreach (ChatGrant grant in live.Grants)
                    {
                        if (original?.GrantFor(grant.ChatId) is null && row.Channel.GrantFor(grant.ChatId) is null)
                        {
                            row.Channel.Grants.Add(grant.Clone());
                            redeemed.Add((id, grant));
                        }
                    }
                }
                await _bridgeStore.SetSecretAsync(id, "secret", row.Secret.Trim());
                if (row.Channel.Kind != ChannelKind.WeCom) continue;
                if (!string.IsNullOrWhiteSpace(row.CallbackToken)) await _bridgeStore.SetSecretAsync(id, "token", row.CallbackToken.Trim());
                if (!string.IsNullOrWhiteSpace(row.AesKey)) await _bridgeStore.SetSecretAsync(id, "aeskey", row.AesKey.Trim());
            }
            _settings.Channels = [.. rows.Select(r => r.Channel)];
            await _bridgeStore.SaveAsync(_settings);
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                foreach ((string id, ChatGrant grant) in redeemed)
                {
                    if (_channels.Find(c => c.Id == id) is { } ch && !ch.Grants.Any(g => g.Grant.ChatId.Trim() == grant.ChatId))
                        ch.Grants.Add(new GrantEditor(grant));
                }
                InvalidateEditors();
            });
            foreach (string id in removed)
            {
                await _bridgeStore.SetSecretAsync(id, "secret", null);
                await _bridgeStore.SetSecretAsync(id, "token", null);
                await _bridgeStore.SetSecretAsync(id, "aeskey", null);
            }
            await _mcpStore.SaveAsync(_mcp);
            await _restart();
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_disposed) return;
                _removedChannels.ExceptWith(removed);
                if (_settings.ModelId != _removedModelId) _removedModelId = null;
                _status.Value = L("Saved");
                InvalidateEditors();
            });
        }
        catch (Exception ex) { ShowError(ex); }
        finally { EndBusy(); }
    }

    private void EndBusy() => UiThreadDispatcher.RunOnUi(() => { if (!_disposed) _busy.Value = false; });
    private void ShowError(Exception ex)
    {
        _context.Log.Warn($"Collaboration settings: {ex.Message}");
        UiThreadDispatcher.RunOnUi(() => { if (!_disposed) _status.Value = $"{L("Error")}: {ex.Message}"; });
    }

    public void SetMcpAutoApproveDownloads(bool value) => _mcpAutoDownloads.Value = value;
    public void SetMcpAutoApproveUploads(bool value) => _mcpAutoUploads.Value = value;
    public void SetBridgeEnabled(bool value) => _bridgeEnabled.Value = value;
    public void SetMcpEnabled(bool value) => _mcpEnabled.Value = value;
    public void SelectMcpFormatTab(string key) => _mcpFormatTab.Value = key;

    internal async Task RotateTokenAsync()
    {
        if (Busy) return;
        _busy.Value = true;
        try
        {
            string rotated = await _mcpStore.RotateTokenAsync();
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_disposed) return;
                _mcpToken.Value = rotated;
                _status.Value = L("McpServerRotated");
            });
            await _restart();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { EndBusy(); }
    }

    private async Task CopyTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            await _context.Clipboard.SetTextAsync(text);
            UiThreadDispatcher.RunOnUi(() => { if (!_disposed) _status.Value = L("McpCopied"); });
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void HandleCopyConfig() => _ = CopyTextAsync(ActiveMcpConfigSnippet);
    internal void SelectMcpApproval(int index) => _mcpApproval.Value = index;
    private void OnBridgeEnabledChanged(bool v) => _bridgeEnabled.Value = v;
    private void SelectBridgeMode(int idx) => _bridgeMode.Value = idx;
    private void SelectBridgeApproval(int idx) => _bridgeApproval.Value = idx;
    private void OnEscalationChanged(bool v) => _allowEscalation.Value = v;
    private void OnTurnTimeoutChanged(string v) => _turnTimeout.Value = v;
    private void OnApprovalTimeoutChanged(string v) => _approvalTimeout.Value = v;
    private void OnConcurrencyChanged(string v) => _concurrency.Value = v;
    private void OnMcpEnabledChanged(bool v) => _mcpEnabled.Value = v;
    internal void OnMcpPortChanged(string v) => _mcpPort.Value = v;
    private void SelectMcpMode(int idx) => _mcpMode.Value = idx;
    private void OnMcpAutoDownloadsChanged(bool v) => _mcpAutoDownloads.Value = v;
    private void OnMcpAutoUploadsChanged(bool v) => _mcpAutoUploads.Value = v;
    private void HandleCopyToken() => _ = CopyTextAsync(_mcpToken.Peek());
    private void HandleRotateToken() => _ = RotateTokenAsync();
    private void HandleSave() => _ = SaveAsync();

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _language.Attach(ref disposables);
        _busy.Attach(ref disposables);
        _model.Attach(ref disposables);
        _expires.Attach(ref disposables);
        _pending.Attach(ref disposables);
        _bridgeEnabled.Attach(ref disposables);
        _bridgeMode.Attach(ref disposables);
        _bridgeApproval.Attach(ref disposables);
        _allowEscalation.Attach(ref disposables);
        _turnTimeout.Attach(ref disposables);
        _approvalTimeout.Attach(ref disposables);
        _concurrency.Attach(ref disposables);
        _pairCode.Attach(ref disposables);
        _mcpEnabled.Attach(ref disposables);
        _mcpPort.Attach(ref disposables);
        _mcpMode.Attach(ref disposables);
        _mcpApproval.Attach(ref disposables);
        _mcpAutoDownloads.Attach(ref disposables);
        _mcpAutoUploads.Attach(ref disposables);
        _mcpToken.Attach(ref disposables);
        _mcpFormatTab.Attach(ref disposables);
        _status.Attach(ref disposables);
        _revision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _refresh.Start();
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void OnUnmounting()
    {
        _refresh.Stop();
        base.OnUnmounting();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _probeLifetime.Cancel();
            _probeLifetime.Dispose();
            _refresh.Dispose();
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
    }
}
