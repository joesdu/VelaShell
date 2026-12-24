using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using WowUI.Style;

namespace VelaShell.Splash;

/// <summary>
/// 启动画面用到的那几个主题令牌,已解析成 <see cref="ColorRgba" />。
/// </summary>
internal sealed record SplashPalette(
    bool IsDark,
    ColorRgba Page,
    ColorRgba Terminal,
    ColorRgba Surface,
    ColorRgba BorderPrimary,
    ColorRgba BorderSecondary,
    ColorRgba TextPrimary,
    ColorRgba TextSecondary,
    ColorRgba TextTertiary,
    ColorRgba TextMuted,
    ColorRgba Accent,
    ColorRgba Success,
    ColorRgba Info)
{
    private static readonly ColorRgba GrayFallback = new(0x80, 0x80, 0x80, 0xFF);

    /// <summary>按主题 Id 与强调色覆盖解析配色;「跟随系统」按 <paramref name="systemPrefersDark" /> 落到默认暗/亮主题。</summary>
    public static SplashPalette Resolve(string? themeId, string? accentOverride, bool systemPrefersDark) =>
        From(UiThemeCatalog.Resolve(themeId, systemPrefersDark), accentOverride);

    /// <summary>由一套主题与强调色覆盖构造配色。</summary>
    public static SplashPalette From(UiTheme theme, string? accentOverride)
    {
        ArgumentNullException.ThrowIfNull(theme);
        UiThemePalette p = theme.Palette;
        ColorRgba accent = !string.IsNullOrWhiteSpace(accentOverride) && ColorHex.TryParseHex(accentOverride.Trim(), out ColorRgba custom)
            ? new ColorRgba(custom.R, custom.G, custom.B, 255)
            : Parse(p.Accent);
        return new(
            theme.IsDark,
            Parse(p.BgPage),
            Parse(p.BgTerminal),
            Parse(p.BgSurface),
            Parse(p.BorderPrimary),
            Parse(p.BorderSecondary),
            Parse(p.TextPrimary),
            Parse(p.TextSecondary),
            Parse(p.TextTertiary),
            Parse(p.TextMuted),
            accent,
            Parse(p.Success),
            Parse(p.Info));
    }

    private static ColorRgba Parse(string hex) =>
        ColorHex.TryParseHex(hex, out ColorRgba color) ? color : GrayFallback;
}
