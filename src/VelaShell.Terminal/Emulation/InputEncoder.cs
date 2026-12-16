using System.Text;
using Avalonia.Input;

namespace VelaShell.Terminal.Emulation;

/// <summary>
/// 把 Avalonia 的按键事件翻译成宿主所期望的字节序列,遵循应用光标键模式、VT52 模式
/// 以及 xterm 的修饰键编码。文本(可打印)输入按会话字符集编码。
/// </summary>
/// <remarks>
/// 按键与鼠标上报一律走 ASCII:它们是协议序列,不是文本,任何字符集里 0x00-0x7F
/// 都是同一组字节(GBK / Big5 / Shift_JIS / EUC-KR / Latin-1 全部实测逐字节相同),
/// 因此只有<b>文本</b>那一路需要知道会话字符集。
/// </remarks>
public static class InputEncoder
{
    private static readonly byte[] Empty = [];

    /// <summary>
    /// 把普通文本(来自 IME / TextInput / 粘贴)按会话字符集编码。
    /// </summary>
    /// <remarks>
    /// 必须与解码对端输出用的是同一套字符集:远端的行编辑(readline / zle)是按
    /// <c>LANG</c> 的字符集数「字符」的,送进去的字节一旦不是那套编码,坏掉的不只是显示 ——
    /// 退格会删半个字、光标左右移动错位、Tab 补全按错误的字符边界切。
    /// <para>
    /// 字符集表示不了的字符(emoji 进 GBK、简体字进 Big5)由编码器兜底成 <c>?</c>(0x3F),
    /// 与 PuTTY 等同;这是字符集本身的限制,不是这里能修的。
    /// </para>
    /// </remarks>
    /// <param name="text">要发送的文本。</param>
    /// <param name="encoding">会话字符集;null = UTF-8。</param>
    /// <returns>编码后的字节,文本为空时返回空数组。</returns>
    public static byte[] EncodeText(string text, Encoding? encoding = null) =>
        string.IsNullOrEmpty(text) ? Empty : (encoding ?? Encoding.UTF8).GetBytes(text);

    /// <summary>
    /// 编码一次非文本按键。当该按键不产生直接序列时返回 null
    /// (此时控件应改由 TextInput 事件获取字符)。
    /// </summary>
    /// <param name="key">按下的键。</param>
    /// <param name="mods">修饰键。</param>
    /// <param name="modes">终端模式。</param>
    /// <param name="type">终端类型。</param>
    /// <param name="text">平台随这次按下附带的文本;默认值 = 没有(按 <see cref="Key" /> 兜底)。</param>
    /// <param name="altSendsEscape">
    /// Alt 是否作 Meta 键(字符键前加 ESC)。只有 macOS 的 Option 可能为 false:那里 Option 用来打 ∫ ƒ « 这类字符,
    /// 由用户在设置里选,见 <see cref="Input.MacOptionKey" />。
    /// </param>
    /// <param name="encoding">会话字符集,用于 Alt+非 ASCII 字符;null = UTF-8。</param>
    public static byte[]? Encode(
        Key key,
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
            Key.Up => Cursor('A', app, vt52, mod),
            Key.Down => Cursor('B', app, vt52, mod),
            Key.Right => Cursor('C', app, vt52, mod),
            Key.Left => Cursor('D', app, vt52, mod),
            Key.Home => Cursor('H', app, vt52, mod),
            Key.End => Cursor('F', app, vt52, mod),
            Key.Insert => Tilde(2, mod, alt),
            Key.Delete => Tilde(3, mod, alt),
            Key.PageUp => Tilde(5, mod, alt),
            Key.PageDown => Tilde(6, mod, alt),
            Key.Enter => WithAlt(modes.NewLineMode ? "\r\n"u8.ToArray() : "\r"u8.ToArray(), alt),
            Key.Tab => shift ? Esc("[Z") : WithAlt([0x09], alt),
            // Ctrl+Backspace = 删除光标前一个单词(#127,与 Tabby 一致):发 ESC+DEL,
            // 即 readline 的 M-DEL(backward-kill-word)与 zsh 的 backward-kill-word 默认绑定,
            // 也与 Alt+Backspace 同序列。原先发的 0x08(^H)在 readline 里等价于退一格,
            // 与普通 Backspace 毫无区别,达不到删词效果。
            Key.Back => ctrl ? [0x1B, 0x7F] : WithAlt([0x7F], alt),
            Key.Escape => WithAlt([0x1B], alt),
            Key.F1 => Function('P', mod, alt, vt52),
            Key.F2 => Function('Q', mod, alt, vt52),
            Key.F3 => Function('R', mod, alt, vt52),
            Key.F4 => Function('S', mod, alt, vt52),
            Key.F5 => Tilde(15, mod, alt),
            Key.F6 => Tilde(17, mod, alt),
            Key.F7 => Tilde(18, mod, alt),
            Key.F8 => Tilde(19, mod, alt),
            Key.F9 => Tilde(20, mod, alt),
            Key.F10 => Tilde(21, mod, alt),
            Key.F11 => Tilde(23, mod, alt),
            Key.F12 => Tilde(24, mod, alt),
            _ when alt && altSendsEscape => AltChord(key, ctrl, shift, mods.HasFlag(KeyModifiers.Meta), text, encoding),
            _ => null
        };
    }

    /// <summary>
    /// Alt + 字符键 = Meta 组合,按 xterm 的 metaSendsEscape 约定发 ESC + 该键的字符(#917):
    /// readline / zsh / emacs 的 <c>M-b</c> <c>M-f</c> <c>M-d</c> <c>M-.</c> 全靠它。Ctrl+Alt+字母发 ESC + C0 控制字符。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不编码(返回 null,交回 TextInput 或快捷键)的几种:
    /// 布局拿 Alt / Ctrl 出字 —— Windows 上 AltGr 就报成 Ctrl+Alt(德语 AltGr+Q = @、波兰语 AltGr+A = ą),
    /// 编成 ESC 序列这些用户就打不出字了;带 Meta(Win / Cmd)的组合归快捷键;
    /// Alt+Space 归系统窗口菜单;小键盘归 Windows 的 Alt+0169 输入法。
    /// </para>
    /// <para>
    /// 字符优先取平台给的 <see cref="KeyChordText.AlternateKeyText" />(忽略 Ctrl / Alt、保留 Shift 与布局),
    /// 没有时只认与布局无关的字母、数字 —— 快捷键页判断「绑上会不会抢走终端的键」走的就是这条兜底。
    /// </para>
    /// </remarks>
    private static byte[]? AltChord(Key key, bool ctrl, bool shift, bool meta, KeyChordText text, Encoding? encoding)
    {
        if (meta || key is Key.Space || IsNumPad(key))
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
            return key is >= Key.A and <= Key.Z ? [0x1B, (byte)(key - Key.A + 1)] : null;
        }
        string? chars = text.AlternateKeyText ?? FallbackChars(key, shift);
        return IsPrintable(chars) ? WithAlt((encoding ?? Encoding.UTF8).GetBytes(chars!), true) : null;
    }

    private static string? FallbackChars(Key key, bool shift) => key switch
    {
        >= Key.A and <= Key.Z => ((char)((shift ? 'A' : 'a') + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 when !shift => ((char)('0' + (key - Key.D0))).ToString(),
        _ => null
    };

    private static bool IsNumPad(Key key) =>
        key is >= Key.NumPad0 and <= Key.Divide;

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
        // 走到这里 Alt 必然没按下(按下的话 mod >= 3,上面那条分支已经返回),所以不加 ESC 前缀。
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

    /// <summary>按住 Alt 时在前面加 ESC(xterm 的 meta 发送 ESC 约定)。</summary>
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

    /// <summary>xterm 修饰键参数:1 + shift(1) + alt(2) + ctrl(4) + meta(8)。</summary>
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

    private static byte? ControlByte(Key key, bool shift)
    {
        // 字母 A-Z -> 0x01..0x1A
        if (key is >= Key.A and <= Key.Z)
        {
            return (byte)(key - Key.A + 1);
        }
        return key switch
        {
            Key.Space => 0x00,
            Key.OemOpenBrackets => 0x1B, // Ctrl+[
            Key.OemBackslash or Key.Oem5 => 0x1C, // Ctrl+反斜杠
            Key.OemCloseBrackets => 0x1D,
            Key.D2 when shift => 0x00, // Ctrl+@
            Key.D3 => 0x1B,
            Key.D4 => 0x1C,
            Key.D5 => 0x1D,
            Key.D6 => 0x1E, // Ctrl+^
            Key.D7 => 0x1F, // Ctrl+_
            Key.OemMinus => 0x1F,
            _ => null
        };
    }
}
