using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Localization;
using VelaShell.PluginSdk.Protocols;
using VelaShell.PluginSdk.Workspaces;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Views;

/// <summary>
/// 会话标签头就地编辑回归测试(#927):覆盖 Enter 提交、Esc 取消、清空恢复默认、
/// 编缉期间暂挂窗口级快捷键状态、跨 SFTP / 插件工作台标签统一生效与关闭标签不泄漏状态。
/// </summary>
[TestClass]
[TestCategory("Docking")]
public sealed class TabInlineRenameUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TabInlineRenameUiTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    private static LocalShellInfo DeferredShell() => new("pwsh", "PowerShell", "pwsh", Elevated: true);

    [TestMethod]
    public Task TerminalTab_InlineRename_EnterCommits_EscCancels_AndBlankResets() =>
        _session.RunOnUiAsync(async () =>
        {
            var vm = new MainWindowViewModel(terminalEmulatorFactory: () => FakeTerminal.Emulator());
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);

            TerminalDocument secondDoc = vm.Layout.AllDocuments().OfType<TerminalDocument>().Last();
            Assert.AreEqual("PowerShell #2", secondDoc.Title);

            var dockControl = new DockWorkspaceControl { Workspace = vm.Layout };
            var window = new Window { Width = 900, Height = 500, Content = dockControl };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                DockTabItem tabItem = window.GetVisualDescendants()
                    .OfType<DockTabItem>()
                    .Single(item => ReferenceEquals(item.DataContext, secondDoc));
                TextBox editor = tabItem.FindControl<TextBox>(DockTabItemBase.TitleEditorName)!;
                TextBlock titleText = tabItem.FindControl<TextBlock>(DockTabItemBase.TitleTextName)!;

                // 经命令注册表(Ctrl+Shift+R / 命令面板同一入口)启动就地编辑。
                Assert.IsTrue(vm.Commands.Execute("tab.rename"));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(tabItem.IsEditingTitle);
                Assert.IsTrue(vm.Layout.IsRenamingTab, "编辑期间应标记 IsRenamingTab 以暂挂主窗口 KeyBindings");
                Assert.IsTrue(editor.IsVisible);
                Assert.IsFalse(titleText.IsVisible);
                Assert.AreEqual("PowerShell #2", editor.Text);

                // Enter 提交自定义名称。
                editor.Text = "build-watcher";
                Press(window, Key.Enter, PhysicalKey.Enter);
                Assert.IsFalse(tabItem.IsEditingTitle);
                Assert.IsFalse(vm.Layout.IsRenamingTab);
                Assert.IsFalse(editor.IsVisible);
                Assert.IsTrue(titleText.IsVisible);
                Assert.AreEqual("build-watcher", secondDoc.Title);
                Assert.AreEqual("build-watcher", secondDoc.Terminal.Title);
                Assert.IsTrue(secondDoc.HasCustomTitle);

                // 再次打开并按 Esc 取消:保留原自定义名称。
                Assert.IsTrue(vm.Commands.Execute("tab.rename"));
                Dispatcher.UIThread.RunJobs();
                editor.Text = "should-cancel";
                Press(window, Key.Escape, PhysicalKey.Escape);
                Assert.IsFalse(tabItem.IsEditingTitle);
                Assert.IsFalse(vm.Layout.IsRenamingTab);
                Assert.AreEqual("build-watcher", secondDoc.Title);

                // 清空并按 Enter:恢复为来源默认名 + 原有序号 #2。
                Assert.IsTrue(vm.Commands.Execute("tab.rename"));
                Dispatcher.UIThread.RunJobs();
                editor.Text = "   ";
                Press(window, Key.Enter, PhysicalKey.Enter);
                Assert.IsFalse(secondDoc.HasCustomTitle);
                Assert.AreEqual("PowerShell #2", secondDoc.Title);
                Assert.AreEqual("PowerShell #2", secondDoc.Terminal.Title);
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public Task SftpAndWorkspaceTabs_SupportInlineRename_AndDetachingReleasesRenameState() =>
        _session.RunOnUiAsync(() =>
        {
            var vm = new MainWindowViewModel();
            var profile = new SessionProfile { Id = Guid.NewGuid(), Name = "db-primary", Host = "10.0.0.20", Username = "root" };

            ISftpService sftpService = Substitute.For<ISftpService>();
            var sftpDoc = new SftpDocument(new SftpDocumentViewModel(profile, Guid.NewGuid(), static (_, _) => Task.CompletedTask, sftpService, new TransferOptions()));
            sftpDoc.SetTitleState("db-primary", null, null);
            vm.Layout.AddDocument(sftpDoc);

            IWorkspaceDocument pluginWorkspace = Substitute.For<IWorkspaceDocument>();
            pluginWorkspace.Status.Returns(new WorkspaceStatus(ProtocolSessionState.Connected));
            pluginWorkspace.CreateView().Returns(new Border());
            var workspaceDoc = new PluginWorkspaceDocument(profile, Guid.NewGuid(), "Redis", pluginWorkspace);
            workspaceDoc.SetTitleState("db-primary", null, null);
            vm.Layout.AddDocument(workspaceDoc);

            var panelDoc = new PluginDocument("ai", "Copilot", "velashell.ai", new Border());
            vm.Layout.AddDocument(panelDoc);

            var dockControl = new DockWorkspaceControl { Workspace = vm.Layout };
            var window = new Window { Width = 900, Height = 500, Content = dockControl };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();

                // 工具面板不可重命名。
                vm.Layout.ActivateDocument(panelDoc);
                Assert.IsFalse(vm.Commands.Execute("tab.rename"));
                Assert.IsFalse(vm.Layout.IsRenamingTab);

                // SFTP 标签就地重命名。
                vm.Layout.ActivateDocument(sftpDoc);
                Dispatcher.UIThread.RunJobs();
                SftpDockTabItem sftpItem = window.GetVisualDescendants()
                    .OfType<SftpDockTabItem>()
                    .Single(item => ReferenceEquals(item.DataContext, sftpDoc));
                TextBox sftpEditor = sftpItem.FindControl<TextBox>(DockTabItemBase.TitleEditorName)!;
                Assert.IsTrue(vm.Commands.Execute("tab.rename"));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(sftpItem.IsEditingTitle);
                sftpEditor.Text = "release-artifacts";
                Press(window, Key.Enter, PhysicalKey.Enter);
                Assert.AreEqual("release-artifacts", sftpDoc.Title);
                Assert.Contains("release-artifacts", sftpDoc.ConnectionTooltip, StringComparison.Ordinal);

                // 插件工作台标签就地重命名;编辑中移出文档后不能残留 IsRenamingTab=true。
                vm.Layout.ActivateDocument(workspaceDoc);
                Dispatcher.UIThread.RunJobs();
                WorkspaceDockTabItem wsItem = window.GetVisualDescendants()
                    .OfType<WorkspaceDockTabItem>()
                    .Single(item => ReferenceEquals(item.DataContext, workspaceDoc));
                Assert.IsTrue(vm.Commands.Execute("tab.rename"));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(wsItem.IsEditingTitle);
                Assert.IsTrue(vm.Layout.IsRenamingTab);

                vm.Layout.RemoveDocument(workspaceDoc);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(vm.Layout.IsRenamingTab, "编辑中移除标签页时必须释放 IsRenamingTab,避免主窗口快捷键永久失效");
            }
            finally
            {
                window.Close();
            }
            return Task.CompletedTask;
        });

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }
}
