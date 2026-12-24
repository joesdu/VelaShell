using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat.Extensions;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>服务器列表里的一行。</summary>
public sealed record McpListItem(string Name, string Detail);

/// <summary>
/// External MCP server configuration view (Stdio / HTTP CRUD, connection testing, live runtime lifecycle).
/// </summary>
public partial class McpServersView
{
    internal sealed record ServerRow(string Id, McpListItem Item, bool IsSelected);

    private readonly IPluginContext _context;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly Func<Task> _persist;
    private readonly McpManager? _manager;
    private readonly Func<IReadOnlyList<LocalWorkspace>>? _workspaces;
    private readonly UiTimer _runtimeTimer;
    private CancellationTokenSource _operations = new();
    private IDisposable? _themeSub;

    private readonly ArcScopedState<string?> _selectedId = new(null);
    private readonly ArcScopedState<int> _listVersion = new(0);
    private readonly ArcScopedState<bool> _enabled = new(false);
    private readonly ArcScopedState<bool> _autoStart = new(true);
    private readonly ArcScopedState<bool> _keepAlive = new(true);
    private readonly ArcScopedState<int> _envModeIndex = new(0);
    private readonly ArcScopedState<string> _name = new("");
    private readonly ArcScopedState<bool> _isHttp = new(false);
    private readonly ArcScopedState<string> _command = new("");
    private readonly ArcScopedState<string> _arguments = new("");
    private readonly ArcScopedState<string> _workingDir = new("");
    private readonly ArcScopedState<string> _envVars = new("");
    private readonly ArcScopedState<string> _url = new("");
    private readonly ArcScopedState<string> _headers = new("");
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<string> _runtimeLine = new("");
    private readonly ArcScopedState<string> _lastErrorLine = new("");
    private readonly ArcScopedState<bool> _runtimeBusy = new(false);
    private readonly ArcScopedState<bool> _testing = new(false);
    private readonly ArcScopedState<string?> _pendingDeleteId = new(null);

    /// <summary>服务器集合或它的工具库变了 —— 下方的勾选列表要跟着重建。</summary>
    public event Action? ServersChanged;

    public McpServersView(IPluginContext context, AiSettings settings, Loc loc, Func<Task> persist,
        McpManager? manager = null, Func<IReadOnlyList<LocalWorkspace>>? workspaces = null)
    {
        _context = context;
        _settings = settings;
        _loc = loc;
        _persist = persist;
        _manager = manager;
        _workspaces = workspaces;
        _runtimeTimer = new UiTimer(TimeSpan.FromMilliseconds(500), RefreshRuntime);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);

        if (_settings.McpServers.Count > 0)
        {
            Select(_settings.McpServers[0].Id);
        }
        else
        {
            LoadEditor();
        }
    }

    public McpServerConfig? Selected
        => _selectedId.Value is { } id ? _settings.McpServers.FirstOrDefault(s => s.Id == id) : null;

    public bool HasSelection => Selected is not null;
    public string SidebarTitle => _loc["McpServers"];
    public string HintText => _loc["McpHint"];
    public string AddLabel => _loc["Add"];
    public string EmptyListText => _loc["McpNoServers"];
    public string NoSelectionText => _loc["McpNoSelection"];
    public string EnabledLabel => _loc["McpEnabled"];
    public string NameLabel => _loc["Name"];
    public string TransportLabel => _loc["McpTransport"];
    public string StdioLabel => _loc["McpTransportStdio"];
    public string HttpLabel => _loc["McpTransportHttp"];
    public string StdioHintText => _loc["McpStdioHint"];
    public string HttpHintText => _loc["McpHttpHint"];
    public string CommandLabel => _loc["McpCommand"];
    public string ArgumentsLabel => _loc["McpArguments"];
    public string WorkingDirLabel => _loc["McpWorkingDir"];
    public string WorkingDirHintText => _loc.F("McpWorkingDirHint", McpWorkspace.DefaultDirectory);
    public string EnvironmentModeLabel => _loc["McpEnvironmentMode"];
    public string EnvMinimalLabel => _loc["McpEnvironmentMinimal"];
    public string EnvNoneLabel => _loc["McpEnvironmentNone"];
    public string EnvAllLabel => _loc["McpEnvironmentAll"];
    public string EnvVarsLabel => _loc["McpEnv"];
    public string UrlLabel => _loc["McpUrl"];
    public string HeadersLabel => _loc["McpHeaders"];
    public string AutoStartLabel => _loc["McpAutoStart"];
    public string KeepAliveLabel => _loc["McpKeepAlive"];
    public string SaveLabel => _loc["Save"];
    public string TestLabel => _loc["Test"];
    public string DeleteLabel => _pendingDeleteId.Value is not null && _pendingDeleteId.Value == _selectedId.Value ? _loc["ConfirmClear"] : _loc["Delete"];
    public string RuntimeTitle => _loc["McpServers"];
    public string StartLabel => _loc["McpStart"];
    public string StopLabel => _loc["McpStop"];
    public string RestartLabel => _loc["McpRestart"];
    public string RefreshLabel => _loc["McpRefreshRuntime"];

    public string EditorTitle => Selected is { } s ? (string.IsNullOrWhiteSpace(s.Name) ? "(unnamed)" : s.Name) : "";
    public string ToolsSummaryLine => Selected is { } s ? ToolLibraryLine(s) : "";
    public bool EnabledValue => _enabled.Value;
    public bool AutoStartValue => _autoStart.Value;
    public bool KeepAliveValue => _keepAlive.Value;
    public int EnvModeIndex => _envModeIndex.Value;
    public string NameValue => _name.Value;
    public bool IsHttpTransport => _isHttp.Value;
    public string CommandValue => _command.Value;
    public string ArgumentsValue => _arguments.Value;
    public string WorkingDirValue => _workingDir.Value;
    public string EnvVarsValue => _envVars.Value;
    public string UrlValue => _url.Value;
    public string HeadersValue => _headers.Value;
    public string StatusText => _status.Value;
    public string RuntimeStatusLine => _runtimeLine.Value;
    public string LastErrorLine => _lastErrorLine.Value;
    public bool IsTesting => _testing.Value;

    public bool CanStart
    {
        get
        {
            McpServerSnapshot snap = CurrentSnapshot();
            return _manager is not null && Selected is { Enabled: true } && !_runtimeBusy.Value && snap.State is "Stopped" or "Failed";
        }
    }

    public bool CanStop
    {
        get
        {
            McpServerSnapshot snap = CurrentSnapshot();
            return _manager is not null && Selected is not null && snap.State is "Starting" or "Ready" or "Degraded";
        }
    }

    public bool CanRestart => _manager is not null && Selected is { Enabled: true } && !_runtimeBusy.Value;

    public bool CanRefresh
    {
        get
        {
            McpServerSnapshot snap = CurrentSnapshot();
            return _manager is not null && Selected is not null && !_runtimeBusy.Value && snap.State is "Ready" or "Degraded";
        }
    }

    internal IReadOnlyList<ServerRow> ServerRows
    {
        get
        {
            _ = _listVersion.Value;
            string? selected = _selectedId.Value;
            var rows = new ServerRow[_settings.McpServers.Count];
            for (int i = 0; i < _settings.McpServers.Count; i++)
            {
                McpServerConfig server = _settings.McpServers[i];
                rows[i] = new ServerRow(server.Id, ToListItem(server), string.Equals(server.Id, selected, StringComparison.Ordinal));
            }
            return rows;
        }
    }

    public void ApplyLoc()
    {
        _listVersion.Value = _listVersion.Peek() + 1;
        RefreshRuntime();
    }

    public void Select(string serverId)
    {
        if (_settings.McpServers.Any(s => s.Id == serverId))
        {
            _selectedId.Value = serverId;
            LoadEditor();
        }
    }

    public void BeginAdd()
    {
        var server = new McpServerConfig
        {
            Name = $"server-{_settings.McpServers.Count + 1}",
            Command = "npx"
        };
        _settings.McpServers.Add(server);
        _selectedId.Value = server.Id;
        _listVersion.Value = _listVersion.Peek() + 1;
        LoadEditor();
        _ = SaveAndNotifyAsync();
    }

    public void SaveCurrent()
    {
        if (Selected is not { } server) return;
        ApplyForm(server);
        _listVersion.Value = _listVersion.Peek() + 1;
        _status.Value = _loc["Saved"];
        _ = SaveAndNotifyAsync();
    }

    public void DeleteCurrent()
    {
        if (Selected is not { } server) return;
        if (_pendingDeleteId.Peek() != server.Id)
        {
            _pendingDeleteId.Value = server.Id;
            return;
        }
        int index = _settings.McpServers.FindIndex(s => s.Id == server.Id);
        if (index >= 0)
        {
            _settings.McpServers.RemoveAt(index);
        }
        _pendingDeleteId.Value = null;
        _selectedId.Value = _settings.McpServers.Count > 0 ? _settings.McpServers[Math.Clamp(index - 1, 0, _settings.McpServers.Count - 1)].Id : null;
        _listVersion.Value = _listVersion.Peek() + 1;
        LoadEditor();
        _status.Value = "";
        _ = SaveAndNotifyAsync();
    }

    public async Task TestAsync()
    {
        if (Selected is not { } server) return;
        var candidate = new McpServerConfig { Id = server.Id };
        ApplyForm(candidate);
        _testing.Value = true;
        _status.Value = _loc["Testing"];
        try
        {
            IReadOnlyList<McpToolInfo> tools = await McpManager.RefreshToolsAsync(candidate, CancellationToken.None);
            if (_selectedId.Peek() == server.Id)
            {
                server.KnownTools = [.. tools];
                server.ToolsRefreshedAt = DateTimeOffset.UtcNow;
                UiThreadDispatcher.RunOnUi(() => _listVersion.Value = _listVersion.Peek() + 1);
                await SaveAndNotifyAsync();
            }
            string names = string.Join(", ", tools.Select(t => t.Name));
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("McpTestOk", tools.Count, names.Length > 200 ? names[..200] + "…" : names));
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Testing MCP server '{server.Name}' failed: {ex.Message}");
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("TestFail", ex.Message));
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() => _testing.Value = false);
        }
    }

    internal async Task RunLifecycleAsync(string operation)
    {
        if (_manager is null || Selected is not { } server) return;
        UiThreadDispatcher.RunOnUi(() =>
        {
            _runtimeBusy.Value = true;
            RefreshRuntime();
        });
        CancellationToken token = _operations.Token;
        try
        {
            if (operation == "stop")
            {
                await _manager.StopAsync(server.Id);
            }
            else if (operation == "refresh")
            {
                IReadOnlyList<McpToolInfo> refreshed = await _manager.RefreshServerToolsAsync(server.Id, token);
                server.KnownTools = [.. refreshed];
                server.ToolsRefreshedAt = DateTimeOffset.UtcNow;
                await _persist();
                UiThreadDispatcher.RunOnUi(() =>
                {
                    ServersChanged?.Invoke();
                    _listVersion.Value = _listVersion.Peek() + 1;
                });
            }
            else if (operation == "restart")
            {
                await _manager.RestartAsync(server, token, _workspaces?.Invoke());
            }
            else
            {
                await _manager.StartAsync(server, token, _workspaces?.Invoke());
            }
            UiThreadDispatcher.RunOnUi(() => { if (_selectedId.Peek() == server.Id) _status.Value = ""; });
        }
        catch (OperationCanceledException)
        {
            UiThreadDispatcher.RunOnUi(() => { if (_selectedId.Peek() == server.Id) _status.Value = _loc["McpStateStopped"]; });
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"MCP lifecycle operation failed ({ex.GetType().Name}).");
            UiThreadDispatcher.RunOnUi(() => { if (_selectedId.Peek() == server.Id) _status.Value = _loc.F("TestFail", ex.Message); });
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                _runtimeBusy.Value = false;
                RefreshRuntime();
            });
        }
    }

    private void LoadEditor()
    {
        _pendingDeleteId.Value = null;
        McpServerConfig? server = Selected;
        _enabled.Value = server?.Enabled ?? false;
        _autoStart.Value = server?.AutoStart ?? true;
        _keepAlive.Value = server?.KeepAlive ?? true;
        _envModeIndex.Value = (int)(server?.EnvironmentInheritMode ?? McpEnvironmentInheritMode.Minimal);
        _name.Value = server?.Name ?? "";
        _isHttp.Value = server?.Transport == McpTransportType.Http;
        _command.Value = server?.Command ?? "";
        _arguments.Value = server?.Arguments ?? "";
        _workingDir.Value = server?.WorkingDirectory ?? "";
        _envVars.Value = server?.EnvironmentVariables ?? "";
        _url.Value = server?.Url ?? "";
        _headers.Value = server?.Headers ?? "";
        _status.Value = "";
        RefreshRuntime();
    }

    private void ApplyForm(McpServerConfig target)
    {
        target.Enabled = _enabled.Peek();
        target.AutoStart = _autoStart.Peek();
        target.KeepAlive = _keepAlive.Peek();
        target.EnvironmentInheritMode = (McpEnvironmentInheritMode)Math.Clamp(_envModeIndex.Peek(), 0, 2);
        target.Name = _name.Peek().Trim();
        target.Transport = _isHttp.Peek() ? McpTransportType.Http : McpTransportType.Stdio;
        target.Command = _command.Peek().Trim();
        target.Arguments = _arguments.Peek().Trim();
        target.WorkingDirectory = _workingDir.Peek().Trim();
        target.EnvironmentVariables = _envVars.Peek();
        target.Url = _url.Peek().Trim();
        target.Headers = _headers.Peek();
    }

    private async Task SaveAndNotifyAsync()
    {
        try
        {
            await _persist();
            if (_manager is not null)
            {
                IReadOnlyList<ActivePack> packs = ExtensionRuntime.Active(_settings, new ExtensionPackStore(_context.DataDirectory));
                await _manager.ReconcileAsync(ExtensionRuntime.McpServers(_settings, packs));
            }
            UiThreadDispatcher.RunOnUi(() =>
            {
                ServersChanged?.Invoke();
                RefreshRuntime();
            });
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving MCP configuration failed ({ex.GetType().Name}).");
            UiThreadDispatcher.RunOnUi(() => _status.Value = _loc.F("TestFail", ex.Message));
        }
    }

    private McpServerSnapshot CurrentSnapshot()
        => _manager?.GetSnapshot(_selectedId.Peek() ?? "") ?? new("Stopped", 0, null);

    private void RefreshRuntime()
    {
        McpServerSnapshot snapshot = CurrentSnapshot();
        _runtimeLine.Value = _loc.F("McpRuntime", _loc["McpState" + snapshot.State], snapshot.ToolCount);
        _lastErrorLine.Value = snapshot.LastError is { } error ? _loc.F("McpLastError", error) : "";
    }

    private McpListItem ToListItem(McpServerConfig server)
    {
        string transport = server.Transport == McpTransportType.Http ? "HTTP" : "Stdio";
        string tools = server.KnownTools.Count > 0
            ? _loc.F("McpToolCount", server.KnownTools.Count)
            : _loc["McpToolsNotLoaded"];
        string detail = $"{transport} · {tools}";
        if (!server.Enabled) detail += $" · {_loc["McpDisabledMark"]}";
        return new McpListItem(string.IsNullOrWhiteSpace(server.Name) ? "(unnamed)" : server.Name, detail);
    }

    private string ToolLibraryLine(McpServerConfig server)
        => server.KnownTools.Count == 0
            ? _loc["McpToolsUnknown"]
            : _loc.F("McpToolsKnown", server.KnownTools.Count,
                server.ToolsRefreshedAt is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "—");

    private void OnEnabledChanged(bool v) => _enabled.Value = v;
    private void OnAutoStartChanged(bool v) => _autoStart.Value = v;
    private void OnKeepAliveChanged(bool v) => _keepAlive.Value = v;
    private void OnNameChanged(string v) => _name.Value = v;
    private void SelectStdio() => _isHttp.Value = false;
    private void SelectHttp() => _isHttp.Value = true;
    private void OnCommandChanged(string v) => _command.Value = v;
    private void OnArgumentsChanged(string v) => _arguments.Value = v;
    private void OnWorkingDirChanged(string v) => _workingDir.Value = v;
    private void SelectEnvMode(int mode) => _envModeIndex.Value = mode;
    private void OnEnvVarsChanged(string v) => _envVars.Value = v;
    private void OnUrlChanged(string v) => _url.Value = v;
    private void OnHeadersChanged(string v) => _headers.Value = v;
    private void HandleTest() => _ = TestAsync();
    private void HandleStart() => _ = RunLifecycleAsync("start");
    private void HandleStop() => _ = RunLifecycleAsync("stop");
    private void HandleRestart() => _ = RunLifecycleAsync("restart");
    private void HandleRefresh() => _ = RunLifecycleAsync("refresh");

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _selectedId.Attach(ref disposables);
        _listVersion.Attach(ref disposables);
        _enabled.Attach(ref disposables);
        _autoStart.Attach(ref disposables);
        _keepAlive.Attach(ref disposables);
        _envModeIndex.Attach(ref disposables);
        _name.Attach(ref disposables);
        _isHttp.Attach(ref disposables);
        _command.Attach(ref disposables);
        _arguments.Attach(ref disposables);
        _workingDir.Attach(ref disposables);
        _envVars.Attach(ref disposables);
        _url.Attach(ref disposables);
        _headers.Attach(ref disposables);
        _status.Attach(ref disposables);
        _runtimeLine.Attach(ref disposables);
        _lastErrorLine.Attach(ref disposables);
        _runtimeBusy.Attach(ref disposables);
        _testing.Attach(ref disposables);
        _pendingDeleteId.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (_operations.IsCancellationRequested) _operations = new();
        _runtimeTimer.Start();
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void OnUnmounting()
    {
        _runtimeTimer.Stop();
        _operations.Cancel();
        base.OnUnmounting();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _runtimeTimer.Dispose();
            _operations.Dispose();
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
