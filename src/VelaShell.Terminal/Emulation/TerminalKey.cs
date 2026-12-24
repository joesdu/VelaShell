using WowUI.Core;

namespace VelaShell.Terminal.Emulation;

/// <summary>
/// 平台无关的终端虚拟键码，数值与 Win32 <c>VK_*</c> 及 <see cref="VirtualKey" /> 对齐，
/// 并补齐终端编码器、按键路由器与宿主快捷键表所需的 OEM、小键盘、功能键及修饰键。
/// </summary>
public enum TerminalKey : ushort
{
    /// <summary>无按键。</summary>
    None = 0,

    /// <summary>退格键（Backspace / VK_BACK）。</summary>
    Back = 0x08,

    /// <summary>退格键别名，与 <see cref="VirtualKey.Backspace" /> 同名同值。</summary>
    Backspace = Back,

    /// <summary>制表键（Tab）。</summary>
    Tab = 0x09,

    /// <summary>清除键（VK_CLEAR）。</summary>
    Clear = 0x0C,

    /// <summary>回车键（Enter / Return）。</summary>
    Enter = 0x0D,

    /// <summary>回车键别名。</summary>
    Return = Enter,

    /// <summary>通用 Shift 键（VK_SHIFT）。</summary>
    Shift = 0x10,

    /// <summary>通用 Control 键（VK_CONTROL）。</summary>
    Control = 0x11,

    /// <summary>通用 Alt / Menu 键（VK_MENU）。</summary>
    Alt = 0x12,

    /// <summary>暂停键（Pause）。</summary>
    Pause = 0x13,

    /// <summary>大写锁定键（CapsLock）。</summary>
    CapsLock = 0x14,

    /// <summary>退出键（Escape）。</summary>
    Escape = 0x1B,

    /// <summary>空格键（Space）。</summary>
    Space = 0x20,

    /// <summary>向上翻页键（PageUp / Prior）。</summary>
    PageUp = 0x21,

    /// <summary>向上翻页键别名。</summary>
    Prior = PageUp,

    /// <summary>向下翻页键（PageDown / Next）。</summary>
    PageDown = 0x22,

    /// <summary>向下翻页键别名。</summary>
    Next = PageDown,

    /// <summary>行尾键（End）。</summary>
    End = 0x23,

    /// <summary>行首键（Home）。</summary>
    Home = 0x24,

    /// <summary>左方向键（Left）。</summary>
    Left = 0x25,

    /// <summary>上方向键（Up）。</summary>
    Up = 0x26,

    /// <summary>右方向键（Right）。</summary>
    Right = 0x27,

    /// <summary>下方向键（Down）。</summary>
    Down = 0x28,

    /// <summary>截屏键（PrintScreen / Snapshot）。</summary>
    PrintScreen = 0x2C,

    /// <summary>插入键（Insert）。</summary>
    Insert = 0x2D,

    /// <summary>删除键（Delete）。</summary>
    Delete = 0x2E,

    /// <summary>主键盘数字 0。</summary>
    D0 = 0x30,

    /// <summary>主键盘数字 1。</summary>
    D1 = 0x31,

    /// <summary>主键盘数字 2。</summary>
    D2 = 0x32,

    /// <summary>主键盘数字 3。</summary>
    D3 = 0x33,

    /// <summary>主键盘数字 4。</summary>
    D4 = 0x34,

    /// <summary>主键盘数字 5。</summary>
    D5 = 0x35,

    /// <summary>主键盘数字 6。</summary>
    D6 = 0x36,

    /// <summary>主键盘数字 7。</summary>
    D7 = 0x37,

    /// <summary>主键盘数字 8。</summary>
    D8 = 0x38,

    /// <summary>主键盘数字 9。</summary>
    D9 = 0x39,

    /// <summary>字母 A。</summary>
    A = 0x41,

    /// <summary>字母 B。</summary>
    B = 0x42,

    /// <summary>字母 C。</summary>
    C = 0x43,

    /// <summary>字母 D。</summary>
    D = 0x44,

    /// <summary>字母 E。</summary>
    E = 0x45,

    /// <summary>字母 F。</summary>
    F = 0x46,

    /// <summary>字母 G。</summary>
    G = 0x47,

    /// <summary>字母 H。</summary>
    H = 0x48,

    /// <summary>字母 I。</summary>
    I = 0x49,

    /// <summary>字母 J。</summary>
    J = 0x4A,

    /// <summary>字母 K。</summary>
    K = 0x4B,

    /// <summary>字母 L。</summary>
    L = 0x4C,

    /// <summary>字母 M。</summary>
    M = 0x4D,

    /// <summary>字母 N。</summary>
    N = 0x4E,

    /// <summary>字母 O。</summary>
    O = 0x4F,

    /// <summary>字母 P。</summary>
    P = 0x50,

    /// <summary>字母 Q。</summary>
    Q = 0x51,

    /// <summary>字母 R。</summary>
    R = 0x52,

    /// <summary>字母 S。</summary>
    S = 0x53,

    /// <summary>字母 T。</summary>
    T = 0x54,

    /// <summary>字母 U。</summary>
    U = 0x55,

    /// <summary>字母 V。</summary>
    V = 0x56,

    /// <summary>字母 W。</summary>
    W = 0x57,

    /// <summary>字母 X。</summary>
    X = 0x58,

    /// <summary>字母 Y。</summary>
    Y = 0x59,

    /// <summary>字母 Z。</summary>
    Z = 0x5A,

    /// <summary>左 Win / Super / Cmd 键。</summary>
    LWin = 0x5B,

    /// <summary>右 Win / Super / Cmd 键。</summary>
    RWin = 0x5C,

    /// <summary>上下文菜单键（Apps）。</summary>
    Apps = 0x5D,

    /// <summary>小键盘数字 0。</summary>
    NumPad0 = 0x60,

    /// <summary>小键盘数字 1。</summary>
    NumPad1 = 0x61,

    /// <summary>小键盘数字 2。</summary>
    NumPad2 = 0x62,

    /// <summary>小键盘数字 3。</summary>
    NumPad3 = 0x63,

    /// <summary>小键盘数字 4。</summary>
    NumPad4 = 0x64,

    /// <summary>小键盘数字 5。</summary>
    NumPad5 = 0x65,

    /// <summary>小键盘数字 6。</summary>
    NumPad6 = 0x66,

    /// <summary>小键盘数字 7。</summary>
    NumPad7 = 0x67,

    /// <summary>小键盘数字 8。</summary>
    NumPad8 = 0x68,

    /// <summary>小键盘数字 9。</summary>
    NumPad9 = 0x69,

    /// <summary>小键盘乘号（*）。</summary>
    Multiply = 0x6A,

    /// <summary>小键盘加号（+）。</summary>
    Add = 0x6B,

    /// <summary>小键盘分隔符。</summary>
    Separator = 0x6C,

    /// <summary>小键盘减号（-）。</summary>
    Subtract = 0x6D,

    /// <summary>小键盘小数点（.）。</summary>
    Decimal = 0x6E,

    /// <summary>小键盘除号（/）。</summary>
    Divide = 0x6F,

    /// <summary>功能键 F1。</summary>
    F1 = 0x70,

    /// <summary>功能键 F2。</summary>
    F2 = 0x71,

    /// <summary>功能键 F3。</summary>
    F3 = 0x72,

    /// <summary>功能键 F4。</summary>
    F4 = 0x73,

    /// <summary>功能键 F5。</summary>
    F5 = 0x74,

    /// <summary>功能键 F6。</summary>
    F6 = 0x75,

    /// <summary>功能键 F7。</summary>
    F7 = 0x76,

    /// <summary>功能键 F8。</summary>
    F8 = 0x77,

    /// <summary>功能键 F9。</summary>
    F9 = 0x78,

    /// <summary>功能键 F10。</summary>
    F10 = 0x79,

    /// <summary>功能键 F11。</summary>
    F11 = 0x7A,

    /// <summary>功能键 F12。</summary>
    F12 = 0x7B,

    /// <summary>功能键 F13。</summary>
    F13 = 0x7C,

    /// <summary>功能键 F14。</summary>
    F14 = 0x7D,

    /// <summary>功能键 F15。</summary>
    F15 = 0x7E,

    /// <summary>功能键 F16。</summary>
    F16 = 0x7F,

    /// <summary>功能键 F17。</summary>
    F17 = 0x80,

    /// <summary>功能键 F18。</summary>
    F18 = 0x81,

    /// <summary>功能键 F19。</summary>
    F19 = 0x82,

    /// <summary>功能键 F20。</summary>
    F20 = 0x83,

    /// <summary>功能键 F21。</summary>
    F21 = 0x84,

    /// <summary>功能键 F22。</summary>
    F22 = 0x85,

    /// <summary>功能键 F23。</summary>
    F23 = 0x86,

    /// <summary>功能键 F24。</summary>
    F24 = 0x87,

    /// <summary>数字锁定键（NumLock）。</summary>
    NumLock = 0x90,

    /// <summary>滚动锁定键（ScrollLock）。</summary>
    Scroll = 0x91,

    /// <summary>左 Shift 键。</summary>
    LeftShift = 0xA0,

    /// <summary>右 Shift 键。</summary>
    RightShift = 0xA1,

    /// <summary>左 Ctrl 键。</summary>
    LeftCtrl = 0xA2,

    /// <summary>右 Ctrl 键。</summary>
    RightCtrl = 0xA3,

    /// <summary>左 Alt 键。</summary>
    LeftAlt = 0xA4,

    /// <summary>右 Alt 键。</summary>
    RightAlt = 0xA5,

    /// <summary>OEM 分号键（; / :，VK_OEM_1）。</summary>
    OemSemicolon = 0xBA,

    /// <summary>OEM1 别名。</summary>
    Oem1 = OemSemicolon,

    /// <summary>OEM 等号/加号键（= / +，VK_OEM_PLUS）。</summary>
    OemPlus = 0xBB,

    /// <summary>OEM 逗号键（, / &lt;，VK_OEM_COMMA）。</summary>
    OemComma = 0xBC,

    /// <summary>OEM 减号键（- / _，VK_OEM_MINUS）。</summary>
    OemMinus = 0xBD,

    /// <summary>OEM 句号键（. / &gt;，VK_OEM_PERIOD）。</summary>
    OemPeriod = 0xBE,

    /// <summary>OEM 斜杠/问号键（/ / ?，VK_OEM_2）。</summary>
    OemQuestion = 0xBF,

    /// <summary>OEM2 别名。</summary>
    Oem2 = OemQuestion,

    /// <summary>OEM 波浪号/反引号键（` / ~，VK_OEM_3）。</summary>
    OemTilde = 0xC0,

    /// <summary>OEM3 别名。</summary>
    Oem3 = OemTilde,

    /// <summary>OEM 左中括号键（[ / {，VK_OEM_4）。</summary>
    OemOpenBrackets = 0xDB,

    /// <summary>OEM4 别名。</summary>
    Oem4 = OemOpenBrackets,

    /// <summary>OEM 反斜杠/竖线键（\ / |，VK_OEM_5）。</summary>
    OemPipe = 0xDC,

    /// <summary>OEM5 别名。</summary>
    Oem5 = OemPipe,

    /// <summary>OEM 右中括号键（] / }，VK_OEM_6）。</summary>
    OemCloseBrackets = 0xDD,

    /// <summary>OEM6 别名。</summary>
    Oem6 = OemCloseBrackets,

    /// <summary>OEM 引号键（' / "，VK_OEM_7）。</summary>
    OemQuotes = 0xDE,

    /// <summary>OEM7 别名。</summary>
    Oem7 = OemQuotes,

    /// <summary>OEM8 键（VK_OEM_8）。</summary>
    Oem8 = 0xDF,

    /// <summary>ISO 键盘附加反斜杠键（VK_OEM_102）。</summary>
    OemBackslash = 0xE2,

    /// <summary>OEM102 别名。</summary>
    Oem102 = OemBackslash,

    /// <summary>IME 组字处理键（VK_PROCESSKEY）。</summary>
    ImeProcessed = 0xE5,
}

/// <summary>
/// <see cref="TerminalKey" /> 与 WowUI <see cref="VirtualKey" /> / 原始虚拟键码之间的零反射转换工具。
/// </summary>
public static class TerminalKeyExtensions
{
    /// <summary>把平台虚拟键码（Win32 <c>VK_*</c> / <see cref="RoutedEvent.KeyCode" />）转换为 <see cref="TerminalKey" />。</summary>
    public static TerminalKey FromKeyCode(ushort keyCode) => keyCode switch
    {
        0x08 => TerminalKey.Back,
        0x09 => TerminalKey.Tab,
        0x0C => TerminalKey.Clear,
        0x0D => TerminalKey.Enter,
        0x10 => TerminalKey.Shift,
        0x11 => TerminalKey.Control,
        0x12 => TerminalKey.Alt,
        0x13 => TerminalKey.Pause,
        0x14 => TerminalKey.CapsLock,
        0x1B => TerminalKey.Escape,
        0x20 => TerminalKey.Space,
        0x21 => TerminalKey.PageUp,
        0x22 => TerminalKey.PageDown,
        0x23 => TerminalKey.End,
        0x24 => TerminalKey.Home,
        0x25 => TerminalKey.Left,
        0x26 => TerminalKey.Up,
        0x27 => TerminalKey.Right,
        0x28 => TerminalKey.Down,
        0x2C => TerminalKey.PrintScreen,
        0x2D => TerminalKey.Insert,
        0x2E => TerminalKey.Delete,
        >= 0x30 and <= 0x39 => (TerminalKey)keyCode,
        >= 0x41 and <= 0x5A => (TerminalKey)keyCode,
        >= 0x5B and <= 0x5D => (TerminalKey)keyCode,
        >= 0x60 and <= 0x6F => (TerminalKey)keyCode,
        >= 0x70 and <= 0x87 => (TerminalKey)keyCode,
        0x90 => TerminalKey.NumLock,
        0x91 => TerminalKey.Scroll,
        >= 0xA0 and <= 0xA5 => (TerminalKey)keyCode,
        >= 0xBA and <= 0xC0 => (TerminalKey)keyCode,
        >= 0xDB and <= 0xDF => (TerminalKey)keyCode,
        0xE2 => TerminalKey.OemBackslash,
        0xE5 => TerminalKey.ImeProcessed,
        _ => TerminalKey.None,
    };

    /// <summary>把 <see cref="VirtualKey" /> 转换为对应的 <see cref="TerminalKey" />。</summary>
    public static TerminalKey FromVirtualKey(VirtualKey key) => FromKeyCode((ushort)key);

    /// <summary>把 <see cref="TerminalKey" /> 映射回 <see cref="VirtualKey" />（无对应项时返回 <see cref="VirtualKey.None" />）。</summary>
    public static VirtualKey ToVirtualKey(this TerminalKey key) => key switch
    {
        TerminalKey.Back => VirtualKey.Backspace,
        TerminalKey.Tab => VirtualKey.Tab,
        TerminalKey.Enter => VirtualKey.Enter,
        TerminalKey.Escape => VirtualKey.Escape,
        TerminalKey.Space => VirtualKey.Space,
        TerminalKey.PageUp => VirtualKey.PageUp,
        TerminalKey.PageDown => VirtualKey.PageDown,
        TerminalKey.End => VirtualKey.End,
        TerminalKey.Home => VirtualKey.Home,
        TerminalKey.Left => VirtualKey.Left,
        TerminalKey.Up => VirtualKey.Up,
        TerminalKey.Right => VirtualKey.Right,
        TerminalKey.Down => VirtualKey.Down,
        TerminalKey.Insert => VirtualKey.Insert,
        TerminalKey.Delete => VirtualKey.Delete,
        >= TerminalKey.D0 and <= TerminalKey.D9 => (VirtualKey)(ushort)key,
        >= TerminalKey.A and <= TerminalKey.Z => (VirtualKey)(ushort)key,
        >= TerminalKey.F1 and <= TerminalKey.F12 => (VirtualKey)(ushort)key,
        _ => VirtualKey.None,
    };

    /// <summary>判断是否为纯修饰键（Shift / Ctrl / Alt / Win）。</summary>
    public static bool IsModifierKey(this TerminalKey key) => key is
        TerminalKey.Shift or TerminalKey.Control or TerminalKey.Alt
        or TerminalKey.LeftShift or TerminalKey.RightShift
        or TerminalKey.LeftCtrl or TerminalKey.RightCtrl
        or TerminalKey.LeftAlt or TerminalKey.RightAlt
        or TerminalKey.LWin or TerminalKey.RWin;

    /// <summary>判断是否为 Control 修饰键。</summary>
    public static bool IsCtrlKey(this TerminalKey key) => key is
        TerminalKey.Control or TerminalKey.LeftCtrl or TerminalKey.RightCtrl;

    /// <summary>判断是否为小键盘数字或运算符按键。</summary>
    public static bool IsNumPad(this TerminalKey key) =>
        key is >= TerminalKey.NumPad0 and <= TerminalKey.Divide;
}
