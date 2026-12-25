using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using VelaShell.PluginSdk.Rpc;
using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.PluginHost;

/// <summary>
/// 宿主下发的 <c>Vela*</c> 主题令牌不可变快照:供隔离模式下的 WowUI 插件读取已解析的
/// 颜色(<see cref="ColorRgba" />)、数值(字号/间距等)与字体族回退链。
/// 每次宿主切换主题整体替换快照引用,读取方无锁且线程安全。
/// </summary>
public sealed class PluginHostThemeSnapshot
{
    private static readonly IReadOnlyDictionary<string, ColorRgba> EmptyColors =
        new ReadOnlyDictionary<string, ColorRgba>(new Dictionary<string, ColorRgba>(StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<string, double> EmptyNumbers =
        new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<string, string> EmptyFonts =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>尚未收到宿主令牌前的空快照。</summary>
    public static PluginHostThemeSnapshot Empty { get; } = new(
        EmptyColors,
        EmptyNumbers,
        EmptyFonts,
        isDark: null,
        themeId: null,
        themeName: null,
        accentColor: null);

    /// <summary>创建一份不可变令牌快照。</summary>
    public PluginHostThemeSnapshot(
        IReadOnlyDictionary<string, ColorRgba> colors,
        IReadOnlyDictionary<string, double> numbers,
        IReadOnlyDictionary<string, string> fonts,
        bool? isDark = null,
        string? themeId = null,
        string? themeName = null,
        ColorRgba? accentColor = null)
    {
        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(fonts);
        Colors = colors;
        Numbers = numbers;
        Fonts = fonts;
        IsDark = isDark;
        ThemeId = themeId;
        ThemeName = themeName;
        AccentColor = accentColor;
    }

    /// <summary>宿主下发的颜色与画刷令牌(<c>Vela*</c> → <see cref="ColorRgba" />)。</summary>
    public IReadOnlyDictionary<string, ColorRgba> Colors { get; }

    /// <summary>宿主下发的数值令牌(字号、圆角、尺寸等)。</summary>
    public IReadOnlyDictionary<string, double> Numbers { get; }

    /// <summary>宿主下发的字体族令牌(可移植的系统字体回退链)。</summary>
    public IReadOnlyDictionary<string, string> Fonts { get; }

    /// <summary>宿主声明的明暗基底(未随通知携带时为 <see langword="null" />)。</summary>
    public bool? IsDark { get; }

    /// <summary>宿主当前主题标识(例如 <c>vela-dark</c>、<c>tokyo-night</c>)。</summary>
    public string? ThemeId { get; }

    /// <summary>宿主当前主题展示名。</summary>
    public string? ThemeName { get; }

    /// <summary>宿主当前强调色。</summary>
    public ColorRgba? AccentColor { get; }

    /// <summary>按令牌键读取已解析颜色。</summary>
    public bool TryGetColor(string key, out ColorRgba color)
    {
        if (string.IsNullOrEmpty(key))
        {
            color = default;
            return false;
        }
        return Colors.TryGetValue(key, out color);
    }

    /// <summary>按令牌键读取颜色,缺失时返回 <paramref name="fallback" />。</summary>
    public ColorRgba GetColorOrDefault(string key, ColorRgba fallback)
        => TryGetColor(key, out ColorRgba color) ? color : fallback;

    /// <summary>按令牌键读取数值(字号、尺寸等)。</summary>
    public bool TryGetNumber(string key, out double value)
    {
        if (string.IsNullOrEmpty(key))
        {
            value = 0d;
            return false;
        }
        return Numbers.TryGetValue(key, out value);
    }

    /// <summary>按令牌键读取字体族回退链。</summary>
    public bool TryGetFont(string key, [NotNullWhen(true)] out string? fontFamily)
    {
        if (string.IsNullOrEmpty(key))
        {
            fontFamily = null;
            return false;
        }
        return Fonts.TryGetValue(key, out fontFamily);
    }
}

/// <summary>
/// 接收宿主下发的 <see cref="ThemeTokensNotification" /> 快照:
/// 1) 更新线程安全的 <see cref="Current" /> (<see cref="PluginHostThemeSnapshot" />) 供隔离 WowUI 插件读取 <c>Vela*</c> 令牌;
/// 2) 将核心语义色映射为 <see cref="ArcGlobalTokenPatch" /> 并在 UI 线程应用到共享 <see cref="ArcConfigProvider" />。
/// </summary>
public static class PluginHostThemeTokens
{
    private static volatile PluginHostThemeSnapshot _current = PluginHostThemeSnapshot.Empty;

    /// <summary>当前最新的宿主主题令牌快照(无锁、线程安全)。</summary>
    public static PluginHostThemeSnapshot Current => _current;

    /// <summary>宿主令牌快照更新后触发(在调用线程上同步广播,订阅方抛出异常会被逐个隔离)。</summary>
    public static event Action<PluginHostThemeSnapshot>? Changed;

    /// <summary>应用宿主下发的一批令牌(坏值逐条跳过,不影响其余)。</summary>
    public static void Apply(ThemeTokensNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        PluginHostThemeSnapshot previous = _current;
        var colors = new Dictionary<string, ColorRgba>(StringComparer.Ordinal);
        var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
        var fonts = new Dictionary<string, string>(StringComparer.Ordinal);

        if (notification.Tokens is { Length: > 0 } tokens)
        {
            foreach (ThemeTokenDto token in tokens)
            {
                if (string.IsNullOrWhiteSpace(token.Key) || string.IsNullOrWhiteSpace(token.Value))
                {
                    continue;
                }

                switch (token.Kind)
                {
                    case "brush":
                    case "color":
                        if (TryParseHostColor(token.Value, out ColorRgba color))
                        {
                            colors[token.Key] = color;
                        }
                        break;
                    case "double":
                        if (double.TryParse(token.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                            && double.IsFinite(number))
                        {
                            numbers[token.Key] = number;
                        }
                        break;
                    case "font":
                        string trimmedFont = token.Value.Trim();
                        if (trimmedFont.Length > 0)
                        {
                            fonts[token.Key] = trimmedFont;
                        }
                        break;
                }
            }
        }

        // 若本次通知未采到颜色/数值/字体(如 headless 宿主),保留上一份快照中的对应字典。
        IReadOnlyDictionary<string, ColorRgba> nextColors = colors.Count > 0
            ? new ReadOnlyDictionary<string, ColorRgba>(colors)
            : previous.Colors;
        IReadOnlyDictionary<string, double> nextNumbers = numbers.Count > 0
            ? new ReadOnlyDictionary<string, double>(numbers)
            : previous.Numbers;
        IReadOnlyDictionary<string, string> nextFonts = fonts.Count > 0
            ? new ReadOnlyDictionary<string, string>(fonts)
            : previous.Fonts;

        bool? isDark = notification.Theme?.IsDark ?? previous.IsDark;
        string? themeId = notification.Theme?.Id ?? previous.ThemeId;
        string? themeName = notification.Theme?.Name ?? previous.ThemeName;

        ColorRgba? accentColor = null;
        if (!string.IsNullOrWhiteSpace(notification.Theme?.Accent)
            && TryParseHostColor(notification.Theme.Accent, out ColorRgba explicitAccent))
        {
            accentColor = explicitAccent;
        }
        else if (nextColors.TryGetValue("VelaAccent", out ColorRgba tokenAccent))
        {
            accentColor = tokenAccent;
        }
        else
        {
            accentColor = previous.AccentColor;
        }

        var snapshot = new PluginHostThemeSnapshot(
            nextColors,
            nextNumbers,
            nextFonts,
            isDark,
            themeId,
            themeName,
            accentColor);

        _current = snapshot;

        ArcGlobalTokenPatch patch = BuildArcGlobalTokenPatch(nextColors, nextNumbers, accentColor);
        PluginHostApp.ApplyThemeTokens(patch, isDark, accentColor);

        NotifyChanged(snapshot);
    }

    /// <summary>
    /// 解析宿主下发的颜色字符串:
    /// 8 位十六进制按 VelaShell 约定解析为 <c>#AARRGGBB</c>,6 位为 <c>#RRGGBB</c>,其余回落标准 CSS 颜色解析。
    /// </summary>
    internal static bool TryParseHostColor(string? value, out ColorRgba color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> span = value.AsSpan().Trim();
        if (span.Length == 9 && span[0] == '#')
        {
            // VelaShell 宿主令牌的 8 位十六进制为 #AARRGGBB(alpha 在前)。
            if (TryParseHexByte(span[1], span[2], out byte a)
                && TryParseHexByte(span[3], span[4], out byte r)
                && TryParseHexByte(span[5], span[6], out byte g)
                && TryParseHexByte(span[7], span[8], out byte b))
            {
                color = new ColorRgba(r, g, b, a);
                return true;
            }
            return false;
        }

        if (span.Length == 7 && span[0] == '#')
        {
            if (TryParseHexByte(span[1], span[2], out byte r)
                && TryParseHexByte(span[3], span[4], out byte g)
                && TryParseHexByte(span[5], span[6], out byte b))
            {
                color = new ColorRgba(r, g, b, 255);
                return true;
            }
            return false;
        }

        return ColorRgba.TryParse(span, out color);
    }

    private static ArcGlobalTokenPatch BuildArcGlobalTokenPatch(
        IReadOnlyDictionary<string, ColorRgba> colors,
        IReadOnlyDictionary<string, double> numbers,
        ColorRgba? accentColor)
    {
        ArcGlobalTokenPatch patch = default;

        if (TryPickColor(colors, out ColorRgba background, "VelaBgPage", "VelaBgTerminal"))
        {
            patch.Background = background;
        }
        if (TryPickColor(colors, out ColorRgba surface, "VelaBgSurface", "VelaBgContentHeader"))
        {
            patch.Surface = surface;
        }
        if (TryPickColor(colors, out ColorRgba surfaceRaised, "VelaBgActive", "VelaBgSurface"))
        {
            patch.SurfaceRaised = surfaceRaised;
        }
        if (TryPickColor(colors, out ColorRgba surfaceMuted, "VelaBgHover", "VelaBgSidebar"))
        {
            patch.SurfaceMuted = surfaceMuted;
        }
        if (colors.TryGetValue("VelaScrim", out ColorRgba scrim))
        {
            patch.Scrim = scrim;
        }

        if (colors.TryGetValue("VelaTextPrimary", out ColorRgba foreground))
        {
            patch.Foreground = foreground;
        }
        if (colors.TryGetValue("VelaTextSecondary", out ColorRgba textSecondary))
        {
            patch.TextSecondary = textSecondary;
        }
        if (TryPickColor(colors, out ColorRgba textMuted, "VelaTextMuted", "VelaTextTertiary"))
        {
            patch.TextMuted = textMuted;
        }

        if (colors.TryGetValue("VelaBorderPrimary", out ColorRgba border))
        {
            patch.Border = border;
            patch.BorderStrong = border;
        }
        if (colors.TryGetValue("VelaBorderSecondary", out ColorRgba borderSubtle))
        {
            patch.BorderSubtle = borderSubtle;
        }

        ColorRgba? resolvedAccent = colors.TryGetValue("VelaAccent", out ColorRgba velaAccent)
            ? velaAccent
            : accentColor;
        if (resolvedAccent is { } accent)
        {
            patch.Accent = accent;
            patch.AccentStrong = accent;
            patch.ControlOn = accent;
            patch.ControlFill = accent;
            patch.FocusRing = accent.WithAlpha(0.72f);
        }
        if (colors.TryGetValue("VelaAccentDim", out ColorRgba accentDim))
        {
            patch.AccentSubtle = accentDim;
            patch.ControlOnSubtle = accentDim;
        }
        if (colors.TryGetValue("VelaAccentForeground", out ColorRgba accentFg))
        {
            patch.AccentForeground = accentFg;
            patch.ControlGlyph = accentFg;
        }

        if (colors.TryGetValue("VelaBgInput", out ColorRgba inputBg))
        {
            patch.ControlTrack = inputBg;
        }
        if (colors.TryGetValue("VelaBgHover", out ColorRgba hoverBg))
        {
            patch.ControlTrackHover = hoverBg;
        }

        if (TryPickColor(colors, out ColorRgba success, "VelaStatusConnected", "VelaShellGreen"))
        {
            patch.Success = success;
        }
        if (TryPickColor(colors, out ColorRgba warning, "VelaWarning", "VelaShellYellow"))
        {
            patch.Warning = warning;
        }
        if (TryPickColor(colors, out ColorRgba danger, "VelaError", "VelaShellRed"))
        {
            patch.Danger = danger;
        }
        if (TryPickColor(colors, out ColorRgba info, "VelaInfo", "VelaShellCyan"))
        {
            patch.Info = info;
        }

        if (TryPickPositiveFloat(numbers, out float typeXs, "VelaFontSizeXS", "VelaFontSizeCaption"))
        {
            patch.TypeXS = typeXs;
        }
        if (TryPickPositiveFloat(numbers, out float typeSm, "VelaFontSizeSM", "VelaFontSizeSmall"))
        {
            patch.TypeSM = typeSm;
        }
        if (TryPickPositiveFloat(numbers, out float typeBase, "VelaFontSizeBase", "VelaFontSizeBody"))
        {
            patch.TypeBase = typeBase;
        }
        if (TryPickPositiveFloat(numbers, out float typeLg, "VelaFontSizeLG", "VelaFontSize15"))
        {
            patch.TypeLG = typeLg;
        }
        if (TryPickPositiveFloat(numbers, out float typeXl, "VelaFontSizeXL", "VelaFontSize18"))
        {
            patch.TypeXL = typeXl;
        }
        if (TryPickPositiveFloat(numbers, out float type2Xl, "VelaFontSize2XL", "VelaFontSize20"))
        {
            patch.Type2XL = type2Xl;
        }

        return patch;
    }

    private static bool TryPickColor(IReadOnlyDictionary<string, ColorRgba> colors, out ColorRgba value, string primaryKey, string fallbackKey)
    {
        if (colors.TryGetValue(primaryKey, out value))
        {
            return true;
        }
        return colors.TryGetValue(fallbackKey, out value);
    }

    private static bool TryPickPositiveFloat(IReadOnlyDictionary<string, double> numbers, out float value, string primaryKey, string fallbackKey)
    {
        if (numbers.TryGetValue(primaryKey, out double primary) && primary > 0d && double.IsFinite(primary))
        {
            value = (float)primary;
            return true;
        }
        if (numbers.TryGetValue(fallbackKey, out double fallback) && fallback > 0d && double.IsFinite(fallback))
        {
            value = (float)fallback;
            return true;
        }
        value = 0f;
        return false;
    }

    private static bool TryParseHexByte(char hiChar, char loChar, out byte value)
    {
        if (TryParseHexNibble(hiChar, out int hi) && TryParseHexNibble(loChar, out int lo))
        {
            value = (byte)((hi << 4) | lo);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParseHexNibble(char c, out int nibble)
    {
        if (c is >= '0' and <= '9')
        {
            nibble = c - '0';
            return true;
        }
        if (c is >= 'a' and <= 'f')
        {
            nibble = c - 'a' + 10;
            return true;
        }
        if (c is >= 'A' and <= 'F')
        {
            nibble = c - 'A' + 10;
            return true;
        }
        nibble = 0;
        return false;
    }

    private static void NotifyChanged(PluginHostThemeSnapshot snapshot)
    {
        if (Changed is not { } handlers)
        {
            return;
        }

        foreach (Action<PluginHostThemeSnapshot> handler in handlers.GetInvocationList().Cast<Action<PluginHostThemeSnapshot>>())
        {
            try
            {
                handler(snapshot);
            }
            catch
            {
                // 单个订阅方失败不影响其余订阅方刷新主题。
            }
        }
    }
}
