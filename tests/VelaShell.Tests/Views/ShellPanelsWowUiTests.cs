using NSubstitute;
using ReactiveUI;
using ReactiveUI.Primitives.Concurrency;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Notifications;
using VelaShell.Core.Services;
using VelaShell.Core.XServer;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Views;

/// <summary>
/// 全部 15 个主壳面板与浮层组件无头测试：
/// 覆盖 <see cref="TitleBarView" />、<see cref="SidebarView" />、<see cref="SessionTreeView" />、
/// <see cref="SessionTreeFilterBox" />、<see cref="StatusBarView" />、<see cref="ToastHostView" />、
/// <see cref="NotificationPanelView" />、<see cref="CommandPaletteView" />、<see cref="LockScreenView" />、
/// <see cref="QuickCommandsView" />、<see cref="TunnelPanelView" />、<see cref="XServerPanelView" />、
/// <see cref="ResourceMonitorView" />、<see cref="AiAssistantRegionView" /> 与 <see cref="PluginMarketView" />。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("ShellPanelsUI")]
public sealed class ShellPanelsWowUiTests
{
    [TestMethod]
    public void ChromeSidebarTreeAndStatusPanels_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        var mainVm = new MainWindowViewModel();

        // 1. TitleBarView
        var titleBar = new TitleBarView { ViewModel = mainVm, WindowController = session.Session.Window };
        MountAndAssertRendered(session, titleBar, nameof(TitleBarView));

        // 2. SidebarView（展开态 + 折叠态 + 右侧停靠）
        var sidebar = new SidebarView { ViewModel = mainVm.Sidebar, RailOnRight = false };
        MountAndAssertRendered(session, sidebar, nameof(SidebarView));
        mainVm.Sidebar.IsCollapsed = true;
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, sidebar.RootNode).DrawCommands);
        sidebar.SetRailEdge(true);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, sidebar.RootNode).DrawCommands);

        // 3. SessionTreeView & 4. SessionTreeFilterBox
        ISessionRepository repo = Substitute.For<ISessionRepository>();
        repo.GetAllSessionsAsync().Returns(_ => Task.FromResult(new List<SessionProfile>
        {
            new() { Name = "prod-web", Host = "10.0.1.10", Port = 22, Username = "ops" }
        }));
        repo.GetAllGroupsAsync().Returns(_ => Task.FromResult(new List<ServerGroup>()));
        var treeVm = new SessionTreeViewModel(repo);

        var treeView = new SessionTreeView { DataContext = treeVm };
        MountAndAssertRendered(session, treeView, nameof(SessionTreeView));

        var filterBox = new SessionTreeFilterBox { DataContext = treeVm };
        MountAndAssertRendered(session, filterBox, nameof(SessionTreeFilterBox));

        // 5. StatusBarView
        var statusBarVm = new StatusBarViewModel();
        var statusBar = new StatusBarView { DataContext = statusBarVm };
        MountAndAssertRendered(session, statusBar, nameof(StatusBarView));
    });

    [TestMethod]
    public void OverlaysToastsNotificationsPaletteAndLockScreen_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 6. ToastHostView
        var toastVm = new ToastHostViewModel(static (_, _) => new NoopDisposable());
        toastVm.Info("Connected to prod-01");
        var toastHost = new ToastHostView { DataContext = toastVm };
        MountAndAssertRendered(session, toastHost, nameof(ToastHostView));

        // 7. NotificationPanelView
        INotificationCenter notifCenter = Substitute.For<INotificationCenter>();
        notifCenter.Items.Returns([]);
        var notifVm = new NotificationPanelViewModel(notifCenter);
        var notifPanel = new NotificationPanelView { DataContext = notifVm };
        MountAndAssertRendered(session, notifPanel, nameof(NotificationPanelView));

        // 8. CommandPaletteView
        var paletteVm = new CommandPaletteViewModel(static () =>
        [
            new CommandPaletteItem("App", "Open Settings", static () => { }, hint: "Ctrl+,", id: "cmd.settings"),
            new CommandPaletteItem("Session", "New Connection", static () => { }, hint: "Ctrl+N", id: "cmd.new")
        ]);
        paletteVm.Open();
        var paletteView = new CommandPaletteView { DataContext = paletteVm };
        MountAndAssertRendered(session, paletteView, nameof(CommandPaletteView));

        // 9. LockScreenView
        var mainVm = new MainWindowViewModel();
        var lockScreen = new LockScreenView { DataContext = mainVm };
        MountAndAssertRendered(session, lockScreen, nameof(LockScreenView));
    });

    [TestMethod]
    public void QuickCommandsTunnelXServerMonitorAiAndMarketPanels_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 10. QuickCommandsView
        IQuickCommandRepository qcRepo = Substitute.For<IQuickCommandRepository>();
        var qcLibrary = new QuickCommandsViewModel(qcRepo);
        var qcRunner = new QuickCommandRunnerViewModel(qcLibrary);
        var qcView = new QuickCommandsView { DataContext = qcRunner };
        MountAndAssertRendered(session, qcView, nameof(QuickCommandsView));

        // 11. TunnelPanelView
        ITunnelWorkflowService tunnelWorkflow = Substitute.For<ITunnelWorkflowService>();
        var tunnelVm = new TunnelPanelViewModel(tunnelWorkflow);
        var tunnelView = new TunnelPanelView { DataContext = tunnelVm };
        MountAndAssertRendered(session, tunnelView, nameof(TunnelPanelView));

        // 12. XServerPanelView
        ILocalXServer xServer = Substitute.For<ILocalXServer>();
        var toastVm = new ToastHostViewModel(static (_, _) => new NoopDisposable());
        var xServerVm = new XServerToggleViewModel(xServer, toastVm);
        var xServerView = new XServerPanelView { DataContext = xServerVm };
        MountAndAssertRendered(session, xServerView, nameof(XServerPanelView));

        // 13. ResourceMonitorView
        ISessionMetricsService metricsService = Substitute.For<ISessionMetricsService>();
        var monitorVm = new ResourceMonitorViewModel(metricsService, Guid.NewGuid(), "app-server");
        var monitorView = new ResourceMonitorView { DataContext = monitorVm };
        MountAndAssertRendered(session, monitorView, nameof(ResourceMonitorView));

        // 14. AiAssistantRegionView（停靠态 + 收起边条态）
        var aiVm = new AiAssistantRegionViewModel();
        var aiContent = new StubAiContent();
        aiVm.Attach(aiContent, "AI Assistant");
        aiVm.Activate();
        var aiView = new AiAssistantRegionView { DataContext = aiVm };
        MountAndAssertRendered(session, aiView, nameof(AiAssistantRegionView));
        aiVm.Collapse();
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, aiView.RootNode).DrawCommands);

        // 15. PluginMarketView
        string tempPluginRoot = Path.Combine(Path.GetTempPath(), $"vela-market-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPluginRoot);
        try
        {
            var manager = new PluginManager(new PluginManagerOptions
            {
                PluginRoots = [tempPluginRoot],
                DataRootDirectory = tempPluginRoot
            });
            using var marketVm = new PluginMarketViewModel(manager, market: null);
            var marketView = new PluginMarketView(marketVm);
            MountAndAssertRendered(session, marketView, nameof(PluginMarketView));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempPluginRoot))
                {
                    Directory.Delete(tempPluginRoot, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    });

    [TestMethod]
    public async Task LockScreenView_CrossThreadUnlockAndRxScheduler_MarshalsOntoUiThread() => await HeadlessUi.RunOnUiAsync(async session =>
    {
        ISequencer previous = RxSchedulers.MainThreadScheduler;
        RxSchedulers.MainThreadScheduler = new SynchronizationContextSequencer(SynchronizationContext.Current!);
        try
        {
            IMasterPasswordService masterPassword = Substitute.For<IMasterPasswordService>();
            masterPassword.IsEnabled.Returns(true);
            masterPassword.IsLocked.Returns(true);
            masterPassword.UnlockedWithRecoveryCode.Returns(false);
            masterPassword.GetStatus().Returns(new MasterKeyStatus
            {
                Protection = MasterKeyProtection.UserBoundFile,
                MasterPasswordEnabled = true,
            });

            var mainVm = new MainWindowViewModel(masterPassword: masterPassword);
            var lockScreen = new LockScreenView { DataContext = mainVm };
            MountAndAssertRendered(session, lockScreen, nameof(LockScreenView));

            // 1. 先加载出真实锁屏表单，再直接从后台线程触发 CompleteLockScreen
            //    （完整覆盖 OnHostPropertyChanged -> BindForm(null) -> ClearBuffers -> ArcScopedState.Value）
            Task<bool> unlockTask = mainVm.WaitForLockScreenAsync();
            for (int i = 0; i < 40 && mainVm.LockScreen is null; i++)
            {
                await Task.Delay(10);
                session.PumpPending();
            }
            Assert.IsNotNull(mainVm.LockScreen, "LockScreen form should be loaded before testing unlock.");
            _ = session.RenderFrame();

            Exception? backgroundError = null;
            await Task.Run(() =>
            {
                try
                {
                    mainVm.CompleteLockScreen(unlocked: true);
                }
                catch (Exception ex)
                {
                    backgroundError = ex;
                }
            });
            session.PumpPending();
            _ = session.RenderFrame();

            Assert.IsNull(backgroundError, $"Background CompleteLockScreen threw: {backgroundError}");
            bool unlockResult = await unlockTask;
            Assert.IsTrue(unlockResult);
            Assert.IsFalse(mainVm.IsLockScreenVisible);

            // 2. 验证经 RxSchedulers.MainThreadScheduler 投递的 Unlocked 回调严格落在 UI 线程执行
            int uiThreadId = Environment.CurrentManagedThreadId;
            int callbackThreadId = -1;
            var scheduledDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Task.Run(() =>
            {
                RxSchedulers.MainThreadScheduler.Schedule(() =>
                {
                    callbackThreadId = Environment.CurrentManagedThreadId;
                    mainVm.OnSecretsUnlocked();
                    scheduledDone.TrySetResult();
                });
            });
            session.PumpPending();
            await scheduledDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(uiThreadId, callbackThreadId);
        }
        finally
        {
            RxSchedulers.MainThreadScheduler = previous;
        }
    });

    private static void MountAndAssertRendered(WowUiTestSession session, WowComponent component, string name) =>
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, component, name);

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class StubAiContent : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeId root = ctx.CreateElement(ElementTag.Div, "StubAiContent");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration { Width = 320f, Height = 240f });
            ctx.CreateText(root, "AI Ready", "StubAiContent.Text");
            return root;
        }
    }
}
