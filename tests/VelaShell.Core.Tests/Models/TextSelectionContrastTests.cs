using System.Globalization;
using VelaShell.Core.Models;

namespace VelaShell.Core.Tests.Models;

[TestClass]
public sealed class TextSelectionContrastTests
{
    [TestMethod]
    public void KnownContrastAndAlphaComposition()
    {
        Assert.AreEqual(21.0, TextSelectionContrast.Ratio(0xffffffff, 0xff000000), 1e-10);
        Assert.AreEqual(1.0, TextSelectionContrast.Ratio(0x00ffffff, 0xff000000), 1e-10);
        Assert.AreEqual(0xff808080u, TextSelectionContrast.Composite(0x80ffffff, 0xff000000));
    }

    [TestMethod]
    public void AllThemesAndCustomAccentsHaveOpaqueSevenToOnePlainPairs()
    {
        foreach (UiTheme theme in UiThemeCatalog.All)
        foreach (uint accent in new uint[] { Parse(theme.Palette.Accent), 0xff0078d7, 0xff000000, 0xffffffff, 0xff808080, 0x3388aaff, Parse(theme.Palette.BgInput) })
        {
            (uint background, uint foreground) = TextSelectionContrast.PlainPair(accent, Parse(theme.Palette.TextPrimary));
            Assert.AreEqual(255u, background >> 24);
            Assert.AreEqual(255u, foreground >> 24);
            Assert.IsTrue(TextSelectionContrast.Ratio(foreground, background) >= 7,
                $"{theme.Id} / {accent:X8}: {foreground:X8} on {background:X8}");
        }
    }

    [TestMethod]
    public void ReadableColorsAreUnchangedAndCollidingColorsAreAdjusted()
    {
        Assert.AreEqual(0xffaaffffu, TextSelectionContrast.ReadableForeground(0xffaaffff, 0xff102030));
        foreach (uint fill in new uint[] { 0xff000000, 0xff44475a, 0xff0078d7, 0xff808080, 0xffcfe4fb, 0xffffffff })
        foreach (uint color in new uint[] { fill, 0xff0000ff, 0xff00ff00, 0xffff0000, 0xff7f7f7f, 0x33000000, 0x99ffffff })
        {
            double original = TextSelectionContrast.Ratio(color, fill);
            uint result = TextSelectionContrast.ReadableForeground(color, fill);
            if (original >= 4.5) Assert.AreEqual(color, result);
            Assert.IsTrue(TextSelectionContrast.Ratio(result, fill) >= 4.5, $"{color:X8} on {fill:X8}");
        }
    }

    private static uint Parse(string color) => uint.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) | 0xff000000;
}
