using System.Text;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Detailed context window breakdown view (System, Tools, MCP servers, Summary, Messages, and actionable insights)
/// built with <see cref="ArcContextWindow"/> and <see cref="ArcAlert"/>.
/// </summary>
public sealed partial class ContextDetailView
{
    private const int MaxInsights = 4;
    private const int ToolRows = 8;
    private const int McpToolRows = 3;

    internal sealed record InsightRow(string Key, string Text, bool Warn);
    internal sealed record DetailItemRow(string Key, string Label, string TokensText, bool IsHeading);
    internal sealed record DetailGroupRow(
        string Key,
        string Title,
        string Subtitle,
        string TokensText,
        string PercentText,
        bool Expanded,
        IReadOnlyList<DetailItemRow> Items);
    internal sealed record StatRow(string Key, string Label, string Value);

    private readonly Loc _loc;
    private readonly Dictionary<string, bool> _expanded = new(StringComparer.Ordinal)
    {
        ["messages"] = true,
        ["mcp"] = true
    };
    private readonly ArcScopedState<UsageFigures?> _figures = new(null);
    private readonly ArcScopedState<int> _expandVersion = new(0);
    private IDisposable? _themeSub;
    private string _plain = "";

    public ContextDetailView(Loc loc, IHostThemeApi? themeApi = null)
    {
        _loc = loc;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    public string TitleText => _loc["ContextDetailTitle"];
    public string EmptyBreakdownText => _loc["ContextDetailEmpty"];
    public string EstimateNoteText => _loc["ContextEstimateNote"];
    public string ModelName => _figures.Value?.Model ?? "";

    private ContextUsage? CurrentUsage => _figures.Value is { } f ? new ContextUsage(f) : null;

    public string TotalLabel => CurrentUsage is { } u
        ? (u.Window > 0 ? $"{u.Estimate}{u.Used:N0} / {u.Window:N0}" : $"{u.Estimate}{u.Used:N0}")
        : "0";

    public bool ShowBar => CurrentUsage is { } u && (u.Window > 0 || u.Slices.Count > 0);
    public bool HasBreakdown => CurrentUsage?.Breakdown is not null;
    public bool NearCompaction => CurrentUsage?.NearCompaction == true;
    public string CaptionText => CurrentUsage is { } u ? UsageDetailView.ContextCaption(u, _loc) : "";
    public string WindowWarningText => _figures.Value?.WindowWarning ?? "";

    public int MaxTokensInt => CurrentUsage is { } u ? (int)Math.Clamp(u.Window > 0 ? u.Window : Math.Max(1, u.Used), 1, int.MaxValue) : 1;
    public int SystemTokensInt => SliceTokens(ContextSlice.System) + SliceTokens(ContextSlice.Summary);
    public int HistoryTokensInt => SliceTokens(ContextSlice.Messages);
    public int ToolTokensInt => SliceTokens(ContextSlice.Tools) + SliceTokens(ContextSlice.Mcp);
    public int ResponseTokensInt => CurrentUsage is { } u ? (int)Math.Clamp(u.Reserve, 0, int.MaxValue) : 0;

    internal IReadOnlyList<InsightRow> InsightRows
    {
        get
        {
            if (_figures.Value is not { } f || CurrentUsage is not { } u) return [];
            List<(string Text, bool Warn)> raw = Insights(u, f);
            var list = new List<InsightRow>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                list.Add(new InsightRow($"ins-{i}", raw[i].Text, raw[i].Warn));
            }
            return list;
        }
    }

    internal IReadOnlyList<DetailGroupRow> BreakdownGroups
    {
        get
        {
            _ = _expandVersion.Value;
            if (CurrentUsage is not { Breakdown: { } b } u) return [];
            var groups = new List<DetailGroupRow>();
            if (b.Messages > 0)
            {
                var items = new List<DetailItemRow>();
                foreach (ContextPart part in Enum.GetValues<ContextPart>())
                {
                    int raw = b.Parts.GetValueOrDefault(part);
                    if (raw > 0)
                    {
                        items.Add(new DetailItemRow($"msg-{part}", _loc["ContextPart" + part], u.Estimate + ChatFormatting.Compact(u.Scale(raw)), false));
                    }
                }
                if (b.Largest.Count > 0)
                {
                    items.Add(new DetailItemRow("msg-largest-head", _loc["ContextLargest"], "", true));
                    for (int i = 0; i < b.Largest.Count; i++)
                    {
                        ContextLargeItem item = b.Largest[i];
                        items.Add(new DetailItemRow($"msg-large-{i}", $"{_loc["ContextPart" + item.Part]} · {item.Label}",
                            u.Estimate + ChatFormatting.Compact(u.Scale(item.Tokens)), false));
                    }
                }
                groups.Add(MakeGroup("messages", u, ContextSlice.Messages, _loc.F("ContextMessagesSub", b.MessageCount), items));
            }
            if (b.BuiltinTools.Count > 0)
            {
                var items = new List<DetailItemRow>();
                foreach (ContextEntry tool in b.BuiltinTools.Take(ToolRows))
                {
                    items.Add(new DetailItemRow($"tool-{tool.Name}", tool.Name, u.Estimate + ChatFormatting.Compact(u.Scale(tool.Tokens)), false));
                }
                if (b.BuiltinTools.Count > ToolRows)
                {
                    long rest = u.Scale(b.BuiltinTools.Skip(ToolRows).Sum(t => t.Tokens));
                    items.Add(new DetailItemRow("tool-more", _loc.F("ContextMoreItems", b.BuiltinTools.Count - ToolRows),
                        u.Estimate + ChatFormatting.Compact(rest), false));
                }
                groups.Add(MakeGroup("tools", u, ContextSlice.Tools, _loc.F("ContextToolsSub", b.BuiltinTools.Count), items));
            }
            if (b.McpServers.Count > 0)
            {
                var items = new List<DetailItemRow>();
                int idx = 0;
                foreach (McpServerShare server in b.McpServers)
                {
                    string calls = server.Calls == 0 ? _loc["ContextMcpUnused"] : _loc.F("ContextMcpCalls", server.Calls);
                    items.Add(new DetailItemRow($"mcp-{idx++}", $"{server.Name} · {_loc.F("ContextToolsSub", server.Tools.Count)} · {calls}",
                        u.Estimate + ChatFormatting.Compact(u.Scale(server.Tokens)), false));
                    foreach (ContextEntry tool in server.Tools.Take(McpToolRows))
                    {
                        items.Add(new DetailItemRow($"mcp-{idx++}", "    " + tool.Name,
                            u.Estimate + ChatFormatting.Compact(u.Scale(tool.Tokens)), false));
                    }
                    if (server.Tools.Count > McpToolRows)
                    {
                        long rest = u.Scale(server.Tools.Skip(McpToolRows).Sum(t => t.Tokens));
                        items.Add(new DetailItemRow($"mcp-{idx++}", "    " + _loc.F("ContextMoreItems", server.Tools.Count - McpToolRows),
                            u.Estimate + ChatFormatting.Compact(rest), false));
                    }
                }
                string sub = _loc.F("ContextMcpSub", b.McpServers.Count, b.McpServers.Sum(s => s.Tools.Count));
                groups.Add(MakeGroup("mcp", u, ContextSlice.Mcp, sub, items));
            }
            if (b.Summary > 0)
            {
                groups.Add(MakeGroup("summary", u, ContextSlice.Summary, _loc["ContextSummarySub"], []));
            }
            if (b.System > 0)
            {
                groups.Add(MakeGroup("system", u, ContextSlice.System, "", []));
            }
            return groups;
        }
    }

    internal IReadOnlyList<StatRow> SessionStats
    {
        get
        {
            if (_figures.Value is not { } f || CurrentUsage is not { } u) return [];
            var stats = new List<StatRow>
            {
                new("in", _loc["UsageInput"], u.Estimate + ChatFormatting.Compact(f.TotalInput)),
                new("out", _loc["UsageOutput"], u.Estimate + ChatFormatting.Compact(f.TotalOutput))
            };
            if (f.TotalReasoning > 0)
            {
                stats.Add(new("reason", _loc["UsageReasoning"], ChatFormatting.Compact(f.TotalReasoning)));
            }
            if (f.Cost is { } cost)
            {
                stats.Add(new("cost", _loc["UsageCostLabel"], ChatPanelView.FormatCost(cost)));
            }
            return stats;
        }
    }

    public override string ToString() => _plain;

    internal void Update(UsageFigures f)
    {
        _figures.Value = f;
        _plain = BuildPlainText(f);
    }

    public void ToggleGroup(string key)
    {
        _expanded[key] = !_expanded.GetValueOrDefault(key);
        _expandVersion.Value = _expandVersion.Peek() + 1;
    }

    private DetailGroupRow MakeGroup(string key, ContextUsage u, ContextSlice slice, string sub, IReadOnlyList<DetailItemRow> items)
    {
        long tokens = u.Slices.FirstOrDefault(s => s.Slice == slice).Tokens;
        return new DetailGroupRow(
            key,
            _loc[UsageVisuals.NameKey(slice)],
            sub,
            u.Estimate + ChatFormatting.Compact(tokens),
            u.PercentOf(tokens),
            _expanded.GetValueOrDefault(key),
            items);
    }

    private string BuildPlainText(UsageFigures f)
    {
        var u = new ContextUsage(f);
        var plain = new StringBuilder();
        string total = u.Window > 0 ? $"{u.Estimate}{u.Used:N0} / {u.Window:N0}" : $"{u.Estimate}{u.Used:N0}";
        plain.AppendLine($"{_loc["ContextDetailTitle"]}: {total}");
        plain.AppendLine(UsageDetailView.ContextCaption(u, _loc));
        if (f.WindowWarning.Length > 0) plain.AppendLine(f.WindowWarning);
        foreach ((string text, _) in Insights(u, f)) plain.AppendLine("• " + text);
        if (u.Breakdown is not { } b)
        {
            plain.AppendLine(_loc["ContextDetailEmpty"]);
        }
        else
        {
            foreach ((ContextSlice slice, long tokens) in u.Slices)
            {
                plain.AppendLine($"{_loc[UsageVisuals.NameKey(slice)]}: {tokens:N0}{(u.Window > 0 ? " (" + u.PercentOf(tokens) + ")" : "")}");
            }
            foreach (McpServerShare server in b.McpServers)
            {
                string calls = server.Calls == 0 ? _loc["ContextMcpUnused"] : _loc.F("ContextMcpCalls", server.Calls);
                plain.AppendLine($"  {server.Name} · {_loc.F("ContextToolsSub", server.Tools.Count)} · {calls}: {u.Scale(server.Tokens):N0}");
            }
        }
        return plain.ToString().TrimEnd();
    }

    private List<(string Text, bool Warn)> Insights(ContextUsage u, UsageFigures f)
    {
        var list = new List<(string, bool)>();
        if (!f.CompactionEnabled && u.Window > 0 && u.Used > ContextCompactor.TriggerTokens((int)u.Window, (int)u.Reserve))
        {
            list.Add((_loc["ContextInsightCompactOff"], true));
        }

        if (u.Breakdown is { } b)
        {
            foreach (McpServerShare server in b.McpServers.Where(s => s.Calls == 0 && s.Tools.Count > 0).Take(2))
            {
                list.Add((_loc.F("ContextInsightIdleMcp", server.Name, server.Tools.Count,
                    ChatFormatting.Compact(u.Scale(server.Tokens))), false));
            }

            int messages = b.Messages, results = b.Parts.GetValueOrDefault(ContextPart.ToolResult);
            if (messages > 0 && u.Scale(messages) >= u.Used * 0.2 && results >= messages * 0.4
                && b.Largest.FirstOrDefault(i => i.Part == ContextPart.ToolResult) is { } biggest)
            {
                list.Add((_loc.F("ContextInsightToolResults", (int)Math.Round(results * 100.0 / messages),
                    biggest.Label, ChatFormatting.Compact(u.Scale(biggest.Tokens))), false));
            }

            long fixedCost = u.Scale(b.System + b.Tools + b.Mcp);
            if (u.Used > 0 && fixedCost >= u.Used * 0.5)
            {
                list.Add((_loc.F("ContextInsightFixed", ChatFormatting.Compact(fixedCost),
                    (int)Math.Round(fixedCost * 100.0 / u.Used)), false));
            }
        }
        return [.. list.Take(MaxInsights)];
    }

    private int SliceTokens(ContextSlice slice)
    {
        if (CurrentUsage is not { } u) return 0;
        long total = u.Slices.FirstOrDefault(s => s.Slice == slice).Tokens;
        if (total == 0 && slice == ContextSlice.Messages && u.Slices.Count == 0)
        {
            total = u.Used;
        }
        return (int)Math.Clamp(total, 0, int.MaxValue);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _figures.Attach(ref disposables);
        _expandVersion.Attach(ref disposables);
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
