using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VelaShell.ViewModels;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 主密码锁屏(见 <see cref="MainWindowViewModel.IsLockScreenVisible" />):盖住主窗口内容,解锁之前什么都做不了。
/// 表单是 <see cref="MainWindowViewModel.LockScreen" />(与解锁框同一个 <see cref="MasterPasswordDialogViewModel" />)。
/// </summary>
/// <remarks>
/// 开了快速解锁时,每次锁屏出现都先自动发起一次 Windows Hello / Touch ID;窗口不在前台(空闲锁定、系统锁屏时锁定)就等它回到前台再发起,
/// 免得系统验证框在用户不在的时候弹出来、超时取消。取消了留在锁屏上,可以再点按钮或输主密码。
/// </remarks>
public partial class LockScreenView : UserControl
{
    private MasterPasswordDialogViewModel? _autoStarted;
    private bool _reactivated;
    private Window? _activationWatched;

    /// <summary>初始化锁屏。</summary>
    public LockScreenView()
    {
        InitializeComponent();
        Form.DataContextChanged += (_, _) => OnFormChanged();
        Form.AddHandler(KeyDownEvent, OnFormKeyDown, RoutingStrategies.Bubble);
    }

    private MainWindowViewModel? Host => DataContext as MainWindowViewModel;

    private MasterPasswordDialogViewModel? FormModel => Form.DataContext as MasterPasswordDialogViewModel;

    /// <summary>锁屏换上一份新表单(又锁上了一次):记下窗口句柄、聚焦输入框、按需自动发起快速解锁。</summary>
    private void OnFormChanged()
    {
        if (FormModel is not { } vm)
        {
            return;
        }
        vm.OwnerWindow = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? 0;
        // 等这一拍的布局:表单刚从不可见变成可见,这时聚焦还落不上去。
        Dispatcher.UIThread.Post(() =>
        {
            FocusFirstField();
            MaybeAutoStartQuickUnlock(vm);
        }, DispatcherPriority.Loaded);
    }

    private void MaybeAutoStartQuickUnlock(MasterPasswordDialogViewModel vm)
    {
        if (!vm.ShouldAutoStartQuickUnlock || ReferenceEquals(_autoStarted, vm) || !ReferenceEquals(FormModel, vm))
        {
            return;
        }
        var window = TopLevel.GetTopLevel(this) as Window;
        // 窗口不在前台,或者这次是刚刚锁定的(用户就在跟前点的「锁定」):等窗口下一次回到前台再发起。
        if (window is { IsActive: false } || (Host?.LockScreenDefersQuickUnlock == true && !_reactivated))
        {
            if (window is not null)
            {
                WatchActivation(window);
            }
            return;
        }
        _autoStarted = vm;
        StartQuickUnlock();
    }

    private void WatchActivation(Window window)
    {
        if (ReferenceEquals(_activationWatched, window))
        {
            return;
        }
        _activationWatched = window;
        window.Activated += OnWindowActivated;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.Activated -= OnWindowActivated;
        }
        _activationWatched = null;
        if (FormModel is { Mode: MasterPasswordDialogMode.Unlock, IsBusy: false } vm)
        {
            _reactivated = true;
            try
            {
                MaybeAutoStartQuickUnlock(vm);
            }
            finally
            {
                _reactivated = false;
            }
        }
    }

    private void QuickUnlock_Click(object? sender, RoutedEventArgs e) => StartQuickUnlock();

    private void StartQuickUnlock() => FireAndForget.Run(async () =>
    {
        if (FormModel is not { } vm)
        {
            return;
        }
        if (await vm.UnlockWithQuickUnlockAsync())
        {
            Host?.CompleteLockScreen(unlocked: true);
            return;
        }
        FocusFirstField();
    });

    private void Confirm_Click(object? sender, RoutedEventArgs e) => Confirm();

    private void Confirm() => FireAndForget.Run(async () =>
    {
        if (FormModel is not { } vm)
        {
            return;
        }
        if (await vm.ConfirmAsync())
        {
            // 解开了、忘了主密码另起了新密钥、用恢复码解开后设好了新主密码。
            Host?.CompleteLockScreen(unlocked: true, vm.CompletionNotice);
            return;
        }
        FocusFirstField();
    });

    private void Secondary_Click(object? sender, RoutedEventArgs e)
    {
        if (FormModel is not { IsBusy: false } vm)
        {
            return;
        }
        switch (vm.Mode)
        {
            case MasterPasswordDialogMode.Forget:
                vm.BackToUnlock();
                FocusFirstField();
                break;
            case MasterPasswordDialogMode.SetAfterRecovery:
                // 以后再说:已经用恢复码解开了,下次启动仍可用恢复码。
                vm.Cancel();
                Host?.CompleteLockScreen(unlocked: true);
                break;
            default:
                // 解不了锁(没有任何口令解得开)时先不解锁:应用照常可用,已存的机密读不出来,状态栏的锁形图标随时再试。
                Host?.CompleteLockScreen(unlocked: false);
                break;
        }
    }

    private void ToggleRecovery_Click(object? sender, RoutedEventArgs e)
    {
        if (FormModel is { } vm)
        {
            vm.UseRecoveryCode = !vm.UseRecoveryCode;
            FocusFirstField();
        }
    }

    private void Forgot_Click(object? sender, RoutedEventArgs e) => FormModel?.BeginForget();

    /// <summary>回车 = 确定(忘了主密码那一步除外:另起新密钥要明明白白点那颗红框按钮);Esc 在那一步 = 返回。</summary>
    private void OnFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (FormModel is not { } vm)
        {
            return;
        }
        if (e.Key == Key.Enter && vm.ShowsLockScreenConfirm && e.Source is TextBox)
        {
            Confirm();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.Mode == MasterPasswordDialogMode.Forget && !vm.IsBusy)
        {
            vm.BackToUnlock();
            FocusFirstField();
            e.Handled = true;
        }
    }

    private void FocusFirstField()
    {
        if (FormModel is not { } vm)
        {
            return;
        }
        Control? target = vm.ShowsLockScreenPassword ? PasswordBox
            : vm.ShowsLockScreenRecoveryInput ? RecoveryCodeBox
            : vm.ShowsNewPassword ? NewPasswordBox
            : vm.ShowsLockScreenSecondary ? SecondaryButton
            : null;
        target?.Focus();
    }
}
