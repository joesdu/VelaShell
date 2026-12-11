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
    /// 目录浮层键位契约与同行重输恢复:
    /// 1) 初始预览态下按 ↓ / ↑ 直接在列表里选行,Enter 填入并退回未选行态衔接下一层;
    /// 2) 未选行时直接按 Enter 执行用户已输入的行,不强塞候选;
    /// 3) Tab 始终交给 shell 原生补全;
    /// 4) Esc 仅收起列表(不打入未知态),且无论 Esc 还是按过 Tab 进未知态,在同行删掉 <c>cd </c> 重输都会立即重新弹出。
    /// </summary>
    [TestMethod]
    public Task DirectoryPopup_SupportsArrowSelection_PreservesUnselectedEnterAndTab_AndReopensAfterDelete() => Session.RunOnUiAsync(async () =>
    {
        await using var h = new Harness(new Dictionary<string, string[]>
        {
            ["/srv"] = ["alpha", "beta"],
            ["/srv/beta"] = ["sub1", "sub2"],
        });

        // 1) ↓ 直接在列表里选首项,再按 ↓ 选第二项,Enter 填入 "cd beta/"(不执行)并自动衔接到下一层
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.View.SuggestPassivePreviewForTest);
        h.Key(Key.Down);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPassivePreviewForTest, "按 ↓ 应直接进入列表选择态");
        Assert.AreEqual(0, h.List.SelectedIndex);
        Assert.IsFalse(h.Control.HasGhost);

        h.Key(Key.Down);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(1, h.List.SelectedIndex);

        int submissions = 0;
        h.Tab.InputTracker.CommandSubmitted += _ => submissions++;
        h.Key(Key.Enter);
        h.Control.Feed("beta/"u8.ToArray());
        await WaitAsync(() => h.Control.CurrentGhostRemainder() == "sub1/");
        Assert.AreEqual("cd beta/", h.Tab.InputTracker.CurrentInput);
        Assert.AreEqual(0, submissions, "选中行后 Enter 只填入不提交");
        Assert.IsTrue(h.View.SuggestPassivePreviewForTest, "填入后退回未选行态,再按 Enter 即可执行");

        // 2) 未选行时 Enter 执行用户已输入的行
        h.ResetPrompt("/srv");
        h.Type("cd a");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "lpha/");
        string? submitted = null;
        h.Tab.InputTracker.CommandSubmitted += value => submitted = value;
        h.Key(Key.Enter);
        Assert.AreEqual("cd a", submitted, "未按方向键选行时 Enter 必须执行用户已输入的内容");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);

        // 3) Esc 仅收起弹层(不打入未知态),退格删除 "cd " 后在同行重输 "cd " 立即重新弹出
        h.ResetPrompt("/srv");
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest);
        h.Key(Key.Escape);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        Assert.AreEqual("cd ", h.Tab.InputTracker.CurrentInput, "Esc 收起目录列表不应把输入跟踪器打进未知态");

        h.Control.WriteInput([0x7f, 0x7f, 0x7f]);
        h.Control.Feed("\b\x1b[K\b\x1b[K\b\x1b[K"u8.ToArray());
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "alpha/");

        // 4) Tab 始终交给 shell(进入未知态),随后在同行删空并重输 "cd " 仍能自动恢复弹出,无需另起一行
        h.Key(Key.Tab);
        Assert.IsNull(h.Tab.InputTracker.CurrentInput, "Tab 必须始终交给 shell 原生补全");
        Assert.IsFalse(h.View.SuggestPopupOpenForTest);
        h.Control.WriteInput([0x7f, 0x7f, 0x7f]);
        h.Control.Feed("\r\x1b[2K$ "u8.ToArray());
        h.Type("cd ");
        await WaitAsync(() => h.View.SuggestPopupOpenForTest && h.Control.CurrentGhostRemainder() == "alpha/");

        // 5) 未知态下若光标前是其他命令(如 "echo foo cd "),绝不误弹目录列表
        Assert.IsTrue(TerminalTabView.IsTentativeAtPromptStart("root@vps:~# cd ", "cd "));
        Assert.IsFalse(TerminalTabView.IsTentativeAtPromptStart("root@vps:~# echo foo cd ", "cd "));
        Assert.IsFalse(TerminalTabView.IsTentativeAtPromptStart("root@vps:~# echo $cd ", "cd "), "召回行末尾的 $ 不是提示符");
        Assert.IsTrue(TerminalTabView.IsTentativeAtPromptStart(@"C:\Work>cd ", "cd "), "CMD 提示符与输入之间惯例无空格");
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

    /// <summary>
    /// Windows 本地 PowerShell 默认不发 OSC 9;9:应靠初始化目录 + 提示符路径提取列出真实本机目录,
    /// 支持小写输入(如 <c>cd de</c> → 幽灵 <c>sktop\</c>)、ConPTY 光标右移空格对齐,以及 <c>Alt+Enter</c> 列出真实目录而非纯历史;
    /// 且当前台存在子进程(如 <c>ssh.exe</c>)时暂停本机目录枚举。
    /// </summary>
    [TestMethod]
    public Task LocalPowerShell_WithoutOsc_ListsRealDirs_SupportsLowercaseGhostAndConPtySpace_AndPausesWithChild() => Session.RunOnUiAsync(async () =>
    {
        var tree = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Work"] = ["Desktop", "Documents", "VelaShell"],
            [@"G:\velashell-labs"] = ["VelaShell", "velashell-docs"],
        };
        bool hasForegroundChild = false;
        var directoryCompletion = new DirectoryCompletionService(
            sshConnections: null,
            sftpService: null,
            localEnumeratorOverride: (path, _, _) => Task.FromResult<RemoteDirectoryListResult?>(
                tree.TryGetValue(path, out string[]? dirs) ? new(dirs, false) : new([], false)),
            isLocalDriveAllowedOverride: _ => true);

        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        shell.TryQueryLocalProcessContext().Returns(_ => new LocalProcessContext(null, hasForegroundChild));

        var history = new CommandHistoryService(null);
        history.Record("cd /some/old/history");

        await using var tab = new TerminalTabViewModel(control, shell)
        {
            LocalShell = new LocalShellInfo("pwsh", "PowerShell", "pwsh.exe -NoLogo"),
            ConnectionStatus = SessionStatus.Connected,
            SuggestionProvider = new CommandSuggestionProvider(history, null),
            DirectoryCompletion = directoryCompletion,
            DirectorySuggestionsEnabled = true,
        };
        tab.InitializeLocalWorkingDirectory(@"C:\Work");

        var main = new MainWindowViewModel();
        typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
        var view = new TerminalTabView { DataContext = tab };
        var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        control.Focus();

        try
        {
            // 1) ConPTY 风格回显:输入 "cd ",屏幕写出 "PS C:\Work> cd" 后用 CSI 1 C 右移 1 格跳过空格(单元格 Rune==0)
            control.Feed(@"PS C:\Work> "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd\x1b[1C"u8.ToArray());
            await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == @"Desktop\");
            ListBox list = view.FindControl<ListBox>("SuggestList")!;
            CommandSuggestion[] items = list.ItemsSource is IEnumerable<CommandSuggestion> src ? [.. src] : [];
            Assert.AreSequenceEqual([@"cd Desktop\", @"cd Documents\", @"cd VelaShell\"], items.Select(x => x.Text).ToArray());

            // 2) 小写前缀 "cd de" 在 Windows 下仍显示幽灵 "sktop\"
            control.WriteTextInput("de");
            control.Feed("de"u8.ToArray());
            await WaitAsync(() => control.CurrentGhostRemainder() == @"sktop\");

            // 3) Alt+Enter 应列出真实目录,而不是退回旧历史
            window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(view.SuggestPassivePreviewForTest);
            CommandSuggestion[] activeItems = list.ItemsSource is IEnumerable<CommandSuggestion> activeSrc ? [.. activeSrc] : [];
            Assert.AreSequenceEqual([@"cd Desktop\"], activeItems.Select(x => x.Text).ToArray());

            // 4) 切目录后提示符变为 "PS G:\velashell-labs> "(无任何 OSC 9;9),直接从提示符提取实时目录
            control.WriteInput([0x03]);
            control.Feed("\r\nPS G:\\velashell-labs> "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await WaitAsync(() => control.CurrentGhostRemainder() == @"VelaShell\");

            // 5) 前台跑起子进程(如 ssh.exe)时停止本机目录补全
            hasForegroundChild = true;
            control.WriteInput([0x03]);
            control.Feed("\r\nroot@remote:~$ "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await Task.Delay(160);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(view.SuggestPopupOpenForTest, "本地终端跑着前台子进程(ssh/wsl)时不应弹出本机目录");
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// SSH 按 IP 地址连接(如 192.168.1.50)而服务端 OS 主机名为 ubuntu-srv 时不得误拒目录候选;
    /// 但会话中途 OSC 7 切换为另一台主机(nested ssh → other-box)时必须拦截。
    /// </summary>
    [TestMethod]
    public Task SshConnectedByIp_AcceptsServerHostname_AndRejectsNestedDifferentHost() => Session.RunOnUiAsync(async () =>
    {
        Guid sessionId = Guid.NewGuid();
        ISftpService sftp = Substitute.For<ISftpService>();
        sftp.HasConnectedClient(sessionId).Returns(true);
        sftp.TryListSubdirectoryNamesIfConnectedAsync(
                sessionId, "/srv", Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RemoteDirectoryListResult?>(new(["nginx"], false)));

        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var tab = new TerminalTabViewModel(control, shell)
        {
            SessionId = sessionId,
            Profile = new SessionProfile { Name = "Prod", Host = "192.168.1.50", Port = 22, Username = "root" },
            RemoteShellKind = RemoteShellKind.Bash,
            RemoteHostName = null, // 模拟探针未拿到主机名
            ConnectionStatus = SessionStatus.Connected,
            SuggestionProvider = new CommandSuggestionProvider(new CommandHistoryService(null), null),
            DirectoryCompletion = new DirectoryCompletionService(null, sftp),
            DirectorySuggestionsEnabled = true,
        };

        var main = new MainWindowViewModel();
        typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
        var view = new TerminalTabView { DataContext = tab };
        var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        control.Focus();

        try
        {
            // 服务端报自己的 OS 主机名 ubuntu-srv(与 Profile.Host 的 IP 不同):首次自动锁存为基线,正常工作
            control.Feed("\x1b]7;file://ubuntu-srv/srv\a$ "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == "nginx/");

            // 会话中途 ssh 进了另一台主机 other-box:与基线 ubuntu-srv 不符,立即拦截
            control.WriteInput([0x03]);
            control.Feed("\r\n\x1b]7;file://other-box/srv\a$ "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await Task.Delay(160);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(view.SuggestPopupOpenForTest, "嵌套进入另一台主机后不应再列外层主机的目录");
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// 真实 Windows ConPTY(cmd.exe) + 真实磁盘目录端到端验证:不靠模拟输出、不发 OSC 9;9,
    /// 直接键入 <c>cd </c>、小写 <c>cd a</c> 与 <c>Alt+Enter</c> 均应呈现真实本机目录与幽灵补全。
    /// </summary>
    [TestMethod]
    public Task RealConPtyCmd_ListsRealLocalDirectoriesAndGhost() => Session.RunOnUiAsync(async () =>
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("[SKIP] 仅 Windows ConPTY 运行。");
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "vela-cd-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "AlphaDir"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "BetaDir"));
        try
        {
            using var control = new VelaTerminalControl();
            await using var stream = Infrastructure.Pty.ConPtyShellStream.Start("cmd.exe", tempRoot, 100, 30);
            var history = new CommandHistoryService(null);
            history.Record("cd /fake/history/only");

            await using var tab = new TerminalTabViewModel(control)
            {
                LocalShell = new LocalShellInfo("cmd", "CMD", "cmd.exe"),
                SuggestionProvider = new CommandSuggestionProvider(history, null),
                DirectoryCompletion = new DirectoryCompletionService(null, null),
                DirectorySuggestionsEnabled = true,
            };
            await tab.AttachTransportAsync(stream);
            tab.Start();
            tab.ConnectionStatus = SessionStatus.Connected;
            tab.InitializeLocalWorkingDirectory(tempRoot);

            var main = new MainWindowViewModel();
            typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
            var view = new TerminalTabView { DataContext = tab };
            var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            control.Focus();

            try
            {
                // 等待真实 cmd.exe 画出提示符(包含 tempRoot + ">")
                await WaitAsync(() => control.GetBufferLine(control.CursorRow).Contains('>'));

                control.WriteTextInput("cd ");
                await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == @"AlphaDir\");

                ListBox list = view.FindControl<ListBox>("SuggestList")!;
                CommandSuggestion[] items = list.ItemsSource is IEnumerable<CommandSuggestion> src ? [.. src] : [];
                Assert.AreSequenceEqual([@"cd AlphaDir\", @"cd BetaDir\"], items.Select(x => x.Text).ToArray());

                // 键入小写 "a" → 幽灵续写 "lphaDir\"
                control.WriteTextInput("a");
                await WaitAsync(() => control.CurrentGhostRemainder() == @"lphaDir\");

                // Alt+Enter 升格为主动选择态,仍列出真实本机目录而不是历史记录
                window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(view.SuggestPassivePreviewForTest);
                CommandSuggestion[] active = list.ItemsSource is IEnumerable<CommandSuggestion> actSrc ? [.. actSrc] : [];
                Assert.AreSequenceEqual([@"cd AlphaDir\"], active.Select(x => x.Text).ToArray());
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    });

    /// <summary>
    /// 真实 Windows ConPTY(PowerShell) + 真实磁盘目录端到端验证:验证 PSReadLine 回显与提示符提取。
    /// </summary>
    [TestMethod]
    public Task RealConPtyPowerShell_ListsRealLocalDirectoriesAndGhost() => Session.RunOnUiAsync(async () =>
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("[SKIP] 仅 Windows ConPTY 运行。");
            return;
        }
        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
        {
            Assert.Inconclusive("[SKIP] 未找到 Windows PowerShell。");
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "vela-ps-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "AlphaDir"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "BetaDir"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "VelaUniqueFolder"));
        try
        {
            using var control = new VelaTerminalControl();
            await using var stream = Infrastructure.Pty.ConPtyShellStream.Start($"\"{powershell}\" -NoLogo -NoProfile", tempRoot, 120, 30);
            var history = new CommandHistoryService(null);
            history.Record("cd /fake/history/only");

            await using var tab = new TerminalTabViewModel(control)
            {
                LocalShell = new LocalShellInfo("powershell", "Windows PowerShell", powershell),
                SuggestionProvider = new CommandSuggestionProvider(history, null),
                DirectoryCompletion = new DirectoryCompletionService(null, null),
                DirectorySuggestionsEnabled = true,
            };
            await tab.AttachTransportAsync(stream);
            tab.Start();
            tab.ConnectionStatus = SessionStatus.Connected;
            tab.InitializeLocalWorkingDirectory(tempRoot);

            var main = new MainWindowViewModel();
            typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
            var view = new TerminalTabView { DataContext = tab };
            var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            control.Focus();

            try
            {
                // 等待真实 PowerShell 画出 "PS <tempRoot>>" 提示符
                await WaitAsync(() => control.GetBufferLine(control.CursorRow).Contains("PS ", StringComparison.Ordinal)
                                   && control.GetBufferLine(control.CursorRow).Contains('>'));

                // 1) 输入 "cd ":即使 PSReadLine 在光标右侧画了它自己的历史预测,被动预览浮层仍应列出真实本机目录
                control.WriteTextInput("cd ");
                await WaitAsync(() => view.SuggestPopupOpenForTest);

                ListBox list = view.FindControl<ListBox>("SuggestList")!;
                CommandSuggestion[] items = list.ItemsSource is IEnumerable<CommandSuggestion> src ? [.. src] : [];
                Assert.AreSequenceEqual(
                    [@"cd AlphaDir\", @"cd BetaDir\", @"cd VelaUniqueFolder\"],
                    items.Select(x => x.Text).ToArray());

                // 2) 输入小写 "velau"(不会撞本机 PSReadLine 历史):幽灵文本应准确显示 "niqueFolder\"
                control.WriteTextInput("velau");
                await WaitAsync(() => control.CurrentGhostRemainder() == @"niqueFolder\");

                // 3) Alt+Enter 升格为主动选择态,仍列出真实本机目录而不是历史记录
                window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.Alt, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(view.SuggestPassivePreviewForTest);
                CommandSuggestion[] active = list.ItemsSource is IEnumerable<CommandSuggestion> actSrc ? [.. actSrc] : [];
                Assert.AreSequenceEqual([@"cd VelaUniqueFolder\"], active.Select(x => x.Text).ToArray());
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    });

    /// <summary>
    /// SSH 实机容错回归:
    /// 1) 刚连上未收到 OSC 7(或关了目录上报)时借用已打开 SFTP 面板的初始路径 0ms 列出目录;
    /// 2) 仅发过一次 OSC 7 的 shell(如 bash 5.1 数组 PROMPT_COMMAND / starship / fish)执行普通命令 <c>ls</c> 后不失效;
    /// 3) 执行 <c>ssh other</c> 这类跨会话命令后立即拦截,防止列错机器。
    /// </summary>
    [TestMethod]
    public Task Ssh_BeforeOsc7_AfterOrdinaryLs_AndAfterNestedSsh_BehavesCorrectly() => Session.RunOnUiAsync(async () =>
    {
        Guid sessionId = Guid.NewGuid();
        ISftpService sftp = Substitute.For<ISftpService>();
        sftp.HasConnectedClient(sessionId).Returns(true);
        sftp.TryListSubdirectoryNamesIfConnectedAsync(
                sessionId, "/root", Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RemoteDirectoryListResult?>(new([".ssh", ".config"], false)));
        sftp.TryListSubdirectoryNamesIfConnectedAsync(
                sessionId, "/etc", Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RemoteDirectoryListResult?>(new(["nginx", "systemd"], false)));

        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var tab = new TerminalTabViewModel(control, shell)
        {
            SessionId = sessionId,
            Profile = new SessionProfile { Name = "VPS", Host = "47.100.1.2", Port = 22, Username = "root" },
            RemoteShellKind = RemoteShellKind.Bash,
            ConnectionStatus = SessionStatus.Connected,
            SuggestionProvider = new CommandSuggestionProvider(new CommandHistoryService(null), null),
            DirectoryCompletion = new DirectoryCompletionService(null, sftp),
            DirectorySuggestionsEnabled = true,
            TryGetOpenFileBrowserCurrentPath = () => "/root",
            TryGetOpenFileBrowserDirectories = path => path == "/root" ? [".ssh", ".config"] : null,
        };

        var main = new MainWindowViewModel();
        typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
        var view = new TerminalTabView { DataContext = tab };
        var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        control.Focus();

        try
        {
            // 1) 未收到任何 OSC 7,且 /root 只有隐藏目录(.ssh/.config):借用 SFTP 初始目录 0ms 列出并出幽灵
            control.Feed("root@vps:~# "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == ".config/");

            // 2) 收到一次 OSC 7 之后执行普通命令 ls(服务端不再重发 OSC 7):目录补全照常可用
            control.WriteInput([0x03]);
            control.Feed("\r\n\x1b]7;file://vps-01/etc\aroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("ls");
            control.Feed("ls"u8.ToArray());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            control.Feed("\r\nroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == "nginx/");

            // 2b) 只在目录变化时发 OSC 7 的 shell:cd /etc 之后来一次上报,再跑 ls(不上报),cd 相对补全仍然可用。
            //     旧逻辑把 cd 后的那次上报当成「逐提示符重发」的证据,之后 ls 把新鲜度永久打成 false。
            control.WriteInput([0x03]);
            control.Feed("\r\nroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("cd /etc");
            control.Feed("cd /etc"u8.ToArray());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            control.Feed("\r\n\x1b]7;file://vps-01/etc\aroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("ls");
            control.Feed("ls"u8.ToArray());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            control.Feed("\r\nroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("cd ");
            control.Feed("cd "u8.ToArray());
            await WaitAsync(() => view.SuggestPopupOpenForTest && control.CurrentGhostRemainder() == "nginx/");

            // 3) 执行 ssh other-host 后必须立即挂起(连绝对路径 cd /etc/ 也不给)
            control.WriteInput([0x03]);
            control.Feed("\r\nroot@vps:/etc# "u8.ToArray());
            control.WriteTextInput("ssh other-host");
            control.Feed("ssh other-host"u8.ToArray());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            control.Feed("\r\nroot@other:~# "u8.ToArray());
            control.WriteTextInput("cd /etc/");
            control.Feed("cd /etc/"u8.ToArray());
            await Task.Delay(160);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(view.SuggestPopupOpenForTest, "提交 ssh 跨会话命令后不得继续列外层主机目录");
        }
        finally
        {
            window.Close();
        }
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
