using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 选区高亮的渲染级回归：拖出选区后带子与底色的感知明度差、选区匹配高亮，以及选中 ANSI 文本保色相与对比度。
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class SelectionVisibilityRenderTests
{
    private const double MinLightnessDelta = 14.0;

    [TestMethod]
    public void DraggedSelection_PaintsABandTheEyeCanActuallySee()
    {
        var control = new VelaTerminalControl
        {
            CopyOnSelect = false,
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
        };
        using var host = RenderTestHost.Create(control);
        host.FeedText("aaaaaaaaaaaaaaaa\r\nbbbbbbbbbbbbbbbb");
        IReadOnlyList<RecordedDrawCommand> before = host.RenderFrame();
        uint background = host.CellBackgroundAt(before, 0, 0);

        host.DragCells((0, 0), (0, 16));
        IReadOnlyList<RecordedDrawCommand> after = host.RenderFrame();
        uint band = host.CellBackgroundAt(after, 0, 4);

        Assert.AreNotEqual(background, band, "拖拽选区后应当绘出与底色不同的选区带。");
        double delta = Math.Abs(Lightness(band) - Lightness(background));
        Assert.IsGreaterThan(
            MinLightnessDelta,
            delta,
            $"选区带 #{band & 0xFFFFFF:X6} 与终端底 #{background & 0xFFFFFF:X6} 只差 L* {delta:F1}。");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SelectionMatches_PaintOtherOccurrences_WithoutCoveringTheRealSelection(bool light)
    {
        var control = new VelaTerminalControl
        {
            CopyOnSelect = false,
            CursorBlink = false,
            IsLightTheme = light,
        };
        using var host = RenderTestHost.Create(control);
        host.FeedText("中e\u0301 中e\u0301");

        IReadOnlyList<RecordedDrawCommand> baseCmds = host.RenderFrame();
        uint background = host.CellBackgroundAt(baseCmds, 0, 4);

        control.SetSearchHighlights([new(0, 4, 3)], -1);
        uint match = host.CellBackgroundAt(host.RenderFrame(), 0, 4);
        Assert.AreNotEqual(background, match);
        control.ClearSearchHighlights();

        host.DragCells((0, 0), (0, 3));
        IReadOnlyList<RecordedDrawCommand> draggedCmds = host.RenderFrame();
        uint selected = host.CellBackgroundAt(draggedCmds, 0, 0);
        Assert.AreNotEqual(background, selected, "真实选区不能退化为普通背景。");
        Assert.AreNotEqual(match, selected, "真实选区必须保持自己的底色。");
        Assert.AreEqual(match, host.CellBackgroundAt(draggedCmds, 0, 4));
        Assert.AreEqual(match, host.CellBackgroundAt(draggedCmds, 0, 5), "宽字符尾格不能漏色。");
        Assert.AreEqual(match, host.CellBackgroundAt(draggedCmds, 0, 6), "组合字符不能使匹配列偏移。");

        control.SetSearchHighlights([new(0, 4, 3)], 0);
        Assert.AreNotEqual(match, host.CellBackgroundAt(host.RenderFrame(), 0, 4), "搜索当前命中仍有独立底色。");
        control.ClearSearchHighlights();
        Assert.AreEqual(match, host.CellBackgroundAt(host.RenderFrame(), 0, 4), "关闭搜索不清除选区匹配。");
    }

    [TestMethod]
    public void SelectedAnsiText_KeepsItsHue_AndStaysReadable()
    {
        var palette = new TerminalPaletteOverrides
        {
            Background = Rgba.FromRgb(0x00, 0x2B, 0x36),
            Foreground = Rgba.FromRgb(0x83, 0x94, 0x96),
            Selection = Rgba.FromRgb(0x07, 0x36, 0x42),
        };
        palette.Ansi[4] = Rgba.FromRgb(0x26, 0x8B, 0xD2);
        var control = new VelaTerminalControl
        {
            CopyOnSelect = false,
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
            ThemePalette = palette,
        };
        using var host = RenderTestHost.Create(control);
        host.FeedText("\e[34m" + new string('█', 8) + "\e[0m  ");

        IReadOnlyList<RecordedDrawCommand> beforeCmds = host.RenderFrame();
        uint unselected = beforeCmds.First(c => c.Kind == DisplayListCommandKind.DrawPath).VectorPath.FillRgba;

        host.DragCells((0, 0), (0, 10));
        IReadOnlyList<RecordedDrawCommand> afterCmds = host.RenderFrame();
        uint selected = afterCmds.First(c => c.Kind == DisplayListCommandKind.DrawPath).VectorPath.FillRgba;
        uint band = host.CellBackgroundAt(afterCmds, 0, 9);

        (double hue, double saturation) = HueAndSaturation(unselected);
        (double selectedHue, double selectedSaturation) = HueAndSaturation(selected);
        Assert.IsGreaterThan(0.3, saturation, $"未选中时 #{unselected & 0xFFFFFF:X6} 应为蓝色。");
        Assert.IsGreaterThan(0.3, selectedSaturation, $"选中后 #{selected & 0xFFFFFF:X6} 成了灰色 —— 色相没保住。");
        double shift = Math.Abs(hue - selectedHue);
        Assert.IsLessThan(6.0, Math.Min(shift, 360 - shift), $"选中前后色相差 {shift:F1}°。");
        double contrast = Contrast(selected, band);
        Assert.IsGreaterThan(2.8, contrast, $"选中的 #{selected & 0xFFFFFF:X6} 压在选区带 #{band & 0xFFFFFF:X6} 上只有 {contrast:F2}:1。");
    }

    /// <summary>ARGB 打包色（0xAARRGGBB）的 HSV 色相（度）与饱和度。</summary>
    private static (double Hue, double Saturation) HueAndSaturation(uint argb)
    {
        double r = (byte)(argb >> 16) / 255.0, g = (byte)(argb >> 8) / 255.0, b = (byte)argb / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), chroma = max - min;
        if (chroma <= 0)
        {
            return (0, 0);
        }
        double hue = max == r ? 60 * (((g - b) / chroma) % 6) : max == g ? 60 * (((b - r) / chroma) + 2) : 60 * (((r - g) / chroma) + 4);
        return (hue < 0 ? hue + 360 : hue, chroma / max);
    }

    private static double Contrast(uint a, uint b)
    {
        static double Luminance(uint argb) =>
            (0.2126 * Linear((byte)(argb >> 16))) + (0.7152 * Linear((byte)(argb >> 8))) + (0.0722 * Linear((byte)argb));
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Lightness(uint argb)
    {
        double r = Linear((byte)(argb >> 16));
        double g = Linear((byte)(argb >> 8));
        double b = Linear((byte)argb);
        double y = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
        return y > 0.008856 ? (116 * Math.Cbrt(y)) - 16 : 903.3 * y;
    }

    private static double Linear(byte channel)
    {
        double c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
}
