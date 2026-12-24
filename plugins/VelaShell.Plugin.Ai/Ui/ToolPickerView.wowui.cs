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

/// <summary>
/// Tool, MCP Server, Skill, Memory, and Extension Pack manager built with <see cref="ArcTabs"/> and <see cref="ArcSwitch"/>.
/// </summary>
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

    internal sealed record PickerRow(
        string Key,
        string Title,
        string Subtitle,
        ArcIconName Icon,
        bool HasToggle,
        bool Enabled,
        string? ActionLabel = null);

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
    public string AddServerLabel => _loc["Add"];
    public string EmptyMessage => _search.Value.Trim().Length > 0 ? _loc["ToolsNoMatch"] : _loc["McpNoServers"];
    public string StatusLine => _loc.F("ToolsSelected", CountEnabled());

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
                        list.Add(new PickerRow("ext:" + pack.Id, title, desc, ArcIconName.Package,
                            true, state?.Enabled ?? true));
                    }
                    break;
                case Page.McpServers:
                    foreach (McpServerConfig server in _settings.McpServers)
                    {
                        if (!Match(server.Name, server.Command, server.Url)) continue;
                        string sub = server.Transport == McpTransportType.Http ? server.Url : server.Command;
                        list.Add(new PickerRow("mcp:" + server.Id, server.Name, sub, ArcIconName.Server,
                            true, server.Enabled, _loc["Settings"]));
                    }
                    break;
                case Page.Skills:
                    HashSet<string> disabledSkills = ParseNameSet(_settings.DisabledSkills);
                    foreach (SkillInfo skill in ScanSkills().Where(s => s.IsValid))
                    {
                        if (!Match(skill.Name, skill.Description)) continue;
                        list.Add(new PickerRow("skill:" + skill.Name, skill.Name, skill.Description, ArcIconName.Layers,
                            true, !disabledSkills.Contains(skill.Name)));
                    }
                    break;
                case Page.Memory:
                    foreach (MemoryEntry mem in _memories.List())
                    {
                        if (!Match(mem.Id, mem.Title, mem.Content)) continue;
                        list.Add(new PickerRow("mem:" + mem.Id, mem.Title, mem.Content, ArcIconName.Brain,
                            false, true, _loc["Delete"]));
                    }
                    break;
                default:
                    HashSet<string> disabledBuiltin = ParseNameSet(_settings.DisabledBuiltinTools);
                    foreach ((string Name, string Description, bool _) tool in AgentToolbox.Catalog)
                    {
                        if (!Match(tool.Name, tool.Description)) continue;
                        list.Add(new PickerRow("tool:" + tool.Name, tool.Name, tool.Description, ToolIcons.ArcIcon(tool.Name),
                            true, !disabledBuiltin.Contains(tool.Name)));
                    }
                    foreach (McpServerConfig server in _settings.McpServers.Where(s => s.Enabled))
                    {
                        HashSet<string> disabledTools = ParseNameSet(server.DisabledTools);
                        foreach (McpToolInfo tool in server.KnownTools)
                        {
                            if (!Match(server.Name, tool.Name, tool.Description)) continue;
                            list.Add(new PickerRow($"mcptool:{server.Id}:{tool.Name}", $"{server.Name} · {tool.Name}", tool.Description,
                                ArcIconName.Wrench, true, !disabledTools.Contains(tool.Name)));
                        }
                    }
                    break;
            }
            return list;
        }
    }

    internal void ShowPage(Page page)
    {
        _page.Value = page;
        _search.Value = "";
        Rebuild();
    }

    public void Rebuild() => _revision.Value = _revision.Peek() + 1;

    public void ToggleRow(string key, bool enabled)
    {
        if (key.StartsWith("tool:", StringComparison.Ordinal))
        {
            string name = key["tool:".Length..];
            HashSet<string> disabled = ParseNameSet(_settings.DisabledBuiltinTools);
            if (enabled) disabled.Remove(name); else disabled.Add(name);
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

    private void TriggerRowAction(string key)
    {
        if (key.StartsWith("mcp:", StringComparison.Ordinal))
        {
            _openServerEditor(key["mcp:".Length..]);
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
        if (Enum.TryParse(key, out Page page)) ShowPage(page);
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
