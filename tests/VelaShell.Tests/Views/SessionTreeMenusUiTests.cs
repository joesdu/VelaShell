using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Presentation.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// #571 新增的两份菜单接线:分组行右键菜单的每一项都绑到会话树视图模型上对应的命令,
/// 侧栏「更多」菜单的每一项绑到会话树的命令(会话树由宿主后建,菜单靠 <c>SessionTree.</c> 前缀取)。
/// </summary>
/// <remarks>
/// 菜单是弹出层,编译期绑定写错路径不报错,只会在运行时静默绑成 null —— 点了没反应。
/// 视图模型侧的行为由 <c>SessionTreeGroupOperationsTests</c> 覆盖,这里只守「点得到」。
/// </remarks>
[TestClass]
[TestCategory("SessionTree")]
public class SessionTreeMenusUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(SessionTreeMenusUiTests).Assembly);

    private static async Task<SessionTreeViewModel> LoadTreeAsync()
    {
        var first = new ServerGroup { Name = "first", SortOrder = 0 };
        var second = new ServerGroup { Name = "second", SortOrder = 1 };
        ISessionRepository repository = Substitute.For<ISessionRepository>();
        repository.GetAllGroupsAsync().Returns(Task.FromResult(new List<ServerGroup> { first, second }));
        repository.GetAllSessionsAsync().Returns(Task.FromResult(new List<SessionProfile>
        {
            new() { Name = "a", Host = "a", GroupId = first.Id },
            new() { Name = "b", Host = "b", GroupId = second.Id },
            new() { Name = "root", Host = "root" }
        }));
        var viewModel = new SessionTreeViewModel(repository);
        await viewModel.LoadCommand.Execute().FirstAsync();
        return viewModel;
    }

    [TestMethod]
    public void SessionRowPadding_BindsForRootAndGroupedSessions()
    {
        _session.Dispatch(async () =>
        {
            var window = new Window { Width = 280, Height = 400 };
            ILogSink sink = Substitute.For<ILogSink>();
            sink.IsEnabled(Arg.Any<LogEventLevel>(), LogArea.Binding).Returns(true);
            ILogSink? previous = Logger.Sink;
            Logger.Sink = sink;
            try
            {
                var view = new SessionTreeView { DataContext = await LoadTreeAsync() };
                window.Content = view;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var rows = view.GetVisualDescendants().OfType<Border>()
                    .Where(row => row.Classes.Contains("session") && row.IsVisible)
                    .ToDictionary(row => ((SessionTreeNodeViewModel)row.DataContext!).Name);
                IEnumerable<string?> messages = sink.ReceivedCalls().SelectMany(call => call.GetArguments())
                    .Select(arg => arg is object?[] values ? string.Join(", ", values) : arg?.ToString());
                Assert.DoesNotContain(text => text?.Contains("ParentGroup", StringComparison.Ordinal) == true, messages,
                    "会话行读取了空的父分组。");
                Assert.AreEqual(12d, rows["root"].Padding.Left);
                Assert.AreEqual(36d, rows["a"].Padding.Left);
                ((SessionTreeNodeViewModel)rows["a"].DataContext!).IsPinned = true;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(12d, rows["a"].Padding.Left);
            }
            finally
            {
                window.Close();
                Logger.Sink = previous;
            }
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void GroupRowMenu_BindsEveryItemToTheTreeCommands()
    {
        _session.Dispatch(async () =>
        {
            SessionTreeViewModel viewModel = await LoadTreeAsync();
            var view = new SessionTreeView { DataContext = viewModel };
            var window = new Window { Width = 260, Height = 400, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Border secondRow = view.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("group") && b.DataContext is SessionTreeNodeViewModel { Name: "second" });

            // 右键先选中所指分组(菜单命令都作用于 SelectedNode)。
            Point at = secondRow.TranslatePoint(new Point(40, secondRow.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("second", viewModel.SelectedNode?.Name);

            ContextMenu menu = secondRow.ContextMenu!;
            menu.Open(secondRow);
            Dispatcher.UIThread.RunJobs();
            List<object?> commands = [.. menu.Items.OfType<MenuItem>().Select(static item => (object?)item.Command)];
            foreach (object command in (object[])
                     [
                         viewModel.OpenGroupCommand, viewModel.MoveGroupUpCommand, viewModel.MoveGroupDownCommand,
                         viewModel.ExportGroupCommand, viewModel.ImportIntoGroupCommand, viewModel.DeleteGroupCommand
                     ])
            {
                Assert.Contains(command, commands, "分组菜单少了一项,或者绑定路径写错成了 null");
            }
            MenuItem down = menu.Items.OfType<MenuItem>().Single(item => ReferenceEquals(item.Command, viewModel.MoveGroupDownCommand));
            Assert.IsFalse(down.IsEffectivelyEnabled, "最后一组「下移」是灰的");
            MenuItem up = menu.Items.OfType<MenuItem>().Single(item => ReferenceEquals(item.Command, viewModel.MoveGroupUpCommand));
            Assert.IsTrue(up.IsEffectivelyEnabled);
            menu.Close();

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void SessionRowMenu_HasExportThisConnection()
    {
        _session.Dispatch(async () =>
        {
            SessionTreeViewModel viewModel = await LoadTreeAsync();
            var view = new SessionTreeView { DataContext = viewModel };
            var window = new Window { Width = 260, Height = 400, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Border rootRow = view.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("session") && b.IsVisible && b.DataContext is SessionTreeNodeViewModel { Name: "root" });

            // 右键先选中所指连接(菜单命令都作用于 SelectedNode)。
            Point at = rootRow.TranslatePoint(new Point(40, rootRow.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("root", viewModel.SelectedNode?.Name);

            ContextMenu menu = rootRow.ContextMenu!;
            menu.Open(rootRow);
            Dispatcher.UIThread.RunJobs();
            MenuItem? export = menu.Items.OfType<MenuItem>().SingleOrDefault(item => ReferenceEquals(item.Command, viewModel.ExportSessionCommand));
            Assert.IsNotNull(export, "连接行菜单少了「导出此连接」,或者绑定路径写错成了 null");
            Assert.IsTrue(export.IsVisible);
            Assert.IsTrue(export.IsEffectivelyEnabled);
            Assert.AreEqual(Strings.Get("Tree_ExportSession"), export.Header);
            menu.Close();

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void SidebarMoreMenu_BindsToTheSessionTreeCommands()
    {
        _session.Dispatch(async () =>
        {
            SessionTreeViewModel tree = await LoadTreeAsync();
            var viewModel = new SidebarViewModel { SessionTree = tree };
            var view = new SidebarView { DataContext = viewModel };
            var window = new Window { Width = 260, Height = 600, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Button more = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExplorerMoreButton");
            var flyout = (MenuFlyout)more.Flyout!;
            flyout.ShowAt(more);
            Dispatcher.UIThread.RunJobs();
            List<object?> commands = [.. flyout.Items.OfType<MenuItem>().Select(static item => (object?)item.Command)];
            foreach (object command in (object[])
                     [
                         tree.ImportFileCommand, tree.ExportAllCommand, tree.SaveCsvTemplateCommand,
                         tree.SortGroupsByNameCommand, tree.CollapseAllCommand, tree.ExpandAllCommand
                     ])
            {
                Assert.Contains(command, commands, "「更多」菜单少了一项,或者绑定路径写错成了 null");
            }
            Assert.HasCount(9, flyout.Items.OfType<MenuItem>().ToList(), "新建分组 + 六项命令 + 导入会话 + 频道管理");
            Assert.Contains(Strings.Get("Tree_NewRootGroup"), flyout.Items.OfType<MenuItem>().Select(static item => item.Header));
            Assert.Contains(Strings.Get("ChannelManager_Title"), flyout.Items.OfType<MenuItem>().Select(static item => item.Header));
            flyout.Hide();

            window.Close();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
