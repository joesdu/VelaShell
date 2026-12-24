using VelaShell.Controls.Controls;
using VelaShell.Themes;
using WowUI.Style;

namespace VelaShell.Converters;

/// <summary>把 <c>#RGB</c> / <c>#RRGGBB</c> / <c>#AARRGGBB</c> 十六进制颜色字符串转换为 <see cref="ColorRgba" />。</summary>
public static class StringToBrushConverter
{
    /// <summary>尝试解析十六进制颜色字符串。</summary>
    public static bool TryToColor(string? hex, out ColorRgba color) =>
        ColorHex.TryParseHex(hex, out color);

    /// <summary>解析十六进制颜色字符串，解析失败时返回完全透明色。</summary>
    public static ColorRgba ToColor(string? hex) =>
        ColorHex.TryParseHex(hex, out ColorRgba color) ? color : VelaShellDesignTokens.Transparent;

    /// <summary><see cref="ToColor" /> 的兼容别名。</summary>
    public static ColorRgba Convert(string? hex) => ToColor(hex);
}
