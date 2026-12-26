using NSubstitute;
using VelaShell.Core.Diagnostics;
using VelaShell.Core.Data;
using VelaShell.Core.Layouts;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Processes;
using VelaShell.Core.Recording;
using VelaShell.Core.Services;
using VelaShell.Core.Sftp;
using VelaShell.Docking.Model;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Services.Layouts;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using ViewModelUiHost = VelaShell.Tests.ViewModels.ViewModelUiHost;

namespace VelaShell.Tests.Views;

/// <summary>
/// 全部 18 个独立工具窗口（<see cref="VelaToolWindowComponent" />）在 <see cref="WowUiTestSession" /> 下的
/// 无头挂载与首帧渲染回归测试，确保零异常且产出非空节点与绘制指令。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("ToolWindowsUI")]
public sealed class ToolWindowsWowUiTests
{
    [TestMethod]
    public void AuditChannelHistoryBookmarksSyncAndLayoutWindows_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 1. AuditLogView
        IAuditLogService auditService = Substitute.For<IAuditLogService>();
        var auditView = new AuditLogView(new AuditLogViewModel(auditService));
        MountAndAssertRendered(session, auditView, nameof(AuditLogView));

        // 2. ChannelManagerWindow
        var mainVm = new MainWindowViewModel();
        var channelWindow = new ChannelManagerWindow(new ChannelManagerViewModel(mainVm));
        MountAndAssertRendered(session, channelWindow, nameof(ChannelManagerWindow));

        // 3. CommandHistoryWindow
        var historyService = new GlobalCommandHistoryService(store: null);
        var historyVm = new CommandHistoryViewModel(historyService, static () => null, static _ => false);
        var historyWindow = new CommandHistoryWindow(historyVm);
        MountAndAssertRendered(session, historyWindow, nameof(CommandHistoryWindow));

        // 4. DirectoryBookmarksWindow
        ISftpService sftp = CreateEmptySftp();
        var profile = new SessionProfile { Name = "srv-bookmarks", Host = "10.0.0.5", Port = 22, Username = "ops" };
        var sftpVm = new SftpDocumentViewModel(
            profile,
            Guid.NewGuid(),
            static (_, _) => Task.CompletedTask,
            sftp,
            new TransferOptions());
        var bookmarksWindow = new DirectoryBookmarksWindow(sftpVm);
        MountAndAssertRendered(session, bookmarksWindow, nameof(DirectoryBookmarksWindow));

        // 5. DirectorySyncWindow
        var remotePane = new FileBrowserViewModel(sftp, Guid.NewGuid()) { TransferOptions = new TransferOptions() };
        var syncVm = new DirectorySyncViewModel(
            sftp,
            Guid.NewGuid(),
            remotePane,
            new DirectorySyncSettings(),
            Path.GetTempPath(),
            "/srv/app",
            inferRemotePrecision: false,
            serverName: "srv-sync");
        var syncWindow = new DirectorySyncWindow(syncVm);
        MountAndAssertRendered(session, syncWindow, nameof(DirectorySyncWindow));

        // 6. LayoutTemplatesWindow
        ILayoutDocumentOpener opener = Substitute.For<ILayoutDocumentOpener>();
        var layoutVm = new LayoutTemplatesViewModel(
            new LayoutTemplateStore(store: null),
            new DockWorkspace(),
            opener,
            static _ => null,
            static _ => Task.FromResult(false),
            new ToastHostViewModel(static (_, _) => new NoopDisposable()));
        var layoutWindow = new LayoutTemplatesWindow(layoutVm);
        MountAndAssertRendered(session, layoutWindow, nameof(LayoutTemplatesWindow));
    });

    [TestMethod]
    public void PluginAndProcessAndRecordingAndEditorWindows_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 7. PluginLogWindow
        var pluginLogVm = new PluginLogViewModel(
            "velashell.sample",
            "Sample Plugin",
            static () => new PluginLogTail("2026-12-19 [INF] Plugin ready\n", null, false),
            Path.GetTempPath());
        var pluginLogWindow = new PluginLogWindow(pluginLogVm);
        MountAndAssertRendered(session, pluginLogWindow, nameof(PluginLogWindow));

        // 8. PluginManagerWindow
        string tempPluginRoot = Path.Combine(Path.GetTempPath(), $"vela-plug-win-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPluginRoot);
        try
        {
            var manager = new PluginManager(new PluginManagerOptions
            {
                PluginRoots = [tempPluginRoot],
                DataRootDirectory = tempPluginRoot
            });
            var pluginMgrVm = new PluginManagerViewModel(manager, gate: null);
            var pluginMgrWindow = new PluginManagerWindow(pluginMgrVm);
            MountAndAssertRendered(session, pluginMgrWindow, nameof(PluginManagerWindow));
        }
        finally
        {
            TryDeleteDir(tempPluginRoot);
        }

        // 9. PluginPanelWindow
        var pluginPanelWindow = new PluginPanelWindow("Custom Panel", new SimpleBodyComponent("panel-body"));
        MountAndAssertRendered(session, pluginPanelWindow, nameof(PluginPanelWindow));

        // 10. ProcessManagerView
        IRemoteProcessService procService = Substitute.For<IRemoteProcessService>();
        var procView = new ProcessManagerView(new ProcessManagerViewModel(procService, Guid.NewGuid(), "srv-proc"));
        MountAndAssertRendered(session, procView, nameof(ProcessManagerView));

        // 11. RecordingPlayerView
        ISessionRecordingStore recordingStore = Substitute.For<ISessionRecordingStore>();
        var recView = new RecordingPlayerView(new RecordingPlayerViewModel(recordingStore));
        MountAndAssertRendered(session, recView, nameof(RecordingPlayerView));

        // 12. RemoteFileEditorView
        string tempDir = Path.Combine(Path.GetTempPath(), $"vela-rfe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempFile = Path.Combine(tempDir, "nginx.conf");
        File.WriteAllText(tempFile, "worker_processes auto;\n");
        try
        {
            var editor = new RemoteFileEditorView(
                "nginx.conf",
                "/etc/nginx/nginx.conf",
                tempFile,
                static () => Task.CompletedTask);
            MountAndAssertRendered(session, editor, nameof(RemoteFileEditorView));
            Assert.IsFalse(editor.IsDirtyForTest);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    });

    [TestMethod]
    public void SearchMonitorHealthInfoTailscaleAndTraceRouteWindows_MountAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 13. RemoteSearchWindow
        IRemoteSearchService searchService = Substitute.For<IRemoteSearchService>();
        var remotePane = new FileBrowserViewModel(CreateEmptySftp(), Guid.NewGuid()) { TransferOptions = new TransferOptions() };
        var remoteSearchWindow = new RemoteSearchWindow(new RemoteSearchViewModel(searchService, remotePane));
        MountAndAssertRendered(session, remoteSearchWindow, nameof(RemoteSearchWindow));

        // 14. ResourceMonitorWindow
        ISessionMetricsService metricsService = Substitute.For<ISessionMetricsService>();
        var resMonWindow = new ResourceMonitorWindow(
            new ResourceMonitorWindowViewModel(metricsService, Guid.NewGuid(), "prod-node-1"));
        MountAndAssertRendered(session, resMonWindow, nameof(ResourceMonitorWindow));

        // 15. SessionHealthCheckWindow
        IConnectionDiagnosticsService diagService = Substitute.For<IConnectionDiagnosticsService>();
        var healthWindow = new SessionHealthCheckWindow(new SessionHealthCheckViewModel(diagService));
        MountAndAssertRendered(session, healthWindow, nameof(SessionHealthCheckWindow));

        // 16. SshConnectionInfoWindow
        var infoWindow = new SshConnectionInfoWindow(new SshConnectionInfoViewModel("prod-ssh", static () => null));
        MountAndAssertRendered(session, infoWindow, nameof(SshConnectionInfoWindow));

        // 17. TailscaleSshCheckView
        var tsVm = new TailscaleSshCheckViewModel(
            "ops@tailnet-host",
            new Uri("https://login.tailscale.com/a/check-demo"),
            static _ => Task.FromResult(true),
            static _ => Task.CompletedTask,
            static () => { });
        var tsView = new TailscaleSshCheckView(tsVm);
        MountAndAssertRendered(session, tsView, nameof(TailscaleSshCheckView));

        // 18. TraceRouteWindow
        ITraceRouteService traceService = Substitute.For<ITraceRouteService>();
        var traceWindow = new TraceRouteWindow(new TraceRouteViewModel(traceService));
        MountAndAssertRendered(session, traceWindow, nameof(TraceRouteWindow));
    });

    [TestMethod]
    public void ProcessManagerAndRecordingPlayer_ExposeContextMenuSubmenuAndChromeTips() => HeadlessUi.RunOnUi(session =>
    {
        IRemoteProcessService procService = Substitute.For<IRemoteProcessService>();
        var procVm = new ProcessManagerViewModel(procService, Guid.NewGuid(), "srv-proc");
        var procView = session.Mount(new ProcessManagerView(procVm));
        WowUiViewTestHelpers.AssertRendered(session, nameof(ProcessManagerView), procView.RootNode);

        ArcContextMenu menu = procView.MountedChildren.OfType<ArcContextMenu>().Single();
        ArcMenuItem prioItem = menu.Items.Single(item => item.Key == "ctx-prio");
        Assert.IsNotNull(prioItem.Children);
        Assert.HasCount(6, prioItem.Children, "进程右键菜单的优先级子菜单应包含 6 个档位。");

        ISessionRecordingStore recordingStore = Substitute.For<ISessionRecordingStore>();
        var recView = session.Mount(new RecordingPlayerView(new RecordingPlayerViewModel(recordingStore)));
        WowUiViewTestHelpers.AssertRendered(session, nameof(RecordingPlayerView), recView.RootNode);

        SecondaryTitleBar titleBar = recView.MountedChildren.OfType<SecondaryTitleBar>().Single();
        Assert.IsFalse(titleBar.ShowMinimize, "录制回放中心标题栏应与原版一致，不显示最小化按钮。");
        Assert.AreEqual(LocalizedStrings.Instance["Recorder_MaximizeTip"], titleBar.MaximizeTooltip);

        ushort gripAtom = CssAtomRegistry.Intern("vela-rec-resize-grip");
        Assert.IsTrue(
            ViewModelUiHost.NodesAndSelf(session.Arena, recView.RootNode)
                .Any(id => session.Arena.GetClassAtoms(id).Contains(gripAtom)),
            "录制回放中心应挂载右下角缩放手柄节点。");
        ArcTooltip? gripTip = recView.ResizeGripTooltipForTest;
        Assert.IsNotNull(gripTip, "录制回放中心右下角缩放手柄应挂载 ArcTooltip。");
        Assert.IsTrue(session.Arena.IsAlive(gripTip.RootNode));
        Assert.AreEqual(LocalizedStrings.Instance["Recorder_ResizeTip"], gripTip.Text);
    });

    private static void MountAndAssertRendered(WowUiTestSession session, WowComponent component, string name) =>
        _ = WowUiViewTestHelpers.MountAndAssertRendered(session, component, name);

    private static ISftpService CreateEmptySftp()
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        sftp.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new List<RemoteFileInfo>()));
        return sftp;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class SimpleBodyComponent(string label) : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeId root = ctx.CreateElement(ElementTag.Div, $"SimpleBody.{label}");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration { Width = 300f, Height = 120f });
            ctx.CreateText(root, label, $"SimpleBody.Text.{label}");
            return root;
        }
    }
}
