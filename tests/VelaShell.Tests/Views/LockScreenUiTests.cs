using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NSubstitute;
using VelaShell.Behaviors;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Localization;
using VelaShell.Presentation.Services;
using VelaShell.Security;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 主密码锁屏的界面:口令框走 SecurePasswordBox、回车解锁、开了快速解锁时锁屏一出现就发起一次系统验证。
/// 解锁用真的服务(临时数据目录,不碰系统密钥链);快速解锁用替身(不弹真的系统框)。
/// </summary>
[TestClass]
[TestCategory("SettingsUi")]
public sealed class LockScreenUiTests
{
    private const string Password = "correct horse battery staple";

    private static HeadlessUnitTestSession _session = null!;
    private string _root = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(LockScreenUiTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "velashell-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 留给临时目录清理。
        }
    }

    private static MainWindowViewModel ViewModel(IMasterPasswordGate gate) =>
        new(Substitute.For<IConnectionWorkflowService>(), Substitute.For<ISshConnectionService>(), () => FakeTerminal.Emulator(),
            masterPassword: gate);

    private static (Window Window, LockScreenView View) Host(MainWindowViewModel vm)
    {
        var view = new LockScreenView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        window.Activate();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, "等不到预期的状态");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
    }

    [TestMethod]
    public Task EnterThePassword_PressEnter_Unlocks() => _session.RunOnUiAsync(async () =>
    {
        string keyFile = Path.Combine(_root, "secret.key");
        var first = new MasterPasswordService(new AesSecretProtector(keyFile));
        Assert.AreEqual(MasterPasswordChangeStatus.Done,
            (await first.EnableAsync(System.Text.Encoding.UTF8.GetBytes(Password), createRecoveryCode: true)).Status);
        var service = new MasterPasswordService(new AesSecretProtector(keyFile));
        MainWindowViewModel vm = ViewModel(service);
        Task<bool> waiting = vm.WaitForLockScreenAsync();
        (Window window, LockScreenView view) = Host(vm);
        try
        {
            await UntilAsync(() => vm.LockScreen is not null);
            Dispatcher.UIThread.RunJobs();
            TextBox password = view.FindControl<TextBox>("PasswordBox")!;
            Assert.IsTrue(password.IsEffectivelyVisible);
            Assert.IsTrue(SecurePasswordBox.GetEnabled(password), "口令不进剪贴板、不进历史");
            Assert.IsTrue(view.FindControl<Button>("ForgotButton")!.IsEffectivelyVisible);
            Assert.IsTrue(view.FindControl<Button>("UseRecoveryButton")!.IsEffectivelyVisible);
            Assert.IsFalse(view.FindControl<Button>("SecondaryButton")!.IsVisible, "能解锁时没有「先不解锁」");
            Assert.AreEqual(Strings.Get("LockScreen_Title"), view.FindControl<TextBlock>("TitleText")!.Text);

            vm.LockScreen!.Password = SecureStringConvert.FromPlaintext(Password);
            password.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Enter,
                Source = password
            });

            await UntilAsync(() => !vm.IsLockScreenVisible);
            Assert.IsFalse(service.IsLocked);
            Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task WithQuickUnlock_PromptsOnceWhenTheLockScreenAppears() => _session.RunOnUiAsync(async () =>
    {
        IMasterPasswordService service = Substitute.For<IMasterPasswordService>();
        service.IsEnabled.Returns(true);
        service.IsLocked.Returns(true);
        service.QuickUnlockKind.Returns(QuickUnlockKind.WindowsHello);
        service.HasQuickUnlock.Returns(true);
        service.GetStatus().Returns(new MasterKeyStatus { Protection = MasterKeyProtection.UserBoundFile, MasterPasswordEnabled = true });
        service.UnlockWithQuickUnlockAsync(Arg.Any<nint>(), Arg.Any<CancellationToken>())
            .Returns(new MasterPasswordUnlockResult(MasterPasswordUnlockStatus.Canceled));
        MainWindowViewModel vm = ViewModel(service);
        (Window window, LockScreenView view) = Host(vm);
        try
        {
            await vm.ShowLockScreenAsync();
            await UntilAsync(() => service.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMasterPasswordService.UnlockWithQuickUnlockAsync)));
            Dispatcher.UIThread.RunJobs();

            await service.Received(1).UnlockWithQuickUnlockAsync(Arg.Any<nint>(), Arg.Any<CancellationToken>());
            Assert.IsTrue(view.FindControl<Button>("QuickUnlockButton")!.IsEffectivelyVisible);
            Assert.IsTrue(view.FindControl<TextBox>("PasswordBox")!.IsEffectivelyVisible, "取消之后留在锁屏上输主密码");
            Assert.IsTrue(vm.IsLockScreenVisible);
            Assert.AreEqual(Strings.Get("MasterPassword_QuickUnlockCanceled"), vm.LockScreen!.ErrorText);

            service.UnlockWithQuickUnlockAsync(Arg.Any<nint>(), Arg.Any<CancellationToken>())
                .Returns(new MasterPasswordUnlockResult(MasterPasswordUnlockStatus.Unlocked));
            view.FindControl<Button>("QuickUnlockButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => !vm.IsLockScreenVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task RightAfterLocking_DoesNotPromptByItself() => _session.RunOnUiAsync(async () =>
    {
        IMasterPasswordService service = Substitute.For<IMasterPasswordService>();
        service.IsEnabled.Returns(true);
        service.IsLocked.Returns(true);
        service.QuickUnlockKind.Returns(QuickUnlockKind.WindowsHello);
        service.HasQuickUnlock.Returns(true);
        service.GetStatus().Returns(new MasterKeyStatus { Protection = MasterKeyProtection.UserBoundFile, MasterPasswordEnabled = true });
        service.UnlockWithQuickUnlockAsync(Arg.Any<nint>(), Arg.Any<CancellationToken>())
            .Returns(new MasterPasswordUnlockResult(MasterPasswordUnlockStatus.Unlocked));
        MainWindowViewModel vm = ViewModel(service);
        (Window window, LockScreenView view) = Host(vm);
        try
        {
            vm.OnSecretsLocked(); // 用户刚点了「锁定」(窗口就在前台)
            await UntilAsync(() => vm.LockScreen is not null);
            for (int i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }

            await service.DidNotReceiveWithAnyArgs().UnlockWithQuickUnlockAsync(default, default);
            Assert.IsTrue(vm.IsLockScreenVisible, "刚锁上就自己发起 Windows Hello,锁定就没有意义了");
            Assert.IsTrue(view.FindControl<Button>("QuickUnlockButton")!.IsEffectivelyVisible, "按钮在,用户点了才发起");

            view.FindControl<Button>("QuickUnlockButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => !vm.IsLockScreenVisible);
            await service.Received(1).UnlockWithQuickUnlockAsync(Arg.Any<nint>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            window.Close();
        }
    });
}
