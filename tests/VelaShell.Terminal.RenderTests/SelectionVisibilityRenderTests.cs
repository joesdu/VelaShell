using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 选区高亮的<b>像素级</b>回归:拖出一段之后,屏幕上那条带子到底看不看得见。
/// <para>
/// 回归的故障:选区色此前按半透明叠加绘制(暗 35% / 亮 25%),而各家方案的选区色本就是照
/// 不透明填充设计的、与自家背景只差一线 —— 乘上不透明度后压在背景上只剩 1.05:1 ~ 1.21:1,
/// 拖完一段跟没拖一样。这条只有真读像素才验得到:调色板层看着一切正常,选区色明明设了。
/// </para>
/// <para>
/// 判据(CIE L* 感知明度差)在本文件里独立实现一份,不复用渲染侧的 <c>SelectionContrast</c>:
/// 测试要当独立的度量仪,而不是把被测代码的算术抄一遍再和自己对答案。
/// </para>
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class SelectionVisibilityRenderTests
{
    /// <summary>
    /// 选区带与终端底之间必须让人一眼看出的感知明度差(CIE L*,0–100 标度)。
    /// <para>
    /// 刻意<b>低于两档中较低的那一档</b>(暗底 20 / 亮底 16):这条是屏幕级的独立度量仪,
    /// 量的是"眼睛能不能看出来",不是"实现有没有算到它自己那个数"。把它钉到和实现一样的值,
    /// 这个测试就退化成把被测代码的算术抄一遍再和自己对答案。
    /// </para>
    /// <para>
    /// 余量也是必需的:整定用二分停在**刚好够**的那一步,填充色再量化到 8bit,
    /// 屏幕上量到的总比算出来的低那么零点几(16.0 → 15.87,当年 14.0 → 13.9 是同一回事)。
    /// 地板贴着实现值走,这个测试会因为一个色阶的舍入而红。
    /// </para>
    /// </summary>
    private const double MinLightnessDelta = 14.0;

    private static HeadlessUnitTestSession Session => SkiaTestSession.Current;

    private static void OnUi(Action body) =>
        Session.Dispatch(() =>
        {
            body();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    [TestMethod]
    public void DraggedSelection_PaintsABandTheEyeCanActuallySee()
    {
        OnUi(() =>
        {
            var control = new VelaTerminalControl
            {
                CopyOnSelect = false, // headless 下不去碰剪贴板
                ShowLineNumber = false,
                ShowLineTimestamp = false,
                ShowFoldMarker = false,
                CursorBlink = false,
            };
            control.Feed(Encoding.ASCII.GetBytes("aaaaaaaaaaaaaaaa\r\nbbbbbbbbbbbbbbbb"));

            var window = new Window { Width = 640, Height = 360, Content = control };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame(); // 填充屏幕行映射与单元格度量

            uint[] before = RenderFrame(window);
            Drag(window, control, (0, 0), (0, 16));
            uint[] after = RenderFrame(window);
            window.Close();

            // 选区带的颜色 = 变了色的那些像素里最常见的那个(字形本身只占少数)。
            uint band = MostCommonChanged(before, after);
            uint background = MostCommon(before);

            double delta = Math.Abs(Lightness(band) - Lightness(background));
            Assert.IsGreaterThan(
                MinLightnessDelta,
                delta,
                $"选区带 #{band & 0xFFFFFF:X6} 与终端底 #{background & 0xFFFFFF:X6} 只差 L* {delta:F1} —— "
                    + "这个差在屏幕上等于没画,用户会以为压根没选中。");
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SelectionMatches_PaintOtherOccurrences_WithoutCoveringTheRealSelection(bool light)
    {
        OnUi(() =>
        {
            using var control = new VelaTerminalControl { CopyOnSelect = false, CursorBlink = false };
            var window = new Window
            {
                Width = 640,
                Height = 360,
                Content = control,
                RequestedThemeVariant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
            };
            window.Show();
            try
            {
                RenderFrame(window);
                control.Feed(Encoding.UTF8.GetBytes("中e\u0301 中e\u0301"));
                uint background = CellBackground(window, control, 0, 4);
                control.SetSearchHighlights([new(0, 4, 3)], -1);
                uint match = CellBackground(window, control, 0, 4);
                Assert.AreNotEqual(background, match);
                control.ClearSearchHighlights();

                Drag(window, control, (0, 0), (0, 3));
                uint selected = CellBackground(window, control, 0, 0);
                Assert.AreNotEqual(background, selected, "真实选区不能退化为普通背景。");
                Assert.AreNotEqual(match, selected, "真实选区必须保持自己的底色。");
                Assert.AreEqual(match, CellBackground(window, control, 0, 4));
                Assert.AreEqual(match, CellBackground(window, control, 0, 5), "宽字符尾格不能漏色。");
                Assert.AreEqual(match, CellBackground(window, control, 0, 6), "组合字符不能使匹配列偏移。");

                control.SetSearchHighlights([new(0, 4, 3)], 0);
                Assert.AreNotEqual(match, CellBackground(window, control, 0, 4), "搜索当前命中仍有独立底色。");
                control.ClearSearchHighlights();
                Assert.AreEqual(match, CellBackground(window, control, 0, 4), "关闭搜索不清除选区匹配。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 选中之后,撞上选区底明度的 ANSI 前景<b>还是原来那个颜色家族</b>,只是被推亮(或压暗)到读得清。
    /// <para>
    /// 回归的是:此前撞上的格一律换成同一个兜底色(终端默认前景),Solarized Dark 下选中一段
    /// <c>ls --color</c>,蓝的目录名就成了灰的 —— 默认前景 #839496。用整格实心的 █ 画,
    /// 格子里最多的那个像素就是前景色本身,不必去猜字形的抗锯齿边。
    /// </para>
    /// </summary>
    [TestMethod]
    public void SelectedAnsiText_KeepsItsHue_AndStaysReadable()
    {
        OnUi(() =>
        {
            var palette = new TerminalPaletteOverrides
            {
                Background = Emulation.Rgba.FromRgb(0x00, 0x2B, 0x36),
                Foreground = Emulation.Rgba.FromRgb(0x83, 0x94, 0x96),
                Selection = Emulation.Rgba.FromRgb(0x07, 0x36, 0x42),
            };
            palette.Ansi[4] = Emulation.Rgba.FromRgb(0x26, 0x8B, 0xD2); // Solarized blue
            using var control = new VelaTerminalControl
            {
                CopyOnSelect = false,
                ShowLineNumber = false,
                ShowLineTimestamp = false,
                ShowFoldMarker = false,
                CursorBlink = false,
                ThemePalette = palette,
            };
            var window = new Window { Width = 640, Height = 360, Content = control };
            window.Show();
            try
            {
                RenderFrame(window);
                control.Feed(Encoding.UTF8.GetBytes("\e[34m" + new string('█', 8) + "\e[0m  "));
                uint unselected = CellBackground(window, control, 0, 2);

                Drag(window, control, (0, 0), (0, 10));
                uint selected = CellBackground(window, control, 0, 2);
                uint band = CellBackground(window, control, 0, 9);

                (double hue, double saturation) = HueAndSaturation(unselected);
                (double selectedHue, double selectedSaturation) = HueAndSaturation(selected);
                Assert.IsGreaterThan(0.3, saturation, $"未选中时 #{unselected & 0xFFFFFF:X6} 就该是蓝的,取样取错了格。");
                Assert.IsGreaterThan(0.3, selectedSaturation,
                    $"选中后 #{selected & 0xFFFFFF:X6} 成了灰的 —— 前景被换成了兜底色,色相没保住。");
                double shift = Math.Abs(hue - selectedHue);
                Assert.IsLessThan(6.0, Math.Min(shift, 360 - shift),
                    $"选中前后色相差 {shift:F1}°(#{unselected & 0xFFFFFF:X6} → #{selected & 0xFFFFFF:X6})。");
                double contrast = Contrast(selected, band);
                Assert.IsGreaterThan(4.3, contrast,
                    $"选中的 #{selected & 0xFFFFFF:X6} 压在选区带 #{band & 0xFFFFFF:X6} 上只有 {contrast:F2}:1。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(false, 0), DataRow(true, 0)]
    [DataRow(false, 1), DataRow(true, 1)]
    [DataRow(false, 2), DataRow(true, 2)]
    [DataRow(false, 3), DataRow(true, 3)]
    public void SelectionContrastUsesFinalTrueColorLinkAndSearchLayers(bool light, int layer)
    {
        OnUi(() =>
        {
            var overrides = new TerminalPaletteOverrides();
            using var control = new VelaTerminalControl
            {
                CopyOnSelect = false, CursorBlink = false, ShowLineNumber = false,
                ShowLineTimestamp = false, ShowFoldMarker = false, ThemePalette = overrides,
            };
            var window = new Window
            {
                Width = 640, Height = 200, Content = control,
                RequestedThemeVariant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
            };
            window.Show();
            try
            {
                RenderFrame(window);
                Emulation.Rgba fill = control.PaletteForTest.SelectionBackground;
                // OSC 8 的语义蓝故意撞上选区底；须在链接着色之后再校正。
                overrides.Ansi[12] = fill;
                control.ThemePalette = overrides;
                string text = new('█', 8);
                string sequence = layer == 1 ? "\e]8;;https://example.com\e\\" + text + "\e]8;;\e\\  "
                    : $"\e[38;2;{fill.R};{fill.G};{fill.B}m" + text + "\e[0m  ";
                control.Feed(Encoding.UTF8.GetBytes(sequence));
                if (layer >= 2) control.SetSearchHighlights([new(0, 0, 10)], layer == 3 ? 0 : -1);
                uint original = CellBackground(window, control, 0, 2);
                Assert.AreEqual(fill.Packed, original, "未选中时应原样绘制真彩色或 OSC 8 链接色。");
                Drag(window, control, (0, 0), (0, 10));
                uint selected = CellBackground(window, control, 0, 2);
                uint background = CellBackground(window, control, 0, 9);
                Assert.IsGreaterThan(4.3, Contrast(selected, background),
                    $"light={light}, layer={layer}, fg={selected:X8}, bg={background:X8}, original={original:X8}, "
                    + $"search={control.PaletteForTest.SearchMatchBackground.Packed:X8}, selection={fill.Packed:X8}");
                // 清除选区后恢复原色，不能把校正写回终端单元格。
                window.MouseDown(CellPoint(control, 1, 0), MouseButton.Left);
                window.MouseUp(CellPoint(control, 1, 0), MouseButton.Left);
                Assert.AreEqual(original, CellBackground(window, control, 0, 2));
            }
            finally { window.Close(); }
        });
    }

    /// <summary>BGRA 像素的 HSV 色相(度)与饱和度。</summary>
    private static (double Hue, double Saturation) HueAndSaturation(uint bgra)
    {
        double b = (byte)bgra / 255.0, g = (byte)(bgra >> 8) / 255.0, r = (byte)(bgra >> 16) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), chroma = max - min;
        if (chroma <= 0)
        {
            return (0, 0);
        }
        double hue = max == r ? 60 * (((g - b) / chroma) % 6) : max == g ? 60 * (((b - r) / chroma) + 2) : 60 * (((r - g) / chroma) + 4);
        return (hue < 0 ? hue + 360 : hue, chroma / max);
    }

    /// <summary>两个 BGRA 像素的 WCAG 对比度(独立实现,不借渲染侧的算术)。</summary>
    private static double Contrast(uint a, uint b)
    {
        static double Luminance(uint bgra) =>
            (0.2126 * Linear((byte)(bgra >> 16))) + (0.7152 * Linear((byte)(bgra >> 8))) + (0.0722 * Linear((byte)bgra));
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static uint CellBackground(Window window, VelaTerminalControl control, int row, int col)
    {
        uint[] pixels = RenderFrame(window);
        int width = (int)window.ClientSize.Width;
        int left = (int)(control.GutterForTest.TotalWidth + col * control.CellWidthForTest);
        int top = (int)(row * control.CellHeightForTest);
        var cell = new List<uint>();
        for (int y = top + 1; y < top + control.CellHeightForTest - 1; y++)
        {
            for (int x = left + 1; x < left + control.CellWidthForTest - 1; x++)
            {
                cell.Add(pixels[y * width + x]);
            }
        }
        return cell.GroupBy(pixel => pixel).MaxBy(group => group.Count())!.Key;
    }

    private static void Drag(Window window, VelaTerminalControl control, (int Row, int Col) from, (int Row, int Col) to)
    {
        window.MouseDown(CellPoint(control, from.Row, from.Col), MouseButton.Left);
        window.MouseMove(CellPoint(control, to.Row, to.Col));
        window.MouseUp(CellPoint(control, to.Row, to.Col), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>屏幕行/列的左上角坐标(略微内缩,避免落到相邻单元格)。</summary>
    private static Point CellPoint(VelaTerminalControl control, int row, int col) =>
        new(
            control.GutterForTest.TotalWidth + (col * control.CellWidthForTest) + 1,
            (row * control.CellHeightForTest) + 1);

    private static uint MostCommon(uint[] pixels) => MostCommon(pixels, _ => true);

    private static uint MostCommonChanged(uint[] before, uint[] after)
    {
        Dictionary<uint, int> histogram = [];
        for (int i = 0; i < after.Length; i++)
        {
            if (before[i] != after[i])
            {
                histogram[after[i]] = histogram.GetValueOrDefault(after[i]) + 1;
            }
        }
        Assert.IsGreaterThan(0, histogram.Count, "拖拽之后一个像素都没变 —— 选区根本没画。");
        return histogram.MaxBy(pair => pair.Value).Key;
    }

    private static uint MostCommon(uint[] pixels, Func<uint, bool> keep)
    {
        Dictionary<uint, int> histogram = [];
        foreach (uint p in pixels)
        {
            if (keep(p))
            {
                histogram[p] = histogram.GetValueOrDefault(p) + 1;
            }
        }
        return histogram.MaxBy(pair => pair.Value).Key;
    }

    /// <summary>BGRA 像素的 CIE L*(0–100)。</summary>
    private static double Lightness(uint bgra)
    {
        double b = Linear((byte)bgra);
        double g = Linear((byte)(bgra >> 8));
        double r = Linear((byte)(bgra >> 16));
        double y = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
        return y > 0.008856 ? (116 * Math.Cbrt(y)) - 16 : 903.3 * y;
    }

    private static double Linear(byte channel)
    {
        double c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>渲染一帧并返回 BGRA 像素。</summary>
    private static uint[] RenderFrame(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using WriteableBitmap bitmap = window.CaptureRenderedFrame()
            ?? throw new AssertFailedException(
                "没有拿到渲染帧。若 Skia 后端未生效(UseHeadlessDrawing 仍为 true),这里恒为 null。");

        int width = bitmap.PixelSize.Width;
        int height = bitmap.PixelSize.Height;
        const int bytesPerPixel = 4;
        int bufferSize = checked(width * height * bytesPerPixel);
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, width, height), buffer, bufferSize, width * bytesPerPixel);
            uint[] pixels = new uint[width * height];
            for (int i = 0; i < pixels.Length; i++)
            {
                uint pixel = (uint)Marshal.ReadInt32(buffer, i * bytesPerPixel);
                pixels[i] = bitmap.Format == Avalonia.Platform.PixelFormat.Rgba8888
                    ? (pixel & 0xff00ff00) | ((pixel & 255) << 16) | ((pixel >> 16) & 255)
                    : pixel;
            }
            return pixels;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
