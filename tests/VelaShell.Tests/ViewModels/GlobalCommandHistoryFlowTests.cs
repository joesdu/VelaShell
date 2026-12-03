using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 从终端标签到全局命令历史的整条链路:键入 → 回显校验 → 提交;对端的 OSC 133 C / D 补上退出码与耗时;
/// 快捷命令里凭据占位填进去的那一行在上游就挡掉,全局历史里同样没有。
/// </summary>
[TestClass]
[TestCategory("CommandHistory")]
public sealed class GlobalCommandHistoryFlowTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(GlobalCommandHistoryFlowTests).Assembly);

    private static MainWindowViewModel Host() =>
        new(quickCommands: new QuickCommandsViewModel(Substitute.For<IQuickCommandRepository>()))
        {
            QuickCommandVariablePrompt = (_, _, _) =>
                Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string> { ["password"] = "S3cret!" }),
        };

    [TestMethod]
    public Task ShellIntegrationMarks_FillInTheExitCode() => Session.RunOnUiAsync(async () =>
    {
        using var control = new VelaTerminalControl();
        var profile = new SessionProfile { Name = "web", Host = "web-1", Username = "ops" };
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected, Profile = profile };
        MainWindowViewModel host = Host();
        host.TrackCommandRuns(tab);
        Window window = Show(tab);
        try
        {
            control.Feed(Encoding.UTF8.GetBytes("\e]7;file://web-1/srv/app\e\\"));
            control.WriteTextInput("make test");
            EchoAndSubmit(control, "make test");
            control.Feed(Encoding.UTF8.GetBytes("\r\n\e]133;C\e\\FAIL\r\n\e]133;D;2\e\\"));
            Dispatcher.UIThread.RunJobs();

            GlobalCommandHistoryEntry entry = host.GlobalCommandHistory.Entries.Single();
            Assert.AreEqual("make test", entry.Command);
            Assert.AreEqual("ops@web-1", entry.Host);
            Assert.AreEqual(profile.Id, entry.ProfileId);
            Assert.AreEqual("/srv/app", entry.WorkingDirectory);
            Assert.AreEqual(2, entry.ExitCode);
            Assert.IsNotNull(entry.DurationMs);
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task WithoutShellIntegration_TheCommandIsRecordedWithAnUnknownExitCode() => Session.RunOnUiAsync(async () =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell())
        {
            ConnectionStatus = SessionStatus.Connected,
            Title = "PowerShell",
            LocalShell = new LocalShellInfo("pwsh", "PowerShell", "pwsh.exe"),
        };
        MainWindowViewModel host = Host();
        host.TrackCommandRuns(tab);
        Window window = Show(tab);
        try
        {
            control.WriteTextInput("Get-Date");
            EchoAndSubmit(control, "Get-Date");
            control.Feed(Encoding.UTF8.GetBytes("\r\nTuesday\r\n"));
            Dispatcher.UIThread.RunJobs();

            GlobalCommandHistoryEntry entry = host.GlobalCommandHistory.Entries.Single();
            Assert.AreEqual("PowerShell", entry.Host);
            Assert.IsNull(entry.ProfileId);
            Assert.IsNull(entry.ExitCode, "没有 C / D:退出码未知");
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task LeadingSpace_KeepsTheLineOutOfTheGlobalHistory() => Session.RunOnUiAsync(async () =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        MainWindowViewModel host = Host();
        host.TrackCommandRuns(tab);
        Window window = Show(tab);
        try
        {
            control.WriteTextInput(" export TOKEN=abc");
            EchoAndSubmit(control, " export TOKEN=abc");
            control.WriteTextInput("whoami");
            EchoAndSubmit(control, "whoami");
            Dispatcher.UIThread.RunJobs();

            Assert.AreSequenceEqual(new[] { "whoami" }, host.GlobalCommandHistory.Entries.Select(e => e.Command).ToArray());
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task CredentialValues_StayOutOfTheGlobalHistory() => Session.RunOnUiAsync(async () =>
    {
        const string mysql = "mysql -uroot -p{{password}} -e 'show databases'";
        const string rendered = "mysql -uroot -pS3cret! -e 'show databases'";
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        MainWindowViewModel host = Host();
        host.TrackCommandRuns(tab);
        Window window = Show(tab);
        try
        {
            string? text = await host.ResolveQuickCommandTextAsync(Guid.NewGuid(), "db", mysql, tab);
            Assert.AreEqual(rendered, text);
            control.WriteTextInput(rendered);
            EchoAndSubmit(control, rendered);
            control.WriteTextInput("ls -la");
            EchoAndSubmit(control, "ls -la");
            Dispatcher.UIThread.RunJobs();

            Assert.AreSequenceEqual(new[] { "ls -la" }, host.GlobalCommandHistory.Entries.Select(e => e.Command).ToArray(),
                "填了密码的那一行不进全局历史;别的命令照记");
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>shell 回显这一行(另起一行、带提示符),再按回车。</summary>
    private static void EchoAndSubmit(VelaTerminalControl control, string line)
    {
        control.Feed(Encoding.UTF8.GetBytes("\r\n$ " + line));
        control.WriteKeyInput(Avalonia.Input.Key.Enter, Avalonia.Input.KeyModifiers.None);
    }

    private static Window Show(TerminalTabViewModel tab)
    {
        var window = new Window { Width = 800, Height = 480, Content = new TerminalTabView { DataContext = tab } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static IShellStreamWrapper Shell()
    {
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return shell;
    }
}
