using System.Text;
using Avalonia.Controls;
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
public sealed class DirectoryCompletionUiTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DirectoryCompletionUiTests).Assembly);

    /// <summary>
    /// 输入 <c>cd </c> 同时呈现行内 Ghost 与被动预览浮层;按 → 接受 Ghost 自动续写尾斜杠并钻入下一层目录。
    /// </summary>
    [TestMethod]
    public Task Cd_ShowsInlineGhostAndPassivePreview_RightAcceptsAndChainsToNextLevel() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(new Dictionary<string, string[]>
        {
            ["/srv"] = ["app", "logs", "nginx"],
            ["/srv/app"] = ["releases", "shared"],
        });

        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "app/");

        Assert.IsTrue(h.View.SuggestPassivePreviewForTest, "默认自动弹出的目录列表必须是被动预览态");
        Assert.AreEqual(-1, h.List.SelectedIndex, "被动预览态不抢高亮焦点");
        Assert.AreSequenceEqual(["cd app/", "cd logs/", "cd nginx/"], h.Items.Select(x => x.Text).ToArray());

        // 按 Right 接受幽灵文本 → 自动写入 "app/" 并直接衔接下一层 "/srv/app" 的候选与幽灵。
        h.Key(Key.Right);
        h.Control.Feed("app/"u8.ToArray());
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "releases/");

        Assert.AreEqual("cd app/", h.Tab.InputTracker.CurrentInput);
        Assert.IsTrue(h.View.SuggestPopupOpenForTest);
        Assert.AreSequenceEqual(["cd app/releases/", "cd app/shared/"], h.Items.Select(x => x.Text).ToArray());
    });

    /// <summary>
    /// 被动预览态零抢键:↑ 仍交给 shell 调历史、Enter 仍执行已键入行、Tab 与 Esc 仍原样发往 shell。
    /// </summary>
    [TestMethod]
    public Task PassivePreview_DoesNotHijackUpEnterTabOrEsc() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(new Dictionary<string, string[]>
        {
            ["/srv"] = ["alpha", "beta"],
        });

        // 1) ↑ 交给 shell
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.View.SuggestPassivePreviewForTest);
        h.Key(Key.Up);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "↑ 必须原样交给 shell(进入未知态)");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);

        // 重置到新提示符
        h.ResetPrompt("/srv");

        // 2) Enter 执行用户自己键入的 "cd a",不强塞 "cd alpha/"
        h.Type("cd a");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "lpha/");
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;
        h.Key(Key.Enter);
        Assert.AreEqual("cd a", submitted, "被动预览态下 Enter 必须执行用户已输入的内容");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);

        // 3) Tab 交给 shell
        h.ResetPrompt("/srv");
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        h.Key(Key.Tab);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "Tab 必须始终交给 shell 原生补全");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);

        // 4) Esc 交给 shell(vi 模式 / Emacs Esc 前缀不受影响)
        h.ResetPrompt("/srv");
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        h.Key(Key.Escape);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "被动预览态下 Esc 必须发给 shell");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    /// <summary>
    /// 在被动预览态按 <c>Alt+Enter</c> 一键切入主动选择态:此后 ↓ 选择第二项、Enter 填入不执行。
    /// </summary>
    [TestMethod]
    public Task AltEnter_PromotesPassivePreviewToActiveSelection_EnterFillsSelectedDirectory() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(new Dictionary<string, string[]>
        {
            ["/srv"] = ["alpha", "beta", "gamma"],
        });

        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.View.SuggestPassivePreviewForTest);

        h.Key(Key.Enter, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPassivePreviewForTest, "Alt+Enter 应将预览升格为主动选择态");
        Assert.AreEqual(0, h.List.SelectedIndex);
        Assert.IsFalse(h.Control.HasGhost, "主动选择态下不叠画幽灵");

        h.Key(Key.Down);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(1, h.List.SelectedIndex);

        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual("cd beta/", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions, "选择目录项只填入,不能直接提交执行");
    });

    /// <summary>关闭设置开关后不再触发目录候选与自动预览。</summary>
    [TestMethod]
    public Task DisabledSetting_SkipsDirectoryPreviewAndFallsBackToHistoryGhost() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(new Dictionary<string, string[]>
        {
            ["/srv"] = ["alpha", "beta"],
        });
        h.Tab.DirectorySuggestionsEnabled = false;
        h.History.Record("cd projects");

        h.Type("cd p");
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "rojects");
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
    });

    private static async Task WaitAsync(Func<bool> ready)
    {
        for (int i = 0; i < 300 && !ready(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.IsTrue(ready(), "目录补全状态未在期限内更新。");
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

        public Harness(IReadOnlyDictionary<string, string[]> tree)
        {
            Guid sessionId = Guid.NewGuid();
            IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
            shell.CanRead.Returns(false);
            shell.CanWrite.Returns(true);
            shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);

            ISftpService sftp = Substitute.For<ISftpService>();
            sftp.HasConnectedClient(sessionId).Returns(true);
            sftp.TryListSubdirectoryNamesIfConnectedAsync(
                    sessionId,
                    Arg.Any<string>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    string path = call.ArgAt<string>(1);
                    return Task.FromResult<RemoteDirectoryListResult?>(
                        tree.TryGetValue(path, out string[]? dirs) ? new(dirs, false) : new([], false));
                });

            var directoryCompletion = new DirectoryCompletionService(null, sftp);
            Tab = new TerminalTabViewModel(Control, shell)
            {
                SessionId = sessionId,
                RemoteShellKind = RemoteShellKind.Bash,
                RemoteHostName = "web01",
                ConnectionStatus = SessionStatus.Connected,
                SuggestionProvider = new CommandSuggestionProvider(History, null),
                DirectoryCompletion = directoryCompletion,
                DirectorySuggestionsEnabled = true,
            };

            var main = new MainWindowViewModel();
            typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, Tab);
            View = new TerminalTabView { DataContext = Tab };
            _window = new Window { Width = 800, Height = 480, DataContext = main, Content = View };
            _window.Show();
            Dispatcher.UIThread.RunJobs();
            Control.Focus();
            ResetPrompt("/srv");
        }

        public void ResetPrompt(string cwd)
        {
            Control.WriteInput([0x03]); // Ctrl+C 复位输入跟踪器到确定空行
            Control.Feed(Encoding.UTF8.GetBytes($"\r\n\x1b]7;file://web01{cwd}\a$ "));
            Dispatcher.UIThread.RunJobs();
        }

        public void Type(string text)
        {
            Control.WriteTextInput(text);
            Control.Feed(Encoding.UTF8.GetBytes(text));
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
