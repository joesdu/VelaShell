using System.Text;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 回滚容量（设置 → 终端 → 回滚行数）的生效路径。
/// </summary>
[TestClass]
[TestCategory("Scrollback")]
public sealed class ScrollbackCapacityTests
{
    private static TerminalEmulator EmulatorWithHistory(int lines, int scrollback)
    {
        var e = new TerminalEmulator(40, 10, TerminalType.XtermColor256, scrollback);
        e.Feed(Encoding.UTF8.GetBytes(Lines(lines)));
        return e;
    }

    private static string Lines(int count)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            sb.Append('L').Append(i).Append("\r\n");
        }
        return sb.ToString();
    }

    [TestMethod]
    public void LoweringTheCapacityTrimsOnTheSpot()
    {
        TerminalEmulator e = EmulatorWithHistory(500, scrollback: 1000);
        Assert.IsGreaterThan(400, e.Screen.ScrollbackCount);

        e.ScrollbackLines = 100;
        Assert.AreEqual(100, e.Screen.ScrollbackCount);
    }

    [TestMethod]
    public void RaisingTheCapacityKeepsEverythingAlreadyThere()
    {
        TerminalEmulator e = EmulatorWithHistory(300, scrollback: 200);
        Assert.AreEqual(200, e.Screen.ScrollbackCount);

        e.ScrollbackLines = 5000;
        Assert.AreEqual(200, e.Screen.ScrollbackCount);
    }

    [TestMethod]
    public void ANegativeCapacityIsClampedRatherThanThrowing()
    {
        TerminalEmulator e = EmulatorWithHistory(50, scrollback: 1000);
        e.ScrollbackLines = -1;

        Assert.AreEqual(0, e.ScrollbackLines);
        Assert.AreEqual(0, e.Screen.ScrollbackCount);
    }

    [TestMethod]
    public void SettingItOnTheAlternateScreenLandsOnTheMainScreen()
    {
        var e = new TerminalEmulator(40, 10, TerminalType.XtermColor256, 1000);
        e.Feed(Encoding.UTF8.GetBytes("\e[?1049h"));
        Assert.IsTrue(e.IsAlternateScreen);

        e.ScrollbackLines = 5000;

        Assert.AreEqual(0, e.Screen.MaxScrollback);
        e.Feed(Encoding.UTF8.GetBytes(Lines(200)));
        Assert.AreEqual(0, e.Screen.ScrollbackCount);

        e.Feed(Encoding.UTF8.GetBytes("\e[?1049l"));
        Assert.IsFalse(e.IsAlternateScreen);
        Assert.AreEqual(5000, e.ScrollbackLines);
        Assert.AreEqual(5000, e.Screen.MaxScrollback);
    }

    [TestMethod]
    public void TheControlReadsBackTheMainScreenValueWhileOnTheAlternateScreen()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ScrollbackLines = 4000 });
        host.FeedText("\e[?1049h");
        Assert.IsTrue(host.Control.IsAlternateScreenActive);
        Assert.AreEqual(4000, host.Control.ScrollbackLines);
    }

    [TestMethod]
    public void ShrinkingPullsTheScrollPositionBackIntoRange()
    {
        using var host = TerminalTestHost.Create();
        host.FeedText(Lines(500));
        host.Control.ScrollOffset = 300;
        Assert.AreEqual(300, host.Control.ScrollOffset);

        host.Control.ScrollbackLines = 50;

        Assert.AreEqual(50, host.Control.MaxScrollOffset);
        Assert.IsLessThanOrEqualTo(host.Control.MaxScrollOffset, host.Control.ScrollOffset);
    }
}
