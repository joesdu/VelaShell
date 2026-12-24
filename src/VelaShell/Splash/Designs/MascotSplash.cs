using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Splash.Designs;

/// <summary>
/// 看板娘:抱着笔记本的 Q 版看板娘在左边,右边用她的口吻在气泡里说当前在做什么,
/// 底部五个猫爪印逐个点亮。
/// </summary>
internal sealed class MascotSplash : SplashDesign
{
    private const double PawPopMs = 260;
    private const float SideLeft = 286;
    private const float SideRight = 572;
    private const float BubbleTop = 118;
    private const float PawSize = 22;
    private const float PawTop = 288;

    private static readonly ColorRgba PureWhite = new(255, 255, 255, 255);

    private static readonly (float Cx, float Cy, float Rx, float Ry)[] PawPads =
    [
        (12f, 16.2f, 5.6f, 4.6f),
        (5.4f, 10.4f, 2.2f, 2.7f),
        (9.4f, 6.4f, 2.3f, 2.8f),
        (14.6f, 6.4f, 2.3f, 2.8f),
        (18.6f, 10.4f, 2.2f, 2.7f)
    ];

    private readonly double[] _doneAt = new double[SplashFrame.StageCount];
    private int _lastDoneCount;

    public MascotSplash(SplashPalette palette, SplashStrings strings, SplashResources resources)
        : base(palette, strings, resources)
    {
        Array.Fill(_doneAt, double.NaN);
    }

    /// <inheritdoc />
    public override ColorRgba BorderColor => Palette.BorderPrimary;

    /// <inheritdoc />
    public override void Render(SplashCanvas canvas, SplashFrame frame)
    {
        double t = frame.ElapsedMs;
        FillRect(canvas, 0, 0, SplashRenderer.Width, SplashRenderer.Height, Palette.Page);
        DrawArtPanel(canvas);

        DrawImage(canvas, Resources.Logo, SplashRect.Create(SideLeft, 34, 32, 32));
        Resources.UiSemibold.Draw(canvas, "VelaShell", SideLeft + 42, 34, 24, Palette.TextPrimary, lineHeight: 32);
        Resources.Mono.Draw(canvas, Text.Version, SideLeft + 42, 72, 11, Palette.TextTertiary, lineHeight: 16);

        string say = frame.IsDone ? Text.MascotReady : frame.Current >= 0 ? Text.MascotLines[frame.Current] : Text.MascotHello;
        DrawBubble(canvas, say);
        Resources.Ui.Draw(canvas, Text.Status(frame).TrimEnd('…'), SideLeft, 174, 12, Palette.TextTertiary, lineHeight: 18);

        DrawPaws(canvas, frame, t);
    }

    private void DrawArtPanel(SplashCanvas canvas)
    {
        var panel = SplashRect.Create(16, 16, 240, 308);
        ColorRgba tone = Palette.IsDark ? Mix(Palette.TextPrimary, PureWhite, 0.75) : Palette.Terminal;
        canvas.FillRoundRect(panel, 10, tone);
        DecodedImage? art = Resources.Mascot;
        if (art is null)
        {
            return;
        }
        canvas.Save();
        canvas.ClipRoundRect(panel, 10);
        float height = 252f * art.Height / art.Width;
        DrawImage(canvas, art, SplashRect.Create(14, panel.Bottom - height, 252, height), SplashBlendMode.Multiply);
        canvas.Restore();
    }

    private void DrawBubble(SplashCanvas canvas, string say)
    {
        float maxText = SideRight - SideLeft - 34;
        float size = 14;
        while (size > 11 && Resources.Ui.Measure(say, size) > maxText)
        {
            size -= 0.5f;
        }
        float width = Math.Min(Resources.Ui.Measure(say, size), maxText) + 32;
        var bubble = SplashRect.Create(SideLeft, BubbleTop, width, 46);
        canvas.FillRoundRect(bubble, 12, Palette.Surface);
        canvas.StrokeRoundRect(SplashRect.Inflate(bubble, -0.5f, -0.5f), 11.5f, 1f, Palette.BorderSecondary);

        // 小尾巴指向左边的看板娘
        canvas.FillTriangle(
            SideLeft + 1.5f, BubbleTop + 9.5f,
            SideLeft - 6.5f, BubbleTop + 17f,
            SideLeft + 1.5f, BubbleTop + 24.5f,
            Palette.Surface);
        canvas.DrawLine(SideLeft + 0.5f, BubbleTop + 9.5f, SideLeft - 6.5f, BubbleTop + 17f, 1f, Palette.BorderSecondary);
        canvas.DrawLine(SideLeft - 6.5f, BubbleTop + 17f, SideLeft + 0.5f, BubbleTop + 24.5f, 1f, Palette.BorderSecondary);

        Resources.Ui.Draw(canvas, say, SideLeft + 16, BubbleTop + 12, size, Palette.TextPrimary, lineHeight: 22);
    }

    private void DrawPaws(SplashCanvas canvas, SplashFrame frame, double t)
    {
        if (frame.DoneCount < _lastDoneCount)
        {
            Array.Fill(_doneAt, double.NaN);
        }
        _lastDoneCount = frame.DoneCount;

        for (int i = 0; i < frame.Stages.Length; i++)
        {
            SplashStage stage = frame.Stages[i];
            float scale = 1;
            float rotation = 0;
            ColorRgba color;
            switch (stage.State)
            {
                case SplashStageState.Done:
                    if (double.IsNaN(_doneAt[i]))
                    {
                        _doneAt[i] = t < 50 ? t - PawPopMs : t;
                    }
                    double bump = Math.Sin(Math.PI * Math.Clamp((t - _doneAt[i]) / PawPopMs, 0, 1));
                    scale = (float)(1 + (0.3 * bump));
                    rotation = (float)(-14 * bump);
                    color = Palette.Accent;
                    break;
                case SplashStageState.Running:
                    double wave = 0.5 - (0.5 * Math.Cos(2 * Math.PI * (t % 900) / 900));
                    color = WithOpacity(Palette.Accent, 0.35 + (0.65 * wave));
                    break;
                default:
                    color = Palette.BorderSecondary;
                    break;
            }
            float left = SideLeft + (i * (PawSize + 12));
            canvas.Save();
            canvas.Translate(left + (PawSize * 0.5f), PawTop + (PawSize * 0.5f));
            canvas.RotateDegrees(rotation);
            canvas.Scale(scale * PawSize / 24f);
            canvas.Translate(-12, -12);
            foreach ((float cx, float cy, float rx, float ry) in PawPads)
            {
                canvas.FillEllipse(cx, cy, rx, ry, color);
            }
            canvas.Restore();
        }
    }
}
