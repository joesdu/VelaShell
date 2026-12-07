using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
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
    private static readonly string[] Names = ["aaa", "aaaa", "aaaaa", "aabbb", "abbbb", "aaabbb"];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task TabPriority_SingleGhostInsertsDirectlyWithoutAList(bool reverse) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        h.Control.TabPrioritizesGhostCompletion = true;
        h.History.Record("cd aaaaa");
        h.Type("cd a");
        await WaitAsync(() => h.Control.HasGhost);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Tab, reverse ? RawInputModifiers.Shift : RawInputModifiers.None);
        Assert.AreEqual("cd aaaaa", h.Tab.InputTracker.CurrentInput);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.AreEqual(0, submissions);
        await Task.Delay(140);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SingleDirectoryCandidate_StaysInlineAndTabInsertsWithoutExecuting(bool narrowAnOpenList) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = true;
        if (narrowAnOpenList)
        {
            h.Type("cd aa");
            await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 5);
            h.Type("ab");
            Assert.IsFalse(h.View.SuggestPopupOpenForTest, "收窄成单项时立即收起列表。");
        }
        else h.Type("cd aaab");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "bb");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.AreEqual("cd aaab", h.Tab.InputTracker.CurrentInput);
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Tab);
        Assert.AreEqual("cd aaabbb", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    [TestMethod]
    public Task TypingFiltersImmediately_AndDeletingRestoresAllDirectoryChoices() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Type("cd a");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 6);
        h.Type("a");
        Assert.HasCount(5, h.Items);
        h.Type("a");
        Assert.HasCount(3, h.Items);
        Assert.IsTrue(h.Items.All(item => item.Text.StartsWith("cd aaa", StringComparison.Ordinal)));
        h.Type("aaaaaaaaaaaa");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
        await Task.Delay(130);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        h.Backspace(14);
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 6);
        Assert.AreEqual("cd a", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(1, h.DirectoryRequests, "逐字符过滤与回删都复用目录快照。");
    });

    [TestMethod]
    public Task TabPriority_CyclesWithoutSendingTab_EnterFillsThenNextEnterSubmits() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Control.TabPrioritizesGhostCompletion = true;
        h.Type("cd a");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 6);
        h.Key(Key.Tab);
        Assert.AreEqual(1, h.List.SelectedIndex);
        Assert.AreEqual("cd a", h.Tab.InputTracker.CurrentInput);
        for (int i = 0; i < 5; i++) h.Key(Key.Tab);
        Assert.AreEqual(0, h.List.SelectedIndex);
        h.Key(Key.Tab, RawInputModifiers.Shift);
        Assert.AreEqual(5, h.List.SelectedIndex);
        string selected = ((CommandSuggestion)h.List.SelectedItem!).Text;
        Assert.AreEqual(selected[4..], h.Control.CurrentGhostRemainder());
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter);
        Assert.AreEqual(selected, h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions, "选择候选只填入,不能执行。");
        h.Control.Feed(Encoding.UTF8.GetBytes(selected[4..]));
        await Task.Delay(140);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest, "采用后不能再次用自动列表拦下一次 Enter。");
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
        h.Type(input);
        await Task.Delay(150);
        h.Key(Key.Tab);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "原生 Tab 发送到 shell 后,本机不再猜整行内容。");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
    });

    [TestMethod]
    public Task IgnoringTheAutomaticList_EnterSubmitsTheTypedCommand() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness();
        h.Type("cd aaa");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Items.Length == 3);
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;
        h.Key(Key.Enter);
        Assert.AreEqual("cd aaa", submitted);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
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
        await WaitAsync(() => !h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "aaaa");
        Assert.AreEqual("cd a", h.Tab.InputTracker.CurrentInput, "仅过滤到单项不自动填入。");
        Assert.AreEqual(0, h.DirectoryRequests, "主动历史入口不能混入文件系统或快捷命令。");
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.Tab.InputTracker.CurrentInput == "cd aaaaa");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    [TestMethod]
    [DataRow("")]
    [DataRow("status")]
    public Task AltEnter_OnlyHistoryMatchInsertsWithoutAListOrEnter(string input) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        h.History.Record("git status");
        if (input.Length > 0) h.Type(input);
        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter, RawInputModifiers.Alt);
        await WaitAsync(() => h.Tab.InputTracker.CurrentInput == "git status");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.AreEqual(0, submissions);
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
        Assert.AreEqual(0, h.DirectoryRequests);
    });

    [TestMethod]
    public Task EscapeDismissesGhost_EditingAndDeletingRestoresItWithoutLosingTheLine() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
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

    [TestMethod]
    public Task LateDirectoryResults_CannotOpenAtAnInteractivePrompt() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Tab.DirectorySuggestions = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            started.TrySetResult(true);
            return response.Task;
        });
        h.Type("cd a");
        await started.Task;
        h.Control.Feed("\r\x1b[2KPassword: cd a"u8.ToArray());
        response.SetResult(Names);
        await Task.Delay(150);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
    });

    [TestMethod]
    public Task InFlightDirectoryResults_DoNotReopenAfterLineCancellation() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Tab.DirectorySuggestions = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            started.TrySetResult(true);
            return response.Task;
        });
        h.Type("cd a");
        await started.Task;
        h.Control.WriteInput([3]);
        h.Control.Feed("^C\r\n$ "u8.ToArray());
        response.SetResult(Names);
        await Task.Delay(150);
        Assert.AreEqual("", h.Tab.InputTracker.CurrentInput);
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.IsFalse(h.Control.HasGhost);
    });

    [TestMethod]
    public Task RemoteDirectorySource_UsesItsSessionAndReportedCwd_ListsNamesOnly() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        ISftpService files = Substitute.For<ISftpService>();
        files.ListSubdirectoryNamesAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(["aaa"]));
        var main = new MainWindowViewModel(sftpService: files);
        h.Tab.SessionId = Guid.NewGuid();
        h.Tab.Profile = new SessionProfile { Name = "remote", ConnectionType = ConnectionType.SSH };
        h.Tab.DirectorySuggestions = main.CreateDirectorySuggestions(h.Tab);
        h.Control.Feed("\x1b]7;file://remote/work\a"u8.ToArray());
        h.Type("cd a");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "aa");
        await files.Received(1).ListSubdirectoryNamesAsync(h.Tab.SessionId, "/work/", Arg.Any<CancellationToken>());
        h.Control.Feed("\x1b]7;file://remote/next\a"u8.ToArray());
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "aa");
        await files.Received(1).ListSubdirectoryNamesAsync(h.Tab.SessionId, "/next/", Arg.Any<CancellationToken>());
        await files.DidNotReceive().ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    });

    /// <summary>
    /// 只有目录候选自动弹列表。多条历史命中照旧只给行内幽灵、不弹列表,↑ 仍交给 shell 调历史;
    /// 开着 Tab 优先时按 Tab 才打开列表。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task MultipleHistoryMatches_StayInline_AndUpStillReachesTheShell(bool tabPriority) => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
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

    /// <summary>
    /// 本地终端的目录上报来自终端输出,任何打印出来的内容都能伪造:主机不是本机(嵌套 ssh 的对端在报)或是网络路径时,
    /// 不枚举本机目录。同一个本机目录以本机身份上报时照常补全,作为对照。
    /// </summary>
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public Task LocalTerminal_EnumeratesOnlyDirectoriesReportedByThisMachine(bool localHost, bool expectSuggestion) => Session.RunOnUiAsync(async () =>
    {
        string root = Path.Combine(Path.GetTempPath(), "vela-cdlocal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "alpha"));
        try
        {
            await using var h = new Harness(directories: false);
            h.Tab.LocalShell = new LocalShellInfo("bash", "Bash", "bash");
            h.Tab.DirectorySuggestions = new MainWindowViewModel().CreateDirectorySuggestions(h.Tab);
            string path = root.Replace('\\', '/');
            string uriPath = path.StartsWith('/') ? path : "/" + path;
            string host = localHost ? "" : "other-host.invalid";
            h.Control.Feed(Encoding.UTF8.GetBytes(((char)0x1b) + "]7;file://" + host + uriPath + ((char)0x07)));
            h.Type("cd al");
            if (expectSuggestion)
            {
                await WaitAsync(() => h.Control.CurrentGhostRemainder() == "pha");
            }
            else
            {
                await Task.Delay(400);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(h.Control.CurrentGhostRemainder(), "别的主机报来的路径不在本机,不能拿它枚举本机目录。");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
        public CommandSuggestion[] Items => List.ItemsSource is IEnumerable<CommandSuggestion> items
            ? items.ToArray() : [];
        public int DirectoryRequests { get; private set; }

        public Harness(bool directories = true)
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
            if (directories)
                Tab.DirectorySuggestions = new DirectorySuggestionProvider(() => "/work", (_, _) =>
                {
                    DirectoryRequests++;
                    return Task.FromResult<IReadOnlyList<string>>(Names);
                });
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
            Control.WriteInput(Enumerable.Repeat((byte)0x7f, count).ToArray());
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
