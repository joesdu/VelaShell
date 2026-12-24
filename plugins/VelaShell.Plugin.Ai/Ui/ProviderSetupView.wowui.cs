using System.Globalization;
using System.Text.Json;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>配置自定义 API 端点与密钥；模型由设置页的模型清单管理。</summary>
public sealed partial class ProviderSetupView
{
    internal sealed record CatalogEntryRow(ProviderCatalogEntry Entry, string DisplayName, bool IsActive, string StatusText, ArcStatus StatusTone);

    private readonly IPluginContext _context;
    private readonly AiSettingsStore _store;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly HashSet<string> _keyed = [with(StringComparer.Ordinal)];
    private ConfirmOverlay? _confirm;
    internal ConfirmOverlay? Confirmation => _confirm;
    private string? _expectedProvider;
    private Task<string?> _originalKey = Task.FromResult<string?>(null);
    private int _statusRun;
    private IDisposable? _themeSub;

    private readonly ArcScopedState<string> _openCatalogId = new(ProviderCatalog.All[0].Id);
    private readonly ArcScopedState<string?> _focusedProviderId = new(null);
    private readonly ArcScopedState<string> _name = new("");
    private readonly ArcScopedState<string> _baseUrl = new("");
    private readonly ArcScopedState<int> _protocolIndex = new(0);
    private readonly ArcScopedState<string> _apiKey = new("");
    private readonly ArcScopedState<string> _progress = new("");
    private readonly ArcScopedState<bool> _saving = new(false);
    private readonly ArcScopedState<int> _statusVersion = new(0);
    private bool Creating => _focusedProviderId.Value is null;
    private bool _keyEdited;
    private (string Name, string Url, int Protocol) _baseline;

    internal event Action? BackRequested;
    internal event Action? Created;

    /// <summary>供应商增删改完了(参数是它的 id);设置页据此重建左栏并选中。</summary>
    public event Action<string>? ProviderChanged;

    public ProviderSetupView(IPluginContext context, AiSettingsStore store, AiSettings settings, Loc loc,
        string? focusCatalogId = null, string? focusProviderId = null)
    {
        _context = context;
        _store = store;
        _settings = settings;
        _loc = loc;
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);

        if (focusCatalogId is not null)
        {
            FocusEntry(focusCatalogId, focusProviderId);
        }
        else
        {
            StartNewProvider();
        }
        _ = RefreshStatusAsync();
    }

    public string EndpointsTitle => _loc["SetupEndpoints"];
    public static string EndpointCountText => ProviderCatalog.All.Count.ToString("00", CultureInfo.InvariantCulture);
    public string BackLabel => _loc["ModelSettings"];
    public string NoticeTitle => _loc["NoticeTitle"];
    public string NoticeBody => _loc["SetupApiKeyOnlyNotice"];
    public string ConnectionSectionTitle => _loc["WorkspaceConnection"];
    public string NameLabel => _loc["Name"];
    public string BaseUrlLabel => _loc["BaseUrl"];
    public string ProtocolLabel => _loc["Protocol"];
    public string ApiKeyLabel => _loc["ApiKey"];
    public string ApiKeyPlaceholder => _loc["ApiKey"];
    public string PrimaryActionLabel => Creating ? _loc["SetupAdd"] : _loc["Save"];
    public string AddAnotherLabel => _loc["SetupAddAnotherAccount"];
    public bool CanAddAnother => !Creating;
    public bool IsSaving => _saving.Value;

    public string ActiveDisplayName => EndpointName(CurrentEntry);
    public string NameValue => _name.Value;
    public string BaseUrlValue => _baseUrl.Value;
    public int ProtocolIndex => _protocolIndex.Value;
    public string ApiKeyValue => _apiKey.Value;
    public string ProgressText => _progress.Value;

    private ProviderCatalogEntry CurrentEntry
        => ProviderCatalog.Find(_openCatalogId.Value) ?? ProviderCatalog.All[0];

    internal IReadOnlyList<CatalogEntryRow> CatalogRows
    {
        get
        {
            _ = _statusVersion.Value;
            string openId = _openCatalogId.Value;
            var rows = new CatalogEntryRow[ProviderCatalog.All.Count];
            for (int i = 0; i < ProviderCatalog.All.Count; i++)
            {
                ProviderCatalogEntry entry = ProviderCatalog.All[i];
                bool configured = _settings.Providers.Any(p => p.CatalogId == entry.Id);
                bool hasKey = _settings.Providers.Any(p => p.CatalogId == entry.Id && _keyed.Contains(p.Id));
                string statusText = configured
                    ? (hasKey ? _loc["StatusReady"] : _loc["StatusNeedsKey"])
                    : _loc["StatusNotAdded"];
                ArcStatus tone = configured ? (hasKey ? ArcStatus.Success : ArcStatus.Warning) : ArcStatus.Default;
                rows[i] = new CatalogEntryRow(entry, EndpointName(entry), entry.Id == openId, statusText, tone);
            }
            return rows;
        }
    }

    internal string L(string key) => _loc[key];
    internal bool ShowBack => BackRequested is not null;
    internal string Intro => _loc.F("SetupEndpointIntro", ActiveDisplayName);
    internal string PreviewStatus => _loc[string.IsNullOrWhiteSpace(BaseUrlValue) ? "SetupPreviewExample" : "SetupPreviewLocal"];
    internal (string? Route, string Header) Preview
    {
        get
        {
            var protocol = (ChatProtocol)ProtocolIndex;
            string url = string.IsNullOrWhiteSpace(BaseUrlValue)
                ? protocol == ChatProtocol.AnthropicMessages ? "https://api.example.com" : "https://api.example.com/v1"
                : BaseUrlValue.Trim();
            _ = _statusVersion.Value;
            bool saved = _focusedProviderId.Value is { } id && _keyed.Contains(id)
                && AiSettingsStore.SameOrigin(_baseline.Url, url);
            return LocalRequestPreview.Format(url, protocol, saved || !string.IsNullOrWhiteSpace(ApiKeyValue));
        }
    }

    public void CancelPendingLogin()
    {
        _statusRun++;
        _confirm?.Dismiss();
    }

    public void StartNewProvider()
    {
        _focusedProviderId.Value = null;
        _expectedProvider = null;
        _originalKey = Task.FromResult<string?>(null);
        LoadCatalogDefaults(CurrentEntry);
    }

    public void FocusEntry(string? catalogId, string? providerId = null)
    {
        if (_saving.Peek() || ProviderCatalog.Find(catalogId) is not { } entry) return;
        AiProvider? existing = providerId is not null
            ? _settings.Providers.FirstOrDefault(p => p.Id == providerId && p.CatalogId == catalogId)
            : _settings.Providers.LastOrDefault(p => p.CatalogId == catalogId);
        if (existing is null && !entry.UserDefinedEndpoint) return;
        _openCatalogId.Value = entry.Id;
        if (existing is null)
        {
            StartNewProvider();
            return;
        }
        _focusedProviderId.Value = existing.Id;
        _expectedProvider = JsonSerializer.Serialize(existing);
        _originalKey = _store.GetApiKeyAsync(existing.Id);
        _name.Value = existing.Name;
        _baseUrl.Value = existing.BaseUrl;
        _protocolIndex.Value = (int)existing.DefaultProtocol;
        _apiKey.Value = "";
        _progress.Value = "";
        _keyEdited = false;
        _baseline = (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek());
    }

    internal static void UseWorkspaceLayout() { }

    internal bool HasUnsavedInput => _keyEdited || (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek()) != _baseline;

    internal async Task<bool> CanLeaveAsync()
    {
        if (IsSaving || _confirm?.IsOpen == true) return false;
        if (!HasUnsavedInput) return true;
        return _confirm is not null && await _confirm.AskAsync(L("SetupLeaveTitle"), L("SetupLeaveBody"), L("SetupLeaveAction"), L("Cancel"));
    }

    internal string PreviewRoute => Preview.Route is { } route ? $"POST  {route}" : L("SetupPreviewUnavailable");
    private void HandleAddAnother() => _ = ChangeCatalogAsync(null);
    public void SelectCatalog(string catalogId) => _ = ChangeCatalogAsync(catalogId);

    private async Task ChangeCatalogAsync(string? catalogId)
    {
        if (catalogId == _openCatalogId.Peek() || !await CanLeaveAsync()) return;
        if (catalogId is null) StartNewProvider();
        else if (ProviderCatalog.All.Any(entry => entry.Id == catalogId))
        {
            if (Creating)
            {
                _openCatalogId.Value = catalogId;
                StartNewProvider();
            }
            else FocusEntry(catalogId);
        }
    }

    public async Task SaveAsync()
    {
        if (IsSaving) return;
        string url = BaseUrlValue.Trim();
        if (!LocalRequestPreview.ValidEndpoint(url))
        {
            _progress.Value = L("SetupNeedsBaseUrl");
            return;
        }
        _saving.Value = true;
        try
        {
            ProviderCatalogEntry entry = CurrentEntry;
            string? expected = _expectedProvider;
            bool created = expected is null;
            if (created && !entry.UserDefinedEndpoint) return;
            AiProvider draft = expected is null ? entry.CreateProvider() : JsonSerializer.Deserialize<AiProvider>(expected)!;
            if (created) draft.Models.Clear();
            draft.Name = string.IsNullOrWhiteSpace(NameValue) ? EndpointName(entry) : NameValue.Trim();
            draft.BaseUrl = url;
            draft.DefaultProtocol = (ChatProtocol)ProtocolIndex;
            string? key = !string.IsNullOrWhiteSpace(ApiKeyValue) ? ApiKeyValue.Trim() : null;
            string? message;
            AiProvider provider;
            if (expected is null)
            {
                await _store.CreateProviderAsync(_settings, draft, key, _context.Shutdown);
                provider = draft;
                message = L("SetupAdded");
            }
            else
            {
                provider = _settings.Providers.FirstOrDefault(p => p.Id == draft.Id) ?? throw new AiSettingsStore.ApiKeySlotChangedException();
                string? original = await _originalKey;
                message = await SettingsCommit.SaveAsync(_confirm, _loc, provider, null, key is not null,
                    confirmation => _store.SaveProviderApiKeyFormAsync(_settings, provider, draft, expected,
                        key, provider.Id, original, confirmation, _context.Shutdown));
                if (message is null)
                {
                    _progress.Value = L("SetupResetCancelled");
                    return;
                }
            }
            _focusedProviderId.Value = provider.Id;
            _expectedProvider = JsonSerializer.Serialize(provider);
            _originalKey = _store.GetApiKeyAsync(provider.Id);
            _apiKey.Value = "";
            _keyEdited = false;
            _name.Value = provider.Name;
            _baseUrl.Value = provider.BaseUrl;
            _baseline = (provider.Name, provider.BaseUrl, (int)provider.DefaultProtocol);
            _progress.Value = message;
            await RefreshStatusAsync();
            ProviderChanged?.Invoke(provider.Id);
            if (created) Created?.Invoke();
        }
        catch (AiSettingsStore.ApiKeySlotChangedException) { _progress.Value = L("SetupConfigChanged"); }
        catch (ArgumentException) { _progress.Value = L("SetupUniqueApiKey"); }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving provider failed: {ex.Message}");
            _progress.Value = _loc.F("SetupFailed", ex.Message);
        }
        finally { _saving.Value = false; }
    }

    public async Task RefreshStatusAsync()
    {
        int run = ++_statusRun;
        var keyed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (AiProvider provider in _settings.Providers.ToArray())
            {
                foreach (string id in _store.ProviderApiKeyIds(provider).ToArray())
                {
                    string? key = await _store.GetApiKeyAsync(id);
                    if (run != _statusRun) return;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    keyed.Add(provider.Id);
                    break;
                }
            }
            _keyed.Clear();
            _keyed.UnionWith(keyed);
            _statusVersion.Value = _statusVersion.Peek() + 1;
        }
        catch (Exception ex) { _context.Log.Warn($"Reading provider status failed: {ex.Message}"); }
    }

    internal static void MergeCatalogue(AiProvider target, AiProvider before, AiProvider catalogue,
        AiProvider? baseline, List<string>? changedModels)
    {
        if (!target.AvailableModels.SequenceEqual(catalogue.AvailableModels)
            && target.AvailableModels.SequenceEqual(before.AvailableModels))
        {
            target.AvailableModels = [.. catalogue.AvailableModels];
            if (baseline is not null && baseline.AvailableModels.SequenceEqual(before.AvailableModels))
                baseline.AvailableModels = [.. catalogue.AvailableModels];
        }
        if (target.ModelsExpanded != catalogue.ModelsExpanded && target.ModelsExpanded == before.ModelsExpanded)
        {
            target.ModelsExpanded = catalogue.ModelsExpanded;
            if (baseline is not null && baseline.ModelsExpanded == before.ModelsExpanded)
                baseline.ModelsExpanded = catalogue.ModelsExpanded;
        }
        foreach (AiModelConfig original in before.Models)
        {
            if (catalogue.Models.Any(model => model.Id == original.Id)) continue;
            AiModelConfig? current = target.Models.Find(model => model.Id == original.Id);
            string originalJson = JsonSerializer.Serialize(original);
            if (current is null || JsonSerializer.Serialize(current) != originalJson) continue;
            target.Models.Remove(current);
            changedModels?.Add(current.Id);
            AiModelConfig? opened = baseline?.Models.Find(model => model.Id == original.Id);
            if (opened is not null && JsonSerializer.Serialize(opened) == originalJson) baseline!.Models.Remove(opened);
        }
        foreach (AiModelConfig pulled in catalogue.Models)
        {
            AiModelConfig? original = before.Models.Find(model => model.Id == pulled.Id);
            AiModelConfig? current = target.Models.Find(model => model.Id == pulled.Id);
            AiModelConfig? opened = baseline?.Models.Find(model => model.Id == pulled.Id);
            if (original is null)
            {
                if (current is null && !target.Models.Any(model => string.Equals(model.Model, pulled.Model, StringComparison.OrdinalIgnoreCase)))
                {
                    string json = JsonSerializer.Serialize(pulled);
                    target.Models.Add(JsonSerializer.Deserialize<AiModelConfig>(json)!);
                    if (baseline is not null && opened is null
                        && !baseline.Models.Any(model => string.Equals(model.Model, pulled.Model, StringComparison.OrdinalIgnoreCase)))
                    {
                        baseline.Models.Add(JsonSerializer.Deserialize<AiModelConfig>(json)!);
                    }
                }
                continue;
            }
            if (current is null || current.Model != original.Model) continue;
            string model = current.Model;
            int? openedInput = opened?.MaxInputTokens;
            int input = current.MaxInputTokens, output = current.MaxTokens;
            bool? reasoning = current.SupportsReasoning;
            double priceIn = current.InputPricePerMillion, priceOut = current.OutputPricePerMillion,
                priceCached = current.CachedInputPricePerMillion;
            if (pulled.Model != original.Model)
            {
                current.Model = pulled.Model;
                if (opened is not null && opened.Model == original.Model) opened.Model = pulled.Model;
            }
            if (!current.ContextWindowIsManual && pulled.MaxInputTokens != original.MaxInputTokens
                && current.MaxInputTokens == original.MaxInputTokens)
            {
                current.MaxInputTokens = pulled.MaxInputTokens;
                if (opened is not null && opened.MaxInputTokens == original.MaxInputTokens) opened.MaxInputTokens = pulled.MaxInputTokens;
            }
            if (pulled.MaxTokens != original.MaxTokens && current.MaxTokens == original.MaxTokens)
            {
                current.MaxTokens = pulled.MaxTokens;
                if (opened is not null && opened.MaxTokens == original.MaxTokens) opened.MaxTokens = pulled.MaxTokens;
            }
            if (pulled.InputPricePerMillion != original.InputPricePerMillion && current.InputPricePerMillion == original.InputPricePerMillion)
            {
                current.InputPricePerMillion = pulled.InputPricePerMillion;
                if (opened is not null && opened.InputPricePerMillion == original.InputPricePerMillion) opened.InputPricePerMillion = pulled.InputPricePerMillion;
            }
            if (pulled.OutputPricePerMillion != original.OutputPricePerMillion && current.OutputPricePerMillion == original.OutputPricePerMillion)
            {
                current.OutputPricePerMillion = pulled.OutputPricePerMillion;
                if (opened is not null && opened.OutputPricePerMillion == original.OutputPricePerMillion) opened.OutputPricePerMillion = pulled.OutputPricePerMillion;
            }
            if (pulled.CachedInputPricePerMillion != original.CachedInputPricePerMillion && current.CachedInputPricePerMillion == original.CachedInputPricePerMillion)
            {
                current.CachedInputPricePerMillion = pulled.CachedInputPricePerMillion;
                if (opened is not null && opened.CachedInputPricePerMillion == original.CachedInputPricePerMillion)
                    opened.CachedInputPricePerMillion = pulled.CachedInputPricePerMillion;
            }
            if (pulled.SupportsReasoning != original.SupportsReasoning && current.SupportsReasoning == original.SupportsReasoning)
            {
                current.SupportsReasoning = pulled.SupportsReasoning;
                if (opened is not null && opened.SupportsReasoning == original.SupportsReasoning)
                    opened.SupportsReasoning = pulled.SupportsReasoning;
            }
            if (!current.ContextWindowIsManual && input == original.MaxInputTokens
                && current.DefaultContextWindow == original.DefaultContextWindow)
            {
                current.DefaultContextWindow = pulled.DefaultContextWindow;
                if (opened is not null && openedInput == original.MaxInputTokens
                    && opened.DefaultContextWindow == original.DefaultContextWindow)
                {
                    opened.DefaultContextWindow = pulled.DefaultContextWindow;
                }
            }
            if (original.LastFetchedSpec is { } previous && pulled.LastFetchedSpec is { } fetched
                && current.LastFetchedSpec == previous)
            {
                current.LastFetchedSpec = fetched with
                {
                    ContextTokens = input == original.MaxInputTokens ? fetched.ContextTokens : previous.ContextTokens,
                    OutputTokens = output == original.MaxTokens ? fetched.OutputTokens : previous.OutputTokens,
                    InputPrice = priceIn == original.InputPricePerMillion ? fetched.InputPrice : previous.InputPrice,
                    OutputPrice = priceOut == original.OutputPricePerMillion ? fetched.OutputPrice : previous.OutputPrice,
                    CachedInputPrice = priceCached == original.CachedInputPricePerMillion ? fetched.CachedInputPrice : previous.CachedInputPrice,
                    Reasoning = reasoning == original.SupportsReasoning ? fetched.Reasoning : previous.Reasoning
                };
                if (opened?.LastFetchedSpec == previous) opened.LastFetchedSpec = current.LastFetchedSpec;
            }
            if (current.Model != model || current.MaxInputTokens != input || current.MaxTokens != output
                || current.SupportsReasoning != reasoning)
            {
                changedModels?.Add(current.Id);
            }
        }
    }

    private void LoadCatalogDefaults(ProviderCatalogEntry entry)
    {
        AiProvider template = entry.CreateProvider();
        _openCatalogId.Value = entry.Id;
        _name.Value = EndpointName(entry);
        _baseUrl.Value = template.BaseUrl;
        _protocolIndex.Value = (int)template.DefaultProtocol;
        _apiKey.Value = "";
        _keyEdited = false;
        _progress.Value = "";
        _baseline = (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek());
    }

    private string EndpointName(ProviderCatalogEntry entry) => entry.Id switch
    {
        "custom-openai" => _loc["SetupOpenAiCompatible"],
        "custom-anthropic" => _loc["SetupAnthropicCompatible"],
        _ => entry.Name
    };

    private void OnNameChanged(string v) => _name.Value = v;
    internal void OnBaseUrlChanged(string v) => _baseUrl.Value = v;
    internal void SelectProtocol(int idx) => _protocolIndex.Value = idx;
    internal void OnApiKeyChanged(string v) { _keyEdited = true; _apiKey.Value = v; }
    private void HandleSave() => _ = SaveAsync();
    private void HandleBack() => _ = BackAsync();
    private async Task BackAsync()
    {
        if (!await CanLeaveAsync()) return;
        CancelPendingLogin();
        BackRequested?.Invoke();
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _openCatalogId.Attach(ref disposables);
        _focusedProviderId.Attach(ref disposables);
        _name.Attach(ref disposables);
        _baseUrl.Attach(ref disposables);
        _protocolIndex.Attach(ref disposables);
        _apiKey.Attach(ref disposables);
        _progress.Attach(ref disposables);
        _saving.Attach(ref disposables);
        _statusVersion.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void OnUnmounting()
    {
        CancelPendingLogin();
        base.OnUnmounting();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelPendingLogin();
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
