using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.RenderTests;

/// <summary>
/// 终端字形绘制的<b>像素级</b>回归。
/// <para>
/// 覆盖的是 <c>VelaTerminalControl.AppendGlyph</c> / <c>FlushGlyphRun</c> 这条批处理路径:
/// 连续同风格同色的格子攒成一个 <see cref="GlyphRun" /> 一次画出。这条路径有两个改动
/// 无法靠逻辑测试证伪、只会在屏幕上表现出来:
/// </para>
/// <list type="number">
/// <item>交给 GlyphRun 的字符/字形缓冲改成了跨帧复用(不再每个 run 各 ToArray 一份)。
/// 若 Avalonia 其实是延后取用这些数组,画出来的就是错乱字形。</item>
/// <item>GlyphRun 画完即 Dispose(它持有引用计数的原生文本 blob,不释放就是泄漏)。
/// 若渲染数据没有自持引用,提前释放会让文本整片消失或直接崩。</item>
/// </list>
/// <para>
/// 两者都只有真实光栅化才验得到,故本项目挂 Skia 软件后端(见 csproj 注释)。
/// </para>
/// </summary>
[TestClass]
[TestCategory("GlyphRendering")]
public class GlyphRenderingTests
{
    private static HeadlessUnitTestSession Session => SkiaTestSession.Current;

    private static void OnUi(Action body) =>
        Session.Dispatch(() =>
        {
            body();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>渲染一帧并返回 BGRA 像素。</summary>
    private static (uint[] Pixels, int Width, int Height) RenderFrame(Window window)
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
                pixels[i] = (uint)Marshal.ReadInt32(buffer, i * bytesPerPixel);
            }
            return (pixels, width, height);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>统计与背景色不同的像素数(= 画出来的"墨水量")。</summary>
    private static int InkPixels(uint[] pixels)
    {
        // 取出现次数最多的颜色当作背景(终端底色铺满全窗)。
        Dictionary<uint, int> histogram = [];
        foreach (uint p in pixels)
        {
            histogram[p] = histogram.GetValueOrDefault(p) + 1;
        }
        uint background = 0;
        int best = -1;
        foreach ((uint color, int count) in histogram)
        {
            if (count > best)
            {
                best = count;
                background = color;
            }
        }
        int ink = 0;
        foreach (uint p in pixels)
        {
            if (p != background)
            {
                ink++;
            }
        }
        return ink;
    }

    private static (VelaTerminalControl Control, Window Window) ShowTerminal(string text)
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false
        };
        control.Feed(Encoding.UTF8.GetBytes(text));
        var window = new Window { Width = 640, Height = 360, Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (control, window);
    }

    [TestMethod]
    public void PlainText_IsActuallyRasterized()
    {
        OnUi(() =>
        {
            (_, Window window) = ShowTerminal("hello world");
            (uint[] withText, _, _) = RenderFrame(window);
            window.Close();

            (_, Window emptyWindow) = ShowTerminal("");
            (uint[] blank, _, _) = RenderFrame(emptyWindow);
            emptyWindow.Close();

            int textInk = InkPixels(withText);
            int blankInk = InkPixels(blank);

            // "hello world" 是 11 个字形,墨水量必须显著高于空屏(空屏只有光标那一小块)。
            Assert.IsGreaterThan(
                blankInk + 200,
                textInk,
                $"渲染出的墨水量({textInk})没有明显超过空屏({blankInk}) —— 字形没有真正画出来。");
        });
    }

    [TestMethod]
    public void FaintText_BlendsOnlyTheForeground_UntilNormalIntensity()
    {
        OnUi(() =>
        {
            const string colors = "\e[38;2;220;180;140;48;2;20;40;60m";
            (VelaTerminalControl control, Window window) = ShowTerminal("\e[?25l" + colors + "Sessions \e[2mIssues\e[22m Gists");
            try
            {
                uint[] actual = RenderFrame(window).Pixels;
                // 同一位置显式给出两色中点作参照,不依赖字体、字宽或抗锯齿方式。
                control.Feed(Encoding.UTF8.GetBytes("\r" + colors + "Sessions \e[38;2;120;110;100mIssues" + colors + " Gists"));
                Assert.AreSequenceEqual(RenderFrame(window).Pixels, actual);
            }
            finally
            {
                window.Close();
                control.Dispose();
            }
        });
    }

    [TestMethod]
    public void ManyStyledRuns_AllRasterize_SoBufferReuseDoesNotCorruptEarlierRuns()
    {
        OnUi(() =>
        {
            // 一行里塞进多段不同 SGR 颜色/粗体 → 强制拆成多个 GlyphRun,每段各走一次
            // FlushGlyphRun。缓冲是跨 run 复用的:若 Avalonia 延后取用,先发出的那几个 run
            // 会被后面的内容覆写,墨水量随之塌陷。这里用"单色单 run"作对照基准。
            var many = new StringBuilder();
            for (int i = 0; i < 12; i++)
            {
                many.Append("[3").Append((char)('1' + (i % 7))).Append('m');
                many.Append(i % 2 == 0 ? "[1m" : "[22m");
                many.Append("SEGMENT");
            }
            many.Append("[0m");

            (_, Window multiWindow) = ShowTerminal(many.ToString());
            (uint[] multiPixels, _, _) = RenderFrame(multiWindow);
            multiWindow.Close();

            // 对照:同样多的字符,但全程单一风格 → 单个 run。
            (_, Window singleWindow) =
                ShowTerminal(string.Concat(Enumerable.Repeat("SEGMENT", 12)));
            (uint[] singlePixels, _, _) = RenderFrame(singleWindow);
            singleWindow.Close();

            int multiInk = InkPixels(multiPixels);
            int singleInk = InkPixels(singlePixels);

            Assert.IsGreaterThan(500, multiInk, "多段彩色文本几乎没画出东西。");

            // 字形数量相同,墨水量应当同量级(粗体略粗,故给一半的宽容度)。
            // 若复用缓冲被延后取用,先前的 run 会画错或画空,这个比值会明显塌陷。
            Assert.IsGreaterThan(
                singleInk / 2,
                multiInk,
                $"多 run({multiInk})相对单 run({singleInk})墨水量塌陷 —— 说明先发出的 GlyphRun 被复用缓冲覆写了。");
        });
    }

    [TestMethod]
    public void AlternateScreen_EditRedrawsOnlyOneBand_AndMatchesFullRender()
    {
        OnUi(() =>
        {
            const string text = "\x1b[?25l\x1b[2;1H\x1b[34;43mworker\x1b[6;3Hsecond\x1b[10;2Hthird";
            const string edit = "\x1b[6;3H\x1b[31mZ";
            (VelaTerminalControl control, Window window) = ShowTerminal("");
            try
            {
                control.Feed(Encoding.UTF8.GetBytes(text));
                uint[] initial = RenderFrame(window).Pixels;
                control.Feed(Encoding.UTF8.GetBytes(edit));
                uint[] edited = RenderFrame(window).Pixels;
                Assert.IsFalse(initial.AsSpan().SequenceEqual(edited));

                control.Feed(Encoding.UTF8.GetBytes("\x1b[0m\x1b[?1049h" + text));
                uint[] alternateInitial = RenderFrame(window).Pixels;
                Assert.AreSequenceEqual(initial, alternateInitial);
                int before = control.AlternateBandRenderCountForTest;
                Assert.IsGreaterThan(1, before);
                control.Feed(Encoding.UTF8.GetBytes(edit));
                Assert.AreSequenceEqual(edited, RenderFrame(window).Pixels);
                Assert.AreEqual(before + 1, control.AlternateBandRenderCountForTest);

                control.Feed("\x1b[?1049l"u8);
                Assert.AreSequenceEqual(edited, RenderFrame(window).Pixels);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void RepeatedRepaints_KeepRasterizingText()
    {
        OnUi(() =>
        {
            // GlyphRun 画完即释放:若渲染数据没有自持引用,第一帧之后原生文本 blob 就没了,
            // 后续帧会画不出文本(或崩)。连画多帧,每帧都必须有同等墨水量。
            (VelaTerminalControl control, Window window) = ShowTerminal("persistent text across frames");

            int first = InkPixels(RenderFrame(window).Pixels);
            Assert.IsGreaterThan(200, first, "首帧就没画出文本。");

            for (int frame = 0; frame < 5; frame++)
            {
                control.InvalidateTerminal();
                int ink = InkPixels(RenderFrame(window).Pixels);
                Assert.IsGreaterThan(
                    first / 2,
                    ink,
                    $"第 {frame + 2} 帧的墨水量({ink})相对首帧({first})塌陷 —— 文本 blob 可能被提前释放了。");
            }

            window.Close();
        });
    }

    [TestMethod]
    public void CopilotInputBox_HalfBlocksAndHeavyRail_HaveNoVerticalSeams_EvenWithTallLineHeight()
    {
        OnUi(() =>
        {
            const string inputBox =
                "\e[?25l" +
                "\e[38;2;0;205;0m\u257B\e[38;2;31;34;38m\u2584\u2584\u2584\u2584\u2584\u2584\e[0m\r\n" +
                "\e[38;2;0;205;0m\u2503\e[48;2;31;34;38m      \e[0m\r\n" +
                "\e[38;2;0;205;0m\u2579\e[38;2;31;34;38m\u2580\u2580\u2580\u2580\u2580\u2580\e[0m";

            var control = new VelaTerminalControl
            {
                ShowLineNumber = false,
                ShowLineTimestamp = false,
                ShowFoldMarker = false,
                CursorBlink = false,
                LineHeight = 1.4
            };
            control.Feed(Encoding.UTF8.GetBytes(inputBox));
            var window = new Window { Width = 640, Height = 360, Content = control };
            window.Show();
            try
            {
                (uint[] pixels, int width, int height) = RenderFrame(window);
                Rect railCell0 = control.CellRectForTest(0, 0);
                Rect fillCell0 = control.CellRectForTest(2, 0);
                int railX0 = (int)Math.Floor(railCell0.Left);
                int railX1 = (int)Math.Ceiling(railCell0.Right);
                int fillX = (int)((fillCell0.Left + fillCell0.Right) / 2);
                int scanHeight = Math.Min(height, (int)Math.Ceiling(control.CellHeightForTest * 3));

                // 从空白区与第 1 行实底采样目标像素值，避免不同平台 Skia 的 RGBA/BGRA 字节序差异。
                uint bg = pixels[(height - 2) * width + (width - 2)];
                int midRowY = (int)(control.CellHeightForTest * 1.5);
                uint fill = pixels[midRowY * width + fillX];
                Assert.AreNotEqual(bg, fill, "第 1 行背景色应与默认背景不同。");

                uint green = bg;
                for (int x = railX0; x < railX1 && x < width; x++)
                {
                    if (pixels[midRowY * width + x] != bg)
                    {
                        green = pixels[midRowY * width + x];
                        break;
                    }
                }
                Assert.AreNotEqual(bg, green, "第 1 行第 0 列的 ┃ 应绘出绿色像素。");
                Assert.AreNotEqual(fill, green);

                int greenFirstY = -1, greenLastY = -1;
                int fillFirstY = -1, fillLastY = -1;
                for (int y = 0; y < scanHeight; y++)
                {
                    bool rowHasGreen = false;
                    for (int x = railX0; x < railX1 && x < width; x++)
                    {
                        if (pixels[y * width + x] == green)
                        {
                            rowHasGreen = true;
                            break;
                        }
                    }
                    if (rowHasGreen)
                    {
                        if (greenFirstY < 0)
                        {
                            greenFirstY = y;
                        }
                        greenLastY = y;
                    }
                    if (pixels[y * width + fillX] == fill)
                    {
                        if (fillFirstY < 0)
                        {
                            fillFirstY = y;
                        }
                        fillLastY = y;
                    }
                }

                Assert.IsGreaterThan(0, greenFirstY, "第 0 行的 ╻ 应从单元格下半段开始绘制。");
                Assert.AreEqual(fillFirstY, greenFirstY, "╻ 顶部应与同行 ▄ 顶部像素级平齐。");
                Assert.AreEqual(fillLastY, greenLastY, "╹ 底部应与同行 ▀ 底部像素级平齐。");
                Assert.IsGreaterThan((int)(control.CellHeightForTest * 1.5), fillLastY - fillFirstY, "输入框总高度应接近 2 行。");

                // 从顶部到底部每一行像素都必须连续：竖条无断点、灰底无横缝。
                for (int y = fillFirstY; y <= fillLastY; y++)
                {
                    bool rowHasGreen = false;
                    for (int x = railX0; x < railX1 && x < width; x++)
                    {
                        if (pixels[y * width + x] == green)
                        {
                            rowHasGreen = true;
                            break;
                        }
                    }
                    Assert.IsTrue(rowHasGreen, $"左侧绿条 ╻┃╹ 在 y={y} 处出现断点。");
                    Assert.AreEqual(fill, pixels[y * width + fillX], $"灰色输入框 ▄/背景/▀ 在 y={y} 处出现接缝。");
                }
            }
            finally
            {
                window.Close();
                control.Dispose();
            }
        });
    }

    [TestMethod]
    public void BoxDrawingAndBlockElements_AllCodePointsRasterizeCleanly()
    {
        OnUi(() =>
        {
            var sb = new StringBuilder("\e[?25l");
            for (int cp = 0x2500; cp <= 0x259F; cp++)
            {
                sb.Append((char)cp);
                if ((cp - 0x2500 + 1) % 32 == 0)
                {
                    sb.Append("\r\n");
                }
            }
            (VelaTerminalControl control, Window window) = ShowTerminal(sb.ToString());
            try
            {
                (uint[] pixels, _, _) = RenderFrame(window);
                Assert.IsGreaterThan(2000, InkPixels(pixels), "全部 160 个制表符与方块字符应正常几何光栅化。");
            }
            finally
            {
                window.Close();
                control.Dispose();
            }
        });
    }

    [TestMethod]
    public void UnfocusedCursor_PreservesBarAndUnderlineShapes_WhileBlockStaysHollow()
    {
        OnUi(() =>
        {
            static (uint[] Pixels, int Width, Rect Cell) CaptureUnfocused(string style)
            {
                var control = new VelaTerminalControl
                {
                    ShowLineNumber = false,
                    ShowLineTimestamp = false,
                    ShowFoldMarker = false,
                    CursorBlink = false,
                    CursorStyle = style
                };
                var window = new Window { Width = 320, Height = 160, Content = control };
                window.Show();
                try
                {
                    (uint[] pixels, int width, _) = RenderFrame(window);
                    return (pixels, width, control.CellRectForTest(0, 0));
                }
                finally
                {
                    window.Close();
                    control.Dispose();
                }
            }

            static (int MinX, int MaxX, int MinY, int MaxY, int Count) InkBounds(uint[] pixels, int width, Rect cell)
            {
                uint bg = pixels[(int)cell.Bottom * width + (int)cell.Right + 10];
                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1, count = 0;
                int x0 = (int)Math.Floor(cell.Left);
                int x1 = (int)Math.Ceiling(cell.Right);
                int y0 = (int)Math.Floor(cell.Top);
                int y1 = (int)Math.Ceiling(cell.Bottom);
                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        if (pixels[y * width + x] != bg)
                        {
                            count++;
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                return (minX, maxX, minY, maxY, count);
            }

            (uint[] barPx, int barW, Rect barCell) = CaptureUnfocused("bar");
            (int barMinX, int barMaxX, int barMinY, int barMaxY, int barCount) = InkBounds(barPx, barW, barCell);
            Assert.IsGreaterThan(0, barCount, "失焦 bar 光标仍应可见。");
            Assert.IsLessThan((int)(barCell.Width / 2), barMaxX - barMinX, "失焦 bar 光标应保持细竖线,不再变成整格方框。");
            Assert.IsGreaterThan((int)(barCell.Height / 2), barMaxY - barMinY, "失焦 bar 光标应占满行高。");

            (uint[] ulPx, int ulW, Rect ulCell) = CaptureUnfocused("underline");
            (int ulMinX, int ulMaxX, int ulMinY, int ulMaxY, int ulCount) = InkBounds(ulPx, ulW, ulCell);
            Assert.IsGreaterThan(0, ulCount, "失焦 underline 光标仍应可见。");
            Assert.IsLessThan((int)(ulCell.Height / 2), ulMaxY - ulMinY, "失焦 underline 光标应保持底部横线。");
            Assert.IsGreaterThan((int)(ulCell.Width / 2), ulMaxX - ulMinX, "失焦 underline 光标应占满格宽。");

            (uint[] blkPx, int blkW, Rect blkCell) = CaptureUnfocused("block");
            (int blkMinX, int blkMaxX, int blkMinY, int blkMaxY, int blkCount) = InkBounds(blkPx, blkW, blkCell);
            Assert.IsGreaterThan(0, blkCount, "失焦 block 光标应画空心轮廓。");
            Assert.IsGreaterThan((int)(blkCell.Width / 2), blkMaxX - blkMinX, "失焦 block 光标应跨越格宽。");
            Assert.IsGreaterThan((int)(blkCell.Height / 2), blkMaxY - blkMinY, "失焦 block 光标应跨越格高。");
            uint blkBg = blkPx[(int)blkCell.Bottom * blkW + (int)blkCell.Right + 10];
            int cx = (int)((blkCell.Left + blkCell.Right) / 2);
            int cy = (int)((blkCell.Top + blkCell.Bottom) / 2);
            Assert.AreEqual(blkBg, blkPx[cy * blkW + cx], "失焦 block 光标内部应为空心。");
        });
    }
}
