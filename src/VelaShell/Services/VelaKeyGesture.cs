using System.Text;
using VelaShell.Terminal.Emulation;
using WowUI.Core;

namespace VelaShell.Services;

/// <summary>
/// 平台无关的快捷键手势值类型：以 <see cref="TerminalKey" /> + <see cref="WowUI.Core.KeyModifiers" />
/// 取代 Avalonia 的 <c>KeyGesture</c>，兼容全部既有配置序列化写法（如 <c>Ctrl+OemComma</c>、<c>Ctrl+Alt+D1</c>）。
/// </summary>
public sealed class VelaKeyGesture(TerminalKey key, WowUI.Core.KeyModifiers keyModifiers = WowUI.Core.KeyModifiers.None) : IEquatable<VelaKeyGesture>
{
    /// <summary>主键。</summary>
    public TerminalKey Key { get; } = key;

    /// <summary>修饰键掩码。</summary>
    public WowUI.Core.KeyModifiers KeyModifiers { get; } = keyModifiers;

    /// <summary>是否与给定的键码和修饰键匹配。</summary>
    public bool Matches(TerminalKey key, WowUI.Core.KeyModifiers modifiers) => Key == key && KeyModifiers == modifiers;

    /// <summary>是否与给定的 WowUI 路由键盘事件匹配。</summary>
    public bool Matches(RoutedEvent keyEvent)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        return TerminalKeyExtensions.FromKeyCode(keyEvent.KeyCode) == Key && keyEvent.Modifiers == KeyModifiers;
    }

    /// <summary>解析快捷键字符串；格式不合法时抛出 <see cref="FormatException" />。</summary>
    public static VelaKeyGesture Parse(string text)
    {
        if (!TryParse(text, out VelaKeyGesture? gesture) || gesture is null)
        {
            throw new FormatException($"Invalid key gesture: '{text}'.");
        }
        return gesture;
    }

    /// <summary>尝试解析快捷键字符串（支持 Ctrl/Control/Shift/Alt/Meta/Cmd/Win + 任意 <see cref="TerminalKey" /> 名称或符号）。</summary>
    public static bool TryParse(string? text, out VelaKeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        WowUI.Core.KeyModifiers modifiers = WowUI.Core.KeyModifiers.None;
        TerminalKey key = TerminalKey.None;
        string[] parts = text.Split('+', StringSplitOptions.TrimEntries);
        foreach (string raw in parts)
        {
            if (raw.Length == 0)
            {
                return false;
            }
            if (raw.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= WowUI.Core.KeyModifiers.Control;
            }
            else if (raw.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= WowUI.Core.KeyModifiers.Shift;
            }
            else if (raw.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= WowUI.Core.KeyModifiers.Alt;
            }
            else if (raw.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Cmd", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Command", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Win", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Super", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= WowUI.Core.KeyModifiers.Meta;
            }
            else
            {
                if (key != TerminalKey.None || !TryParseKey(raw, out key))
                {
                    return false;
                }
            }
        }
        if (key == TerminalKey.None)
        {
            return false;
        }
        gesture = new VelaKeyGesture(key, modifiers);
        return true;
    }

    private static bool TryParseKey(string token, out TerminalKey key)
    {
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z')
            {
                key = (TerminalKey)((ushort)TerminalKey.A + (c - 'A'));
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                key = (TerminalKey)((ushort)TerminalKey.D0 + (c - '0'));
                return true;
            }
            switch (c)
            {
                case ',': key = TerminalKey.OemComma; return true;
                case '.': key = TerminalKey.OemPeriod; return true;
                case '-': key = TerminalKey.OemMinus; return true;
                case '=':
                case '+': key = TerminalKey.OemPlus; return true;
                case '/': key = TerminalKey.OemQuestion; return true;
                case '`':
                case '~': key = TerminalKey.OemTilde; return true;
                case '[': key = TerminalKey.OemOpenBrackets; return true;
                case ']': key = TerminalKey.OemCloseBrackets; return true;
                case '\\': key = TerminalKey.OemPipe; return true;
                case ';': key = TerminalKey.OemSemicolon; return true;
                case '\'': key = TerminalKey.OemQuotes; return true;
            }
        }
        if (token.Equals("Esc", StringComparison.OrdinalIgnoreCase))
        {
            key = TerminalKey.Escape;
            return true;
        }
        if (token.Equals("Del", StringComparison.OrdinalIgnoreCase))
        {
            key = TerminalKey.Delete;
            return true;
        }
        if (token.Equals("Ins", StringComparison.OrdinalIgnoreCase))
        {
            key = TerminalKey.Insert;
            return true;
        }
        if (token.Equals("PgUp", StringComparison.OrdinalIgnoreCase))
        {
            key = TerminalKey.PageUp;
            return true;
        }
        if (token.Equals("PgDn", StringComparison.OrdinalIgnoreCase))
        {
            key = TerminalKey.PageDown;
            return true;
        }
        return Enum.TryParse(token, ignoreCase: true, out key) && key != TerminalKey.None;
    }

    /// <inheritdoc />
    public bool Equals(VelaKeyGesture? other) =>
        other is not null && Key == other.Key && KeyModifiers == other.KeyModifiers;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is VelaKeyGesture other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Key, KeyModifiers);

    /// <inheritdoc />
    public override string ToString()
    {
        var sb = new StringBuilder(24);
        if ((KeyModifiers & WowUI.Core.KeyModifiers.Control) != 0) sb.Append("Ctrl+");
        if ((KeyModifiers & WowUI.Core.KeyModifiers.Alt) != 0) sb.Append("Alt+");
        if ((KeyModifiers & WowUI.Core.KeyModifiers.Shift) != 0) sb.Append("Shift+");
        if ((KeyModifiers & WowUI.Core.KeyModifiers.Meta) != 0) sb.Append("Meta+");
        sb.Append(Key.ToString());
        return sb.ToString();
    }
}
