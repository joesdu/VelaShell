using VelaShell.Core.Models;
using VelaShell.Splash.Designs;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Splash;

/// <summary>
/// 把一套启动画面样式画到 <see cref="SplashCanvas" /> 上:裁出圆角卡片、交给设计稿画内容、最后描边。
/// </summary>
internal sealed class SplashRenderer : IDisposable
{
    /// <summary>卡片宽度(逻辑单位)。</summary>
    public const float Width = 600;

    /// <summary>卡片高度(逻辑单位)。</summary>
    public const float Height = 340;

    /// <summary>卡片圆角(DESIGN.md §4.4 的大浮层取 8)。</summary>
    public const float CornerRadius = 8;

    private readonly SplashResources _resources;
    private readonly SplashDesign _design;

    private SplashRenderer(string style, SplashPalette palette, SplashStrings strings, SplashResources resources)
    {
        _resources = resources;
        Style = style;
        Palette = palette;
        _design = style switch
        {
            SplashStyles.Terminal => new TerminalSplash(palette, strings, resources),
            SplashStyles.Constellation => new ConstellationSplash(palette, strings, resources),
            SplashStyles.Prompt => new PromptSplash(palette, strings, resources),
            SplashStyles.Mascot => new MascotSplash(palette, strings, resources),
            _ => new ClassicSplash(palette, strings, resources)
        };
    }

    /// <summary>实际使用的样式(<c>none</c> 与认不出来的值按经典样式画)。</summary>
    public string Style { get; }

    /// <summary>配色。</summary>
    public SplashPalette Palette { get; }

    /// <summary>创建一个渲染器。</summary>
    public static SplashRenderer Create(string style, SplashPalette palette, SplashStrings strings, SplashResources resources) =>
        new(SplashStyles.Normalize(style), palette, strings, resources);

    /// <summary>在 (0,0)–(600,340) 画出整张卡片。</summary>
    public void Render(SplashCanvas canvas, SplashFrame frame)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(frame);
        var card = new SplashRect(0, 0, Width, Height);
        canvas.Save();
        canvas.ClipRoundRect(card, CornerRadius);
        _design.Render(canvas, frame);
        canvas.Restore();
        canvas.StrokeRoundRect(new SplashRect(0.5f, 0.5f, Width - 1f, Height - 1f), CornerRadius - 0.5f, 1f, _design.BorderColor);
    }

    /// <summary>离屏渲染指定像素尺寸的一帧并返回 <see cref="DecodedImage" />（供设置页 <c>SplashPreview</c> 直接使用）。</summary>
    public DecodedImage RenderToImage(SplashFrame frame, int pixelWidth, int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(frame);
        int w = Math.Max(1, pixelWidth);
        int h = Math.Max(1, pixelHeight);
        var canvas = new SplashCanvas(w, h);
        canvas.Clear(default);
        canvas.Save();
        float scale = MathF.Min(w / Width, h / Height);
        canvas.Scale(scale);
        Render(canvas, frame);
        canvas.Restore();
        return canvas.ToDecodedImage();
    }

    /// <summary>卡片投影(两层窗口阴影)。</summary>
    public static void DrawShadow(SplashCanvas canvas, bool isDark)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        canvas.DrawSoftShadow(new SplashRect(0, 8, Width, Height), CornerRadius, 12f, new ColorRgba(0, 0, 0, (byte)(isDark ? 110 : 70)));
        canvas.DrawSoftShadow(new SplashRect(0, 1, Width, Height), CornerRadius, 2f, new ColorRgba(0, 0, 0, (byte)(isDark ? 60 : 40)));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _design.Dispose();
        _resources.Dispose();
    }
}

/// <summary>
/// 一套启动画面样式的画法。坐标为 600 × 340 的逻辑单位。
/// </summary>
internal abstract class SplashDesign(SplashPalette palette, SplashStrings strings, SplashResources resources) : IDisposable
{
    private readonly Dictionary<(long ContentId, int Width, int Height), DecodedImage> _scaled = [];

    protected SplashPalette Palette { get; } = palette;
    protected SplashStrings Text { get; } = strings;
    protected SplashResources Resources { get; } = resources;

    /// <summary>卡片描边色。</summary>
    public abstract ColorRgba BorderColor { get; }

    /// <summary>画一帧。</summary>
    public abstract void Render(SplashCanvas canvas, SplashFrame frame);

    /// <summary>填一个纯色矩形。</summary>
    protected static void FillRect(SplashCanvas canvas, float left, float top, float width, float height, ColorRgba color) =>
        canvas.FillRect(left, top, width, height, color);

    /// <summary>把图片画进目标矩形（按画布像素缩放预先逐级下采样并缓存）。</summary>
    protected void DrawImage(SplashCanvas canvas, DecodedImage? image, SplashRect dest, SplashBlendMode blend = SplashBlendMode.SrcOver)
    {
        if (image is null)
        {
            return;
        }
        float scale = canvas.CurrentScale;
        int width = Math.Max(1, (int)MathF.Round(dest.Width * scale));
        int height = Math.Max(1, (int)MathF.Round(dest.Height * scale));
        var key = (image.ContentId, width, height);
        if (!_scaled.TryGetValue(key, out DecodedImage? scaled))
        {
            if (_scaled.Count >= 16)
            {
                _scaled.Clear();
            }
            scaled = Downscale(image, width, height);
            _scaled[key] = scaled;
        }
        canvas.DrawImage(scaled, dest, blend);
    }

    /// <summary>按 0–1 的不透明度调一个颜色的 alpha。</summary>
    protected static ColorRgba WithOpacity(ColorRgba color, double opacity) =>
        new(color.R, color.G, color.B, (byte)Math.Clamp(Math.Round(color.A * opacity), 0, 255));

    /// <summary>两色线性插值(含 alpha)。</summary>
    protected static ColorRgba Mix(ColorRgba from, ColorRgba to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new ColorRgba(
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)),
            (byte)Math.Round(from.A + ((to.A - from.A) * t)));
    }

    /// <summary>方波闪烁(光标):周期 <paramref name="periodMs" />,前半亮后半灭。</summary>
    protected static bool BlinkOn(double elapsedMs, double periodMs = 1060) => elapsedMs % periodMs < periodMs / 2;

    /// <inheritdoc />
    public virtual void Dispose() => _scaled.Clear();

    private static DecodedImage Downscale(DecodedImage source, int targetW, int targetH)
    {
        DecodedImage current = source;
        while (current.Width / 2 >= targetW && current.Height / 2 >= targetH)
        {
            current = ResizeHalf(current);
        }
        if (current.Width == targetW && current.Height == targetH)
        {
            return current;
        }
        return ResizeBilinear(current, targetW, targetH);
    }

    private static DecodedImage ResizeHalf(DecodedImage source)
    {
        int dstW = Math.Max(1, source.Width / 2);
        int dstH = Math.Max(1, source.Height / 2);
        int srcW = source.Width;
        ReadOnlySpan<byte> src = source.Rgba8888Pixels;
        byte[] dst = new byte[dstW * dstH * 4];
        for (int y = 0; y < dstH; y++)
        {
            int sy = y * 2;
            int row0 = sy * srcW * 4;
            int row1 = Math.Min(sy + 1, source.Height - 1) * srcW * 4;
            int dRow = y * dstW * 4;
            for (int x = 0; x < dstW; x++)
            {
                int sx = x * 2;
                int x0 = sx * 4;
                int x1 = Math.Min(sx + 1, srcW - 1) * 4;
                int o = dRow + (x * 4);
                dst[o] = (byte)((src[row0 + x0] + src[row0 + x1] + src[row1 + x0] + src[row1 + x1] + 2) >> 2);
                dst[o + 1] = (byte)((src[row0 + x0 + 1] + src[row0 + x1 + 1] + src[row1 + x0 + 1] + src[row1 + x1 + 1] + 2) >> 2);
                dst[o + 2] = (byte)((src[row0 + x0 + 2] + src[row0 + x1 + 2] + src[row1 + x0 + 2] + src[row1 + x1 + 2] + 2) >> 2);
                dst[o + 3] = (byte)((src[row0 + x0 + 3] + src[row0 + x1 + 3] + src[row1 + x0 + 3] + src[row1 + x1 + 3] + 2) >> 2);
            }
        }
        return new DecodedImage(dstW, dstH, dst, source.IsPremultiplied, source.SourceFormat);
    }

    private static DecodedImage ResizeBilinear(DecodedImage source, int dstW, int dstH)
    {
        int srcW = source.Width;
        int srcH = source.Height;
        ReadOnlySpan<byte> src = source.Rgba8888Pixels;
        byte[] dst = new byte[dstW * dstH * 4];
        float scaleX = (float)srcW / dstW;
        float scaleY = (float)srcH / dstH;
        for (int y = 0; y < dstH; y++)
        {
            float sy = ((y + 0.5f) * scaleY) - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;
            for (int x = 0; x < dstW; x++)
            {
                float sx = ((x + 0.5f) * scaleX) - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float ix = 1f - fx;

                int i00 = ((y0 * srcW) + x0) * 4;
                int i10 = ((y0 * srcW) + x1) * 4;
                int i01 = ((y1 * srcW) + x0) * 4;
                int i11 = ((y1 * srcW) + x1) * 4;

                float w00 = ix * iy;
                float w10 = fx * iy;
                float w01 = ix * fy;
                float w11 = fx * fy;

                int o = ((y * dstW) + x) * 4;
                dst[o] = (byte)Math.Clamp((int)MathF.Round((src[i00] * w00) + (src[i10] * w10) + (src[i01] * w01) + (src[i11] * w11)), 0, 255);
                dst[o + 1] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 1] * w00) + (src[i10 + 1] * w10) + (src[i01 + 1] * w01) + (src[i11 + 1] * w11)), 0, 255);
                dst[o + 2] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 2] * w00) + (src[i10 + 2] * w10) + (src[i01 + 2] * w01) + (src[i11 + 2] * w11)), 0, 255);
                dst[o + 3] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 3] * w00) + (src[i10 + 3] * w10) + (src[i01 + 3] * w01) + (src[i11 + 3] * w11)), 0, 255);
            }
        }
        return new DecodedImage(dstW, dstH, dst, source.IsPremultiplied, source.SourceFormat);
    }
}
