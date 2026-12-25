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
/// 输入框右下角用量的悬停面板:总量 + 按来源分段的条(带自动压缩刻度) + 各类一行(色块/名称/相对小条/数值),
/// 下面是提示缓存三段条与图例,以及本会话累计统计。
/// </summary>
public sealed partial class UsageDetailView
{
    internal sealed record UsageSliceRow(string Key, string Label, string Value, string Tone, float BarRatio)
    {
        public CssLength BarWidth => CssLength.Percent(Math.Clamp(BarRatio, 0f, 1f) * 100f);
        public bool IsMuted => Tone == "muted";
        public bool IsInfo => Tone == "info";
        public bool IsSeries2 => Tone == "series2";
        public bool IsWarning => Tone == "warning";
        public bool IsAccent => Tone == "accent";
    }

    internal sealed record CacheLegendItem(string Key, string Text, string Tone)
    {
        public bool IsSuccess => Tone == "success";
        public bool IsWarning => Tone == "warning";
        public bool IsTrack => Tone == "track";
    }

    internal sealed record UsageRowItem(string Key, string Label, string Value);

    private readonly Loc _loc;
    private readonly string? _fontFamily;
    private readonly ArcScopedState<UsageFigures?> _figures = new(null);
    private IDisposable? _themeSub;
    private string _plain = "";

    public UsageDetailView(Loc loc, IHostThemeApi? themeApi = null, string? fontFamily = null)
    {
        _loc = loc;
        _fontFamily = fontFamily;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    public string HeaderTitle => _loc["UsageSectionContext"];
    public string CacheSectionLabel => _loc["UsageSectionCache"];
    public string NoBreakdownText => _loc["ContextNoBreakdown"];

    private ContextUsage? CurrentUsage => _figures.Value is { } f ? new ContextUsage(f) : null;

    public bool ShowPercentBadge => CurrentUsage is { Window: > 0 };
    public bool NearCompaction => CurrentUsage?.NearCompaction == true;
    public string PercentBadgeText => CurrentUsage is { } u ? $"{u.Estimate}{u.Percent}%" : "";
    public string UsedText => CurrentUsage is { Used: > 0 } u ? u.Estimate + ChatFormatting.Compact(u.Used) : "—";
    public string WindowText => CurrentUsage is { Window: > 0 } u ? "/ " + ChatFormatting.Compact(u.Window) : "";
    public bool ShowBar => CurrentUsage is { } u && (u.Window > 0 || u.Slices.Count > 0);
    public bool HasCompactMark => CurrentUsage?.CompactMarkRatio is not null;
    public CssLength CompactMarkWidth => CssLength.Percent(Math.Clamp((float)(CurrentUsage?.CompactMarkRatio ?? 0.0), 0f, 1f) * 100f);
    public string CaptionText => CurrentUsage is { } u ? ContextCaption(u, _loc) : "";
    public string WindowWarningText => _figures.Value?.WindowWarning ?? "";
    public bool ShowNoBreakdownHint => CurrentUsage is { Slices.Count: 0, Used: > 0 };

    internal IReadOnlyList<UsageVisuals.RenderedSegment> BarSegments =>
        CurrentUsage is { } u ? UsageVisuals.NormalizeSegments(u.BarSegments(), "ctx") : [];

    internal IReadOnlyList<UsageSliceRow> SliceRows
    {
        get
        {
            if (CurrentUsage is not { Slices.Count: > 0 } u) return [];
            long max = Math.Max(1, u.Slices.Max(s => s.Tokens));
            var rows = new List<UsageSliceRow>(u.Slices.Count);
            foreach ((ContextSlice slice, long tokens) in u.Slices)
            {
                float ratio = (float)Math.Clamp(tokens / (double)max, 0.0001, 1.0);
                rows.Add(new UsageSliceRow(
                    slice.ToString(),
                    _loc[UsageVisuals.NameKey(slice)],
                    u.Estimate + ChatFormatting.Compact(tokens),
                    UsageVisuals.ToneOf(slice),
                    ratio));
            }
            return rows;
        }
    }

    public bool ShowCacheSection => _figures.Value is { Streaming: false, LastInput: > 0 };

    public string CacheHitText => _figures.Value is { LastInput: > 0 } f
        ? _loc.F("UsageCacheHitValue", (int)Math.Round(Math.Clamp(f.LastCacheRead, 0, f.LastInput) * 100.0 / f.LastInput))
        : "";

    internal IReadOnlyList<UsageVisuals.RenderedSegment> CacheSegments
    {
        get
        {
            if (_figures.Value is not { Streaming: false, LastInput: > 0 } f) return [];
            long read = Math.Clamp(f.LastCacheRead, 0, f.LastInput);
            long written = Math.Clamp(f.LastCacheWrite, 0, f.LastInput - read);
            return UsageVisuals.NormalizeSegments(
            [
                new(read / (double)f.LastInput, "success"),
                new(written / (double)f.LastInput, "warning")
            ], "cache");
        }
    }

    internal IReadOnlyList<CacheLegendItem> CacheLegendItems
    {
        get
        {
            if (_figures.Value is not { Streaming: false, LastInput: > 0 } f) return [];
            long read = Math.Clamp(f.LastCacheRead, 0, f.LastInput);
            long written = Math.Clamp(f.LastCacheWrite, 0, f.LastInput - read);
            long missed = Math.Max(0, f.LastInput - read - written);
            return
            [
                new("read", $"{_loc["UsageCacheRead"]} {ChatFormatting.Compact(read)}", "success"),
                new("write", $"{_loc["UsageCacheWrite"]} {ChatFormatting.Compact(written)}", "warning"),
                new("miss", $"{_loc["UsageCacheMiss"]} {ChatFormatting.Compact(missed)}", "track")
            ];
        }
    }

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

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _figures.Attach(ref disposables);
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
