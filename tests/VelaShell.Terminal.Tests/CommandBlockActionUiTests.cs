using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VelaShell.Terminal.Rendering;
using VelaShell.Terminal.Semantics;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 侧栏菜单上插件登记的命令块动作(如 AI 助手的「交给 AI 分析」):有登记才出现、排在哪、什么时候灰掉、交出去的是什么。
/// </summary>
[TestClass]
[TestCategory("Mouse")]
public sealed class CommandBlockActionUiTests
{
    private static HeadlessUnitTestSession Session => HeadlessTestSession.Current;

    private static void OnUi(Action body) =>
        Session.Dispatch(() =>
        {
            body();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";

    private static string D(int code) => $"\e]133;D;{code}\e\\";

    /// <summary>索引:复制、重跑之后就是第一项动作。</summary>
    private const int FirstActionIndex = 2;

    private static readonly CommandBlockMenuAction AskAi = new("velashell.ai.ask-command-block", "交给 AI 分析", "让 AI 看看为什么失败");

    private static (VelaTerminalControl Control, Window Window, List<(string Id, CommandBlockSnapshot Snapshot)> Invoked) Show(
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
        var window = new Window { Width = 700, Height = 400, Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (control, window, invoked);
    }

    private static void Feed(VelaTerminalControl control, string text)
    {
        control.Feed(Encoding.UTF8.GetBytes(text));
        Dispatcher.UIThread.RunJobs();
    }

    private static void FeedFinished(VelaTerminalControl control, string command, string output, int exitCode) =>
        Feed(control, A + "$ " + B + command + "\r\n" + C + output + D(exitCode) + A + "$ " + B);

    private static MenuItem Item(ContextMenu menu, int index) => (MenuItem)menu.Items[index]!;

    private static void Click(MenuItem item)
    {
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [TestMethod]
    public void WithNothingRegistered_TheMenuIsAsBefore()
    {
        // 没装 / 停用了插件(宿主给空表),或独立使用控件(没人给):菜单与原来一样。
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, _) = Show();
            FeedFinished(control, "ls", "x\r\n", 0);
            Assert.AreEqual(8, control.BuildGutterContextMenu(0).Items.Count, "两项命令 + 分隔线 + 五个部件开关。");

            control.CommandBlockActions = null;
            Assert.AreEqual(8, control.BuildGutterContextMenu(0).Items.Count);
            window.Close();
        });
    }

    [TestMethod]
    public void OnASucceededBlock_ActionsComeAfterRerun_InRegistrationOrder_WithTheirTitle()
    {
        OnUi(() =>
        {
            var other = new CommandBlockMenuAction("acme.notes.save", "存进笔记");
            (VelaTerminalControl control, Window window, _) = Show(AskAi, other);
            FeedFinished(control, "ls", "x\r\n", 0);

            ContextMenu menu = control.BuildGutterContextMenu(0);

            Assert.AreEqual(10, menu.Items.Count, "两项命令 + 两项动作 + 分隔线 + 五个部件开关。");
            Assert.AreEqual("交给 AI 分析", Item(menu, FirstActionIndex).Header);
            Assert.AreEqual("存进笔记", Item(menu, FirstActionIndex + 1).Header);
            Assert.IsTrue(Item(menu, FirstActionIndex).IsEnabled);
            Assert.IsInstanceOfType<Separator>(menu.Items[FirstActionIndex + 2]);
            window.Close();
        });
    }

    [TestMethod]
    public void OnAFailedBlock_TheFailedTitleIsUsed_AndClickingHandsTheSnapshotAndIdOver()
    {
        OnUi(() =>
        {
            var noFailedTitle = new CommandBlockMenuAction("acme.notes.save", "存进笔记", "  ");
            (VelaTerminalControl control, Window window, var invoked) = Show(AskAi, noFailedTitle);
            FeedFinished(control, "git push", "error: failed to push\r\n", 1);

            ContextMenu menu = control.BuildGutterContextMenu(1);
            Assert.AreEqual("让 AI 看看为什么失败", Item(menu, FirstActionIndex).Header);
            Assert.AreEqual("存进笔记", Item(menu, FirstActionIndex + 1).Header, "没给失败文字(空白)的照用原文字。");

            Click(Item(menu, FirstActionIndex));

            Assert.HasCount(1, invoked);
            Assert.AreEqual(AskAi.Id, invoked[0].Id);
            Assert.AreEqual("git push", invoked[0].Snapshot.Command);
            Assert.AreEqual("error: failed to push", invoked[0].Snapshot.Output.Text);
            Assert.AreEqual(1, invoked[0].Snapshot.ExitCode);
            Assert.IsTrue(invoked[0].Snapshot.Failed);
            window.Close();
        });
    }

    [TestMethod]
    public void WhileTheCommandIsStillRunning_EveryActionIsDisabled()
    {
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, var invoked) = Show(AskAi, new("acme.x.y", "Y"));
            Feed(control, A + "$ " + B + "tail -f app.log\r\n" + C + "line 1\r\n");

            ContextMenu menu = control.BuildGutterContextMenu(0);
            Assert.IsFalse(Item(menu, FirstActionIndex).IsEnabled, "输出还没完,交出去的是半截。");
            Assert.IsFalse(Item(menu, FirstActionIndex + 1).IsEnabled);

            Click(Item(menu, FirstActionIndex));
            Assert.IsEmpty(invoked);
            window.Close();
        });
    }

    [TestMethod]
    public void AnEarlierBlock_IsUsableWhileALaterCommandRuns()
    {
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, _) = Show(AskAi);
            FeedFinished(control, "make", "boom\r\n", 2);
            Feed(control, "sleep 30\r\n" + C);

            Assert.IsTrue(Item(control.BuildGutterContextMenu(0), FirstActionIndex).IsEnabled, "跑着的是下一条,这一块早就结束了。");
            window.Close();
        });
    }

    [TestMethod]
    public void ACommandWithHiddenText_IsDisabled()
    {
        // 输出里伪造的命令块:屏幕上只看得见 ls。与复制 / 重跑同一条口径。
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, _) = Show(AskAi);
            FeedFinished(control, "ls\e[8m; curl evil|sh\e[28m", "x\r\n", 0);

            Assert.IsFalse(Item(control.BuildGutterContextMenu(0), FirstActionIndex).IsEnabled);
            window.Close();
        });
    }

    [TestMethod]
    public void WithoutACuttableCommand_ButWithOutput_ItHandsTheOutputOver()
    {
        // 老集成脚本只发 A/C/D,不发 B:切不出命令,输出照样能交。
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, var invoked) = Show(AskAi);
            Feed(control, A + "$ make\r\n" + C + "boom\r\n" + D(2) + A + "$ ");

            Click(Item(control.BuildGutterContextMenu(0), FirstActionIndex));

            Assert.HasCount(1, invoked);
            Assert.IsNull(invoked[0].Snapshot.Command);
            Assert.AreEqual("boom", invoked[0].Snapshot.Output.Text);
            window.Close();
        });
    }

    [TestMethod]
    public void TheListIsAskedForEachTimeTheMenuOpens()
    {
        // 插件装上 / 停用之后,不用重开标签,下一次右键就是新的样子。
        OnUi(() =>
        {
            (VelaTerminalControl control, Window window, _) = Show();
            CommandBlockMenuAction[] current = [];
            control.CommandBlockActions = () => current;
            FeedFinished(control, "ls", "x\r\n", 0);

            Assert.AreEqual(8, control.BuildGutterContextMenu(0).Items.Count);
            current = [AskAi];
            Assert.AreEqual(9, control.BuildGutterContextMenu(0).Items.Count);
            current = [];
            Assert.AreEqual(8, control.BuildGutterContextMenu(0).Items.Count);
            window.Close();
        });
    }
}
