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
    private CancellationTokenSource? _keyDraftCancellation;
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
    private bool _creatingProvider = true;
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
    public string PrimaryActionLabel => _creatingProvider ? _loc["SetupAdd"] : _loc["Save"];
    public string AddAnotherLabel => _loc["SetupAdd"];
    public bool CanAddAnother => !_creatingProvider;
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
                    ? (hasKey ? _loc["StatusConfigured"] : _loc["StatusNeedsKey"])
                    : _loc["StatusNotAdded"];
                ArcStatus tone = configured ? (hasKey ? ArcStatus.Success : ArcStatus.Warning) : ArcStatus.Default;
                rows[i] = new CatalogEntryRow(entry, EndpointName(entry), entry.Id == openId, statusText, tone);
            }
            return rows;
        }
    }

    public void CancelPendingLogin()
    {
        _keyDraftCancellation?.Cancel();
        _keyDraftCancellation?.Dispose();
        _keyDraftCancellation = null;
    }

    public void StartNewProvider()
    {
        _creatingProvider = true;
        _focusedProviderId.Value = null;
        LoadCatalogDefaults(ProviderCatalog.All[0]);
    }

    public void FocusEntry(string? catalogId, string? providerId = null)
    {
        if (catalogId is null || ProviderCatalog.Find(catalogId) is not { } entry)
        {
            return;
        }
        AiProvider? existing = providerId is not null
            ? _settings.Providers.FirstOrDefault(p => p.Id == providerId && p.CatalogId == catalogId)
            : _settings.Providers.LastOrDefault(p => p.CatalogId == catalogId);

        _openCatalogId.Value = entry.Id;
        if (existing is not null)
        {
            _creatingProvider = false;
            _focusedProviderId.Value = existing.Id;
            _name.Value = existing.Name;
            _baseUrl.Value = existing.BaseUrl;
            _protocolIndex.Value = (int)existing.DefaultProtocol;
            _apiKey.Value = "";
            _keyEdited = false;
            _baseline = (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek());
            _ = PrefillKeyAsync(existing.Id);
        }
        else
        {
            _creatingProvider = true;
            _focusedProviderId.Value = null;
            LoadCatalogDefaults(entry);
        }
    }

    internal static void UseWorkspaceLayout() { }

    internal bool HasUnsavedInput => _keyEdited || (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek()) != _baseline;

    internal Task<bool> CanLeaveAsync() => Task.FromResult(!_saving.Peek());

    public void SelectCatalog(string catalogId)
    {
        if (ProviderCatalog.Find(catalogId) is not { } entry) return;
        _openCatalogId.Value = entry.Id;
        if (_creatingProvider)
        {
            LoadCatalogDefaults(entry);
        }
        else
        {
            FocusEntry(catalogId);
        }
    }

    public async Task SaveAsync()
    {
        if (_saving.Peek()) return;
        _saving.Value = true;
        try
        {
            ProviderCatalogEntry entry = CurrentEntry;
            AiProvider provider;
            bool created = _creatingProvider || _focusedProviderId.Peek() is null;
            if (created)
            {
                provider = entry.CreateProvider();
                provider.Models.Clear();
                provider.Name = string.IsNullOrWhiteSpace(_name.Peek()) ? entry.Name : _name.Peek().Trim();
                provider.BaseUrl = _baseUrl.Peek().Trim();
                provider.DefaultProtocol = (ChatProtocol)Math.Clamp(_protocolIndex.Peek(), 0, 3);
                _settings.Providers.Add(provider);
                _focusedProviderId.Value = provider.Id;
                _creatingProvider = false;
            }
            else
            {
                provider = _settings.Providers.First(p => p.Id == _focusedProviderId.Peek());
                provider.Name = string.IsNullOrWhiteSpace(_name.Peek()) ? entry.Name : _name.Peek().Trim();
                provider.BaseUrl = _baseUrl.Peek().Trim();
                provider.DefaultProtocol = (ChatProtocol)Math.Clamp(_protocolIndex.Peek(), 0, 3);
            }

            string key = _apiKey.Peek().Trim();
            if (_keyEdited && key.Length > 0)
            {
                await _store.SetApiKeyAsync(provider.Id, key);
            }
            await _store.SaveAsync(_settings);
            _keyEdited = false;
            _baseline = (_name.Peek(), _baseUrl.Peek(), _protocolIndex.Peek());
            UiThreadDispatcher.RunOnUi(() => _progress.Value = created ? _loc["SetupAdded"] : _loc["Saved"]);
            await RefreshStatusAsync();
            UiThreadDispatcher.RunOnUi(() =>
            {
                ProviderChanged?.Invoke(provider.Id);
                if (created) Created?.Invoke();
            });
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving provider failed: {ex.Message}");
            UiThreadDispatcher.RunOnUi(() => _progress.Value = $"{_loc["Error"]}: {ex.Message}");
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() => _saving.Value = false);
        }
    }

    public async Task RefreshStatusAsync()
    {
        var keyed = new HashSet<string>(StringComparer.Ordinal);
        foreach (AiProvider provider in _settings.Providers)
        {
            string? key = await _store.GetApiKeyAsync(provider.Id);
            if (!string.IsNullOrWhiteSpace(key))
            {
                keyed.Add(provider.Id);
            }
        }
        UiThreadDispatcher.RunOnUi(() =>
        {
            _keyed.Clear();
            foreach (string id in keyed) _keyed.Add(id);
            _statusVersion.Value = _statusVersion.Peek() + 1;
        });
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

    private async Task PrefillKeyAsync(string providerId)
    {
        try
        {
            string? key = await _store.GetApiKeyAsync(providerId);
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_focusedProviderId.Peek() == providerId && !_keyEdited && !string.IsNullOrEmpty(key))
                {
                    _apiKey.Value = key;
                }
            });
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Reading stored key failed: {ex.Message}");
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
    private void OnBaseUrlChanged(string v) => _baseUrl.Value = v;
    private void SelectProtocol(int idx) => _protocolIndex.Value = idx;
    private void OnApiKeyChanged(string v) { _keyEdited = true; _apiKey.Value = v; }
    private void HandleSave() => _ = SaveAsync();
    private void HandleBack()
    {
        CancelPendingLogin();
        BackRequested?.Invoke();
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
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
