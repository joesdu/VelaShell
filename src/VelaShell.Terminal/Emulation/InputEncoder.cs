using System.Text;
using WowUI.Core;

namespace VelaShell.Terminal.Emulation;

/// <summary>
/// 把按键事件翻译成宿主所期望的字节序列，遵循应用光标键模式、VT52 模式
/// 以及 xterm 的修饰键编码。文本（可打印）输入按会话字符集编码。
/// </summary>
/// <remarks>
/// 按键与鼠标上报一律走 ASCII：它们是协议序列，不是文本，任何字符集里 0x00-0x7F
/// 都是同一组字节（GBK / Big5 / Shift_JIS / EUC-KR / Latin-1 全部实测逐字节相同），
/// 因此只有<b>文本</b>那一路需要知道会话字符集。
/// </remarks>
public static class InputEncoder
{
    private static readonly byte[] Empty = [];

    /// <summary>
    /// 把普通文本（来自 IME / TextInput / 粘贴）按会话字符集编码。
    /// </summary>
    /// <param name="text">要发送的文本。</param>
    /// <param name="encoding">会话字符集；null = UTF-8。</param>
    /// <returns>编码后的字节，文本为空时返回空数组。</returns>
    public static byte[] EncodeText(string text, Encoding? encoding = null) =>
        string.IsNullOrEmpty(text) ? Empty : (encoding ?? Encoding.UTF8).GetBytes(text);

    /// <summary>
    /// 编码一次非文本按键。当该按键不产生直接序列时返回 null
    /// （此时控件应改由 TextInput 事件获取字符）。
    /// </summary>
    /// <param name="key">按下的键。</param>
    /// <param name="mods">修饰键。</param>
    /// <param name="modes">终端模式。</param>
    /// <param name="type">终端类型。</param>
    /// <param name="text">平台随这次按下附带的文本；默认值 = 没有（按 <see cref="TerminalKey" /> 兜底）。</param>
    /// <param name="altSendsEscape">
    /// Alt 是否作 Meta 键（字符键前加 ESC）。只有 macOS 的 Option 可能为 false：那里 Option 用来打 ∫ ƒ « 这类字符，
    /// 由用户在设置里选，见 <see cref="Input.MacOptionKey" />。
    /// </param>
    /// <param name="encoding">会话字符集，用于 Alt+非 ASCII 字符；null = UTF-8。</param>
    public static byte[]? Encode(
        TerminalKey key,
        KeyModifiers mods,
        TerminalModes modes,
        TerminalType type,
        KeyChordText text = default,
        bool altSendsEscape = true,
        Encoding? encoding = null)
    {
        bool ctrl = mods.HasFlag(KeyModifiers.Control);
        bool alt = mods.HasFlag(KeyModifiers.Alt);
        bool shift = mods.HasFlag(KeyModifiers.Shift);

        // 控制键 + 字母组合映射到 C0 控制字符。
        if (ctrl && !alt)
        {
            byte? c0 = ControlByte(key, shift);
            if (c0 is { } b)
            {
                return WithAlt([b], false);
            }
        }
        bool app = modes.ApplicationCursorKeys && type != TerminalType.Vt52;
        bool vt52 = type == TerminalType.Vt52;
        int mod = ModifierCode(mods);
        return key switch
        {
            TerminalKey.Up => Cursor('A', app, vt52, mod),
            TerminalKey.Down => Cursor('B', app, vt52, mod),
            TerminalKey.Right => Cursor('C', app, vt52, mod),
            TerminalKey.Left => Cursor('D', app, vt52, mod),
            TerminalKey.Home => Cursor('H', app, vt52, mod),
            TerminalKey.End => Cursor('F', app, vt52, mod),
            TerminalKey.Insert => Tilde(2, mod, alt),
            TerminalKey.Delete => Tilde(3, mod, alt),
            TerminalKey.PageUp => Tilde(5, mod, alt),
            TerminalKey.PageDown => Tilde(6, mod, alt),
            TerminalKey.Enter => WithAlt(modes.NewLineMode ? "\r\n"u8.ToArray() : "\r"u8.ToArray(), alt),
            TerminalKey.Tab => shift ? Esc("[Z") : WithAlt([0x09], alt),
            // Ctrl+Backspace = 删除光标前一个单词(#127,与 Tabby 一致):发 ESC+DEL,
            // 即 readline 的 M-DEL(backward-kill-word)与 zsh 的 backward-kill-word 默认绑定,
            // 也与 Alt+Backspace 同序列。
            TerminalKey.Back => ctrl ? [0x1B, 0x7F] : WithAlt([0x7F], alt),
            TerminalKey.Escape => WithAlt([0x1B], alt),
            TerminalKey.F1 => Function('P', mod, alt, vt52),
            TerminalKey.F2 => Function('Q', mod, alt, vt52),
            TerminalKey.F3 => Function('R', mod, alt, vt52),
            TerminalKey.F4 => Function('S', mod, alt, vt52),
            TerminalKey.F5 => Tilde(15, mod, alt),
            TerminalKey.F6 => Tilde(17, mod, alt),
            TerminalKey.F7 => Tilde(18, mod, alt),
            TerminalKey.F8 => Tilde(19, mod, alt),
            TerminalKey.F9 => Tilde(20, mod, alt),
            TerminalKey.F10 => Tilde(21, mod, alt),
            TerminalKey.F11 => Tilde(23, mod, alt),
            TerminalKey.F12 => Tilde(24, mod, alt),
            _ when alt && altSendsEscape => AltChord(key, ctrl, shift, mods.HasFlag(KeyModifiers.Meta), text, encoding),
            _ => null
        };
    }

    private static byte[]? AltChord(TerminalKey key, bool ctrl, bool shift, bool meta, KeyChordText text, Encoding? encoding)
    {
        if (meta || key is TerminalKey.Space || key.IsNumPad())
        {
            return null;
        }
        KeyModifiers consumed = text.ConsumedModifiers ?? KeyModifiers.None;
        if (consumed.HasFlag(KeyModifiers.Alt))
        {
            return null;
        }
        if (ctrl)
        {
            // KeyText 是可打印字符 = AltGr 出了字;平台不报 ConsumedModifiers 时靠这一条兜底。
            if (consumed.HasFlag(KeyModifiers.Control) || IsPrintable(text.KeyText))
            {
                return null;
            }
            return key is >= TerminalKey.A and <= TerminalKey.Z ? [0x1B, (byte)(key - TerminalKey.A + 1)] : null;
        }
        string? chars = text.AlternateKeyText ?? FallbackChars(key, shift);
        return IsPrintable(chars) ? WithAlt((encoding ?? Encoding.UTF8).GetBytes(chars!), true) : null;
    }

    private static string? FallbackChars(TerminalKey key, bool shift) => key switch
    {
        >= TerminalKey.A and <= TerminalKey.Z => ((char)((shift ? 'A' : 'a') + (key - TerminalKey.A))).ToString(),
        >= TerminalKey.D0 and <= TerminalKey.D9 when !shift => ((char)('0' + (key - TerminalKey.D0))).ToString(),
        _ => null
    };

    private static bool IsPrintable(string? s) =>
        !string.IsNullOrEmpty(s) && s.All(c => c >= 0x20 && c != 0x7F);

    private static byte[] Cursor(char final, bool app, bool vt52, int mod)
    {
        if (vt52)
        {
            return Encoding.ASCII.GetBytes($"\e{final}");
        }
        if (mod > 1)
        {
            return Encoding.ASCII.GetBytes($"\e[1;{mod}{final}");
        }
        string prefix = app ? "\eO" : "\e[";
        return Encoding.ASCII.GetBytes($"{prefix}{final}");
    }

    private static byte[] Tilde(int code, int mod, bool alt)
    {
        string seq = mod > 1 ? $"\e[{code};{mod}~" : $"\e[{code}~";
        return WithAlt(Encoding.ASCII.GetBytes(seq), alt && mod == 1);
    }

    private static byte[] Function(char final, int mod, bool alt, bool vt52)
    {
        if (vt52)
        {
            return Encoding.ASCII.GetBytes($"\e{final}");
        }
        if (mod > 1)
        {
            return Encoding.ASCII.GetBytes($"\e[1;{mod}{final}");
        }
        return WithAlt(Encoding.ASCII.GetBytes($"\eO{final}"), alt && mod == 1);
    }

    private static byte[] Esc(string tail) => Encoding.ASCII.GetBytes("\e" + tail);

    /// <summary>按住 Alt 时在前面加 ESC（xterm 的 meta 发送 ESC 约定）。</summary>
    private static byte[] WithAlt(byte[] seq, bool alt)
    {
        if (!alt)
        {
            return seq;
        }
        byte[] result = new byte[seq.Length + 1];
        result[0] = 0x1B;
        Array.Copy(seq, 0, result, 1, seq.Length);
        return result;
    }

    /// <summary>xterm 修饰键参数：1 + shift(1) + alt(2) + ctrl(4) + meta(8)。</summary>
    private static int ModifierCode(KeyModifiers mods)
    {
        int m = 0;
        if (mods.HasFlag(KeyModifiers.Shift))
        {
            m += 1;
        }
        if (mods.HasFlag(KeyModifiers.Alt))
        {
            m += 2;
        }
        if (mods.HasFlag(KeyModifiers.Control))
        {
            m += 4;
        }
        if (mods.HasFlag(KeyModifiers.Meta))
        {
            m += 8;
        }
        return m + 1;
    }

    private static byte? ControlByte(TerminalKey key, bool shift)
    {
        // 字母 A-Z -> 0x01..0x1A
        if (key is >= TerminalKey.A and <= TerminalKey.Z)
        {
            return (byte)(key - TerminalKey.A + 1);
        }
        return key switch
        {
            TerminalKey.Space => 0x00,
            TerminalKey.OemOpenBrackets => 0x1B, // Ctrl+[
            TerminalKey.OemBackslash or TerminalKey.Oem5 => 0x1C, // Ctrl+反斜杠
            TerminalKey.OemCloseBrackets => 0x1D,
            TerminalKey.D2 when shift => 0x00, // Ctrl+@
            TerminalKey.D3 => 0x1B,
            TerminalKey.D4 => 0x1C,
            TerminalKey.D5 => 0x1D,
            TerminalKey.D6 => 0x1E, // Ctrl+^
            TerminalKey.D7 => 0x1F, // Ctrl+_
            TerminalKey.OemMinus => 0x1F,
            _ => null
        };
    }
}
