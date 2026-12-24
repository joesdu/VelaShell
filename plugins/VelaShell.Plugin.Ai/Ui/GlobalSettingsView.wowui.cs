using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Global AI settings view (system prompt, context compaction, follow-up suggestions, image generation,
/// web search, and failover chain with live health probes).
/// </summary>
public partial class GlobalSettingsView
{
    internal sealed record ImageChoiceRow(string Key, string? Id, string Label, bool Selected);
    internal sealed record CandidateRow(string Id, string Label);
    internal sealed record FailoverRow(int Index, string ModelId, string DisplayName, string StatusBadge, ArcStatus StatusTone);

    private sealed record ProbeResult(bool Ok, DateTime At, string? Error);

    private readonly IPluginContext _context;
    private readonly AiSettingsStore _store;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly Func<AiSettings, Task> _persist;
    private readonly Action<bool> _onSettingsReloaded;
    private readonly ProviderHealth? _health;
    private readonly List<FailoverEntry> _chain = [];
    private readonly Dictionary<string, ProbeResult> _probeResults = [with(StringComparer.Ordinal)];
    private readonly UiTimer _lightTimer;
    private CancellationTokenSource? _probeCts;
    private IDisposable? _themeSub;

    private readonly ArcScopedState<string> _systemPrompt = new("");
    private readonly ArcScopedState<bool> _compactContext = new(true);
    private readonly ArcScopedState<bool> _suggestFollowUps = new(true);
    private readonly ArcScopedState<bool> _imageEnabled = new(false);
    private readonly ArcScopedState<string?> _imageModelId = new(null);
    private readonly ArcScopedState<bool> _webEnabled = new(false);
    private readonly ArcScopedState<string> _webSearxUrl = new("");
    private readonly ArcScopedState<string> _webMaxResults = new("5");
    private readonly ArcScopedState<bool> _webNative = new(true);
    private readonly ArcScopedState<bool> _webPrivate = new(false);
    private readonly ArcScopedState<string> _webAllowedHosts = new("");
    private readonly ArcScopedState<bool> _failoverAcrossAccounts = new(false);
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<string> _failoverStatus = new("");
    private readonly ArcScopedState<int> _revision = new(0);

    public GlobalSettingsView(IPluginContext context, AiSettingsStore store, AiSettings settings, Loc loc,
        Func<AiSettings, Task> persist, Action<bool> onSettingsReloaded, ProviderHealth? health = null)
    {
        _context = context;
        _store = store;
        _settings = settings;
        _loc = loc;
        _persist = persist;
        _onSettingsReloaded = onSettingsReloaded;
        _health = health;
        _lightTimer = new UiTimer(TimeSpan.FromSeconds(2), () => _revision.Value = _revision.Peek() + 1);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);

        foreach (FailoverEntry entry in settings.FailoverChain)
        {
            _chain.Add(new FailoverEntry { ModelId = entry.ModelId });
        }
        LoadFromSettings();
    }

    public string SectionGlobalTitle => _loc["SecGlobal"];
    public string SystemPromptLabel => _loc["SystemPrompt"];
    public string CompactContextLabel => _loc["CompactContext"];
    public string CompactContextHint => _loc["CompactContextHint"];
    public string SuggestFollowUpsLabel => _loc["SuggestFollowUps"];
    public string SuggestFollowUpsHint => _loc["SuggestFollowUpsHint"];
    public string SectionImageTitle => _loc["SecImageGeneration"];
    public string ImageEnabledLabel => _loc["ImageGenerationEnabled"];
    public string ImageModelLabel => _loc["ImageGenerationModel"];
    public string ImageModelHint => _loc["ImageGenerationHint"];
    public string SectionWebTitle => _loc["SecWebSearch"];
    public string WebEnabledLabel => _loc["WebEnabled"];
    public string WebEnabledHint => _loc["WebEnabledHint"];
    public string WebSearxUrlLabel => _loc["WebSearxUrl"];
    public string WebSearxHint => _loc["WebSearxHint"];
    public string WebMaxResultsLabel => _loc["WebMaxResults"];
    public string WebNativeLabel => _loc["WebNative"];
    public string WebNativeHint => _loc["WebNativeHint"];
    public string WebPrivateLabel => _loc["WebPrivate"];
    public string WebPrivateHint => _loc["WebPrivateHint"];
    public string WebAllowedHostsLabel => _loc["WebAllowedHosts"];
    public string WebAllowedHostsHint => _loc["WebAllowedHostsHint"];
    public string SectionFailoverTitle => _loc["SecFailover"];
    public string FailoverHint => _loc["FailoverHint"];
    public string FailoverProbeAllLabel => _loc["FailoverProbeAll"];
    public string FailoverAcrossAccountsLabel => _loc["FailoverAcrossAccounts"];
    public string FailoverAcrossAccountsHint => _loc["FailoverAcrossAccountsHint"];
    public string SaveLabel => _loc["Save"];

    public string SystemPromptValue => _systemPrompt.Value;
    public bool CompactContextValue => _compactContext.Value;
    public bool SuggestFollowUpsValue => _suggestFollowUps.Value;
    public bool ImageEnabledValue => _imageEnabled.Value;
    public string? SelectedImageModelId => _imageModelId.Value;
    public bool WebEnabledValue => _webEnabled.Value;
    public string WebSearxUrlValue => _webSearxUrl.Value;
    public string WebMaxResultsValue => _webMaxResults.Value;
    public bool WebNativeValue => _webNative.Value;
    public bool WebPrivateValue => _webPrivate.Value;
    public string WebAllowedHostsValue => _webAllowedHosts.Value;
    public bool FailoverAcrossAccountsValue => _failoverAcrossAccounts.Value;
    public string StatusText => _status.Value;
    public string FailoverStatusText => _failoverStatus.Value;
    public IReadOnlyList<FailoverEntry> DraftChain => _chain;

    internal IReadOnlyList<ImageChoiceRow> ImageModelChoices
    {
        get
        {
            _ = _revision.Value;
            string? selectedId = _imageModelId.Value;
            var rows = new List<ImageChoiceRow>
            {
                new("none", null, _loc["ImageGenerationNone"], selectedId is null)
            };
            foreach (ResolvedModel model in _settings.ResolveModels().Where(AiSettingsStore.IsImageModel))
            {
                string label = string.IsNullOrWhiteSpace(model.ProviderName) ? model.Name : $"{model.ProviderName} · {model.Name}";
                rows.Add(new ImageChoiceRow(model.Id, model.Id, label, string.Equals(selectedId, model.Id, StringComparison.Ordinal)));
            }
            if (selectedId is not null && rows.All(r => r.Id != selectedId))
            {
                rows.Add(new ImageChoiceRow("missing:" + selectedId, selectedId, _loc.F("ImageGenerationMissing", selectedId), true));
            }
            return rows;
        }
    }

    internal IReadOnlyList<CandidateRow> AddableCandidates
    {
        get
        {
            _ = _revision.Value;
            var rows = new List<CandidateRow>();
            foreach (ResolvedModel model in _settings.ResolveModels())
            {
                if (_chain.Any(e => e.ModelId == model.Id)) continue;
                string label = string.IsNullOrWhiteSpace(model.ProviderName) ? model.Name : $"{model.ProviderName} · {model.Name}";
                rows.Add(new CandidateRow(model.Id, label));
            }
            return rows;
        }
    }

    internal IReadOnlyList<FailoverRow> ChainRows
    {
        get
        {
            _ = _revision.Value;
            var rows = new List<FailoverRow>(_chain.Count);
            for (int i = 0; i < _chain.Count; i++)
            {
                string id = _chain[i].ModelId;
                ResolvedModel? model = _settings.FindModel(id);
                string label = model is null
                    ? id
                    : (string.IsNullOrWhiteSpace(model.ProviderName) ? model.Name : $"{model.ProviderName} · {model.Name}");
                (string badge, ArcStatus tone) = StatusFor(id);
                rows.Add(new FailoverRow(i, id, label, badge, tone));
            }
            return rows;
        }
    }

    public void ApplyLoc() => _revision.Value = _revision.Peek() + 1;

    public void RefreshFromProviders(bool requestChanged = true)
    {
        if (requestChanged)
        {
            _probeCts?.Cancel();
            _probeResults.Clear();
            _failoverStatus.Value = "";
        }
        _chain.RemoveAll(e => _settings.FindModel(e.ModelId) is null);
        _revision.Value = _revision.Peek() + 1;
    }

    public void AddFailoverModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || _chain.Any(e => e.ModelId == modelId)) return;
        _chain.Add(new FailoverEntry { ModelId = modelId });
        _revision.Value = _revision.Peek() + 1;
    }

    public void RemoveFailover(string modelId)
    {
        _chain.RemoveAll(e => e.ModelId == modelId);
        _probeResults.Remove(modelId);
        _revision.Value = _revision.Peek() + 1;
    }

    public void MoveFailover(int index, int delta)
    {
        int target = index + delta;
        if (index < 0 || index >= _chain.Count || target < 0 || target >= _chain.Count) return;
        (_chain[index], _chain[target]) = (_chain[target], _chain[index]);
        _revision.Value = _revision.Peek() + 1;
    }

    public async Task SaveAsync()
    {
        try
        {
            AiSettings draft = await _store.LoadAsync();
            draft.SystemPrompt = _systemPrompt.Peek().Trim();
            draft.CompactContext = _compactContext.Peek();
            draft.SuggestFollowUps = _suggestFollowUps.Peek();
            draft.ImageGenerationEnabled = _imageEnabled.Peek();
            draft.ImageModelId = _imageModelId.Peek();
            draft.AutoFailoverAcrossAccounts = _failoverAcrossAccounts.Peek();
            draft.WebSearch.Enabled = _webEnabled.Peek();
            draft.WebSearch.SearxngBaseUrl = _webSearxUrl.Peek().Trim();
            draft.WebSearch.MaxResults = int.TryParse(_webMaxResults.Peek().Trim(), out int max) ? Math.Clamp(max, 1, 20) : 5;
            draft.WebSearch.PreferProviderNative = _webNative.Peek();
            draft.WebSearch.AllowPrivateNetwork = _webPrivate.Peek();
            draft.WebSearch.AllowedPrivateHosts = _webAllowedHosts.Peek().Trim();
            draft.FailoverChain = [.. _chain.Select(e => new FailoverEntry { ModelId = e.ModelId })];

            await _persist(draft);
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["Saved"]);
        }
        catch (Exception ex)
        {
            _context.Log.Error("Saving AI global settings failed.", ex);
            UiThreadDispatcher.RunOnUi(() =>
            {
                _status.Value = $"{_loc["Error"]}: {ex.Message}";
                _onSettingsReloaded(false);
            });
        }
    }

    public async Task ProbeAllAsync()
    {
        _probeCts?.Cancel();
        _probeCts = new CancellationTokenSource();
        CancellationToken ct = _probeCts.Token;
        int passed = 0, failed = 0;
        List<string> ids = [.. _chain.Select(e => e.ModelId)];
        foreach (string id in ids)
        {
            if (ct.IsCancellationRequested) break;
            bool ok = await ProbeOneAsync(id, ct);
            if (ok) passed++; else failed++;
        }
        if (!ct.IsCancellationRequested)
        {
            UiThreadDispatcher.RunOnUi(() => _failoverStatus.Value = _loc.F("FailoverProbeDone", passed, failed));
        }
    }

    public async Task<bool> ProbeOneAsync(string modelId, CancellationToken ct = default)
    {
        if (_settings.FindModel(modelId) is not { } model) return false;
        UiThreadDispatcher.RunOnUi(() => _failoverStatus.Value = _loc.F("FailoverProbing", model.Name));
        try
        {
            (Exception? error, _) = await HealthProbe.ProbeAsync(_store, model, cancellationToken: ct);
            if (error is not null)
            {
                throw error;
            }
            _health?.Record(model.Id, ok: true);
            _probeResults[model.Id] = new ProbeResult(true, DateTime.UtcNow, null);
            UiThreadDispatcher.RunOnUi(() => _revision.Value = _revision.Peek() + 1);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _health?.Record(model.Id, ok: false);
            _probeResults[model.Id] = new ProbeResult(false, DateTime.UtcNow, ex.Message);
            UiThreadDispatcher.RunOnUi(() => _revision.Value = _revision.Peek() + 1);
            return false;
        }
    }

    private (string Badge, ArcStatus Tone) StatusFor(string modelId)
    {
        if (_health?.IsCooling(modelId) == true)
        {
            return (_loc["StatusFailed"], ArcStatus.Warning);
        }
        if (_probeResults.TryGetValue(modelId, out ProbeResult? result))
        {
            return result.Ok ? (_loc["StatusOk"], ArcStatus.Success) : (_loc["StatusFailed"], ArcStatus.Danger);
        }
        return ("—", ArcStatus.Default);
    }

    private void LoadFromSettings()
    {
        _systemPrompt.Value = _settings.SystemPrompt ?? "";
        _compactContext.Value = _settings.CompactContext;
        _suggestFollowUps.Value = _settings.SuggestFollowUps;
        _imageEnabled.Value = _settings.ImageToolsEnabled;
        _imageModelId.Value = _settings.ImageModelId;
        _webEnabled.Value = _settings.WebSearch.Enabled;
        _webSearxUrl.Value = _settings.WebSearch.SearxngBaseUrl;
        _webMaxResults.Value = _settings.WebSearch.MaxResults.ToString();
        _webNative.Value = _settings.WebSearch.PreferProviderNative;
        _webPrivate.Value = _settings.WebSearch.AllowPrivateNetwork;
        _webAllowedHosts.Value = _settings.WebSearch.AllowedPrivateHosts;
        _failoverAcrossAccounts.Value = _settings.AutoFailoverAcrossAccounts;
    }

    private void OnSystemPromptChanged(string v) => _systemPrompt.Value = v;
    private void OnCompactContextChanged(bool v) => _compactContext.Value = v;
    private void OnSuggestFollowUpsChanged(bool v) => _suggestFollowUps.Value = v;
    private void OnImageEnabledChanged(bool v) => _imageEnabled.Value = v;
    private void SelectImageModel(string? id) => _imageModelId.Value = id;
    private void OnWebEnabledChanged(bool v) => _webEnabled.Value = v;
    private void OnWebSearxUrlChanged(string v) => _webSearxUrl.Value = v;
    private void OnWebMaxResultsChanged(string v) => _webMaxResults.Value = v;
    private void OnWebNativeChanged(bool v) => _webNative.Value = v;
    private void OnWebPrivateChanged(bool v) => _webPrivate.Value = v;
    private void OnWebAllowedHostsChanged(string v) => _webAllowedHosts.Value = v;
    private void OnFailoverAcrossAccountsChanged(bool v) => _failoverAcrossAccounts.Value = v;
    private void HandleSave() => _ = SaveAsync();
    private void HandleProbeAll() => _ = ProbeAllAsync();
    private void HandleProbeOne(string id) => _ = ProbeOneAsync(id);

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        _systemPrompt.Attach(ref disposables);
        _compactContext.Attach(ref disposables);
        _suggestFollowUps.Attach(ref disposables);
        _imageEnabled.Attach(ref disposables);
        _imageModelId.Attach(ref disposables);
        _webEnabled.Attach(ref disposables);
        _webSearxUrl.Attach(ref disposables);
        _webMaxResults.Attach(ref disposables);
        _webNative.Attach(ref disposables);
        _webPrivate.Attach(ref disposables);
        _webAllowedHosts.Attach(ref disposables);
        _failoverAcrossAccounts.Attach(ref disposables);
        _status.Attach(ref disposables);
        _failoverStatus.Attach(ref disposables);
        _revision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _lightTimer.Start();
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void OnUnmounting()
    {
        _lightTimer.Stop();
        _probeCts?.Cancel();
        base.OnUnmounting();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lightTimer.Dispose();
            _probeCts?.Dispose();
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
