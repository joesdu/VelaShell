using System.Text.Json;
using System.Globalization;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

internal sealed record WorkspaceModelRow(AiModelConfig Model, string DisplayName, string Label, bool CanReorder, string DeleteLabel, bool First, bool Last)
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
/// Provider connection, model inventory and model details workspace built with
/// <see cref="ArcCard"/>, <see cref="ArcInput"/>, <see cref="ArcSwitch"/>, and <see cref="ArcAlert"/>.
/// </summary>
public partial class SettingsView
{
    private ConfirmOverlay? _confirm;
    internal ConfirmOverlay? Confirmation => _confirm;
    private readonly ArcScopedState<bool> _inventory = new(false);
    private readonly ArcScopedState<string> _query = new("");
    private readonly ArcScopedState<bool> _busy = new(false);
    private readonly ArcScopedState<string> _keySlot = new("");
    private readonly Dictionary<string, string?> _keys = new(StringComparer.Ordinal);
    private Task _keyLoad = Task.CompletedTask;
    private string _expected = "";
    private int _editorRun;
    private bool _keyLoadFailed;
    internal bool Busy => _busy.Value || IsTesting || IsPulling;
    internal bool Inventory => _inventory.Value;
    internal string Query => _query.Value;
    internal void FilterInventory(string query) => _query.Value = query;
    private string DisplayName(string name) => string.IsNullOrWhiteSpace(name) ? L("Unnamed") : name;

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
    internal event Action? GlobalSettingsRequested;
    private void RequestGlobalSettings() => GlobalSettingsRequested?.Invoke();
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
    public string AddProviderLabel => _loc["WorkspaceAddProvider"];
    public string NoProvidersText => _loc["EmptyBody"];
    public string ProviderTitle => DisplayName(SelectedProvider?.Name ?? "");
    public string ModelTitle => DisplayName(SelectedModel?.DisplayName ?? "");
    public string AddModelLabel => _loc["AddModel"];
    public string PullModelsLabel => _loc["ModelsPull"];
    public string DeleteLabel => _loc["Delete"];
    public string NoticeTitle => _loc["NoticeTitle"];
    public string NoticeBody => _loc["SetupApiKeyOnlyNotice"];
    public string ConnectionSectionTitle => _loc["WorkspaceConnection"];
    public string ModelSectionTitle => _loc["WorkspaceModelIdentity"];
    public string NameLabel => _loc["Name"];
    public string BaseUrlLabel => _loc["BaseUrl"];
    public string ProtocolLabel => _loc["Protocol"];
    public string CustomStoreLabel => _loc["ProviderResponsesStore"];
    public string ApiKeyLabel => _loc["ApiKey"];
    public string AddKeyLabel => _loc["Add"];
    public string AddKeyCardTitle => _loc["ApiKey"];
    public string BalanceKeysLabel => _loc["SetupBalanceApiKeys"];
    public string ModelIdLabel => _loc["ModelId"];
    public string MaxInputLabel => _loc["MaxInputTokens"];
    public string MaxOutputLabel => _loc["MaxTokens"];
    public string PromptCacheLabel => _loc["PromptCache"];
    public string ModelOverrideLabel => _loc["WorkspaceOverrideConnection"];
    public string OwnKeyLabel => _loc["OwnApiKey"];
    public string PriceInLabel => _loc["PriceIn"];
    public string PriceOutLabel => _loc["PriceOut"];
    public string SaveLabel => _loc["Save"];
    public string TestLabel => _loc["Test"];
    public string CrossOriginFillLabel => _loc["CrossOriginUsePrimaryKey"];
    public string CrossOriginHintText => _loc["CrossOriginNoKeyHint"];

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
            var selected = SelectedProvider;
            return [.. _settings.Providers.Select(p => new ProviderNavItem(p, null, DisplayName(p.Name), p.Models.Count)
            {
                ProtocolCaption = L(p.DefaultProtocol == ChatProtocol.AnthropicMessages ? "SetupAnthropicCompatible" : "SetupOpenAiCompatible"),
                IsSelected = p == selected
            })];
        }
    }

    internal IReadOnlyList<WorkspaceModelRow> InventoryRows
    {
        get
        {
            _ = _revision.Value;
            if (SelectedProvider is not { } provider) return [];
            string filter = Query.Trim();
            var rows = new List<WorkspaceModelRow>();
            foreach (var model in provider.InventoryModels())
            {
                string name = DisplayName(model.DisplayName);
                string label = name == model.Model || model.Model.Length == 0 ? name : $"{name} · {model.Model}";
                if (label.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    rows.Add(new(model, name, label, filter.Length == 0 && provider.Models.Count > 1, $"{L("DeleteModelTitle")}: {label}", rows.Count == 0, rows.Count == provider.Models.Count - 1));
            }
            return rows;
        }
    }

    public void ApplyLoc() => _revision.Value = _revision.Peek() + 1;

    public void ReloadFromCatalog(string providerId)
    {
        if (!Busy && !Dirty)
        {
            SelectNav("provider:" + providerId);
            _inventory.Value = true;
        }
        RefreshCatalogModels();
        ModelsChanged?.Invoke();
    }

    public void RefreshCatalogModels() => ApplyLoc();

    public void SelectNav(string key)
    {
        var before = SelectedProvider;
        _selectedKey.Value = key;
        if (before != SelectedProvider) _query.Value = "";
        _inventory.Value = false;
        _details.Value = 0;
        LoadSelectedIntoForm();
        ApplyLoc();
    }

    private bool Dirty => SelectedProvider is { } p && (SelectedModel is not null
        ? _ownKeyEdited || JsonSerializer.Serialize(ReadModel(_expected)) != _expected
        : ProviderNameValue != p.Name || ProviderUrlValue != p.BaseUrl || ProviderProtocolIndex != (int)p.DefaultProtocol
            || BalanceKeysValue != p.BalanceApiKeys || CustomStoreValue != (p.CustomResponsesStore == true)
            || !string.IsNullOrWhiteSpace(ProviderApiKeyDraft));

    private void Navigate(string? key, bool inventory = false) => _ = NavigateAsync(key, inventory);

    private async Task NavigateAsync(string? key, bool inventory)
    {
        if (Busy || _confirm?.IsOpen == true) return;
        if (Dirty && (_confirm is null || !await _confirm.AskAsync(L("WorkspaceLeave"), L("SetupLeaveBody"), L("SetupLeaveAction"), L("Cancel")))) return;
        if (key is null) ProviderCatalogRequested?.Invoke(null);
        else
        {
            SelectNav(key);
            _inventory.Value = inventory;
        }
    }

    private void BackToInventory() => Navigate("provider:" + SelectedProvider?.Id, true);
    private void ShowConnection() => Navigate("provider:" + SelectedProvider?.Id);
    private void MoveInventory(string id, int delta) => _ = MoveInventoryAsync(id, delta);

    internal async Task MoveInventoryAsync(string id, int delta)
    {
        if (Busy || !Inventory || !string.IsNullOrWhiteSpace(Query) || SelectedProvider is not { } p) return;
        List<AiModelConfig> models = [.. p.InventoryModels()];
        int from = models.FindIndex(m => m.Id == id);
        int to = from + delta;
        if (from < 0 || to < 0 || to >= models.Count) return;
        _busy.Value = true;
        try
        {
            await _store.MoveInventoryModelAsync(_settings, p, models[from], models[to], delta > 0, _context.Shutdown);
            _expected = JsonSerializer.Serialize(p);
            ApplyLoc();
        }
        catch (Exception ex) { _status.Value = _loc.F("WorkspaceOrderSaveFailed", ex.Message); }
        finally { _busy.Value = false; }
    }

    public void AddModelToSelectedProvider() => _ = AddModelAsync();

    internal async Task AddModelAsync()
    {
        if (Busy || SelectedProvider is not { } p) return;
        _busy.Value = true;
        try
        {
            string expected = JsonSerializer.Serialize(p);
            var draft = JsonSerializer.Deserialize<AiProvider>(expected)!;
            var model = new AiModelConfig();
            draft.Models.Add(model);
            await _store.SaveProviderCatalogueAsync(_settings, p, draft, expected, _context.Shutdown);
            _query.Value = "";
            SelectNav("model:" + model.Id);
            Notify();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _busy.Value = false; }
    }

    public void DeleteSelected() => _ = DeleteAsync(SelectedModel);
    private void DeleteRow(WorkspaceModelRow row) => _ = DeleteAsync(row.Model);

    internal async Task DeleteAsync(AiModelConfig? model)
    {
        if (Busy || _confirm is null || _confirm.IsOpen || SelectedProvider is not { } p) return;
        int run = _editorRun;
        string name = model is null ? ProviderTitle : DisplayName(model.DisplayName);
        if (model is not null && model.Model.Length > 0 && name != model.Model) name += " · " + model.Model;
        bool accepted = await _confirm.AskTwiceAsync(
            model is null ? _loc.F("DeleteProviderTitle", name) : L("DeleteModelTitle"),
            model is null ? L("DeleteProviderBody") : _loc.F("DeleteModelConfirm", name), L("Delete"),
            L("DeleteAgainTitle"), _loc.F("DeleteAgainBody", name), L("DeleteAgainConfirm"), L("Cancel"));
        if (!accepted || run != _editorRun || SelectedProvider != p) return;
        _busy.Value = true;
        try
        {
            if (model is null)
            {
                await _store.DeleteProviderAsync(_settings, p, _context.Shutdown);
                SelectNav(_settings.Providers.Count == 0 ? "" : "provider:" + _settings.Providers[0].Id);
            }
            else
            {
                await _store.DeleteModelAsync(_settings, p, model, _context.Shutdown);
                SelectNav("provider:" + p.Id);
                _inventory.Value = true;
            }
            Notify();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _busy.Value = false; }
    }

    private void Notify()
    {
        _onProvidersChanged();
        ModelsChanged?.Invoke();
        ApplyLoc();
    }

    private void ShowError(Exception ex)
    {
        _status.Value = ex switch
        {
            AiSettingsStore.ApiKeySlotChangedException => L("SetupConfigChanged"),
            ArgumentException => L("SetupUniqueApiKey"),
            _ => $"{L("Error")}: {ex.Message}"
        };
    }

    public async Task SaveAsync()
    {
        if (Busy || SelectedProvider is not { } p) return;
        _busy.Value = true;
        try
        {
            int run = _editorRun;
            await _keyLoad;
            if (run != _editorRun || _keyLoadFailed) return;
            string expected = _expected;
            string? message;
            if (SelectedModel is { } model)
            {
                AiModelConfig draft = ReadModel(expected);
                if (draft.BaseUrlOverride is { } url && !LocalRequestPreview.ValidEndpoint(url))
                {
                    _status.Value = L("SetupNeedsBaseUrl");
                    return;
                }
                string? old = _keys.GetValueOrDefault(model.Id);
                string? key = draft.HasOwnApiKey ? (_ownKeyEdited ? ModelApiKeyValue.Trim() : old) : null;
                message = await SettingsCommit.SaveAsync(_confirm, _loc, p, model, false,
                    confirmation => _store.SaveModelFormAsync(_settings, p, model, draft, expected, key, old, confirmation, _context.Shutdown));
            }
            else
            {
                var draft = JsonSerializer.Deserialize<AiProvider>(expected)!;
                draft.Name = ProviderNameValue.Trim();
                draft.BaseUrl = ProviderUrlValue.Trim();
                if (!LocalRequestPreview.ValidEndpoint(draft.BaseUrl))
                {
                    _status.Value = L("SetupNeedsBaseUrl");
                    return;
                }
                draft.DefaultProtocol = (ChatProtocol)ProviderProtocolIndex;
                draft.BalanceApiKeys = BalanceKeysValue;
                if (ShowCustomStoreSwitch) draft.CustomResponsesStore = CustomStoreValue;
                string? replacement = string.IsNullOrWhiteSpace(ProviderApiKeyDraft) ? null : ProviderApiKeyDraft.Trim();
                string id = replacement is null ? p.Id : _keySlot.Peek();
                string? old = _keys.GetValueOrDefault(id);
                message = await SettingsCommit.SaveAsync(_confirm, _loc, p, null, replacement is not null,
                    confirmation => _store.SaveProviderApiKeyFormAsync(_settings, p, draft, expected, replacement, id, old, confirmation, _context.Shutdown));
            }
            if (message is null) { _status.Value = L("SetupResetCancelled"); return; }
            if (run == _editorRun)
            {
                LoadSelectedIntoForm();
                _status.Value = message;
            }
            Notify();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _busy.Value = false; }
    }

    public async Task TestSelectedModelAsync()
    {
        if (Busy || SelectedProvider is not { } provider || SelectedModel is not { } model) return;
        if (ImageModel) { _status.Value = L("ImageProbeSkipped"); return; }
        if (Dirty) { _status.Value = L("SetupSaveProviderFirst"); return; }
        UiThreadDispatcher.RunOnUi(() =>
        {
            _testing.Value = true;
            _status.Value = _loc["Testing"];
        });
        try
        {
            var resolved = new ResolvedModel(provider, model);
            (Exception? error, _) = await HealthProbe.ProbeAsync(_store, resolved, cancellationToken: _context.Shutdown);
            if (error is not null)
            {
                throw error;
            }
            _testResults[model.Id] = (true, DateTime.UtcNow);
            _health?.Record(model.Id, ok: true);
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc["DotPassed"]);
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
        if (Busy || SelectedProvider is not { } provider) return;
        if (Dirty) { _status.Value = L("SetupSaveProviderFirst"); return; }
        _pulling.Value = true;
        _status.Value = L("ModelsPulling");
        try
        {
            string snapshot = JsonSerializer.Serialize(provider);
            var before = JsonSerializer.Deserialize<AiProvider>(snapshot)!;
            var catalogue = JsonSerializer.Deserialize<AiProvider>(snapshot)!;
            var referenced = await ModelPull.ReferencedModelIdsAsync(_settings, _context, _context.Shutdown);
            var result = await ModelPull.RunAsync(provider, ProviderCatalog.Find(provider.CatalogId)?.ModelsDevId,
                _models, _store, force: true, materialiseInto: catalogue, catalogueHttp: _catalogueHttp,
                referencedModelIds: referenced, cancellationToken: _context.Shutdown);
            if (result.Source == ModelSource.None) { _status.Value = L("ModelsNone"); return; }
            if (provider.BaseUrl != before.BaseUrl || provider.DefaultProtocol != before.DefaultProtocol
                || provider.CatalogId != before.CatalogId || provider.Auth != before.Auth) throw new AiSettingsStore.ApiKeySlotChangedException();
            string expected = JsonSerializer.Serialize(provider);
            var draft = JsonSerializer.Deserialize<AiProvider>(expected)!;
            List<string> changed = [];
            ProviderSetupView.MergeCatalogue(draft, before, catalogue, null, changed);
            await _store.SaveProviderCatalogueAsync(_settings, provider, draft, expected, _context.Shutdown);
            foreach (string id in changed) _health?.Invalidate(id);
            _expected = JsonSerializer.Serialize(provider);
            _status.Value = _loc.F("ModelsPulled", provider.Models.Count) + (result.CatalogueUnavailable ? " " + L("ModelsSpecsUnavailable") : "");
            Notify();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _pulling.Value = false; }
    }

    private void LoadSelectedIntoForm()
    {
        _status.Value = "";
        _editorRun++;
        _keys.Clear();
        _keyLoadFailed = false;
        _modelApiKey.Value = "";
        _providerKeyDraft.Value = "";
        if (SelectedProvider is not { } p) return;
        _keySlot.Value = p.Id;
        _expected = SelectedModel is { } current ? JsonSerializer.Serialize(current) : JsonSerializer.Serialize(p);
        _keyLoad = LoadKeysAsync(p, SelectedModel, _editorRun);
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
            LoadDetails(m);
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

    private void RequestAddProvider() => Navigate(null);
    private void OnProviderNameChanged(string v) => _providerName.Value = v;
    internal void OnProviderUrlChanged(string v) => _providerUrl.Value = v;
    private void SelectProviderProtocol(int idx) => _providerProtocol.Value = idx;
    private void OnCustomStoreChanged(bool v) => _customStore.Value = v;
    private void OnProviderApiKeyChanged(string v) => _providerKeyDraft.Value = v;
    private void OnBalanceKeysChanged(bool v) => _balanceKeys.Value = v;
    private void OnModelNameChanged(string v) => _modelName.Value = v;
    private void OnModelIdChanged(string v) => _modelId.Value = v;
    private void OnMaxInputChanged(string v) => _maxInput.Value = v;
    private void OnMaxTokensChanged(string v) => _maxOutput.Value = v;
    private void OnPromptCacheChanged(bool v) => _promptCache.Value = v;
    internal void OnModelOverrideChanged(bool v) => _modelOverride.Value = v;
    internal void OnModelBaseUrlChanged(string v) => _modelBaseUrl.Value = v;
    private void OnModelOwnKeyChanged(bool v) => _modelOwnKey.Value = v;
    internal void OnModelApiKeyChanged(string v) { _ownKeyEdited = true; _modelApiKey.Value = v; }
    private void OnPriceInChanged(string v) => _priceIn.Value = v;
    private void OnPriceOutChanged(string v) => _priceOut.Value = v;
    private void HandleSave() => _ = SaveAsync();
    private void HandleTestModel() => _ = TestSelectedModelAsync();
    private void HandlePullModels() => _ = PullModelsAsync();
    private void HandleFillCrossOriginKey() => _ = FillCrossOriginKeyAsync();
    private void HandleAddKey() => _ = AddKeyAsync();
    private void HandleRevokeKey(string id) => _ = RevokeKeyAsync(id);

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        AttachDetails(ref disposables);
        _busy.Attach(ref disposables);
        _inventory.Attach(ref disposables);
        _query.Attach(ref disposables);
        _keySlot.Attach(ref disposables);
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
