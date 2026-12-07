using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.Docking;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>文件栏当前目录到关联终端的单次切换:普通 SSH、实际按钮、输入保护、发送字节与会话归属。</summary>
[TestClass]
[TestCategory("FileBrowser")]
public sealed class FileBrowserTerminalDirectoryTests
{
    private const string Prompt = "\e]133;A\e\\$ \e]133;B\e\\";
    private static HeadlessUnitTestSession Session => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(FileBrowserTerminalDirectoryTests).Assembly);

    [TestMethod]
    [DataRow("/srv/it's here", "utf-8", RemoteShellKind.Bash, "cd '/srv/it'\\''s here'")]
    [DataRow("/srv/报", "utf-8", RemoteShellKind.Bash, "cd \"$(printf '/srv/\\346\\212\\245')\"")]
    [DataRow("/srv/报", "gbk", RemoteShellKind.Bash, "cd \"$(printf '/srv/\\261\\250')\"")]
    [DataRow("/srv/报", "utf-8", RemoteShellKind.Fish, "cd (printf '/srv/\\346\\212\\245')")]
    public Task CommandUsesCurrentDirectoryAndSessionEncoding(string path, string encoding, RemoteShellKind shell, string expected) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            scenario.Control.SetEncoding(Encoding.GetEncoding(encoding));
            scenario.Tab.RemoteShellKind = shell;
            scenario.Pane.CurrentPath = path;
            await scenario.Pane.BeginPathEditCommand.Execute().FirstAsync();
            scenario.Pane.PathEditText = "/uncommitted-draft";
            scenario.Pane.SelectedFiles.Add(new(new RemoteFileInfo
            {
                Name = "selected", FullPath = "/selected", IsDirectory = true, Size = 0,
                Permissions = "drwxr-xr-x", LastModified = DateTime.UnixEpoch, Owner = "u", Group = "g",
            }));
            Feed(scenario.Control, "$ ");
            var flags = new List<(bool Suppressed, bool Programmatic)>();
            scenario.Control.TypedInput += _ => flags.Add((scenario.Tab.IsSyncForwardSuppressed, scenario.Tab.IsProgrammaticInput));

            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();

            Assert.AreEqual(expected + "\r", Sent(scenario));
            Assert.AreEqual(2, scenario.Sent.Count, "命令正文和一次 Enter,没有附加输入。");
            Assert.AreSequenceEqual([(true, true), (true, true)], flags);
            Assert.IsFalse(scenario.Pane.FollowTerminal);
            Assert.IsEmpty(scenario.Host.Toasts.Toasts);
        }
        finally { await scenario.Tab.DisposeAsync(); }
    });

    [TestMethod]
    [DataRow("running")]
    [DataRow("echoed-input")]
    [DataRow("alternate-screen")]
    [DataRow("unacknowledged-input")]
    [DataRow("unknown-input")]
    [DataRow("continuation")]
    public Task CommandDoesNotWriteIntoAnUnreadyTerminal(string state) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        try
        {
            Feed(scenario.Control, Prompt);
            switch (state)
            {
                case "running": Feed(scenario.Control, "cat\r\n\e]133;C\e\\"); break;
                case "echoed-input": Feed(scenario.Control, "git st"); break;
                case "alternate-screen": Feed(scenario.Control, "\e[?1049h"); break;
                case "unacknowledged-input": scenario.Control.WriteInput(Encoding.UTF8.GetBytes("git st")); break;
                case "unknown-input": scenario.Control.WriteInput(Encoding.ASCII.GetBytes("\e[A")); break;
                case "continuation": Feed(scenario.Control, "echo '\r\n> \e]133;B\e\\"); break;
            }
            scenario.Sent.Clear();

            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();

            Assert.IsEmpty(scenario.Sent);
            Assert.AreEqual(Strings.Get("Sftp_SyncDirectoryToTerminalNotIdle"), scenario.Host.Toasts.Toasts.Single().Message);
        }
        finally { await scenario.Tab.DisposeAsync(); }
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PlainSshAndDirectoryReportingOnlyCanChangeDirectory(bool reportDirectory) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        try
        {
            Feed(scenario.Control, reportDirectory ? "\e]7;file://test.invalid/home/u\e\\$ " : "$ ");
            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();
            Assert.AreEqual("cd '/srv/app'\r", Sent(scenario));
            Assert.IsEmpty(scenario.Host.Toasts.Toasts);
        }
        finally { await scenario.Tab.DisposeAsync(); }
    });

    [TestMethod]
    [DataRow("/srv/new\nline")]
    [DataRow("/srv/escape\u001b")]
    public Task ControlCharactersAreNeverSent(string directory) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        try
        {
            Feed(scenario.Control, Prompt);
            scenario.Pane.CurrentPath = directory;
            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();
            Assert.IsEmpty(scenario.Sent);
            Assert.AreEqual(Strings.Get("Sftp_SyncDirectoryToTerminalUnsafePath"), scenario.Host.Toasts.Toasts.Single().Message);
        }
        finally { await scenario.Tab.DisposeAsync(); }
    });

    [TestMethod]
    [DataRow("detached")]
    [DataRow("disconnected")]
    [DataRow("reconnected-session")]
    public Task OldOrDisconnectedPaneCannotSend(string state) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        try
        {
            Feed(scenario.Control, Prompt);
            Action<string> oldCallback = scenario.Pane.SyncDirectoryToTerminal!;
            switch (state)
            {
                case "detached": scenario.Pane.Detach(); break;
                case "disconnected": scenario.Tab.ConnectionStatus = SessionStatus.Disconnected; break;
                case "reconnected-session": scenario.Tab.SessionId = Guid.NewGuid(); break;
            }
            oldCallback("/srv/old");
            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();
            Assert.IsEmpty(scenario.Sent);
        }
        finally { await scenario.Tab.DisposeAsync(); }
    });

    [TestMethod]
    public Task CachedPaneTargetsItsOwnerAndDoesNotOpenAnotherTab() => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        var otherControl = new VelaTerminalControl();
        var other = Tab(otherControl);
        try
        {
            scenario.Tab.JoinSyncChannel(SyncInputChannel.A);
            other.JoinSyncChannel(SyncInputChannel.A);
            var otherSent = new List<byte[]>();
            otherControl.TypedInput += otherSent.Add;
            scenario.Host.Layout.AddDocument(new TerminalDocument(other));
            Assert.AreSame(other, scenario.Host.ActiveTerminalTab);
            Feed(scenario.Control, Prompt);
            int focusRequests = 0;
            scenario.Host.TerminalFocusRequested += (_, _) => focusRequests++;
            int count = scenario.Host.TerminalTabs.Count();

            await scenario.Pane.SyncDirectoryToTerminalCommand.Execute().FirstAsync();

            Assert.AreEqual("cd '/srv/app'\r", Sent(scenario));
            Assert.IsEmpty(otherSent);
            Assert.AreSame(scenario.Tab, scenario.Host.ActiveTerminalTab);
            Assert.AreEqual(count, scenario.Host.TerminalTabs.Count());
            Assert.AreEqual(1, focusRequests);
        }
        finally { await scenario.Tab.DisposeAsync(); await other.DisposeAsync(); }
    });

    [TestMethod]
    [DataRow("dark", 1.0)]
    [DataRow("dark", 1.5)]
    [DataRow("dark", 2.0)]
    [DataRow("light", 1.0)]
    [DataRow("light", 1.5)]
    [DataRow("light", 2.0)]
    public Task ToolbarButtonIsBetweenUploadAndFollowAndInvokesTheCommand(string themeId, double scale) => Session.RunOnUiAsync(async () =>
    {
        Scenario scenario = Create();
        Application app = Application.Current!;
        ThemeVariant? requested = app.RequestedThemeVariant;
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out IThemeVariantProvider? dark);
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Light, out IThemeVariantProvider? light);
        UiTheme theme = UiThemeCatalog.Get(themeId);
        ThemeTokenApplier.Apply(app, theme);
        app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        var view = new FileBrowserView { DataContext = scenario.Pane };
        var window = new Window { Content = view, Width = 1200, Height = 320 };
        try
        {
            scenario.Pane.IsVisible = true;
            window.Show(); window.SetRenderScaling(scale);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Button button = view.FindControl<Button>("SyncDirectoryToTerminalButton")!;
            var toolbar = (StackPanel)button.Parent!;
            int index = toolbar.Children.IndexOf(button);
            Assert.AreSame(scenario.Pane.UploadCommand, ((Button)toolbar.Children[index - 1]).Command);
            Assert.IsInstanceOfType<ToggleButton>(toolbar.Children[index + 1]);
            Assert.AreEqual(24, button.Bounds.Width);
            Assert.AreEqual(24, button.Bounds.Height);
            Assert.AreEqual(Strings.Get("Sftp_SyncDirectoryToTerminal"), AutomationProperties.GetName(button));
            Assert.IsNotNull(ToolTip.GetTip(button));
            Assert.IsTrue(button.IsVisible);
            Assert.IsTrue(button.IsEnabled);
            Assert.AreSame(scenario.Pane.SyncDirectoryToTerminalCommand, button.Command);
            using WriteableBitmap bitmap = window.CaptureRenderedFrame() ?? throw new AssertFailedException("未取得文件栏 Skia 帧。");
            string? artifacts = Environment.GetEnvironmentVariable("VELASHELL_UI_ARTIFACTS");
            if (!string.IsNullOrEmpty(artifacts))
            {
                Directory.CreateDirectory(artifacts);
                bitmap.Save(Path.Combine(artifacts, $"file-browser-terminal-{themeId}-{scale:0.0}.png"), PngBitmapEncoderOptions.Default);
            }
            Feed(scenario.Control, "$ ");
            Point point = button.TranslatePoint(new Point(12, 12), window) ?? throw new AssertFailedException("未取得按钮位置。");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("cd '/srv/app'\r", Sent(scenario));

            scenario.Pane.Detach();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(button.IsVisible, "未关联终端的文件面板隐藏按钮。");
        }
        finally
        {
            window.Close(); await scenario.Tab.DisposeAsync();
            if (dark is not null) app.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
            else app.Resources.ThemeDictionaries.Remove(ThemeVariant.Dark);
            if (light is not null) app.Resources.ThemeDictionaries[ThemeVariant.Light] = light;
            else app.Resources.ThemeDictionaries.Remove(ThemeVariant.Light);
            app.RequestedThemeVariant = requested;
        }
    });

    private static Scenario Create()
    {
        ISftpService service = Substitute.For<ISftpService>();
        service.GetWorkingDirectoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns("/home/u");
        service.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new List<RemoteFileInfo>()));
        var host = new MainWindowViewModel(sftpService: service);
        var control = new VelaTerminalControl { CursorBlink = false };
        TerminalTabViewModel tab = Tab(control);
        host.Layout.AddDocument(new TerminalDocument(tab));
        FileBrowserViewModel pane = host.FileBrowser;
        pane.CurrentPath = "/srv/app";
        var sent = new List<byte[]>();
        control.TypedInput += sent.Add;
        return new(host, tab, control, pane, sent);
    }

    private static TerminalTabViewModel Tab(VelaTerminalControl control) => new(control)
    {
        SessionId = Guid.NewGuid(),
        ConnectionStatus = SessionStatus.Connected,
        RemoteShellKind = RemoteShellKind.Bash,
        Profile = new SessionProfile { Id = Guid.NewGuid(), ConnectionType = ConnectionType.SSH, Name = "directory-test", Host = "test.invalid" },
    };

    private static void Feed(VelaTerminalControl control, string text)
    {
        control.Feed(Encoding.UTF8.GetBytes(text));
        Dispatcher.UIThread.RunJobs();
    }

    private static string Sent(Scenario scenario) => string.Concat(scenario.Sent.Select(Encoding.ASCII.GetString));

    private sealed record Scenario(MainWindowViewModel Host, TerminalTabViewModel Tab, VelaTerminalControl Control, FileBrowserViewModel Pane, List<byte[]> Sent);
}
