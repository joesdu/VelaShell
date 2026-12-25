using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Chat.Extensions;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView : ITeamConsoleHost
{
    private IPluginPanel? _settingsPanel;
    private SettingsView? _modelSettings;
    private IPluginPanel? _globalSettingsPanel;
    private GlobalSettingsView? _globalSettings;
    private IPluginPanel? _toolsPanel;
    private ToolPickerView? _toolsView;
    private IPluginPanel? _mcpPanel;
    private IPluginPanel? _setupPanel;

    Loc ITeamConsoleHost.Loc => _loc;
    ResolvedModel? ITeamConsoleHost.FindModel(string? modelId) => string.IsNullOrWhiteSpace(modelId) ? null : _settings.FindModel(modelId);
    string ITeamConsoleHost.ReasoningLabel(ResolvedModel model) => ReasoningText(model.Reasoning);
    void ITeamConsoleHost.OpenLink(Uri uri) => _context.Log.Info($"Team console link clicked: {uri}");

    public void OpenSettingsDialog() => _ = OpenSettingsDialogAsync();

    public async Task OpenSettingsDialogAsync()
    {
        await _initTask;
        if (_settingsPanel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync();
            return;
        }
        (double w, double h) = WindowFit.Fit(920, 680, this);
        _settingsPanel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["Settings"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new SettingsView(_context, _store, _settings, _loc, OnProvidersChanged, _health);
                _modelSettings = view;
                view.GlobalSettingsRequested += () => _ = OpenGlobalSettingsDialogAsync();
                view.ProviderCatalogRequested += catalogId => _ = OpenProviderSetupDialogAsync(catalogId);
                HookEscape(view, () => _settingsPanel);
                return view;
            });
        _settingsPanel.Closed += () =>
        {
            _modelSettings = null;
            _settingsPanel = null;
        };
    }

    public async Task OpenGlobalSettingsDialogAsync()
    {
        await _initTask;
        if (_globalSettingsPanel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync();
            return;
        }
        (double w, double h) = WindowFit.Fit(820, 680, this);
        _globalSettingsPanel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["SecGlobal"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new GlobalSettingsView(_context, _store, _settings, _loc,
                    async draft =>
                    {
                        await _store.SaveAsync(draft);
                        // Other open editors share this instance. A global save must not detach their
                        // provider inventory, workspace selection or pending tool edits.
                        _settings.SystemPrompt = draft.SystemPrompt;
                        _settings.CompactContext = draft.CompactContext;
                        _settings.SuggestFollowUps = draft.SuggestFollowUps;
                        _settings.ImageGenerationEnabled = draft.ImageGenerationEnabled;
                        _settings.ImageModelId = draft.ImageModelId;
                        _settings.AutoFailoverAcrossAccounts = draft.AutoFailoverAcrossAccounts;
                        _settings.WebSearch = draft.WebSearch;
                        _settings.FailoverChain = draft.FailoverChain;
                        OnProvidersChanged();
                    },
                    _ => OnProvidersChanged(),
                    _health);
                _globalSettings = view;
                HookEscape(view, () => _globalSettingsPanel);
                return view;
            });
        _globalSettingsPanel.Closed += () =>
        {
            _globalSettings = null;
            _globalSettingsPanel = null;
        };
    }

    public void OpenToolsDialog() => _ = OpenToolsDialogAsync();

    public async Task OpenToolsDialogAsync()
    {
        await _initTask;
        if (_toolsPanel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync();
            return;
        }
        (double w, double h) = WindowFit.Fit(880, 660, this);
        _toolsPanel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["ToolsNavTools"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new ToolPickerView(_context, _settings, _loc, PersistSettingsAsync,
                    serverId => _ = OpenMcpServersDialogAsync(serverId), ReconcileToolsAsync);
                HookEscape(view, () => _toolsPanel);
                _toolsView = view;
                return view;
            });
        _toolsPanel.Closed += () => { _toolsPanel = null; _toolsView = null; };
    }

    private Task ReconcileToolsAsync()
    {
        var packs = ExtensionRuntime.Active(_settings, new ExtensionPackStore(_context.DataDirectory));
        return _mcp.ReconcileAsync(ExtensionRuntime.McpServers(_settings, packs));
    }

    public async Task OpenMcpServersDialogAsync(string? serverId = null)
    {
        await _initTask;
        if (_mcpPanel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync();
            return;
        }
        (double w, double h) = WindowFit.Fit(880, 660, this);
        _mcpPanel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["McpServers"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new McpServersView(_context, _settings, _loc, PersistSettingsAsync, _mcp);
                view.ServersChanged += () => _toolsView?.Rebuild();
                if (serverId is not null) view.Select(serverId);
                else view.BeginAdd();
                HookEscape(view, () => _mcpPanel);
                return view;
            });
        _mcpPanel.Closed += () => _mcpPanel = null;
    }

    public async Task OpenProviderSetupDialogAsync(string? catalogId = null, string? providerId = null)
    {
        await _initTask;
        if (_setupPanel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync();
            return;
        }
        (double w, double h) = WindowFit.Fit(860, 640, this);
        _setupPanel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["SecProvider"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new ProviderSetupView(_context, _store, _settings, _loc, catalogId, providerId);
                view.ProviderChanged += id =>
                {
                    OnProvidersChanged();
                    _modelSettings?.ReloadFromCatalog(id);
                };
                HookEscape(view, () => _setupPanel);
                return view;
            });
        _setupPanel.Closed += () => _setupPanel = null;
    }

    public void OpenContextDetailDialog() => ToggleContextPopup();

    public async Task OpenContextDetailAsync()
    {
        UsageFigures figures = CurrentUsageFigures();
        string? fontFamily = MountedArena is { } arena ? ResolveCurrentFontFamily(arena) : null;
        (double w, double h) = WindowFit.Fit(560, 640, this);
        IPluginPanel? panel = null;
        panel = await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {_loc["ContextDetailTitle"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = w,
                WindowHeight = h
            },
            () =>
            {
                var view = new ContextDetailView(_loc, _context.Theme, isPopup: false, fontFamily: fontFamily);
                view.Update(figures);
                HookEscape(view, () => panel);
                return view;
            });
    }

    private void HandleOpenChangedFile(string key)
    {
        ChangedFileEntry? entry = ActiveConversation.ChangedFiles.Entries.FirstOrDefault(e => ChangedFileList.KeyOf(e.Location, e.Path) == key);
        if (entry is not null)
        {
            _ = OpenFileDiffAsync(entry);
        }
    }

    private async Task OpenFileDiffAsync(ChangedFileEntry entry)
    {
        var doc = new FileDiffDocument(entry.Path, entry.Location, entry.OldPath, ToolDiff.FromChange(new FileChange(
            "patch", entry.Location, entry.Path, entry.Kind, entry.Before, entry.After, entry.OldPath)))
        {
            RawLocation = entry.Location,
            ReviewEntry = entry,
            Before = entry.Before,
            After = entry.After,
            HasFullText = entry.Before is not null || entry.After is not null,
            Kind = entry.Kind
        };
        await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = Path.GetFileName(entry.Path),
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Document,
                Placement = PanelPlacement.Tabs
            },
            () => new FileDiffDocumentView(doc, _loc, themeApi: _context.Theme));
    }

    internal async Task OpenTeamConsoleAsync(TeamConsoleSession session)
    {
        await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = _loc["TeamConsoleTitle"],
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Document,
                Placement = PanelPlacement.Tabs
            },
            () => new TeamConsoleView(session, this, _context.Theme));
    }

    internal UsageFigures CurrentUsageFigures()
    {
        Conversation c = ActiveConversation;
        ResolvedModel? m = ActiveProvider;
        int window = m?.MaxInputTokens ?? 0;
        int maxOutput = m?.MaxTokens ?? 0;
        long contextTokens = c.Busy && c.Breakdown is { Total: > 0 } b
            ? Math.Max(c.LastInputTokens, b.Total)
            : c.LastInputTokens;
        double? cost = m is not null ? EstimateCost(m, c.TotalInputTokens, c.TotalCachedInputTokens, c.TotalOutputTokens) : null;
        int compactAt = _settings.CompactContext && window > 0
            ? ContextCompactor.TriggerTokens(window, maxOutput)
            : 0;
        string modelLabel = m is null ? "" : $"{m.Provider.Name} · {m.Name}";
        return new UsageFigures(
            Streaming: c.Busy,
            ContextTokens: contextTokens,
            Window: window,
            WindowWarning: m is null ? "" : _loc.ContextWindowWarning(window, m.Config.DefaultContextWindow),
            LastInput: c.LastInputTokens,
            LastCacheRead: c.LastCachedInputTokens,
            LastCacheWrite: c.LastCacheWriteTokens,
            TotalInput: c.TotalInputTokens,
            TotalOutput: c.TotalOutputTokens,
            TotalReasoning: c.TotalReasoningTokens,
            TotalCacheRead: c.TotalCachedInputTokens,
            TotalCacheWrite: c.TotalCacheWriteTokens,
            Dropped: c.DroppedFromContext,
            Cost: cost,
            MaxOutput: maxOutput,
            ReportsCacheWrites: m?.Protocol == ChatProtocol.AnthropicMessages,
            Breakdown: c.Breakdown,
            CompactAt: compactAt,
            CompactionEnabled: _settings.CompactContext,
            Model: modelLabel);
    }

    private void OnProvidersChanged()
    {
        _providers = _settings.ResolveModels();
        _globalSettings?.RefreshFromProviders();
        NotifyUiChanged();
    }
}
