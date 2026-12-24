using WowUI.Style;

namespace VelaShell.Splash.Designs;

/// <summary>
/// 船帆座:背景是缓慢闪烁的星点,启动每推进一段就点亮一颗主星、连上一段星线,
/// 主窗口出来时星座刚好连成闭环。
/// </summary>
internal sealed class ConstellationSplash : SplashDesign
{
    private static readonly (float X, float Y, string Name, float Dx, float Dy)[] Stars =
    [
        (318, 214, "γ Vel", -40, 8),
        (388, 284, "δ Vel", -42, 4),
        (494, 278, "κ Vel", 10, 8),
        (556, 206, "φ Vel", -12, 12),
        (530, 118, "μ Vel", 10, -4),
        (436, 58, "λ Vel", 10, -12),
        (372, 112, "ψ Vel", -44, -6)
    ];

    private readonly (float X, float Y, float Size, double Period, double Phase)[] _dust;

    public ConstellationSplash(SplashPalette palette, SplashStrings strings, SplashResources resources)
        : base(palette, strings, resources)
    {
        int seed = 7;
        double Next()
        {
            seed = ((seed * 9301) + 49297) % 233280;
            return seed / 233280.0;
        }
        _dust = new (float, float, float, double, double)[52];
        for (int i = 0; i < _dust.Length; i++)
        {
            float x = (float)Math.Round((Next() * 590) + 4);
            float y = (float)Math.Round((Next() * 330) + 4);
            float size = Next() > 0.82 ? 2 : 1;
            double period = (2.4 + (Next() * 3)) * 1000;
            double phase = Next() * 4000;
            _dust[i] = (x, y, size, period, phase);
        }
    }

    /// <inheritdoc />
    public override ColorRgba BorderColor => Palette.BorderPrimary;

    /// <inheritdoc />
    public override void Render(SplashCanvas canvas, SplashFrame frame)
    {
        double t = frame.ElapsedMs;
        FillRect(canvas, 0, 0, SplashRenderer.Width, SplashRenderer.Height, Palette.Page);

        foreach ((float x, float y, float size, double period, double phase) in _dust)
        {
            double wave = 0.5 - (0.5 * Math.Cos(2 * Math.PI * ((t + phase) % period) / period));
            canvas.FillCircle(x + (size * 0.5f), y + (size * 0.5f), size * 0.5f, WithOpacity(Palette.TextTertiary, 0.12 + (0.63 * wave)));
        }

        int n = Stars.Length;
        double progress = frame.IsDone ? 1 : frame.Progress;

        ColorRgba lineColor = WithOpacity(Palette.Accent, 0.55);
        for (int k = 0; k < n; k++)
        {
            double part = Math.Clamp((progress - ((double)k / n)) * n, 0, 1);
            if (part <= 0)
            {
                continue;
            }
            (float fromX, float fromY, _, _, _) = Stars[k];
            (float toX, float toY, _, _, _) = Stars[(k + 1) % n];
            canvas.DrawLine(
                fromX,
                fromY,
                (float)(fromX + ((toX - fromX) * part)),
                (float)(fromY + ((toY - fromY) * part)),
                1.5f,
                lineColor);
        }

        for (int k = 0; k < n; k++)
        {
            (float x, float y, string name, float dx, float dy) = Stars[k];
            double lit = frame.IsDone ? 1 : Math.Clamp(((progress - ((double)k / n)) * n * 4) + (k == 0 ? 1 : 0), 0, 1);
            if (lit > 0)
            {
                canvas.FillGlowCircle(x, y, 3.5f, 5f, WithOpacity(Palette.Accent, 0.55 * lit));
                canvas.FillCircle(x, y, 7.5f, WithOpacity(Palette.Accent, (frame.IsDone ? 0.3 : 0.18) * lit));
            }
            canvas.FillCircle(x, y, (float)(2 + (1.5 * lit)), Mix(Palette.TextMuted, Palette.Accent, lit));
            if (lit > 0)
            {
                Resources.Mono.Draw(
                    canvas,
                    name,
                    x + dx,
                    y + dy,
                    10,
                    WithOpacity(Palette.TextTertiary, 0.9 * lit),
                    lineHeight: 13);
            }
        }

        DrawImage(canvas, Resources.Logo, SplashRect.Create(36, 40, 40, 40));
        Resources.UiSemibold.Draw(canvas, "VelaShell", 88, 40, 28, Palette.TextPrimary, lineHeight: 40);
        Resources.Mono.Draw(canvas, Text.Version + " · Vela " + Text.ConstellationName, 36, 90, 11, Palette.TextTertiary, lineHeight: 16);

        Resources.Ui.Draw(canvas, Text.Status(frame), 36, 268, 13, frame.IsDone ? Palette.Accent : Palette.TextSecondary, lineHeight: 18);
        int step = frame.IsDone ? SplashFrame.StageCount : Math.Max(1, frame.Current + 1);
        Resources.Mono.Draw(canvas, $"{step} / {SplashFrame.StageCount}", 36, 291, 11, Palette.TextTertiary, lineHeight: 16);
    }
}
