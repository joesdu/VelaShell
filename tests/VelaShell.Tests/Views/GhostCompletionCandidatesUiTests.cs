using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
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
    /// 没有目录来源(功能关着、标签不是本地 / SSH 终端)时,<c>cd </c> 只按历史给行内幽灵,不弹列表。
    /// </summary>
    [TestMethod]
    public Task CdArgument_WithoutADirectorySource_OnlyOffersHistoryInline() => Session.RunOnUiAsync(async () =>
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

    // ---- cd 目录候选(VS Code 终端补全的做法) ----

    /// <summary>敲下 <c>cd </c> 就列出当前目录下的文件夹;Tab 填入高亮项(带分隔符),紧接着列出下一层。</summary>
    [TestMethod]
    public Task CdArgument_ListsFoldersAutomatically_TabFillsAndListsTheNextLevel() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["gamma", "alpha", "beta"], ["/work/alpha/"] = ["two", "one"] });
        h.Report("/work");
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 3);
        Assert.AreSequenceEqual(["alpha/", "beta/", "gamma/"], [.. h.Items.Select(item => item.DisplayText)]);
        Assert.AreEqual("alpha/", h.Control.CurrentGhostRemainder(), "高亮项同时画成行内幽灵");

        h.Key(Key.Tab);
        Assert.AreEqual("cd alpha/", h.Tab.InputTracker.CurrentInput, "Tab 只填入,带上分隔符");
        h.Control.Feed("alpha/"u8.ToArray());
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 2);
        Assert.AreSequenceEqual(["cd alpha/one/", "cd alpha/two/"], [.. h.Items.Select(item => item.Text)]);
    });

    /// <summary>同一目录里继续键入只在内存里收窄,列表原地刷新、不关不开(没有闪烁),也不重新列目录。</summary>
    [TestMethod]
    public Task TypingInTheSameFolder_NarrowsInPlace_WithoutRelisting() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["alpha", "banana", "beta"] });
        h.Report("/work");
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 3);
        int closed = 0;
        h.Popup.Closed += (_, _) => closed++;

        h.Type("b");

        Assert.IsTrue(h.View.SuggestPopupOpenForTest);
        Assert.AreSequenceEqual(["cd banana/", "cd beta/"], [.. h.Items.Select(item => item.Text)]);
        Assert.AreEqual(0, closed, "收窄时弹层不关");
        Assert.AreEqual(1, h.Listings, "同一目录只列一次");
    });

    /// <summary>没在列表里选过时 ↑ 仍是 shell 的历史(VS Code 的 upArrowNavigatesHistory),列表收起。</summary>
    [TestMethod]
    public Task UpWithoutChoosing_GoesToTheShell() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["banana", "beta"] });
        h.Report("/work");
        h.Type("cd b");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);

        h.Key(Key.Up);

        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "↑ 发往 shell 调历史");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>没在列表里选过时 Enter 执行自己键入的行,不强制采用候选。</summary>
    [TestMethod]
    public Task EnterWithoutChoosing_RunsWhatWasTyped() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["banana", "beta"] });
        h.Report("/work");
        h.Type("cd b");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;

        h.Key(Key.Enter);

        Assert.AreEqual("cd b", submitted);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>↓ 选过之后 Enter 填入那一项(不执行),幽灵跟着高亮项走。</summary>
    [TestMethod]
    public Task DownThenEnter_FillsTheChosenFolderWithoutRunning() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["banana", "beta"] });
        h.Report("/work");
        h.Type("cd b");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;

        h.Key(Key.Down);
        Assert.AreEqual("eta/", h.Control.CurrentGhostRemainder());
        h.Key(Key.Enter);

        Assert.AreEqual("cd beta/", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions);
    });

    /// <summary>Esc 只收起列表,不发给 shell;同一输入上不再自己弹回来。</summary>
    [TestMethod]
    public Task Escape_ClosesTheList() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["banana", "beta"] });
        h.Report("/work");
        h.Type("cd b");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);

        h.Key(Key.Escape);

        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
        Assert.AreEqual("cd b", h.Tab.InputTracker.CurrentInput, "Esc 被列表收起用掉了,没有发往 shell");
    });

    /// <summary>只有一个候选时只画幽灵、不弹列表;Tab 照常交给 shell(shell 补出来的是同一个目录)。</summary>
    [TestMethod]
    public Task SingleCandidate_IsOnlyAGhost_AndTabStaysWithTheShell() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["alpha", "beta"] });
        h.Report("/work");
        h.Type("cd a");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "lpha/");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);

        h.Key(Key.Tab);

        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "Tab 发往 shell");
    });

    /// <summary>当前目录里没有匹配的文件夹:退回命令历史的幽灵。</summary>
    [TestMethod]
    public Task NoMatchingFolder_FallsBackToHistory() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["alpha"] });
        h.History.Record("cd zebra-place");
        h.Report("/work");
        h.Type("cd z");

        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "ebra-place");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>回车之后没有新的目录上报(ssh 进了别的机器、进了 REPL):不列目录,退回命令历史。</summary>
    [TestMethod]
    public Task AfterEnterWithoutANewReport_NoFoldersAreListed() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.UseDirectories(new() { ["/work/"] = ["alpha", "beta"] });
        h.Report("/work");
        h.Type("ssh db-01");
        h.Key(Key.Enter);

        h.Type("cd ");
        await Task.Delay(200);
        Dispatcher.UIThread.RunJobs();

        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.AreEqual(0, h.Listings);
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
        public Popup Popup => View.FindControl<Popup>("SuggestPopup")!;
        public int Listings => Volatile.Read(ref _listings);
        private int _listings;

        /// <summary>给标签配上目录候选:按 shell 上报的目录(POSIX)从内存里的表列子目录,记下列了几次。</summary>
        public void UseDirectories(Dictionary<string, string[]> directories) =>
            Tab.DirectorySuggestions = new DirectorySuggestionProvider(
                () => Tab.DirectoryCompletionWorkingDirectory is { } cwd
                    ? new(cwd, DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: false)
                    : null,
                (parent, _, _) =>
                {
                    Interlocked.Increment(ref _listings);
                    return Task.FromResult(new RemoteSubdirectoryNames(
                        directories.TryGetValue(parent, out string[]? names) ? names : [], false));
                });

        /// <summary>登录 shell 报一次当前目录(OSC 7,主机 box)。</summary>
        public void Report(string path) => Control.Feed(Encoding.UTF8.GetBytes($"\x1b]7;file://box{path}\a"));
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
