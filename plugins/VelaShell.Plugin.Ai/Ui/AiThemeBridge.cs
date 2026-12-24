using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Synchronizes <see cref="IHostThemeApi"/> (host appearance and accent color) with a WowUI
/// <see cref="ArcConfigProvider"/> so every AI plugin view automatically follows host theme switches.
/// </summary>
internal static class AiThemeBridge
{
    /// <summary>Creates an <see cref="ArcThemeConfig"/> matching <paramref name="info"/>.</summary>
    public static ArcThemeConfig ToArcThemeConfig(HostThemeInfo? info)
    {
        bool isDark = info?.IsDark ?? true;
        ColorRgba? accent = TryParseColor(info?.Accent);
        return new ArcThemeConfig
        {
            Appearance = isDark ? ArcAppearance.Dark : ArcAppearance.Light,
            Density = ArcDensity.Compact,
            CornerStyle = ArcCornerStyle.AntD,
            CustomAccentSeed = accent
        };
    }

    /// <summary>
    /// Creates an <see cref="ArcConfigProvider"/> seeded from <paramref name="themeApi"/> and attaches it to
    /// <paramref name="component"/>, subscribing to live <see cref="IHostThemeApi.Changed"/> notifications.
    /// </summary>
    public static IDisposable Attach(ArcComponentBase component, IHostThemeApi? themeApi, out ArcConfigProvider provider)
    {
        ArgumentNullException.ThrowIfNull(component);
        UiThreadDispatcher.CaptureCurrent();
        provider = new ArcConfigProvider(ToArcThemeConfig(themeApi?.Current));
        component.Config = provider;

        if (themeApi is null)
        {
            return new ActionDisposable(() => { });
        }

        ArcConfigProvider bound = provider;
        void OnThemeChanged(HostThemeInfo next)
        {
            UiThreadDispatcher.Post(() => bound.UpdateTheme(ToArcThemeConfig(next)));
        }

        themeApi.Changed += OnThemeChanged;
        return new ActionDisposable(() => themeApi.Changed -= OnThemeChanged);
    }

    // The plugin SDK only supplies a dark/light flag and an accent. When hosted by Arc, use the
    // window's complete Vela palette and scheduler instead of overwriting it with Arc defaults.
    public static void UseWindowTheme(ArcComponentBase component, NodeArena arena, ref IDisposable? fallback)
    {
        if (ArcThemeContext.TryGetCurrent(arena) is not { } window) return;
        fallback?.Dispose();
        fallback = null;
        component.Config = window.Provider;
    }

    /// <summary>Parses a <c>#RGB</c>, <c>#RRGGBB</c>, or <c>#AARRGGBB</c> hex color into <see cref="ColorRgba"/>.</summary>
    public static ColorRgba? TryParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }
        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
        {
            span = span[1..];
        }
        try
        {
            if (span.Length == 6)
            {
                return ColorRgba.FromHex(hex.Trim());
            }
            if (span.Length == 8
                && byte.TryParse(span[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte a)
                && byte.TryParse(span[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte r)
                && byte.TryParse(span[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte g)
                && byte.TryParse(span[6..8], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                return new ColorRgba(r, g, b, a);
            }
        }
        catch
        {
            return null;
        }
        return null;
    }
}
