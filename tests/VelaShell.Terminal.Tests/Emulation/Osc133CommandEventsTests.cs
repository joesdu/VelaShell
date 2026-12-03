using System.Text;
using VelaShell.Terminal.Emulation;

namespace VelaShell.Terminal.Tests.Emulation;

/// <summary>
/// OSC 133 的 C / D 对外报事件(全局命令历史靠它补退出码与耗时):
/// C 报「开始」,D 报「结束 + 退出码」,集成不发 D 时由下一个 A 以 null 补报一次。
/// </summary>
[TestClass]
[TestCategory("Emulator")]
public class Osc133CommandEventsTests
{
    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";

    private static string D(int code) => $"\e]133;D;{code}\e\\";

    private static void Feed(TerminalEmulator e, string s) => e.Feed(Encoding.UTF8.GetBytes(s));

    /// <summary>按到达顺序记下事件:"C" 或 "D:退出码"(null 记成 "D:?")。</summary>
    private static (TerminalEmulator Emulator, List<string> Events) Recording()
    {
        var e = new TerminalEmulator(40, 10, TerminalType.XtermColor256);
        var events = new List<string>();
        e.CommandStarted += () => events.Add("C");
        e.CommandFinished += code => events.Add(code is { } c ? $"D:{c}" : "D:?");
        return (e, events);
    }

    [TestMethod]
    public void FullCycle_ReportsStartThenFinishWithExitCode()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        Feed(e, A + "$ " + B + "false\r\n" + C + D(1) + A + "$ " + B);

        Assert.AreSequenceEqual(new[] { "C", "D:1" }, events, "A 在 D 之后到来时命令已经结束,不再补报。");
        Assert.IsFalse(e.IsCommandRunning);
    }

    [TestMethod]
    public void Start_IsReportedWhileTheCommandRuns()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        Feed(e, A + "$ " + B + "sleep 10\r\n" + C);

        Assert.AreSequenceEqual(new[] { "C" }, events);
        Assert.IsTrue(e.IsCommandRunning);
    }

    [TestMethod]
    public void PromptWithoutD_ReportsAnUnknownFinish_Once()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        // 不发 D 的集成:下一个提示符就是上一条的结束,退出码未知。
        Feed(e, A + "$ " + B + "ls\r\n" + C + "out\r\n" + A + "$ " + B);
        // 再来一个 A(重绘提示符):没有在跑的命令,不再补报。
        Feed(e, A + "$ " + B);

        Assert.AreSequenceEqual(new[] { "C", "D:?" }, events);
    }

    [TestMethod]
    public void DWithoutExitCode_ReportsNull()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        Feed(e, A + "$ " + B + "x\r\n" + C + "\e]133;D\e\\");
        Feed(e, A + "$ " + B + "y\r\n" + C + "\e]133;D;aid=7\e\\");

        Assert.AreSequenceEqual(new[] { "C", "D:?", "C", "D:?" }, events, "aid=7 里的 7 不是退出码。");
    }

    [TestMethod]
    public void DWithoutPrecedingC_IsStillReported()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        // bash 的集成每画一次提示符都发 D;$?(空回车也发):事件照报,算不算数由消费者判断。
        Feed(e, D(0) + A + "$ " + B);

        Assert.AreSequenceEqual(new[] { "D:0" }, events);
    }

    [TestMethod]
    public void Osc633_IsTheSameProtocol()
    {
        (TerminalEmulator e, List<string> events) = Recording();

        Feed(e, "\e]633;A\e\\$ \e]633;B\e\\make\r\n\e]633;C\e\\\e]633;D;2\e\\");

        Assert.AreSequenceEqual(new[] { "C", "D:2" }, events);
    }
}
