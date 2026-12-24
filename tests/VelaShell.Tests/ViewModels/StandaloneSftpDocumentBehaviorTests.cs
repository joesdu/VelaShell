using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using NSubstitute;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Concurrency;
using VelaShell.Controls.Themes;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Terminal;
using VelaShell.Tests.TestSupport;
using VelaShell.Themes;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.ViewModels;

[TestClass]
public sealed class StandaloneSftpDocumentBehaviorTests
{
    [TestMethod]
    [TestCategory("Sftp")]
    public async Task TryConnectProfileAsync_SftpProfile_DispatchesStandaloneFlowWithoutTerminal()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISshConnectionService sshConnectionService = Substitute.For<ISshConnectionService>();
        int terminalFactoryCalls = 0;
        SessionProfile profile = CreateSftpProfile();

        var vm = new MainWindowViewModel(
            workflow,
            sshConnectionService,
            () =>
            {
                terminalFactoryCalls++;
                return FakeTerminal.Emulator();
            }
        );

        await vm.TryConnectProfileAsync(profile);

        await workflow.Received(1).ConnectProfileAsync(profile, Arg.Any<CancellationToken>());
        Assert.AreEqual(0, terminalFactoryCalls, "SFTP must not create a terminal emulator.");
        Assert.IsEmpty(vm.TerminalTabs, "Standalone SFTP must not create a terminal tab.");
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task OpenSftpForProfileAsync_SftpProfile_UsesStandaloneDispatcher()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISshConnectionService sshConnectionService = Substitute.For<ISshConnectionService>();
        SessionProfile profile = CreateSftpProfile();
        var vm = new MainWindowViewModel(
            workflow,
            sshConnectionService,
            () => FakeTerminal.Emulator()
        );

        await vm.OpenSftpForProfileAsync(profile);

        await workflow.Received(1).ConnectProfileAsync(profile, Arg.Any<CancellationToken>());
        Assert.IsEmpty(vm.TerminalTabs, "Standalone SFTP must be represented by a document, not a terminal tab.");
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task OpenSftpForProfileAsync_SshProfile_DoesNotCreateShellTerminal()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISshConnectionService sshConnectionService = Substitute.For<ISshConnectionService>();
        ISshClientWrapper sshClient = Substitute.For<ISshClientWrapper>();
        IShellStreamWrapper shellStream = Substitute.For<IShellStreamWrapper>();
        int terminalFactoryCalls = 0;
        SessionProfile profile = CreateSshProfile();
        SshSession session = new()
        {
            SessionId = Guid.NewGuid(),
            ConnectionInfo = new()
            {
                Host = profile.Host,
                Port = profile.Port,
                Username = profile.Username,
                AuthMethod = profile.AuthMethod,
                Password = profile.Password,
            },
            Status = SessionStatus.Connected,
        };
        workflow.ConnectProfileAsync(profile, Arg.Any<CancellationToken>()).Returns(session);
        sshConnectionService.GetClient(session.SessionId).Returns(sshClient);
        sshClient.CreateShellStreamAsync(
                Arg.Any<string>(),
                Arg.Any<uint>(),
                Arg.Any<uint>(),
                Arg.Any<uint>(),
                Arg.Any<uint>(),
                Arg.Any<int>(),
                Arg.Any<IReadOnlyDictionary<TerminalMode, uint>?>(), Arg.Any<CancellationToken>()
            )
            .Returns(shellStream);

        var vm = new MainWindowViewModel(
            workflow,
            sshConnectionService,
            () =>
            {
                terminalFactoryCalls++;
                return FakeTerminal.Emulator();
            },
            sftpService: Substitute.For<ISftpService>()
        );

        await vm.OpenSftpForProfileAsync(profile);

        await workflow.Received(1).ConnectProfileAsync(profile, Arg.Any<CancellationToken>());
        await sshClient.DidNotReceive().CreateShellStreamAsync(
            Arg.Any<string>(),
            Arg.Any<uint>(),
            Arg.Any<uint>(),
            Arg.Any<uint>(),
            Arg.Any<uint>(),
            Arg.Any<int>(),
            Arg.Any<IReadOnlyDictionary<TerminalMode, uint>?>(), Arg.Any<CancellationToken>()
        );
        Assert.AreEqual(0, terminalFactoryCalls, "Explorer SFTP must not open a shell terminal first.");
    }

    [TestMethod]
    [TestCategory("Sftp")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectedFileTab_ShowsOneSafeInformationalPreviewPerSshConnection(bool dual)
    {
        await ViewModelUiHost.RunOnUiAsync(async () =>
        {
            IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
            ISshConnectionService ssh = Substitute.For<ISshConnectionService>();
            ISftpService sftp = Substitute.For<ISftpService>();
            var vm = new MainWindowViewModel(workflow, ssh, sftpService: sftp);
            SessionProfile[] profiles = dual ? [CreateSftpProfile(), CreateSshProfile()] : [CreateSftpProfile()];
            foreach (SessionProfile profile in profiles)
            {
                SshSession session = CreateSession();
                ConfigureInitialLoad(sftp, session.SessionId);
                workflow.ConnectProfileAsync(profile, Arg.Any<CancellationToken>()).Returns(session);
                var banners = new SshServerBanners();
                await banners.OnBannerAsync("Authorized use only.\n\u001b[2J\u202e Maintenance. password=test-value\n"
                    + "Verify https://login.tailscale.com/a/test-check?state=test-query or https://example.com/test-link\n"
                    + session.ConnectionInfo.Password + " " + new string('x', 800), CancellationToken.None);
                ssh.GetClient(session.SessionId).Returns(new VelaSshClientWrapper(_ => throw new AssertFailedException(),
                    TimeSpan.Zero, banners: banners));
            }

            if (dual)
            {
                Assert.IsNotNull(await vm.OpenDualSftpDocumentAsync(profiles[0], profiles[1]));
            }
            else
            {
                Assert.IsNotNull(await vm.OpenSftpDocumentForProfileAsync(profiles[0]));
            }
            Assert.IsEmpty(vm.TerminalTabs);
            Assert.HasCount(profiles.Length, vm.Toasts.Toasts);
            foreach (SessionProfile profile in profiles)
            {
                ToastViewModel toast = vm.Toasts.Toasts.Single(t => t.Message.StartsWith(profile.Name + "\n", StringComparison.Ordinal));
                Assert.IsTrue(toast.IsInfo);
                Assert.IsFalse(toast.HasAction);
                Assert.Contains("Authorized use only.", toast.Message);
                Assert.Contains("Maintenance. password=***", toast.Message);
                Assert.EndsWith("…", toast.Message);
                foreach (string forbidden in new[] { "\u001b", "\u202e", "test-check", "test-query", "test-link", "test-value", profile.Password! })
                {
                    Assert.DoesNotContain(forbidden, toast.Message);
                }
            }
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task TailscaleAuthenticationFailureOrCancellation_ClosesSingleAndDualAttemptsWithoutShellOrPasswordRetry(bool dual, bool cancelled)
    {
        await ViewModelUiHost.RunOnUiAsync(async () =>
        {
            IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
            ISshConnectionService ssh = Substitute.For<ISshConnectionService>();
            ISshClientWrapper client = Substitute.For<ISshClientWrapper>();
            ISftpService sftp = Substitute.For<ISftpService>();
            SessionProfile left = CreateSftpProfile();
            SessionProfile tail = CreateSftpProfile();
            tail.Host = "tail";
            tail.Username = "ops";
            tail.AuthMethod = AuthMethod.Tailscale;
            tail.Password = null;
            SshSession leftSession = CreateSession();
            workflow.ConnectProfileAsync(left, Arg.Any<CancellationToken>()).Returns(leftSession);
            string reason = "ops@tail:22: 当前认证跳需要浏览器验证";
            Exception failure = cancelled
                ? new VelaSshAuthenticationCancelledException("cancelled")
                : new VelaSshTailscaleAuthenticationException(reason);
            workflow.ConnectProfileAsync(tail, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<SshSession>(failure));
            ssh.GetClient(Arg.Any<Guid>()).Returns(client);
            int terminalCreations = 0;
            var vm = new MainWindowViewModel(workflow, ssh, () =>
            {
                terminalCreations++;
                return FakeTerminal.Emulator();
            }, sftpService: sftp);
            int prompts = 0;
            vm.InteractiveAuthenticator = candidate =>
            {
                prompts++;
                return Task.FromResult<SessionProfile?>(candidate);
            };

            if (dual)
            {
                Assert.IsNull(await vm.OpenDualSftpDocumentAsync(left, tail));
                await workflow.Received(1).DisconnectAsync(leftSession.SessionId, CancellationToken.None);
            }
            else
            {
                Assert.IsNull(await vm.OpenSftpDocumentForProfileAsync(tail));
            }

            client.DidNotReceive().TakeServerNotices();
            Assert.AreEqual(0, prompts);
            Assert.AreEqual(0, terminalCreations);
            Assert.IsEmpty(vm.TerminalTabs);
            await workflow.Received(1).ConnectProfileAsync(tail, Arg.Any<CancellationToken>());
            await client.DidNotReceive().CreateShellStreamAsync(
                Arg.Any<string>(), Arg.Any<uint>(), Arg.Any<uint>(), Arg.Any<uint>(), Arg.Any<uint>(), Arg.Any<int>(),
                Arg.Any<IReadOnlyDictionary<TerminalMode, uint>?>(), Arg.Any<CancellationToken>());
            await sftp.DidNotReceive().GetWorkingDirectoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
            if (cancelled)
            {
                Assert.IsNull(vm.LastConnectionError);
                Assert.IsEmpty(vm.Layout.AllDocuments());
            }
            else
            {
                ConnectingDocument placeholder = vm.Layout.AllDocuments().OfType<ConnectingDocument>().Single();
                Assert.IsTrue(placeholder.HasError);
                Assert.IsFalse(placeholder.IsConnecting);
                Assert.AreEqual(reason, placeholder.OverlayDetail);
                Assert.AreEqual(reason, vm.LastConnectionError);
            }
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task OpenSftpCommand_SftpProfile_RaisesStandaloneOpenRequest()
    {
        ISessionRepository repository = Substitute.For<ISessionRepository>();
        SessionProfile profile = CreateSftpProfile();
        repository.GetAllGroupsAsync().Returns([]);
        repository.GetAllSessionsAsync().Returns([profile]);
        var tree = new SessionTreeViewModel(repository);
        await tree.LoadCommand.Execute().FirstAsync();
        tree.SelectedNode = tree.Nodes.Single();
        SessionProfile? requested = null;
        tree.OpenSftpRequested += profile => requested = profile;

        await tree.OpenSftpCommand.Execute().FirstAsync();

        Assert.AreSame(profile, requested);
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task SftpDocumentClose_WhenCallerWaitIsCancelled_StillDisconnectsEventually()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SshSession session = CreateSession();
        ConfigureInitialLoad(sftp, session.SessionId);
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sftp.CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                closeStarted.SetResult();
                await releaseClose.Task;
            });
        var document = new SftpDocumentViewModel(
            CreateSftpProfile(),
            session,
            workflow,
            sftp,
            new TransferOptions());
        using var cancellation = new CancellationTokenSource();

        Task wait = document.CloseAsync(cancellation.Token);
        await closeStarted.Task;
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);

        releaseClose.SetResult();
        await document.CloseAsync();
        await workflow.Received(1).DisconnectAsync(session.SessionId, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task SftpDocumentClose_WhenSerializerCloseFails_StillDisconnectsOnce()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SshSession session = CreateSession();
        ConfigureInitialLoad(sftp, session.SessionId);
        sftp.CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("close failed")));
        var document = new SftpDocumentViewModel(
            CreateSftpProfile(),
            session,
            workflow,
            sftp,
            new TransferOptions());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => document.CloseAsync());
        await workflow.Received(1).DisconnectAsync(session.SessionId, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task CloseSftpDocumentAsync_WhenCloseCompletesOnWorker_UpdatesSessionTreeOnUiThread()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISessionRepository repository = Substitute.For<ISessionRepository>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SessionProfile profile = CreateSftpProfile();
        SshSession session = CreateSession(profile.Id);
        repository.GetAllGroupsAsync().Returns([]);
        repository.GetAllSessionsAsync().Returns([profile]);
        ConfigureInitialLoad(sftp, session.SessionId);
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeContinuationThread = 0;
        sftp.CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                closeStarted.SetResult();
                await releaseClose.Task;
                closeContinuationThread = Environment.CurrentManagedThreadId;
            });

        var vm = new MainWindowViewModel(
            workflow,
            sessionRepository: repository,
            sftpService: sftp);
        await vm.Sidebar.SessionTree!.LoadCommand.Execute().FirstAsync();
        SessionTreeNodeViewModel node = vm.Sidebar.SessionTree.Nodes.Single();
        List<int> notificationThreads = [];
        void OnPropertyChanged(object? _, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SessionTreeNodeViewModel.Status))
            {
                notificationThreads.Add(Environment.CurrentManagedThreadId);
            }
        }

        var document = new SftpDocument(
            new SftpDocumentViewModel(
                profile,
                session,
                workflow,
                sftp,
                new TransferOptions()));
        // 取不到就当场失败:这里曾经一直是改名前的旧名字,反射拿到 null,用例卡在下面的 closeStarted 上。
        MethodInfo closeMethod = typeof(MainWindowViewModel).GetMethod(
            "CloseSftpDocumentCoreAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(MainWindowViewModel), "CloseSftpDocumentCoreAsync");
        // 树上的圆点由会话账本合并而来:关闭是把这条会话从账本上摘掉再重算,所以先像打开文档时那样登记它。
        MethodInfo trackMethod = typeof(MainWindowViewModel).GetMethod(
            "TrackDocumentSession",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(MainWindowViewModel), "TrackDocumentSession");

        // 重算经 RxSchedulers.MainThreadScheduler 排队 —— 产品里走 UI 同步上下文调度器,本程序集的
        // ModuleInit 却设成了就地执行,那样验不出「回到 UI 线程」。这条用例里换成真的,用完还原。
        ISequencer previousScheduler = RxSchedulers.MainThreadScheduler;
        try
        {
            await ViewModelUiHost.RunOnUiAsync(async ui =>
            {
                RxSchedulers.MainThreadScheduler = new SynchronizationContextSequencer(SynchronizationContext.Current!);
                int uiThread = Environment.CurrentManagedThreadId;
                trackMethod.Invoke(vm, [session.SessionId, profile.Id, SessionStatus.Connected]);
                ViewModelUiHost.DrainUi(ui);
                Assert.AreEqual(SessionStatus.Connected, node.Status, "前置:登记之后节点亮起");
                node.PropertyChanged += OnPropertyChanged;

                var invocation = Task.Run(() => (Task)closeMethod.Invoke(vm, [document])!);
                await closeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Run(releaseClose.SetResult);
                await invocation;
                ViewModelUiHost.DrainUi(ui);

                Assert.AreEqual(SessionStatus.Disconnected, node.Status);
                Assert.AreNotEqual(uiThread, closeContinuationThread);
                Assert.IsNotEmpty(notificationThreads);
                Assert.IsTrue(notificationThreads.All(thread => thread == uiThread));
            });
        }
        finally
        {
            RxSchedulers.MainThreadScheduler = previousScheduler;
            node.PropertyChanged -= OnPropertyChanged;
        }
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task CloseSftpDocumentAsync_WhenCloseFaultsOnWorker_UpdatesLastConnectionErrorOnUiThread()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SessionProfile profile = CreateSftpProfile();
        SshSession session = CreateSession(profile.Id);
        ConfigureInitialLoad(sftp, session.SessionId);
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeContinuationThread = 0;
        sftp.CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                closeStarted.SetResult();
                await releaseClose.Task;
                closeContinuationThread = Environment.CurrentManagedThreadId;
                throw new InvalidOperationException("close failed");
            });

        var vm = new MainWindowViewModel(workflow, sftpService: sftp);
        List<int> notificationThreads = [];
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.LastConnectionError))
            {
                notificationThreads.Add(Environment.CurrentManagedThreadId);
            }
        };
        var document = new SftpDocument(
            new SftpDocumentViewModel(
                profile,
                session,
                workflow,
                sftp,
                new TransferOptions()));
        // 取不到就当场失败:这里曾经一直是改名前的旧名字,反射拿到 null,用例卡在下面的 closeStarted 上。
        MethodInfo closeMethod = typeof(MainWindowViewModel).GetMethod(
            "CloseSftpDocumentCoreAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(MainWindowViewModel), "CloseSftpDocumentCoreAsync");

        await ViewModelUiHost.RunOnUiAsync(async () =>
        {
            int uiThread = Environment.CurrentManagedThreadId;
            var invocation = Task.Run(() => (Task)closeMethod.Invoke(vm, [document])!);
            await closeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Run(releaseClose.SetResult);
            await invocation;

            Assert.AreEqual("close failed", vm.LastConnectionError);
            Assert.AreNotEqual(uiThread, closeContinuationThread);
            Assert.IsNotEmpty(notificationThreads);
            Assert.IsTrue(notificationThreads.All(thread => thread == uiThread));
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task MainWindowClose_WhenDocumentCleanupAlreadyStarted_StillWaitsForIt()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SessionProfile profile = CreateSftpProfile();
        SshSession session = CreateSession(profile.Id);
        ConfigureInitialLoad(sftp, session.SessionId);
        sftp.CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                closeStarted.SetResult();
                await releaseClose.Task;
            });

        await ViewModelUiHost.RunOnUiAsync(async ui =>
        {
            var vm = new MainWindowViewModel(workflow, sftpService: sftp);
            var document = new SftpDocument(
                new SftpDocumentViewModel(
                    profile,
                    session,
                    workflow,
                    sftp,
                    new TransferOptions()));
            vm.Layout.AddDocument(document);
            vm.Layout.CloseDocument(document);
            await closeStarted.Task;

            var window = new MainWindow(vm, ui.Session);
            ui.Mount(window);
            try
            {
                bool closedImmediately = ui.Session.TryClose(WindowCloseReason.User);
                ViewModelUiHost.DrainUi(ui);

                Assert.IsFalse(closedImmediately, "The window must remain open while the removed document is still closing.");
                Assert.IsFalse(ui.Session.IsClosed, "Shutdown must await an already-running document close.");

                releaseClose.SetResult();
                for (int i = 0; i < 500 && !ui.Session.IsClosed; i++)
                {
                    ViewModelUiHost.DrainUi(ui);
                    await Task.Delay(10);
                }

                Assert.IsTrue(ui.Session.IsClosed, "The window must close once the already-running document close finishes.");
                await sftp.Received(1).CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>());
                await workflow.Received(1).DisconnectAsync(session.SessionId);
            }
            finally
            {
                window.Unmount(ui.Arena);
            }
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task MainWindowClose_StandaloneSftpTabPromptsBeforeCleanup()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SessionProfile profile = CreateSftpProfile();
        SshSession session = CreateSession(profile.Id);
        ConfigureInitialLoad(sftp, session.SessionId);

        await ViewModelUiHost.RunOnUiAsync(async ui =>
        {
            WowUIDesktopApplicationBuilder modalBuilder = WowUIDesktopApplication.CreateSlimBuilder([]);
            modalBuilder.Window.Headless = true;
            using WowUIDesktopApplication modalApp = modalBuilder.Build();
            using WowUIDesktopSession modalSession = modalApp.CreateSession();

            var dialogOpened = new TaskCompletionSource<MessageDialog>(TaskCreationOptions.RunContinuationsAsynchronously);
            IWowUIWindowManager fakeWindows = Substitute.For<IWowUIWindowManager>();
            fakeWindows.OpenModal(
                    Arg.Any<Func<IServiceProvider, WowComponent>>(),
                    Arg.Any<WowUIDesktopSession?>(),
                    Arg.Any<WowUIWindowOpenOptions?>())
                .Returns(call =>
                {
                    Func<IServiceProvider, WowComponent> factory = call.ArgAt<Func<IServiceProvider, WowComponent>>(0);
                    var dialog = (MessageDialog)factory(VelaUiHost.Services!);
                    dialogOpened.TrySetResult(dialog);
                    return modalSession;
                });
            IWowUIDesktopServices fakeDesktop = Substitute.For<IWowUIDesktopServices>();
            fakeDesktop.IsRunning.Returns(true);
            fakeDesktop.Windows.Returns(fakeWindows);
            VelaUiHost.Attach(VelaUiHost.Services, fakeDesktop, ui.Session, ui.ArcConfig, ui.ThemeState);

            var vm = new MainWindowViewModel(workflow, sftpService: sftp);
            vm.Layout.AddDocument(new SftpDocument(
                new SftpDocumentViewModel(
                    profile,
                    session,
                    workflow,
                    sftp,
                    new TransferOptions())));
            var window = new MainWindow(vm, ui.Session);
            window.ApplyStartupAppearance(new AppSettings());
            ui.Mount(window);
            try
            {
                bool closedImmediately = ui.Session.TryClose(WindowCloseReason.User);
                Assert.IsFalse(closedImmediately);
                MessageDialog confirmation = await dialogOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await sftp.DidNotReceive().CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>());

                confirmation.Close(true);
                for (int i = 0; i < 500 && !ui.Session.IsClosed; i++)
                {
                    ViewModelUiHost.DrainUi(ui);
                    await Task.Delay(10);
                }

                Assert.IsTrue(ui.Session.IsClosed);
                await sftp.Received(1).CloseSessionAsync(session.SessionId, Arg.Any<CancellationToken>());
            }
            finally
            {
                if (!ui.Session.IsClosed)
                {
                    window.ForceClose();
                    ViewModelUiHost.DrainUi(ui);
                }
                window.Unmount(ui.Arena);
            }
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task MainWindowClose_PersistsConnectedTerminalAndStandaloneSftpProfiles()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        ISettingsService settingsService = Substitute.For<ISettingsService>();
        SessionProfile sftpProfile = CreateSftpProfile();
        SshSession sftpSession = CreateSession(sftpProfile.Id);
        ConfigureInitialLoad(sftp, sftpSession.SessionId);
        SessionProfile terminalProfile = CreateSshProfile();
        var settings = new AppSettings();
        settings.General.RestoreSessionsOnStartup = true;

        await ViewModelUiHost.RunOnUiAsync(() =>
        {
            var vm = new MainWindowViewModel(workflow, sftpService: sftp);
            vm.Layout.AddDocument(new TerminalDocument(new TerminalTabViewModel(FakeTerminal.Emulator())
            {
                Profile = terminalProfile,
                ConnectionStatus = SessionStatus.Connected,
            }));
            vm.Layout.AddDocument(new SftpDocument(
                new SftpDocumentViewModel(
                    sftpProfile,
                    sftpSession,
                    workflow,
                    sftp,
                    new TransferOptions())));
            var window = new MainWindow { DataContext = vm };
            typeof(MainWindow)
                .GetField("_settingsService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, settingsService);
            MethodInfo persist = typeof(MainWindow).GetMethod(
                "PersistWindowBounds",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            persist.Invoke(window, [settings]);

            Assert.AreSequenceEqual(
                [terminalProfile.Id, sftpProfile.Id], settings.General.LastOpenProfileIds, SequenceOrder.InAnyOrder);
            settingsService.Received(1).SaveSettingsAsync(settings);
        });
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public void SftpDocument_ConnectionTooltipUsesNeutralConnectionIdentity()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SshSession session = CreateSession();
        ConfigureInitialLoad(sftp, session.SessionId);
        var viewModel = new SftpDocumentViewModel(
            CreateSftpProfile(),
            session,
            workflow,
            sftp,
            new TransferOptions());
        var document = new SftpDocument(viewModel);

        Assert.AreEqual("Files · SFTP · root@files.example.com:22", document.ConnectionTooltip);
    }

    /// <summary>
    /// 回归:独立 SFTP 标签的远程栏必须拿到「默认编辑器」解析回调。
    /// 曾经只有终端侧边栏的 FileBrowserViewModel 被宿主注入该回调,独立 SFTP 标签自己 new
    /// 的那个漏了,导致右键「使用默认编辑器打开」在明明已配置的情况下仍报“未配置”。
    /// </summary>
    [TestMethod]
    [TestCategory("Sftp")]
    public async Task SftpDocument_ForwardsDefaultEditorResolverToRemotePane()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SshSession session = CreateSession();
        ConfigureInitialLoad(sftp, session.SessionId);

        var document = new SftpDocumentViewModel(
            CreateSftpProfile(),
            session,
            workflow,
            sftp,
            new TransferOptions(),
            transferSink: null,
            getDefaultEditorPath: () => Task.FromResult<string?>("code"));

        Assert.IsNotNull(
            document.RemoteFiles.GetDefaultEditorPath,
            "远程栏没有拿到默认编辑器解析回调,「使用默认编辑器打开」会误报未配置。");
        Assert.AreEqual("code", await document.RemoteFiles.GetDefaultEditorPath());
    }

    /// <summary>未注入解析回调时的失败形态:面板只能当作“未配置”处理(即修复前的行为)。</summary>
    [TestMethod]
    [TestCategory("Sftp")]
    public void SftpDocument_WithoutDefaultEditorResolver_LeavesResolverUnset()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISftpService sftp = Substitute.For<ISftpService>();
        SshSession session = CreateSession();
        ConfigureInitialLoad(sftp, session.SessionId);

        var document = new SftpDocumentViewModel(
            CreateSftpProfile(),
            session,
            workflow,
            sftp,
            new TransferOptions());

        Assert.IsNull(document.RemoteFiles.GetDefaultEditorPath);
    }

    /// <summary>
    /// 下载完成后对本地栏的刷新通知必须留在 UI 线程上。
    /// (自 Todo2VisualCaptureUiTests 迁入:那个文件其余部分是视觉断言,已删除;这条验的是
    /// 线程编组这种真会出 bug 的行为,与视觉无关,故保留。)
    /// </summary>
    [TestMethod]
    [TestCategory("Sftp")]
    public async Task DownloadSelectedAsync_RefreshNotificationsStayOnUiSynchronizationContext()
    {
        await ViewModelUiHost.RunOnUiAsync(async () =>
        {
            (MainWindowViewModel vm, SessionProfile profile, _, ISftpService sftpService) = CreateConnectedSshViewModel();
            await vm.OpenSftpForProfileAsync(profile);
            SftpDocument document = vm.Layout.AllDocuments().OfType<SftpDocument>().Single();
            await document.ViewModel.InitialLoadTask;
            RemoteFileInfoViewModel remote = document.ViewModel.RemoteFiles.Files.Single(file => !file.IsParentEntry);
            document.ViewModel.RemoteFiles.SelectedFiles.Add(remote);

            int uiThread = Environment.CurrentManagedThreadId;
            List<int> notificationThreads = [];
            void OnPropertyChanged(object? _1, PropertyChangedEventArgs _2) => notificationThreads.Add(Environment.CurrentManagedThreadId);
            void OnCollectionChanged(object? _1, NotifyCollectionChangedEventArgs _2) => notificationThreads.Add(Environment.CurrentManagedThreadId);
            document.ViewModel.LocalFiles.PropertyChanged += OnPropertyChanged;
            document.ViewModel.LocalFiles.Entries.CollectionChanged += OnCollectionChanged;

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sftpService.DownloadFileAsync(
                    Arg.Any<Guid>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<IProgress<TransferProgress>?>(),
                    cancellationToken: Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    started.SetResult();
                    return finished.Task;
                });

            try
            {
                Task download = document.ViewModel.DownloadSelectedAsync();
                await started.Task;

                // 从线程池完成下载 —— 若刷新通知没被编组回 UI 线程,下面的断言就会抓到工作线程 Id。
                await Task.Run(finished.SetResult);
                await download;
                Assert.IsNotEmpty(notificationThreads);
                Assert.IsTrue(notificationThreads.All(thread => thread == uiThread));
            }
            finally
            {
                document.ViewModel.LocalFiles.PropertyChanged -= OnPropertyChanged;
                document.ViewModel.LocalFiles.Entries.CollectionChanged -= OnCollectionChanged;

                // 收尾必须留在 UI 泵体**内部** await。无头会话只在泵体执行期间排空 UI 调度器;
                // 把 CloseAsync 挪到工作项之外等,它要排空的在途操作其续体绑在 UI 线程上,永远不会被执行。
                await document.ViewModel.CloseAsync();
            }
        });
    }

    /// <summary>装配一个「SSH 会话已连上、SFTP 可列目录」的主窗口视图模型(含一个 readme.txt)。</summary>
    private static (MainWindowViewModel ViewModel, SessionProfile Profile, ISshClientWrapper SshClient, ISftpService SftpService) CreateConnectedSshViewModel()
    {
        IConnectionWorkflowService workflow = Substitute.For<IConnectionWorkflowService>();
        ISshConnectionService sshConnectionService = Substitute.For<ISshConnectionService>();
        ISshClientWrapper sshClient = Substitute.For<ISshClientWrapper>();
        IShellStreamWrapper shellStream = Substitute.For<IShellStreamWrapper>();
        ISftpService sftpService = Substitute.For<ISftpService>();
        ITerminalEmulator terminal = FakeTerminal.Emulator();
        shellStream.CanRead.Returns(true);
        shellStream.ReadAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(FakeShellReads.UntilCancelled);
        var profile = new SessionProfile
        {
            Name = "Files",
            Host = "files.example.com",
            Port = 22,
            Username = "root",
            AuthMethod = AuthMethod.Password,
            Password = "secret",
        };
        var session = new SshSession
        {
            SessionId = Guid.NewGuid(),
            ConnectionInfo = new()
            {
                Host = profile.Host,
                Port = profile.Port,
                Username = profile.Username,
                AuthMethod = profile.AuthMethod,
            },
            Status = SessionStatus.Connected,
        };
        workflow.ConnectProfileAsync(profile, Arg.Any<CancellationToken>()).Returns(session);
        sshConnectionService.GetClient(session.SessionId).Returns(sshClient);
        sshClient.CreateShellStreamAsync("xterm-256color", 120, 32, 0, 0, 4096, Arg.Any<IReadOnlyDictionary<TerminalMode, uint>?>(), Arg.Any<CancellationToken>()).Returns(shellStream);
        sftpService.GetWorkingDirectoryAsync(session.SessionId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("/home/testuser"));
        sftpService.ListDirectoryAsync(session.SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<RemoteFileInfo>
            {
                new()
                {
                    Name = "readme.txt",
                    FullPath = "/home/testuser/readme.txt",
                    Size = 42,
                    Permissions = "-rw-r--r--",
                    IsDirectory = false,
                    LastModified = new DateTime(2026, 7, 19),
                    Owner = "testuser",
                    Group = "testuser",
                },
            }));
        return (
            new MainWindowViewModel(workflow, sshConnectionService, () => terminal, sftpService: sftpService),
            profile,
            sshClient,
            sftpService
        );
    }

    [TestMethod]
    [TestCategory("Sftp")]
    public async Task SftpTabItem_ForAnFtpDocumentWithoutSshSession_BindsTheStatusDotWithoutErrors()
    {
        // FTP 文档没有 SshSession(它不走 SSH 握手)。标签页曾直接绑 ViewModel.Session.Status,
        // 导致状态灯自始至终不上色。状态改由视图模型直接提供(强类型绑定到 SftpDockTabItem.StatusDotColor)。
        ISftpService sftp = Substitute.For<ISftpService>();
        var sessionId = Guid.NewGuid();
        ConfigureInitialLoad(sftp, sessionId);

        await ViewModelUiHost.RunOnUiAsync(ui =>
        {
            var document = new SftpDocument(new SftpDocumentViewModel(
                CreateFtpProfile(),
                sessionId,
                static (_, _) => Task.CompletedTask,
                sftp,
                new TransferOptions()));
            Assert.IsNull(document.ViewModel.Session, "FTP 文档不该有 SSH 会话。");
            Assert.AreEqual(SessionStatus.Connected, document.ViewModel.Status);

            var tab = new SftpDockTabItem { Document = document };
            ui.Mount(tab);
            try
            {
                ViewModelUiHost.DrainAndRender(ui);
                VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(ui.Arena);
                ColorRgba expectedDot = VelaShellDesignTokens.StatusDotColor(SessionStatus.Connected, tokens);
                Assert.IsGreaterThan((byte)0, expectedDot.A, "前置:已连接状态灯颜色应可见。");

                bool hasStatusDot = ViewModelUiHost.NodesAndSelf(ui.Arena, tab.RootNode)
                    .Any(node => ui.Arena.GetVisualStyle(node).BackgroundRgba == expectedDot.Packed);
                Assert.IsTrue(hasStatusDot, "状态灯没有拿到已连接主题色,标签上就是个看不见的点。");
            }
            finally
            {
                tab.Unmount(ui.Arena);
            }
        });
    }

    private static SessionProfile CreateFtpProfile() => new()
    {
        ConnectionType = ConnectionType.FTP,
        Name = "Files",
        Host = "files.example.com",
        Port = 21,
        Username = "anonymous",
        AuthMethod = AuthMethod.Password,
        Password = "secret",
    };

    private static void ConfigureInitialLoad(ISftpService sftp, Guid sessionId)
    {
        sftp.GetWorkingDirectoryAsync(sessionId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("/"));
        sftp.ListDirectoryAsync(sessionId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<RemoteFileInfo>()));
    }

    private static SshSession CreateSession(Guid? sessionId = null) => new()
    {
        SessionId = sessionId ?? Guid.NewGuid(),
        ConnectionInfo = new()
        {
            Host = "files.example.com",
            Port = 22,
            Username = "root",
            AuthMethod = AuthMethod.Password,
            Password = "secret",
        },
        Status = SessionStatus.Connected,
    };

    private static SessionProfile CreateSftpProfile() => new()
    {
        ConnectionType = ConnectionType.SFTP,
        Name = "Files",
        Host = "files.example.com",
        Port = 22,
        Username = "root",
        AuthMethod = AuthMethod.Password,
        Password = "secret",
    };

    private static SessionProfile CreateSshProfile() => new()
    {
        ConnectionType = ConnectionType.SSH,
        Name = "Server",
        Host = "server.example.com",
        Port = 22,
        Username = "root",
        AuthMethod = AuthMethod.Password,
        Password = "secret",
    };
}
