using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat.Extensions;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>服务器列表里的一行。</summary>
/// <param name="Name">服务器名(空的话给个占位,免得列表里出现一行空白)。</param>
/// <param name="Detail">副标题:传输方式 · 工具库状态,停用的另标一下 —— 光一个名字看不出这些。</param>
public sealed record McpListItem(string Name, string Detail);

/// <summary>
/// MCP 服务器的增删改查,自己占一个窗口(入口是「配置工具」标题行右侧的 ⚙)。
/// </summary>
/// <remarks>
/// 不放在设置页:配好一台服务器,下一步必然是挑它的哪些工具给模型用,而那份勾选列表就在
/// 点开本窗口的那个页面上 —— 改完这边会回调过去当场重建它。也不压在那份列表<b>上面</b>:
/// 这是一整套左列表右表单,叠上去会把勾选那一页挤得没法看。
/// </remarks>
public partial class McpServersView : UserControl
{
    private static readonly string[] TransportLabels = ["Stdio (local process)", "HTTP (remote)"];

    private readonly IPluginContext _context;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly Func<Task> _persist;
    private bool _loading;
    private McpServerConfig? _pendingDelete;
    private readonly McpManager? _manager;
    private readonly Func<IReadOnlyList<LocalWorkspace>>? _workspaces;
    private readonly DispatcherTimer _runtimeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _runtimeBusy;
    private CancellationTokenSource _operations = new();

    /// <summary>服务器集合或它的工具库变了 —— 下方的勾选列表要跟着重建。</summary>
    public event Action? ServersChanged;

    /// <param name="context">插件上下文(只用来记日志)。</param>
    /// <param name="settings">面板共享的设置实例;直接改它。</param>
    /// <param name="loc">多语言文案。</param>
    /// <param name="persist">落盘。</param>
    /// <param name="manager">聊天正在使用的 MCP 管理器。</param>
    /// <param name="workspaces">当前聊天授权的工作区。</param>
    public McpServersView(IPluginContext context, AiSettings settings, Loc loc, Func<Task> persist,
        McpManager? manager = null, Func<IReadOnlyList<LocalWorkspace>>? workspaces = null)
    {
        _context = context;
        _settings = settings;
        _loc = loc;
        _persist = persist;
        _manager = manager;
        _workspaces = workspaces;
        InitializeComponent();
        ApplyLoc();

        McpTransportCombo.ItemsSource = TransportLabels;
        McpList.SelectionChanged += (_, _) => LoadEditor();
        McpTransportCombo.SelectionChanged += (_, _) => UpdateTransportPanels();
        McpAddButton.Click += OnAddClick;
        McpSaveButton.Click += OnSaveClick;
        McpDeleteButton.Click += OnDeleteClick;
        McpTestButton.Click += OnTestClick;
        McpStartButton.Click += async (_, _) => await RunLifecycleAsync("start");
        McpStopButton.Click += async (_, _) => await RunLifecycleAsync("stop");
        McpRestartButton.Click += async (_, _) => await RunLifecycleAsync("restart");
        McpRefreshButton.Click += async (_, _) => await RunLifecycleAsync("refresh");
        _runtimeTimer.Tick += (_, _) => RefreshRuntime();
        AttachedToVisualTree += (_, _) =>
        {
            if (_operations.IsCancellationRequested) _operations = new();
            _runtimeTimer.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _runtimeTimer.Stop();
            _operations.Cancel();
        };

        ReloadList(_settings.McpServers.Count > 0 ? 0 : -1);
    }

    /// <summary>语言切换时调用。</summary>
    public void ApplyLoc()
    {
        McpHintText.Text = _loc["McpHint"];
        McpAddText.Text = _loc["Add"];
        McpEmptyText.Text = _loc["McpNoServers"];
        McpNoSelectionText.Text = _loc["McpNoSelection"];
        McpStdioHintText.Text = _loc["McpStdioHint"];
        McpHttpHintText.Text = _loc["McpHttpHint"];
        McpEnabledCheck.Content = _loc["McpEnabled"];
        McpNameLabel.Text = _loc["Name"];
        McpTransportLabel.Text = _loc["McpTransport"];
        McpCommandLabel.Text = _loc["McpCommand"];
        McpArgumentsLabel.Text = _loc["McpArguments"];
        McpWorkingDirLabel.Text = _loc["McpWorkingDir"];
        McpWorkingDirHintText.Text = _loc.F("McpWorkingDirHint", McpWorkspace.DefaultDirectory);
        McpEnvLabel.Text = _loc["McpEnv"];
        McpUrlLabel.Text = _loc["McpUrl"];
        McpHeadersLabel.Text = _loc["McpHeaders"];
        McpSaveText.Text = _loc["Save"];
        McpTestText.Text = _loc["Test"];
        UpdateDeleteLabel();
        McpStartButton.Content = _loc["McpStart"];
        McpStopButton.Content = _loc["McpStop"];
        McpRestartButton.Content = _loc["McpRestart"];
        McpRefreshButton.Content = _loc["McpRefreshRuntime"];
        McpAutoStartCheck.Content = _loc["McpAutoStart"];
        McpKeepAliveCheck.Content = _loc["McpKeepAlive"];
        McpEnvironmentModeLabel.Text = _loc["McpEnvironmentMode"];
        int environmentMode = McpEnvironmentModeCombo.SelectedIndex;
        McpEnvironmentModeCombo.ItemsSource = new[]
        {
            _loc["McpEnvironmentMinimal"], _loc["McpEnvironmentNone"], _loc["McpEnvironmentAll"]
        };
        McpEnvironmentModeCombo.SelectedIndex = Math.Max(0, environmentMode);
        RefreshRuntime();
    }

    private McpServerConfig? Selected
        => McpList.SelectedIndex >= 0 && McpList.SelectedIndex < _settings.McpServers.Count
            ? _settings.McpServers[McpList.SelectedIndex]
            : null;

    /// <summary>
    /// 选中某台服务器。「配置工具」左栏点某一行时会带着 id 进来 ——
    /// 那边只摆一份概览,真要改还是回到这张表单。
    /// </summary>
    /// <param name="serverId">服务器 id;找不到就保持当前选中不动。</param>
    public void Select(string serverId)
    {
        int index = _settings.McpServers.FindIndex(s => s.Id == serverId);
        if (index >= 0)
        {
            McpList.SelectedIndex = index;
        }
    }

    /// <summary>直接进入"新增一台"的状态(「配置工具」左栏的「新增服务器」走这里)。</summary>
    public void BeginAdd() => OnAddClick(null, new RoutedEventArgs());

    private void ReloadList(int selectIndex)
    {
        McpList.ItemsSource = _settings.McpServers.Select(ToListItem).ToList();
        McpEmptyText.IsVisible = _settings.McpServers.Count == 0;
        McpList.SelectedIndex = Math.Min(selectIndex, _settings.McpServers.Count - 1);
        if (McpList.SelectedIndex < 0)
        {
            LoadEditor();
        }
    }

    /// <summary>列表里的一行:名字 + "传输方式 · 工具库状态"。</summary>
    private McpListItem ToListItem(McpServerConfig server)
    {
        string transport = server.Transport == McpTransportType.Http ? "HTTP" : "Stdio";
        string tools = server.KnownTools.Count > 0
            ? _loc.F("McpToolCount", server.KnownTools.Count)
            : _loc["McpToolsNotLoaded"];
        string detail = $"{transport} · {tools}";
        if (!server.Enabled)
        {
            detail += $" · {_loc["McpDisabledMark"]}";
        }
        return new McpListItem(string.IsNullOrWhiteSpace(server.Name) ? "(unnamed)" : server.Name, detail);
    }

    private void UpdateDeleteLabel() => McpDeleteText.Text = _pendingDelete is null ? _loc["Delete"] : _loc["ConfirmClear"];

    private void LoadEditor()
    {
        _pendingDelete = null;
        UpdateDeleteLabel();
        _loading = true;
        try
        {
            McpServerConfig? server = Selected;
            McpEnabledCheck.IsChecked = server?.Enabled ?? false;
            McpAutoStartCheck.IsChecked = server?.AutoStart ?? true;
            McpKeepAliveCheck.IsChecked = server?.KeepAlive ?? true;
            McpEnvironmentModeCombo.SelectedIndex = (int)(server?.EnvironmentInheritMode ?? McpEnvironmentInheritMode.Minimal);
            McpNameBox.Text = server?.Name ?? "";
            McpTransportCombo.SelectedIndex = server is null ? -1 : (int)server.Transport;
            McpCommandBox.Text = server?.Command ?? "";
            McpArgumentsBox.Text = server?.Arguments ?? "";
            McpWorkingDirBox.Text = server?.WorkingDirectory ?? "";
            McpEnvBox.Text = server?.EnvironmentVariables ?? "";
            McpUrlBox.Text = server?.Url ?? "";
            McpHeadersBox.Text = server?.Headers ?? "";
            // 没选中就整张卡片收起来,不摆一堆灰着的空框
            McpForm.IsVisible = server is not null;
            McpNoSelectionText.IsVisible = server is null;
            if (server is not null)
            {
                McpTitleText.Text = string.IsNullOrWhiteSpace(server.Name) ? "(unnamed)" : server.Name;
                McpToolsText.Text = ToolLibraryLine(server);
                McpStatusText.Text = "";
            }
            UpdateTransportPanels();
            RefreshRuntime();
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>卡片头那行:工具库拉过没有、几个、什么时候拉的。</summary>
    private string ToolLibraryLine(McpServerConfig server)
        => server.KnownTools.Count == 0
            ? _loc["McpToolsUnknown"]
            : _loc.F("McpToolsKnown", server.KnownTools.Count,
                server.ToolsRefreshedAt is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "—");

    private void UpdateTransportPanels()
    {
        bool http = McpTransportCombo.SelectedIndex == (int)McpTransportType.Http;
        McpStdioPanel.IsVisible = !http;
        McpHttpPanel.IsVisible = http;
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        _settings.McpServers.Add(new McpServerConfig
        {
            Name = $"server-{_settings.McpServers.Count + 1}",
            Command = "npx"
        });
        ReloadList(_settings.McpServers.Count - 1);
        SaveAndNotify();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_loading || Selected is not { } server)
        {
            return;
        }
        ApplyForm(server);
        ReloadList(McpList.SelectedIndex);
        McpStatusText.Text = _loc["Saved"];
        SaveAndNotify();
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } server)
        {
            return;
        }
        if (!ReferenceEquals(_pendingDelete, server))
        {
            _pendingDelete = server;
            UpdateDeleteLabel();
            return;
        }
        int index = McpList.SelectedIndex;
        _settings.McpServers.RemoveAt(index);
        ReloadList(Math.Max(0, index - 1));
        McpStatusText.Text = "";
        SaveAndNotify();
    }

    private void OnTestClick(object? sender, RoutedEventArgs e) => _ = TestAsync();

    private void RefreshRuntime()
    {
        McpServerSnapshot snapshot = _manager?.GetSnapshot(Selected?.Id ?? "") ?? new("Stopped", 0, null);
        McpRuntimeText.Text = _loc.F("McpRuntime", _loc["McpState" + snapshot.State], snapshot.ToolCount);
        McpLastErrorText.Text = snapshot.LastError is { } error ? _loc.F("McpLastError", error) : "";
        bool available = _manager is not null && Selected is not null && !_runtimeBusy;
        McpStartButton.IsEnabled = available && Selected?.Enabled == true && snapshot.State is "Stopped" or "Failed";
        McpStopButton.IsEnabled = _manager is not null && Selected is not null && snapshot.State is "Starting" or "Ready" or "Degraded";
        McpRestartButton.IsEnabled = available && Selected?.Enabled == true;
        McpRefreshButton.IsEnabled = available && snapshot.State is "Ready" or "Degraded";
    }

    private async Task RunLifecycleAsync(string operation)
    {
        if (_manager is null || Selected is not { } server)
        {
            return;
        }
        _runtimeBusy = true;
        CancellationToken token = _operations.Token;
        RefreshRuntime();
        try
        {
            if (operation == "stop")
            {
                await _manager.StopAsync(server.Id);
            }
            else if (operation == "refresh")
            {
                server.KnownTools = [.. await _manager.RefreshServerToolsAsync(server.Id, token)];
                server.ToolsRefreshedAt = DateTimeOffset.UtcNow;
                await _persist();
                ServersChanged?.Invoke();
            }
            else
            {
                if (operation == "restart")
                    await _manager.RestartAsync(server, token, _workspaces?.Invoke());
                else
                    await _manager.StartAsync(server, token, _workspaces?.Invoke());
            }
            if (Selected?.Id == server.Id)
            {
                McpToolsText.Text = ToolLibraryLine(server);
                McpStatusText.Text = "";
            }
        }
        catch (OperationCanceledException)
        {
            if (Selected?.Id == server.Id) McpStatusText.Text = _loc["McpStateStopped"];
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"MCP lifecycle operation failed ({ex.GetType().Name}).");
            if (Selected?.Id == server.Id) McpStatusText.Text = _loc.F("TestFail", ex.Message);
        }
        finally
        {
            _runtimeBusy = false;
            RefreshRuntime();
        }
    }

    /// <summary>
    /// 连一次并把工具库<b>顺手拉下来</b>存进配置 —— 连接都建好了,
    /// 再让用户去下面每台服务器上点一次"更新工具库"纯属多此一举。
    /// </summary>
    private async Task TestAsync()
    {
        if (Selected is not { } server)
        {
            return;
        }
        // 用表单当前值(可能还没保存)去连
        var candidate = new McpServerConfig { Id = server.Id };
        ApplyForm(candidate);
        McpTestButton.IsEnabled = false;
        McpStatusText.Text = _loc["Testing"];
        try
        {
            IReadOnlyList<McpToolInfo> tools = await McpManager.RefreshToolsAsync(candidate, CancellationToken.None);
            // 等待期间用户可能已经切走了,别把结果按到别人头上
            if (Selected?.Id == server.Id)
            {
                server.KnownTools = [.. tools];
                server.ToolsRefreshedAt = DateTimeOffset.UtcNow;
                // 只刷卡片上那一行,不整表重载:重载会走 SelectionChanged 把表单按已存的值重读一遍,
                // 而「测试」本来就允许拿没保存的表单值去连 —— 那样会把用户刚敲的东西冲掉。
                // 左边列表里的工具数下次保存/增删时自然跟上。
                McpToolsText.Text = ToolLibraryLine(server);
                SaveAndNotify();
            }
            string names = string.Join(", ", tools.Select(t => t.Name));
            McpStatusText.Text = _loc.F("McpTestOk", tools.Count, names.Length > 200 ? names[..200] + "…" : names);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Testing MCP server '{server.Name}' failed: {ex.Message}");
            McpStatusText.Text = _loc.F("TestFail", ex.Message);
        }
        finally
        {
            McpTestButton.IsEnabled = Selected is not null;
        }
    }

    /// <summary>把表单当前值写入目标配置(保存与测试共用)。</summary>
    private void ApplyForm(McpServerConfig target)
    {
        target.Enabled = McpEnabledCheck.IsChecked == true;
        target.AutoStart = McpAutoStartCheck.IsChecked == true;
        target.KeepAlive = McpKeepAliveCheck.IsChecked == true;
        target.EnvironmentInheritMode = (McpEnvironmentInheritMode)Math.Max(0, McpEnvironmentModeCombo.SelectedIndex);
        target.Name = McpNameBox.Text?.Trim() ?? "";
        target.Transport = McpTransportCombo.SelectedIndex == (int)McpTransportType.Http
            ? McpTransportType.Http
            : McpTransportType.Stdio;
        target.Command = McpCommandBox.Text?.Trim() ?? "";
        target.Arguments = McpArgumentsBox.Text?.Trim() ?? "";
        target.WorkingDirectory = McpWorkingDirBox.Text?.Trim() ?? "";
        target.EnvironmentVariables = McpEnvBox.Text ?? "";
        target.Url = McpUrlBox.Text?.Trim() ?? "";
        target.Headers = McpHeadersBox.Text ?? "";
        // DisabledTools 不在这儿写:那是下方勾选列表的结果,这里跟着回写就会拿旧值盖掉刚勾的状态。
    }

    private async void SaveAndNotify()
    {
        try
        {
            await _persist();
            // 带上生效扩展包的服务器:只传手工配置的,扩展包的连接会被当成「已删除」关掉
            if (_manager is not null)
            {
                IReadOnlyList<ActivePack> packs = ExtensionRuntime.Active(_settings, new ExtensionPackStore(_context.DataDirectory));
                await _manager.ReconcileAsync(ExtensionRuntime.McpServers(_settings, packs));
            }
            ServersChanged?.Invoke();
            RefreshRuntime();
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Saving MCP configuration failed ({ex.GetType().Name}).");
            McpStatusText.Text = _loc.F("TestFail", ex.Message);
        }
    }
}
