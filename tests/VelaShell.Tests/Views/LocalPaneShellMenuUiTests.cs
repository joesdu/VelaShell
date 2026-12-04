using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 本地栏右键「在此处打开本地终端」子菜单:每一项执行的是这个文件栏的命令;
/// 文件栏被拆掉(会话断开、标签关闭,视图的 DataContext 变成 null)时不刷绑定错误。
/// </summary>
[TestClass]
[TestCategory("FileBrowserUi")]
public sealed class LocalPaneShellMenuUiTests
{
    private static readonly LocalShellInfo Pwsh = new("pwsh", "PowerShell 7", "pwsh.exe");
    private static readonly LocalShellInfo Cmd = new("cmd", "Command Prompt", "cmd.exe");

    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(LocalPaneShellMenuUiTests).Assembly);

    [TestMethod]
    public Task ShellSubmenu_RunsThePaneCommand_AndStaysQuietWhenThePaneGoesAway() => _session.RunOnUiAsync(async () =>
    {
        ILogSink sink = Substitute.For<ILogSink>();
        sink.IsEnabled(Arg.Any<LogEventLevel>(), LogArea.Binding).Returns(true);
        ILogSink? previous = Logger.Sink;
        Logger.Sink = sink;
        using var vm = new LocalFilePaneViewModel(new TransferOptions());
        List<LocalShellInfo> opened = [];
        vm.OpenLocalTerminalAt = (shell, _) =>
        {
            opened.Add(shell);
            return Task.CompletedTask;
        };
        vm.LocalShellMenuItems = [new LocalShellMenuItem(Pwsh), new LocalShellMenuItem(Cmd)];
        var view = new LocalFilePaneView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            ListBox list = view.GetLogicalDescendants().OfType<ListBox>().First(l => l.ContextMenu is not null);
            ContextMenu menu = list.ContextMenu!;
            menu.Open(list);
            Dispatcher.UIThread.RunJobs();
            MenuItem submenu = menu.Items.OfType<MenuItem>().Single(m => ReferenceEquals(m.ItemsSource, vm.LocalShellMenuEntries));
            submenu.Open();
            Dispatcher.UIThread.RunJobs();

            MenuItem[] shells = [.. submenu.GetLogicalChildren().OfType<MenuItem>()];
            Assert.HasCount(2, shells);
            Assert.AreSame(vm.OpenLocalTerminalHereCommand, shells[1].Command, "执行的是这个文件栏自己的命令。");
            Assert.AreSame(Cmd, shells[1].CommandParameter);
            shells[1].Command!.Execute(shells[1].CommandParameter);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.AreSequenceEqual([Cmd], opened);

            sink.ClearReceivedCalls();
            view.DataContext = null;
            Dispatcher.UIThread.RunJobs();
            string[] errors = [.. sink.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(ILogSink.Log))
                .Select(call => string.Join(" ", call.GetArguments().Select(a => a is object?[] values ? string.Join(", ", values) : a?.ToString())))
                .Where(text => text.Contains("OpenLocalTerminalHere", StringComparison.Ordinal) || text.Contains("LocalShellMenu", StringComparison.Ordinal))];
            Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
        }
        finally
        {
            window.Close();
            Logger.Sink = previous;
        }
    });
}
