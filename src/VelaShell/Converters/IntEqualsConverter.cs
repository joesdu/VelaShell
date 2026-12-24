using System.Globalization;

namespace VelaShell.Converters;

/// <summary>整型相等判定辅助（用于驱动设置页分页/选项卡可见性）。</summary>
public static class IntEqualsConverter
{
    /// <summary>当 <paramref name="value" /> 等于 <paramref name="expected" /> 时返回 true。</summary>
    public static bool Equals(int value, int expected) => value == expected;

    /// <summary>当 <paramref name="value" /> 等于解析后的字符串参数时返回 true。</summary>
    public static bool Equals(int value, string? parameter) =>
        parameter is not null
        && int.TryParse(parameter, NumberStyles.Integer, CultureInfo.InvariantCulture, out int expected)
        && value == expected;

    /// <summary><see cref="Equals(int, int)" /> 的兼容别名。</summary>
    public static bool Convert(int value, int expected) => value == expected;
}
