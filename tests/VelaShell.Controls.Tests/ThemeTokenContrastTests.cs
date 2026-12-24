using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using WowUI.ArcDesign;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Tests;

/// <summary>
/// 调色板令牌与 <see cref="VelaThemeBridge" /> 的硬约束(覆盖全部 12 套内置主题):
/// 1. 通道顺序:强调色派生半透明令牌的 RGB 必须等于强调色本身(防止 #AARRGGBB 与 #RRGGBBAA 写反)。
/// 2. 对比度:正文两档文字(primary / secondary)压在每个容器底色上必须满足 WCAG AA (4.5:1),
///    实心语义底上的前景文字亦须满足 WCAG AA (4.5:1)。
/// 3. ArcDesign 桥接与响应式 <see cref="VelaThemeState" /> 一致性。
/// </summary>
[TestClass]
[TestCategory("ThemeTokens")]
public class ThemeTokenContrastTests
{
    /// <summary>WCAG AA 对正文(小字号)的最低对比度。</summary>
    private const double MinimumContrast = 4.5;

    /// <summary>容器底色家族:任何正文都可能落在其中之一上。</summary>
    private static readonly string[] Surfaces =
        ["VelaBgPage", "VelaBgSidebar", "VelaBgTerminal", "VelaBgSurface", "VelaBgInput", "VelaBgActive", "VelaBgHover"];

    /// <summary>用于承载正文的两档文字令牌(muted/tertiary 是装饰档,不在此列)。</summary>
    private static readonly string[] BodyText = ["VelaTextPrimary", "VelaTextSecondary"];

    /// <summary>
    /// 强调色派生的半透明底色令牌只能改透明度,不能改色相 —— RGB 三通道必须与 VelaAccent 一致。
    /// </summary>
    [TestMethod]
    public void AccentDerivedTokens_KeepTheAccentHue_AcrossAll12Themes()
    {
        Assert.AreEqual(12, UiThemeCatalog.All.Length);

        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaThemeTokens tokens = VelaThemeBridge.BuildTokens(theme);
            ColorRgba accent = tokens.Accent;

            foreach (string key in new[] { "VelaAccentDim", "VelaBgActive" })
            {
                Assert.IsTrue(tokens.TryGetColor(key, out ColorRgba derived), $"{theme.Id} 缺少令牌 {key}");
                if (derived.A == 0xFF)
                {
                    continue; // 暗色主题的 VelaBgActive 是中性不透明底色,不受此约束。
                }
                Assert.AreEqual(
                    (accent.R, accent.G, accent.B),
                    (derived.R, derived.G, derived.B),
                    $"{theme.Id}/{key} = {ColorHex.ToArgbHex(derived)} 的 RGB 与 VelaAccent({ColorHex.ToHex(accent)}) 不符。");
            }
        }
    }

    /// <summary>正文两档文字压在任一容器底色上在全部 12 套主题下都必须达到 WCAG AA 的 4.5:1。</summary>
    [TestMethod]
    public void BodyTextTokens_MeetWcagAaOnEverySurface_AcrossAll12Themes()
    {
        var failures = new List<string>();

        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaThemeTokens tokens = VelaThemeBridge.BuildTokens(theme);
            ColorRgba backdrop = tokens.BgSurface;

            foreach (string surfaceKey in Surfaces)
            {
                Assert.IsTrue(tokens.TryGetColor(surfaceKey, out ColorRgba rawSurface));
                ColorRgba surface = VelaThemeBridge.AlphaComposite(rawSurface, backdrop);

                foreach (string textKey in BodyText)
                {
                    Assert.IsTrue(tokens.TryGetColor(textKey, out ColorRgba rawText));
                    ColorRgba text = VelaThemeBridge.AlphaComposite(rawText, surface);
                    double ratio = VelaThemeBridge.ContrastRatio(text, surface);
                    if (ratio < MinimumContrast)
                    {
                        failures.Add($"{theme.Id}: {textKey} 压在 {surfaceKey} 上只有 {ratio:N2}:1");
                    }
                }
            }
        }

        Assert.IsEmpty(
            failures,
            "以下文字/底色组合达不到 4.5:1:\n  " + string.Join("\n  ", failures));
    }

    /// <summary>实心语义色(Accent/Error/Warning/Success)上的前景文字在全部 12 套主题下均达到 WCAG AA。</summary>
    [TestMethod]
    public void OnSolidForegroundTokens_MeetWcagAa_AcrossAll12ThemesAndCustomAccents()
    {
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaThemeTokens tokens = VelaThemeBridge.BuildTokens(theme);
            Assert.IsGreaterThanOrEqualTo(MinimumContrast, VelaThemeBridge.ContrastRatio(tokens.Accent, tokens.AccentForeground), $"{theme.Id} AccentForeground");
            Assert.IsGreaterThanOrEqualTo(MinimumContrast, VelaThemeBridge.ContrastRatio(tokens.Error, tokens.ErrorForeground), $"{theme.Id} ErrorForeground");
            Assert.IsGreaterThanOrEqualTo(MinimumContrast, VelaThemeBridge.ContrastRatio(tokens.Warning, tokens.WarningForeground), $"{theme.Id} WarningForeground");
            Assert.IsGreaterThanOrEqualTo(MinimumContrast, VelaThemeBridge.ContrastRatio(tokens.StatusConnected, tokens.SuccessForeground), $"{theme.Id} SuccessForeground");
        }

        // 极端自定义强调色也必须经 OnSolid 自动选出合格前景
        foreach (string customHex in new[] { "#FFFFFF", "#000000", "#FFFF00", "#1E3A8A", "#FF5555" })
        {
            VelaThemeTokens customDark = VelaThemeBridge.BuildTokens(UiThemeCatalog.DefaultDark, customHex);
            Assert.IsGreaterThanOrEqualTo(
                MinimumContrast,
                VelaThemeBridge.ContrastRatio(customDark.Accent, customDark.AccentForeground),
                $"Custom accent {customHex} failed AA contrast");

            VelaThemeTokens customLight = VelaThemeBridge.BuildTokens(UiThemeCatalog.DefaultLight, customHex);
            Assert.IsGreaterThanOrEqualTo(
                MinimumContrast,
                VelaThemeBridge.ContrastRatio(customLight.Accent, customLight.AccentForeground),
                $"Custom light accent {customHex} failed AA contrast");
            Assert.AreEqual((customLight.Accent.R, customLight.Accent.G, customLight.Accent.B),
                (customLight.BgActive.R, customLight.BgActive.G, customLight.BgActive.B));
        }
    }

    /// <summary>
    /// 钉住 VelaDark 下 tertiary / muted 天生够不到 AA 的事实,提醒调用方不许用它们承载正文。
    /// </summary>
    [TestMethod]
    public void DecorativeTextTokens_CannotReachAa_SoTheyMustNotCarryBodyText()
    {
        VelaThemeTokens dark = VelaThemeTokens.DefaultDark;
        ColorRgba black = new(0, 0, 0, 255);
        foreach (string textKey in new[] { "VelaTextTertiary", "VelaTextMuted" })
        {
            Assert.IsTrue(dark.TryGetColor(textKey, out ColorRgba c));
            double best = VelaThemeBridge.ContrastRatio(c, black);
            Assert.IsLessThan(
                MinimumContrast,
                best,
                $"Dark/{textKey} 现在配纯黑能到 {best:N2}:1 —— 本测试的前提已失效。");
        }
    }

    [TestMethod]
    public void AllTokenKeys_ResolveViaTryGetColor_AndRoundTripToHexDictionary()
    {
        VelaThemeTokens tokens = VelaThemeTokens.DefaultDark;
        IReadOnlyDictionary<string, string> hexDict = tokens.ToHexDictionary();
        Assert.AreEqual(VelaThemeTokens.AllTokenKeys.Count, hexDict.Count);

        foreach (string key in VelaThemeTokens.AllTokenKeys)
        {
            Assert.IsTrue(tokens.TryGetColor(key, out ColorRgba expected), $"TryGetColor failed for {key}");
            Assert.IsTrue(hexDict.TryGetValue(key, out string? hex), $"ToHexDictionary missing {key}");
            Assert.IsTrue(ColorHex.TryParseHex(hex, out ColorRgba parsed), $"Invalid hex '{hex}' for {key}");
            Assert.AreEqual(expected, parsed, $"Round-trip mismatch for {key}");
        }

        Assert.IsFalse(tokens.TryGetColor("VelaNonExistentToken", out _));
    }

    [TestMethod]
    public void DefaultDarkAndLight_MatchCanonicalDesignSystemValues()
    {
        VelaThemeTokens dark = VelaThemeTokens.DefaultDark;
        Assert.AreEqual("#191A21", ColorHex.ToHex(dark.BgPage));
        Assert.AreEqual("#282A36", ColorHex.ToHex(dark.BgTerminal));
        Assert.AreEqual("#BD93F9", ColorHex.ToHex(dark.Accent));
        Assert.AreEqual("#9908080A", ColorHex.ToArgbHex(dark.Scrim));
        Assert.AreEqual(8, dark.AccentPalette.Length);
        Assert.AreEqual(6, dark.SyncChannels.Length);
        Assert.AreEqual(12, dark.TeamColors.Length);
        Assert.AreEqual(12, dark.TeamColorsDim.Length);

        VelaThemeTokens light = VelaThemeTokens.DefaultLight;
        Assert.AreEqual("#F2EDDA", ColorHex.ToHex(light.BgPage));
        Assert.AreEqual("#FFFBEB", ColorHex.ToHex(light.BgTerminal));
        Assert.AreEqual("#644AC9", ColorHex.ToHex(light.Accent));
        Assert.AreEqual("#22644AC9", ColorHex.ToArgbHex(light.BgActive));
        Assert.AreEqual("#99494741", ColorHex.ToArgbHex(light.Scrim));
    }

    [TestMethod]
    public void VelaThemeBridge_MapsAll12ThemesToArcDesignAndStateUpdatesAtomically()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arcProvider = new ArcConfigProvider(ArcThemeConfig.DarkCompact, scheduler);
        var state = new VelaThemeState(UiThemeCatalog.DefaultDark, arcProvider: arcProvider, scheduler: scheduler);

        int observedChanges = 0;
        using var effect = new ReactiveEffect(() =>
        {
            _ = state.Tokens.Value;
            _ = arcProvider.Theme.Value;
            observedChanges++;
        }, scheduler);
        Assert.AreEqual(1, observedChanges);

        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            VelaArcTheme mapped = state.ApplyTheme(theme);
            scheduler.FlushFrame();

            ArcGlobalToken arcGlobal = mapped.ResolveArcGlobalToken();
            Assert.AreEqual(theme.IsDark, arcGlobal.IsDark, $"{theme.Id} IsDark");
            Assert.AreEqual(mapped.Tokens.BgPage, arcGlobal.Background, $"{theme.Id} Background");
            Assert.AreEqual(mapped.Tokens.BgTerminal, arcGlobal.Surface, $"{theme.Id} Surface");
            Assert.AreEqual(mapped.Tokens.BgSurface, arcGlobal.SurfaceRaised, $"{theme.Id} SurfaceRaised");
            Assert.AreEqual(mapped.Tokens.TextPrimary, arcGlobal.Foreground, $"{theme.Id} Foreground");
            Assert.AreEqual(mapped.Tokens.Accent, arcGlobal.Accent, $"{theme.Id} Accent");
            Assert.AreEqual(theme.Id, state.Tokens.Value.ThemeId);
        }

        // 字号阶梯缩放(基准 13 -> 26 时所有字号翻倍)
        Assert.AreEqual(13f, state.FontSize13);
        Assert.AreEqual(11f, state.FontSizeDesc);
        state.ApplyFontSettings(uiFontSize: 26f, uiFontFamily: "Segoe UI", uiMonoFontFamily: "Cascadia Mono");
        Assert.AreEqual(26f, state.UiFontSize.Value);
        Assert.AreEqual(22f, state.FontSize11);
        Assert.AreEqual(22f, state.FontSizeDesc);
        Assert.AreEqual("Segoe UI", state.UiFontFamily.Value);
        Assert.AreEqual("Cascadia Mono", state.UiMonoFontFamily.Value);
    }
}
