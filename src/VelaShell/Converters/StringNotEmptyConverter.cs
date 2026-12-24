namespace VelaShell.Converters;

/// <summary>字符串非空（非 null 且去空白后有内容）判定辅助。</summary>
public static class StringNotEmptyConverter
{
    /// <summary>非空白字符串返回 true，否则返回 false。</summary>
    public static bool IsNotEmpty(string? value) => !string.IsNullOrWhiteSpace(value);

    /// <summary><see cref="IsNotEmpty" /> 的兼容别名。</summary>
    public static bool Convert(string? value) => IsNotEmpty(value);
}
