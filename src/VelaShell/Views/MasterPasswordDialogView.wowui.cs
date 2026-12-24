using VelaShell.Localization;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>主密码对话框（解锁 / 开启 / 修改 / 关闭 / 恢复码 / 忘记）。</summary>
public partial class MasterPasswordDialogView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private ArcPasswordField? _passwordBox;
    private ArcInput? _recoveryCodeBox;
    private ArcPasswordField? _newPasswordBox;

    /// <summary>以模态窗口展示主密码对话框并返回本次操作是否成功。</summary>
    public static Task<bool> ShowAsync(
        MasterPasswordDialogViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new MasterPasswordDialogView { ViewModel = viewModel };
        int height = viewModel.Mode switch
        {
            MasterPasswordDialogMode.Enable => 480,
            MasterPasswordDialogMode.Change => 460,
            MasterPasswordDialogMode.SetAfterRecovery => 410,
            MasterPasswordDialogMode.ShowRecoveryCode => 280,
            _ => 360
        };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 450,
            height: height,
            minWidth: 400f,
            minHeight: 240f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? string.Empty; } }
    private string DescriptionText { get { _ = _vmRevision.Value; return ViewModel?.Description ?? string.Empty; } }
    private bool HasProblem { get { _ = _vmRevision.Value; return ViewModel?.HasProblem == true; } }
    private string ProblemText { get { _ = _vmRevision.Value; return ViewModel?.ProblemText ?? string.Empty; } }
    private bool ShowsPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowsPassword == true; } }
    private string PasswordLabel { get { _ = _vmRevision.Value; return ViewModel?.PasswordLabel ?? string.Empty; } }
    private string PasswordValue { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Password) ?? string.Empty; } }
    private bool ShowsRecoveryInput { get { _ = _vmRevision.Value; return ViewModel?.ShowsRecoveryInput == true; } }
    private string RecoveryCodeInput { get { _ = _vmRevision.Value; return ViewModel?.RecoveryCodeInput ?? string.Empty; } }
    private bool ShowsNewPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowsNewPassword == true; } }
    private string NewPasswordValue { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.NewPassword) ?? string.Empty; } }
    private string ConfirmPasswordValue { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.ConfirmPassword) ?? string.Empty; } }
    private bool IsWeak { get { _ = _vmRevision.Value; return ViewModel?.IsWeak == true; } }
    private bool ShowsEnableOptions { get { _ = _vmRevision.Value; return ViewModel?.ShowsEnableOptions == true; } }
    private bool CreateRecoveryCode { get { _ = _vmRevision.Value; return ViewModel?.CreateRecoveryCode == true; } }
    private bool AcknowledgeNoBackdoor { get { _ = _vmRevision.Value; return ViewModel?.AcknowledgeNoBackdoor == true; } }
    private bool ShowsRecoveryDisplay { get { _ = _vmRevision.Value; return ViewModel?.ShowsRecoveryDisplay == true; } }
    private string RecoveryCodeDisplay { get { _ = _vmRevision.Value; return ViewModel?.RecoveryCodeDisplay ?? string.Empty; } }
    private bool ShowsQuickUnlockButton { get { _ = _vmRevision.Value; return ViewModel?.ShowsQuickUnlockButton == true; } }
    private string QuickUnlockButtonText { get { _ = _vmRevision.Value; return ViewModel?.QuickUnlockButtonText ?? string.Empty; } }
    private bool ShowsUnlockLinks { get { _ = _vmRevision.Value; return ViewModel?.ShowsUnlockLinks == true; } }
    private bool HasRecoveryCodeOnFile { get { _ = _vmRevision.Value; return ViewModel?.HasRecoveryCodeOnFile == true; } }
    private string RecoveryToggleText { get { _ = _vmRevision.Value; return ViewModel?.RecoveryToggleText ?? string.Empty; } }
    private bool IsBusy { get { _ = _vmRevision.Value; return ViewModel?.IsBusy == true; } }
    private string ErrorText { get { _ = _vmRevision.Value; return ViewModel?.ErrorText ?? string.Empty; } }
    private string CancelText { get { _ = _vmRevision.Value; return ViewModel?.CancelText ?? Loc("Cancel"); } }
    private string ConfirmText { get { _ = _vmRevision.Value; return ViewModel?.ConfirmText ?? Loc("OK"); } }
    private bool IsDestructive { get { _ = _vmRevision.Value; return ViewModel?.IsDestructive == true; } }
    private bool CanConfirm { get { _ = _vmRevision.Value; return ViewModel?.CanConfirm == true; } }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        VelaUiDispatcher.Post(() =>
        {
            if (IsCompleted)
            {
                return;
            }
            if (ViewModel is { } vm)
            {
                vm.OwnerWindow = DialogSession?.Window.NativeWindowHandle ?? 0;
                FocusFirstField();
                if (vm.ShouldAutoStartQuickUnlock)
                {
                    StartQuickUnlock();
                }
            }
        });
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void FocusFirstField()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        NodeId target = NodeId.None;
        if (vm.ShowsPassword && _passwordBox is not null)
        {
            target = _passwordBox.RootNode;
        }
        else if (vm.ShowsRecoveryInput && _recoveryCodeBox is not null)
        {
            target = _recoveryCodeBox.InputNode;
        }
        else if (vm.ShowsNewPassword && _newPasswordBox is not null)
        {
            target = _newPasswordBox.RootNode;
        }
        if (!target.IsNone)
        {
            DialogSession?.Context.Focus.Focus(target);
        }
    }

    private void StartQuickUnlock() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        bool unlocked = await vm.UnlockWithQuickUnlockAsync();
        if (unlocked)
        {
            vm.Cancel();
            Close(vm.Succeeded);
            return;
        }
        FocusFirstField();
    });

    private void HandlePasswordChange(string value) { if (ViewModel is { } vm) vm.Password = SecureStringConvert.FromPlaintext(value); }
    private void HandleRecoveryCodeChange(string value) { if (ViewModel is { } vm) vm.RecoveryCodeInput = value; }
    private void HandleNewPasswordChange(string value) { if (ViewModel is { } vm) vm.NewPassword = SecureStringConvert.FromPlaintext(value); }
    private void HandleConfirmPasswordChange(string value) { if (ViewModel is { } vm) vm.ConfirmPassword = SecureStringConvert.FromPlaintext(value); }
    private void HandleCreateRecoveryCodeChange(bool value) { if (ViewModel is { } vm) vm.CreateRecoveryCode = value; }
    private void HandleAcknowledgeChange(bool value) { if (ViewModel is { } vm) vm.AcknowledgeNoBackdoor = value; }
    private void HandleQuickUnlock() => StartQuickUnlock();

    private void HandleToggleRecovery()
    {
        if (ViewModel is { } vm)
        {
            vm.UseRecoveryCode = !vm.UseRecoveryCode;
            FocusFirstField();
        }
    }

    private void HandleForgot() => ViewModel?.BeginForget();

    private void HandleCancel()
    {
        if (ViewModel is { IsBusy: true })
        {
            return;
        }
        ViewModel?.Cancel();
        Close(ViewModel?.Succeeded == true);
    }

    private void HandleInputSubmit(string _) => HandleConfirm();

    private void HandleConfirm() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { CanConfirm: true } vm)
        {
            return;
        }
        bool done = await vm.ConfirmAsync();
        if (done)
        {
            vm.Cancel();
            Close(vm.Succeeded || vm.Mode == MasterPasswordDialogMode.ShowRecoveryCode);
            return;
        }
        FocusFirstField();
    });

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && !IsDestructive && CanConfirm)
        {
            evt.StopPropagation();
            HandleConfirm();
        }
    }
}
