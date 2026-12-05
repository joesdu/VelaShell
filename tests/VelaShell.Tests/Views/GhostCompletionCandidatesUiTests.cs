using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("CommandSuggest")]
public sealed class GhostCompletionCandidatesUiTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(GhostCompletionCandidatesUiTests).Assembly);

    /// <summary>Tab 始终是 shell 自己的补全:有幽灵时也不被宿主拦下,不弹列表。</summary>
    [TestMethod]
    public Task Tab_WithAGhost_StillGoesToTheShell() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("cd aaaaa");
        h.Type("cd a");
        await WaitAsync(() => h.Control.HasGhost);
        h.Key(Key.Tab);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "原生 Tab 发送到 shell 后,本机不再猜整行内容。");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
    });

    /// <summary>
    /// 有幽灵时 Esc 照常发给 shell(vi 模式进 normal 模式、emacs 模式的 Esc 前缀键),宿主不拦。
    /// </summary>
    [TestMethod]
    public Task Escape_WithOnlyAGhost_GoesToTheShell() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("cd aaaaa");
        h.Type("cd a");
        await WaitAsync(() => h.Control.HasGhost);
        h.Key(Key.Escape);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "Esc 应发往 shell,而不是被幽灵吞掉。");
    });

    /// <summary>
    /// <c>cd </c> 不再列当前目录下的文件夹(目录候选已移除):只按历史给行内幽灵,不弹列表,也不读文件系统。
    /// </summary>
    [TestMethod]
    public Task CdArgument_OnlyOffersHistoryInline_WithoutAnAutomaticList() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("cd projects");
        h.Control.Feed("\x1b]7;file:///work\a"u8.ToArray());
        h.Type("cd p");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "rojects");
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;
        h.Key(Key.Enter);
        Assert.AreEqual("cd p", submitted, "Enter 执行已键入的内容,不强制采用幽灵。");
    });

    /// <summary>Alt+Enter 打开补全列表并随键入刷新;Enter 只填入选中项,不执行。</summary>
    [TestMethod]
    public Task AltEnter_OpensTheList_EnterFillsTheSelectionWithoutSubmitting() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("vela-probe alpha");
        h.History.Record("vela-probe beta");
        h.Type("vela-p");
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length >= 2);
        Assert.IsFalse(h.Control.HasGhost, "列表开着时不再叠画幽灵。");
        h.Type("robe a");
        await WaitAsync(() => h.Items.Length == 1);
        Assert.AreEqual("vela-probe alpha", h.Items[0].Text);
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter);
        Assert.AreEqual("vela-probe alpha", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions, "选择候选只填入,不能执行。");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>
    /// 列表因为没有匹配而关闭后不能自己重新弹出:退格回到能匹配的输入,Enter 执行的仍是用户键入的行。
    /// </summary>
    [TestMethod]
    public Task AltEnterList_ClosedForNoMatches_DoesNotReopenAndHijackEnter() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("vela-probe ps -a");
        h.Type("vela-probe ps");
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        h.Type("x");
        await WaitAsync(() => !h.View.SuggestPopupOpenForTest);
        h.Backspace(1);
        await Task.Delay(200);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "无匹配关掉的列表不应在退格后自己弹回来。");
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;
        h.Key(Key.Enter);
        Assert.AreEqual("vela-probe ps", submitted);
    });

    /// <summary>
    /// 未知态(按过 ↑)下只知道光标前新键入的一段:试探段为空时 Alt+Enter 什么都不列,
    /// 免得把整条候选拼到 shell 召回的那一行后面。
    /// </summary>
    [TestMethod]
    public Task AltEnter_AfterHistoryRecallWithNothingTyped_OffersNothing() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("git status");
        h.Key(Key.Up);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput);
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await Task.Delay(200);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>未知态下列表只给续写试探段的候选,接受时只追加剩余部分。</summary>
    [TestMethod]
    public Task AltEnter_InUnknownState_OnlyOffersAndAppendsContinuations() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("vela-probe alpha");
        h.Key(Key.Up);
        h.Type("vela-p");
        Assert.AreEqual("vela-p", h.Tab.InputTracker.TentativeRun);
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        Assert.IsTrue(h.Items.All(item => item.Text.StartsWith("vela-p", StringComparison.Ordinal)));
        h.Key(Key.Enter);
        Assert.AreEqual("vela-probe alpha", h.Tab.InputTracker.TentativeRun, "只追加剩余部分,不回删也不写整条。");
    });

    [TestMethod]
    public Task AmbiguousSudoPrefix_PrefersHistory() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("sudo systemctl restart my-service");
        h.Type("sudo ");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "systemctl restart my-service");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>多条历史命中只给行内幽灵、不弹列表,↑ 仍交给 shell 调历史。</summary>
    [TestMethod]
    public Task MultipleHistoryMatches_StayInline_AndUpStillReachesTheShell() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("git status");
        h.History.Record("git stash list");
        h.Type("git st");
        await WaitAsync(() => h.Control.HasGhost);
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "历史候选不自动弹列表。");
        h.Key(Key.Up);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "↑ 应发往 shell(调历史),而不是被列表拦下。");
    });

    private static async Task WaitAsync(Func<bool> ready)
    {
        for (int i = 0; i < 300 && !ready(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.IsTrue(ready(), "候选状态未在期限内更新。");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Window _window;
        public VelaTerminalControl Control { get; } = new();
        public CommandHistoryService History { get; } = new(null);
        public TerminalTabViewModel Tab { get; }
        public TerminalTabView View { get; }
        public ListBox List => View.FindControl<ListBox>("SuggestList")!;
        public CommandSuggestion[] Items => List.ItemsSource is IEnumerable<CommandSuggestion> items ? [.. items] : [];

        public Harness()
        {
            IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
            shell.CanRead.Returns(false);
            shell.CanWrite.Returns(true);
            shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            Tab = new TerminalTabViewModel(Control, shell)
            {
                ConnectionStatus = SessionStatus.Connected,
                SuggestionProvider = new CommandSuggestionProvider(History, null)
            };
            var main = new MainWindowViewModel();
            typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, Tab);
            View = new TerminalTabView { DataContext = Tab };
            _window = new Window { Width = 800, Height = 480, DataContext = main, Content = View };
            _window.Show();
            Dispatcher.UIThread.RunJobs();
            Control.Focus();
            Control.Feed("$ "u8.ToArray());
        }

        public void Type(string text)
        {
            Control.WriteTextInput(text);
            Control.Feed(Encoding.UTF8.GetBytes(text));
        }

        public void Backspace(int count)
        {
            Control.WriteInput([.. Enumerable.Repeat((byte)0x7f, count)]);
            Control.Feed(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\b \b", count))));
        }

        public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            _window.KeyPress(key, modifiers, PhysicalKey.None, null);
            _window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        }

        public async ValueTask DisposeAsync()
        {
            _window.Close();
            await Tab.DisposeAsync();
        }
    }
}
