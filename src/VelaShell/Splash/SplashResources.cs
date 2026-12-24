using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using static VelaShell.Splash.SplashNative;

namespace VelaShell.Splash;

/// <summary>
/// 启动画面的字体与图片资源（零 SkiaSharp / 零 Avalonia 依赖）：
/// 图片由 <see cref="SimdCodecsImageDecoder" /> 解码为 <see cref="DecodedImage" />，
/// 文字在 Windows 上通过 GDI <c>CreateFontW</c> 渲染抗锯齿系统字形（自动支持 CJK、希腊字母与盲文点阵），
/// 在非 Windows 平台回退到内置点阵字形，保证预览跨平台可用。
/// </summary>
internal sealed class SplashResources : IDisposable
{
    private const string LogoResource = "VelaShell.Splash.logo.png";
    internal const string MascotRelativePath = "splash/mascot.png";

    private readonly List<IDisposable> _owned = [];
    private DecodedImage? _mascot;
    private bool _mascotLoaded;

    private SplashResources(CultureInfo culture)
    {
        _ = culture;
        Ui = Own(new SplashFace(["Segoe UI", "Microsoft YaHei"], weight: 400, isMonospace: false));
        UiMedium = Own(new SplashFace(["Segoe UI", "Microsoft YaHei"], weight: 500, isMonospace: false));
        UiSemibold = Own(new SplashFace(["Segoe UI", "Microsoft YaHei"], weight: 600, isMonospace: false));
        Mono = Own(new SplashFace(["Cascadia Mono", "Consolas"], weight: 400, isMonospace: true));
        MonoSemibold = Own(new SplashFace(["Cascadia Mono", "Consolas"], weight: 600, isMonospace: true));
        MonoBold = Own(new SplashFace(["Cascadia Mono", "Consolas"], weight: 700, isMonospace: true));
        Logo = LoadLogo();
    }

    public SplashFace Ui { get; }
    public SplashFace UiMedium { get; }
    public SplashFace UiSemibold { get; }
    public SplashFace Mono { get; }
    public SplashFace MonoSemibold { get; }
    public SplashFace MonoBold { get; }

    /// <summary>应用 Logo;读不到时为 <see langword="null" />。</summary>
    public DecodedImage? Logo { get; }

    /// <summary>看板娘插画;第一次访问时才读盘,读不到为 <see langword="null" />。</summary>
    public DecodedImage? Mascot
    {
        get
        {
            if (!_mascotLoaded)
            {
                _mascotLoaded = true;
                _mascot = LoadMascot();
            }
            return _mascot;
        }
    }

    /// <summary>按指定界面文化创建资源。</summary>
    public static SplashResources Create(CultureInfo culture) => new(culture);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (IDisposable item in _owned)
        {
            item.Dispose();
        }
        _owned.Clear();
    }

    private T Own<T>(T item) where T : IDisposable
    {
        _owned.Add(item);
        return item;
    }

    private static DecodedImage? LoadLogo()
    {
        try
        {
            using Stream? stream = typeof(SplashResources).Assembly.GetManifestResourceStream(LogoResource);
            if (stream is null)
            {
                return null;
            }
            using var ms = new MemoryStream(stream.CanSeek ? (int)stream.Length : 0);
            stream.CopyTo(ms);
            return SimdCodecsImageDecoder.Default.TryDecode(ms.ToArray(), out DecodedImage? image, premultiplyAlpha: true)
                ? image
                : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static DecodedImage? LoadMascot()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, MascotRelativePath);
            if (!File.Exists(path))
            {
                return null;
            }
            byte[] bytes = File.ReadAllBytes(path);
            return SimdCodecsImageDecoder.Default.TryDecode(bytes, out DecodedImage? image, premultiplyAlpha: true)
                ? image
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// 一种启动画面字体外观（字族 + 字重）：负责文本测宽与绘制到 <see cref="SplashCanvas" />。
/// </summary>
internal sealed unsafe class SplashFace : IDisposable
{
    private sealed record CachedMask(int Width, int Height, byte[] Alpha, float LogicalWidth);

    private readonly string _family;
    private readonly int _weight;
    private readonly bool _isMonospace;
    private readonly Dictionary<(string Text, int PixelHeight), CachedMask> _masks = [];
    private readonly Dictionary<int, nint> _hfonts = [];
    private nint _scratchDc;
    private bool _disposed;

    public SplashFace(string[] families, int weight, bool isMonospace)
    {
        _family = families.Length > 0 ? families[0] : "Segoe UI";
        _weight = weight;
        _isMonospace = isMonospace;
    }

    /// <summary>测量单行文字的逻辑宽度。</summary>
    public float Measure(string text, float size)
    {
        if (string.IsNullOrEmpty(text) || size <= 0f)
        {
            return 0f;
        }
        if (OperatingSystem.IsWindows())
        {
            int px = Math.Max(8, (int)MathF.Round(size * 2f));
            return MeasureWin32(text, px) * 0.5f;
        }
        return EstimateWidth(text, size, _isMonospace);
    }

    /// <summary>以行框顶边定位绘制单行文字，返回文字逻辑宽度。</summary>
    public float Draw(
        SplashCanvas canvas,
        string text,
        float x,
        float top,
        float size,
        ColorRgba color,
        SplashTextAlign align = SplashTextAlign.Left,
        float lineHeight = 0)
    {
        if (string.IsNullOrEmpty(text) || size <= 0f || color.A == 0)
        {
            return 0f;
        }
        float scale = canvas.CurrentScale;
        int pixelHeight = Math.Max(6, (int)MathF.Round(size * scale));
        CachedMask mask = GetOrRasterize(text, pixelHeight, scale);
        float width = mask.LogicalWidth;
        float left = align switch
        {
            SplashTextAlign.Right => x - width,
            SplashTextAlign.Center => x - (width * 0.5f),
            _ => x
        };
        float boxH = lineHeight <= 0f ? size * 1.25f : lineHeight;
        float maskLogicalH = mask.Height / scale;
        float drawTop = top + ((boxH - maskLogicalH) * 0.5f);
        canvas.BlitAlphaMask(mask.Alpha, mask.Width, mask.Height, left, drawTop, color);
        return width;
    }

    private CachedMask GetOrRasterize(string text, int pixelHeight, float scale)
    {
        if (_masks.TryGetValue((text, pixelHeight), out CachedMask? cached))
        {
            return cached;
        }
        if (_masks.Count > 256)
        {
            _masks.Clear();
        }
        CachedMask built = OperatingSystem.IsWindows()
            ? RasterizeWin32(text, pixelHeight, scale)
            : RasterizeFallback(text, pixelHeight, scale);
        _masks[(text, pixelHeight)] = built;
        return built;
    }

    [SupportedOSPlatform("windows")]
    private nint EnsureScratchDc()
    {
        if (_scratchDc == 0)
        {
            nint screenDc = GetDC(0);
            _scratchDc = CreateCompatibleDC(screenDc);
            _ = ReleaseDC(0, screenDc);
        }
        return _scratchDc;
    }

    [SupportedOSPlatform("windows")]
    private nint GetFont(int pixelHeight)
    {
        if (_hfonts.TryGetValue(pixelHeight, out nint font))
        {
            return font;
        }
        // 负高度 = 字符高度（像素），ANTIALIASED_QUALITY = 4
        font = CreateFontW(
            -pixelHeight, 0, 0, 0, _weight, 0, 0, 0,
            1, // DEFAULT_CHARSET
            0, // OUT_DEFAULT_PRECIS
            0, // CLIP_DEFAULT_PRECIS
            4, // ANTIALIASED_QUALITY
            0, // DEFAULT_PITCH
            _family);
        _hfonts[pixelHeight] = font;
        return font;
    }

    [SupportedOSPlatform("windows")]
    private float MeasureWin32(string text, int pixelHeight)
    {
        nint dc = EnsureScratchDc();
        nint font = GetFont(pixelHeight);
        nint oldFont = SelectObject(dc, font);
        try
        {
            SIZE extent;
            if (GetTextExtentPoint32W(dc, text, text.Length, &extent) != 0)
            {
                return extent.Cx;
            }
            return EstimateWidth(text, pixelHeight, _isMonospace);
        }
        finally
        {
            _ = SelectObject(dc, oldFont);
        }
    }

    [SupportedOSPlatform("windows")]
    private CachedMask RasterizeWin32(string text, int pixelHeight, float scale)
    {
        nint dc = EnsureScratchDc();
        nint font = GetFont(pixelHeight);
        nint oldFont = SelectObject(dc, font);
        try
        {
            SIZE extent;
            if (GetTextExtentPoint32W(dc, text, text.Length, &extent) == 0 || extent.Cx <= 0 || extent.Cy <= 0)
            {
                return RasterizeFallback(text, pixelHeight, scale);
            }
            int w = extent.Cx + 2;
            int h = extent.Cy + 2;

            BITMAPINFOHEADER header = new()
            {
                BiSize = (uint)sizeof(BITMAPINFOHEADER),
                BiWidth = w,
                BiHeight = -h,
                BiPlanes = 1,
                BiBitCount = 32
            };
            void* bits;
            nint dib = CreateDIBSection(dc, &header, DIB_RGB_COLORS, &bits, 0, 0);
            if (dib == 0 || bits is null)
            {
                return RasterizeFallback(text, pixelHeight, scale);
            }
            nint oldBmp = SelectObject(dc, dib);
            try
            {
                new Span<byte>(bits, w * h * 4).Clear();
                _ = SetBkMode(dc, 1); // TRANSPARENT
                _ = SetTextColor(dc, 0x00FFFFFF); // White
                RECT rc = new() { Left = 1, Top = 1, Right = w, Bottom = h };
                _ = DrawTextW(dc, text, text.Length, &rc, 0x00000800 | 0x00000020); // DT_NOPREFIX | DT_SINGLELINE

                byte[] alpha = new byte[w * h];
                byte* src = (byte*)bits;
                for (int i = 0; i < w * h; i++)
                {
                    int o = i * 4;
                    // 取 R/G/B 均值作抗锯齿覆盖度
                    alpha[i] = (byte)((src[o] + src[o + 1] + src[o + 2]) / 3);
                }
                return new CachedMask(w, h, alpha, extent.Cx / scale);
            }
            finally
            {
                _ = SelectObject(dc, oldBmp);
                _ = DeleteObject(dib);
            }
        }
        finally
        {
            _ = SelectObject(dc, oldFont);
        }
    }

    private static CachedMask RasterizeFallback(string text, int pixelHeight, float scale)
    {
        float cellH = MathF.Max(7f, pixelHeight);
        float cellW = MathF.Max(4f, cellH * 0.58f);
        int totalW = Math.Max(1, (int)MathF.Ceiling(text.Length * cellW));
        int totalH = Math.Max(1, (int)MathF.Ceiling(cellH));
        byte[] alpha = new byte[totalW * totalH];

        // 简易 5×7 块状占位字形（仅非 Windows 预览回退使用）
        float pxPerCol = cellW / 6f;
        float pxPerRow = cellH / 8f;
        for (int idx = 0; idx < text.Length; idx++)
        {
            char ch = text[idx];
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }
            ReadOnlySpan<byte> rows = BitmapFont5x7.GetGlyph(ch);
            float baseX = idx * cellW;
            for (int r = 0; r < 7; r++)
            {
                byte bits = rows[r];
                if (bits == 0)
                {
                    continue;
                }
                int y0 = Math.Clamp((int)MathF.Floor(r * pxPerRow), 0, totalH);
                int y1 = Math.Clamp((int)MathF.Ceiling((r + 1) * pxPerRow), y0 + 1, totalH);
                for (int c = 0; c < 5; c++)
                {
                    if ((bits & (1 << (4 - c))) == 0)
                    {
                        continue;
                    }
                    int x0 = Math.Clamp((int)MathF.Floor(baseX + (c * pxPerCol)), 0, totalW);
                    int x1 = Math.Clamp((int)MathF.Ceiling(baseX + ((c + 1) * pxPerCol)), x0 + 1, totalW);
                    for (int py = y0; py < y1; py++)
                    {
                        int rowOffset = py * totalW;
                        for (int px = x0; px < x1; px++)
                        {
                            alpha[rowOffset + px] = 255;
                        }
                    }
                }
            }
        }
        return new CachedMask(totalW, totalH, alpha, totalW / scale);
    }

    private static float EstimateWidth(string text, float size, bool mono)
    {
        float sum = 0f;
        foreach (char c in text)
        {
            if (c >= 0x2E80)
            {
                sum += size;
            }
            else
            {
                sum += size * (mono ? 0.6f : 0.54f);
            }
        }
        return sum;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _masks.Clear();
        if (OperatingSystem.IsWindows())
        {
            foreach (nint font in _hfonts.Values)
            {
                if (font != 0)
                {
                    _ = DeleteObject(font);
                }
            }
            _hfonts.Clear();
            if (_scratchDc != 0)
            {
                _ = DeleteDC(_scratchDc);
                _scratchDc = 0;
            }
        }
    }

    private static class BitmapFont5x7
    {
        private static readonly byte[] FallbackBox = [0x1F, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1F];
        private static readonly byte[] SpaceGlyph = [0, 0, 0, 0, 0, 0, 0];
        private static readonly byte[] BlockCursor = [0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C];
        private static readonly byte[] CheckMark = [0x01, 0x02, 0x04, 0x14, 0x08, 0x00, 0x00];
        private static readonly byte[] DotSpinner = [0x06, 0x09, 0x09, 0x06, 0x00, 0x00, 0x00];

        public static ReadOnlySpan<byte> GetGlyph(char ch) => ch switch
        {
            ' ' => SpaceGlyph,
            '▌' => BlockCursor,
            '✓' => CheckMark,
            >= '\u2800' and <= '\u28FF' => DotSpinner,
            '>' => [0x10, 0x08, 0x04, 0x02, 0x04, 0x08, 0x10],
            '_' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F],
            '.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x06],
            '[' => [0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E],
            ']' => [0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E],
            '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
            '/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
            '@' => [0x0E, 0x11, 0x17, 0x15, 0x17, 0x10, 0x0E],
            '$' => [0x04, 0x0F, 0x14, 0x0E, 0x05, 0x1E, 0x04],
            '~' => [0x00, 0x00, 0x08, 0x15, 0x02, 0x00, 0x00],
            '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
            '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
            '2' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
            '3' => [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E],
            '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
            '5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
            '6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
            '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
            '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
            '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
            'A' or 'a' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            'B' or 'b' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
            'C' or 'c' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
            'D' or 'd' => [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
            'E' or 'e' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
            'F' or 'f' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
            'G' or 'g' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
            'H' or 'h' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            'I' or 'i' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
            'J' or 'j' => [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C],
            'K' or 'k' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
            'L' or 'l' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
            'M' or 'm' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
            'N' or 'n' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
            'O' or 'o' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            'P' or 'p' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
            'Q' or 'q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
            'R' or 'r' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
            'S' or 's' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
            'T' or 't' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
            'U' or 'u' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            'V' or 'v' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
            'W' or 'w' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
            'X' or 'x' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
            'Y' or 'y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
            'Z' or 'z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
            _ => FallbackBox
        };
    }
}
