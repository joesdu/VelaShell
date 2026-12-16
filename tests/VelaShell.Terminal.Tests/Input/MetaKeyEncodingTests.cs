using System.Text;
using Avalonia.Input;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Input;

namespace VelaShell.Terminal.Tests.Input;

/// <summary>
/// Alt 作 Meta 键(#917):Alt+字符键发 ESC + 字符,readline / zsh / emacs 的 M-b M-f M-d M-. 才有反应;
/// 同时不许误伤 AltGr 出字、系统窗口菜单、小键盘 Alt 码与 macOS 用 Option 打字符的用户。
/// </summary>
[TestClass]
[TestCategory("KeyRouter")]
public class MetaKeyEncodingTests
{
    private const byte Esc = 0x1B;

    private readonly TerminalModes _modes = new();

    private TerminalKeyAction Classify(
        Key key,
        KeyModifiers modifiers,
        KeyChordText text = default,
        bool altSendsEscape = true,
        Encoding? encoding = null) =>
        TerminalKeyRouter.Classify(
            key, modifiers, _modes, TerminalType.XtermColor256, canScrollHistory: false, ctrlCCopiesSelection: false,
            text: text, altSendsEscape: altSendsEscape, encoding: encoding);

    private static void AssertSends(byte[] expected, TerminalKeyAction action)
    {
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual(expected, action.Bytes);
    }

    private static void AssertPassesThrough(TerminalKeyAction action, string why) =>
        Assert.AreEqual(TerminalKeyActionKind.None, action.Kind, why);

    [TestMethod]
    [DataRow(Key.B, (byte)'b', DisplayName = "Alt+B = M-b backward-word")]
    [DataRow(Key.F, (byte)'f', DisplayName = "Alt+F = M-f forward-word")]
    [DataRow(Key.D, (byte)'d', DisplayName = "Alt+D = M-d kill-word")]
    [DataRow(Key.U, (byte)'u', DisplayName = "Alt+U = M-u upcase-word")]
    public void AltLetter_SendsEscPlusLetter(Key key, byte letter) =>
        AssertSends([Esc, letter], Classify(key, KeyModifiers.Alt));

    [TestMethod]
    public void AltLetter_WithPlatformText_UsesThatText() =>
        AssertSends([Esc, (byte)'b'], Classify(Key.B, KeyModifiers.Alt, new("b", "b", KeyModifiers.None)));

    [TestMethod]
    public void AltShiftLetter_SendsUppercase()
    {
        AssertSends([Esc, (byte)'B'], Classify(Key.B, KeyModifiers.Alt | KeyModifiers.Shift));
        AssertSends([Esc, (byte)'B'], Classify(Key.B, KeyModifiers.Alt | KeyModifiers.Shift, new(null, "B", KeyModifiers.Shift)));
    }

    [TestMethod]
    public void AltDigit_SendsEscPlusDigit_ForDigitArgument() =>
        AssertSends([Esc, (byte)'3'], Classify(Key.D3, KeyModifiers.Alt));

    [TestMethod]
    public void AltPunctuation_IsEncodedFromTheLayoutText()
    {
        // M-. yank-last-arg:标点的位置随布局变,只能按平台给的字符编;没有字符时不猜。
        AssertSends([Esc, (byte)'.'], Classify(Key.OemPeriod, KeyModifiers.Alt, new(".", ".", KeyModifiers.None)));
        AssertSends([Esc, (byte)'!'], Classify(Key.D1, KeyModifiers.Alt | KeyModifiers.Shift, new(null, "!", KeyModifiers.Shift)));
        AssertPassesThrough(Classify(Key.OemPeriod, KeyModifiers.Alt), "没有布局信息时标点不猜。");
        AssertPassesThrough(Classify(Key.D1, KeyModifiers.Alt | KeyModifiers.Shift), "Shift+数字出什么符号取决于布局。");
    }

    [TestMethod]
    public void AltNonAsciiLetter_IsEncodedWithTheSessionEncoding()
    {
        AssertSends([Esc, .. Encoding.UTF8.GetBytes("и")], Classify(Key.B, KeyModifiers.Alt, new("и", "и", KeyModifiers.None)));
        AssertSends([Esc, 0xE9], Classify(Key.Oem2, KeyModifiers.Alt, new("é", "é", KeyModifiers.None), encoding: Encoding.Latin1));
    }

    [TestMethod]
    public void CtrlAltLetter_SendsEscPlusControlCharacter() =>
        AssertSends([Esc, 0x02], Classify(Key.B, KeyModifiers.Control | KeyModifiers.Alt));

    [TestMethod]
    public void AltGr_TypesItsCharacter_InsteadOfAnEscapeSequence()
    {
        // Windows 把 AltGr 报成 Ctrl+Alt:德语 AltGr+Q = @,波兰语 AltGr+A = ą。
        AssertPassesThrough(
            Classify(Key.Q, KeyModifiers.Control | KeyModifiers.Alt, new("@", "@", KeyModifiers.Control | KeyModifiers.Alt)),
            "布局用掉了 Ctrl+Alt,字符经 TextInput 送达。");
        AssertPassesThrough(
            Classify(Key.A, KeyModifiers.Control | KeyModifiers.Alt, new("ą", "ą", null)),
            "平台不报 ConsumedModifiers 时,KeyText 是可打印字符同样说明 AltGr 出了字。");
    }

    [TestMethod]
    public void LayoutThatUsesAltForALevel_IsLeftToTextInput() =>
        AssertPassesThrough(Classify(Key.E, KeyModifiers.Alt, new("€", "€", KeyModifiers.Alt)), "布局拿 Alt 选字符层。");

    [TestMethod]
    public void ReservedAltChords_AreNotEncoded()
    {
        AssertPassesThrough(Classify(Key.Space, KeyModifiers.Alt), "Alt+Space 是系统窗口菜单。");
        AssertPassesThrough(Classify(Key.NumPad1, KeyModifiers.Alt, new(null, "1", KeyModifiers.None)), "Alt+小键盘是 Windows 的 Alt 码输入。");
        AssertPassesThrough(Classify(Key.Divide, KeyModifiers.Alt, new(null, "/", KeyModifiers.None)), "小键盘符号键同上。");
        AssertPassesThrough(Classify(Key.B, KeyModifiers.Alt | KeyModifiers.Meta), "带 Win / Cmd 的组合归快捷键。");
        AssertPassesThrough(Classify(Key.B, KeyModifiers.Alt, new(null, "\t", KeyModifiers.None)), "控制字符不当作 Meta 的字符。");
    }

    [TestMethod]
    public void OptionTypingCharacters_LeavesLettersToTextInput_ButKeepsSpecialKeys()
    {
        // macOS「Option 不作 Meta」:Option+B 打 ∫,经 TextInput 送达;Option+← 仍是带修饰的方向键。
        AssertPassesThrough(Classify(Key.B, KeyModifiers.Alt, new("∫", "b", KeyModifiers.Alt), altSendsEscape: false), "Option 打字符。");
        AssertSends("\e[1;3D"u8.ToArray(), Classify(Key.Left, KeyModifiers.Alt, altSendsEscape: false));
    }

    [TestMethod]
    public void ExistingAltSequences_AreUnchanged()
    {
        AssertSends([Esc, 0x7F], Classify(Key.Back, KeyModifiers.Alt));
        AssertSends([Esc, (byte)'\r'], Classify(Key.Enter, KeyModifiers.Alt));
        AssertSends("\e[1;3C"u8.ToArray(), Classify(Key.Right, KeyModifiers.Alt));
        AssertPassesThrough(Classify(Key.B, KeyModifiers.None), "无修饰的字符键仍走 TextInput。");
    }

    [TestMethod]
    public void CtrlAltDigit_StaysFreeForTheGoToTabShortcuts() =>
        Assert.IsNull(InputEncoder.Encode(Key.D1, KeyModifiers.Control | KeyModifiers.Alt, _modes, TerminalType.Xterm));

    // ———— macOS 哪只 Option 作 Meta ————

    private const ulong LeftOption = 0x20;
    private const ulong RightOption = 0x40;

    [TestMethod]
    [DataRow(MacOptionKeyMode.Off, LeftOption, false)]
    [DataRow(MacOptionKeyMode.Off, RightOption, false)]
    [DataRow(MacOptionKeyMode.Left, LeftOption, true)]
    [DataRow(MacOptionKeyMode.Left, RightOption, false)]
    [DataRow(MacOptionKeyMode.Right, LeftOption, false)]
    [DataRow(MacOptionKeyMode.Right, RightOption, true)]
    [DataRow(MacOptionKeyMode.Both, LeftOption, true)]
    [DataRow(MacOptionKeyMode.Both, RightOption, true)]
    public void MacOption_FollowsTheSideThatIsPressed(MacOptionKeyMode mode, ulong deviceBit, bool expected) =>
        // 0x80000 = NSEventModifierFlagOption,设备位之外照常带着。
        Assert.AreEqual(expected, MacOptionKey.SendsEscape(mode, 0x80000 | deviceBit));

    [TestMethod]
    public void MacOption_WithoutDeviceBits_CountsAsMetaUnlessOff()
    {
        Assert.IsTrue(MacOptionKey.SendsEscape(MacOptionKeyMode.Right, null));
        Assert.IsTrue(MacOptionKey.SendsEscape(MacOptionKeyMode.Left, 0x80000));
        Assert.IsFalse(MacOptionKey.SendsEscape(MacOptionKeyMode.Off, null));
    }

    [TestMethod]
    public void MacOption_StorageRoundTrips_AndDefaultsToLeft()
    {
        foreach (MacOptionKeyMode mode in Enum.GetValues<MacOptionKeyMode>())
        {
            Assert.AreEqual(mode, MacOptionKey.Parse(MacOptionKey.ToStorage(mode)));
        }
        Assert.AreEqual(MacOptionKeyMode.Left, MacOptionKey.Parse(null));
        Assert.AreEqual(MacOptionKeyMode.Left, MacOptionKey.Parse("junk"));
        Assert.AreEqual(MacOptionKeyMode.Both, MacOptionKey.Parse(" BOTH "));
    }
}
