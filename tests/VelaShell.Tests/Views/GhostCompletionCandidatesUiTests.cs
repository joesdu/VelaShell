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
    public Task TabPriority_SingleGhostOpensAOneItemList_AndWaitsForEnter() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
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
        await WaitAsync(() => h.Items.Length == 1);
        Assert.AreEqual("cd aaaaa", h.Items[0].Text);
        Assert.AreEqual(0, h.DirectoryRequests, "主动历史入口不能混入文件系统或快捷命令。");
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
    public Task RemoteDirectorySource_UsesItsSessionAndReportedCwd_ExcludesFiles() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(directories: false);
        ISftpService files = Substitute.For<ISftpService>();
        files.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<RemoteFileInfo>
            {
                Entry("aaa", true), Entry("a.txt", false)
            }));
        var main = new MainWindowViewModel(sftpService: files);
        h.Tab.SessionId = Guid.NewGuid();
        h.Tab.Profile = new SessionProfile { Name = "remote", ConnectionType = ConnectionType.SSH };
        h.Tab.DirectorySuggestions = main.CreateDirectorySuggestions(h.Tab);
        h.Control.Feed("\x1b]7;file://remote/work\a"u8.ToArray());
        h.Type("cd a");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "aa");
        await files.Received(1).ListDirectoryAsync(h.Tab.SessionId, "/work/", Arg.Any<CancellationToken>());
        h.Control.Feed("\x1b]7;file://remote/next\a"u8.ToArray());
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "aa");
        await files.Received(1).ListDirectoryAsync(h.Tab.SessionId, "/next/", Arg.Any<CancellationToken>());

        static RemoteFileInfo Entry(string name, bool directory) => new()
        {
            Name = name, FullPath = "/work/" + name, IsDirectory = directory, Size = 0,
            Permissions = "", Owner = "", Group = "", LastModified = DateTime.UtcNow
        };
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
