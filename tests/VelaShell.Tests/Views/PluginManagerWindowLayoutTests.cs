using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Market;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Ui;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>插件管理窗口「已安装」页的布局:行内动作、安装来源排序与筛选。</summary>
[TestClass]
[DoNotParallelize]
public sealed class PluginManagerWindowLayoutTests
{
    private static HeadlessUnitTestSession _session = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vela-manager-ui", Guid.NewGuid().ToString("N"));

    [ClassInitialize]
    public static void ClassInit(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(PluginManagerWindowLayoutTests).Assembly);

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // 留给临时目录。
        }
    }

    private sealed class LatestOnlyMarket(Dictionary<string, PluginMarketVersion> latest) : IPluginMarketClient
    {
        public string BaseUrl => "https://market.test";
        public string[]? InstalledIds { get; private set; }
        public Task<PluginMarketPage> SearchAsync(string? query = null, string sort = "updated", int page = 1,
            string[]? installedIds = null, CancellationToken cancellationToken = default)
        {
            InstalledIds = installedIds;
            return Task.FromResult(new PluginMarketPage { Total = 0, Page = page, Size = 20, Items = [] });
        }
        public Task<PluginMarketDetail> GetDetailAsync(string pluginId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("not used");
        public Task<IReadOnlyDictionary<string, PluginMarketVersion>> GetLatestAsync(IReadOnlyCollection<string> pluginIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, PluginMarketVersion>>(latest);
        public Task DownloadAsync(string pluginId, string version, string destinationPath, IProgress<PluginDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("not used");
    }

    /// <summary>落一个只有清单与占位入口的插件目录(惰性激活,不会真的装载)。</summary>
    private static void DropPlugin(string root, string id, string name, string hostMode, string version = "1.0.0")
    {
        string directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "entry.dll"), "");
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "id": "{{id}}", "version": "{{version}}", "displayName": "{{name}}", "author": "Acme",
              "entry": "entry.dll", "hostMode": "{{hostMode}}",
              "contributes": { "workspaces": [{ "id": "{{id}}", "displayName": "{{name}}" }] },
              "activationEvents": ["onWorkspace:{{id}}"] }
            """);
    }

    [TestMethod]
    public Task Store_ExcludesInstalledIdsAndRefreshesAfterUninstall() => _session.RunOnUiAsync(async () =>
    {
        string user = Path.Combine(_root, "plugins");
        string bundled = Path.Combine(_root, "bundled");
        DropPlugin(bundled, "vela.builtin", "Builtin", "inProcess");
        DropPlugin(user, "acme.redis", "Redis", "inProcess");
        await using PluginManager manager = new(new()
        {
            PluginRoots = [user, bundled],
            UserPluginRoot = user,
            DataRootDirectory = Path.Combine(_root, "data"),
            HostVersion = "2.0.0"
        });
        await manager.StartAsync();
        await manager.DisableAsync("acme.redis");
        var market = new LatestOnlyMarket([]);
        using var vm = new PluginManagerViewModel(manager, null, market);
        Assert.IsNull(market.InstalledIds);
        await vm.Store.EnsureLoadedAsync();
        Assert.AreSequenceEqual(["acme.redis", "vela.builtin"], market.InstalledIds!);
        Assert.IsTrue(await manager.UninstallAsync("acme.redis"));
        for (int i = 0; i < 100 && market.InstalledIds?.Length != 1; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.AreSequenceEqual(["vela.builtin"], market.InstalledIds!);
    });

    [TestMethod]
    public Task InstalledTab_PinsBundledPlugins_ShowsActionsInline_AndFilters() => _session.RunOnUiAsync(async () =>
    {
        string user = Path.Combine(_root, "plugins");
        string bundled = Path.Combine(_root, "bundled");
        DropPlugin(bundled, "vela.builtin", "Zeta Assistant", "inProcess");
        DropPlugin(user, "acme.rdp", "Remote Desktop", "inProcess", "2.1.4");
        DropPlugin(user, "acme.redis", "Redis Client", "inProcess", "2.1.5");
        DropPlugin(user, "acme.mongo", "MongoDB Workbench", "inProcess", "2.1.5");
        await using PluginManager manager = new(new()
        {
            PluginRoots = [user, bundled],
            DataRootDirectory = Path.Combine(_root, "data"),
            UserPluginRoot = user,
            HostVersion = "2.0.0"
        });
        await manager.StartAsync();
        var market = new LatestOnlyMarket(new()
        {
            ["acme.rdp"] = new() { Id = "acme.rdp", Version = "2.1.5" },
            ["acme.mongo"] = new() { Id = "acme.mongo", Version = "2.2.0", MinHostVersion = "3.0.0" }
        });
        using var vm = new PluginManagerViewModel(manager, null, market);
        var window = new PluginManagerWindow { DataContext = vm, Width = 980, Height = 640 };
        window.Show();
        try
        {
            // 构造时已经发起了一次检查更新(重入闸会让这里的第二次直接返回),等它的结果落到列表上。
            for (int i = 0; i < 100 && !vm.HasUpdates; i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            window.UpdateLayout();

            Assert.AreSequenceEqual(["vela.builtin", "acme.mongo", "acme.redis", "acme.rdp"], [.. vm.Plugins.Select(p => p.Id)]);
            Assert.IsTrue(vm.HasUpdates, string.Join("; ", vm.Plugins.Select(p => $"{p.Id}: {p.Error}")));
            Assert.Contains("4", vm.SummaryText);
            PluginRowViewModel blocked = vm.Plugins.Single(p => p.Id == "acme.mongo");
            Assert.IsTrue(blocked.IsUpdateBlocked);
            Assert.IsFalse(blocked.CanUpdate);
            Assert.AreEqual("2.2.0", blocked.AvailableVersion);
            Assert.AreEqual("VelaShell 3.0.0", blocked.UpdateBlocker);
            Assert.AreEqual(PluginUpdateState.Unknown, vm.Plugins.Single(p => p.Id == "acme.redis").UpdateState);

            Button[] buttons = [.. window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)];
            Button update = buttons.Single(b => b.DataContext is PluginRowViewModel { Id: "acme.rdp" }
                                                && b.Theme == window.FindResource("VelaAccentPillCompactButtonTheme"));
            Point position = update.TranslatePoint(default, window)!.Value;
            Assert.IsLessThanOrEqualTo(window.Bounds.Width, position.X + update.Bounds.Width, "更新按钮不该被挤出窗口。");
            double updateY = position.Y;
            vm.Plugins[0].HasTerminalGrant = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            double? logColumn = null;
            foreach (PluginRowViewModel row in vm.Plugins)
            {
                Button[] actions = [.. buttons.Where(b => b.DataContext == row)];
                Button toggle = actions.Single(b => Equals(b.Content, row.ToggleText));
                Button log = actions.Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == row.ViewLogText);
                Point logPosition = log.TranslatePoint(default, window)!.Value;
                double logX = logPosition.X;
                double toggleX = toggle.TranslatePoint(default, window)!.Value.X;
                Assert.AreEqual(logColumn ??= logX, logX);
                if (row.Id == "acme.rdp")
                {
                    Assert.IsLessThan(logX, position.X, "更新按钮应位于常用操作列左侧。");
                    Assert.IsLessThan(logPosition.Y + log.Bounds.Height, updateY, "更新按钮不应落在其他行内操作下方。");
                }
                Assert.IsGreaterThan(logX, toggleX);
                if (row.HasTerminalGrant)
                {
                    Button revoke = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.DataContext == row && Avalonia.Automation.AutomationProperties.GetName(b) == row.RevokeText);
                    Assert.IsLessThan(logX, revoke.TranslatePoint(default, window)!.Value.X);
                }
                Button? uninstall = actions.SingleOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == row.UninstallText);
                Assert.AreEqual(row.Id != "vela.builtin", uninstall is not null);
                if (uninstall is not null) Assert.IsGreaterThan(toggleX, uninstall.TranslatePoint(default, window)!.Value.X);
            }

            vm.FilterText = "redis";
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("acme.redis", vm.Plugins.Single().Id);
            vm.FilterText = "no-such-plugin";
            Assert.IsEmpty(vm.Plugins);
            Assert.IsTrue(vm.HasNoMatches);
            Assert.IsFalse(vm.IsEmpty, "过滤无结果不是「一个插件都没装」。");
            vm.FilterText = null;
            Assert.HasCount(4, vm.Plugins);
            Assert.AreEqual("vela.builtin", vm.Plugins[0].Id);
        }
        finally { window.Close(); }
    });

    private sealed class NullLog : IPluginLogger
    {
        public void Write(PluginLogLevel level, string message, Exception? exception = null) { }
    }

    /// <summary>
    /// 插件自己报的状态:文字与按钮在卡片中段,长了省略、不挤右侧的常用操作;按级别上色;状态一变窗口跟着变,
    /// 行对象与按钮不换(按下去还没松开的按钮不能没了);点按钮跑插件的回调,跑着时按钮不可用;停用后灰显、没有按钮。
    /// </summary>
    [TestMethod]
    [DataRow(980)]
    [DataRow(740)]
    public Task InstalledTab_ShowsThePluginsOwnStatus_AndFollowsItsChanges(double width) => _session.RunOnUiAsync(async () =>
    {
        string user = Path.Combine(_root, "plugins");
        DropPlugin(user, "acme.mail", "Mail", "inProcess");
        DropPlugin(user, "acme.search", "Search", "inProcess");
        DropPlugin(user, "acme.quiet", "Quiet", "inProcess");
        await using PluginManager manager = new(new()
        {
            PluginRoots = [user],
            DataRootDirectory = Path.Combine(_root, "data"),
            UserPluginRoot = user,
            HostVersion = "2.0.0"
        });
        await manager.StartAsync();
        var statuses = new PluginStatusService();
        using PluginStatusSession mail = statuses.Open("acme.mail", new NullLog());
        using PluginStatusSession search = statuses.Open("acme.search", new NullLog());
        int clicks = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task SignIn(CancellationToken _)
        {
            Interlocked.Increment(ref clicks);
            return gate.Task;
        }
        await mail.SetAsync(new() { Text = "还没登录", Level = PluginStatusLevel.Warning, Action = new("登录 _a", SignIn) });
        using var vm = new PluginManagerViewModel(manager, null, statuses: statuses);
        var window = new PluginManagerWindow { DataContext = vm, Width = width, Height = 640 };
        window.Show();
        try
        {
            async Task SettleAsync(Func<bool> until)
            {
                for (int i = 0; i < 100 && !until(); i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                window.UpdateLayout();
            }
            PluginRowViewModel Row(string id) => vm.Plugins.Single(p => p.Id == id);
            TextBlock Line(string id) => window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Classes.Contains("plugin-status") && t.DataContext is PluginRowViewModel row && row.Id == id);
            Button[] Buttons(string id) => [.. window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.DataContext is PluginRowViewModel row && row.Id == id)];
            Button? Action(string id) => Buttons(id).SingleOrDefault(b => Equals(Grid.GetColumn(b), 1)
                && b.Parent is Grid grid && grid.Children.OfType<TextBlock>().Any(t => t.Classes.Contains("plugin-status")));
            Rect BoundsOf(Control control) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);

            await SettleAsync(() => vm.Plugins.Count == 3 && Row("acme.mail").HasPluginStatus);
            Assert.IsFalse(Line("acme.quiet").IsEffectivelyVisible, "没报过状态的插件不多出一行");
            PluginRowViewModel mailRow = Row("acme.mail");
            Assert.AreEqual("还没登录", Line("acme.mail").Text);
            Assert.Contains("warn", Line("acme.mail").Classes);
            Button signIn = Action("acme.mail")!;
            Assert.AreEqual("登录 _a", signIn.GetVisualDescendants().OfType<TextBlock>().Single().Text, "下划线不是访问键");
            Assert.AreEqual("登录 _a", Avalonia.Automation.AutomationProperties.GetName(signIn));

            signIn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(() => Volatile.Read(ref clicks) == 1 && !signIn.IsEnabled);
            Assert.AreEqual(1, clicks);
            Assert.IsFalse(signIn.IsEnabled, "还没跑完,按钮不可用");
            gate.SetResult();
            await SettleAsync(() => signIn.IsEnabled);
            Assert.IsTrue(signIn.IsEnabled);

            // 从后台线程报(插件多半如此),长文字配长按钮。
            string longText = new('状', PluginStatus.MaxTextLength);
            await Task.Run(() => mail.SetAsync(new() { Text = longText, Level = PluginStatusLevel.Error, Action = new("登录 _a", SignIn) }));
            await Task.Run(() => search.SetAsync(new() { Text = "索引 80%" }));
            await SettleAsync(() => mailRow.PluginStatusText == longText && Row("acme.search").HasPluginStatus);
            Assert.AreSame(mailRow, Row("acme.mail"), "状态变了不重建行");
            Assert.AreSame(signIn, Action("acme.mail"), "按钮也还是那一个");
            Assert.Contains("err", Line("acme.mail").Classes);
            Assert.DoesNotContain("warn", Line("acme.mail").Classes);
            Assert.AreEqual(longText, ToolTip.GetTip(Line("acme.mail")), "省略掉的悬停看全");
            Assert.IsNull(Action("acme.search"));
            Rect text = BoundsOf(Line("acme.mail")), button = BoundsOf(signIn);
            Assert.IsGreaterThan(40d, text.Width, "文字被按钮挤没了");
            Assert.IsLessThanOrEqualTo(button.X, text.Right);
            double actions = Buttons("acme.mail").Where(b => b != signIn).Min(b => BoundsOf(b).X);
            Assert.IsLessThanOrEqualTo(actions, button.Right, "状态按钮压住了右侧的常用操作");

            mail.Dispose();
            await SettleAsync(() => mailRow.IsPluginStatusStale);
            Assert.AreEqual(longText, Line("acme.mail").Text);
            Assert.Contains("stale", Line("acme.mail").Classes);
            Assert.DoesNotContain("err", Line("acme.mail").Classes);
            Assert.IsNull(Action("acme.mail"), "没激活就没有按钮");

            await search.SetAsync(null);
            await SettleAsync(() => !Row("acme.search").HasPluginStatus);
            Assert.IsFalse(Line("acme.search").IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [TestMethod]
    [DataRow("SHA256:f4aabca5d3f8ee94a82fa27836d792a860af0820ccf50810b3fa93a7dd121b97", "SHA256:f4aabc…121b97")]
    [DataRow("SHA256:abcdef", "SHA256:abcdef")]
    [DataRow("0123456789abcdef0123", "012345…ef0123")]
    public void Fingerprint_IsShortenedInTheMiddle(string fingerprint, string expected) =>
        Assert.AreEqual(expected, PluginRowViewModel.ShortenFingerprint(fingerprint));
}
