using System.Text;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>Issue #212：Alt+滚轮在终端本地回滚区中快速滚动。</summary>
[TestClass]
[TestCategory("Input")]
public sealed class FastWheelScrollTests
{
    [TestMethod]
    public void AltWheel_ScrollsFiveTimesFartherThanPlainWheel()
    {
        using var host = TerminalTestHost.Create();
        var output = new StringBuilder();
        for (int i = 0; i < 100; i++)
        {
            output.Append("line-").Append(i).Append("\r\n");
        }
        host.FeedText(output.ToString());
        Assert.IsGreaterThanOrEqualTo(15, host.Control.MaxScrollOffset);

        host.Wheel(100f, 100f, 1, KeyModifiers.None);
        int plain = host.Control.ScrollOffset;

        host.Control.ScrollOffset = 0;
        host.Wheel(100f, 100f, 1, KeyModifiers.Alt);
        int fast = host.Control.ScrollOffset;

        Assert.AreEqual(3, plain);
        Assert.AreEqual(15, fast);
    }
}
