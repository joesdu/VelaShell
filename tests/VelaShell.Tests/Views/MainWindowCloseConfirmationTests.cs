using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking;
using VelaShell.Docking.Model;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class MainWindowCloseConfirmationTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(MainWindowCloseConfirmationTests).Assembly);

    [TestMethod]
    [DataRow(SessionStatus.Disconnected)]
    [DataRow(SessionStatus.Connected)]
    public Task TitleBarClose_CancelKeepsTerminalOpen(SessionStatus status) => _session.RunOnUiAsync(async () =>
    {
        var vm = new MainWindowViewModel();
        await using var tab = new TerminalTabViewModel(new VelaTerminalControl()) { ConnectionStatus = status };
        var document = new TerminalDocument(tab);
        vm.Layout.AddDocument(document);
        var settings = new AppSettings();
        settings.General.ConfirmCloseConnectedTab = false;
        var window = new MainWindow { DataContext = vm };
        window.ApplyStartupAppearance(settings);
        window.Show();
        try
        {
            window.UpdateLayout();
            Button close = window.GetControl<TitleBarView>("TitleBarHost").GetVisualDescendants()
                .OfType<Button>().Single(button => button.Classes.Contains("caption-close"));
            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MessageDialog dialog = window.OwnedWindows.OfType<MessageDialog>().Single();
            Assert.AreEqual(Strings.Get("Main_CloseConfirmTitle"), dialog.Title);
            dialog.Close(false);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.AreSame(document, vm.Layout.AllDocuments().Single());
        }
        finally
        {
            window.ForceClose();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public Task WindowClose_OnlyPromptsForOpenTabsWhenEnabled(bool openTool, bool enabled) => _session.RunOnUiAsync(async () =>
    {
        var vm = new MainWindowViewModel();
        if (openTool)
        {
            var tool = new PluginDocument("tool", "Tool", "acme.demo", new Border());
            vm.Layout.AddDocument(tool);
            vm.Layout.SplitDocument(tool, DockOrientation.Horizontal);
            Assert.IsEmpty(vm.Layout.PrimaryGroup.Documents);
        }
        var settings = new AppSettings();
        settings.General.ConfirmBeforeClose = enabled;
        var window = new MainWindow { DataContext = vm };
        window.ApplyStartupAppearance(settings);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            window.Close();
            if (openTool && enabled)
            {
                MessageDialog dialog = window.OwnedWindows.OfType<MessageDialog>().Single();
                dialog.Close(true);
            }
            else
            {
                Assert.IsEmpty(window.OwnedWindows.OfType<MessageDialog>());
            }
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (window.IsVisible)
            {
                window.ForceClose();
                Dispatcher.UIThread.RunJobs();
            }
        }
    });
}
