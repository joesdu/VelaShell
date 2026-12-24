using System.Globalization;
using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 十六进制色值、<see cref="ColorRgba" /> 与 HSV 色彩空间之间的无反射纯数学转换。
/// </summary>
/// <remarks>
/// 宿主里各处色值的口径略有不同:终端四色只认 <c>#RRGGBB</c>,强调色还认 <c>#RGB</c>,
/// 主题调色板半透明底色用 <c>#AARRGGBB</c>。取色器**写出去**一律是 <c>#RRGGBB</c>(大写);
/// **读进来**支持 <c>#RGB</c> / <c>#RRGGBB</c> / <c>#AARRGGBB</c>(拒绝颜色名如 <c>red</c>)。
/// </remarks>
public static class ColorHex
{
    /// <summary>
    /// 解析 <c>#RGB</c> / <c>#RRGGBB</c> / <c>#AARRGGBB</c>(井号可省,首尾空白忽略,不认颜色名)。
    /// </summary>
    /// <param name="text">色值文本。</param>
    /// <param name="color">解析出的颜色;失败时为 default。</param>
    /// <returns>是否解析成功。</returns>
    public static bool TryParseHex(string? text, out ColorRgba color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        ReadOnlySpan<char> digits = text.AsSpan().Trim();
        if (digits.StartsWith("#"))
        {
            digits = digits[1..];
        }
        if (digits.Length is not (3 or 6 or 8))
        {
            return false;
        }
        for (int i = 0; i < digits.Length; i++)
        {
            if (!char.IsAsciiHexDigit(digits[i]))
            {
                return false;
            }
        }

        if (digits.Length == 3)
        {
            int r = HexNibble(digits[0]);
            int g = HexNibble(digits[1]);
            int b = HexNibble(digits[2]);
            color = new ColorRgba(
                (byte)((r << 4) | r),
                (byte)((g << 4) | g),
                (byte)((b << 4) | b),
                255);
            return true;
        }

        if (digits.Length == 6)
        {
            color = new ColorRgba(
                HexByte(digits[0], digits[1]),
                HexByte(digits[2], digits[3]),
                HexByte(digits[4], digits[5]),
                255);
            return true;
        }

        // 8 位按 #AARRGGBB 解析(与 UiThemePalette / 宿主历史配置口径一致)。
        color = new ColorRgba(
            HexByte(digits[2], digits[3]),
            HexByte(digits[4], digits[5]),
            HexByte(digits[6], digits[7]),
            HexByte(digits[0], digits[1]));
        return true;
    }

    /// <summary><see cref="TryParseHex" /> 的兼容别名。</summary>
    public static bool TryParse(string? text, out ColorRgba color) => TryParseHex(text, out color);

    /// <summary>格式化为大写 <c>#RRGGBB</c>(丢弃 Alpha,用于取色器与终端配色写回)。</summary>
    /// <param name="color">颜色。</param>
    /// <returns>六位十六进制色值。</returns>
    public static string ToHex(ColorRgba color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    /// <summary><see cref="ToHex" /> 的兼容别名。</summary>
    public static string Format(ColorRgba color) => ToHex(color);

    /// <summary>格式化为 <c>#RRGGBB</c>(不透明)或 <c>#AARRGGBB</c>(半透明)。</summary>
    public static string ToArgbHex(ColorRgba color) =>
        color.A == 255
            ? ToHex(color)
            : string.Create(CultureInfo.InvariantCulture, $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}");

    /// <summary>格式化为 CSS 口径的 <c>#RRGGBB</c>(不透明)或 <c>#RRGGBBAA</c>(半透明)。</summary>
    public static string ToCssHex(ColorRgba color) =>
        color.A == 255
            ? ToHex(color)
            : string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}{color.A:X2}");

    /// <summary>
    /// HSV 转 RGB(<paramref name="hue" /> 0–360 度,<paramref name="saturation" /> 与 <paramref name="value" /> 0–1)。
    /// </summary>
    public static ColorRgba HsvToRgb(double hue, double saturation, double value, byte alpha = 255)
    {
        double h = double.IsFinite(hue) ? hue % 360.0 : 0.0;
        if (h < 0.0)
        {
            h += 360.0;
        }
        double s = double.IsFinite(saturation) ? Math.Clamp(saturation, 0.0, 1.0) : 0.0;
        double v = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

        double c = v * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = v - c;

        (double r1, double g1, double b1) = h switch
        {
            < 60.0 => (c, x, 0.0),
            < 120.0 => (x, c, 0.0),
            < 180.0 => (0.0, c, x),
            < 240.0 => (0.0, x, c),
            < 300.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return new ColorRgba(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0, MidpointRounding.AwayFromZero), 0.0, 255.0),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0, MidpointRounding.AwayFromZero), 0.0, 255.0),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0, MidpointRounding.AwayFromZero), 0.0, 255.0),
            alpha);
    }

    /// <summary>RGB 转 HSV(返回色相 0–360、饱和度 0–1、明度 0–1)。</summary>
    public static (double Hue, double Saturation, double Value) RgbToHsv(ColorRgba color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        double hue;
        if (delta <= 0.0)
        {
            hue = 0.0;
        }
        else if (max == r)
        {
            hue = 60.0 * (((g - b) / delta) + (g < b ? 6.0 : 0.0));
        }
        else if (max == g)
        {
            hue = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            hue = 60.0 * (((r - g) / delta) + 4.0);
        }

        double saturation = max <= 0.0 ? 0.0 : delta / max;
        return (hue, saturation, max);
    }

    private static int HexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => c - 'A' + 10,
    };

    private static byte HexByte(char hi, char lo) => (byte)((HexNibble(hi) << 4) | HexNibble(lo));
}
