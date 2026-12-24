using System.Text;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 备用屏滚轮转方向键（xterm alternateScroll / DECSET ?1007）。
/// </summary>
[TestClass]
[TestCategory("Mouse")]
public sealed class AlternateScrollTests
{
    private static byte[] WheelOnAlternateScreen(
        double deltaY,
        string extraSetup = "",
        bool enabled = true)
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { AlternateScrollEnabled = enabled });
        host.FeedText("\e[?1049h" + extraSetup);
        Assert.IsTrue(host.Control.IsAlternateScreenActive, "样本应当已切到备用屏。");

        var sink = new List<byte>();
        host.Control.UserInput += bytes => sink.AddRange(bytes);
        host.Wheel(100f, 100f, deltaY);
        return [.. sink];
    }

    [TestMethod]
    public void WheelUp_OnAlternateScreen_SendsThreeCursorUpSequences()
    {
        byte[] sent = WheelOnAlternateScreen(1);
        Assert.AreEqual("\e[A\e[A\e[A", Encoding.ASCII.GetString(sent));
    }

    [TestMethod]
    public void WheelDown_OnAlternateScreen_SendsCursorDownSequences()
    {
        byte[] sent = WheelOnAlternateScreen(-1);
        Assert.AreEqual("\e[B\e[B\e[B", Encoding.ASCII.GetString(sent));
    }

    [TestMethod]
    public void ApplicationCursorKeys_SwitchTheSequenceToSS3()
    {
        byte[] sent = WheelOnAlternateScreen(1, extraSetup: "\e[?1h");
        Assert.AreEqual("\eOA\eOA\eOA", Encoding.ASCII.GetString(sent));
    }

    [TestMethod]
    public void Decset1007Reset_TurnsItOffForTheApplication()
    {
        byte[] sent = WheelOnAlternateScreen(1, extraSetup: "\e[?1007l");
        Assert.IsEmpty(sent, "应用用 CSI ?1007 l 关掉之后不应再收到方向键。");
    }

    [TestMethod]
    public void Decset1007Set_TurnsItBackOn()
    {
        byte[] sent = WheelOnAlternateScreen(1, extraSetup: "\e[?1007l\e[?1007h");
        Assert.AreEqual("\e[A\e[A\e[A", Encoding.ASCII.GetString(sent));
    }

    [TestMethod]
    public void UserSetting_Off_SuppressesIt_EvenWhenTheModeIsSet()
    {
        byte[] sent = WheelOnAlternateScreen(1, enabled: false);
        Assert.IsEmpty(sent, "用户在设置里关掉后，备用屏滚轮不应发送任何东西。");
    }

    [TestMethod]
    public void MouseTracking_TakesPrecedence_SoNoArrowKeysAreSent()
    {
        byte[] sent = WheelOnAlternateScreen(1, extraSetup: "\e[?1000h");
        string text = Encoding.ASCII.GetString(sent);
        Assert.DoesNotContain("\e[A", text, StringComparison.Ordinal);
        Assert.IsNotEmpty(sent, "应当走鼠标上报路径而不是什么都不发。");
    }

    [TestMethod]
    [DataRow(1049)]
    [DataRow(1047)]
    public void ExitFullScreen_BetweenMouseDownAndUp_DoesNotLeakSgrToShell(int mode)
    {
        using var host = TerminalTestHost.Create(width: 1000f, height: 1200f);
        host.FeedText($"\e[?{mode}h\e[?1006;1000h");
        var sent = new List<byte>();
        host.Control.UserInput += sent.AddRange;
        var (x, y) = host.CellPoint(57, 76);
        host.PointerDown(x, y);
        Assert.AreEqual("\e[<0;77;58M", Encoding.ASCII.GetString([.. sent]));
        sent.Clear();
        host.FeedText($"\e[?{mode}l$ ");
        host.PointerUp(x, y);
        host.Click(x, y);
        host.Wheel(x, y, 1);
        Assert.IsEmpty(sent, "退出备用屏后，松开、再次点击或滚动都不应发给 Shell。");
    }

    [TestMethod]
    public void ScreenSwitch_CancelsPressedButtonEvenWhenNewScreenEnablesTracking()
    {
        using var host = TerminalTestHost.Create();
        host.FeedText("\e[?1049h\e[?1002;1006h");
        var sent = new List<byte>();
        host.Control.UserInput += sent.AddRange;
        var (x, y) = host.CellPoint(4, 10);
        host.PointerDown(x, y);
        sent.Clear();
        host.FeedText("\e[?1002;1006l\e[?1049l\e[?1002;1006h");
        host.PointerMove(x + 20, y);
        host.PointerUp(x, y);
        Assert.IsEmpty(sent, "切屏前的拖动和释放不属于新屏幕。");
        host.Click(x, y);
        Assert.AreEqual("\e[<0;11;5M\e[<0;11;5m", Encoding.ASCII.GetString([.. sent]));
    }

    [TestMethod]
    public void ExitFullScreen_RestoresExistingMainScreenTrackingButRespectsExplicitReset()
    {
        using var host = TerminalTestHost.Create();
        var sent = new List<byte>();
        host.Control.UserInput += sent.AddRange;
        var (x, y) = host.CellPoint(4, 10);
        host.FeedText("\e[?1000;1006h\e[?1049h\e[?1002;1015h\e[?1049l");
        host.DragCells((4, 10), (4, 12));
        Assert.AreEqual("\e[<0;11;5M\e[<0;13;5m", Encoding.ASCII.GetString([.. sent]));
        sent.Clear();
        host.FeedText("\e[?1049h\e[?1006;1000h\e[?1006;10");
        host.FeedText("00l\e[?1049l$ ");
        host.Click(x, y);
        Assert.IsEmpty(sent);
    }

    [TestMethod]
    public void MainScreen_StillScrollsTheLocalScrollback()
    {
        using var host = TerminalTestHost.Create();
        var output = new StringBuilder();
        for (int i = 0; i < 100; i++)
        {
            output.Append("line-").Append(i).Append("\r\n");
        }
        host.FeedText(output.ToString());

        var sink = new List<byte>();
        host.Control.UserInput += bytes => sink.AddRange(bytes);
        host.Wheel(100f, 100f, 1);

        Assert.IsEmpty(sink, "主屏滚轮不应发送方向键。");
        Assert.AreEqual(3, host.Control.ScrollOffset, "主屏滚轮仍然滚本地回滚区。");
    }
}
