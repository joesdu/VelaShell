using System.Text;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// 上下文明细(点击输入框右下角的用量打开):先给结论,再给 20×10 方格图与各类合计,
/// 最后每一类都能展开到单个工具、单台 MCP 服务器、单段消息(带相对占比迷你条)。
/// </summary>
public sealed partial class ContextDetailView
{
    internal const int GridColumns = 20;
    internal const int GridRows = 10;
    internal const int GridCells = GridColumns * GridRows;
    private const int MaxInsights = 4;
    private const int ToolRows = 8;
    private const int McpToolRows = 3;

    internal sealed record InsightRow(string Key, string Text, bool Warn);

    internal sealed record CellItem(string Key, string? Tone, bool IsHollow, bool IsHalf, bool IsBuffer, bool IsReserve)
    {
        public bool IsMuted => !IsHollow && Tone == "muted";
        public bool IsInfo => !IsHollow && Tone == "info";
        public bool IsSeries2 => !IsHollow && Tone == "series2";
        public bool IsWarning => !IsHollow && Tone == "warning";
        public bool IsAccent => !IsHollow && Tone == "accent";
    }

    internal sealed record CellRow(string Key, IReadOnlyList<CellItem> Cells);

    internal sealed record LegendRow(
        string Key,
        string Name,
        string TokensText,
        string PercentText,
        string? Tone,
        bool IsHollow,
        bool IsBuffer,
        bool IsReserve)
    {
        public bool IsMuted => !IsHollow && Tone == "muted";
        public bool IsInfo => !IsHollow && Tone == "info";
        public bool IsSeries2 => !IsHollow && Tone == "series2";
        public bool IsWarning => !IsHollow && Tone == "warning";
        public bool IsAccent => !IsHollow && Tone == "accent";
    }

    internal sealed record DetailItemRow(string Key, string Label, string TokensText, bool IsHeading, float BarRatio)
    {
        public CssLength BarWidth => CssLength.Percent(Math.Clamp(BarRatio, 0f, 1f) * 100f);
    }

    internal sealed record DetailGroupRow(
        string Key,
        string Tone,
        string Title,
        string Subtitle,
        string TokensText,
        string PercentText,
        bool Expanded,
        IReadOnlyList<DetailItemRow> Items)
    {
        public bool HasItems => Items.Count > 0;
        public bool IsMuted => Tone == "muted";
        public bool IsInfo => Tone == "info";
        public bool IsSeries2 => Tone == "series2";
        public bool IsWarning => Tone == "warning";
        public bool IsAccent => Tone == "accent";
    }

    internal sealed record StatRow(string Key, string Label, string Value);

    private readonly Loc _loc;
    private readonly bool _isPopup;
    private readonly float _popupMaxHeightPx;
    private readonly string? _fontFamily;
    private readonly Dictionary<string, bool> _expanded = new(StringComparer.Ordinal)
    {
        ["messages"] = true,
        ["mcp"] = true
    };
    private readonly ArcScopedState<UsageFigures?> _figures = new(null);
    private readonly ArcScopedState<int> _expandVersion = new(0);
    private IDisposable? _themeSub;
    private string _plain = "";

    public ContextDetailView(
        Loc loc,
        IHostThemeApi? themeApi = null,
        bool isPopup = false,
        float popupMaxHeightPx = 560f,
        string? fontFamily = null)
    {
        _loc = loc;
        _isPopup = isPopup;
        _popupMaxHeightPx = popupMaxHeightPx;
        _fontFamily = fontFamily;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    public bool IsPopup => _isPopup;
    public float EffectiveMaxHeightPx => _isPopup && _popupMaxHeightPx > 0f ? _popupMaxHeightPx : 0f;
    public string TitleText => _loc["ContextDetailTitle"];
    public string EmptyBreakdownText => _loc["ContextDetailEmpty"];
    public string EstimateNoteText => _loc["ContextEstimateNote"];
    public string CacheSectionLabel => _loc["UsageSectionCache"];
    public string ModelName => _figures.Value?.Model ?? "";

    private ContextUsage? CurrentUsage => _figures.Value is { } f ? new ContextUsage(f) : null;

    public string TotalLabel => CurrentUsage is { } u
        ? (u.Window > 0 ? $"{u.Estimate}{u.Used:N0} / {u.Window:N0}" : $"{u.Estimate}{u.Used:N0}")
        : "0";

    public bool ShowBar => CurrentUsage is { } u && (u.Window > 0 || u.Slices.Count > 0);
    public bool HasCompactMark => CurrentUsage?.CompactMarkRatio is not null;
    public CssLength CompactMarkWidth => CssLength.Percent(Math.Clamp((float)(CurrentUsage?.CompactMarkRatio ?? 0.0), 0f, 1f) * 100f);
    public bool HasBreakdown => CurrentUsage?.Breakdown is not null;
    public bool ShowCellGrid => CurrentUsage is { Breakdown: not null, Window: > 0 };
    public bool NearCompaction => CurrentUsage?.NearCompaction == true;
    public string CaptionText => CurrentUsage is { } u ? UsageDetailView.ContextCaption(u, _loc) : "";
    public string WindowWarningText => _figures.Value?.WindowWarning ?? "";

    public string CellSizeCaption => CurrentUsage is { Breakdown: not null, Window: > 0 } u
        ? _loc.F("ContextCellSize", ChatFormatting.Compact(Math.Max(1, u.Window / GridCells)))
        : "";

    public bool ShowCacheHit => _figures.Value is { Streaming: false, LastInput: > 0 };
    public string CacheHitText => _figures.Value is { Streaming: false, LastInput: > 0 } f
        ? _loc.F("UsageCacheHitValue", (int)Math.Round(Math.Clamp(f.LastCacheRead, 0, f.LastInput) * 100.0 / f.LastInput))
        : "";

    internal IReadOnlyList<UsageVisuals.RenderedSegment> BarSegments =>
        CurrentUsage is { } u ? UsageVisuals.NormalizeSegments(u.BarSegments(), "ctx") : [];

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

    internal IReadOnlyList<CellRow> CellGridRows
    {
        get
        {
            if (CurrentUsage is not { Breakdown: not null, Window: > 0 } u) return [];
            var parts = new List<(long Tokens, string? Tone, double Opacity, bool Used)>(u.Slices.Count + 3);
            foreach ((ContextSlice slice, long tokens) in u.Slices)
            {
                parts.Add((tokens, UsageVisuals.ToneOf(slice), 1, true));
            }
            parts.Add((u.Free, null, 1, false));
            parts.Add((u.Buffer, UsageVisuals.BufferTone, UsageVisuals.BufferOpacity, false));
            parts.Add((u.Reserve, UsageVisuals.ReserveTone, UsageVisuals.ReserveOpacity, false));

            double cellSize = u.Window / (double)GridCells;
            string? lastUsedTone = parts.LastOrDefault(p => p.Used).Tone;
            var rows = new List<CellRow>(GridRows);
            for (int r = 0; r < GridRows; r++)
            {
                var cells = new List<CellItem>(GridColumns);
                for (int c = 0; c < GridColumns; c++)
                {
                    int idx = (r * GridColumns) + c;
                    double from = idx * cellSize;
                    double to = from + cellSize;
                    double start = 0;
                    double usedCover = 0;
                    double bestCover = -1;
                    (long Tokens, string? Tone, double Opacity, bool Used) best = parts[^1];
                    foreach ((long Tokens, string? Tone, double Opacity, bool Used) part in parts)
                    {
                        double cover = Math.Max(0, Math.Min(to, start + part.Tokens) - Math.Max(from, start));
                        if (part.Used) usedCover += cover;
                        if (cover > bestCover)
                        {
                            bestCover = cover;
                            best = part;
                        }
                        start += part.Tokens;
                    }

                    if ((best.Used || usedCover > cellSize * 0.1) && (best.Used ? best.Tone : lastUsedTone) is { } usedTone)
                    {
                        bool half = usedCover < cellSize * 0.5;
                        cells.Add(new CellItem($"c-{idx}", usedTone, IsHollow: false, IsHalf: half, IsBuffer: false, IsReserve: false));
                    }
                    else if (best.Tone is { } passiveTone)
                    {
                        bool isBuf = best.Opacity < 0.4;
                        bool isRes = best.Opacity >= 0.4 && best.Opacity < 0.8;
                        cells.Add(new CellItem($"c-{idx}", passiveTone, IsHollow: false, IsHalf: false, IsBuffer: isBuf, IsReserve: isRes));
                    }
                    else
                    {
                        cells.Add(new CellItem($"c-{idx}", null, IsHollow: true, IsHalf: false, IsBuffer: false, IsReserve: false));
                    }
                }
                rows.Add(new CellRow($"r-{r}", cells));
            }
            return rows;
        }
    }

    internal IReadOnlyList<LegendRow> LegendRows
    {
        get
        {
            if (CurrentUsage is not { Breakdown: not null } u) return [];
            var list = new List<LegendRow>(u.Slices.Count + 3);
            foreach ((ContextSlice slice, long tokens) in u.Slices)
            {
                list.Add(new LegendRow(
                    $"leg-{slice}",
                    _loc[UsageVisuals.NameKey(slice)],
                    u.Estimate + ChatFormatting.Compact(tokens),
                    u.PercentOf(tokens),
                    UsageVisuals.ToneOf(slice),
                    IsHollow: false,
                    IsBuffer: false,
                    IsReserve: false));
            }
            if (u.Window > 0)
            {
                list.Add(new LegendRow(
                    "leg-free",
                    _loc["ContextFree"],
                    u.Estimate + ChatFormatting.Compact(u.Free),
                    u.PercentOf(u.Free),
                    null,
                    IsHollow: true,
                    IsBuffer: false,
                    IsReserve: false));
                if (u.Buffer > 0)
                {
                    list.Add(new LegendRow(
                        "leg-buffer",
                        _loc["ContextBuffer"],
                        ChatFormatting.Compact(u.Buffer),
                        u.PercentOf(u.Buffer),
                        UsageVisuals.BufferTone,
                        IsHollow: false,
                        IsBuffer: true,
                        IsReserve: false));
                }
                if (u.Reserve > 0)
                {
                    list.Add(new LegendRow(
                        "leg-reserve",
                        _loc["ContextReserve"],
                        ChatFormatting.Compact(u.Reserve),
                        u.PercentOf(u.Reserve),
                        UsageVisuals.ReserveTone,
                        IsHollow: false,
                        IsBuffer: false,
                        IsReserve: true));
                }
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
                var rawRows = new List<(string Key, string Label, long Tokens, bool Heading)>();
                foreach (ContextPart part in Enum.GetValues<ContextPart>())
                {
                    int raw = b.Parts.GetValueOrDefault(part);
                    if (raw > 0)
                    {
                        rawRows.Add(($"msg-{part}", _loc["ContextPart" + part], u.Scale(raw), false));
                    }
                }
                if (b.Largest.Count > 0)
                {
                    rawRows.Add(("msg-largest-head", _loc["ContextLargest"], 0, true));
                    for (int i = 0; i < b.Largest.Count; i++)
                    {
                        ContextLargeItem item = b.Largest[i];
                        rawRows.Add(($"msg-large-{i}", $"{_loc["ContextPart" + item.Part]} · {item.Label}", u.Scale(item.Tokens), false));
                    }
                }
                groups.Add(MakeGroup("messages", u, ContextSlice.Messages, _loc.F("ContextMessagesSub", b.MessageCount), BuildDetailItems(u, rawRows)));
            }
            if (b.BuiltinTools.Count > 0)
            {
                var rawRows = new List<(string Key, string Label, long Tokens, bool Heading)>();
                foreach (ContextEntry tool in b.BuiltinTools.Take(ToolRows))
                {
                    rawRows.Add(($"tool-{tool.Name}", tool.Name, u.Scale(tool.Tokens), false));
                }
                if (b.BuiltinTools.Count > ToolRows)
                {
                    long rest = u.Scale(b.BuiltinTools.Skip(ToolRows).Sum(t => t.Tokens));
                    rawRows.Add(("tool-more", _loc.F("ContextMoreItems", b.BuiltinTools.Count - ToolRows), rest, false));
                }
                groups.Add(MakeGroup("tools", u, ContextSlice.Tools, _loc.F("ContextToolsSub", b.BuiltinTools.Count), BuildDetailItems(u, rawRows)));
            }
            if (b.McpServers.Count > 0)
            {
                var rawRows = new List<(string Key, string Label, long Tokens, bool Heading)>();
                int idx = 0;
                foreach (McpServerShare server in b.McpServers)
                {
                    string calls = server.Calls == 0 ? _loc["ContextMcpUnused"] : _loc.F("ContextMcpCalls", server.Calls);
                    rawRows.Add(($"mcp-{idx++}", $"{server.Name} · {_loc.F("ContextToolsSub", server.Tools.Count)} · {calls}", u.Scale(server.Tokens), false));
                    foreach (ContextEntry tool in server.Tools.Take(McpToolRows))
                    {
                        rawRows.Add(($"mcp-{idx++}", "    " + tool.Name, u.Scale(tool.Tokens), false));
                    }
                    if (server.Tools.Count > McpToolRows)
                    {
                        long rest = u.Scale(server.Tools.Skip(McpToolRows).Sum(t => t.Tokens));
                        rawRows.Add(($"mcp-{idx++}", "    " + _loc.F("ContextMoreItems", server.Tools.Count - McpToolRows), rest, false));
                    }
                }
                string sub = _loc.F("ContextMcpSub", b.McpServers.Count, b.McpServers.Sum(s => s.Tools.Count));
                groups.Add(MakeGroup("mcp", u, ContextSlice.Mcp, sub, BuildDetailItems(u, rawRows)));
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

    private static List<DetailItemRow> BuildDetailItems(
        ContextUsage u,
        List<(string Key, string Label, long Tokens, bool Heading)> rawRows)
    {
        long max = Math.Max(1, rawRows.Where(r => !r.Heading).Select(r => r.Tokens).DefaultIfEmpty(1).Max());
        var items = new List<DetailItemRow>(rawRows.Count);
        foreach ((string key, string label, long tokens, bool heading) in rawRows)
        {
            float ratio = heading ? 0f : (float)Math.Clamp(tokens / (double)max, 0.0001, 1.0);
            string text = heading ? "" : u.Estimate + ChatFormatting.Compact(tokens);
            items.Add(new DetailItemRow(key, label, text, heading, ratio));
        }
        return items;
    }

    private DetailGroupRow MakeGroup(string key, ContextUsage u, ContextSlice slice, string sub, IReadOnlyList<DetailItemRow> items)
    {
        long tokens = u.Slices.FirstOrDefault(s => s.Slice == slice).Tokens;
        return new DetailGroupRow(
            key,
            UsageVisuals.ToneOf(slice),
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
            if (u.Window > 0)
            {
                plain.AppendLine($"{_loc["ContextFree"]}: {u.Free:N0} ({u.PercentOf(u.Free)})");
                if (u.Buffer > 0) plain.AppendLine($"{_loc["ContextBuffer"]}: {u.Buffer:N0} ({u.PercentOf(u.Buffer)})");
                if (u.Reserve > 0) plain.AppendLine($"{_loc["ContextReserve"]}: {u.Reserve:N0} ({u.PercentOf(u.Reserve)})");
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
        if (!string.IsNullOrWhiteSpace(_fontFamily))
        {
            StyleResolver.SetInlineStyle(ctx.Arena, rootNode, new StyleDeclaration { FontFamily = _fontFamily });
        }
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
