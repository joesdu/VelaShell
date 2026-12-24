using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.Tests.Services;

/// <summary>
/// 主题令牌桥接层(<see cref="VelaThemeBridge" /> / <see cref="VelaThemeTokens" /> / <see cref="ThemeTokenApplier" />)的硬约束:
/// 覆盖 12 套内置主题的完整令牌键集、ArcDesign 全局令牌补丁对齐、热切换无残留、自定义强调色复位与 WCAG AA 对比度。
/// </summary>
[TestClass]
[TestCategory("ThemeTokens")]
public sealed class ThemeTokenApplierTests
{
    private static ColorRgba Hex(string literal)
    {
        Assert.IsTrue(ColorHex.TryParseHex(literal, out ColorRgba parsed), $"非法色值:{literal}");
        return parsed;
    }

    [TestMethod]
    public void EveryTheme_WritesTheSameTokenKeySet()
    {
        string[] expected = [.. ThemeTokenApplier.TokenKeys.Order(StringComparer.Ordinal)];
        Assert.IsNotEmpty(expected);
        Assert.AreEqual(12, UiThemeCatalog.All.Length, "预期覆盖全部 12 套内置主题。");

        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            IReadOnlyDictionary<string, ColorRgba> tokens = ThemeTokenApplier.BuildTokens(theme);
            string[] actual = [.. tokens.Keys.Order(StringComparer.Ordinal)];
            Assert.AreSequenceEqual(expected, actual, $"{theme.Name} 写出的令牌集合与其它主题不一致。");

            VelaThemeTokens typed = ThemeTokenApplier.BuildTypedTokens(theme);
            Assert.AreEqual(2, typed.ShadowWindow.LayerCount, $"{theme.Name} 应提供两层浮层投影令牌。");
            Assert.AreSequenceEqual(expected, [.. typed.ToHexDictionary().Keys.Order(StringComparer.Ordinal)]);
            Assert.AreSequenceEqual(expected, [.. typed.ToCssHexDictionary().Keys.Order(StringComparer.Ordinal)]);
        }
    }

    /// <summary>
    /// 每套主题映射出的 <see cref="ArcThemeConfig" /> 与 <see cref="ArcGlobalTokenPatch" /> 必须与
    /// <see cref="VelaThemeTokens" /> 精确对齐,确保 ArcDesign 控件无缝贴合全部 12 套主题。
    /// </summary>
    [TestMethod]
    public void EveryTheme_MapsArcDesignGlobalTokensConsistently()
    {
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaArcTheme mapped = VelaThemeBridge.BuildArcTheme(theme);
            VelaThemeTokens tokens = mapped.Tokens;
            ArcGlobalToken resolved = mapped.ResolveArcGlobalToken();

            Assert.AreEqual(theme.IsDark ? ArcAppearance.Dark : ArcAppearance.Light, mapped.ArcConfig.Appearance, theme.Name);
            Assert.AreEqual(tokens.BgPage, resolved.Background, $"{theme.Name} Background");
            Assert.AreEqual(tokens.BgTerminal, resolved.Surface, $"{theme.Name} Surface");
            Assert.AreEqual(tokens.BgSurface, resolved.SurfaceRaised, $"{theme.Name} SurfaceRaised");
            Assert.AreEqual(tokens.BgSidebar, resolved.SurfaceMuted, $"{theme.Name} SurfaceMuted");
            Assert.AreEqual(tokens.TextPrimary, resolved.Foreground, $"{theme.Name} Foreground");
            Assert.AreEqual(tokens.TextSecondary, resolved.TextSecondary, $"{theme.Name} TextSecondary");
            Assert.AreEqual(tokens.Accent, resolved.Accent, $"{theme.Name} Accent");
            Assert.AreEqual(tokens.AccentForeground, resolved.AccentForeground, $"{theme.Name} AccentForeground");
            Assert.AreEqual(tokens.StatusConnected, resolved.Success, $"{theme.Name} Success");
            Assert.AreEqual(tokens.Warning, resolved.Warning, $"{theme.Name} Warning");
            Assert.AreEqual(tokens.Error, resolved.Danger, $"{theme.Name} Danger");
            Assert.AreEqual(tokens.Info, resolved.Info, $"{theme.Name} Info");
        }
    }

    /// <summary>切主题是整套原子重写:上一套的值一个都不能留下。</summary>
    [TestMethod]
    public void SwitchingThemes_LeavesNoStaleValues()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            _ = ThemeTokenApplier.Apply(UiThemeCatalog.Get("dark"));
            VelaArcTheme applied = ThemeTokenApplier.Apply(UiThemeCatalog.Get("github-light"));

            VelaThemeTokens expected = ThemeTokenApplier.BuildTypedTokens(UiThemeCatalog.Get("github-light"));
            VelaThemeTokens active = ui.ThemeState.Tokens.Peek();

            foreach (string key in ThemeTokenApplier.TokenKeys)
            {
                Assert.IsTrue(expected.TryGetColor(key, out ColorRgba expectedColor));
                Assert.IsTrue(active.TryGetColor(key, out ColorRgba actualColor));
                Assert.AreEqual(expectedColor, actualColor, $"令牌 {key} 在换主题后仍留着上一套的值。");
            }
            Assert.IsFalse(active.IsDark);
            Assert.AreEqual(ArcAppearance.Light, applied.ArcConfig.Appearance);
            Assert.AreEqual(expected.BgPage, applied.ResolveArcGlobalToken().Background);
        });
    }

    /// <summary>清空自定义强调色时,要落回当前主题自己的强调色(例如 Tokyo Night 的蓝,而不是 VelaDark 的紫)。</summary>
    [TestMethod]
    public void ResetAccent_RestoresTheThemesOwnAccent_NotTheDefaultOne()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            UiTheme midnight = UiThemeCatalog.Get("tokyo-night");
            _ = ThemeTokenApplier.Apply(midnight, customAccent: "#FF0000");
            Assert.AreEqual(new ColorRgba(0xFF, 0x00, 0x00, 0xFF), ui.ThemeState.Tokens.Peek().Accent);

            _ = ThemeTokenApplier.ResetAccent(midnight);
            VelaThemeTokens restored = ui.ThemeState.Tokens.Peek();

            ColorRgba expectedAccent = Hex(midnight.Palette.Accent);
            Assert.AreEqual(expectedAccent, restored.Accent);
            Assert.AreEqual(Hex(midnight.Palette.AccentForeground), restored.AccentForeground);
            Assert.AreEqual((expectedAccent.R, expectedAccent.G, expectedAccent.B),
                (restored.AccentDim.R, restored.AccentDim.G, restored.AccentDim.B),
                "淡底只能改透明度,不能改色相。");
            Assert.AreNotEqual((byte)0xFF, restored.AccentDim.A, "淡底必须是半透明的。");
        });
    }

    /// <summary>压在实心语义色上的字必须在每一套主题上都达到 WCAG AA(4.5:1)。</summary>
    [TestMethod]
    public void OnSolidForegrounds_MeetWcagAaOnEveryTheme()
    {
        (string Fill, string Foreground)[] pairs =
        [
            ("VelaError", "VelaErrorForeground"),
            ("VelaWarning", "VelaWarningForeground"),
            ("VelaStatusConnected", "VelaSuccessForeground"),
        ];
        var failures = new List<string>();
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            IReadOnlyDictionary<string, ColorRgba> tokens = ThemeTokenApplier.BuildTokens(theme);
            foreach ((string fill, string foreground) in pairs)
            {
                double ratio = VelaThemeBridge.ContrastRatio(tokens[fill], tokens[foreground]);
                if (ratio < 4.5)
                {
                    failures.Add($"{theme.Name} {foreground} 压在 {fill} 上只有 {ratio:F2}:1");
                }
            }
        }
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }

    /// <summary>遮罩必须真的能压暗底下的最亮表面(终端底),且重档比轻档更暗。</summary>
    [TestMethod]
    public void Scrims_ActuallyDarkenTheBrightestSurface()
    {
        var failures = new List<string>();
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            IReadOnlyDictionary<string, ColorRgba> tokens = ThemeTokenApplier.BuildTokens(theme);
            ColorRgba under = Hex(theme.Palette.BgTerminal);
            double baseline = VelaThemeBridge.RelativeLuminance(under);
            double previous = double.MaxValue;
            foreach (string key in new[] { "VelaScrim", "VelaScrimStrong" })
            {
                ColorRgba scrim = tokens[key];
                Assert.AreNotEqual((byte)0xFF, scrim.A, $"{theme.Name} 的 {key} 必须是半透明的。");
                double lit = VelaThemeBridge.RelativeLuminance(VelaThemeBridge.AlphaComposite(scrim, under));
                double drop = 1 - (lit / baseline);
                if (drop < 0.35)
                {
                    failures.Add($"{theme.Name} 的 {key} 压在 {theme.Palette.BgTerminal} 上只压暗了 {drop:P0}");
                }
                if (lit >= previous)
                {
                    failures.Add($"{theme.Name} 的 VelaScrimStrong 没有比 VelaScrim 更暗。");
                }
                previous = lit;
            }
        }
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    public void ScrollBarTrack_RemainsTransparentAcrossThemes()
    {
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaThemeTokens tokens = ThemeTokenApplier.BuildTypedTokens(theme);
            Assert.AreEqual((byte)0, tokens.ScrollBarTrackFill.A, theme.Name);
        }
    }

    [TestMethod]
    public void StaticDefaultDarkAndLight_MatchThemeCatalogDefaults()
    {
        AssertTokenDictionariesEqual(
            ThemeTokenApplier.BuildTypedTokens(UiThemeCatalog.DefaultDark).ToHexDictionary(),
            VelaThemeTokens.DefaultDark.ToHexDictionary());
        AssertTokenDictionariesEqual(
            ThemeTokenApplier.BuildTypedTokens(UiThemeCatalog.DefaultLight).ToHexDictionary(),
            VelaThemeTokens.DefaultLight.ToHexDictionary());
    }

    private static void AssertTokenDictionariesEqual(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual)
    {
        Assert.HasCount(expected.Count, actual);
        foreach ((string key, string value) in expected)
        {
            Assert.IsTrue(actual.TryGetValue(key, out string? actualValue), $"缺少令牌 {key}");
            Assert.AreEqual(value, actualValue, $"令牌 {key} 值不一致");
        }
    }
}
