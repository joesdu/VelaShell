using System.Text;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;
using VelaShell.Services;
using VelaShell.Terminal;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 目录补全什么时候可以依据 shell 报来的当前目录(plan.md §396「会列错机器」):
/// 回车之后作废到下一次上报;SSH 会话只认登录 shell 的主机;本地终端只认本机。
/// </summary>
[TestClass]
[TestCategory("CommandSuggestions")]
public sealed class TerminalTabDirectoryCompletionTests
{
    private readonly ITerminalEmulator _emulator = FakeTerminal.Emulator();
    private readonly TerminalTabViewModel _tab;

    public TerminalTabDirectoryCompletionTests()
    {
        _tab = new(_emulator, Substitute.For<IShellStreamWrapper>()) { ConnectionStatus = SessionStatus.Connected };
    }

    [TestMethod]
    public void Ssh_UsesReportsFromTheLoginShellsHost()
    {
        Report("web-01", "/srv/app");
        Assert.AreEqual("/srv/app", _tab.DirectoryCompletionWorkingDirectory);

        Report("WEB-01.corp.example", "/srv/app/logs");
        Assert.AreEqual("/srv/app/logs", _tab.DirectoryCompletionWorkingDirectory, "短名与完全限定名算同一台");
    }

    [TestMethod]
    public void Ssh_NestedHostReportingItsOwnDirectory_IsNotUsed()
    {
        Report("web-01", "/srv/app");
        Type("ssh db-01\r");
        Report("db-01", "/home/joe");

        Assert.IsNull(_tab.DirectoryCompletionWorkingDirectory, "那是 db-01 的目录,不能拿 web-01 的 SFTP 去列");
    }

    [TestMethod]
    public void Ssh_ReportWithoutAHost_IsNotUsed()
    {
        Report("web-01", "/srv/app");
        Report(null, "/elsewhere");

        Assert.IsNull(_tab.DirectoryCompletionWorkingDirectory);
    }

    [TestMethod]
    public void Enter_InvalidatesUntilTheNextReport()
    {
        Report("web-01", "/srv/app");
        Type("ssh db-01\r");

        Assert.IsNull(_tab.DirectoryCompletionWorkingDirectory, "对端不报,上一次的目录就一直作废着");

        Report("web-01", "/srv/app");
        Assert.AreEqual("/srv/app", _tab.DirectoryCompletionWorkingDirectory, "回到登录 shell 的提示符就又能用");
    }

    [TestMethod]
    public void Disconnect_ForgetsTheLoginHost()
    {
        Report("web-01", "/srv/app");
        _tab.MarkDisconnected();
        _tab.ConnectionStatus = SessionStatus.Connected;
        Report("web-02", "/srv/app");

        Assert.AreEqual("/srv/app", _tab.DirectoryCompletionWorkingDirectory, "重连之后重新认登录 shell 的主机");
    }

    [TestMethod]
    public void Local_OnlyThisMachine()
    {
        _tab.LocalShell = new LocalShellInfo("bash", "Bash", "/bin/bash");

        Report(null, "/home/me");
        Assert.AreEqual("/home/me", _tab.DirectoryCompletionWorkingDirectory);

        Report("some-remote-box", "/home/me");
        Assert.IsNull(_tab.DirectoryCompletionWorkingDirectory, "本地终端里 ssh 出去的对端在报目录");
    }

    [TestMethod]
    public void Enter_DropsListedDirectories()
    {
        int listings = 0;
        _tab.DirectorySuggestions = new DirectorySuggestionProvider(
            () => _tab.DirectoryCompletionWorkingDirectory is { } cwd
                ? new(cwd, DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: false)
                : null,
            (_, _, _) =>
            {
                Interlocked.Increment(ref listings);
                return Task.FromResult(new Core.Sftp.RemoteSubdirectoryNames(["a"], false));
            });
        Report("web-01", "/srv");
        DirectoryQuery query = _tab.DirectorySuggestions.Parse("cd ")!;
        _tab.DirectorySuggestions.GetSuggestionsAsync(query, 10, CancellationToken.None).GetAwaiter().GetResult();

        Type("mkdir b\r");
        Report("web-01", "/srv");
        _tab.DirectorySuggestions.GetSuggestionsAsync(_tab.DirectorySuggestions.Parse("cd ")!, 10, CancellationToken.None).GetAwaiter().GetResult();

        Assert.AreEqual(2, listings, "提交的命令可能刚建了目录,列过的结果作废");
    }

    private void Report(string? host, string path)
    {
        _emulator.WorkingDirectoryHost.Returns(host);
        _emulator.WorkingDirectoryChanged += Raise.Event<Action<string>>(path);
    }

    private void Type(string text) => _emulator.TypedInput += Raise.Event<Action<byte[]>>(Encoding.UTF8.GetBytes(text));
}
