using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    internal sealed record KeyRow(string Id, string Label, string Mask, bool Active, bool Empty);

    internal IReadOnlyList<KeyRow> KeyRows
    {
        get
        {
            _ = _revision.Value;
            if (SelectedProvider is not { } provider) return [];
            var rows = new List<KeyRow>();
            foreach (string id in _store.ProviderApiKeyIds(provider))
            {
                string? secret = _keys.GetValueOrDefault(id);
                bool empty = string.IsNullOrWhiteSpace(secret);
                string mask = empty ? L("SetupApiKeyEmptySlot") : "••••" + (secret is { Length: > 4 } ? secret[^4..] : "");
                rows.Add(new(id, _loc.F("SetupApiKeyOrdinal", rows.Count + 1), mask,
                    !empty && (provider.ActiveApiKeyId ?? provider.Id) == id, empty));
            }
            return rows;
        }
    }

    internal (string? Route, string Header) Preview
    {
        get
        {
            _ = _revision.Value;
            bool saved = SelectedProvider is { } p && AiSettingsStore.SameOrigin(p.BaseUrl, ProviderUrlValue.Trim())
                && _keys.Values.Any(key => !string.IsNullOrWhiteSpace(key));
            return LocalRequestPreview.Format(ProviderUrlValue.Trim(), (ChatProtocol)ProviderProtocolIndex,
                saved || !string.IsNullOrWhiteSpace(ProviderApiKeyDraft));
        }
    }

    internal string PreviewRoute => Preview.Route is { } route ? $"POST  {route}" : L("SetupPreviewUnavailable");
    private string KeyEditLabel => KeyRows.FirstOrDefault(row => row.Id == _keySlot.Value)?.Label ?? ApiKeyLabel;

    private async Task LoadKeysAsync(AiProvider provider, AiModelConfig? model, int run)
    {
        try
        {
            string[] ids = model is null ? [.. _store.ProviderApiKeyIds(provider)] : [model.Id];
            foreach (string id in ids)
            {
                string? secret = await _store.GetApiKeyAsync(id, _context.Shutdown);
                if (run != _editorRun) return;
                _keys[id] = secret;
            }
            ApplyLoc();
        }
        catch (Exception ex)
        {
            if (run != _editorRun) return;
            _keyLoadFailed = true;
            ShowError(ex);
        }
    }

    private void EditKey(string id)
    {
        if (Busy || _keySlot.Peek() == id) return;
        _keySlot.Value = id;
        _providerKeyDraft.Value = "";
    }

    private async Task FillCrossOriginKeyAsync()
    {
        if (SelectedProvider is not { } p || Busy) return;
        int run = _editorRun;
        try
        {
            string? primary = await _store.GetApiKeyAsync(p.Id, _context.Shutdown);
            if (run != _editorRun || !ShowCrossOriginKeyWarning) return;
            _modelOwnKey.Value = true;
            OnModelApiKeyChanged(primary ?? "");
            _status.Value = L(string.IsNullOrWhiteSpace(primary) ? "CrossOriginPrimaryKeyMissing" : "CrossOriginPrimaryKeyFilled");
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private Task AddKeyAsync() => ChangeKeysAsync(null);
    private Task RevokeKeyAsync(string id) => ChangeKeysAsync(id);

    private async Task ChangeKeysAsync(string? removeId)
    {
        if (Busy || SelectedProvider is not { } p || !IsEditingProvider) return;
        if (ProviderUrlValue.Trim() != p.BaseUrl || ProviderProtocolIndex != (int)p.DefaultProtocol
            || ProviderNameValue != p.Name || BalanceKeysValue != p.BalanceApiKeys || CustomStoreValue != (p.CustomResponsesStore == true))
        {
            _status.Value = L("SetupSaveProviderFirst");
            return;
        }
        _busy.Value = true;
        try
        {
            string key = ProviderApiKeyDraft.Trim();
            if (removeId is null)
            {
                if (key.Length == 0) { _status.Value = L("SetupUniqueApiKey"); return; }
                await _store.AddProviderApiKeyAsync(_settings, p, key, _context.Shutdown);
            }
            else
            {
                int index = _store.ProviderApiKeyIds(p).ToList().IndexOf(removeId);
                if (index < 0 || _confirm is null || !await _confirm.AskAsync(L("SetupKeyRemove"),
                    _loc.F("SetupRemoveApiKeyConfirm", index + 1), L("SetupRemove"), L("Cancel"))) return;
                await _store.RemoveProviderApiKeyAsync(_settings, p, removeId, _context.Shutdown);
                _health?.InvalidateKey(removeId);
            }
            LoadSelectedIntoForm();
            _status.Value = L(removeId is null ? "SetupAdded" : "SetupRemoved");
            Notify();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _busy.Value = false; }
    }
}
