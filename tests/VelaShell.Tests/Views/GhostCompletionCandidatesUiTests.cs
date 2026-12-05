using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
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

    [TestMethod]
    public Task TabPriority_SingleGhostOpensAOneItemList_AndWaitsForEnter() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = true;
        h.History.Record("cd aaaaa");
        h.Type("cd a");
        await WaitAsync(() => h.Control.HasGhost);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        h.Key(Key.Tab);
        Assert.IsTrue(h.View.SuggestPopupOpenForTest);
        Assert.HasCount(1, h.Items);
        h.Key(Key.Tab);
        Assert.AreEqual("cd a", h.Tab.InputTracker.CurrentInput);
        h.Key(Key.Enter);
        Assert.AreEqual("cd aaaaa", h.Tab.InputTracker.CurrentInput);
    });

    [TestMethod]
    public Task TabPriority_CyclesWithoutSendingTab_EnterFillsThenNextEnterSubmits() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = true;
        h.History.Record("vela-probe one");
        h.History.Record("vela-probe two");
        h.History.Record("vela-probe three");
        h.Type("vela-p");
        await WaitAsync(() => h.Control.HasGhost);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "自动建议只给行内幽灵,不弹列表。");
        h.Key(Key.Tab);
        Assert.IsTrue(h.View.SuggestPopupOpenForTest);
        int count = h.Items.Length;
        Assert.IsGreaterThanOrEqualTo(3, count);
        Assert.AreEqual(0, h.List.SelectedIndex);
        h.Key(Key.Tab);
        Assert.AreEqual(1, h.List.SelectedIndex);
        Assert.AreEqual("vela-p", h.Tab.InputTracker.CurrentInput);
        for (int i = 0; i < count - 1; i++) h.Key(Key.Tab);
        Assert.AreEqual(0, h.List.SelectedIndex);
        h.Key(Key.Tab, RawInputModifiers.Shift);
        Assert.AreEqual(count - 1, h.List.SelectedIndex);
        string selected = ((CommandSuggestion)h.List.SelectedItem!).Text;
        Assert.AreEqual(selected["vela-p".Length..], h.Control.CurrentGhostRemainder());
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter);
        Assert.AreEqual(selected, h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions, "选择候选只填入,不能执行。");
        h.Control.Feed(Encoding.UTF8.GetBytes(selected["vela-p".Length..]));
        await Task.Delay(140);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "填入后列表不再拦下一次 Enter。");
        h.Key(Key.Enter);
        Assert.AreEqual(1, submissions);
        Assert.AreEqual("", h.Tab.InputTracker.CurrentInput);
    });

    [TestMethod]
    [DataRow(false, "cd a")]
    [DataRow(true, "cd zzzzz")]
    public Task TabWithoutAnEligibleGhostChoice_UsesTheNativeTerminal(bool priority, string input) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = priority;
        h.History.Record("cd aaaaa");
        h.Type(input);
        await Task.Delay(150);
        h.Key(Key.Tab);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "原生 Tab 发送到 shell 后,本机不再猜整行内容。");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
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

    [TestMethod]
    public Task AltEnter_ShowsOnlyHistory_AndContinuesFilteringHistory() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("cd aaaaa");
        h.History.Record("sudo apt update");
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 2);
        Assert.AreEqual(Strings.Get("Svc_CommandHistory"), h.View.FindControl<TextBlock>("SuggestTitle")!.Text);
        Assert.IsTrue(h.Items.All(item => item.Source == Strings.Get("Svc_History")));
        h.Type("cd a");
        await WaitAsync(() => h.Items.Length == 1);
        Assert.AreEqual("cd aaaaa", h.Items[0].Text);
    });

    [TestMethod]
    public Task AmbiguousSudoPrefix_PrefersHistory() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("sudo systemctl restart my-service");
        h.Type("sudo ");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "systemctl restart my-service");
        if (h.View.SuggestPopupOpenForTest)
        {
            Assert.AreEqual(Strings.Get("Svc_History"), h.Items[0].Source);
        }
    });

    [TestMethod]
    public Task EscapeDismissesGhost_EditingAndDeletingRestoresItWithoutLosingTheLine() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.History.Record("cd aaaaa");
        h.Type("cd a");
        await WaitAsync(() => h.Control.HasGhost);
        h.Key(Key.Escape);
        Assert.IsFalse(h.Control.HasGhost);
        Assert.AreEqual("cd a", h.Tab.InputTracker.CurrentInput, "收起幽灵不应把 Esc 发往 shell 而丢失当前行。");
        h.Type("b");
        h.Backspace(1);
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "aaaa");
    });

    /// <summary>
    /// 多条历史命中只给行内幽灵、不弹列表,↑ 仍交给 shell 调历史;开着 Tab 优先时按 Tab 才打开列表。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task MultipleHistoryMatches_StayInline_AndUpStillReachesTheShell(bool tabPriority) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = tabPriority;
        h.History.Record("git status");
        h.History.Record("git stash list");
        h.Type("git st");
        await WaitAsync(() => h.Control.HasGhost);
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "历史候选不自动弹列表。");
        if (tabPriority)
        {
            h.Key(Key.Tab);
            Assert.IsTrue(h.View.SuggestPopupOpenForTest, "Tab 优先时 Tab 打开列表。");
            // 除两条历史外还有内置的常用子命令(git status -s 之类),不按条数断言。
            CollectionAssert.IsSubsetOf(new[] { "git status", "git stash list" }, h.Items.Select(item => item.Text).ToArray());
            h.Key(Key.Escape);
        }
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
