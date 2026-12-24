using System.Text;
using VelaShell.Core.Models;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 会话字符集对输入一侧的约束：发出去的字节必须与解码对端输出用的是同一套编码。
/// </summary>
[TestClass]
[TestCategory("SessionEncoding")]
public class SessionEncodingInputTests
{
    [ClassInitialize]
    public static void RegisterCodePages(TestContext _) =>
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [TestMethod]
    public void TextInput_IsEncodedWithTheSessionCharset()
    {
        using var control = new VelaTerminalControl();
        control.SetEncoding(Encoding.GetEncoding("GBK"));
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        control.WriteTextInput("中文");

        Assert.AreSequenceEqual(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }, sent);
    }

    [TestMethod]
    public void TextInput_StaysUtf8WhenNothingChangedTheEncoding()
    {
        using var control = new VelaTerminalControl();
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        control.WriteTextInput("中文");

        Assert.AreSequenceEqual(Encoding.UTF8.GetBytes("中文"), sent);
    }

    [TestMethod]
    public void SwitchingTheEncoding_MovesInputAndOutputTogether()
    {
        using var control = new VelaTerminalControl();
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        control.SetEncoding(Encoding.GetEncoding("GBK"));
        control.Feed([0xD6, 0xD0, 0xCE, 0xC4]);
        control.WriteTextInput("中文");

        Assert.AreEqual("中文", control.GetBufferLine(0).TrimEnd());
        Assert.AreSequenceEqual(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }, sent);
    }

    [TestMethod]
    public void AsciiInput_IsByteIdenticalUnderEveryOfferedEncoding()
    {
        byte[] expected = Encoding.ASCII.GetBytes("cd /var/log && ls -la | grep 'x~\\y'");
        foreach (string name in TerminalEncodings.All)
        {
            using var control = new VelaTerminalControl();
            control.SetEncoding(Encoding.GetEncoding(name));
            byte[]? sent = null;
            control.UserInput += bytes => sent = bytes;

            control.WriteTextInput("cd /var/log && ls -la | grep 'x~\\y'");

            Assert.AreSequenceEqual(expected, sent, $"{name} 改写了 ASCII 区。");
        }
    }

    [TestMethod]
    public void KeySequences_StayAsciiUnderANonUtf8Session()
    {
        using var control = new VelaTerminalControl();
        control.SetEncoding(Encoding.GetEncoding("Big5"));
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        Assert.IsTrue(control.WriteKeyInput(TerminalKey.Up, KeyModifiers.None));
        Assert.AreSequenceEqual(Encoding.ASCII.GetBytes("\e[A"), sent);
    }

    [TestMethod]
    public void Paste_KeepsBracketMarkersAsciiAndEncodesOnlyTheBody()
    {
        using var control = new VelaTerminalControl();
        control.SetEncoding(Encoding.GetEncoding("GBK"));
        control.Feed(Encoding.ASCII.GetBytes("\e[?2004h"));
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        control.WritePasteInput("中\n文");

        byte[] expected =
        [
            .. Encoding.ASCII.GetBytes("\e[200~"),
            0xD6, 0xD0, 0x0D, 0xCE, 0xC4,
            .. Encoding.ASCII.GetBytes("\e[201~"),
        ];
        Assert.AreSequenceEqual(expected, sent);
    }

    [TestMethod]
    public void UnmappableCharacters_DegradeToQuestionMarkRatherThanCorruptTheStream()
    {
        using var control = new VelaTerminalControl();
        control.SetEncoding(Encoding.GetEncoding("GBK"));
        byte[]? sent = null;
        control.UserInput += bytes => sent = bytes;

        control.WriteTextInput("😀");

        Assert.AreSequenceEqual("??"u8.ToArray(), sent);
    }
}
