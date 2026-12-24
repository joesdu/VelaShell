using System.Text;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.OutputRules;
using VelaShell.Core.Ssh;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 输出触发器（自动应答）的判定：只对远端输出、只在主屏、只看光标所在的那一行；本地在敲字时不答；
/// 同一行只答一次；冷却与每分钟上限；改列宽不重答；对端安静之前不答。
/// </summary>
[TestClass]
[TestCategory("OutputRules")]
public sealed class OutputTriggerTests
{
    private const string HostKeyPrompt = "Are you sure you want to continue connecting (yes/no/[fingerprint])? ";

    private static OutputRule YesRule(int cooldown = 1, int perMinute = 6) => new()
    {
        Name = "host key",
        Pattern = @"continue connecting \(yes/no",
        Action = OutputRuleActions.Respond,
        Response = "yes",
        SendEnter = true,
        CooldownSeconds = cooldown,
        MaxPerMinute = perMinute,
    };

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 25, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => Now += by;
    }

    private sealed class Harness : IDisposable
    {
        public Harness(params OutputRule[] rules)
        {
            Control = new VelaTerminalControl
            {
                CursorBlink = false,
                TriggerClock = Clock,
                TriggerQuietDelay = TimeSpan.Zero,
                OutputRules = OutputRuleCompiler.Build(rules, null, null),
            };
            Control.OutputTriggerFired += Hits.Add;
        }

        public VelaTerminalControl Control { get; }
        public ManualClock Clock { get; } = new();
        public List<OutputTriggerHit> Hits { get; } = [];
        public void Remote(string text) => Control.FeedRemote(Encoding.UTF8.GetBytes(text));
        public void Dispose() => Control.Dispose();
    }

    [TestMethod]
    public async Task BridgeFeedsRemoteOutputThroughTheTriggerPath()
    {
        byte[] prompt = Encoding.UTF8.GetBytes(HostKeyPrompt);
        int reads = 0;
        IShellStreamWrapper stream = Substitute.For<IShellStreamWrapper>();
        stream.CanRead.Returns(true);
        stream.CanWrite.Returns(true);
        stream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    prompt.CopyTo(call.ArgAt<byte[]>(0), call.ArgAt<int>(1));
                    return prompt.Length;
                }
                await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(3));
                return 0;
            });

        var dispatcher = new UiDispatcher();
        using var h = new Harness(YesRule());
        h.Control.UiDispatcher = dispatcher;
        await using var bridge = new SshTerminalBridge(h.Control, stream, dispatcher);
        bridge.Start();
        for (int i = 0; i < 500 && h.Hits.Count == 0; i++)
        {
            dispatcher.DrainPending();
            if (h.Hits.Count == 0)
            {
                Thread.Sleep(10);
            }
        }
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void NoRules_NothingFires()
    {
        using var h = new Harness();
        h.Remote(HostKeyPrompt);
        Assert.IsEmpty(h.Hits, "出厂没有任何触发器。");
    }

    [TestMethod]
    public void PromptOnTheCursorLine_IsAnsweredOnce()
    {
        using var h = new Harness(YesRule());
        h.Remote("The authenticity of host 'x' can't be established.\r\n" + HostKeyPrompt);

        OutputTriggerHit hit = h.Hits.Single();
        Assert.AreEqual("host key", hit.RuleName);
        Assert.AreEqual("yes", hit.Response);
        Assert.IsTrue(hit.SendEnter);
        Assert.IsFalse(hit.RateLimited);
        Assert.IsFalse(hit.ForwardToSyncChannel);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        h.Remote("\r" + HostKeyPrompt);
        h.Remote("");
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void OutputThatScrolledPast_IsNeverAnswered()
    {
        using var h = new Harness(YesRule());
        h.Remote(HostKeyPrompt + "\r\nmore log lines\r\n$ ");
        Assert.IsEmpty(h.Hits);
    }

    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";
    private const string D0 = "\e]133;D;0\e\\";

    private static void RunCommand(Harness h, string command)
    {
        h.Remote(A + "user@host:~$ " + B);
        h.Control.WriteTextInput(command);
        h.Control.WriteKeyInput(TerminalKey.Enter, KeyModifiers.None);
        h.Remote(command + "\r\n" + C);
    }

    [TestMethod]
    public void OutputWithoutATrailingNewline_ThenTheShellPromptOnTheSameRow_IsNotAnswered()
    {
        using var h = new Harness(YesRule());
        RunCommand(h, "cat notes.txt");
        h.Remote(HostKeyPrompt + D0 + A + "user@host:~$ " + B);
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void ShellPromptArrivingWhileTheAnswerWaitsForQuiet_CancelsIt()
    {
        using var h = new Harness(YesRule());
        h.Control.TriggerQuietDelay = TimeSpan.FromMilliseconds(300);
        RunCommand(h, "printf '…'");
        h.Remote(HostKeyPrompt);
        Assert.IsTrue(h.Control.HasPendingTriggerForTest, "前提：先像一次真提问那样约好了。");

        h.Remote(D0 + A + "user@host:~$ " + B);
        h.Control.FirePendingTriggerForTest();
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void ProgramPrompt_UnderShellIntegration_IsStillAnswered()
    {
        using var h = new Harness(YesRule());
        RunCommand(h, "ssh host");
        h.Remote("The authenticity of host 'host' can't be established.\r\n" + HostKeyPrompt);
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void RuleAnchoredAtTheEnd_DoesNotMatchAPromptGluedOnWithoutIntegration()
    {
        OutputRule anchored = YesRule();
        anchored.Pattern = @"\(yes/no/\[fingerprint\]\)\? ?$";
        using var h = new Harness(anchored);
        h.Remote("\r\n" + HostKeyPrompt + "user@host:~$ ");
        Assert.IsEmpty(h.Hits);

        h.Remote("\r\n" + HostKeyPrompt);
        Assert.HasCount(1, h.Hits, "真提问停在行尾，照答。");
    }

    [TestMethod]
    public void HostWrittenText_AndPlaybackFeeds_DoNotTrigger()
    {
        using var h = new Harness(YesRule());
        h.Control.Feed(Encoding.UTF8.GetBytes(HostKeyPrompt));
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void LocalEcho_IsNotAnswered()
    {
        using var h = new Harness(YesRule());
        h.Control.LocalEchoEnabled = true;
        h.Control.PeerEchoesInput = false;
        h.Control.WriteTextInput("continue connecting (yes/no");
        h.Remote("");
        h.Remote("\e[0m");
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void RemoteEchoOfWhatTheUserTyped_IsNotAnswered_UntilTheLineIsSubmitted()
    {
        using var h = new Harness(YesRule());
        h.Remote("$ ");
        h.Control.WriteTextInput("echo 'continue connecting (yes/no'");
        h.Remote("echo 'continue connecting (yes/no'");
        Assert.IsEmpty(h.Hits, "用户正在这一行上敲字。");

        h.Control.WriteKeyInput(TerminalKey.Enter, KeyModifiers.None);
        h.Remote("\r\n" + HostKeyPrompt);
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void InputForwardedFromTheSyncChannel_CountsAsTyping()
    {
        using var h = new Harness(YesRule());
        h.Remote("$ ");
        h.Control.NoteForwardedInput("echo 'continue connecting (yes/no'"u8);
        h.Remote("echo 'continue connecting (yes/no'");
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void UserAlreadyAnswering_SuppressesTheTrigger()
    {
        using var h = new Harness(YesRule());
        h.Control.TriggerQuietDelay = TimeSpan.FromMilliseconds(300);
        h.Remote(HostKeyPrompt);
        Assert.IsTrue(h.Control.HasPendingTriggerForTest, "等对端安静。");

        h.Control.WriteTextInput("n");
        h.Control.FirePendingTriggerForTest();
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void AlternateScreen_IsIgnored()
    {
        using var h = new Harness(YesRule());
        h.Remote("\e[?1049h" + HostKeyPrompt);
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void QuietDelay_ABatchThatEndsMidLine_IsNotAnswered()
    {
        using var h = new Harness(YesRule());
        h.Control.TriggerQuietDelay = TimeSpan.FromMilliseconds(300);
        h.Remote("log: " + HostKeyPrompt);
        Assert.IsTrue(h.Control.HasPendingTriggerForTest);

        h.Remote("(quoted from a file)\r\nnext line\r\n");
        h.Control.FirePendingTriggerForTest();
        Assert.IsEmpty(h.Hits);
    }

    [TestMethod]
    public void Cooldown_DefersTheNextAnswer_ItDoesNotDropIt()
    {
        using var h = new Harness(YesRule(cooldown: 5));
        h.Remote(HostKeyPrompt);
        Assert.HasCount(1, h.Hits);

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Remote("yes\r\n" + HostKeyPrompt);
        Assert.HasCount(1, h.Hits, "冷却里不答。");
        Assert.IsTrue(h.Control.HasPendingTriggerForTest, "约到冷却结束。");

        h.Clock.Advance(TimeSpan.FromSeconds(4));
        h.Control.FirePendingTriggerForTest();
        Assert.HasCount(2, h.Hits, "冷却结束后照答，程序不会卡在那里。");
    }

    [TestMethod]
    public void PerMinuteCap_StopsAnswering_AndReportsOnce()
    {
        using var h = new Harness(YesRule(cooldown: 1, perMinute: 2));
        for (int i = 0; i < 4; i++)
        {
            h.Remote("\r\n" + HostKeyPrompt);
            h.Clock.Advance(TimeSpan.FromSeconds(2));
        }

        Assert.HasCount(3, h.Hits);
        Assert.IsFalse(h.Hits[0].RateLimited);
        Assert.IsFalse(h.Hits[1].RateLimited);
        Assert.IsTrue(h.Hits[2].RateLimited, "第三次只报一句到上限，不发送。");

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        h.Remote("\r\n" + HostKeyPrompt);
        Assert.HasCount(4, h.Hits);
        Assert.IsFalse(h.Hits[3].RateLimited);
    }

    [TestMethod]
    public void Resize_DoesNotAnswerTheSamePromptAgain()
    {
        using var h = new Harness(YesRule());
        h.Control.Resize(100, 30);
        h.Remote(HostKeyPrompt);
        Assert.HasCount(1, h.Hits);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        h.Control.Resize(60, 30);
        h.Remote("");
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void Resize_WhileAnAnswerWaitsForTheCooldown_StillAnswersIt()
    {
        using var h = new Harness(YesRule(cooldown: 30));
        h.Remote(HostKeyPrompt);
        Assert.HasCount(1, h.Hits);

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Remote("yes\r\n" + HostKeyPrompt);
        Assert.IsTrue(h.Control.HasPendingTriggerForTest, "前提：约到了冷却结束。");

        h.Control.Resize(60, 30);
        h.Clock.Advance(TimeSpan.FromSeconds(25));
        h.Control.FirePendingTriggerForTest();
        Assert.HasCount(2, h.Hits);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        h.Control.Resize(100, 30);
        h.Remote("");
        Assert.HasCount(2, h.Hits);
    }

    [TestMethod]
    public void Resize_WhileAnAnswerWaitsForQuiet_StillAnswersIt()
    {
        using var h = new Harness(YesRule());
        h.Control.TriggerQuietDelay = TimeSpan.FromMilliseconds(300);
        h.Remote(HostKeyPrompt);
        Assert.IsTrue(h.Control.HasPendingTriggerForTest);

        h.Control.Resize(60, 30);
        h.Control.FirePendingTriggerForTest();
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void ClearedAndAskedAgain_IsANewQuestion()
    {
        using var h = new Harness(YesRule());
        h.Remote(HostKeyPrompt);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        h.Remote("\e[H\e[2J" + HostKeyPrompt);
        Assert.HasCount(2, h.Hits);
    }

    [TestMethod]
    public void WrappedPrompt_IsMatchedAsOneLogicalLine()
    {
        using var h = new Harness(YesRule());
        h.Control.Resize(30, 10);
        h.Remote(HostKeyPrompt);
        Assert.HasCount(1, h.Hits);
    }

    [TestMethod]
    public void BackgroundInput_KeepsTheSelectionAndTheScrolledBackView()
    {
        using var control = new VelaTerminalControl { CursorBlink = false };
        var typed = new List<byte>();
        var sent = new List<byte>();
        control.TypedInput += typed.AddRange;
        control.UserInput += sent.AddRange;
        control.Feed(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 100).Select(i => $"log line {i}\r\n"))));
        control.ShowHit(new BufferSearchHit(10, 0, 10));
        int offset = control.ScrollOffset;
        Assert.IsGreaterThan(0, offset, "前提：视图在回滚里。");
        Assert.AreEqual("log line 1", control.GetSelectedText());

        control.WriteBackgroundInput("yes"u8.ToArray(), submit: true);

        Assert.AreEqual(offset, control.ScrollOffset);
        Assert.AreEqual("log line 1", control.GetSelectedText());
        Assert.AreEqual("yes\r", Encoding.ASCII.GetString([.. typed]));
        Assert.AreEqual("yes\r", Encoding.ASCII.GetString([.. sent]));

        control.WriteTextInput("x");
        Assert.AreEqual(0, control.ScrollOffset);
        Assert.AreEqual("", control.GetSelectedText());
    }

    [TestMethod]
    public void UnchangedRuleSet_KeepsTheBudget()
    {
        OutputRule rule = YesRule(cooldown: 60);
        using var h = new Harness(rule);
        h.Remote(HostKeyPrompt);
        h.Control.OutputRules = OutputRuleCompiler.Build([rule.Clone()], null, null);
        h.Remote("yes\r\n" + HostKeyPrompt);
        Assert.HasCount(1, h.Hits);
    }
}
