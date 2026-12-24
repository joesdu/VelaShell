using System.Globalization;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

internal sealed record WorkspaceModelRow(AiModelConfig Model, string DisplayName, string Label, bool CanReorder, string DeleteLabel)
{
    public string InputLimit => Model.MaxInputTokens > 0 ? Model.MaxInputTokens.ToString("N0") : "—";
}

/// <summary>左栏一行:供应商行(<see cref="Model" /> 为 null)或其下的模型行。</summary>
public sealed class ProviderNavItem(
    AiProvider provider, AiModelConfig? model, string text,
    int modelCount = 0, bool expanded = false, string toggleTip = "")
{
    public AiProvider Provider { get; } = provider;
    public AiModelConfig? Model { get; } = model;
    public string Key => Model is null ? "provider:" + Provider.Id : "model:" + Model.Id;
    public string Text { get; } = text;
    public string Mark => StringInfo.GetNextTextElement(Text);
    public string ProtocolCaption { get; set; } = "";
    public bool HasTestResult { get; set; }
    public bool TestPassed { get; set; }
    public ArcIconName Icon { get; set; } = model is null ? ArcIconName.Cloud : ArcIconName.Cpu;
    public bool IsProvider => Model is null;
    public int ModelCount { get; } = modelCount;
    public bool Expanded { get; } = expanded;
    public bool CanCollapse => IsProvider && ModelCount > 0;
    public string CountText => ModelCount.ToString(CultureInfo.InvariantCulture);
    public string ToggleTip { get; } = toggleTip;
    public bool IsSelected { get; set; }
}

/// <summary>
/// Provider and model settings workspace built with <see cref="ArcProviderKeys"/>, <see cref="ArcModelCard"/>,
/// <see cref="ArcCard"/>, <see cref="ArcInput"/>, <see cref="ArcSwitch"/>, and <see cref="ArcAlert"/>.
/// </summary>
public partial class SettingsView
{
    internal sealed record ModelCardRow(string Id, string DisplayName, string ModelId, string ContextLabel, string CostLabel, bool IsActive);

    private readonly IPluginContext _context;
    private readonly AiSettingsStore _store;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly Action _onProvidersChanged;
    private readonly ProviderHealth? _health;
    private readonly ModelsDevCatalog _models;
    private readonly HttpClient? _catalogueHttp;
    private readonly Dictionary<string, (bool Ok, DateTime At)> _testResults = [with(StringComparer.Ordinal)];
    private IDisposable? _themeSub;

    private readonly ArcScopedState<string?> _selectedKey = new(null);
    private readonly ArcScopedState<int> _revision = new(0);
    private readonly ArcScopedState<string> _providerName = new("");
    private readonly ArcScopedState<string> _providerUrl = new("");
    private readonly ArcScopedState<int> _providerProtocol = new(0);
    private readonly ArcScopedState<bool> _customStore = new(false);
    private readonly ArcScopedState<string> _providerKeyDraft = new("");
    private readonly ArcScopedState<bool> _balanceKeys = new(false);
    private readonly ArcScopedState<string> _modelName = new("");
    private readonly ArcScopedState<string> _modelId = new("");
    private readonly ArcScopedState<string> _maxInput = new("");
    private readonly ArcScopedState<string> _maxOutput = new("");
    private readonly ArcScopedState<bool> _promptCache = new(true);
    private readonly ArcScopedState<bool> _modelOverride = new(false);
    private readonly ArcScopedState<string> _modelBaseUrl = new("");
    private readonly ArcScopedState<bool> _modelOwnKey = new(false);
    private readonly ArcScopedState<string> _modelApiKey = new("");
    private readonly ArcScopedState<string> _priceIn = new("");
    private readonly ArcScopedState<string> _priceOut = new("");
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<bool> _testing = new(false);
    private readonly ArcScopedState<bool> _pulling = new(false);

    public event Action<string?>? ProviderCatalogRequested;
    public event Action? ModelsChanged;

    public SettingsView(IPluginContext context, AiSettingsStore store, AiSettings settings, Loc loc,
        Action onProvidersChanged, ProviderHealth? health = null, HttpClient? catalogueHttp = null)
    {
        _context = context;
        _store = store;
        _settings = settings;
        _loc = loc;
        _onProvidersChanged = onProvidersChanged;
        _health = health;
        _catalogueHttp = catalogueHttp;
        _models = new ModelsDevCatalog(context);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);

        if (_settings.Providers.Count > 0)
        {
            SelectNav("provider:" + _settings.Providers[0].Id);
        }
    }

    public AiProvider? SelectedProvider
    {
        get
        {
            string? key = _selectedKey.Value;
            if (string.IsNullOrEmpty(key)) return null;
            if (key.StartsWith("provider:", StringComparison.Ordinal))
            {
                string id = key["provider:".Length..];
                return _settings.Providers.FirstOrDefault(p => p.Id == id);
            }
            if (key.StartsWith("model:", StringComparison.Ordinal))
            {
                string id = key["model:".Length..];
                return _settings.Providers.FirstOrDefault(p => p.Models.Any(m => m.Id == id));
            }
            return null;
        }
    }

    public AiModelConfig? SelectedModel
    {
        get
        {
            string? key = _selectedKey.Value;
            if (string.IsNullOrEmpty(key) || !key.StartsWith("model:", StringComparison.Ordinal)) return null;
            string id = key["model:".Length..];
            return SelectedProvider?.Models.FirstOrDefault(m => m.Id == id);
        }
    }

    public bool HasSelection => SelectedProvider is not null;
    public bool IsEditingProvider => SelectedProvider is not null && SelectedModel is null;
    public string SidebarTitle => _loc["SecProvider"];
    public string AddProviderLabel => _loc["Add"];
    public string NoProvidersText => _loc["NoProvider"];
    public string ProviderTitle => SelectedProvider?.Name ?? "";
    public string ModelTitle => SelectedModel is { } m ? (string.IsNullOrWhiteSpace(m.Name) ? m.Model : m.Name) : "";
    public string AddModelLabel => _loc["AddModel"];
    public string PullModelsLabel => _loc["PullModels"];
    public string DeleteLabel => _loc["Delete"];
    public string NoticeTitle => _loc["NoticeTitle"];
    public string NoticeBody => _loc["SetupApiKeyOnlyNotice"];
    public string ConnectionSectionTitle => _loc["WorkspaceConnection"];
    public string ModelSectionTitle => _loc["SecModel"];
    public string NameLabel => _loc["Name"];
    public string BaseUrlLabel => _loc["BaseUrl"];
    public string ProtocolLabel => _loc["Protocol"];
    public string CustomStoreLabel => _loc["ProviderResponsesStore"];
    public string ApiKeyLabel => _loc["ApiKey"];
    public string AddKeyLabel => _loc["Add"];
    public string AddKeyCardTitle => _loc["ApiKey"];
    public string BalanceKeysLabel => _loc["BalanceApiKeys"];
    public string ModelIdLabel => _loc["Model"];
    public string MaxInputLabel => _loc["MaxInputTokens"];
    public string MaxOutputLabel => _loc["MaxTokens"];
    public string PromptCacheLabel => _loc["PromptCaching"];
    public string ModelOverrideLabel => _loc["ModelOverrideConnection"];
    public string OwnKeyLabel => _loc["ModelOwnApiKey"];
    public string PriceInLabel => _loc["InputPricePerMillion"];
    public string PriceOutLabel => _loc["OutputPricePerMillion"];
    public string SaveLabel => _loc["Save"];
    public string TestLabel => _loc["Test"];
    public string CrossOriginFillLabel => _loc["CrossOriginUsePrimaryKey"];
    public string CrossOriginHintText => _loc["CrossOriginKeyHint"];

    public bool ShowCustomStoreSwitch => SelectedProvider is { } p && EndpointQuirks.HasCustomStoreSwitch(p);
    public bool CustomStoreValue => _customStore.Value;
    public string ProviderNameValue => _providerName.Value;
    public string ProviderUrlValue => _providerUrl.Value;
    public int ProviderProtocolIndex => _providerProtocol.Value;
    public string ProviderApiKeyDraft => _providerKeyDraft.Value;
    public bool BalanceKeysValue => _balanceKeys.Value;
    public string ModelNameValue => _modelName.Value;
    public string ModelIdValue => _modelId.Value;
    public string MaxInputTokensValue => _maxInput.Value;
    public string MaxTokensValue => _maxOutput.Value;
    public bool PromptCacheValue => _promptCache.Value;
    public bool ModelOverrideValue => _modelOverride.Value;
    public string ModelBaseUrlValue => _modelBaseUrl.Value;
    public bool ModelOwnKeyValue => _modelOwnKey.Value;
    public string ModelApiKeyValue => _modelApiKey.Value;
    public string PriceInValue => _priceIn.Value;
    public string PriceOutValue => _priceOut.Value;
    public string StatusText => _status.Value;
    public bool IsTesting => _testing.Value;
    public bool IsPulling => _pulling.Value;

    public string CrossOriginModelsWarning
    {
        get
        {
            if (SelectedProvider is not { } p) return "";
            List<string> cross = [.. p.Models.Where(m => !m.HasOwnApiKey && IsCrossOrigin(p.BaseUrl, m.BaseUrlOverride))
                .Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Model : m.Name)];
            return cross.Count == 0 ? "" : _loc.F("CrossOriginModelsNoKey", string.Join(", ", cross));
        }
    }

    public bool ShowCrossOriginKeyWarning
        => SelectedProvider is { } p && _modelOverride.Value && !_modelOwnKey.Value
           && IsCrossOrigin(p.BaseUrl, _modelBaseUrl.Value);

    internal IReadOnlyList<ProviderNavItem> NavItems
    {
        get
        {
            _ = _revision.Value;
            string? selected = _selectedKey.Value;
            var items = new List<ProviderNavItem>();
            foreach (AiProvider provider in _settings.Providers)
            {
                bool hasResult = _testResults.TryGetValue(provider.Id, out (bool Ok, DateTime At) pr);
                var pItem = new ProviderNavItem(provider, null, provider.Name, provider.Models.Count, expanded: true)
                {
                    HasTestResult = hasResult,
                    TestPassed = pr.Ok,
                    IsSelected = selected == "provider:" + provider.Id
                };
                items.Add(pItem);
                foreach (AiModelConfig model in provider.Models)
                {
                    bool mResult = _testResults.TryGetValue(model.Id, out (bool Ok, DateTime At) mr);
                    string label = string.IsNullOrWhiteSpace(model.Name) ? model.Model : model.Name;
                    items.Add(new ProviderNavItem(provider, model, label)
                    {
                        HasTestResult = mResult,
                        TestPassed = mr.Ok,
                        IsSelected = selected == "model:" + model.Id
                    });
                }
            }
            return items;
        }
    }

    internal IReadOnlyList<ArcProviderKeyItem> ProviderKeyItems
    {
        get
        {
            _ = _revision.Value;
            if (SelectedProvider is not { } p) return [];
            var list = new List<ArcProviderKeyItem>();
            string[] ids = [p.Id, .. p.AdditionalApiKeyIds];
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i];
                bool active = string.Equals(p.ActiveApiKeyId ?? p.Id, id, StringComparison.Ordinal);
                list.Add(new ArcProviderKeyItem(
                    id,
                    p.Name,
                    $"Key #{i + 1}",
                    "sk-",
                    id.Length >= 4 ? id[^4..] : id,
                    "sk-••••••••",
                    Active: active));
            }
            return list;
        }
    }

    internal IReadOnlyList<ModelCardRow> ModelCardRows
    {
        get
        {
            _ = _revision.Value;
            if (SelectedProvider is not { } p) return [];
            var rows = new List<ModelCardRow>(p.Models.Count);
            foreach (AiModelConfig m in p.Models)
            {
                string name = string.IsNullOrWhiteSpace(m.Name) ? m.Model : m.Name;
                string ctx = m.MaxInputTokens > 0 ? ChatFormatting.Compact(m.MaxInputTokens) : "—";
                string cost = m.InputPricePerMillion > 0 || m.OutputPricePerMillion > 0
                    ? $"${m.InputPricePerMillion:0.##}/${m.OutputPricePerMillion:0.##}"
                    : "";
                rows.Add(new ModelCardRow(m.Id, name, m.Model, ctx, cost, m.Id == _settings.ActiveModelId));
            }
            return rows;
        }
    }

    public void ApplyLoc() => _revision.Value = _revision.Peek() + 1;

    public void ReloadFromCatalog(string providerId)
    {
        SelectNav("provider:" + providerId);
        _revision.Value = _revision.Peek() + 1;
        ModelsChanged?.Invoke();
    }

    public void RefreshCatalogModels()
    {
        _revision.Value = _revision.Peek() + 1;
    }

    public void SelectNav(string key)
    {
        _selectedKey.Value = key;
        LoadSelectedIntoForm();
        _revision.Value = _revision.Peek() + 1;
    }

    public void AddModelToSelectedProvider()
    {
        if (SelectedProvider is not { } p) return;
        var model = new AiModelConfig { Model = "gpt-4o-mini", Name = "New Model" };
        p.Models.Add(model);
        if (string.IsNullOrEmpty(_settings.ActiveModelId)) _settings.ActiveModelId = model.Id;
        SelectNav("model:" + model.Id);
        _ = PersistAndNotifyAsync();
    }

    public void DeleteSelected()
    {
        if (SelectedModel is { } model && SelectedProvider is { } parent)
        {
            parent.Models.Remove(model);
            if (_settings.ActiveModelId == model.Id)
            {
                _settings.ActiveModelId = _settings.ResolveModels().FirstOrDefault()?.Id ?? "";
            }
            SelectNav("provider:" + parent.Id);
            _ = PersistAndNotifyAsync();
            return;
        }
        if (SelectedProvider is { } provider)
        {
            _settings.Providers.Remove(provider);
            _selectedKey.Value = _settings.Providers.Count > 0 ? "provider:" + _settings.Providers[0].Id : null;
            LoadSelectedIntoForm();
            _revision.Value = _revision.Peek() + 1;
            _ = PersistAndNotifyAsync();
        }
    }

    public async Task SaveAsync()
    {
        if (SelectedProvider is not { } provider) return;
        try
        {
            if (SelectedModel is { } model)
            {
                model.Name = _modelName.Peek().Trim();
                model.Model = _modelId.Peek().Trim();
                if (int.TryParse(_maxInput.Peek().Trim(), out int maxIn) && maxIn >= 0)
                {
                    model.MaxInputTokens = maxIn;
                    model.ContextWindowIsManual = maxIn > 0;
                }
                if (int.TryParse(_maxOutput.Peek().Trim(), out int maxOut) && maxOut > 0)
                {
                    model.MaxTokens = maxOut;
                }
                model.PromptCaching = _promptCache.Peek();
                if (_modelOverride.Peek())
                {
                    model.BaseUrlOverride = string.IsNullOrWhiteSpace(_modelBaseUrl.Peek()) ? null : _modelBaseUrl.Peek().Trim();
                    model.HasOwnApiKey = _modelOwnKey.Peek();
                    if (model.HasOwnApiKey && !string.IsNullOrWhiteSpace(_modelApiKey.Peek()))
                    {
                        await _store.SetApiKeyAsync(model.Id, _modelApiKey.Peek().Trim());
                    }
                }
                else
                {
                    model.BaseUrlOverride = null;
                    model.HasOwnApiKey = false;
                }
                if (double.TryParse(_priceIn.Peek().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pin))
                    model.InputPricePerMillion = Math.Max(0, pin);
                if (double.TryParse(_priceOut.Peek().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pout))
                    model.OutputPricePerMillion = Math.Max(0, pout);
            }
            else
            {
                provider.Name = _providerName.Peek().Trim();
                provider.BaseUrl = _providerUrl.Peek().Trim();
                provider.DefaultProtocol = (ChatProtocol)Math.Clamp(_providerProtocol.Peek(), 0, 3);
                provider.BalanceApiKeys = _balanceKeys.Peek();
                if (ShowCustomStoreSwitch)
                {
                    provider.CustomResponsesStore = _customStore.Peek();
                }
                string keyDraft = _providerKeyDraft.Peek().Trim();
                if (keyDraft.Length > 0)
                {
                    await _store.SetApiKeyAsync(provider.Id, keyDraft);
                    UiThreadDispatcher.RunOnUi(() => _providerKeyDraft.Value = "");
                }
            }

            await PersistAndNotifyAsync();
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["Saved"]);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving settings failed: {ex.Message}");
            UiThreadDispatcher.RunOnUi(() => _status.Value = $"{_loc["Error"]}: {ex.Message}");
        }
    }

    public async Task TestSelectedModelAsync()
    {
        if (SelectedProvider is not { } provider || SelectedModel is not { } model) return;
        UiThreadDispatcher.RunOnUi(() =>
        {
            _testing.Value = true;
            _status.Value = _loc["Testing"];
        });
        try
        {
            var resolved = new ResolvedModel(provider, model);
            (Exception? error, _) = await HealthProbe.ProbeAsync(_store, resolved, cancellationToken: CancellationToken.None);
            if (error is not null)
            {
                throw error;
            }
            _testResults[model.Id] = (true, DateTime.UtcNow);
            _health?.Record(model.Id, ok: true);
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["StatusOk"]);
        }
        catch (Exception ex)
        {
            _testResults[model.Id] = (false, DateTime.UtcNow);
            _health?.Record(model.Id, ok: false);
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("TestFail", ex.Message));
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                _testing.Value = false;
                _revision.Value = _revision.Peek() + 1;
            });
        }
    }

    public async Task PullModelsAsync()
    {
        if (SelectedProvider is not { } provider || _pulling.Peek()) return;
        UiThreadDispatcher.RunOnUi(() =>
        {
            _pulling.Value = true;
            _status.Value = _loc["PullingModels"];
        });
        try
        {
            string? key = await _store.GetApiKeyAsync(provider.ActiveApiKeyId ?? provider.Id);
            using HttpClient? ownedClient = _catalogueHttp is null ? AiHttp.CreateClient(TimeSpan.FromSeconds(15)) : null;
            HttpClient http = _catalogueHttp ?? ownedClient!;
            IReadOnlyList<(string Id, int ContextTokens)> fetched = await EndpointModelCatalog.FetchAsync(
                http, provider.BaseUrl, provider.DefaultProtocol, ProviderCredential.Key(key), CancellationToken.None);
            provider.AvailableModels = [.. fetched.Select(m => m.Id)];
            foreach ((string Id, int ContextTokens) info in fetched)
            {
                if (!provider.Models.Any(m => string.Equals(m.Model, info.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    var added = new AiModelConfig { Model = info.Id, Name = info.Id };
                    if (info.ContextTokens > 0) added.MaxInputTokens = info.ContextTokens;
                    provider.Models.Add(added);
                }
            }
            await PersistAndNotifyAsync();
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("PullModelsOk", fetched.Count));
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("TestFail", ex.Message));
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                _pulling.Value = false;
                _revision.Value = _revision.Peek() + 1;
            });
        }
    }

    private async Task PersistAndNotifyAsync()
    {
        await _store.SaveAsync(_settings);
        UiThreadDispatcher.RunOnUi(() =>
        {
            _onProvidersChanged();
            ModelsChanged?.Invoke();
            _revision.Value = _revision.Peek() + 1;
        });
    }

    private void LoadSelectedIntoForm()
    {
        _status.Value = "";
        if (SelectedProvider is not { } p) return;
        _providerName.Value = p.Name;
        _providerUrl.Value = p.BaseUrl;
        _providerProtocol.Value = (int)p.DefaultProtocol;
        _customStore.Value = p.CustomResponsesStore == true;
        _balanceKeys.Value = p.BalanceApiKeys;
        _providerKeyDraft.Value = "";

        if (SelectedModel is { } m)
        {
            _modelName.Value = m.Name;
            _modelId.Value = m.Model;
            _maxInput.Value = m.MaxInputTokens.ToString(CultureInfo.InvariantCulture);
            _maxOutput.Value = m.MaxTokens.ToString(CultureInfo.InvariantCulture);
            _promptCache.Value = m.PromptCaching;
            _modelOverride.Value = !string.IsNullOrEmpty(m.BaseUrlOverride) || m.HasOwnApiKey;
            _modelBaseUrl.Value = m.BaseUrlOverride ?? "";
            _modelOwnKey.Value = m.HasOwnApiKey;
            _modelApiKey.Value = "";
            _priceIn.Value = m.InputPricePerMillion.ToString(CultureInfo.InvariantCulture);
            _priceOut.Value = m.OutputPricePerMillion.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal static bool IsCrossOrigin(string providerUrl, string? overrideUrl)
    {
        if (string.IsNullOrWhiteSpace(overrideUrl)) return false;
        if (!Uri.TryCreate(providerUrl, UriKind.Absolute, out Uri? a)
            || !Uri.TryCreate(overrideUrl, UriKind.Absolute, out Uri? b))
        {
            return false;
        }
        return !string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
               || !string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
               || a.Port != b.Port;
    }

    private async Task FillCrossOriginKeyAsync()
    {
        if (SelectedProvider is not { } p) return;
        string? primary = await _store.GetApiKeyAsync(p.Id);
        UiThreadDispatcher.RunOnUi(() =>
        {
            _modelOwnKey.Value = true;
            _modelApiKey.Value = primary ?? "";
            _status.Value = _loc["CrossOriginPrimaryKeyFilled"];
        });
    }

    private async Task AddKeyAsync()
    {
        if (SelectedProvider is not { } p) return;
        string draft = _providerKeyDraft.Peek().Trim();
        if (draft.Length == 0) return;
        await _store.AddProviderApiKeyAsync(_settings, p, draft);
        UiThreadDispatcher.RunOnUi(() => _providerKeyDraft.Value = "");
        await PersistAndNotifyAsync();
    }

    private async Task RevokeKeyAsync(ArcProviderKeyItem item)
    {
        if (SelectedProvider is not { } p || item.Id == p.Id) return;
        p.AdditionalApiKeyIds.Remove(item.Id);
        if (p.ActiveApiKeyId == item.Id) p.ActiveApiKeyId = p.Id;
        await _store.DeleteApiKeyAsync(item.Id);
        await PersistAndNotifyAsync();
    }

    private void RequestAddProvider() => ProviderCatalogRequested?.Invoke(null);
    private void OnProviderNameChanged(string v) => _providerName.Value = v;
    private void OnProviderUrlChanged(string v) => _providerUrl.Value = v;
    private void SelectProviderProtocol(int idx) => _providerProtocol.Value = idx;
    private void OnCustomStoreChanged(bool v)
    {
        _customStore.Value = v;
        if (SelectedProvider is { } p)
        {
            p.CustomResponsesStore = v;
            _ = PersistAndNotifyAsync();
        }
    }
    private void OnProviderApiKeyChanged(string v) => _providerKeyDraft.Value = v;
    private void OnBalanceKeysChanged(bool v) => _balanceKeys.Value = v;
    private void OnModelNameChanged(string v) => _modelName.Value = v;
    private void OnModelIdChanged(string v) => _modelId.Value = v;
    private void OnMaxInputChanged(string v) => _maxInput.Value = v;
    private void OnMaxTokensChanged(string v) => _maxOutput.Value = v;
    private void OnPromptCacheChanged(bool v) => _promptCache.Value = v;
    private void OnModelOverrideChanged(bool v) => _modelOverride.Value = v;
    private void OnModelBaseUrlChanged(string v) => _modelBaseUrl.Value = v;
    private void OnModelOwnKeyChanged(bool v) => _modelOwnKey.Value = v;
    private void OnModelApiKeyChanged(string v) => _modelApiKey.Value = v;
    private void OnPriceInChanged(string v) => _priceIn.Value = v;
    private void OnPriceOutChanged(string v) => _priceOut.Value = v;
    private void HandleSave() => _ = SaveAsync();
    private void HandleTestModel() => _ = TestSelectedModelAsync();
    private void HandlePullModels() => _ = PullModelsAsync();
    private void HandleFillCrossOriginKey() => _ = FillCrossOriginKeyAsync();
    private void HandleAddKey() => _ = AddKeyAsync();
    private void HandleRevokeKey(ArcProviderKeyItem item) => _ = RevokeKeyAsync(item);

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        _selectedKey.Attach(ref disposables);
        _revision.Attach(ref disposables);
        _providerName.Attach(ref disposables);
        _providerUrl.Attach(ref disposables);
        _providerProtocol.Attach(ref disposables);
        _customStore.Attach(ref disposables);
        _providerKeyDraft.Attach(ref disposables);
        _balanceKeys.Attach(ref disposables);
        _modelName.Attach(ref disposables);
        _modelId.Attach(ref disposables);
        _maxInput.Attach(ref disposables);
        _maxOutput.Attach(ref disposables);
        _promptCache.Attach(ref disposables);
        _modelOverride.Attach(ref disposables);
        _modelBaseUrl.Attach(ref disposables);
        _modelOwnKey.Attach(ref disposables);
        _modelApiKey.Attach(ref disposables);
        _priceIn.Attach(ref disposables);
        _priceOut.Attach(ref disposables);
        _status.Attach(ref disposables);
        _testing.Attach(ref disposables);
        _pulling.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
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
