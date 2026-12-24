using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 终端配色的三层叠加：控件自带明暗缺省 → 宿主下发的主题配色 → 用户改过的单色。
/// </summary>
[TestClass]
[TestCategory("TerminalPalette")]
public class ThemePaletteLayeringTests
{
    [TestMethod]
    public void ThemePalette_ReplacesTheBuiltInDefaults()
    {
        using var control = new VelaTerminalControl();
        Rgba builtIn = control.PaletteForTest.DefaultBackground;

        control.ThemePalette = Full(background: Rgba.FromRgb(0x2E, 0x34, 0x40));

        Assert.AreNotEqual(builtIn, control.PaletteForTest.DefaultBackground);
        Assert.AreEqual(Rgba.FromRgb(0x2E, 0x34, 0x40), control.PaletteForTest.DefaultBackground);
        Assert.AreEqual(Rgba.FromRgb(0x88, 0xC0, 0xD0), control.PaletteForTest[4]);
    }

    [TestMethod]
    public void UserOverrides_WinOverTheThemePalette()
    {
        using var control = new VelaTerminalControl
        {
            ThemePalette = Full(background: Rgba.FromRgb(0x2E, 0x34, 0x40)),
        };

        control.PaletteOverrides = new TerminalPaletteOverrides { Background = Rgba.FromRgb(0x10, 0x10, 0x10) };

        Assert.AreEqual(Rgba.FromRgb(0x10, 0x10, 0x10), control.PaletteForTest.DefaultBackground);
        Assert.AreEqual(Rgba.FromRgb(0x88, 0xC0, 0xD0), control.PaletteForTest[4]);
    }

    [TestMethod]
    public void SwitchingThemePalette_LeavesNoStaleColors()
    {
        using var control = new VelaTerminalControl
        {
            ThemePalette = Full(background: Rgba.FromRgb(0x2E, 0x34, 0x40)),
        };

        control.ThemePalette = Full(
            background: Rgba.FromRgb(0x1A, 0x1B, 0x26),
            blue: Rgba.FromRgb(0x7A, 0xA2, 0xF7));

        Assert.AreEqual(Rgba.FromRgb(0x1A, 0x1B, 0x26), control.PaletteForTest.DefaultBackground);
        Assert.AreEqual(Rgba.FromRgb(0x7A, 0xA2, 0xF7), control.PaletteForTest[4]);
    }

    [TestMethod]
    public void ClearingThemePalette_FallsBackToBuiltInDefaults()
    {
        using var control = new VelaTerminalControl();
        Rgba builtIn = control.PaletteForTest.DefaultBackground;

        control.ThemePalette = Full(background: Rgba.FromRgb(0x2E, 0x34, 0x40));
        control.ThemePalette = null;

        Assert.AreEqual(builtIn, control.PaletteForTest.DefaultBackground);
    }

    private static TerminalPaletteOverrides Full(Rgba background, Rgba? blue = null)
    {
        var palette = new TerminalPaletteOverrides
        {
            Foreground = Rgba.FromRgb(0xD8, 0xDE, 0xE9),
            Background = background,
            Cursor = Rgba.FromRgb(0xD8, 0xDE, 0xE9),
            Selection = Rgba.FromRgb(0x43, 0x4C, 0x5E),
        };
        for (int i = 0; i < TerminalPaletteOverrides.AnsiCount; i++)
        {
            palette.Ansi[i] = Rgba.FromRgb(0x20, 0x20, 0x20);
        }
        palette.Ansi[4] = blue ?? Rgba.FromRgb(0x88, 0xC0, 0xD0);
        return palette;
    }
}
