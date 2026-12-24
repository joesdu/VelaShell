using VelaShell.Plugin.Ai.Chat;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>用量面板要画的数字(一次快照)。</summary>
internal sealed record UsageFigures(
    bool Streaming, long ContextTokens, int Window, string WindowWarning,
    long LastInput, long LastCacheRead, long LastCacheWrite,
    long TotalInput, long TotalOutput, long TotalReasoning, long TotalCacheRead, long TotalCacheWrite,
    int Dropped, double? Cost, int MaxOutput, bool ReportsCacheWrites,
    ContextBreakdown? Breakdown = null, int CompactAt = 0, bool CompactionEnabled = true, string Model = "");

/// <summary>
/// Context and session token usage summary card backed by <see cref="ArcContextWindow"/> and <see cref="ArcProgress"/>.
/// </summary>
public sealed partial class UsageDetailView
{
    internal sealed record UsageRowItem(string Key, string Label, string Value);

    private readonly Loc _loc;
    private readonly ArcScopedState<UsageFigures?> _figures = new(null);
    private IDisposable? _themeSub;
    private string _plain = "";

    public UsageDetailView(Loc loc, IHostThemeApi? themeApi = null)
    {
        _loc = loc;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    public string HeaderTitle => _loc["UsageSectionContext"];
    public string CacheSectionLabel => _loc["UsageSectionCache"];

    private ContextUsage? CurrentUsage => _figures.Value is { } f ? new ContextUsage(f) : null;

    public bool ShowPercentBadge => CurrentUsage is { Window: > 0 };
    public bool NearCompaction => CurrentUsage?.NearCompaction == true;
    public string PercentBadgeText => CurrentUsage is { } u ? $"{u.Estimate}{u.Percent}%" : "";
    public string UsedText => CurrentUsage is { Used: > 0 } u ? u.Estimate + ChatFormatting.Compact(u.Used) : "—";
    public string WindowText => CurrentUsage is { Window: > 0 } u ? "/ " + ChatFormatting.Compact(u.Window) : "";
    public bool ShowBar => CurrentUsage is { } u && (u.Window > 0 || u.Slices.Count > 0);
    public int MaxTokensInt => CurrentUsage is { } u ? (int)Math.Clamp(u.Window > 0 ? u.Window : Math.Max(1, u.Used), 1, int.MaxValue) : 1;
    public int SystemTokensInt => SliceTokens(ContextSlice.System) + SliceTokens(ContextSlice.Summary);
    public int HistoryTokensInt => SliceTokens(ContextSlice.Messages);
    public int ToolTokensInt => SliceTokens(ContextSlice.Tools) + SliceTokens(ContextSlice.Mcp);
    public int ResponseTokensInt => CurrentUsage is { } u ? (int)Math.Clamp(u.Reserve, 0, int.MaxValue) : 0;
    public string CaptionText => CurrentUsage is { } u ? ContextCaption(u, _loc) : "";
    public string WindowWarningText => _figures.Value?.WindowWarning ?? "";

    internal IReadOnlyList<UsageRowItem> SliceRows
    {
        get
        {
            if (CurrentUsage is not { } u) return [];
            var rows = new List<UsageRowItem>();
            foreach ((ContextSlice slice, long tokens) in u.Slices)
            {
                rows.Add(new UsageRowItem(slice.ToString(), _loc[UsageVisuals.NameKey(slice)], u.Estimate + ChatFormatting.Compact(tokens)));
            }
            return rows;
        }
    }

    public bool ShowCacheSection => _figures.Value is { Streaming: false, LastInput: > 0 };

    public float CacheHitPercent => _figures.Value is { LastInput: > 0 } f
        ? (float)Math.Clamp(Math.Clamp(f.LastCacheRead, 0, f.LastInput) * 100.0 / f.LastInput, 0, 100)
        : 0f;

    public string CacheHitText => _figures.Value is { LastInput: > 0 } f
        ? _loc.F("UsageCacheHitValue", (int)Math.Round(Math.Clamp(f.LastCacheRead, 0, f.LastInput) * 100.0 / f.LastInput))
        : "";

    public string CacheCaptionText
    {
        get
        {
            if (_figures.Value is not { } f) return "";
            bool anyCache = f.TotalCacheRead > 0 || f.TotalCacheWrite > 0;
            string caption = anyCache
                ? _loc.F("UsageCacheTotalsLine", $"{f.TotalCacheRead:N0}", $"{f.TotalCacheWrite:N0}")
                : _loc["UsageCacheNone"];
            if (f.TotalCacheWrite == 0 && !f.ReportsCacheWrites)
            {
                caption += "\n" + _loc["UsageCacheWriteUnreported"];
            }
            return caption;
        }
    }

    internal IReadOnlyList<UsageRowItem> StatRows
    {
        get
        {
            if (_figures.Value is not { } f || CurrentUsage is not { } u) return [];
            var rows = new List<UsageRowItem>
            {
                new("in", _loc["UsageInput"], u.Estimate + ChatFormatting.Compact(f.TotalInput)),
                new("out", _loc["UsageOutput"], u.Estimate + ChatFormatting.Compact(f.TotalOutput))
            };
            if (f.TotalReasoning > 0)
            {
                rows.Add(new("reason", _loc["UsageReasoning"], ChatFormatting.Compact(f.TotalReasoning)));
            }
            if (f.Cost is { } cost)
            {
                rows.Add(new("cost", _loc["UsageCostLabel"], ChatPanelView.FormatCost(cost)));
            }
            return rows;
        }
    }

    public string FooterText
    {
        get
        {
            if (_figures.Value is not { } f || CurrentUsage is not { } u) return "";
            return (f.Streaming ? _loc["UsageStreamingEstimate"] + "\n" : "")
                   + (u.Slices.Count > 0 ? _loc["ContextEstimateNote"] + " · " : "")
                   + _loc["UsageClickForDetail"];
        }
    }

    public override string ToString() => _plain;

    internal void Update(UsageFigures f, string plainText)
    {
        _plain = plainText;
        _figures.Value = f;
    }

    internal static string ContextCaption(ContextUsage u, Loc loc)
    {
        string caption;
        if (u.Window <= 0)
        {
            caption = loc["UsageContextUnknownWindow"];
        }
        else if (u.CompactAt > 0 && u.NearCompaction)
        {
            caption = loc.F("ContextNearCompaction", u.Estimate + ChatFormatting.Compact(u.Free));
        }
        else if (u.CompactAt > 0)
        {
            caption = loc.F("ContextToCompaction", u.Estimate + ChatFormatting.Compact(u.Free), ChatFormatting.Compact(u.CompactAt));
        }
        else
        {
            caption = loc.F(u.Figures.Streaming ? "UsageContextCaptionStreaming" : "UsageContextCaption",
                u.Estimate + u.Percent, ChatFormatting.Compact(Math.Max(0, u.Window - u.Used)));
        }

        if (u.Figures.Dropped > 0)
        {
            caption += "\n" + loc.F("UsageTrimmedLine", u.Figures.Dropped);
        }
        return caption;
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
