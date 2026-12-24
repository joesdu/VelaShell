using System.Globalization;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat.Extensions;
using VelaShell.Plugin.Ai.Chat.Memory;
using VelaShell.Plugin.Ai.Chat.Skills;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>配置工具：左侧分节导航，工具页按内置类别和 MCP 服务器折叠。</summary>
public sealed partial class ToolPickerView
{
    internal enum Page
    {
        Extensions,
        McpServers,
        Skills,
        Memory,
        Tools
    }

    internal enum RowKind { Section, Group, Tool, Source, Hint }

    internal sealed record PickerRow(
        string Key, string Title, string Subtitle = "", RowKind Kind = RowKind.Source,
        bool? Enabled = null, string? Count = null, bool Expanded = false,
        bool ReadOnly = false, string? ActionLabel = null)
    {
        public bool HasToggle => Kind == RowKind.Group || Enabled.HasValue;
    }

    private readonly Dictionary<string, bool> _expanded = new(StringComparer.Ordinal);
    private readonly ArcScopedState<int> _foldRevision = new(0);
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<string> _refreshing = new("");
    private readonly CancellationTokenSource _lifetime = new();

    private readonly IPluginContext _context;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    private readonly Func<Task> _persist;
    private readonly Action<string?> _openServerEditor;
    private readonly Func<Task>? _mcpChanged;
    private readonly ExtensionPackStore _extensions;
    private readonly MemoryStore _memories;
    private IDisposable? _themeSub;

    private readonly ArcScopedState<Page> _page = new(Page.Tools);
    private readonly ArcScopedState<string> _search = new("");
    private readonly ArcScopedState<int> _revision = new(0);

    public ToolPickerView(IPluginContext context, AiSettings settings, Loc loc, Func<Task> persist,
        Action<string?> openServerEditor, Func<Task>? mcpChanged = null)
    {
        _context = context;
        _settings = settings;
        _loc = loc;
        _persist = persist;
        _openServerEditor = openServerEditor;
        _mcpChanged = mcpChanged;
        _extensions = new ExtensionPackStore(context.DataDirectory);
        _memories = MemoryStore.For(context.DataDirectory);
        _themeSub = AiThemeBridge.Attach(this, context.Theme, out _);
    }

    internal Page CurrentPage => _page.Value;
    public string ActivePageKey => _page.Value.ToString();
    public string SearchQuery => _search.Value;
    public string SearchPlaceholder => _loc["ToolsSearch"];
    public bool IsMcpPage => _page.Value == Page.McpServers;
    public string AddServerLabel => _loc["McpAdd"];
    public string EmptyMessage => _search.Value.Trim().Length > 0 ? _loc["ToolsNoMatch"] : _page.Value switch
    {
        Page.Extensions => _loc["ExtensionsEmpty"],
        Page.Skills => _loc.F("SkillsEmpty", SkillCatalog.UserDirectory),
        Page.Memory => _loc["MemoryEmpty"],
        Page.McpServers => _loc["McpNoServersPage"],
        _ => _loc["ToolsNoMatch"]
    };
    public string StatusLine
    {
        get
        {
            _ = _revision.Value;
            return _status.Value.Length > 0 ? _status.Value : _loc.F("ToolsSelected", CountEnabled());
        }
    }

    public string PageTitle => _page.Value switch
    {
        Page.Extensions => _loc["ExtensionsGroup"],
        Page.McpServers => _loc["McpServers"],
        Page.Skills => _loc["SkillsGroup"],
        Page.Memory => _loc["MemoryNav"],
        _ => _loc["ToolsNavTools"]
    };

    public string PageDescription => _page.Value switch
    {
        Page.Extensions => _loc["PageExtensionsDesc"],
        Page.McpServers => _loc["McpHint"],
        Page.Skills => _loc["PageSkillsDesc"],
        Page.Memory => _loc["PageMemoryDesc"],
        _ => _loc["PageToolsDesc"]
    };

    public IReadOnlyList<ArcTabItem> NavTabItems
    {
        get
        {
            _ = _revision.Value;
            return
            [
                new(nameof(Page.Extensions), _loc["ExtensionsGroup"], ArcIconName.Package, _extensions.List().Count.ToString(CultureInfo.InvariantCulture)),
                new(nameof(Page.McpServers), _loc["McpServers"], ArcIconName.Server, _settings.McpServers.Count.ToString(CultureInfo.InvariantCulture)),
                new(nameof(Page.Skills), _loc["SkillsGroup"], ArcIconName.Layers, ScanSkills().Count(s => s.IsValid).ToString(CultureInfo.InvariantCulture)),
                new(nameof(Page.Memory), _loc["MemoryNav"], ArcIconName.Brain, _memories.List().Count.ToString(CultureInfo.InvariantCulture)),
                new(nameof(Page.Tools), _loc["ToolsNavTools"], ArcIconName.Wrench, CountEnabled().ToString(CultureInfo.InvariantCulture))
            ];
        }
    }

    internal IReadOnlyList<PickerRow> Rows
    {
        get
        {
            _ = _revision.Value;
            _ = _foldRevision.Value;
            string q = _search.Value.Trim();
            bool Match(params string?[] texts) => q.Length == 0 || texts.Any(t => t?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
            var list = new List<PickerRow>();

            switch (_page.Value)
            {
                case Page.Extensions:
                    foreach (InstalledPack pack in _extensions.List())
                    {
                        string title = pack.Manifest?.Name ?? pack.Id;
                        string desc = pack.Manifest?.Description ?? "";
                        if (!Match(pack.Id, title, desc)) continue;
                        ExtensionPackState? state = _settings.ExtensionPacks.Find(s => string.Equals(s.Id, pack.Id, StringComparison.OrdinalIgnoreCase));
                        list.Add(new PickerRow("ext:" + pack.Id, title, desc, Enabled: state?.Enabled ?? true));
                    }
                    break;
                case Page.McpServers:
                    var servers = new List<PickerRow>();
                    foreach (McpServerConfig server in _settings.McpServers)
                    {
                        string name = ServerName(server);
                        if (Match(name, server.Command, server.Url))
                            servers.Add(new PickerRow("mcp:" + server.Id, name, ServerDetail(server), Enabled: server.Enabled));
                    }
                    AddSection(list, "section:servers", _loc["McpUserServers"], servers, q);
                    var fromPacks = new List<PickerRow>();
                    foreach (ActivePack pack in ExtensionRuntime.Active(_settings, _extensions))
                    {
                        foreach (McpServerConfig server in pack.Manifest.ToMcpServers(pack.Directory))
                        {
                            if (!Match(server.Name, pack.Manifest.Name)) continue;
                            string state = pack.McpApproved ? _loc.F("McpFromPack", pack.Manifest.Name) : _loc["ExtensionMcpNeedsApproval"];
                            fromPacks.Add(new PickerRow("pack:" + server.Id, ServerName(server), $"{Transport(server)} · {state}"));
                        }
                    }
                    AddSection(list, "section:packs", _loc["McpPackServers"], fromPacks, q);
                    break;
                case Page.Skills:
                    HashSet<string> disabledSkills = ParseNameSet(_settings.DisabledSkills);
                    foreach (SkillInfo skill in ScanSkills().Where(s => s.IsValid))
                    {
                        if (!Match(skill.Name, skill.Description)) continue;
                        list.Add(new PickerRow("skill:" + skill.Name, skill.Name, skill.Description, Enabled: !disabledSkills.Contains(skill.Name)));
                    }
                    break;
                case Page.Memory:
                    foreach (MemoryEntry mem in _memories.List())
                    {
                        if (!Match(mem.Id, mem.Title, mem.Content)) continue;
                        list.Add(new PickerRow("mem:" + mem.Id, mem.Title, mem.Content, ActionLabel: _loc["Delete"]));
                    }
                    break;
                default:
                    AddToolRows(list, q);
                    break;
            }
            if (list.Count == 0) list.Add(new PickerRow("empty", EmptyMessage, Kind: RowKind.Hint));
            return list;
        }
    }

    internal void ShowPage(Page page)
    {
        _page.Value = page;
        _search.Value = "";
        Rebuild();
    }

    public void Rebuild()
    {
        _status.Value = "";
        _revision.Value = _revision.Peek() + 1;
    }

    public void ToggleRow(string key, bool enabled)
    {
        if (key.StartsWith("tool:", StringComparison.Ordinal) || key.StartsWith("builtin:", StringComparison.Ordinal))
        {
            HashSet<string> disabled = ParseNameSet(_settings.DisabledBuiltinTools);
            if (key.StartsWith("builtin:", StringComparison.Ordinal))
            {
                if (!Enum.TryParse<ToolKind>(key.AsSpan("builtin:".Length), out var kind)) return;
                var names = AgentToolbox.Catalog.Where(t => ToolIcons.KindOf(t.Name) == kind).Select(t => t.Name);
                if (enabled) disabled.ExceptWith(names); else disabled.UnionWith(names);
            }
            else
            {
                string name = key["tool:".Length..];
                if (enabled) disabled.Remove(name); else disabled.Add(name);
            }
            _settings.DisabledBuiltinTools = string.Join('\n', disabled.Order(StringComparer.Ordinal));
            _ = PersistAsync(notifyMcp: false);
        }
        else if (key.StartsWith("skill:", StringComparison.Ordinal))
        {
            string name = key["skill:".Length..];
            HashSet<string> disabled = ParseNameSet(_settings.DisabledSkills);
            if (enabled) disabled.Remove(name); else disabled.Add(name);
            _settings.DisabledSkills = string.Join('\n', disabled.Order(StringComparer.Ordinal));
            _ = PersistAsync(notifyMcp: false);
        }
        else if (key.StartsWith("ext:", StringComparison.Ordinal))
        {
            string id = key["ext:".Length..];
            ExtensionPackState? state = _settings.ExtensionPacks.Find(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (state is null)
            {
                _settings.ExtensionPacks.Add(new ExtensionPackState { Id = id, Enabled = enabled });
            }
            else
            {
                state.Enabled = enabled;
            }
            _ = PersistAsync(notifyMcp: true);
        }
        else if (key.StartsWith("mcp:", StringComparison.Ordinal))
        {
            string id = key["mcp:".Length..];
            if (_settings.McpServers.FirstOrDefault(s => s.Id == id) is { } server)
            {
                server.Enabled = enabled;
                _ = PersistAsync(notifyMcp: true);
            }
        }
        else if (key.StartsWith("mcptool:", StringComparison.Ordinal))
        {
            string rest = key["mcptool:".Length..];
            int sep = rest.IndexOf(':');
            if (sep > 0)
            {
                string serverId = rest[..sep];
                string toolName = rest[(sep + 1)..];
                if (_settings.McpServers.FirstOrDefault(s => s.Id == serverId) is { } server)
                {
                    HashSet<string> disabled = ParseNameSet(server.DisabledTools);
                    if (enabled) disabled.Remove(toolName); else disabled.Add(toolName);
                    server.DisabledTools = string.Join('\n', disabled.Order(StringComparer.Ordinal));
                    _ = PersistAsync(notifyMcp: false);
                }
            }
        }
        Rebuild();
    }

    private void OpenSource(PickerRow row)
    {
        if (row.Kind == RowKind.Group) ToggleExpanded(row);
        else if (row.Key.StartsWith("mcp:", StringComparison.Ordinal)) _openServerEditor(row.Key["mcp:".Length..]);
    }

    private void TriggerRowAction(string key)
    {
        if (key.StartsWith("mcp:", StringComparison.Ordinal))
        {
            _ = RefreshToolsAsync(key);
        }
        else if (key.StartsWith("mem:", StringComparison.Ordinal))
        {
            _memories.Delete(key["mem:".Length..]);
            Rebuild();
        }
    }

    private async Task PersistAsync(bool notifyMcp)
    {
        await _persist();
        if (notifyMcp && _mcpChanged is not null)
        {
            await _mcpChanged();
        }
    }

    private IReadOnlyList<SkillInfo> ScanSkills()
        => SkillCatalog.Scan(SkillCatalog.UserDirectory, _settings.LocalWorkspaces.Where(w => w.AllowRead && w.RootPath.Length > 0).Select(w => w.RootPath));

    private int CountEnabled()
    {
        HashSet<string> disabled = ParseNameSet(_settings.DisabledBuiltinTools);
        int count = AgentToolbox.Catalog.Count(t => !disabled.Contains(t.Name));
        foreach (McpServerConfig server in _settings.McpServers.Where(s => s.Enabled))
        {
            HashSet<string> disabledTools = ParseNameSet(server.DisabledTools);
            count += server.KnownTools.Count(t => !disabledTools.Contains(t.Name));
        }
        return count;
    }

    internal static HashSet<string> ParseNameSet(string? raw)
        => new((raw ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

    private void SelectPageKey(string key)
    {
        if (Enum.TryParse(key, out Page page) && page != CurrentPage) ShowPage(page);
    }

    private void OnSearchChanged(string v) => _search.Value = v;
    private void OpenNewServer() => _openServerEditor(null);

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _page.Attach(ref disposables);
        _search.Attach(ref disposables);
        _revision.Attach(ref disposables);
        _foldRevision.Attach(ref disposables);
        _status.Attach(ref disposables);
        _refreshing.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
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
