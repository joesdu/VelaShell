using System.Globalization;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public sealed partial class ToolPickerView
{
    private void AddToolRows(List<PickerRow> rows, string query)
    {
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var disabled = ParseNameSet(_settings.DisabledBuiltinTools);
        var builtin = new List<PickerRow>();
        foreach (var category in AgentToolbox.Catalog.GroupBy(t => ToolIcons.KindOf(t.Name)))
        {
            string label = _loc[ToolIcons.LabelKey(category.Key)];
            bool all = Matches(label);
            bool MatchTool(string name, string description) => all || Matches(name) || Matches(description);
            if (!all && !category.Any(t => MatchTool(t.Name, t.Description))) continue;

            string key = "builtin:" + category.Key;
            bool expanded = query.Length > 0 || _expanded.GetValueOrDefault(key);
            // 搜索只收窄可见的子项，整组计数和批量开关仍针对完整类别。
            int total = category.Count();
            int enabled = category.Count(t => !disabled.Contains(t.Name));
            builtin.Add(new PickerRow(key, label, string.Join(", ", category.Select(t => t.Name)), RowKind.Group,
                enabled == total ? true : enabled == 0 ? false : null, $"{enabled}/{total}", expanded));
            if (!expanded) continue;
            foreach (var tool in category.Where(t => MatchTool(t.Name, t.Description)))
            {
                builtin.Add(new PickerRow("tool:" + tool.Name, tool.Name, tool.Description, RowKind.Tool,
                    !disabled.Contains(tool.Name), ReadOnly: tool.ReadOnly));
            }
        }
        AddSection(rows, "section:builtin", _loc["ToolsBuiltin"], builtin, query);

        var mcp = new List<PickerRow>();
        foreach (McpServerConfig server in _settings.McpServers)
        {
            string name = ServerName(server);
            bool all = Matches(name);
            bool MatchTool(McpToolInfo tool) => all || Matches(tool.Name) || Matches(tool.Description);
            if (!all && !server.KnownTools.Any(MatchTool)) continue;
            string key = "mcp:" + server.Id;
            bool expanded = query.Length > 0 || _expanded.GetValueOrDefault(key);
            var off = ParseNameSet(server.DisabledTools);
            int total = server.KnownTools.Count;
            string? count = total == 0 ? null : $"{server.KnownTools.Count(t => !off.Contains(t.Name))}/{total}";
            mcp.Add(new PickerRow(key, name, ServerDetail(server), RowKind.Group, server.Enabled, count, expanded,
                ActionLabel: _loc["RefreshTools"]));
            if (!expanded) continue;
            if (total == 0) mcp.Add(new PickerRow("hint:" + server.Id, _loc["ToolsNotLoaded"], Kind: RowKind.Hint));
            foreach (McpToolInfo tool in server.KnownTools.Where(MatchTool))
            {
                mcp.Add(new PickerRow($"mcptool:{server.Id}:{tool.Name}", tool.Name, tool.Description, RowKind.Tool,
                    !off.Contains(tool.Name), ReadOnly: tool.ReadOnly));
            }
        }
        AddSection(rows, "section:mcp", "MCP", mcp, query);
    }

    private void AddSection(List<PickerRow> rows, string key, string label, List<PickerRow> items, string query)
    {
        if (items.Count == 0) return;
        bool expanded = query.Length > 0 || _expanded.GetValueOrDefault(key, true);
        int count = items.Count(r => r.Kind is RowKind.Group or RowKind.Source);
        rows.Add(new PickerRow(key, label, Kind: RowKind.Section, Count: count.ToString(CultureInfo.InvariantCulture), Expanded: expanded));
        if (expanded) rows.AddRange(items);
    }

    private void ToggleExpanded(PickerRow row)
    {
        if (!string.IsNullOrWhiteSpace(_search.Peek())) return;
        _expanded[row.Key] = !row.Expanded;
        _foldRevision.Value = _foldRevision.Peek() + 1;
    }

    private string ServerName(McpServerConfig server) => string.IsNullOrWhiteSpace(server.Name) ? _loc["Unnamed"] : server.Name;
    private static string Transport(McpServerConfig server) => server.Transport == McpTransportType.Http ? "HTTP" : "Stdio";

    private string ServerDetail(McpServerConfig server)
    {
        string tools = server.KnownTools.Count > 0 ? _loc.F("McpToolCount", server.KnownTools.Count) : _loc["McpToolsNotLoaded"];
        string detail = $"{Transport(server)} · {tools}";
        return server.Enabled ? detail : $"{detail} · {_loc["McpDisabledMark"]}";
    }

    private async Task RefreshToolsAsync(string key)
    {
        if (_refreshing.Peek().Length > 0 || _settings.McpServers.Find(s => "mcp:" + s.Id == key) is not { } server) return;
        CancellationToken token = _lifetime.Token;
        _refreshing.Value = key;
        _status.Value = _loc["RefreshingTools"];
        try
        {
            var tools = await McpManager.RefreshToolsAsync(server, token);
            await UiThreadDispatcher.InvokeAsync(async () =>
            {
                if (!_settings.McpServers.Contains(server)) return;
                server.KnownTools = [.. tools];
                server.ToolsRefreshedAt = DateTimeOffset.UtcNow;
                await _persist();
                if (token.IsCancellationRequested) return;
                Rebuild();
                _status.Value = _loc.F("ToolsRefreshed", ServerName(server), tools.Count);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _context.Log.Warn($"Refreshing MCP tools failed ({ex.GetType().Name}).");
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (!token.IsCancellationRequested) _status.Value = _loc.F("TestFail", ex.Message);
            });
        }
        finally
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (!token.IsCancellationRequested) _refreshing.Value = "";
            });
        }
    }
}
