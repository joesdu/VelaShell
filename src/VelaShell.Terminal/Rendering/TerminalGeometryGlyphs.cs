using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using VelaShell.Terminal.Emulation;

namespace VelaShell.Terminal.Rendering;

/// <summary>
/// Unicode 制表符（Box Drawing，<c>U+2500–U+257F</c>）与方块元素（Block Elements，<c>U+2580–U+259F</c>）的
/// 内置几何绘制。
/// <para>
/// 这些字符如果直接交给字体光栅化，会受字体自身包围盒、行高倍数（<c>LineHeight</c>）、回退字体差异
/// 与分数 DPI 抗锯齿影响，在相邻单元格之间产生断点或暗色横缝（例如 Copilot CLI / Claude Code 输入框的
/// <c>╻┃╹</c> + <c>▄▀</c>、tmux / lazygit / htop 的边框与进度条）。改为按单元格已吸附的设备像素边界
/// 直接几何填充，在 Windows / macOS / Linux 及任意字体、行高、缩放下都严丝合缝。
/// </para>
/// </summary>
internal static class TerminalGeometryGlyphs
{
    private const byte None = 0;
    private const byte Light = 1;
    private const byte Heavy = 2;
    private const byte Double = 3;

    // 4 条臂各占 2 bit:(Left << 6) | (Right << 4) | (Up << 2) | Down。
    // 0 表示需要专门绘制（虚线、圆角、对角线）。
    private static readonly byte[] BoxArms =
    [
        // U+2500–250F
        Pack(Light, Light, None, None),   // 2500 ─
        Pack(Heavy, Heavy, None, None),   // 2501 ━
        Pack(None, None, Light, Light),   // 2502 │
        Pack(None, None, Heavy, Heavy),   // 2503 ┃
        0, 0, 0, 0, 0, 0, 0, 0,           // 2504–250B 虚线
        Pack(None, Light, None, Light),   // 250C ┌
        Pack(None, Heavy, None, Light),   // 250D ┍
        Pack(None, Light, None, Heavy),   // 250E ┎
        Pack(None, Heavy, None, Heavy),   // 250F ┏

        // U+2510–251F
        Pack(Light, None, None, Light),   // 2510 ┐
        Pack(Heavy, None, None, Light),   // 2511 ┑
        Pack(Light, None, None, Heavy),   // 2512 ┒
        Pack(Heavy, None, None, Heavy),   // 2513 ┓
        Pack(None, Light, Light, None),   // 2514 └
        Pack(None, Heavy, Light, None),   // 2515 ┕
        Pack(None, Light, Heavy, None),   // 2516 ┖
        Pack(None, Heavy, Heavy, None),   // 2517 ┗
        Pack(Light, None, Light, None),   // 2518 ┘
        Pack(Heavy, None, Light, None),   // 2519 ┙
        Pack(Light, None, Heavy, None),   // 251A ┚
        Pack(Heavy, None, Heavy, None),   // 251B ┛
        Pack(None, Light, Light, Light),  // 251C ├
        Pack(None, Heavy, Light, Light),  // 251D ┝
        Pack(None, Light, Heavy, Light),  // 251E ┞
        Pack(None, Light, Light, Heavy),  // 251F ┟

        // U+2520–252F
        Pack(None, Light, Heavy, Heavy),  // 2520 ┠
        Pack(None, Heavy, Heavy, Light),  // 2521 ┡
        Pack(None, Heavy, Light, Heavy),  // 2522 ┢
        Pack(None, Heavy, Heavy, Heavy),  // 2523 ┣
        Pack(Light, None, Light, Light),  // 2524 ┤
        Pack(Heavy, None, Light, Light),  // 2525 ┥
        Pack(Light, None, Heavy, Light),  // 2526 ┦
        Pack(Light, None, Light, Heavy),  // 2527 ┧
        Pack(Light, None, Heavy, Heavy),  // 2528 ┨
        Pack(Heavy, None, Heavy, Light),  // 2529 ┩
        Pack(Heavy, None, Light, Heavy),  // 252A ┪
        Pack(Heavy, None, Heavy, Heavy),  // 252B ┫
        Pack(Light, Light, None, Light),  // 252C ┬
        Pack(Heavy, Light, None, Light),  // 252D ┭
        Pack(Light, Heavy, None, Light),  // 252E ┮
        Pack(Heavy, Heavy, None, Light),  // 252F ┯

        // U+2530–253F
        Pack(Light, Light, None, Heavy),  // 2530 ┰
        Pack(Heavy, Light, None, Heavy),  // 2531 ┱
        Pack(Light, Heavy, None, Heavy),  // 2532 ┲
        Pack(Heavy, Heavy, None, Heavy),  // 2533 ┳
        Pack(Light, Light, Light, None),  // 2534 ┴
        Pack(Heavy, Light, Light, None),  // 2535 ┵
        Pack(Light, Heavy, Light, None),  // 2536 ┶
        Pack(Heavy, Heavy, Light, None),  // 2537 ┷
        Pack(Light, Light, Heavy, None),  // 2538 ┸
        Pack(Heavy, Light, Heavy, None),  // 2539 ┹
        Pack(Light, Heavy, Heavy, None),  // 253A ┺
        Pack(Heavy, Heavy, Heavy, None),  // 253B ┻
        Pack(Light, Light, Light, Light), // 253C ┼
        Pack(Heavy, Light, Light, Light), // 253D ┽
        Pack(Light, Heavy, Light, Light), // 253E ┾
        Pack(Heavy, Heavy, Light, Light), // 253F ┿

        // U+2540–254F
        Pack(Light, Light, Heavy, Light), // 2540 ╀
        Pack(Light, Light, Light, Heavy), // 2541 ╁
        Pack(Light, Light, Heavy, Heavy), // 2542 ╂
        Pack(Heavy, Light, Heavy, Light), // 2543 ╃
        Pack(Light, Heavy, Heavy, Light), // 2544 ╄
        Pack(Heavy, Light, Light, Heavy), // 2545 ╅
        Pack(Light, Heavy, Light, Heavy), // 2546 ╆
        Pack(Heavy, Heavy, Heavy, Light), // 2547 ╇
        Pack(Heavy, Heavy, Light, Heavy), // 2548 ╈
        Pack(Heavy, Light, Heavy, Heavy), // 2549 ╉
        Pack(Light, Heavy, Heavy, Heavy), // 254A ╊
        Pack(Heavy, Heavy, Heavy, Heavy), // 254B ╋
        0, 0, 0, 0,                       // 254C–254F 双虚线

        // U+2550–255F
        Pack(Double, Double, None, None),   // 2550 ═
        Pack(None, None, Double, Double),   // 2551 ║
        Pack(None, Double, None, Light),    // 2552 ╒
        Pack(None, Light, None, Double),    // 2553 ╓
        Pack(None, Double, None, Double),   // 2554 ╔
        Pack(Double, None, None, Light),    // 2555 ╕
        Pack(Light, None, None, Double),    // 2556 ╖
        Pack(Double, None, None, Double),   // 2557 ╗
        Pack(None, Double, Light, None),    // 2558 ╘
        Pack(None, Light, Double, None),    // 2559 ╙
        Pack(None, Double, Double, None),   // 255A ╚
        Pack(Double, None, Light, None),    // 255B ╛
        Pack(Light, None, Double, None),    // 255C ╜
        Pack(Double, None, Double, None),   // 255D ╝
        Pack(None, Double, Light, Light),   // 255E ╞
        Pack(None, Light, Double, Double),  // 255F ╟

        // U+2560–256F
        Pack(None, Double, Double, Double), // 2560 ╠
        Pack(Double, None, Light, Light),   // 2561 ╡
        Pack(Light, None, Double, Double),  // 2562 ╢
        Pack(Double, None, Double, Double), // 2563 ╣
        Pack(Double, Double, None, Light),  // 2564 ╤
        Pack(Light, Light, None, Double),   // 2565 ╥
        Pack(Double, Double, None, Double), // 2566 ╦
        Pack(Double, Double, Light, None),  // 2567 ╧
        Pack(Light, Light, Double, None),   // 2568 ╨
        Pack(Double, Double, Double, None), // 2569 ╩
        Pack(Double, Double, Light, Light), // 256A ╪
        Pack(Light, Light, Double, Double), // 256B ╫
        Pack(Double, Double, Double, Double), // 256C ╬
        0, 0, 0,                            // 256D–256F 圆角 ╭ ╮ ╯

        // U+2570–257F
        0,                                // 2570 圆角 ╰
        0, 0, 0,                          // 2571–2573 对角线 ╱ ╲ ╳
        Pack(Light, None, None, None),    // 2574 ╴
        Pack(None, None, Light, None),    // 2575 ╵
        Pack(None, Light, None, None),    // 2576 ╶
        Pack(None, None, None, Light),    // 2577 ╷
        Pack(Heavy, None, None, None),    // 2578 ╸
        Pack(None, None, Heavy, None),    // 2579 ╹
        Pack(None, Heavy, None, None),    // 257A ╺
        Pack(None, None, None, Heavy),    // 257B ╻
        Pack(Light, Heavy, None, None),   // 257C ╼
        Pack(None, None, Light, Heavy),   // 257D ╽
        Pack(Heavy, Light, None, None),   // 257E ╾
        Pack(None, None, Heavy, Light),   // 257F ╿
    ];

    // 象限方块 U+2596–U+259F:bit0=左上, bit1=右上, bit2=左下, bit3=右下。
    private static ReadOnlySpan<byte> QuadrantMasks =>
    [
        0b0100, // 2596 ▖
        0b1000, // 2597 ▗
        0b0001, // 2598 ▘
        0b1101, // 2599 ▙
        0b1001, // 259A ▚
        0b0111, // 259B ▛
        0b1011, // 259C ▜
        0b0010, // 259D ▝
        0b0110, // 259E ▞
        0b1110, // 259F ▟
    ];

    /// <summary>该码位是否由内置几何路径绘制（Box Drawing 与 Block Elements）。</summary>
    public static bool IsSupported(int rune) => (uint)(rune - 0x2500) <= (0x259F - 0x2500);

    /// <summary>在已对齐设备像素的单元格矩形 <paramref name="cell" /> 内几何绘制该字符。</summary>
    public static void Draw(
        DrawingContext context,
        Rect cell,
        DevicePixelGrid pixels,
        int rune,
        Rgba foreground,
        Func<Rgba, ImmutableSolidColorBrush> brushFor)
    {
        if (cell.Width <= 0 || cell.Height <= 0)
        {
            return;
        }
        if (rune >= 0x2580)
        {
            DrawBlockElement(context, cell, pixels, rune, foreground, brushFor);
        }
        else
        {
            DrawBoxDrawing(context, cell, pixels, rune, brushFor(foreground));
        }
    }

    // ---- Block Elements (U+2580–U+259F) -------------------------------------

    private static void DrawBlockElement(
        DrawingContext context,
        Rect cell,
        DevicePixelGrid pixels,
        int rune,
        Rgba foreground,
        Func<Rgba, ImmutableSolidColorBrush> brushFor)
    {
        double scale = pixels.Scale;
        double px = 1.0 / scale;
        int wPx = Math.Max(1, (int)Math.Round(cell.Width * scale));
        int hPx = Math.Max(1, (int)Math.Round(cell.Height * scale));
        int midX = wPx / 2;
        int midY = hPx / 2;

        if (rune is >= 0x2591 and <= 0x2593)
        {
            // ░ / ▒ / ▓:25% / 50% / 75% 前景透明度铺满整格，跨 DPI 无摩尔纹。
            int weight = rune - 0x2590; // 1, 2, 3
            byte alpha = (byte)((foreground.A * weight + 2) / 4);
            context.FillRectangle(brushFor(new(alpha, foreground.R, foreground.G, foreground.B)), cell);
            return;
        }

        ImmutableSolidColorBrush brush = brushFor(foreground);
        if (rune >= 0x2596)
        {
            byte mask = QuadrantMasks[rune - 0x2596];
            if ((mask & 0b0001) != 0)
            {
                FillPx(context, brush, cell, px, 0, 0, midX, midY);
            }
            if ((mask & 0b0010) != 0)
            {
                FillPx(context, brush, cell, px, midX, 0, wPx, midY);
            }
            if ((mask & 0b0100) != 0)
            {
                FillPx(context, brush, cell, px, 0, midY, midX, hPx);
            }
            if ((mask & 0b1000) != 0)
            {
                FillPx(context, brush, cell, px, midX, midY, wPx, hPx);
            }
            return;
        }

        switch (rune)
        {
            case 0x2580: // ▀ 上半格
                FillPx(context, brush, cell, px, 0, 0, wPx, midY);
                break;
            case >= 0x2581 and <= 0x2587: // ▁..▇ 下 1/8..7/8 格
                {
                    int eighths = rune - 0x2580;
                    int h = Math.Clamp((int)Math.Round(hPx * eighths / 8.0), 1, hPx);
                    // ▄ (4/8) 固定落在 hPx - midY，与 ▀ (0..midY) 和 ╻/╹ 共享同一中线。
                    int y0 = eighths == 4 ? midY : hPx - h;
                    FillPx(context, brush, cell, px, 0, y0, wPx, hPx);
                    break;
                }
            case 0x2588: // █ 满格
                context.FillRectangle(brush, cell);
                break;
            case >= 0x2589 and <= 0x258F: // ▉..▏ 左 7/8..1/8 格
                {
                    int eighths = 0x2590 - rune;
                    int w = Math.Clamp((int)Math.Round(wPx * eighths / 8.0), 1, wPx);
                    int x1 = eighths == 4 ? midX : w;
                    FillPx(context, brush, cell, px, 0, 0, x1, hPx);
                    break;
                }
            case 0x2590: // ▐ 右半格
                FillPx(context, brush, cell, px, midX, 0, wPx, hPx);
                break;
            case 0x2594: // ▔ 上 1/8 格
                FillPx(context, brush, cell, px, 0, 0, wPx, Math.Max(1, (int)Math.Round(hPx / 8.0)));
                break;
            case 0x2595: // ▕ 右 1/8 格
                {
                    int w = Math.Max(1, (int)Math.Round(wPx / 8.0));
                    FillPx(context, brush, cell, px, wPx - w, 0, wPx, hPx);
                    break;
                }
        }
    }

    // ---- Box Drawing (U+2500–U+257F) ----------------------------------------

    private static void DrawBoxDrawing(
        DrawingContext context,
        Rect cell,
        DevicePixelGrid pixels,
        int rune,
        ImmutableSolidColorBrush brush)
    {
        double scale = pixels.Scale;
        double px = 1.0 / scale;
        int wPx = Math.Max(1, (int)Math.Round(cell.Width * scale));
        int hPx = Math.Max(1, (int)Math.Round(cell.Height * scale));

        int lightPx = Math.Max(1, (int)Math.Round(wPx / 8.0));
        int heavyPx = Math.Clamp(Math.Max(lightPx + 1, lightPx * 2), lightPx, Math.Max(lightPx, wPx / 2));
        // 双线需要 2 条细线 + 1 条间隙；窄单元格下退到 1px 线 + 1px 隙，避免两条线糊在一起。
        int dblLinePx = lightPx * 3 <= wPx ? lightPx : 1;
        int dblGapPx = dblLinePx;
        int dblSpanPx = dblLinePx * 2 + dblGapPx;

        int lightX0 = (wPx - lightPx) / 2;
        int lightX1 = lightX0 + lightPx;
        int lightY0 = (hPx - lightPx) / 2;
        int lightY1 = lightY0 + lightPx;

        int heavyX0 = (wPx - heavyPx) / 2;
        int heavyX1 = heavyX0 + heavyPx;
        int heavyY0 = (hPx - heavyPx) / 2;
        int heavyY1 = heavyY0 + heavyPx;

        int dblXLeft0 = (wPx - dblSpanPx) / 2;
        int dblXLeft1 = dblXLeft0 + dblLinePx;
        int dblXRight1 = dblXLeft0 + dblSpanPx;
        int dblXRight0 = dblXRight1 - dblLinePx;

        int dblYTop0 = (hPx - dblSpanPx) / 2;
        int dblYTop1 = dblYTop0 + dblLinePx;
        int dblYBot1 = dblYTop0 + dblSpanPx;
        int dblYBot0 = dblYBot1 - dblLinePx;

        int midX = wPx / 2;
        int midY = hPx / 2;

        byte encoded = BoxArms[rune - 0x2500];
        if (encoded == 0)
        {
            DrawSpecialBoxDrawing(context, cell, px, wPx, hPx, lightPx, heavyPx, lightX0, lightX1, lightY0, lightY1, heavyX0, heavyX1, heavyY0, heavyY1, rune, brush);
            return;
        }

        byte left = (byte)((encoded >> 6) & 0b11);
        byte right = (byte)((encoded >> 4) & 0b11);
        byte up = (byte)((encoded >> 2) & 0b11);
        byte down = (byte)(encoded & 0b11);

        bool hasHoriz = left != None || right != None;
        bool hasVert = up != None || down != None;

        // 用于单线/粗线交汇的垂直、水平中心区间，保证不同粗细相交时角落闭合、不留缺口。
        int vertBandX0 = (up == Heavy || down == Heavy) ? heavyX0 : lightX0;
        int vertBandX1 = (up == Heavy || down == Heavy) ? heavyX1 : lightX1;
        int horizBandY0 = (left == Heavy || right == Heavy) ? heavyY0 : lightY0;
        int horizBandY1 = (left == Heavy || right == Heavy) ? heavyY1 : lightY1;

        // ---- 左臂 ----
        if (left == Double)
        {
            int topEnd = up == Double ? dblXLeft1
                : right == Double ? midX
                : down == Double ? dblXRight1
                : hasVert ? lightX1 : midX;
            int botEnd = down == Double ? dblXLeft1
                : right == Double ? midX
                : up == Double ? dblXRight1
                : hasVert ? lightX1 : midX;
            FillPx(context, brush, cell, px, 0, dblYTop0, topEnd, dblYTop1);
            FillPx(context, brush, cell, px, 0, dblYBot0, botEnd, dblYBot1);
        }
        else if (left != None)
        {
            int y0 = left == Heavy ? heavyY0 : lightY0;
            int y1 = left == Heavy ? heavyY1 : lightY1;
            int x1;
            if (up == Double || down == Double)
            {
                x1 = right != None ? midX
                    : (up == Double && down == Double) ? dblXLeft1 : dblXRight1;
            }
            else if (hasVert)
            {
                x1 = vertBandX1;
            }
            else
            {
                x1 = midX;
            }
            FillPx(context, brush, cell, px, 0, y0, x1, y1);
        }

        // ---- 右臂 ----
        if (right == Double)
        {
            int topStart = up == Double ? dblXRight0
                : left == Double ? midX
                : down == Double ? dblXLeft0
                : hasVert ? lightX0 : midX;
            int botStart = down == Double ? dblXRight0
                : left == Double ? midX
                : up == Double ? dblXLeft0
                : hasVert ? lightX0 : midX;
            FillPx(context, brush, cell, px, topStart, dblYTop0, wPx, dblYTop1);
            FillPx(context, brush, cell, px, botStart, dblYBot0, wPx, dblYBot1);
        }
        else if (right != None)
        {
            int y0 = right == Heavy ? heavyY0 : lightY0;
            int y1 = right == Heavy ? heavyY1 : lightY1;
            int x0;
            if (up == Double || down == Double)
            {
                x0 = left != None ? midX
                    : (up == Double && down == Double) ? dblXRight0 : dblXLeft0;
            }
            else if (hasVert)
            {
                x0 = vertBandX0;
            }
            else
            {
                x0 = midX;
            }
            FillPx(context, brush, cell, px, x0, y0, wPx, y1);
        }

        // ---- 上臂 ----
        if (up == Double)
        {
            int leftEnd = left == Double ? dblYTop1
                : down == Double ? midY
                : right == Double ? dblYBot1
                : hasHoriz ? lightY1 : midY;
            int rightEnd = right == Double ? dblYTop1
                : down == Double ? midY
                : left == Double ? dblYBot1
                : hasHoriz ? lightY1 : midY;
            FillPx(context, brush, cell, px, dblXLeft0, 0, dblXLeft1, leftEnd);
            FillPx(context, brush, cell, px, dblXRight0, 0, dblXRight1, rightEnd);
        }
        else if (up != None)
        {
            int x0 = up == Heavy ? heavyX0 : lightX0;
            int x1 = up == Heavy ? heavyX1 : lightX1;
            int y1;
            if (left == Double || right == Double)
            {
                y1 = down != None ? midY
                    : (left == Double && right == Double) ? dblYTop1 : dblYBot1;
            }
            else if (hasHoriz)
            {
                y1 = horizBandY1;
            }
            else
            {
                // 独立的半竖线 ╵ / ╹ 停在 midY，与同行的上半块 ▀ 底边像素级平齐。
                y1 = midY;
            }
            FillPx(context, brush, cell, px, x0, 0, x1, y1);
        }

        // ---- 下臂 ----
        if (down == Double)
        {
            int leftStart = left == Double ? dblYBot0
                : up == Double ? midY
                : right == Double ? dblYTop0
                : hasHoriz ? lightY0 : midY;
            int rightStart = right == Double ? dblYBot0
                : up == Double ? midY
                : left == Double ? dblYTop0
                : hasHoriz ? lightY0 : midY;
            FillPx(context, brush, cell, px, dblXLeft0, leftStart, dblXLeft1, hPx);
            FillPx(context, brush, cell, px, dblXRight0, rightStart, dblXRight1, hPx);
        }
        else if (down != None)
        {
            int x0 = down == Heavy ? heavyX0 : lightX0;
            int x1 = down == Heavy ? heavyX1 : lightX1;
            int y0;
            if (left == Double || right == Double)
            {
                y0 = up != None ? midY
                    : (left == Double && right == Double) ? dblYBot0 : dblYTop0;
            }
            else if (hasHoriz)
            {
                y0 = horizBandY0;
            }
            else
            {
                // 独立的半竖线 ╷ / ╻ 从 midY 起笔，与同行的下半块 ▄ 顶边像素级平齐。
                y0 = midY;
            }
            FillPx(context, brush, cell, px, x0, y0, x1, hPx);
        }
    }

    private static void DrawSpecialBoxDrawing(
        DrawingContext context,
        Rect cell,
        double px,
        int wPx,
        int hPx,
        int lightPx,
        int heavyPx,
        int lightX0,
        int lightX1,
        int lightY0,
        int lightY1,
        int heavyX0,
        int heavyX1,
        int heavyY0,
        int heavyY1,
        int rune,
        ImmutableSolidColorBrush brush)
    {
        switch (rune)
        {
            // 虚线（2 / 3 / 4 段）：左右或上下各留 0.2 周期空隙，跨单元格拼接时虚线节律均匀。
            case 0x2504: DrawHorizontalDashes(context, cell, px, wPx, lightY0, lightY1, 3, brush); break; // ┄
            case 0x2505: DrawHorizontalDashes(context, cell, px, wPx, heavyY0, heavyY1, 3, brush); break; // ┅
            case 0x2506: DrawVerticalDashes(context, cell, px, hPx, lightX0, lightX1, 3, brush); break;   // ┆
            case 0x2507: DrawVerticalDashes(context, cell, px, hPx, heavyX0, heavyX1, 3, brush); break;   // ┇
            case 0x2508: DrawHorizontalDashes(context, cell, px, wPx, lightY0, lightY1, 4, brush); break; // ┈
            case 0x2509: DrawHorizontalDashes(context, cell, px, wPx, heavyY0, heavyY1, 4, brush); break; // ┉
            case 0x250A: DrawVerticalDashes(context, cell, px, hPx, lightX0, lightX1, 4, brush); break;   // ┊
            case 0x250B: DrawVerticalDashes(context, cell, px, hPx, heavyX0, heavyX1, 4, brush); break;   // ┋
            case 0x254C: DrawHorizontalDashes(context, cell, px, wPx, lightY0, lightY1, 2, brush); break; // ╌
            case 0x254D: DrawHorizontalDashes(context, cell, px, wPx, heavyY0, heavyY1, 2, brush); break; // ╍
            case 0x254E: DrawVerticalDashes(context, cell, px, hPx, lightX0, lightX1, 2, brush); break;   // ╎
            case 0x254F: DrawVerticalDashes(context, cell, px, hPx, heavyX0, heavyX1, 2, brush); break;   // ╏

            // 圆角 ╭ ╮ ╯ ╰：端点对齐邻格 ─ 与 │ 的像素中心线，圆弧半径受限于较短半边。
            case >= 0x256D and <= 0x2570:
                DrawRoundedCorner(context, cell, px, lightPx, lightX0, lightX1, lightY0, lightY1, rune, brush);
                break;

            // 对角线 ╱ ╲ ╳：裁剪在单元格内，防止线帽越出格界。
            case >= 0x2571 and <= 0x2573:
                {
                    var pen = new ImmutablePen(brush, lightPx * px);
                    using (context.PushClip(cell))
                    {
                        if (rune is 0x2571 or 0x2573)
                        {
                            context.DrawLine(pen, new(cell.Right, cell.Top), new(cell.Left, cell.Bottom));
                        }
                        if (rune is 0x2572 or 0x2573)
                        {
                            context.DrawLine(pen, new(cell.Left, cell.Top), new(cell.Right, cell.Bottom));
                        }
                    }
                    break;
                }
        }
    }

    private static void DrawHorizontalDashes(
        DrawingContext context,
        Rect cell,
        double px,
        int wPx,
        int y0,
        int y1,
        int count,
        ImmutableSolidColorBrush brush)
    {
        double period = (double)wPx / count;
        for (int i = 0; i < count; i++)
        {
            int x0 = (int)Math.Floor((i + 0.2) * period);
            int x1 = Math.Max(x0 + 1, (int)Math.Ceiling((i + 0.8) * period));
            FillPx(context, brush, cell, px, Math.Clamp(x0, 0, wPx), y0, Math.Clamp(x1, 0, wPx), y1);
        }
    }

    private static void DrawVerticalDashes(
        DrawingContext context,
        Rect cell,
        double px,
        int hPx,
        int x0,
        int x1,
        int count,
        ImmutableSolidColorBrush brush)
    {
        double period = (double)hPx / count;
        for (int i = 0; i < count; i++)
        {
            int y0 = (int)Math.Floor((i + 0.2) * period);
            int y1 = Math.Max(y0 + 1, (int)Math.Ceiling((i + 0.8) * period));
            FillPx(context, brush, cell, px, x0, Math.Clamp(y0, 0, hPx), x1, Math.Clamp(y1, 0, hPx));
        }
    }

    private static void DrawRoundedCorner(
        DrawingContext context,
        Rect cell,
        double px,
        int lightPx,
        int lightX0,
        int lightX1,
        int lightY0,
        int lightY1,
        int rune,
        ImmutableSolidColorBrush brush)
    {
        double cx = cell.Left + (lightX0 + lightX1) * 0.5 * px;
        double cy = cell.Top + (lightY0 + lightY1) * 0.5 * px;
        bool goRight = rune is 0x256D or 0x2570;
        bool goDown = rune is 0x256D or 0x256E;

        double hEnd = goRight ? cell.Right : cell.Left;
        double vEnd = goDown ? cell.Bottom : cell.Top;
        double r = Math.Min(Math.Abs(hEnd - cx), Math.Abs(vEnd - cy));

        double arcStartX = cx + (goRight ? r : -r);
        double arcEndY = cy + (goDown ? r : -r);

        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(new(hEnd, cy), isFilled: false);
            if (Math.Abs(hEnd - arcStartX) > 1e-6)
            {
                g.LineTo(new(arcStartX, cy));
            }
            g.QuadraticBezierTo(new(cx, cy), new(cx, arcEndY));
            if (Math.Abs(vEnd - arcEndY) > 1e-6)
            {
                g.LineTo(new(cx, vEnd));
            }
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new ImmutablePen(brush, lightPx * px), geometry);
    }

    private static void FillPx(
        DrawingContext context,
        IBrush brush,
        Rect cell,
        double px,
        int x0,
        int y0,
        int x1,
        int y1)
    {
        if (x1 <= x0 || y1 <= y0)
        {
            return;
        }
        context.FillRectangle(brush, new(cell.Left + x0 * px, cell.Top + y0 * px, (x1 - x0) * px, (y1 - y0) * px));
    }

    private static byte Pack(byte left, byte right, byte up, byte down) =>
        (byte)((left << 6) | (right << 4) | (up << 2) | down);
}
