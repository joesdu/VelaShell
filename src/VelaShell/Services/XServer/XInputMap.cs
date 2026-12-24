using VelaShell.Terminal.Emulation;
using VelaShell.XServer;
using WowUI.Platform.Abstractions;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Services.XServer;

/// <summary>WowUI 输入(<see cref="TerminalKey" /> / <see cref="WowUI.Core.KeyModifiers" />) → X11 键码、keysym 与鼠标按钮;X 光标形状 → <see cref="CursorKind" />。</summary>
internal static class XInputMap
{
    /// <summary>由原始虚拟键码映射至 X11 键码(evdev + 8)。</summary>
    public static byte Keycode(ushort keyCode) => Keycode(TerminalKeyExtensions.FromKeyCode(keyCode));

    /// <summary><see cref="TerminalKey" /> → X11 键码(evdev + 8,见 <see cref="XKeycodes" />);无对应键时为 0。</summary>
    public static byte Keycode(TerminalKey key) => key switch
    {
        TerminalKey.Escape => XKeycodes.Escape,
        TerminalKey.D1 => XKeycodes.D1,
        TerminalKey.D2 => XKeycodes.D2,
        TerminalKey.D3 => XKeycodes.D3,
        TerminalKey.D4 => XKeycodes.D4,
        TerminalKey.D5 => XKeycodes.D5,
        TerminalKey.D6 => XKeycodes.D6,
        TerminalKey.D7 => XKeycodes.D7,
        TerminalKey.D8 => XKeycodes.D8,
        TerminalKey.D9 => XKeycodes.D9,
        TerminalKey.D0 => XKeycodes.D0,
        TerminalKey.OemMinus => XKeycodes.Minus,
        TerminalKey.OemPlus => XKeycodes.Equal,
        TerminalKey.Back => XKeycodes.BackSpace,
        TerminalKey.Tab => XKeycodes.Tab,
        TerminalKey.Q => XKeycodes.Q,
        TerminalKey.W => XKeycodes.W,
        TerminalKey.E => XKeycodes.E,
        TerminalKey.R => XKeycodes.R,
        TerminalKey.T => XKeycodes.T,
        TerminalKey.Y => XKeycodes.Y,
        TerminalKey.U => XKeycodes.U,
        TerminalKey.I => XKeycodes.I,
        TerminalKey.O => XKeycodes.O,
        TerminalKey.P => XKeycodes.P,
        TerminalKey.OemOpenBrackets => XKeycodes.BracketLeft,
        TerminalKey.OemCloseBrackets => XKeycodes.BracketRight,
        TerminalKey.Enter => XKeycodes.Return,
        TerminalKey.Control or TerminalKey.LeftCtrl => XKeycodes.ControlLeft,
        TerminalKey.RightCtrl => XKeycodes.ControlRight,
        TerminalKey.A => XKeycodes.A,
        TerminalKey.S => XKeycodes.S,
        TerminalKey.D => XKeycodes.D,
        TerminalKey.F => XKeycodes.F,
        TerminalKey.G => XKeycodes.G,
        TerminalKey.H => XKeycodes.H,
        TerminalKey.J => XKeycodes.J,
        TerminalKey.K => XKeycodes.K,
        TerminalKey.L => XKeycodes.L,
        TerminalKey.OemSemicolon => XKeycodes.Semicolon,
        TerminalKey.OemQuotes => XKeycodes.Apostrophe,
        TerminalKey.OemTilde => XKeycodes.Grave,
        TerminalKey.Shift or TerminalKey.LeftShift => XKeycodes.ShiftLeft,
        TerminalKey.RightShift => XKeycodes.ShiftRight,
        TerminalKey.OemPipe => XKeycodes.Backslash,
        TerminalKey.Z => XKeycodes.Z,
        TerminalKey.X => XKeycodes.X,
        TerminalKey.C => XKeycodes.C,
        TerminalKey.V => XKeycodes.V,
        TerminalKey.B => XKeycodes.B,
        TerminalKey.N => XKeycodes.N,
        TerminalKey.M => XKeycodes.M,
        TerminalKey.OemComma => XKeycodes.Comma,
        TerminalKey.OemPeriod => XKeycodes.Period,
        TerminalKey.OemQuestion => XKeycodes.Slash,
        TerminalKey.Multiply => XKeycodes.KeypadMultiply,
        TerminalKey.Alt or TerminalKey.LeftAlt => XKeycodes.AltLeft,
        TerminalKey.RightAlt => XKeycodes.AltRight,
        TerminalKey.Space => XKeycodes.Space,
        TerminalKey.CapsLock => XKeycodes.CapsLock,
        TerminalKey.F1 => XKeycodes.F1,
        TerminalKey.F2 => XKeycodes.F2,
        TerminalKey.F3 => XKeycodes.F3,
        TerminalKey.F4 => XKeycodes.F4,
        TerminalKey.F5 => XKeycodes.F5,
        TerminalKey.F6 => XKeycodes.F6,
        TerminalKey.F7 => XKeycodes.F7,
        TerminalKey.F8 => XKeycodes.F8,
        TerminalKey.F9 => XKeycodes.F9,
        TerminalKey.F10 => XKeycodes.F10,
        TerminalKey.NumLock => XKeycodes.NumLock,
        TerminalKey.Scroll => XKeycodes.ScrollLock,
        TerminalKey.NumPad7 => XKeycodes.Keypad7,
        TerminalKey.NumPad8 => XKeycodes.Keypad8,
        TerminalKey.NumPad9 => XKeycodes.Keypad9,
        TerminalKey.Subtract => XKeycodes.KeypadSubtract,
        TerminalKey.NumPad4 => XKeycodes.Keypad4,
        TerminalKey.NumPad5 => XKeycodes.Keypad5,
        TerminalKey.NumPad6 => XKeycodes.Keypad6,
        TerminalKey.Add => XKeycodes.KeypadAdd,
        TerminalKey.NumPad1 => XKeycodes.Keypad1,
        TerminalKey.NumPad2 => XKeycodes.Keypad2,
        TerminalKey.NumPad3 => XKeycodes.Keypad3,
        TerminalKey.NumPad0 => XKeycodes.Keypad0,
        TerminalKey.Decimal => XKeycodes.KeypadDecimal,
        TerminalKey.OemBackslash => XKeycodes.IntlBackslash,
        TerminalKey.F11 => XKeycodes.F11,
        TerminalKey.F12 => XKeycodes.F12,
        TerminalKey.Divide => XKeycodes.KeypadDivide,
        TerminalKey.PrintScreen => XKeycodes.PrintScreen,
        TerminalKey.Home => XKeycodes.Home,
        TerminalKey.Up => XKeycodes.Up,
        TerminalKey.PageUp => XKeycodes.PageUp,
        TerminalKey.Left => XKeycodes.Left,
        TerminalKey.Right => XKeycodes.Right,
        TerminalKey.End => XKeycodes.End,
        TerminalKey.Down => XKeycodes.Down,
        TerminalKey.PageDown => XKeycodes.PageDown,
        TerminalKey.Insert => XKeycodes.Insert,
        TerminalKey.Delete => XKeycodes.Delete,
        TerminalKey.Pause => XKeycodes.Pause,
        TerminalKey.LWin => XKeycodes.SuperLeft,
        TerminalKey.RWin => XKeycodes.SuperRight,
        TerminalKey.Apps => XKeycodes.Menu,
        TerminalKey.F13 => XKeycodes.F13,
        TerminalKey.F14 => XKeycodes.F14,
        TerminalKey.F15 => XKeycodes.F15,
        TerminalKey.F16 => XKeycodes.F16,
        TerminalKey.F17 => XKeycodes.F17,
        TerminalKey.F18 => XKeycodes.F18,
        TerminalKey.F19 => XKeycodes.F19,
        TerminalKey.F20 => XKeycodes.F20,
        TerminalKey.F21 => XKeycodes.F21,
        TerminalKey.F22 => XKeycodes.F22,
        TerminalKey.F23 => XKeycodes.F23,
        TerminalKey.F24 => XKeycodes.F24,
        _ => 0,
    };

    /// <summary><see cref="TerminalKey" /> + <see cref="WowUI.Core.KeyModifiers" /> → X11 KeySym（未映射返回 0）。</summary>
    public static uint Keysym(TerminalKey key, InputModifiers modifiers)
    {
        bool shift = (modifiers & InputModifiers.Shift) != 0;
        if (key is >= TerminalKey.A and <= TerminalKey.Z)
        {
            uint offset = (uint)(key - TerminalKey.A);
            return shift ? ('A' + offset) : ('a' + offset);
        }
        if (key is >= TerminalKey.D0 and <= TerminalKey.D9)
        {
            int d = key - TerminalKey.D0;
            if (!shift)
            {
                return (uint)('0' + d);
            }
            return d switch
            {
                1 => '!',
                2 => '@',
                3 => '#',
                4 => '$',
                5 => '%',
                6 => '^',
                7 => '&',
                8 => '*',
                9 => '(',
                _ => ')',
            };
        }
        if (key is >= TerminalKey.F1 and <= TerminalKey.F24)
        {
            return 0xFFBEu + (uint)(key - TerminalKey.F1);
        }
        if (key is >= TerminalKey.NumPad0 and <= TerminalKey.NumPad9)
        {
            return 0xFFB0u + (uint)(key - TerminalKey.NumPad0);
        }
        return key switch
        {
            TerminalKey.Back => 0xFF08u,
            TerminalKey.Tab => shift ? 0xFE20u : 0xFF09u,
            TerminalKey.Clear => 0xFF0Bu,
            TerminalKey.Enter => 0xFF0Du,
            TerminalKey.Pause => 0xFF13u,
            TerminalKey.Scroll => 0xFF14u,
            TerminalKey.Escape => 0xFF1Bu,
            TerminalKey.Space => 0x0020u,
            TerminalKey.Home => 0xFF50u,
            TerminalKey.Left => 0xFF51u,
            TerminalKey.Up => 0xFF52u,
            TerminalKey.Right => 0xFF53u,
            TerminalKey.Down => 0xFF54u,
            TerminalKey.PageUp => 0xFF55u,
            TerminalKey.PageDown => 0xFF56u,
            TerminalKey.End => 0xFF57u,
            TerminalKey.PrintScreen => 0xFF61u,
            TerminalKey.Insert => 0xFF63u,
            TerminalKey.Apps => 0xFF67u,
            TerminalKey.NumLock => 0xFF7Fu,
            TerminalKey.Multiply => 0xFFAAu,
            TerminalKey.Add => 0xFFABu,
            TerminalKey.Separator => 0xFFACu,
            TerminalKey.Subtract => 0xFFADu,
            TerminalKey.Decimal => 0xFFAEu,
            TerminalKey.Divide => 0xFFAFu,
            TerminalKey.Delete => 0xFFFFu,
            TerminalKey.Shift or TerminalKey.LeftShift => 0xFFE1u,
            TerminalKey.RightShift => 0xFFE2u,
            TerminalKey.Control or TerminalKey.LeftCtrl => 0xFFE3u,
            TerminalKey.RightCtrl => 0xFFE4u,
            TerminalKey.CapsLock => 0xFFE5u,
            TerminalKey.Alt or TerminalKey.LeftAlt => 0xFFE9u,
            TerminalKey.RightAlt => 0xFFEAu,
            TerminalKey.LWin => 0xFFEBu,
            TerminalKey.RWin => 0xFFECu,
            TerminalKey.OemSemicolon => shift ? (uint)':' : ';',
            TerminalKey.OemPlus => shift ? (uint)'+' : '=',
            TerminalKey.OemComma => shift ? (uint)'<' : ',',
            TerminalKey.OemMinus => shift ? (uint)'_' : '-',
            TerminalKey.OemPeriod => shift ? (uint)'>' : '.',
            TerminalKey.OemQuestion => shift ? (uint)'?' : '/',
            TerminalKey.OemTilde => shift ? (uint)'~' : '`',
            TerminalKey.OemOpenBrackets => shift ? (uint)'{' : '[',
            TerminalKey.OemPipe or TerminalKey.OemBackslash => shift ? (uint)'|' : '\\',
            TerminalKey.OemCloseBrackets => shift ? (uint)'}' : ']',
            TerminalKey.OemQuotes => shift ? (uint)'"' : '\'',
            _ => 0u,
        };
    }

    /// <summary>WowUI 鼠标按键序号（0 左、1 中、2 右、3 后退、4 前进）→ X11 按钮号（1、2、3、8、9）。</summary>
    public static int Button(int pointerButton) => pointerButton switch
    {
        0 => 1,
        1 => 2,
        2 => 3,
        3 => 8,
        4 => 9,
        _ => 0,
    };

    /// <summary>光标语义形状 → WowUI <see cref="CursorKind" />。</summary>
    public static CursorKind Cursor(XCursorShape shape) => shape switch
    {
        XCursorShape.Text => CursorKind.Text,
        XCursorShape.Wait or XCursorShape.Progress => CursorKind.Wait,
        XCursorShape.Hand => CursorKind.Hand,
        XCursorShape.Crosshair => CursorKind.Crosshair,
        XCursorShape.Move => CursorKind.Move,
        XCursorShape.NotAllowed => CursorKind.NotAllowed,
        XCursorShape.ResizeNorth or XCursorShape.ResizeSouth or XCursorShape.ResizeNorthSouth => CursorKind.ResizeNS,
        XCursorShape.ResizeEast or XCursorShape.ResizeWest or XCursorShape.ResizeEastWest => CursorKind.ResizeEW,
        XCursorShape.ResizeNorthWest or XCursorShape.ResizeSouthEast => CursorKind.ResizeNWSE,
        XCursorShape.ResizeNorthEast or XCursorShape.ResizeSouthWest => CursorKind.ResizeNESW,
        _ => CursorKind.Default,
    };
}
