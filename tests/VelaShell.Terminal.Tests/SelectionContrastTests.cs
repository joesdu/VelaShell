using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 选区高亮对比度回归测试。
/// </summary>
[TestClass]
[TestCategory("TerminalPalette")]
public class SelectionContrastTests
{
    private static IEnumerable<object[]> Schemes =>
    [
        ["Solarized Light", Hex(0xFDF6E3), Hex(0xEEE8D5)],
        ["Solarized Dark", Hex(0x002B36), Hex(0x073642)],
        ["One Light", Hex(0xFAFAFA), Hex(0xE5E5E6)],
        ["GitHub Light", Hex(0xFFFFFF), Hex(0xCFE4FB)],
        ["Dracula", Hex(0x282A36), Hex(0x44475A)],
        ["Tokyo Night", Hex(0x1A1B26), Hex(0x33467C)],
        ["Nord", Hex(0x2E3440), Hex(0x434C5E)],
        ["Alucard", Hex(0xFFFBEB), Hex(0xCFCFDE)],
        ["Monokai", Hex(0x272822), Hex(0x49483E)],
        ["Sakura", Hex(0xFFFBFD), Hex(0xF7D9E5)],
        ["Obsidian", Hex(0x131316), Hex(0x2E2E38)],
        ["Rosé Pine Dawn", Hex(0xFFFAF3), Hex(0xEADDD3)],
    ];

    [TestMethod]
    [DynamicData(nameof(Schemes))]
    public void Fill_AlwaysClearsTheVisibilityFloor(string name, Rgba background, Rgba selection)
    {
        Rgba fill = SelectionContrast.Fill(selection, background);

        double delta = Math.Abs(SelectionContrast.Lightness(fill) - SelectionContrast.Lightness(background));
        Assert.IsGreaterThanOrEqualTo(SelectionContrast.MinLightnessDeltaFor(background) - 0.01, delta,
            $"{name}:选区底与终端底只差 L* {delta:F1}，低于 {SelectionContrast.MinLightnessDeltaFor(background)}。");
        Assert.AreEqual(0xFF, fill.A, $"{name}:选区底必须不透明。");
    }

    [TestMethod]
    public void Fill_LeavesAlreadyVisibleSchemesAlone() =>
        Assert.AreEqual(Hex(0x33467C), SelectionContrast.Fill(Hex(0x33467C), Hex(0x1A1B26)), "Tokyo Night");

    [TestMethod]
    public void Fill_UsesASeparateFloorPerBackgroundLightness()
    {
        Assert.AreEqual(20.0, SelectionContrast.MinLightnessDeltaFor(Hex(0x272822)), 1e-9);
        Assert.AreEqual(16.0, SelectionContrast.MinLightnessDeltaFor(Hex(0xFDF6E3)), 1e-9);

        Assert.AreNotEqual(Hex(0x49483E), SelectionContrast.Fill(Hex(0x49483E), Hex(0x272822)));

        Rgba onLight = SelectionContrast.Fill(Hex(0xEEE8D5), Hex(0xFDF6E3));
        double delta = Math.Abs(SelectionContrast.Lightness(onLight) - SelectionContrast.Lightness(Hex(0xFDF6E3)));
        Assert.IsTrue(delta is >= 16.0 - 0.01 and < 20.0, $"亮底整定到 L* {delta:F1}，应落在 16 那一档。");
    }

    [TestMethod]
    public void Fill_PushesAwayFromTheBackground()
    {
        Rgba onDark = SelectionContrast.Fill(Hex(0x073642), Hex(0x002B36));
        Rgba onLight = SelectionContrast.Fill(Hex(0xEEE8D5), Hex(0xFDF6E3));

        Assert.IsGreaterThan(SelectionContrast.Lightness(Hex(0x002B36)), SelectionContrast.Lightness(onDark));
        Assert.IsLessThan(SelectionContrast.Lightness(Hex(0xFDF6E3)), SelectionContrast.Lightness(onLight));
    }

    [TestMethod]
    public void Fill_HandlesSelectionIdenticalToBackground()
    {
        foreach (Rgba bg in new[] { Hex(0x000000), Hex(0xFFFFFF), Hex(0x808080), Hex(0x282A36) })
        {
            Rgba fill = SelectionContrast.Fill(bg, bg);
            double delta = Math.Abs(SelectionContrast.Lightness(fill) - SelectionContrast.Lightness(bg));
            Assert.IsGreaterThanOrEqualTo(SelectionContrast.MinLightnessDeltaFor(bg) - 0.01, delta, $"背景 {bg.Packed:X8} 上推不开。");
        }
    }

    [TestMethod]
    public void ReadableOnSelection_LeavesWhatIsAlreadyReadableAlone()
    {
        Rgba fill = SelectionContrast.Fill(Hex(0x073642), Hex(0x002B36));

        Assert.AreEqual(Hex(0xFFFFFF), SelectionContrast.ReadableOnSelection(Hex(0xFFFFFF), fill));
        Assert.AreEqual(Hex(0x000000), SelectionContrast.ReadableOnSelection(Hex(0x000000), Hex(0xFFFFFF)));
    }

    [TestMethod]
    public void ReadableOnSelection_KeepsTheHue_AndReachesTheContrastFloor()
    {
        Rgba fill = SelectionContrast.Fill(Hex(0x073642), Hex(0x002B36));
        foreach (Rgba color in new[] { Hex(0x268BD2), Hex(0xD33682), Hex(0x2AA198), Hex(0x6C71C4), Hex(0x073642) })
        {
            Rgba fixedColor = SelectionContrast.ReadableOnSelection(color, fill);

            Assert.IsGreaterThanOrEqualTo(SelectionContrast.MinForegroundContrast, Contrast(fixedColor, fill),
                $"{color.Packed:X8} → {fixedColor.Packed:X8} 推完仍不够。");
            AssertSameHue(color, fixedColor);
        }
    }

    [TestMethod]
    public void ReadableOnSelection_PushesTowardTheSideItIsAlreadyOn()
    {
        var grey = Rgba.FromRgb(0x80, 0x80, 0x80);
        var slightlyBrighter = Rgba.FromRgb(0x90, 0x90, 0x90);
        var slightlyDarker = Rgba.FromRgb(0x70, 0x70, 0x70);

        Assert.IsGreaterThan(SelectionContrast.Brightness(slightlyBrighter),
            SelectionContrast.Brightness(SelectionContrast.ReadableOnSelection(slightlyBrighter, grey)));
        Assert.IsLessThan(SelectionContrast.Brightness(slightlyDarker),
            SelectionContrast.Brightness(SelectionContrast.ReadableOnSelection(slightlyDarker, grey)));

        var nearlyBlack = Rgba.FromRgb(0x10, 0x10, 0x10);
        var darkFill = Rgba.FromRgb(0x18, 0x18, 0x18);
        Assert.IsGreaterThan(SelectionContrast.Brightness(darkFill),
            SelectionContrast.Brightness(SelectionContrast.ReadableOnSelection(nearlyBlack, darkFill)));
    }

    [TestMethod]
    public void EveryBuiltInScheme_CollidingAnsiColorsBecomeReadableAndKeepTheirHue()
    {
        var failures = new List<string>();
        int collided = 0;
        foreach (Core.Models.TerminalColorScheme scheme in Core.Models.TerminalColorScheme.BuiltIn)
        {
            Rgba fill = SelectionContrast.Fill(Parse(scheme.Selection), Parse(scheme.Background));
            double fillBrightness = SelectionContrast.Brightness(fill);
            foreach (string literal in scheme.AnsiNormal.Concat(scheme.AnsiBright).Prepend(scheme.Foreground))
            {
                Rgba color = Parse(literal);
                if (Math.Abs(SelectionContrast.Brightness(color) - fillBrightness) >= SelectionContrast.MinForegroundDelta)
                {
                    continue;
                }
                collided++;
                Rgba drawn = SelectionContrast.ReadableOnSelection(color, fill);
                if (Contrast(drawn, fill) < SelectionContrast.MinForegroundContrast)
                {
                    failures.Add($"{scheme.Name}: {literal} → {drawn.Packed & 0xFFFFFF:X6} 压在选区底上只有 {Contrast(drawn, fill):F2}:1");
                }
                if (HueShift(color, drawn) is var shift && shift > HueTolerance(drawn))
                {
                    failures.Add($"{scheme.Name}: {literal} → {drawn.Packed & 0xFFFFFF:X6} 色相偏了 {shift:F1}°");
                }
            }
        }
        Assert.IsGreaterThan(0, collided);
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }

    private static double Contrast(Rgba a, Rgba b) =>
        SelectionContrast.ContrastRatio(SelectionContrast.RelativeLuminance(a), SelectionContrast.RelativeLuminance(b));

    private static void AssertSameHue(Rgba expected, Rgba actual) =>
        Assert.IsLessThanOrEqualTo(HueTolerance(actual), HueShift(expected, actual),
            $"{expected.Packed:X8} → {actual.Packed:X8}:色相应当不变。");

    private static double HueTolerance(Rgba color)
    {
        int chroma = Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
        return chroma == 0 ? 3.0 : Math.Max(3.0, 60.0 / chroma);
    }

    private static double HueShift(Rgba a, Rgba b)
    {
        (double hueA, double satA) = HueAndSaturation(a);
        (double hueB, double satB) = HueAndSaturation(b);
        if (satA < 0.08 || satB < 0.08)
        {
            return 0;
        }
        double d = Math.Abs(hueA - hueB) % 360;
        return d > 180 ? 360 - d : d;
    }

    private static (double Hue, double Saturation) HueAndSaturation(Rgba color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double chroma = max - min;
        if (chroma <= 0)
        {
            return (0, 0);
        }
        double hue = max == r ? 60 * (((g - b) / chroma) % 6)
            : max == g ? 60 * (((b - r) / chroma) + 2)
            : 60 * (((r - g) / chroma) + 4);
        return (hue < 0 ? hue + 360 : hue, chroma / max);
    }

    private static Rgba Parse(string literal) =>
        Hex(uint.Parse(literal.TrimStart('#'), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture));

    [TestMethod]
    public void Control_NormalizesSelectionAfterAllPaletteLayers()
    {
        using var control = new VelaTerminalControl
        {
            ThemePalette = new()
            {
                Background = Hex(0xFDF6E3),
                Foreground = Hex(0x657B83),
                Selection = Hex(0xEEE8D5),
            },
        };

        TerminalPalette palette = control.PaletteForTest;
        double delta = Math.Abs(
            SelectionContrast.Lightness(palette.SelectionBackground)
            - SelectionContrast.Lightness(palette.DefaultBackground));

        Assert.AreEqual(0xFF, palette.SelectionBackground.A);
        Assert.IsGreaterThanOrEqualTo(SelectionContrast.MinLightnessDeltaFor(palette.DefaultBackground) - 0.01, delta,
            $"只差 L* {delta:F1}。");
    }

    private static Rgba Hex(uint rgb) => Rgba.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
