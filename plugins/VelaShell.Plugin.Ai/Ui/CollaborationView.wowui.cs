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
    internal sealed class ChannelEditModel
    {
        public required ChannelConfig Config { get; init; }
        public string Id => Config.Id;
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string AppId { get; set; } = "";
        public string Secret { get; set; } = "";
        public bool NeedsAppId => Config.Kind != ChannelKind.Telegram;
        public string Title => string.IsNullOrWhiteSpace(Name) ? KindLabel : Name;
        public string KindLabel => Config.Kind switch
        {
            ChannelKind.Feishu => "飞书 / Lark",
            ChannelKind.DingTalk => "钉钉 / DingTalk",
            ChannelKind.Telegram => "Telegram",
            ChannelKind.WeCom => "企业微信 / WeCom",
            _ => Config.Kind.ToString()
        };
        public string InviteQrUrl => Config.Kind == ChannelKind.Feishu && !string.IsNullOrWhiteSpace(AppId)
            ? $"https://applink.feishu.cn/client/bot/open?appId={Uri.EscapeDataString(AppId.Trim())}"
            : "";
    }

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
    private readonly ArcScopedState<string> _mcpPort = new("19418");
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
        _ = LoadAsync();
    }

    public string SectionBridgeTitle => _loc["SecBridge"];
    public string BridgeEnabledLabel => _loc["BridgeEnabled"];
    public string BridgeEnabledHint => _loc["BridgeEnabledHint"];
    public string BridgeModeLabel => _loc["BridgeMode"];
    public string BridgeApprovalLabel => _loc["BridgeApproval"];
    public string ModeChatLabel => _loc["ModeChat"];
    public string ModePlanLabel => _loc["ModePlan"];
    public string ModeAgentLabel => _loc["ModeAgent"];
    public string ApprovalAskLabel => _loc["ApprovalAsk"];
    public string ApprovalReadOnlyLabel => _loc["ApprovalReadOnly"];
    public string ApprovalBypassLabel => _loc["ApprovalBypass"];
    public string EscalationLabel => _loc["BridgeEscalation"];
    public string EscalationHint => _loc["BridgeEscalationHint"];
    public string TurnTimeoutLabel => _loc["BridgeTurnTimeout"];
    public string ApprovalTimeoutLabel => _loc["BridgeApprovalTimeout"];
    public string ConcurrencyLabel => _loc["BridgeConcurrency"];
    public string SectionChannelsTitle => _loc["SecChannels"];
    public string NoChannelsHint => _loc["ChannelNone"];
    public string NameLabel => _loc["Name"];
    public string DeleteLabel => _loc["Delete"];
    public string SectionPairingTitle => _loc["SecPairing"];
    public string PairSelfLabel => _loc["PairForSelf"];
    public string PairGroupLabel => _loc["PairForGroup"];
    public string SectionMcpTitle => _loc["SecMcpServer"];
    public string McpEnabledLabel => _loc["McpServerEnabled"];
    public string McpEnabledHint => _loc["McpServerEnabledHint"];
    public string McpPortLabel => _loc["McpServerPort"];
    public string McpTokenLabel => _loc["McpServerToken"];
    public string CopyLabel => _loc["Copy"];
    public string RotateTokenLabel => _loc["McpServerRotate"];
    public string McpAutoDownloadsLabel => _loc["McpAutoApproveDownloads"];
    public string McpAutoUploadsLabel => _loc["McpAutoApproveUploads"];
    public string SaveLabel => _loc["Save"];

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
        new("claude", _loc["McpClaudeTab"]),
        new("codex", _loc["McpCodexTab"]),
        new("copilot", _loc["McpCopilotTab"]),
        new("json", _loc["McpJsonTab"])
    ];

    public string ActiveMcpConfigLanguage => _mcpFormatTab.Value == "json" ? "json" : "bash";

    public string ActiveMcpConfigSnippet
    {
        get
        {
            int port = int.TryParse(_mcpPort.Value, out int p) && p is > 0 and <= 65535 ? p : _mcp.Port;
            string url = $"http://127.0.0.1:{port}/mcp";
            string token = _mcpToken.Value;
            return _mcpFormatTab.Value switch
            {
                "codex" => $"codex mcp add velashell --url {url} --bearer-token-env-var VELASHELL_MCP_TOKEN",
                "copilot" => $"# MCP Server URL: {url}\n# Authorization: Bearer {token}",
                "json" => JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["velashell"] = new
                        {
                            type = "http",
                            url,
                            headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" }
                        }
                    }
                }, new JsonSerializerOptions { WriteIndented = true }),
                _ => $"claude mcp add --transport http velashell {url} --header \"Authorization: Bearer {token}\""
            };
        }
    }

    public void ApplyLoc() => _revision.Value = _revision.Peek() + 1;

    public async Task LoadAsync()
    {
        _settings = await _bridgeStore.LoadAsync();
        _mcp = await _mcpStore.LoadAsync();
        string token = await _mcpStore.TokenAsync();

        var loadedChannels = new List<ChannelEditModel>(_settings.Channels.Count);
        foreach (ChannelConfig cfg in _settings.Channels)
        {
            string? secret = await _bridgeStore.GetSecretAsync(cfg.Id, "secret");
            loadedChannels.Add(new ChannelEditModel
            {
                Config = cfg,
                Name = cfg.DisplayName,
                Enabled = cfg.Enabled,
                AppId = cfg.AppId,
                Secret = secret ?? ""
            });
        }

        await UiThreadDispatcher.InvokeAsync(() =>
        {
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

            _channels.Clear();
            _channels.AddRange(loadedChannels);
            RefreshPairingState();
            _revision.Value = _revision.Peek() + 1;
        });
    }

    public async Task SaveAsync()
    {
        try
        {
            _settings.Enabled = _bridgeEnabled.Peek();
            _settings.Mode = (ChatMode)Math.Clamp(_bridgeMode.Peek(), 0, 2);
            _settings.Approval = (ApprovalMode)Math.Clamp(_bridgeApproval.Peek(), 0, 2);
            _settings.AllowModeEscalation = _allowEscalation.Peek();
            if (int.TryParse(_turnTimeout.Peek(), out int turnSec) && turnSec > 0) _settings.TurnTimeoutSeconds = turnSec;
            if (int.TryParse(_approvalTimeout.Peek(), out int appSec) && appSec > 0) _settings.ApprovalTimeoutSeconds = appSec;
            if (int.TryParse(_concurrency.Peek(), out int conc) && conc > 0) _settings.MaxConcurrentTurns = conc;

            _settings.Channels = [];
            foreach (ChannelEditModel ch in _channels)
            {
                ch.Config.DisplayName = ch.Name.Trim();
                ch.Config.Enabled = ch.Enabled;
                ch.Config.AppId = ch.AppId.Trim();
                _settings.Channels.Add(ch.Config);
                if (!string.IsNullOrWhiteSpace(ch.Secret))
                {
                    await _bridgeStore.SetSecretAsync(ch.Config.Id, "secret", ch.Secret.Trim());
                }
            }
            await _bridgeStore.SaveAsync(_settings);

            _mcp.Enabled = _mcpEnabled.Peek();
            if (int.TryParse(_mcpPort.Peek(), out int port) && port is > 0 and <= 65535) _mcp.Port = port;
            _mcp.Mode = (ChatMode)Math.Clamp(_mcpMode.Peek(), 0, 2);
            _mcp.Approval = (ApprovalMode)Math.Clamp(_mcpApproval.Peek(), 0, 2);
            _mcp.AutoApproveDownloads = _mcpAutoDownloads.Peek();
            _mcp.AutoApproveUploads = _mcpAutoUploads.Peek();
            await _mcpStore.SaveAsync(_mcp);

            await _restart();
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["Saved"]);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving collaboration settings failed: {ex.Message}");
            UiThreadDispatcher.RunOnUi(() => _status.Value = $"{_loc["Error"]}: {ex.Message}");
        }
    }

    public void AddChannel(ChannelKind kind)
    {
        var cfg = new ChannelConfig { Kind = kind, DisplayName = kind.ToString(), Enabled = true };
        _channels.Add(new ChannelEditModel { Config = cfg, Name = cfg.DisplayName, Enabled = true });
        _revision.Value = _revision.Peek() + 1;
    }

    public void RemoveChannel(string id)
    {
        _channels.RemoveAll(c => c.Id == id);
        _revision.Value = _revision.Peek() + 1;
    }

    public void SetMcpAutoApproveDownloads(bool value) => _mcpAutoDownloads.Value = value;
    public void SetMcpAutoApproveUploads(bool value) => _mcpAutoUploads.Value = value;
    public void SetBridgeEnabled(bool value) => _bridgeEnabled.Value = value;
    public void SetMcpEnabled(bool value) => _mcpEnabled.Value = value;
    public void SelectMcpFormatTab(string key) => _mcpFormatTab.Value = key;

    private void SetChannelEnabled(string id, bool enabled)
    {
        if (_channels.FirstOrDefault(c => c.Id == id) is { } ch) { ch.Enabled = enabled; _revision.Value = _revision.Peek() + 1; }
    }

    private void SetChannelName(string id, string name)
    {
        if (_channels.FirstOrDefault(c => c.Id == id) is { } ch) ch.Name = name;
    }

    private void SetChannelAppId(string id, string appId)
    {
        if (_channels.FirstOrDefault(c => c.Id == id) is { } ch) { ch.AppId = appId; _revision.Value = _revision.Peek() + 1; }
    }

    private void SetChannelSecret(string id, string secret)
    {
        if (_channels.FirstOrDefault(c => c.Id == id) is { } ch) ch.Secret = secret;
    }

    private void IssueSelfPairCode()
    {
        if (_bridge is null) return;
        _pairCode.Value = _bridge.Pairing.Issue(template: null);
    }

    private void IssueGroupPairCode()
    {
        if (_bridge is null) return;
        _pairCode.Value = _bridge.Pairing.Issue(template: new ChatGrant { Scope = new SessionScope() });
    }

    private void RefreshPairingState()
    {
        if (_bridge?.Pairing.Code is { Length: > 0 } active)
        {
            _pairCode.Value = active;
        }
    }

    private async Task RotateTokenAsync()
    {
        string rotated = await _mcpStore.RotateTokenAsync();
        UiThreadDispatcher.RunOnUi(() => _mcpToken.Value = rotated);
        await _restart();
    }

    private async Task CopyTextAsync(string text)
    {
        await _context.Clipboard.SetTextAsync(text);
        UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["Copied"]);
    }

    private void OnBridgeEnabledChanged(bool v) => _bridgeEnabled.Value = v;
    private void SelectBridgeMode(int idx) => _bridgeMode.Value = idx;
    private void SelectBridgeApproval(int idx) => _bridgeApproval.Value = idx;
    private void OnEscalationChanged(bool v) => _allowEscalation.Value = v;
    private void OnTurnTimeoutChanged(string v) => _turnTimeout.Value = v;
    private void OnApprovalTimeoutChanged(string v) => _approvalTimeout.Value = v;
    private void OnConcurrencyChanged(string v) => _concurrency.Value = v;
    private void OnMcpEnabledChanged(bool v) => _mcpEnabled.Value = v;
    private void OnMcpPortChanged(string v) => _mcpPort.Value = v;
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
