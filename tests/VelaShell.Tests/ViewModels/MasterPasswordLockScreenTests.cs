using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Core.Data;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Presentation.Commands;
using VelaShell.Presentation.Services;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 主密码锁屏(velashell-docs《主密码保护设计》§5):锁着时盖上锁屏、命令一律不执行;交互式请求等锁屏解开;
/// 用恢复码解开的留在锁屏上设新主密码;解不了锁时可以先不解锁;没开主密码、或其实没锁时不盖。
/// </summary>
[TestClass]
public sealed class MasterPasswordLockScreenTests
{
    private static IMasterPasswordService Service(bool locked = true, MasterPasswordProblem problem = MasterPasswordProblem.None)
    {
        IMasterPasswordService service = Substitute.For<IMasterPasswordService>();
        service.IsEnabled.Returns(true);
        service.IsLocked.Returns(locked);
        service.GetStatus().Returns(new MasterKeyStatus
        {
            Protection = MasterKeyProtection.UserBoundFile,
            MasterPasswordEnabled = true,
            MasterPasswordProblem = problem
        });
        return service;
    }

    private static MainWindowViewModel ViewModel(IMasterPasswordGate? gate) =>
        new(Substitute.For<IConnectionWorkflowService>(), Substitute.For<ISshConnectionService>(), () => FakeTerminal.Emulator(),
            masterPassword: gate);

    [TestMethod]
    public async Task Locking_CoversTheWindow_AndNoCommandRunsUntilUnlocked()
    {
        IMasterPasswordService service = Service();
        MainWindowViewModel vm = ViewModel(service);
        int ran = 0;
        vm.Commands.Register(new CommandDescriptor("test.probe", "probe", "test", () => ran++));
        var changes = new List<bool>();
        vm.LockScreenVisibilityChanged += changes.Add;

        vm.OnSecretsLocked();
        await vm.ShowLockScreenAsync();

        Assert.IsTrue(vm.IsLockScreenVisible);
        Assert.IsNotNull(vm.LockScreen);
        Assert.AreEqual(MasterPasswordDialogMode.Unlock, vm.LockScreen.Mode);
        Assert.AreEqual(Strings.Get("LockScreen_Title"), vm.LockScreen.LockScreenTitle);
        Assert.IsTrue(vm.LockScreen.ShowsLockScreenConfirm);
        Assert.IsFalse(vm.LockScreen.ShowsLockScreenSecondary, "能解锁时没有「先不解锁」");
        vm.RunCommand!.Execute("test.probe").Subscribe();
        vm.ShortcutCommand.Execute("test.probe").Subscribe();
        Assert.AreEqual(0, ran, "锁屏期间菜单、命令面板、快捷键都不执行");

        service.IsLocked.Returns(false);
        vm.OnSecretsUnlocked();

        Assert.IsFalse(vm.IsLockScreenVisible);
        Assert.IsNull(vm.LockScreen);
        vm.RunCommand!.Execute("test.probe").Subscribe();
        Assert.AreEqual(1, ran);
        Assert.AreSequenceEqual([true, false], changes);
    }

    [TestMethod]
    public async Task InteractiveRequests_WaitForTheLockScreen()
    {
        IMasterPasswordService service = Service();
        MainWindowViewModel vm = ViewModel(service);

        Task<bool> first = vm.WaitForLockScreenAsync();
        Task<bool> second = vm.WaitForLockScreenAsync();
        await vm.ShowLockScreenAsync();

        Assert.IsTrue(vm.IsLockScreenVisible);
        Assert.IsFalse(first.IsCompleted);
        Assert.IsFalse(second.IsCompleted);

        service.IsLocked.Returns(false);
        vm.OnSecretsUnlocked();

        Assert.IsTrue(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsTrue(await second.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task UnlockedWithTheRecoveryCode_StaysOnTheLockScreenToSetANewPassword()
    {
        IMasterPasswordService service = Service();
        MainWindowViewModel vm = ViewModel(service);
        Task<bool> waiting = vm.WaitForLockScreenAsync();
        await vm.ShowLockScreenAsync();

        service.IsLocked.Returns(false);
        service.UnlockedWithRecoveryCode.Returns(true);
        vm.OnSecretsUnlocked();

        Assert.IsTrue(vm.IsLockScreenVisible, "锁屏接着请用户设新的主密码");
        Assert.IsFalse(waiting.IsCompleted);

        vm.CompleteLockScreen(unlocked: true); // 「以后再说」或设好了
        Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsFalse(vm.IsLockScreenVisible);
    }

    [TestMethod]
    public async Task CannotUnlock_OffersToContinueWithoutUnlocking()
    {
        IMasterPasswordService service = Service(problem: MasterPasswordProblem.HeaderMissing);
        MainWindowViewModel vm = ViewModel(service);
        Task<bool> waiting = vm.WaitForLockScreenAsync();
        await vm.ShowLockScreenAsync();

        Assert.IsNotNull(vm.LockScreen);
        Assert.IsTrue(vm.LockScreen.HasProblem);
        Assert.IsFalse(vm.LockScreen.ShowsLockScreenConfirm, "没有口令解得开,不摆解锁按钮");
        Assert.IsTrue(vm.LockScreen.ShowsLockScreenSecondary);
        Assert.AreEqual(Strings.Get("LockScreen_ContinueLocked"), vm.LockScreen.LockScreenSecondaryText);
        Assert.AreEqual(3, vm.LockScreen.LockScreenSecondaryColumnSpan, "旁边没有解锁按钮,占满整行");
        Assert.IsFalse(vm.LockScreen.ShowsLockScreenPassword, "主密码、恢复码都解不开,不摆输入框");
        Assert.IsFalse(vm.LockScreen.ShowsLockScreenRecoveryLink);
        Assert.IsTrue(vm.LockScreen.ShowsUnlockLinks, "「忘了主密码?」还在");

        vm.CompleteLockScreen(unlocked: false);

        Assert.IsFalse(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsFalse(vm.IsLockScreenVisible);
    }

    [TestMethod]
    public async Task Forget_GoesBackToUnlock_OnTheLockScreen()
    {
        MainWindowViewModel vm = ViewModel(Service());
        await vm.ShowLockScreenAsync();
        MasterPasswordDialogViewModel form = vm.LockScreen!;

        form.BeginForget();
        Assert.IsTrue(form.IsDestructive);
        Assert.IsTrue(form.ShowsLockScreenSecondary);
        Assert.AreEqual(Strings.Get("LockScreen_Back"), form.LockScreenSecondaryText);
        Assert.AreEqual(Strings.Get("MasterPassword_ForgetTitle"), form.LockScreenTitle);

        form.BackToUnlock();
        Assert.AreEqual(MasterPasswordDialogMode.Unlock, form.Mode);
        Assert.IsTrue(vm.IsLockScreenVisible);
    }

    [TestMethod]
    public async Task ProvisionalLockScreen_IsLiftedWhenItTurnsOutNotLocked()
    {
        MainWindowViewModel vm = ViewModel(Service(locked: false));

        vm.BeginProvisionalLockScreen();
        Assert.IsTrue(vm.IsLockScreenVisible, "看到主密码的头就先盖上,第一帧不露内容");
        Assert.IsNull(vm.LockScreen);

        await vm.ShowLockScreenAtStartupAsync();

        Assert.IsFalse(vm.IsLockScreenVisible);
        Assert.IsTrue(await vm.WaitForLockScreenAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task WithoutAMasterPassword_ThereIsNoLockScreen()
    {
        MainWindowViewModel vm = ViewModel(null);

        vm.BeginProvisionalLockScreen();
        await vm.ShowLockScreenAtStartupAsync();

        Assert.IsFalse(vm.IsLockScreenVisible);
        Assert.IsTrue(await vm.WaitForLockScreenAsync());
    }

    [TestMethod]
    public async Task QuickUnlockSetupHint_ShowsOnlyWhenTheDeviceSupportsItButItIsOff()
    {
        IMasterPasswordService service = Service();
        service.QuickUnlockKind.Returns(QuickUnlockKind.WindowsHello);
        service.HasQuickUnlock.Returns(false);
        MainWindowViewModel vm = ViewModel(service);
        await vm.ShowLockScreenAsync();

        Assert.IsTrue(vm.LockScreen!.ShowsQuickUnlockSetupHint);
        Assert.IsFalse(vm.LockScreen.ShowsQuickUnlockButton);
        Assert.AreEqual(Strings.Format("LockScreen_QuickUnlockHint", "Windows Hello"), vm.LockScreen.QuickUnlockSetupHint);

        vm.CompleteLockScreen(unlocked: false);
        service.HasQuickUnlock.Returns(true);
        await vm.ShowLockScreenAsync();

        Assert.IsFalse(vm.LockScreen!.ShowsQuickUnlockSetupHint);
        Assert.IsTrue(vm.LockScreen.ShowsQuickUnlockButton);
        Assert.IsTrue(vm.LockScreen.ShouldAutoStartQuickUnlock);
    }
}
