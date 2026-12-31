using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Controls;
using VelaShell.Core.Localization;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class CommandMonitorAndMcpStatusBarTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(CommandMonitorAndMcpStatusBarTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    [TestMethod]
    public void StatusBar_ShowsMcpClientNameAndSudoCountdown_WhileKeepingWholePixelCenterAlignment()
    {
        _session.Dispatch(() =>
        {
            var vm = new StatusBarViewModel
            {
                ConnectionInfo = "SSH • 10.16.4.22:22",
                Status = Strings.Connected,
            };
            DateTimeOffset now = DateTimeOffset.UtcNow;
            vm.ApplyMcpRuntime(new McpServerRuntimeSnapshot(
                IsRunning: true,
                Port: 8391,
                Mode: "Agent",
                Clients:
                [
                    new McpClientSessionInfo(
                        "s-1", "Codex", "codex-mcp-client", "0.42.0",
                        Guid.Empty.ToString(), "lenovo@10.16.4.22:22", "run_command",
                        IsExecuting: false, now, now),
                ]));
            vm.ApplySudoAutoAuthTickets([("ssh:1:prod", "lenovo@10.16.4.22:22", TimeSpan.FromSeconds(892))]);

            Assert.IsTrue(vm.HasMcpClients);
            Assert.Contains("Codex", vm.McpIndicatorText);
            Assert.IsTrue(vm.HasSudoAutoAuth);
            Assert.Contains("14:52", vm.SudoAutoAuthText);

            var bar = new StatusBarView { DataContext = vm };
            var window = new Window { Width = 1440, Content = bar, SizeToContent = SizeToContent.Height };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                Button mcpBtn = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "McpStatusButton");
                Button sudoBtn = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SudoAutoAuthButton");
                Assert.IsTrue(mcpBtn.IsEffectivelyVisible);
                Assert.IsTrue(sudoBtn.IsEffectivelyVisible);
                Assert.AreEqual(12.5, mcpBtn.TranslatePoint(default, bar)!.Value.Y + (mcpBtn.Bounds.Height / 2.0), 1e-6);
                Assert.AreEqual(12.5, sudoBtn.TranslatePoint(default, bar)!.Value.Y + (sudoBtn.Bounds.Height / 2.0), 1e-6);
                Assert.IsEmpty(bar.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t is not CapCenteredTextBlock));
            }
            finally
            {
                window.Close();
            }
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [TestMethod]
    public Task CommandMonitor_StreamsAiAndExternalMcpCommands_FiltersSources_AndStopsInFlightJob() =>
        _session.RunOnUiAsync(async () =>
        {
            var sessionId = Guid.NewGuid();
            var activity = new RemoteExecActivityService();

            using (RemoteExecActivityService.ActiveJobScope aiJob = activity.BeginJob(
                RemoteExecSourceKind.AiAssistant,
                sourceClientName: "",
                pluginId: "velashell.ai",
                sessionId: sessionId,
                endpointDisplay: "lenovo@10.16.4.22:22",
                command: "uname -a",
                isElevated: false,
                initialStatus: RemoteExecJobStatus.Running,
                outerToken: CancellationToken.None))
            {
                aiJob.Append("stdout", "Linux prod 6.8.0\n");
                aiJob.Complete(RemoteExecJobStatus.Succeeded, exitCode: 0);
            }

            using RemoteExecActivityService.ActiveJobScope mcpJob = activity.BeginJob(
                RemoteExecSourceKind.ExternalMcp,
                sourceClientName: "Codex",
                pluginId: "velashell.ai",
                sessionId: sessionId,
                endpointDisplay: "lenovo@10.16.4.22:22",
                command: "docker compose build",
                isElevated: true,
                initialStatus: RemoteExecJobStatus.Running,
                outerToken: CancellationToken.None);
            mcpJob.ReportState(RemoteExecJobStatus.Running, wasAutoAuthenticated: true);
            mcpJob.Append("stdout", "Step 1/4: FROM dotnet/aspnet:11.0\n");

            ISessionMetricsService metrics = Substitute.For<ISessionMetricsService>();
            using var monitorVm = new CommandMonitorViewModel(activity, metrics, _ => "联想02", startTimers: false);
            var window = new CommandMonitorWindow { DataContext = monitorVm };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                Assert.HasCount(2, monitorVm.Jobs);
                Assert.AreEqual("MCP · Codex", monitorVm.Jobs[0].SourceBadgeText);
                Assert.AreEqual(Strings.Get("AiMon_RootAutoBadge"), monitorVm.Jobs[0].RootBadgeText);
                Assert.IsTrue(monitorVm.Jobs[0].IsActive);
                Assert.Contains(row => row.Text.Contains("Step 1/4", StringComparison.Ordinal), monitorVm.OutputRows);

                monitorVm.SetFilterCommand.Execute("ai").Subscribe();
                Assert.HasCount(1, monitorVm.Jobs);
                Assert.AreEqual(Strings.Get("AiMon_SourceAi"), monitorVm.Jobs[0].SourceBadgeText);

                monitorVm.SetFilterCommand.Execute("sudo").Subscribe();
                Assert.HasCount(1, monitorVm.Jobs);
                string runningJobId = monitorVm.Jobs[0].JobId;

                monitorVm.StopJobCommand.Execute(runningJobId).Subscribe();
                Assert.IsTrue(mcpJob.Token.IsCancellationRequested, "点击停止按钮应立即取消进行中的命令令牌。");
                mcpJob.Complete(RemoteExecJobStatus.Failed);
                Dispatcher.UIThread.RunJobs();
                monitorVm.RefreshNow();

                Assert.IsFalse(monitorVm.Jobs[0].IsActive);
                Assert.AreEqual(RemoteExecJobStatus.Cancelled, monitorVm.Jobs[0].Snapshot.Status);
            }
            finally
            {
                window.Close();
            }
            await Task.CompletedTask;
        });
}
