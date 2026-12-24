using System.Collections;

namespace VelaShell.Converters;

/// <summary>一组校验错误 → 一段可直接显示的文本（多条按行拼接）。</summary>
public static class ValidationErrorTextConverter
{
    /// <summary>把错误集合拼成多行文本；空集合返回 null。</summary>
    public static string? Format(IEnumerable? errors)
    {
        if (errors is null)
        {
            return null;
        }
        if (errors is string single)
        {
            return string.IsNullOrWhiteSpace(single) ? null : single;
        }
        string text = string.Join(
            Environment.NewLine,
            errors.Cast<object?>()
                  .Select(error => error?.ToString())
                  .Where(line => !string.IsNullOrWhiteSpace(line)));
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>把单个错误对象或错误集合格式化为可展示文本；空返回 null。</summary>
    public static string? Format(object? value) =>
        value is IEnumerable enumerable and not string
            ? Format(enumerable)
            : value?.ToString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;

    /// <summary><see cref="Format(object?)" /> 的兼容别名。</summary>
    public static string? Convert(object? value) => Format(value);
}
