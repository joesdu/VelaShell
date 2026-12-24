using VelaShell.Controls.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Tests;

/// <summary>取色器的零件:色值解析 / 格式化、HSV 数学、面板与色相条的坐标换算与无头交互。</summary>
[TestClass]
public class ColorPickerPartsTests
{
    [TestMethod]
    [DataRow("#E05252", (byte)0xE0, (byte)0x52, (byte)0x52)]
    [DataRow("e05252", (byte)0xE0, (byte)0x52, (byte)0x52)]
    [DataRow("  #e05252  ", (byte)0xE0, (byte)0x52, (byte)0x52)]
    [DataRow("#F80", (byte)0xFF, (byte)0x88, (byte)0x00)]
    public void TryParse_AcceptsTheHexFormsTheSettingsUse(string text, byte r, byte g, byte b)
    {
        Assert.IsTrue(ColorHex.TryParseHex(text, out ColorRgba color));
        Assert.AreEqual((r, g, b), (color.R, color.G, color.B));
        Assert.AreEqual((byte)0xFF, color.A);
    }

    [TestMethod]
    public void TryParseHex_ParsesEightDigitArgbChannelOrder()
    {
        Assert.IsTrue(ColorHex.TryParseHex("#22644AC9", out ColorRgba color));
        Assert.AreEqual(new ColorRgba(0x64, 0x4A, 0xC9, 0x22), color);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("#12345")]
    [DataRow("#GG0000")]
    // 颜色名不允许通过:框里敲个 "red" 应当是没填对,而不是悄悄变成一个颜色。
    [DataRow("red")]
    [DataRow("Transparent")]
    public void TryParse_RejectsAnythingThatIsNotPlainHex(string? text) =>
        Assert.IsFalse(ColorHex.TryParseHex(text, out _));

    [TestMethod]
    public void Format_IsUppercaseSixDigitsWithoutAlpha() =>
        // 终端四色只认六位:写出去带 alpha 的话,TerminalAppearanceMapper 解析失败,整套落回出厂色。
        Assert.AreEqual("#0A0B0C", ColorHex.ToHex(new ColorRgba(0x0A, 0x0B, 0x0C, 0x80)));

    [TestMethod]
    public void ParseThenFormat_RoundTrips()
    {
        Assert.IsTrue(ColorHex.TryParse("#bd93f9", out ColorRgba color));
        Assert.AreEqual("#BD93F9", ColorHex.Format(color));
    }

    [TestMethod]
    public void HsvToRgb_And_RgbToHsv_RoundTripPrimaryAndThemeColors()
    {
        ColorRgba[] samples =
        [
            new(255, 0, 0),
            new(0, 255, 0),
            new(0, 0, 255),
            new(255, 255, 255),
            new(0, 0, 0),
            new(0xBD, 0x93, 0xF9),
            new(0x64, 0x4A, 0xC9),
        ];

        foreach (ColorRgba original in samples)
        {
            (double h, double s, double v) = ColorHex.RgbToHsv(original);
            ColorRgba roundTripped = ColorHex.HsvToRgb(h, s, v, original.A);
            Assert.AreEqual(original, roundTripped, $"HSV round-trip mismatch for {ColorHex.ToHex(original)}");
        }
    }

    [TestMethod]
    public void SpectrumPad_MapsCornersToSaturationAndValue()
    {
        Assert.AreEqual((0d, 1d), ColorSpectrumPad.FromPoint(0, 0, 200, 100), "左上 = 白");
        Assert.AreEqual((1d, 1d), ColorSpectrumPad.FromPoint(200, 0, 200, 100), "右上 = 纯色");
        Assert.AreEqual((0.5, 0.5), ColorSpectrumPad.FromPoint(100, 50, 200, 100));
        Assert.AreEqual((1d, 0d), ColorSpectrumPad.FromPoint(200, 100, 200, 100), "下沿 = 黑");
    }

    [TestMethod]
    public void SpectrumPad_ClampsPointsDraggedOutsideItsBounds() =>
        // 拖出面板之外(捕获着指针)要停在边上,而不是算出负的饱和度。
        Assert.AreEqual((1d, 0d), ColorSpectrumPad.FromPoint(500, 400, 200, 100));

    [TestMethod]
    public void SpectrumPad_CoercesOutOfRangeValues()
    {
        ColorSpectrumPad pad = new() { Saturation = 1.7, Value = -0.2 };
        Assert.AreEqual(1d, pad.Saturation);
        Assert.AreEqual(0d, pad.Value);
    }

    [TestMethod]
    public void SpectrumPad_HeadlessMount_CommitsOnReleaseAndKeyboardStep()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        var pad = new ColorSpectrumPad { Width = 200, Height = 100, Hue = 240 };
        int commitCount = 0;
        pad.Committed += (_, _) => commitCount++;

        NodeId root = pad.Mount(arena, host);
        Assert.IsTrue(arena.IsAlive(root));
        Assert.IsTrue(arena.IsAlive(pad.WhiteOverlayNode));
        Assert.IsTrue(arena.IsAlive(pad.BlackOverlayNode));
        Assert.IsTrue(arena.IsAlive(pad.ThumbNode));

        // 拖拽开始 + 移动:实时改值,但不提交
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, root) { PointerX = 100, PointerY = 50, PointerButton = 0 });
        Assert.AreEqual(0.5, pad.Saturation, 0.001);
        Assert.AreEqual(0.5, pad.Value, 0.001);
        Assert.IsTrue(arena.HasPointerCapture(root));
        Assert.AreEqual(0, commitCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerMove, root) { PointerX = 150, PointerY = 25 });
        Assert.AreEqual(0.75, pad.Saturation, 0.001);
        Assert.AreEqual(0.75, pad.Value, 0.001);
        Assert.AreEqual(0, commitCount);

        // 松手时只提交一次
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, root) { PointerX = 150, PointerY = 25 });
        Assert.IsFalse(arena.HasPointerCapture(root));
        Assert.AreEqual(1, commitCount);

        // Shift + Left: 饱和度减 0.1 并立刻提交
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, root)
        {
            KeyCode = (ushort)VirtualKey.Left,
            Modifiers = KeyModifiers.Shift,
        });
        Assert.AreEqual(0.65, pad.Saturation, 0.001);
        Assert.AreEqual(2, commitCount);

        pad.Unmount(arena);
        pad.Dispose();
        Assert.IsFalse(arena.IsAlive(root));
    }

    [TestMethod]
    public void HueStrip_MapsTheTrackBetweenTheThumbRadii()
    {
        // 高 14 → 滑块半径 7:圆心只在 [7, 宽 − 7] 之间走,两端的滑块不会被裁掉一半。
        Assert.AreEqual(0d, HueStrip.FromX(7, 214, 14));
        Assert.AreEqual(180d, HueStrip.FromX(107, 214, 14), 0.001);
        Assert.AreEqual(360d, HueStrip.FromX(207, 214, 14));
        Assert.AreEqual(0d, HueStrip.FromX(-30, 214, 14), "左边那一小段就是 0");
        Assert.AreEqual(360d, HueStrip.FromX(400, 214, 14), "右边那一小段就是 360");
    }

    [TestMethod]
    public void HueStrip_CoercesIntoZeroToThreeSixty()
    {
        HueStrip strip = new() { Hue = 400 };
        Assert.AreEqual(360d, strip.Hue);
        strip.Hue = -5;
        Assert.AreEqual(0d, strip.Hue);
    }

    [TestMethod]
    public void HueStrip_HeadlessMount_DragCommitsOnReleaseAndKeyboardSteps()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        var strip = new HueStrip { Width = 214, Height = 14, Hue = 0 };
        int commitCount = 0;
        strip.Committed += (_, _) => commitCount++;

        NodeId root = strip.Mount(arena, host);
        Assert.IsTrue(arena.IsAlive(root));
        Assert.IsTrue(arena.IsAlive(strip.TrackNode));
        Assert.IsTrue(arena.IsAlive(strip.ThumbNode));
        Assert.AreEqual(7, HueStrip.SpectrumGradient.Stops.Count);

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, root) { PointerX = 107, PointerY = 7, PointerButton = 0 });
        Assert.AreEqual(180d, strip.Hue, 0.01);
        Assert.AreEqual(0, commitCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, root) { PointerX = 107, PointerY = 7 });
        Assert.AreEqual(1, commitCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, root)
        {
            KeyCode = (ushort)VirtualKey.Right,
            Modifiers = KeyModifiers.Shift,
        });
        Assert.AreEqual(190d, strip.Hue, 0.01);
        Assert.AreEqual(2, commitCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, root) { KeyCode = (ushort)VirtualKey.Home });
        Assert.AreEqual(0d, strip.Hue, 0.01);
        Assert.AreEqual(3, commitCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, root) { KeyCode = (ushort)VirtualKey.End });
        Assert.AreEqual(360d, strip.Hue, 0.01);
        Assert.AreEqual(4, commitCount);

        strip.Unmount(arena);
        strip.Dispose();
        Assert.IsFalse(arena.IsAlive(root));
    }
}
