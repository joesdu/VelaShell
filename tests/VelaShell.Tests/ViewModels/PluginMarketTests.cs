using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Market;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;

namespace VelaShell.Tests.ViewModels;

[TestClass]
[TestCategory("Plugins")]
public sealed class PluginMarketTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vela-market-ui", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private PluginManager Manager() => new(new()
    {
        PluginRoots = [],
        DataRootDirectory = Path.Combine(_root, "data"),
        UserPluginRoot = Path.Combine(_root, "plugins"),
        HostVersion = "2.0.0"
    });

    private static PluginMarketEntry Entry(string id) => new() { Id = id, DisplayName = id };
    private static PluginMarketDetail Detail(string id, string version = "1.0.0") => new()
    {
        Id = id,
        DisplayName = id,
        Versions = [new() { Version = version }],
        DescriptionMarkdown = "# Description"
    };

    private sealed class Market : IPluginMarketClient
    {
        public string BaseUrl => "https://market.test";
        public int SearchCalls { get; private set; }
        public Func<string?, int, CancellationToken, Task<PluginMarketPage>> Search { get; set; } = (_, page, _) =>
            Task.FromResult(new PluginMarketPage { Total = 0, Page = page, Size = 20, Items = [] });
        public Func<string, CancellationToken, Task<PluginMarketDetail>> ReadDetail { get; set; } = (id, _) =>
            Task.FromResult(Detail(id));
        public Task<PluginMarketPage> SearchAsync(string? query = null, string sort = "updated", int page = 1, string[]? installedIds = null, CancellationToken cancellationToken = default)
        {
            SearchCalls++;
            return Search(query, page, cancellationToken);
        }
        public Task<PluginMarketDetail> GetDetailAsync(string pluginId, CancellationToken cancellationToken = default) => ReadDetail(pluginId, cancellationToken);
        public Task<IReadOnlyDictionary<string, PluginMarketVersion>> GetLatestAsync(IReadOnlyCollection<string> pluginIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, PluginMarketVersion>>(new Dictionary<string, PluginMarketVersion>());
        public Func<IProgress<PluginDownloadProgress>?, CancellationToken, Task> Download { get; set; } = (_, _) =>
            throw new InvalidOperationException("No test should download a production plugin.");
        public string? DownloadPath { get; private set; }
        public Task DownloadAsync(string pluginId, string version, string destinationPath, IProgress<PluginDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            DownloadPath = destinationPath;
            File.WriteAllText(destinationPath + ".partial", "partial download");
            return Download(progress, cancellationToken);
        }
    }

    [TestMethod]
    public Task Search_IsLazyAndIgnoresAResponseFromThePreviousQuery() => ViewModelUiHost.RunOnUiAsync(async () =>
    {
        await using PluginManager manager = Manager();
        var old = new TaskCompletionSource<PluginMarketPage>();
        CancellationToken oldToken = default;
        var market = new Market
        {
            Search = (query, page, token) =>
            {
                if (query == "old") { oldToken = token; return old.Task; }
                return Task.FromResult(new PluginMarketPage { Total = 0, Page = page, Size = 20, Items = [] });
            }
        };
        using var vm = new PluginMarketViewModel(manager, market);
        Assert.AreEqual(0, market.SearchCalls);
        vm.Query = "old";
        Task previous = vm.SearchAsync();
        vm.Query = "new";
        await vm.SearchAsync();
        Assert.IsTrue(oldToken.IsCancellationRequested);
        old.SetResult(new() { Total = 1, Page = 1, Size = 20, Items = [Entry("old")] });
        await previous;
        Assert.IsEmpty(vm.Entries);
        Assert.IsTrue(vm.IsEmpty);
        Assert.IsFalse(vm.IsLoading);
    });

    [TestMethod]
    public Task Detail_SelectionAndCloseRejectLateResults() => ViewModelUiHost.RunOnUiAsync(async session =>
    {
        await using PluginManager manager = Manager();
        var old = new TaskCompletionSource<PluginMarketDetail>();
        var closed = new TaskCompletionSource<PluginMarketDetail>();
        CancellationToken oldToken = default;
        CancellationToken closedToken = default;
        var market = new Market
        {
            ReadDetail = (id, token) =>
            {
                if (id == "old") { oldToken = token; return old.Task; }
                if (id == "closed") { closedToken = token; return closed.Task; }
                return Task.FromResult(Detail(id));
            }
        };
        using var vm = new PluginMarketViewModel(manager, market);
        Assert.AreEqual("", vm.DetailDisplayName);
        Assert.AreEqual("", vm.DetailId);
        Assert.AreEqual("", vm.DetailSummary);
        vm.SelectedEntry = Entry("old");
        vm.SelectedEntry = Entry("new");
        Assert.IsTrue(oldToken.IsCancellationRequested);
        old.SetResult(Detail("old"));
        await Task.Yield();
        ViewModelUiHost.DrainUi(session);
        Assert.AreEqual("new", vm.Detail!.Id);
        Assert.AreEqual("new", vm.DetailDisplayName);
        Assert.AreEqual("new", vm.DetailId);
        Assert.AreEqual("", vm.DetailSummary);
        vm.SelectedEntry = Entry("closed");
        vm.Dispose();
        Assert.IsTrue(closedToken.IsCancellationRequested);
        closed.SetResult(Detail("closed"));
        await Task.Yield();
        ViewModelUiHost.DrainUi(session);
        Assert.IsNull(vm.Detail);
    });

    [TestMethod]
    public Task FailuresRemainRetryableAndCompatibilityUsesTheSelectedStableVersion() => ViewModelUiHost.RunOnUiAsync(async () =>
    {
        await using PluginManager manager = Manager();
        var market = new Market { Search = (_, _, _) => throw new HttpRequestException("offline") };
        using var vm = new PluginMarketViewModel(manager, market);
        await vm.SearchAsync();
        Assert.IsNotNull(vm.SearchError);
        Assert.IsFalse(vm.IsEmpty);
        market.Search = (_, page, _) => Task.FromResult(new PluginMarketPage { Total = 21, Page = page, Size = 20, Items = [Entry("test")] });
        market.ReadDetail = (id, _) => Task.FromResult(Detail(id) with
        {
            Versions = [new() { Version = "5.0.0-beta.1" }, new() { Version = "1.0.0" },
                new() { Version = "2.0.0", MinHostVersion = "999.0.0" }, new() { Version = "garbage" }]
        });
        await vm.RetrySearchAsync();
        Assert.IsNull(vm.SearchError);
        Assert.IsTrue(vm.CanNext);
        Assert.AreEqual("2.0.0", vm.Release!.Version);
        Assert.IsFalse(vm.CanInstall);
        Assert.IsNotNull(vm.Blocker);
        Assert.IsNull(vm.CreateInstallRequest());
        await vm.NextAsync();
        Assert.IsFalse(vm.CanNext);
        Assert.IsTrue(vm.CanPrevious);
        market.ReadDetail = (id, _) => Task.FromResult(Detail(id));
        await vm.LoadDetailAsync();
        Assert.IsTrue(vm.CanInstall);
        Assert.AreEqual("test", vm.CreateInstallRequest()!.Id);
        vm.IsInstalling = true;
        Assert.IsFalse(vm.CanInstall);
    });

    [TestMethod]
    public Task CancelDownload_StopsTheRequestAndClearsDeterminateProgress() => ViewModelUiHost.RunOnUiAsync(async session =>
    {
        await using PluginManager manager = Manager();
        var market = new Market
        {
            Download = async (progress, token) =>
            {
                progress!.Report(new(512, 1024, 128));
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        using var vm = new PluginMarketViewModel(manager, market, _root);
        Task<string?> download = vm.DownloadAsync(new() { Id = "acme.test", Version = "1.0.0" });
        await Task.Yield();
        ViewModelUiHost.DrainUi(session);
        Assert.IsTrue(vm.IsDownloading);
        Assert.IsTrue(vm.HasDownloadProgress);
        Assert.AreEqual(50, vm.DownloadProgress);
        Assert.Contains("512 B", vm.TransferSizeText);
        Assert.Contains("128 B", vm.TransferSpeedText);
        Assert.Contains("00:04", vm.TransferEtaText);
        vm.CancelDownload();
        string? cancelled = await download;
        Assert.IsNull(cancelled);
        Assert.IsFalse(File.Exists(market.DownloadPath + ".partial"));
        Assert.IsFalse(File.Exists(market.DownloadPath + ".lease"));
        Assert.IsFalse(vm.IsDownloading);
        Assert.IsFalse(vm.HasDownloadProgress);
        Assert.IsNotNull(vm.OperationNotice);
        vm.IsInstalling = true;
        Assert.IsNull(vm.OperationNotice, "A new operation must not retain the previous cancellation notice.");
    });

    [TestMethod]
    public Task TransferFooter_FollowsDownloadAcrossTabsAndHandlesUnknownSize() => ViewModelUiHost.RunOnUiAsync(async session =>
    {
        await using PluginManager manager = Manager();
        IProgress<PluginDownloadProgress>? feed = null;
        var market = new Market { Download = (progress, token) => { feed = progress; return Task.Delay(Timeout.InfiniteTimeSpan, token); } };
        using var vm = new PluginManagerViewModel(manager, null, market);
        PluginManagerWindow window = session.Mount(new PluginManagerWindow(vm));
        try
        {
            vm.IsPackageBusy = true;
            Task<string?> pending = vm.Store.DownloadAsync(new() { Id = "acme.test", Version = "2.2.0" }, "Remote Desktop");
            feed!.Report(new(4096, null, 1024));
            await Task.Yield();
            ViewModelUiHost.DrainAndRender(session);
            List<string> texts = ViewModelUiHost.CollectTexts(session.Arena, window.RootNode);
            Assert.Contains(vm.Store.TransferTitle, texts);
            Assert.Contains("v2.2.0", texts);
            Assert.IsFalse(vm.Store.HasDownloadProgress);
            Assert.Contains("Remote Desktop", vm.Store.TransferTitle);
            Assert.AreEqual("v2.2.0", vm.Store.TransferVersion);
            Assert.Contains("KB", vm.Store.TransferSizeText);
            Assert.IsEmpty(vm.Store.TransferEtaText);
            Assert.IsEmpty(vm.Store.TransferPercentText);

            ClickMarketTab(session, window);
            feed.Report(new(5120, 10240, 1024));
            await Task.Yield();
            ViewModelUiHost.DrainAndRender(session);
            texts = ViewModelUiHost.CollectTexts(session.Arena, window.RootNode);
            Assert.Contains(vm.Store.TransferTitle, texts);
            Assert.Contains(vm.Store.TransferPercentText, texts);
            Assert.IsTrue(vm.Store.HasDownloadProgress);
            Assert.AreEqual(50, vm.Store.DownloadProgress);
            Assert.Contains("00:05", vm.Store.TransferEtaText);

            string titleBeforeCancel = vm.Store.TransferTitle;
            vm.Store.CancelDownload();
            string? cancelled = await pending;
            Assert.IsNull(cancelled);
            ViewModelUiHost.DrainAndRender(session);
            Assert.IsFalse(vm.Store.IsDownloading);
            texts = ViewModelUiHost.CollectTexts(session.Arena, window.RootNode);
            Assert.DoesNotContain(titleBeforeCancel, texts);
        }
        finally
        {
            window.Unmount(session.Arena);
        }
    }, width: 740, height: 520);

    [TestMethod]
    public Task Download_KeepsOwnershipThroughConfirmationAndCleansFailures() => ViewModelUiHost.RunOnUiAsync(async () =>
    {
        await using PluginManager manager = Manager();
        var market = new Market { Download = (_, _) => Task.CompletedTask };
        using var vm = new PluginMarketViewModel(manager, market, _root);
        string? path = await vm.DownloadAsync(new() { Id = "acme.test", Version = "1.0.0" });
        Assert.IsNotNull(path);
        try
        {
            PluginPackageDownloads.Sweep(_root);
            Assert.IsTrue(File.Exists(path + ".lease"));
            Assert.IsTrue(File.Exists(path + ".partial"));
        }
        finally { PluginManagerViewModel.DiscardDownloadedUpdate(path); }
        Assert.IsFalse(File.Exists(path + ".partial"));
        Assert.IsFalse(File.Exists(path + ".lease"));
        market.Download = (_, _) => throw new IOException("interrupted");
        string? failed = await vm.DownloadAsync(new() { Id = "acme.test", Version = "1.0.0" });
        Assert.IsNull(failed);
        Assert.IsFalse(File.Exists(market.DownloadPath + ".partial"));
        Assert.IsFalse(File.Exists(market.DownloadPath + ".lease"));
    });

    [TestMethod]
    public Task FailedInstallationReturnsFalseInsteadOfAuthorizingPublisherTrust() => ViewModelUiHost.RunOnUiAsync(async () =>
    {
        await using PluginManager manager = Manager();
        using var vm = new PluginManagerViewModel(manager, null);
        bool installed = await vm.InstallFromVpxAsync(Path.Combine(_root, "missing.vpx"));
        Assert.IsFalse(installed);
    });

    [TestMethod]
    [DataRow(740)]
    [DataRow(980)]
    public Task Window_LoadsStoreOnlyOnEntryAndKeepsInstallActionInsideNarrowLayout(int width) => ViewModelUiHost.RunOnUiAsync(async session =>
    {
        await using PluginManager manager = Manager();
        var market = new Market
        {
            Search = (_, page, _) => Task.FromResult(new PluginMarketPage { Total = 1, Page = page, Size = 20, Items = [Entry("acme.plugin")] }),
            ReadDetail = (id, _) => Task.FromResult(Detail(id) with
            {
                DisplayName = string.Concat(Enumerable.Repeat("Very long plugin name 插件名称 ", 8)),
                DescriptionMarkdown = string.Concat(Enumerable.Repeat("## Description\nLong content\n\n", 60))
            })
        };
        using var vm = new PluginManagerViewModel(manager, null, market);
        PluginManagerWindow window = session.Mount(new PluginManagerWindow(vm));
        try
        {
            ViewModelUiHost.DrainAndRender(session);
            Assert.AreEqual(0, market.SearchCalls);

            ClickMarketTab(session, window);
            for (int i = 0; i < 100 && !vm.Store.HasDetail; i++)
            {
                ViewModelUiHost.DrainAndRender(session);
                await Task.Delay(5);
            }
            ViewModelUiHost.DrainAndRender(session);

            Assert.AreEqual(1, market.SearchCalls);
            NodeId installText = ViewModelUiHost.NodesAndSelf(session.Arena, window.RootNode)
                .First(n => session.Arena.GetText(n) == vm.Store.InstallText);
            NodeId installButton = installText;
            while (!installButton.IsNone && session.Arena.GetTag(installButton) != ElementTag.Button)
            {
                installButton = session.Arena.GetTopology(installButton).Parent;
            }
            Assert.IsFalse(installButton.IsNone, "Install text must be inside an interactive button node.");
            Assert.AreEqual(
                ElementStateFlags.None,
                session.Arena.GetState(installButton) & ElementStateFlags.Disabled,
                "Install button must be enabled.");
            LayoutRect installBox = session.Arena.GetBoxModel(installButton).BorderBox;
            Assert.IsGreaterThan(0f, installBox.Width);
            Assert.IsGreaterThan(0f, installBox.Height);
            Assert.IsTrue(
                installBox.X >= 0 && installBox.Right <= width,
                $"Install button X bounds [{installBox.X}, {installBox.Right}] exceeded window width {width}.");
            Assert.IsTrue(
                installBox.Y >= 0 && installBox.Bottom <= 520,
                $"Install button Y bounds [{installBox.Y}, {installBox.Bottom}] exceeded window height 520.");

            NodeId entryText = ViewModelUiHost.NodesAndSelf(session.Arena, window.RootNode)
                .First(n => session.Arena.GetText(n) == "acme.plugin");
            NodeId entryButton = session.Arena.GetTopology(entryText).Parent;
            Assert.IsGreaterThan(150f, session.Arena.GetBoxModel(entryButton).BorderBox.Width);
        }
        finally
        {
            window.Unmount(session.Arena);
        }
    }, width: width, height: 520);

    private static void ClickMarketTab(VelaShell.Tests.TestSupport.WowUiTestSession session, PluginManagerWindow window)
    {
        string marketLabel = VelaShell.Localization.LocalizedStrings.Instance["PluginManager_Market"];
        NodeId tabText = ViewModelUiHost.NodesAndSelf(session.Arena, window.RootNode)
            .First(n => session.Arena.GetText(n) == marketLabel);
        NodeId tabButton = tabText;
        while (!tabButton.IsNone && session.Arena.GetTag(tabButton) != ElementTag.Button)
        {
            tabButton = session.Arena.GetTopology(tabButton).Parent;
        }
        Assert.IsFalse(tabButton.IsNone, "Market tab button must exist.");
        LayoutRect box = session.Arena.GetBoxModel(tabButton).BorderBox;
        float cx = box.X + (box.Width * 0.5f);
        float cy = box.Y + (box.Height * 0.5f);
        session.Session.Input.OnPointerMoved(cx, cy);
        session.Session.Input.OnPointerDown(cx, cy);
        session.Session.Input.OnPointerUp(cx, cy);
    }
}
