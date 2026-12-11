using System.Text;
using VelaShell.Terminal.Emulation;

namespace VelaShell.Terminal.Tests.Emulation;

/// <summary>
/// 目录上报带的主机:宿主的目录补全据此判断路径在不在本机、是不是 SSH 登录的那台(终端里嵌套 ssh 时,对端的 OSC 7 带的是对端主机名)。
/// 处理器里读到的必须是这一次上报的主机。
/// </summary>
[TestClass]
[TestCategory("Emulator")]
public class WorkingDirectoryHostTests
{
    private static readonly string Esc = ((char)0x1b).ToString();
    private static readonly string Bel = ((char)0x07).ToString();

    private static (string? Path, string? Host) Capture(params string[] payloads)
    {
        var e = new TerminalEmulator(20, 6, TerminalType.XtermColor256);
        (string? Path, string? Host) captured = (null, null);
        e.WorkingDirectoryChanged += path => captured = (path, e.WorkingDirectoryHost);
        foreach (string payload in payloads)
        {
            e.Feed(Encoding.UTF8.GetBytes(Esc + "]" + payload + Bel));
        }
        return captured;
    }

    [TestMethod]
    public void Osc7_CarriesItsHost() => Assert.AreEqual(("/srv/app", "web-01"), Capture("7;file://web-01/srv/app"));

    [TestMethod]
    public void Osc7_EmptyHost_IsAnEmptyString() => Assert.AreEqual(("/srv/app", ""), Capture("7;file:///srv/app"));

    /// <summary>我们注入的钩子一次报两条:先 OSC 7、再同一路径的 633。后一条不能把主机冲掉。</summary>
    [TestMethod]
    public void SamePathRightAfterOsc7_KeepsTheHost()
    {
        Assert.AreEqual(("/srv/app", "web-01"), Capture("7;file://web-01/srv/app", "633;P;Cwd=/srv/app"));
        Assert.AreEqual(("/srv/app", "web-01"), Capture("7;file://web-01/srv/app", "1337;CurrentDir=/srv/app"));
    }

    [TestMethod]
    public void DialectsWithoutAHost_ForAnotherPath_ClearThePreviousHost()
    {
        Assert.AreEqual(("/b", null), Capture("7;file://web-01/a", "1337;CurrentDir=/b"));
        Assert.AreEqual(("/c", null), Capture("7;file://web-01/a", "633;P;Cwd=/c"));
        Assert.AreEqual(("C:/d", null), Capture("7;file://web-01/a", "9;9;C:/d"));
        // 冲掉之后,再来一条与最初那条 OSC 7 同路径的无主机上报也不会把主机找回来。
        Assert.AreEqual(("/a", null), Capture("7;file://web-01/a", "633;P;Cwd=/c", "633;P;Cwd=/a"));
    }
}
