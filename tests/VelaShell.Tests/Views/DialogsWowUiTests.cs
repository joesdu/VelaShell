using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Import;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.Views;

/// <summary>
/// 全部 15 类模态对话框（<see cref="VelaDialogComponent{TResult}" /> 与 <see cref="SudoPromptDialog" />）无头测试：
/// 验证挂载与首帧渲染、Escape 取消、<see cref="VelaDialogComponent{TResult}.ResultTask" /> 完成语义，
/// 以及 <see cref="XServerHelpDialog.ApplyFilter" /> 与 <see cref="SudoPromptDialog.RevealCommand" />。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("DialogsUI")]
public sealed class DialogsWowUiTests
{
    [TestMethod]
    public Task MessageDialog_RendersEscapesAndCompletesResultTask() => HeadlessUi.RunOnUiAsync(async session =>
    {
        var confirmDialog = new MessageDialog
        {
            DialogTitle = "Confirm",
            Message = "Proceed with operation?",
            Kind = MessageDialogKind.Warning,
            ConfirmText = "OK",
            CancelText = "Cancel",
            Danger = true
        };
        session.Mount(confirmDialog);
        AssertRendered(session, "MessageDialog(Confirm)");
        Assert.IsFalse(confirmDialog.ResultTask.IsCompleted);

        DispatchEscape(session.Arena, confirmDialog.RootNode);
        object? escResult = await confirmDialog.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(false, escResult, "按 Esc 应取消确认框并以 false 完成 ResultTask。");

        var choiceDialog = new MessageDialog
        {
            DialogTitle = "Choose",
            Message = "Pick one",
            Choices = ["First", "Second"],
            ChoiceCancelResult = -1
        };
        session.Mount(choiceDialog);
        AssertRendered(session, "MessageDialog(Choices)");

        DispatchEscape(session.Arena, choiceDialog.RootNode);
        object? choiceCancel = await choiceDialog.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(-1, choiceCancel, "多选对话框按 Esc 应返回 ChoiceCancelResult。");

        var inputDialog = new MessageDialog
        {
            DialogTitle = "Rename",
            ShowInput = true,
            InitialInput = "app.conf",
            ConfirmText = "Save",
            CancelText = "Cancel"
        };
        session.Mount(inputDialog);
        AssertRendered(session, "MessageDialog(Input)");
        inputDialog.Close(true);
        object? okResult = await inputDialog.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(true, okResult);
    });

    [TestMethod]
    public Task HostKeyAndAgentSignAndAuthDialogs_RenderAndCancelOnEscape() => HeadlessUi.RunOnUiAsync(async session =>
    {
        // 1. HostKeyPromptView
        var hostKeyVm = new HostKeyPromptViewModel(
            "prod.example.com",
            22,
            "ssh-ed25519",
            "SHA256:abcdef123456",
            HostKeyVerification.Unknown,
            randomArt: "+--[ED25519 256]--+");
        var hostKeyView = new HostKeyPromptView { ViewModel = hostKeyVm };
        session.Mount(hostKeyView);
        AssertRendered(session, nameof(HostKeyPromptView));
        DispatchEscape(session.Arena, hostKeyView.RootNode);
        HostKeyDecision? hkDecision = await hostKeyView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(hostKeyView.IsCompleted);
        Assert.AreEqual(HostKeyDecision.Reject, hkDecision ?? HostKeyDecision.Reject);

        // 2. AgentSignPromptView
        var agentReq = new AgentSignRequest(
            Target: "bastion.example.com",
            KeyType: "ssh-ed25519",
            Fingerprint: "SHA256:9876543210",
            Comment: "deploy@workstation",
            Timeout: TimeSpan.FromSeconds(30));
        var agentVm = new AgentSignPromptViewModel(agentReq);
        var agentView = new AgentSignPromptView { ViewModel = agentVm };
        session.Mount(agentView);
        AssertRendered(session, nameof(AgentSignPromptView));
        DispatchEscape(session.Arena, agentView.RootNode);
        _ = await agentView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(agentView.IsCompleted);

        // 3. AuthenticationDialogView
        var authVm = new AuthenticationDialogViewModel("10.0.0.10", 22, "ops");
        var authView = new AuthenticationDialogView { ViewModel = authVm };
        session.Mount(authView);
        AssertRendered(session, nameof(AuthenticationDialogView));
        DispatchEscape(session.Arena, authView.RootNode);
        AuthenticationResult? authResult = await authView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(authView.IsCompleted);
        Assert.IsNull(authResult);
    });

    [TestMethod]
    public Task ProfilePermissionReleaseNotesAndMasterPasswordDialogs_RenderAndComplete() => HeadlessUi.RunOnUiAsync(async session =>
    {
        // 4. ConnectionProfileView
        var profileVm = new ConnectionProfileViewModel();
        var profileView = new ConnectionProfileView { ViewModel = profileVm };
        session.Mount(profileView);
        AssertRendered(session, nameof(ConnectionProfileView));
        profileView.Cancel();
        SessionProfile? profileResult = await profileView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(profileResult);

        // 5. PluginPermissionDialog
        var permDialog = new PluginPermissionDialog
        {
            DialogTitle = "Permission Request",
            Message = "Allow plugin to run command?",
            Preview = "uname -a",
            IconKey = "Icon.terminal"
        };
        session.Mount(permDialog);
        AssertRendered(session, nameof(PluginPermissionDialog));
        DispatchEscape(session.Arena, permDialog.RootNode);
        PluginPermissionDecision? permResult = await permDialog.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(permDialog.IsCompleted);
        Assert.AreEqual(PluginPermissionDecision.Deny, permResult ?? PluginPermissionDecision.Deny);

        // 6. ReleaseNotesDialog
        IReleaseNotesSource notesSource = Substitute.For<IReleaseNotesSource>();
        notesSource.GetLatestReleaseNotesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<ReleaseNotes?>(new ReleaseNotes("2.0.0", "## Highlights\n- WowUI migration")));
        notesSource.GetReleaseNotesForVersionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<ReleaseNotes?>(new ReleaseNotes("2.0.0", "## Highlights\n- WowUI migration")));

        var notesDialog = new ReleaseNotesDialog(notesSource, "2.0.0");
        session.Mount(notesDialog);
        AssertRendered(session, nameof(ReleaseNotesDialog));
        DispatchEscape(session.Arena, notesDialog.RootNode);
        _ = await notesDialog.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(notesDialog.IsCompleted);

        // 7. MasterPasswordDialogView
        IMasterPasswordService masterService = Substitute.For<IMasterPasswordService>();
        masterService.GetStatus().Returns(new MasterKeyStatus { Protection = MasterKeyProtection.UserBoundFile });
        var masterVm = new MasterPasswordDialogViewModel(masterService, MasterPasswordDialogMode.Unlock);
        var masterView = new MasterPasswordDialogView { ViewModel = masterVm };
        session.Mount(masterView);
        AssertRendered(session, nameof(MasterPasswordDialogView));
        DispatchEscape(session.Arena, masterView.RootNode);
        bool masterResult = await masterView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsFalse(masterResult);
    });

    [TestMethod]
    public Task SessionImportExportBatchEditAndCredentialDialogs_RenderAndCancel() => HeadlessUi.RunOnUiAsync(async session =>
    {
        ISessionRepository repo = Substitute.For<ISessionRepository>();
        repo.GetAllSessionsAsync().Returns(_ => Task.FromResult(new List<SessionProfile>()));
        repo.GetAllGroupsAsync().Returns(_ => Task.FromResult(new List<ServerGroup>()));

        // 8. SessionImportView
        var importVm = new SessionImportViewModel([]);
        var importView = new SessionImportView { ViewModel = importVm };
        session.Mount(importView);
        AssertRendered(session, nameof(SessionImportView));
        importView.Cancel();
        SessionImportOutcome? importResult = await importView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(importResult);

        // 9. SessionExportView
        ISessionArchiveService archiveService = Substitute.For<ISessionArchiveService>();
        var exportVm = new SessionExportViewModel(
            archiveService,
            new SessionExportRequest([], null, ExportAll: true));
        var exportView = new SessionExportView { ViewModel = exportVm };
        session.Mount(exportView);
        AssertRendered(session, nameof(SessionExportView));
        exportView.Cancel();
        SessionExportResult? exportResult = await exportView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(exportResult);

        // 10. SessionBatchEditView
        var sampleProfile = new SessionProfile { Name = "web-01", Host = "10.1.0.1", Port = 22, Username = "ubuntu" };
        var batchVm = new SessionBatchEditViewModel([sampleProfile], [sampleProfile], [], repo);
        var batchView = new SessionBatchEditView { ViewModel = batchVm };
        session.Mount(batchView);
        AssertRendered(session, nameof(SessionBatchEditView));
        batchView.Cancel();
        SessionBatchEditOutcome? batchResult = await batchView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(batchResult);

        // 11. SharedCredentialEditorView
        var credVm = new SharedCredentialEditorViewModel(null, [sampleProfile]);
        var credView = new SharedCredentialEditorView { ViewModel = credVm };
        session.Mount(credView);
        AssertRendered(session, nameof(SharedCredentialEditorView));
        credView.Cancel();
        SharedCredentialEditResult? credResult = await credView.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(credResult);
    });

    [TestMethod]
    public Task TunnelHelpXServerHelpAndSudoPromptDialogs_RenderFilterAndCancel() => HeadlessUi.RunOnUiAsync(async session =>
    {
        // 12. TunnelHelpDialog
        var tunnelHelp = new TunnelHelpDialog();
        session.Mount(tunnelHelp);
        AssertRendered(session, nameof(TunnelHelpDialog));
        DispatchEscape(session.Arena, tunnelHelp.RootNode);
        _ = await tunnelHelp.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(tunnelHelp.IsCompleted);

        // 13. XServerHelpDialog + ApplyFilter + 二段 Esc（先清过滤再关闭）
        var xHelp = new XServerHelpDialog();
        session.Mount(xHelp);
        AssertRendered(session, nameof(XServerHelpDialog));

        int totalSections = xHelp.VisibleSections.Count;
        Assert.IsGreaterThan(0, totalSections);

        xHelp.ApplyFilter("-multiwindow");
        _ = session.RenderFrame();
        Assert.IsNotEmpty(xHelp.VisibleSections);
        Assert.IsTrue(xHelp.VisibleSections.SelectMany(s => s.Rows)
            .Any(r => r.Syntax.Contains("multiwindow", StringComparison.OrdinalIgnoreCase)));

        xHelp.ApplyFilter("GLX");
        _ = session.RenderFrame();
        Assert.IsTrue(xHelp.VisibleSections.Any(s => s.HasExtensions), "按扩展名搜索应命中扩展分组。");

        xHelp.ApplyFilter("unlikely-nonexistent-flag-xyz");
        _ = session.RenderFrame();
        Assert.IsEmpty(xHelp.VisibleSections);

        // 过滤框非空时第一次按 Esc 清空过滤，不关闭对话框。
        DispatchEscape(session.Arena, xHelp.RootNode);
        Assert.IsFalse(xHelp.IsCompleted, "过滤框有关键字时第一次 Esc 应先清空过滤而非关闭。");
        Assert.AreEqual(totalSections, xHelp.VisibleSections.Count);

        // 过滤框已空时第二次按 Esc 关闭对话框。
        DispatchEscape(session.Arena, xHelp.RootNode);
        bool xHelpResult = await xHelp.ResultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(xHelpResult);

        // 14. SudoPromptDialog: RevealCommand、CreateContent 挂载渲染与已取消令牌早退。
        string revealed = SudoPromptDialog.RevealCommand("echo hi\u200B\u202Eworld", out int hiddenCount);
        Assert.AreEqual(2, hiddenCount);
        Assert.Contains("U+200B", revealed);
        Assert.Contains("U+202E", revealed);

        var sudoCtx = new SudoExecutionContext("velashell.ai", "ops@prod-01");
        WowComponent confirmBody = SudoPromptDialog.CreateContent(sudoCtx, "systemctl reload nginx", null, out _, out _);
        session.Mount(confirmBody);
        AssertRendered(session, "SudoPromptDialog(ConfirmBody)");

        WowComponent passwordBody = SudoPromptDialog.CreateContent(
            sudoCtx,
            "apt update && apt upgrade -y",
            attempt: 2,
            out Func<string> getPassword,
            out Action clearPassword);
        session.Mount(passwordBody);
        AssertRendered(session, "SudoPromptDialog(PasswordBody)");
        clearPassword();
        Assert.AreEqual(string.Empty, getPassword());

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelledConfirm = await SudoPromptDialog.ConfirmAsync(sudoCtx, "id", cts.Token, session.Session);
        Assert.IsFalse(cancelledConfirm);
        SudoPassword? cancelledPwd = await SudoPromptDialog.RequestPasswordAsync(sudoCtx, "id", 1, cts.Token, session.Session);
        Assert.IsNull(cancelledPwd);
    });

    private static void AssertRendered(WowUiTestSession session, string name) =>
        _ = WowUiViewTestHelpers.AssertRendered(session, name);

    private static void DispatchEscape(NodeArena arena, NodeId target)
    {
        Assert.IsFalse(target.IsNone, "对话框根节点不应为空。");
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, target)
        {
            KeyCode = (ushort)VirtualKey.Escape,
            Modifiers = InputModifiers.None
        });
    }
}
