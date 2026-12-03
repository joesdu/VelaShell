using Avalonia.Controls;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    private ProviderSetupView? _providerSetup;

    internal void EnableProviderSetup()
    {
        ProviderCatalogRequested += ShowSetup;
        if (!_settings.Providers.Any(p => p.Auth == AuthMethod.ApiKey)) ShowSetup(null);
    }

    private void ShowSetup(string? id)
    {
        if (id is not null || _providerSetup is not null) return;
        string? returnId = SelectedItem is { } item ? NavKey(item) : null;
        string? changedId = null;
        var setup = new ProviderSetupView(_context, _store, _settings, _loc);
        setup.UseWorkspaceLayout();
        _providerSetup = setup;
        // No supplier owns a new draft. Clearing the selection also lets the previously
        // selected rail row navigate back through the normal discard guard.
        // Detach only the rail highlight. The covered connection editor still owns its
        // selected provider and must merge incoming saves without discarding pending edits.
        _refreshingNav = true;
        try { ProvidersList.SelectedItem = null; }
        finally { _refreshingNav = false; }
        SettingsEditorPane.IsVisible = false;
        WorkspacePages.Children.Add(setup);
        setup.FocusNavigation();
        setup.BackRequested += () =>
        {
            if (!CloseSetup(setup)) return;
            ReloadList(returnId);
            ProvidersList.Focus();
        };
        setup.ProviderChanged += providerId =>
        {
            changedId = providerId;
            if (TopLevel.GetTopLevel(this) is not null) RefreshCatalogModels();
            _onProvidersChanged();
        };
        setup.Created += () =>
        {
            if (changedId is not null && CloseSetup(setup)) ShowInventory(changedId);
        };
    }

    private bool CloseSetup(ProviderSetupView setup)
    {
        if (!ReferenceEquals(setup, _providerSetup)) return false;
        _providerSetup = null;
        setup.CancelPendingLogin();
        WorkspacePages.Children.Remove(setup);
        SettingsEditorPane.IsVisible = true;
        return true;
    }
}
