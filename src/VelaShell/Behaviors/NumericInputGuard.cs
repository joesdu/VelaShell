using System.Globalization;
using VelaShell.Core.Resources;
using WowUI.Core;

namespace VelaShell.Behaviors;

/// <summary>
/// 数字输入框的校验、输入过滤与空值兜底辅助：
/// 生成本地化范围提示文案、过滤非法字符，并在失焦为空时恢复为夹紧后的上一个有效值。
/// </summary>
public static class NumericInputGuard
{
    /// <summary>
    /// 生成当前数字框的本地化校验提示文案：上下界均有界时报出区间，否则提示“请输入数字”。
    /// </summary>
    public static string Hint(decimal minimum, decimal maximum, string? formatString = null) =>
        minimum > decimal.MinValue && maximum < decimal.MaxValue
            ? Strings.Format("Validation_NumberRange", FormatNumber(minimum, formatString), FormatNumber(maximum, formatString))
            : Strings.Get("Validation_NumberRequired");

    /// <summary>把数值夹紧到 <c>[minimum, maximum]</c>（当区间有效时）。</summary>
    public static decimal Clamp(decimal value, decimal minimum, decimal maximum) =>
        minimum <= maximum ? Math.Clamp(value, minimum, maximum) : value;

    /// <summary>判断增量文本输入是否仅包含合法数字字符。</summary>
    public static bool IsAllowedTextInput(string? text, bool allowDecimal = true, bool allowNegative = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }
        foreach (char c in text)
        {
            if (char.IsAsciiDigit(c))
            {
                continue;
            }
            if (allowDecimal && (c == '.' || c == ','))
            {
                continue;
            }
            if (allowNegative && c == '-')
            {
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>尝试解析十进制数字，同时兼容当前区域与不变区域小数点。</summary>
    public static bool TryParseDecimal(string? text, out decimal value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = 0m;
            return false;
        }
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        return decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.CurrentCulture, out value)
               || decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// 挂接到指定的 WowUI 输入节点：拦截非法数字输入，并在失焦时将空值或非法文本恢复为上一个有效值。
    /// </summary>
    public static IDisposable Attach(
        NodeArena arena,
        NodeId inputNode,
        decimal minimum,
        decimal maximum,
        Func<decimal?> getValue,
        Action<decimal> setValue,
        bool allowDecimal = true,
        bool allowNegative = false,
        string? formatString = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(getValue);
        ArgumentNullException.ThrowIfNull(setValue);
        if (inputNode.IsNone || !arena.IsAlive(inputNode))
        {
            return new ActionDisposable(static () => { });
        }

        decimal lastValid = Clamp(getValue() ?? 0m, minimum, maximum);

        void OnTextInput(RoutedEvent evt)
        {
            if (evt.IsIncrementalTextInput && !IsAllowedTextInput(evt.Text, allowDecimal, allowNegative))
            {
                evt.PreventDefault();
                evt.StopPropagation();
                return;
            }
            if (!evt.IsIncrementalTextInput && TryParseDecimal(evt.Text, out decimal parsed))
            {
                lastValid = Clamp(parsed, minimum, maximum);
            }
        }

        void OnKeyDown(RoutedEvent evt)
        {
            if (getValue() is { } current)
            {
                lastValid = Clamp(current, minimum, maximum);
            }
        }

        void OnBlur(RoutedEvent _)
        {
            decimal? current = getValue();
            if (current is { } valid)
            {
                decimal clamped = Clamp(valid, minimum, maximum);
                lastValid = clamped;
                if (clamped != valid)
                {
                    setValue(clamped);
                }
                return;
            }

            string? raw = arena.IsAlive(inputNode) ? arena.GetText(inputNode) : null;
            if (TryParseDecimal(raw, out decimal parsed))
            {
                decimal clamped = Clamp(parsed, minimum, maximum);
                lastValid = clamped;
                setValue(clamped);
                return;
            }

            decimal fallback = Clamp(lastValid, minimum, maximum);
            setValue(fallback);
            if (arena.IsAlive(inputNode))
            {
                arena.SetText(inputNode, FormatNumber(fallback, formatString));
            }
        }

        arena.AddEventListener(inputNode, EventKind.TextInput, OnTextInput, useCapture: true);
        arena.AddEventListener(inputNode, EventKind.KeyDown, OnKeyDown);
        arena.AddEventListener(inputNode, EventKind.Blur, OnBlur);

        return new ActionDisposable(() =>
        {
            if (!arena.IsAlive(inputNode))
            {
                return;
            }
            arena.RemoveEventListener(inputNode, EventKind.TextInput, OnTextInput, useCapture: true);
            arena.RemoveEventListener(inputNode, EventKind.KeyDown, OnKeyDown);
            arena.RemoveEventListener(inputNode, EventKind.Blur, OnBlur);
        });
    }

    private static string FormatNumber(decimal value, string? formatString)
    {
        if (string.IsNullOrEmpty(formatString))
        {
            return value.ToString(CultureInfo.CurrentCulture);
        }
        try
        {
            return value.ToString(formatString, CultureInfo.CurrentCulture);
        }
        catch (FormatException)
        {
            return value.ToString(CultureInfo.CurrentCulture);
        }
    }
}
