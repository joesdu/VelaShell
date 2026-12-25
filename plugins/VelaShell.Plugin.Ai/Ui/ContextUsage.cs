using VelaShell.Plugin.Ai.Chat;
using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>上下文按来源分成的几类(用量面板里一类一种颜色)。</summary>
internal enum ContextSlice
{
    System,
    Tools,
    Mcp,
    Summary,
    Messages
}

/// <summary>
/// 用量面板(悬停)与上下文明细(点击)共用的一份算好的数:已用、窗口、压缩线、各类占用。
/// </summary>
internal sealed class ContextUsage
{
    private const double NearRatio = 0.92;

    public ContextUsage(UsageFigures f)
    {
        Figures = f;
        Used = Math.Max(0, f.ContextTokens);
        Window = Math.Max(0, f.Window);
        Reserve = Window > 0 ? Math.Clamp(f.MaxOutput, 0, Window) : 0;
        CompactAt = Window > 0 ? Math.Max(0, f.CompactAt) : 0;
        Breakdown = f.Breakdown;
        Factor = !f.Streaming && Breakdown is { Total: > 0 } b && Used > 0 ? Used / (double)b.Total : 1;
        Slices = Breakdown is null ? [] : Split(Breakdown);
    }

    public UsageFigures Figures { get; }
    public ContextBreakdown? Breakdown { get; }
    public long Used { get; }
    public long Window { get; }
    public long Reserve { get; }
    public long CompactAt { get; }
    public double Factor { get; }
    public IReadOnlyList<(ContextSlice Slice, long Tokens)> Slices { get; }
    public string Estimate => Figures.Streaming ? "~" : "";
    public long Free => Math.Max(0, (CompactAt > 0 ? CompactAt : Window - Reserve) - Used);
    public long Buffer => CompactAt > 0 ? Math.Max(0, Window - Reserve - Math.Max(CompactAt, Used)) : 0;
    public bool NearCompaction => CompactAt > 0 && Used >= CompactAt * NearRatio;
    public int Percent => Window > 0 ? (int)Math.Min(100, Math.Round(Used * 100.0 / Window)) : 0;
    public double? CompactMarkRatio => Window > 0 && CompactAt > 0 && CompactAt < Window ? CompactAt / (double)Window : null;

    public long Scale(int raw) => (long)Math.Round(raw * Factor);

    public string PercentOf(long tokens)
    {
        if (Window <= 0) return "";
        double p = tokens * 100.0 / Window;
        return p < 10 ? $"{p:0.0}%" : $"{p:0}%";
    }

    public List<UsageVisuals.Segment> BarSegments()
    {
        var segments = new List<UsageVisuals.Segment>();
        double whole = Window > 0 ? Window : Math.Max(1, Used);
        if (Slices.Count > 0)
        {
            foreach ((ContextSlice slice, long tokens) in Slices)
            {
                segments.Add(new(tokens / whole, UsageVisuals.ToneOf(slice)));
            }
        }
        else if (Used > 0)
        {
            segments.Add(new(Used / whole, UsageVisuals.ToneOf(ContextSlice.Messages)));
        }
        if (Window <= 0) return segments;
        segments.Add(new(Free / whole, null));
        if (Buffer > 0) segments.Add(new(Buffer / whole, UsageVisuals.BufferTone, UsageVisuals.BufferOpacity));
        if (Reserve > 0) segments.Add(new(Reserve / whole, UsageVisuals.ReserveTone, UsageVisuals.ReserveOpacity));
        return segments;
    }

    private List<(ContextSlice, long)> Split(ContextBreakdown b)
    {
        (ContextSlice Slice, int Raw)[] raw =
        [
            (ContextSlice.System, b.System),
            (ContextSlice.Tools, b.Tools),
            (ContextSlice.Mcp, b.Mcp),
            (ContextSlice.Summary, b.Summary),
            (ContextSlice.Messages, b.Messages)
        ];
        List<(ContextSlice Slice, long Tokens)> scaled =
            [.. raw.Where(r => r.Raw > 0 || r.Slice == ContextSlice.Messages)
                   .Select(r => (r.Slice, r.Raw > 0 ? Math.Max(1, Scale(r.Raw)) : 0))];
        if (Used > 0)
        {
            long diff = Used - scaled.Sum(s => s.Tokens);
            int target = diff >= 0
                ? scaled.FindIndex(s => s.Slice == ContextSlice.Messages)
                : scaled.IndexOf(scaled.MaxBy(s => s.Tokens));
            scaled[target] = (scaled[target].Slice, Math.Max(0, scaled[target].Tokens + diff));
        }
        return [.. scaled.Where(s => s.Tokens > 0)];
    }
}

/// <summary>用量视图共用的语义令牌与分段配色映射。</summary>
internal static class UsageVisuals
{
    public const string BufferTone = "warning";
    public const double BufferOpacity = 0.35;
    public const string ReserveTone = "muted";
    public const double ReserveOpacity = 0.55;
    public const string FreeTone = "border-strong";

    public readonly record struct Segment(double Ratio, string? Tone, double Opacity = 1);

    /// <summary>供 .wowui 渲染的归一化分段项(百分比宽度之和为 100%)。</summary>
    internal sealed record RenderedSegment(string Key, float Ratio, string? Tone, double Opacity)
    {
        public CssLength WidthPercent => CssLength.Percent(Math.Clamp(Ratio, 0f, 1f) * 100f);
        public bool HasFill => Tone is not null;
        public bool IsMuted => Tone == "muted";
        public bool IsInfo => Tone == "info";
        public bool IsSeries2 => Tone == "series2";
        public bool IsWarning => Tone == "warning";
        public bool IsAccent => Tone == "accent";
        public bool IsSuccess => Tone == "success";
        public bool IsBuffer => Opacity > 0 && Opacity < 0.4;
        public bool IsReserve => Opacity >= 0.4 && Opacity < 0.8;
    }

    public static string ToneOf(ContextSlice slice) => slice switch
    {
        ContextSlice.System => "muted",
        ContextSlice.Tools => "info",
        ContextSlice.Mcp => "series2",
        ContextSlice.Summary => "warning",
        _ => "accent"
    };

    public static string NameKey(ContextSlice slice) => "ContextSlice" + slice;

    public static IReadOnlyList<RenderedSegment> NormalizeSegments(IReadOnlyList<Segment> segments, string keyPrefix)
    {
        var result = new List<RenderedSegment>(segments.Count + 1);
        double used = 0;
        int idx = 0;
        foreach (Segment segment in segments)
        {
            double r = Math.Clamp(segment.Ratio, 0, 1 - used);
            if (r <= 0.00001) continue;
            result.Add(new RenderedSegment($"{keyPrefix}-{idx++}", (float)r, segment.Tone, segment.Opacity));
            used += r;
        }
        double remainder = Math.Max(0, 1 - used);
        if (remainder > 0.00001 || result.Count == 0)
        {
            result.Add(new RenderedSegment($"{keyPrefix}-rest", (float)Math.Max(remainder, 0.0001), null, 1));
        }
        return result;
    }

    public static ColorRgba ResolveTone(string? tone, in ArcGlobalToken token) => tone switch
    {
        "series1" => token.Series1,
        "series2" => token.Series2,
        "series3" => token.Series3,
        "info" => token.Info,
        "warning" => token.Warning,
        "success" => token.Success,
        "danger" => token.Danger,
        "muted" => token.TextMuted,
        "border-strong" => token.BorderStrong,
        "border" => token.BorderSubtle,
        _ => token.Accent
    };
}
