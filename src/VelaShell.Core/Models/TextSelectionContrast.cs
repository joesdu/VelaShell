namespace VelaShell.Core.Models;

/// <summary>文本选区的颜色计算。颜色使用不依赖 UI 框架的 AARRGGBB 整数。</summary>
public static class TextSelectionContrast
{
    /// <summary>彩色文本在实际选区底上的最低对比度。</summary>
    public const double MinimumContrast = 4.5;
    /// <summary>普通输入框选区的目标对比度。</summary>
    public const double PlainTextContrast = 7.0;

    private const uint Black = 0xff000000;
    private const uint White = 0xffffffff;
    private static readonly double[] LinearChannels = Enumerable.Range(0, 256).Select(static channel =>
    {
        double value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }).ToArray();

    /// <summary>将透明前景合成到不透明背景上。</summary>
    public static uint Composite(uint foreground, uint background)
    {
        double alpha = (foreground >> 24) / 255.0;
        return Mix(background | Black, foreground | Black, alpha);
    }

    /// <summary>相对亮度，输入颜色按不透明 RGB 解释。</summary>
    public static double Luminance(uint color) =>
        0.2126 * LinearChannels[(color >> 16) & 255]
        + 0.7152 * LinearChannels[(color >> 8) & 255]
        + 0.0722 * LinearChannels[color & 255];

    /// <summary>透明前景先与背景合成，再计算 WCAG 文本对比度。</summary>
    public static double Ratio(uint foreground, uint background)
    {
        double first = Luminance(Composite(foreground, background));
        double second = Luminance(background);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    /// <summary>派生不透明选区底与正文前景，保留主题色相并达到普通文本目标。</summary>
    public static (uint Background, uint Foreground) PlainPair(uint accent, uint text)
    {
        text |= Black;
        uint background = accent | Black;
        if (Math.Max(Ratio(text, Black), Ratio(text, White)) < PlainTextContrast)
            text = Ratio(White, background) >= Ratio(Black, background) ? White : Black;
        if (Ratio(text, background) < PlainTextContrast)
        {
            uint target = Ratio(text, White) >= PlainTextContrast ? White : Black;
            background = MoveUntil(background, target, value => Ratio(text, value) >= PlainTextContrast);
        }
        return (background, text);
    }

    /// <summary>保留可读原色；低对比时向黑或白最小幅度混合，尽量保留色相。</summary>
    public static uint ReadableForeground(uint foreground, uint background)
    {
        if (Ratio(foreground, background) >= MinimumContrast) return foreground;
        foreground = Composite(foreground, background);
        bool whiteReaches = Ratio(White, background) >= MinimumContrast;
        bool blackReaches = Ratio(Black, background) >= MinimumContrast;
        bool up = Luminance(foreground) >= Luminance(background) ? whiteReaches || !blackReaches : !blackReaches;
        return MoveUntil(foreground, up ? White : Black, value => Ratio(value, background) >= MinimumContrast);
    }

    private static uint MoveUntil(uint color, uint target, Func<uint, bool> sufficient)
    {
        double low = 0, high = 1;
        for (int iteration = 0; iteration < 16; iteration++)
        {
            double middle = (low + high) / 2;
            if (sufficient(Mix(color, target, middle))) high = middle;
            else low = middle;
        }
        return Mix(color, target, high);
    }

    private static uint Mix(uint from, uint to, double ratio)
    {
        static uint Channel(uint first, uint second, int shift, double amount) =>
            (uint)Math.Clamp(Math.Round(((first >> shift) & 255) * (1 - amount) + ((second >> shift) & 255) * amount), 0, 255);
        return Black | Channel(from, to, 16, ratio) << 16 | Channel(from, to, 8, ratio) << 8 | Channel(from, to, 0, ratio);
    }
}
