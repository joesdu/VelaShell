using System.Collections.Immutable;
using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.Controls.Themes;

/// <summary>
/// 一次主题映射同时产出的 VelaShell 语义令牌与 ArcDesign 主题配置包。
/// </summary>
/// <param name="Tokens">完整的 VelaShell 强类型语义令牌。</param>
/// <param name="ArcConfig">对应的 ArcDesign 顶层配置。</param>
/// <param name="GlobalPatch">把 ArcDesign 全局表面 / 文本 / 边框 / 语义色对齐到当前 VelaShell 主题的增量补丁。</param>
public readonly record struct VelaArcTheme(
    VelaThemeTokens Tokens,
    ArcThemeConfig ArcConfig,
    ArcGlobalTokenPatch GlobalPatch)
{
    /// <summary>将本主题包应用到指定的 <see cref="ArcConfigProvider" />。</summary>
    public void ApplyTo(ArcConfigProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        provider.UpdateTheme(ArcConfig, GlobalPatch);
    }

    /// <summary>解析出完整生效的 <see cref="ArcGlobalToken" />(已叠加 <see cref="GlobalPatch" />)。</summary>
    public ArcGlobalToken ResolveArcGlobalToken() => ArcConfig.ResolveArcToken(GlobalPatch);
}

/// <summary>
/// VelaShell 种子调色板(<see cref="UiTheme" /> / <see cref="UiThemePalette" />)到
/// <see cref="VelaThemeTokens" /> 与 <see cref="ArcThemeConfig" /> + <see cref="ArcGlobalTokenPatch" />
/// 的唯一派生桥接层,并内置 WCAG 相对亮度与对比度校验工具。
/// </summary>
public static class VelaThemeBridge
{
    private static readonly ColorRgba PureBlack = new(0, 0, 0, 255);
    private static readonly ColorRgba PureWhite = new(255, 255, 255, 255);
    private static readonly ColorRgba TransparentColor = new(0, 0, 0, 0);

    // 滚动条中性灰(见 DESIGN.md §5.8 与原 ThemeTokenApplier):仅按明暗分两套,故意不染主题色。
    private static readonly ColorRgba DarkScrollThumb = new(0x95, 0x95, 0x95, 0xFF);
    private static readonly ColorRgba LightScrollThumb = new(0x8C, 0x8C, 0x8C, 0xFF);
    private static readonly ColorRgba DarkScrollThumbHover = new(0xB9, 0xB9, 0xB9, 0xFF);
    private static readonly ColorRgba LightScrollThumbHover = new(0x6B, 0x6B, 0x6B, 0xFF);
    private static readonly ColorRgba DarkScrollThumbPressed = new(0xD6, 0xD6, 0xD6, 0xFF);
    private static readonly ColorRgba LightScrollThumbPressed = new(0x4A, 0x4A, 0x4A, 0xFF);
    private static readonly ColorRgba DarkScrollArrow = new(0x95, 0x95, 0x95, 0xFF);
    private static readonly ColorRgba LightScrollArrow = new(0x5D, 0x5D, 0x5D, 0xFF);
    private static readonly ColorRgba DarkScrollArrowHover = new(0xE8, 0xE8, 0xE8, 0xFF);
    private static readonly ColorRgba LightScrollArrowHover = new(0x1F, 0x1F, 0x1F, 0xFF);
    private static readonly ColorRgba DarkScrollArrowDisabled = new(0x5A, 0x5A, 0x5A, 0xFF);
    private static readonly ColorRgba LightScrollArrowDisabled = new(0xAF, 0xAF, 0xAF, 0xFF);
    private static readonly ColorRgba DarkScrollBtnHover = new(0xFF, 0xFF, 0xFF, 0x1A);
    private static readonly ColorRgba LightScrollBtnHover = new(0x00, 0x00, 0x00, 0x14);
    private static readonly ColorRgba DarkScrollBtnPressed = new(0xFF, 0xFF, 0xFF, 0x2E);
    private static readonly ColorRgba LightScrollBtnPressed = new(0x00, 0x00, 0x00, 0x26);

    // 自绘窗体/浮层的统一两层阴影(DESIGN.md §4.5: reach = offsetY + blur <= 16)。
    private static readonly BoxShadowToken DarkShadowWindow = new(
        new BoxShadowLayer(0f, 1f, 3f, 0f, new ColorRgba(0, 0, 0, 0x40)),
        new BoxShadowLayer(0f, 4f, 12f, 0f, new ColorRgba(0, 0, 0, 0x66)),
        LayerCount: 2);

    private static readonly BoxShadowToken LightShadowWindow = new(
        new BoxShadowLayer(0f, 1f, 3f, 0f, new ColorRgba(0, 0, 0, 0x1A)),
        new BoxShadowLayer(0f, 4f, 12f, 0f, new ColorRgba(0, 0, 0, 0x33)),
        LayerCount: 2);

    /// <summary>把内置主题(<see cref="UiTheme" />)与可选自定义强调色展开为完整的 <see cref="VelaThemeTokens" />。</summary>
    public static VelaThemeTokens BuildTokens(UiTheme theme, string? customAccentHex = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return BuildTokens(theme.Palette, theme.IsDark, theme.Id, theme.Name, customAccentHex);
    }

    /// <summary>把种子调色板(<see cref="UiThemePalette" />)与可选自定义强调色展开为完整的 <see cref="VelaThemeTokens" />。</summary>
    public static VelaThemeTokens BuildTokens(
        UiThemePalette palette,
        bool isDark,
        string themeId = "custom",
        string themeName = "Custom",
        string? customAccentHex = null)
    {
        ArgumentNullException.ThrowIfNull(palette);

        ColorRgba accent = ParseSeed(palette.Accent);
        ColorRgba accentForeground = ParseSeed(palette.AccentForeground);
        ColorRgba bgActive = ParseSeed(palette.BgActive);

        if (!string.IsNullOrWhiteSpace(customAccentHex)
            && ColorHex.TryParseHex(customAccentHex, out ColorRgba parsedCustom))
        {
            accent = new ColorRgba(parsedCustom.R, parsedCustom.G, parsedCustom.B, 255);
            accentForeground = OnSolid(accent, accentForeground);
            if (!isDark && bgActive.A < 255)
            {
                bgActive = WithAlpha(accent, bgActive.A);
            }
        }

        ColorRgba info = ParseSeed(palette.Info);
        ColorRgba success = ParseSeed(palette.Success);
        ColorRgba warning = ParseSeed(palette.Warning);
        ColorRgba yellow = ParseSeed(palette.Yellow);
        ColorRgba error = ParseSeed(palette.Error);
        ColorRgba magenta = ParseSeed(palette.Magenta);
        ColorRgba textPrimary = ParseSeed(palette.TextPrimary);
        ColorRgba textSecondary = ParseSeed(palette.TextSecondary);
        ColorRgba textTertiary = ParseSeed(palette.TextTertiary);
        ColorRgba textMuted = ParseSeed(palette.TextMuted);
        ColorRgba borderPrimary = ParseSeed(palette.BorderPrimary);
        ColorRgba borderSecondary = ParseSeed(palette.BorderSecondary);
        ColorRgba bgPage = ParseSeed(palette.BgPage);
        ColorRgba bgSidebar = ParseSeed(palette.BgSidebar);
        ColorRgba bgTerminal = ParseSeed(palette.BgTerminal);
        ColorRgba bgSurface = ParseSeed(palette.BgSurface);
        ColorRgba bgHover = ParseSeed(palette.BgHover);
        ColorRgba bgInput = ParseSeed(palette.BgInput);
        ColorRgba bgTabInactive = ParseSeed(palette.BgTabInactive);
        ColorRgba folderIcon = ParseSeed(palette.FolderIcon);
        ColorRgba traceLand = ParseSeed(palette.TraceLand);
        ColorRgba traceBorder = ParseSeed(palette.TraceBorder);

        ColorRgba scrimBase = Blend(bgPage, PureBlack, 0.3);
        byte dim = isDark ? (byte)0x38 : (byte)0x28;
        byte subtleDim = isDark ? (byte)0x28 : (byte)0x20;

        ColorRgba team5 = Blend(warning, error, 0.5);
        ColorRgba team6 = Blend(info, success, 0.5);
        ColorRgba team7 = Blend(magenta, accent, 0.5);
        ColorRgba team8 = Blend(success, yellow, 0.5);
        ColorRgba team9 = Blend(info, accent, 0.5);
        ColorRgba team10 = Blend(error, magenta, 0.5);
        ColorRgba team11 = Blend(info, magenta, 0.5);

        ImmutableArray<ColorRgba> teamColors =
        [
            info, accent, magenta, yellow, success,
            team5, team6, team7, team8, team9, team10, team11
        ];
        ImmutableArray<ColorRgba> teamColorsDim =
        [
            WithAlpha(info, dim), WithAlpha(accent, dim), WithAlpha(magenta, dim),
            WithAlpha(yellow, dim), WithAlpha(success, dim), WithAlpha(team5, dim),
            WithAlpha(team6, dim), WithAlpha(team7, dim), WithAlpha(team8, dim),
            WithAlpha(team9, dim), WithAlpha(team10, dim), WithAlpha(team11, dim)
        ];

        ImmutableArray<ColorRgba> accentPalette =
        [
            info, success, warning, magenta, accent, yellow, error, Blend(info, accent, 0.5)
        ];

        ImmutableArray<ColorRgba> syncChannels =
        [
            magenta, info, warning, success, accent, error
        ];

        return new VelaThemeTokens
        {
            ThemeId = themeId,
            ThemeName = themeName,
            IsDark = isDark,

            BgPage = bgPage,
            BgSidebar = bgSidebar,
            BgTerminal = bgTerminal,
            BgSftpPanel = bgTerminal,
            BgDockDocument = bgTerminal,
            BgSurface = bgSurface,
            BgContentHeader = bgSurface,
            BgHover = bgHover,
            BgActive = bgActive,
            BgInput = bgInput,
            TabActiveBg = bgTerminal,
            TabInactiveBg = bgTabInactive,
            Scrim = WithAlpha(scrimBase, 0x99),
            ScrimStrong = WithAlpha(scrimBase, 0xCC),

            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            TextTertiary = textTertiary,
            TextMuted = textMuted,
            BorderPrimary = borderPrimary,
            BorderSecondary = borderSecondary,

            Accent = accent,
            AccentDim = WithAlpha(accent, isDark ? (byte)0x30 : (byte)0x1A),
            AccentForeground = accentForeground,
            AccentText = accent,

            StatusConnected = success,
            StatusConnecting = yellow,
            StatusDisconnected = error,
            Warning = warning,
            Error = error,
            Info = info,
            ErrorForeground = OnSolid(error, accentForeground),
            WarningForeground = OnSolid(warning, accentForeground),
            SuccessForeground = OnSolid(success, accentForeground),
            DangerHover = WithAlpha(error, 0xE6),
            ErrorSurface = WithAlpha(error, 0x26),
            DropTargetGroup = WithAlpha(yellow, 0x20),
            DropTargetRemove = WithAlpha(error, 0x20),

            FileFolderIcon = folderIcon,
            FileDirName = info,

            AccentPalette = accentPalette,
            SyncChannels = syncChannels,

            GaugeCpu = info,
            GaugeMemory = accent,
            GaugeWarn = yellow,
            GaugeCritical = error,
            GaugeTrack = borderSecondary,

            TraceLine = info,
            TraceLineDim = Blend(info, bgPage, 0.5),
            TraceLand = traceLand,
            TraceBorder = traceBorder,
            TraceLabelBg = WithAlpha(isDark ? bgPage : bgTerminal, isDark ? (byte)0xD2 : (byte)0xE6),

            ShellWhite = textPrimary,
            ShellGreen = success,
            ShellCyan = info,
            ShellBlue = accent,
            ShellYellow = yellow,
            ShellRed = error,
            ShellMagenta = magenta,
            ShellSubtle = textTertiary,
            ShellGreenDim = WithAlpha(success, dim),
            ShellCyanDim = WithAlpha(info, dim),
            ShellBlueDim = WithAlpha(accent, dim),
            ShellYellowDim = WithAlpha(yellow, dim),
            ShellRedDim = WithAlpha(error, dim),
            ShellMagentaDim = WithAlpha(magenta, dim),
            ShellSubtleDim = WithAlpha(textTertiary, subtleDim),

            TeamColors = teamColors,
            TeamColorsDim = teamColorsDim,

            Heat1 = WithAlpha(textTertiary, isDark ? (byte)0x50 : (byte)0x28),
            Heat2 = WithAlpha(info, isDark ? (byte)0x55 : (byte)0x33),
            Heat3 = WithAlpha(accent, isDark ? (byte)0x55 : (byte)0x44),
            Heat4 = WithAlpha(yellow, isDark ? (byte)0x55 : (byte)0x44),
            Heat5 = WithAlpha(error, isDark ? (byte)0x66 : (byte)0x55),
            ChartLabelBg = WithAlpha(bgTerminal, isDark ? (byte)0xC0 : (byte)0xD0),

            ScrollBarTrackFill = TransparentColor,
            ScrollBarThumbFill = isDark ? DarkScrollThumb : LightScrollThumb,
            ScrollBarThumbFillPointerOver = isDark ? DarkScrollThumbHover : LightScrollThumbHover,
            ScrollBarThumbFillPressed = isDark ? DarkScrollThumbPressed : LightScrollThumbPressed,
            ScrollBarThumbFillDisabled = TransparentColor,
            ScrollBarArrowFill = isDark ? DarkScrollArrow : LightScrollArrow,
            ScrollBarArrowFillPointerOver = isDark ? DarkScrollArrowHover : LightScrollArrowHover,
            ScrollBarArrowFillDisabled = isDark ? DarkScrollArrowDisabled : LightScrollArrowDisabled,
            ScrollBarButtonBackgroundPointerOver = isDark ? DarkScrollBtnHover : LightScrollBtnHover,
            ScrollBarButtonBackgroundPressed = isDark ? DarkScrollBtnPressed : LightScrollBtnPressed,

            ShadowWindow = isDark ? DarkShadowWindow : LightShadowWindow,
        };
    }

    /// <summary>
    /// 一次性将 <see cref="UiTheme" /> 映射为 <see cref="VelaThemeTokens" /> 与对应的
    /// <see cref="ArcThemeConfig" /> + <see cref="ArcGlobalTokenPatch" />。
    /// </summary>
    public static VelaArcTheme BuildArcTheme(
        UiTheme theme,
        string? customAccentHex = null,
        float? fontSize = null,
        ArcDensity density = ArcDensity.Compact,
        ArcMotionLevel motionLevel = ArcMotionLevel.Full)
    {
        ArgumentNullException.ThrowIfNull(theme);
        VelaThemeTokens tokens = BuildTokens(theme, customAccentHex);
        return new VelaArcTheme(
            tokens,
            BuildArcConfig(tokens, fontSize, density, motionLevel),
            BuildArcGlobalPatch(tokens, fontSize));
    }

    /// <summary>
    /// 一次性将 <see cref="UiThemePalette" /> 映射为 <see cref="VelaThemeTokens" /> 与对应的
    /// <see cref="ArcThemeConfig" /> + <see cref="ArcGlobalTokenPatch" />。
    /// </summary>
    public static VelaArcTheme BuildArcTheme(
        UiThemePalette palette,
        bool isDark,
        string themeId = "custom",
        string themeName = "Custom",
        string? customAccentHex = null,
        float? fontSize = null,
        ArcDensity density = ArcDensity.Compact,
        ArcMotionLevel motionLevel = ArcMotionLevel.Full)
    {
        VelaThemeTokens tokens = BuildTokens(palette, isDark, themeId, themeName, customAccentHex);
        return new VelaArcTheme(
            tokens,
            BuildArcConfig(tokens, fontSize, density, motionLevel),
            BuildArcGlobalPatch(tokens, fontSize));
    }

    /// <summary>由 <see cref="VelaThemeTokens" /> 构造 <see cref="ArcThemeConfig" />。</summary>
    public static ArcThemeConfig BuildArcConfig(
        VelaThemeTokens tokens,
        float? fontSize = null,
        ArcDensity density = ArcDensity.Compact,
        ArcMotionLevel motionLevel = ArcMotionLevel.Full)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new ArcThemeConfig
        {
            Appearance = tokens.IsDark ? ArcAppearance.Dark : ArcAppearance.Light,
            CustomAccentSeed = tokens.Accent,
            Density = density,
            CornerStyle = ArcCornerStyle.Compact,
            MotionLevel = motionLevel,
            FontSize = fontSize,
        };
    }

    /// <summary>
    /// 由 <see cref="VelaThemeTokens" /> 构造 <see cref="ArcGlobalTokenPatch" />,
    /// 让 ArcDesign 内置控件(按钮、输入框、弹层、菜单、滚动条等)以及使用 <c>ArcGlobalToken</c> 的
    /// 插件视图无缝贴合 VelaShell 的 12 套具名主题与界面字号阶梯。
    /// </summary>
    public static ArcGlobalTokenPatch BuildArcGlobalPatch(VelaThemeTokens tokens, float? fontSize = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ColorRgba accentStrong = tokens.IsDark
            ? FastColor.Lighten(tokens.Accent, 0.1f)
            : FastColor.Darken(tokens.Accent, 0.1f);
        float baseSize = fontSize is { } fs && float.IsFinite(fs) && fs >= VelaThemeState.MinScaledFontSize
            ? fs
            : VelaThemeState.BaseDesignFontSize;

        static float ScaleType(float designSize, float uiBase) =>
            MathF.Max(VelaThemeState.MinScaledFontSize, MathF.Round(designSize * (uiBase / VelaThemeState.BaseDesignFontSize)));

        return new ArcGlobalTokenPatch
        {
            Background = tokens.BgPage,
            Surface = tokens.BgTerminal,
            SurfaceRaised = tokens.BgSurface,
            SurfaceMuted = tokens.BgSidebar,
            Scrim = tokens.Scrim,
            Foreground = tokens.TextPrimary,
            TextSecondary = tokens.TextSecondary,
            TextMuted = tokens.TextTertiary,
            Border = tokens.BorderPrimary,
            BorderSubtle = tokens.BorderPrimary,
            BorderStrong = tokens.BorderSecondary,
            Accent = tokens.Accent,
            AccentStrong = accentStrong,
            AccentSubtle = tokens.AccentDim,
            AccentForeground = tokens.AccentForeground,
            ControlOn = tokens.Accent,
            ControlOnSubtle = tokens.AccentDim,
            ControlGlyph = tokens.AccentForeground,
            ControlTrack = tokens.BorderSecondary,
            ControlTrackHover = tokens.BgHover,
            ControlFill = tokens.AccentDim,
            Success = tokens.StatusConnected,
            Warning = tokens.Warning,
            Danger = tokens.Error,
            Info = tokens.Info,
            SuccessSubtle = tokens.ShellGreenDim,
            WarningSubtle = tokens.ShellYellowDim,
            DangerSubtle = tokens.ErrorSurface,
            InfoSubtle = tokens.ShellCyanDim,
            Series1 = tokens.Info,
            Series2 = tokens.ShellMagenta,
            Series3 = tokens.StatusConnected,
            Series4 = tokens.Warning,
            FocusRing = tokens.Accent.WithAlpha(0.72f),
            FocusRingWidth = 2f,
            ShadowFloating = tokens.ShadowWindow,
            RadiusXS = 2f,
            RadiusSM = 3f,
            RadiusControl = 3f,
            RadiusPanel = 6f,
            RadiusSurface = 8f,
            RadiusOuter = 8f,
            TypeXS = ScaleType(11f, baseSize),
            TypeSM = ScaleType(12f, baseSize),
            TypeBase = ScaleType(13f, baseSize),
            TypeLG = ScaleType(15f, baseSize),
            TypeXL = ScaleType(18f, baseSize),
            Type2XL = ScaleType(20f, baseSize),
            Type3XL = ScaleType(24f, baseSize),
            Type4XL = ScaleType(28f, baseSize),
            Type5XL = ScaleType(34f, baseSize),
        };
    }

    /// <summary>
    /// 选择压在实心语义色上的文字/图标前景:优先采用主题自定的 <paramref name="preferredForeground" />,
    /// 当对比度不足 WCAG AA(4.5:1) 时回退至纯黑/纯白中对比度更高的一侧。
    /// </summary>
    public static ColorRgba OnSolid(ColorRgba fill, ColorRgba preferredForeground) =>
        ContrastRatio(fill, preferredForeground) >= 4.5
            ? preferredForeground
            : ContrastRatio(fill, PureBlack) >= ContrastRatio(fill, PureWhite) ? PureBlack : PureWhite;

    /// <summary>WCAG 2.1 相对对比度(1:1 ~ 21:1)。</summary>
    public static double ContrastRatio(ColorRgba a, ColorRgba b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>WCAG 2.1 sRGB 相对亮度(0 ~ 1)。</summary>
    public static double RelativeLuminance(ColorRgba color) =>
        (0.2126 * Linearize(color.R)) + (0.7152 * Linearize(color.G)) + (0.0722 * Linearize(color.B));

    /// <summary>按标准 alpha 合成计算半透明前景压在不透明基底上的实际观感色。</summary>
    public static ColorRgba AlphaComposite(ColorRgba foreground, ColorRgba background)
    {
        if (foreground.A == 255)
        {
            return foreground;
        }
        double a = foreground.A / 255.0;
        return new ColorRgba(
            (byte)Math.Round((a * foreground.R) + ((1.0 - a) * background.R)),
            (byte)Math.Round((a * foreground.G) + ((1.0 - a) * background.G)),
            (byte)Math.Round((a * foreground.B) + ((1.0 - a) * background.B)),
            255);
    }

    /// <summary>按比例把 <paramref name="top" /> 混入 <paramref name="bottom" />(输出不透明色)。</summary>
    public static ColorRgba Blend(ColorRgba top, ColorRgba bottom, double ratio) =>
        new(
            (byte)Math.Round((top.R * ratio) + (bottom.R * (1.0 - ratio))),
            (byte)Math.Round((top.G * ratio) + (bottom.G * (1.0 - ratio))),
            (byte)Math.Round((top.B * ratio) + (bottom.B * (1.0 - ratio))),
            255);

    /// <summary>保留 RGB 通道并替换 Alpha 字节。</summary>
    public static ColorRgba WithAlpha(ColorRgba color, byte alpha) =>
        new(color.R, color.G, color.B, alpha);

    private static double Linearize(byte channel)
    {
        double value = channel / 255.0;
        return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static ColorRgba ParseSeed(string hex) =>
        ColorHex.TryParseHex(hex, out ColorRgba color)
            ? color
            : throw new ArgumentException($"Invalid theme color literal: '{hex}'.", nameof(hex));
}
