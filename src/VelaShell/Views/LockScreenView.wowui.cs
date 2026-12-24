using System.ComponentModel;
using System.Security;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 主密码锁屏视图:盖住主窗口标题栏以下区域,支持主密码、恢复码、Windows Hello / Touch ID 快速解锁、
/// 忘了主密码与恢复后重设主密码。
/// </summary>
public partial class LockScreenView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<string> _passwordText = new(string.Empty);
    private readonly ArcScopedState<string> _newPasswordText = new(string.Empty);
    private readonly ArcScopedState<string> _confirmPasswordText = new(string.Empty);

    private MainWindowViewModel? _observedHost;
    private MasterPasswordDialogViewModel? _observedForm;
    private MasterPasswordDialogViewModel? _autoStarted;
    private NodeId _rootNode = NodeId.None;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public MainWindowViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal MasterPasswordDialogViewModel? FormModel
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.LockScreen;
        }
    }

    internal string PasswordInput => _passwordText.Value;
    internal string NewPasswordInput => _newPasswordText.Value;
    internal string ConfirmPasswordInput => _confirmPasswordText.Value;

    internal static string CheckingText => LocalizedStrings.Instance["LockScreen_Checking"];
    internal static string OrUsePasswordText => LocalizedStrings.Instance["LockScreen_OrUsePassword"];
    internal static string RecoveryCodeLabel => LocalizedStrings.Instance["MasterPassword_RecoveryCodeLabel"];
    internal static string NewPasswordLabel => LocalizedStrings.Instance["MasterPassword_NewPasswordLabel"];
    internal static string ConfirmPasswordLabel => LocalizedStrings.Instance["MasterPassword_ConfirmPasswordLabel"];
    internal static string StrengthHintText => LocalizedStrings.Instance["MasterPassword_StrengthHint"];
    internal static string AsciiNoteText => LocalizedStrings.Instance["MasterPassword_AsciiNote"];
    internal static string BusyText => LocalizedStrings.Instance["MasterPassword_Busy"];
    internal static string ForgotText => LocalizedStrings.Instance["MasterPassword_Forgot"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;

    /// <summary>将键盘焦点移入锁屏根节点或首个输入框。</summary>
    public void FocusRoot()
    {
        VelaUiDispatcher.Post(() =>
        {
            if (MountedArena is not { } arena || VelaUiHost.MainContext is not { } ctx)
            {
                return;
            }
            NodeId input = FindFirstInputNode(arena, _rootNode);
            NodeId target = !input.IsNone ? input : _rootNode;
            if (!target.IsNone && arena.IsAlive(target) && arena.IsFocusable(target))
            {
                ctx.Focus.Focus(target, FocusOrigin.Programmatic);
            }
        });
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _passwordText.Attach(ref disposables);
        _newPasswordText.Attach(ref disposables);
        _confirmPasswordText.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindHost(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() =>
        {
            BindForm(null);
            BindHost(null);
            ClearBuffers();
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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

    private void BindHost(MainWindowViewModel? next)
    {
        if (ReferenceEquals(_observedHost, next))
        {
            BindForm(next?.LockScreen);
            return;
        }
        if (_observedHost is not null)
        {
            _observedHost.PropertyChanged -= OnHostPropertyChanged;
        }
        _observedHost = next;
        if (_observedHost is not null)
        {
            _observedHost.PropertyChanged += OnHostPropertyChanged;
        }
        BindForm(_observedHost?.LockScreen);
        BumpRevision();
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnHostPropertyChanged(sender, e));
            return;
        }
        if (e.PropertyName is nameof(MainWindowViewModel.LockScreen) or nameof(MainWindowViewModel.IsLockScreenVisible))
        {
            BindForm(_observedHost?.LockScreen);
        }
        BumpRevision();
    }

    private void BindForm(MasterPasswordDialogViewModel? next)
    {
        if (ReferenceEquals(_observedForm, next))
        {
            return;
        }
        if (_observedForm is not null)
        {
            _observedForm.PropertyChanged -= OnFormPropertyChanged;
        }
        _observedForm = next;
        ClearBuffers();
        if (_observedForm is not null)
        {
            _observedForm.PropertyChanged += OnFormPropertyChanged;
            _observedForm.OwnerWindow = VelaUiHost.MainSession?.Window.NativeWindowHandle ?? 0;
            FocusRoot();
            MaybeAutoStartQuickUnlock(_observedForm);
        }
        BumpRevision();
    }

    private void OnFormPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void ClearBuffers()
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(ClearBuffers);
            return;
        }
        _passwordText.Value = string.Empty;
        _newPasswordText.Value = string.Empty;
        _confirmPasswordText.Value = string.Empty;
    }

    private void MaybeAutoStartQuickUnlock(MasterPasswordDialogViewModel vm)
    {
        if (!vm.ShouldAutoStartQuickUnlock || ReferenceEquals(_autoStarted, vm) || !ReferenceEquals(_observedForm, vm))
        {
            return;
        }
        if (ViewModel?.LockScreenDefersQuickUnlock == true)
        {
            return;
        }
        _autoStarted = vm;
        StartQuickUnlock();
    }

    private void StartQuickUnlock() => FireAndForget.Run(async () =>
    {
        if (_observedForm is not { } vm)
        {
            return;
        }
        bool unlocked = await vm.UnlockWithQuickUnlockAsync();
        if (unlocked)
        {
            await VelaUiDispatcher.InvokeAsync(() =>
            {
                ClearBuffers();
                ViewModel?.CompleteLockScreen(unlocked: true);
            });
            return;
        }
        FocusRoot();
    });

    private void ConfirmClick() => Confirm();

    private void Confirm() => FireAndForget.Run(async () =>
    {
        if (_observedForm is not { } vm)
        {
            return;
        }
        bool ok = await vm.ConfirmAsync();
        if (ok)
        {
            ClearBuffers();
            ViewModel?.CompleteLockScreen(unlocked: true, vm.CompletionNotice);
            return;
        }
        FocusRoot();
    });

    private void SecondaryClick()
    {
        if (_observedForm is not { IsBusy: false } vm)
        {
            return;
        }
        switch (vm.Mode)
        {
            case MasterPasswordDialogMode.Forget:
                vm.BackToUnlock();
                FocusRoot();
                break;
            case MasterPasswordDialogMode.SetAfterRecovery:
                vm.Cancel();
                ClearBuffers();
                ViewModel?.CompleteLockScreen(unlocked: true);
                break;
            default:
                ClearBuffers();
                ViewModel?.CompleteLockScreen(unlocked: false);
                break;
        }
    }

    private void ToggleRecoveryClick()
    {
        if (_observedForm is { } vm)
        {
            vm.UseRecoveryCode = !vm.UseRecoveryCode;
            FocusRoot();
        }
    }

    private void ForgotClick() => _observedForm?.BeginForget();

    private void HandlePasswordChange(string text)
    {
        _passwordText.Value = text;
        if (_observedForm is { } vm)
        {
            vm.Password = ToSecureString(text);
        }
    }

    private void HandleNewPasswordChange(string text)
    {
        _newPasswordText.Value = text;
        if (_observedForm is { } vm)
        {
            vm.NewPassword = ToSecureString(text);
        }
    }

    private void HandleConfirmPasswordChange(string text)
    {
        _confirmPasswordText.Value = text;
        if (_observedForm is { } vm)
        {
            vm.ConfirmPassword = ToSecureString(text);
        }
    }

    private void HandleRecoveryChange(string text)
    {
        if (_observedForm is { } vm)
        {
            vm.RecoveryCodeInput = text;
        }
    }

    private void HandlePasswordSubmit(string _)
    {
        if (_observedForm is { ShowsLockScreenConfirm: true, CanConfirm: true })
        {
            Confirm();
        }
    }

    private void HandleRecoverySubmit(string _)
    {
        if (_observedForm is { ShowsLockScreenConfirm: true, CanConfirm: true })
        {
            Confirm();
        }
    }

    private void HandleKeyDown(RoutedEvent e)
    {
        if (_observedForm is not { } vm)
        {
            return;
        }
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key == TerminalKey.Escape && vm.Mode == MasterPasswordDialogMode.Forget && !vm.IsBusy)
        {
            vm.BackToUnlock();
            FocusRoot();
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private static SecureString ToSecureString(string text)
    {
        var secure = new SecureString();
        for (int i = 0; i < text.Length; i++)
        {
            secure.AppendChar(text[i]);
        }
        secure.MakeReadOnly();
        return secure;
    }

    private static NodeId FindFirstInputNode(NodeArena arena, NodeId node)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return NodeId.None;
        }
        if (arena.GetTag(node) == ElementTag.Input && arena.IsFocusable(node))
        {
            return node;
        }
        NodeId child = arena.GetTopology(node).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindFirstInputNode(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }
}
