using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Docking;
using VelaShell.Docking.Model;
using VelaShell.Localization;
using VelaShell.PluginSdk.Protocols;
using VelaShell.PluginSdk.Workspaces;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using WowUI.Core;

namespace VelaShell.Tests.Services;

/// <summary>
/// 同连接多开自动序号与本次连接有效的自定义标签名回归测试(#927)。
/// </summary>
[TestClass]
[TestCategory("Docking")]
public sealed class SessionTabTitlesTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => HeadlessUi.EnsureInitialized();

    private static LocalShellInfo DeferredShell(string id = "pwsh", string name = "PowerShell", bool elevated = true) =>
        new(id, name, id, Elevated: elevated);

    [TestMethod]
    public Task AutoNumbering_FirstUnnumbered_SecondStartsAtTwo_AndClosingNeverRenumbers() =>
        HeadlessUi.RunOnUiAsync(async _ =>
        {
            var vm = new MainWindowViewModel(terminalEmulatorFactory: () => FakeTerminal.Emulator());
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);

            TerminalDocument[] docs = [.. vm.Layout.AllDocuments().OfType<TerminalDocument>()];
            Assert.HasCount(3, docs);
            Assert.AreEqual("PowerShell", docs[0].Title);
            Assert.AreEqual("PowerShell #2", docs[1].Title);
            Assert.AreEqual("PowerShell #3", docs[2].Title);
            Assert.AreEqual("PowerShell #2", docs[1].Terminal.Title);

            // 关闭 #2 后,#3 与首个标签都不能重排。
            vm.Layout.RemoveDocument(docs[1]);
            Assert.AreEqual("PowerShell", docs[0].Title);
            Assert.AreEqual("PowerShell #3", docs[2].Title);

            // 再开一个新标签,复用最小未用序号 #2。
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            TerminalDocument fourth = vm.Layout.AllDocuments().OfType<TerminalDocument>().Last();
            Assert.AreEqual("PowerShell #2", fourth.Title);

            // 关闭首个无序号标签,#2 与 #3 不动,再开新标签分配 #4。
            vm.Layout.RemoveDocument(docs[0]);
            Assert.AreEqual("PowerShell #3", docs[2].Title);
            Assert.AreEqual("PowerShell #2", fourth.Title);

            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            TerminalDocument fifth = vm.Layout.AllDocuments().OfType<TerminalDocument>().Last();
            Assert.AreEqual("PowerShell #4", fifth.Title);

            // 全部关完后再次打开,重新回到无序号。
            foreach (DockDocument open in vm.Layout.AllDocuments().ToArray())
            {
                vm.Layout.RemoveDocument(open);
            }
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);
            TerminalDocument fresh = vm.Layout.AllDocuments().OfType<TerminalDocument>().Single();
            Assert.AreEqual("PowerShell", fresh.Title);
        });

    [TestMethod]
    public void AutoNumbering_SeparatesDifferentSessionKinds_AndCountsAcrossSplitGroups()
    {
        var workspace = new DockWorkspace();
        var profile = new SessionProfile { Id = Guid.NewGuid(), Name = "prod-web", Host = "10.0.0.10", Username = "ops" };

        var term1 = new TerminalDocument(new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = profile });
        term1.SetTitleState("prod-web", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), term1), null);
        workspace.AddDocument(term1);

        // 同一配置打开独立 SFTP 标签:与终端分开计数,不加 #2。
        var sftp1 = CreateSftpDocument(profile);
        sftp1.SetTitleState("prod-web", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), sftp1), null);
        workspace.AddDocument(sftp1);

        // 同一配置打开插件工作台:与终端/SFTP 分开计数,不加 #2。
        var work1 = CreateWorkspaceDocument(profile);
        work1.SetTitleState("prod-web", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), work1), null);
        workspace.AddDocument(work1);

        Assert.AreEqual("prod-web", term1.Title);
        Assert.AreEqual("prod-web", sftp1.Title);
        Assert.AreEqual("prod-web", work1.Title);

        // 拆分窗格后再开第二个终端标签:跨窗格统一计数,分配 #2。
        workspace.SplitDocument(sftp1, DockOrientation.Horizontal);
        var term2 = new TerminalDocument(new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = profile });
        term2.SetTitleState("prod-web", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), term2), null);
        workspace.AddDocument(term2);
        Assert.AreEqual("prod-web #2", term2.Title);

        // 「连接中」占位卡与对应 SFTP/工作台共享归组键,交接时保留序号。
        var sftpConnecting = new ConnectingDocument(profile, "SFTP") { ConnectionGroupKind = "files" };
        sftpConnecting.SetTitleState("prod-web", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), sftpConnecting), null);
        Assert.AreEqual("prod-web #2", sftpConnecting.Title);

        var sftp2 = CreateSftpDocument(profile);
        sftp2.CopyTitleStateFrom(sftpConnecting);
        Assert.AreEqual("prod-web #2", sftp2.Title);
        Assert.AreEqual(2, sftp2.InstanceNumber);
    }

    [TestMethod]
    public void AutoNumbering_GroupsUnsavedQuickConnectionsByEndpoint()
    {
        var workspace = new DockWorkspace();
        var firstProfile = new SessionProfile { Id = Guid.Empty, Host = "Edge.Example", Port = 2222, Username = "Admin" };
        var secondProfile = new SessionProfile { Id = Guid.Empty, Host = "edge.example", Port = 2222, Username = "admin" };

        var first = new TerminalDocument(new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = firstProfile });
        first.SetTitleState("Edge.Example", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), first), null);
        workspace.AddDocument(first);

        var second = new TerminalDocument(new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = secondProfile });
        second.SetTitleState("edge.example", SessionTabTitles.NextInstanceNumber(workspace.AllDocuments(), second), null);
        workspace.AddDocument(second);

        Assert.AreEqual("Edge.Example", first.Title);
        Assert.AreEqual("edge.example #2", second.Title);
    }

    [TestMethod]
    public Task CustomTabTitle_SurvivesProfileRename_AndResetRestoresUpdatedBaseAndNumber() =>
        HeadlessUi.RunOnUiAsync(async _ =>
        {
            ISessionRepository repository = Substitute.For<ISessionRepository>();
            var live = new SessionProfile { Name = "edge", Host = "edge.example" };
            var saved = new SessionProfile { Id = live.Id, Name = "gateway", Host = "edge.example" };
            repository.GetAllSessionsAsync().Returns([saved]);
            repository.GetAllGroupsAsync().Returns([]);

            var host = new MainWindowViewModel(sessionRepository: repository);
            var tab1 = new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = live };
            var doc1 = new TerminalDocument(tab1);
            doc1.SetTitleState("edge", null, null);
            tab1.Title = doc1.Title;
            host.Layout.AddDocument(doc1);

            var tab2 = new TerminalTabViewModel(FakeTerminal.Emulator()) { Profile = live };
            var doc2 = new TerminalDocument(tab2);
            doc2.SetTitleState("edge", 2, null);
            tab2.Title = doc2.Title;
            host.Layout.AddDocument(doc2);

            // 打开重命名框但未改动文本直接提交,不误标为自定义。
            Assert.IsTrue(host.RenameTab(doc2, "edge #2"));
            Assert.IsFalse(doc2.HasCustomTitle);

            // 给 #2 起自定义名称。
            Assert.IsTrue(host.RenameTab(doc2, "  tail-logs\r\n"));
            Assert.IsTrue(doc2.HasCustomTitle);
            Assert.AreEqual("tail-logs", doc2.Title);
            Assert.AreEqual("tail-logs", tab2.Title);

            // 会话配置在侧栏改名为 gateway:#1 同步变成 gateway,#2 保持自定义名 tail-logs。
            await host.RefreshSessionTreeAsync();
            Assert.AreEqual("gateway", doc1.Title);
            Assert.AreEqual("tail-logs", doc2.Title);

            // 清空自定义名(提交空白):恢复到最新配置名 + 原有稳定序号 #2。
            Assert.IsTrue(host.RenameTab(doc2, "   "));
            Assert.IsFalse(doc2.HasCustomTitle);
            Assert.AreEqual("gateway #2", doc2.Title);
            Assert.AreEqual("gateway #2", tab2.Title);
        });

    [TestMethod]
    public void NormalizeCustomTitle_StripsControlsAndPreservesSurrogatePairs()
    {
        Assert.IsNull(SessionTabTitles.NormalizeCustomTitle(null));
        Assert.IsNull(SessionTabTitles.NormalizeCustomTitle("   \t\r\n "));
        Assert.AreEqual("api logs", SessionTabTitles.NormalizeCustomTitle("  api\tlogs\u0007  "));

        string overlong = new string('a', SessionTabTitles.MaxCustomTitleLength - 1) + "😀";
        string? truncated = SessionTabTitles.NormalizeCustomTitle(overlong);
        Assert.IsNotNull(truncated);
        Assert.AreEqual(SessionTabTitles.MaxCustomTitleLength - 1, truncated.Length, "超长截断不能把代理对劈成半个字符");
        Assert.IsFalse(char.IsHighSurrogate(truncated[^1]));
    }

    [TestMethod]
    public void RenameTab_RejectsNonSessionAndPlaceholderDocuments()
    {
        var host = new MainWindowViewModel();
        var profile = new SessionProfile { Name = "prod", Host = "prod.example" };
        var connecting = new ConnectingDocument(profile, "SFTP");
        var pluginPanel = new PluginDocument("ai", "Copilot", "velashell.ai", new DummyPanelComponent());

        Assert.IsFalse(connecting.CanRename);
        Assert.IsFalse(pluginPanel.CanRename);
        Assert.IsFalse(host.RenameTab(connecting, "renamed"));
        Assert.IsFalse(host.RenameTab(pluginPanel, "renamed"));
    }

    private static SftpDocument CreateSftpDocument(SessionProfile profile)
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        var vm = new SftpDocumentViewModel(profile, Guid.NewGuid(), static (_, _) => Task.CompletedTask, sftp, new TransferOptions());
        return new SftpDocument(vm);
    }

    private static PluginWorkspaceDocument CreateWorkspaceDocument(SessionProfile profile)
    {
        IWorkspaceDocument workspace = Substitute.For<IWorkspaceDocument>();
        workspace.Status.Returns(new WorkspaceStatus(ProtocolSessionState.Connected));
        return new PluginWorkspaceDocument(profile, Guid.NewGuid(), "Redis", workspace);
    }

    private sealed class DummyPanelComponent : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
            ctx.CreateElement(ElementTag.Div, "DummyPanel");
    }
}
