using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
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
public sealed class GhostCompletionEditingUiTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(GhostCompletionEditingUiTests).Assembly);

    [TestMethod]
    public Task BackspaceWithSplitRemoteEcho_RestoresSuggestionWithoutSubmitting() => Session.RunOnUiAsync(async () =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var history = new CommandHistoryService(null);
        history.Record("cd aaaaa");
        await using var tab = new TerminalTabViewModel(control, shell)
        {
            ConnectionStatus = SessionStatus.Connected,
            SuggestionProvider = new CommandSuggestionProvider(history, null)
        };
        var main = new MainWindowViewModel();
        typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
        var view = new TerminalTabView { DataContext = tab };
        var window = new Window { Width = 800, Height = 480, DataContext = main, Content = view };
        window.Show();
        control.Focus();
        try
        {
            control.Feed("$ "u8.ToArray());
            control.WriteTextInput("cd a");
            control.Feed("cd a"u8.ToArray());
            await WaitAsync(() => control.CurrentGhostRemainder() == "aaaa");

            control.WriteTextInput("b");
            control.Feed("b"u8.ToArray());
            await Task.Delay(150);
            Assert.IsNull(control.CurrentGhostRemainder());

            control.WriteInput([0x7f]);
            control.Feed("\b"u8.ToArray());
            await Task.Delay(160); // 查询发生在移动光标与擦掉旧字符这两段回显之间。
            Assert.IsNull(control.CurrentGhostRemainder(), "旧字符尚未擦除时不能叠画幽灵。");
            control.Feed("\x1b[K"u8.ToArray());
            await WaitAsync(() => control.CurrentGhostRemainder() == "aaaa");
            Assert.AreEqual("cd a", tab.InputTracker.CurrentInput);
            CollectionAssert.AreEqual(new[] { "cd aaaaa" }, history.Entries.ToArray(),
                "编辑未提交的行不能写入命令历史。");
        }
        finally
        {
            window.Close();
        }
    });

    private static async Task WaitAsync(Func<bool> ready)
    {
        for (int i = 0; i < 100 && !ready(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.IsTrue(ready(), "幽灵补全应在回显完成后恢复。");
    }
}
