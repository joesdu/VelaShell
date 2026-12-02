using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 命令历史窗口:搜索(不区分大小写、空格隔开的每个词都要命中)、按主机与成败筛选、插入到当前终端,
/// 以及历史变了当场重筛、选中的那一行保住。
/// </summary>
[TestClass]
[TestCategory("CommandHistory")]
public sealed class CommandHistoryWindowUiTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(CommandHistoryWindowUiTests).Assembly);

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid Web = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Db = Guid.Parse("33333333-3333-3333-3333-333333333333");

    /// <summary>四条:web 上两条(一条失败)、db 上一条、本地 PowerShell 一条。</summary>
    private static GlobalCommandHistoryService Sample()
    {
        var history = new GlobalCommandHistoryService(null, Timeout.InfiniteTimeSpan);
        GlobalCommandHistoryEntry restart = history.Record("sudo systemctl restart nginx", "ops@web-1", Web, "/etc/nginx", T0)!;
        history.Complete(restart, 0, TimeSpan.FromSeconds(2));
        GlobalCommandHistoryEntry test = history.Record("nginx -t", "ops@web-1", Web, "/etc/nginx", T0.AddMinutes(1))!;
        history.Complete(test, 1, TimeSpan.FromMilliseconds(80));
        history.Record("psql -c 'select 1'", "pg@db-1", Db, "/var/lib/postgresql", T0.AddMinutes(2));
        history.Record("Get-Process nginx", "PowerShell", null, "C:\\Users\\me", T0.AddMinutes(3));
        return history;
    }

    private static string[] Commands(CommandHistoryViewModel vm) => [.. vm.Rows.Select(row => row.Command)];

    [TestMethod]
    public void Search_IsCaseInsensitive_AndEveryWordMustMatch()
    {
        using var vm = new CommandHistoryViewModel(Sample(), () => null, _ => true);

        Assert.AreSequenceEqual(
            new[] { "Get-Process nginx", "psql -c 'select 1'", "nginx -t", "sudo systemctl restart nginx" }, Commands(vm),
            "最新的在最上面");

        vm.SearchText = "NGINX";
        Assert.HasCount(3, vm.Rows);

        vm.SearchText = "  restart   NGINX ";
        Assert.AreSequenceEqual(new[] { "sudo systemctl restart nginx" }, Commands(vm), "两个词都得命中");

        vm.SearchText = "nginx db-1";
        Assert.IsEmpty(vm.Rows);
        Assert.IsTrue(vm.IsEmpty);

        vm.SearchText = "postgresql";
        Assert.AreSequenceEqual(new[] { "psql -c 'select 1'" }, Commands(vm), "目录里命中也算");
    }

    [TestMethod]
    public void Filters_CurrentHost_AndFailedOnly()
    {
        CommandOrigin? current = new CommandOrigin("ops@web-1", Web, null);
        using var vm = new CommandHistoryViewModel(Sample(), () => current, _ => true);

        vm.ScopeIndex = CommandHistoryViewModel.ScopeCurrentHost;
        Assert.AreSequenceEqual(new[] { "nginx -t", "sudo systemctl restart nginx" }, Commands(vm));

        vm.OnlyFailed = true;
        Assert.AreSequenceEqual(new[] { "nginx -t" }, Commands(vm), "退出码未知的不算失败");

        vm.ScopeIndex = CommandHistoryViewModel.ScopeAllHosts;
        Assert.AreSequenceEqual(new[] { "nginx -t" }, Commands(vm));

        // 本地终端按 shell 名认主机。
        current = new CommandOrigin("PowerShell", null, null);
        vm.OnlyFailed = false;
        vm.ScopeIndex = CommandHistoryViewModel.ScopeCurrentHost;
        Assert.AreSequenceEqual(new[] { "Get-Process nginx" }, Commands(vm));

        // 没有活动终端:「当前会话」筛不出东西,状态行说明原因。
        current = null;
        vm.Refresh();
        Assert.IsEmpty(vm.Rows);
    }

    [TestMethod]
    public void NewHistory_RefreshesTheList_AndKeepsTheSelection()
    {
        GlobalCommandHistoryService history = Sample();
        using var vm = new CommandHistoryViewModel(history, () => null, _ => true);
        vm.SelectedRow = vm.Rows.Single(row => row.Command == "nginx -t");

        history.Record("nginx -s reload", "ops@web-1", Web, null, T0.AddMinutes(4));

        Assert.AreEqual("nginx -s reload", vm.Rows[0].Command);
        Assert.AreEqual("nginx -t", vm.SelectedRow?.Command);
    }

    [TestMethod]
    public void Insert_WritesTheSelectedCommand()
    {
        var inserted = new List<string>();
        using var vm = new CommandHistoryViewModel(Sample(), () => null, command =>
        {
            inserted.Add(command);
            return true;
        });

        Assert.IsFalse(vm.InsertSelected(), "没选中时什么都不写");
        vm.SelectedRow = vm.Rows[^1];
        Assert.IsTrue(vm.InsertSelected());

        Assert.AreSequenceEqual(new[] { "sudo systemctl restart nginx" }, inserted.ToArray());
    }

    [TestMethod]
    public Task Window_ShowsTheFilteredRows_AndMarksFailures() => Session.RunOnUiAsync(() =>
    {
        var vm = new CommandHistoryViewModel(Sample(), () => null, _ => true);
        var window = new CommandHistoryWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            ListBox list = window.FindControl<ListBox>("HistoryList")!;
            Assert.AreEqual(4, list.ItemCount);

            window.FindControl<TextBox>("SearchBox")!.Text = "nginx -T";
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual("nginx -T", vm.SearchText, "搜索框双向绑定到视图模型");
            Assert.AreEqual(1, list.ItemCount);
            CommandHistoryRowViewModel row = (CommandHistoryRowViewModel)list.Items[0]!;
            Assert.AreEqual("1", row.ExitCode);
            Assert.IsTrue(row.IsFailure);
            Assert.AreEqual("80 ms", row.Duration);
        }
        finally
        {
            window.Close();
        }
    });
}
