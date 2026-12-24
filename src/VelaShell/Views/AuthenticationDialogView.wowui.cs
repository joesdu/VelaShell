using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Core.Ssh;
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

/// <summary>
/// 身份验证对话框视图:采集连接凭据(密码 / 证书 / 私钥 / Tailscale SSH),并在登录或取消完成后关闭窗口。
/// </summary>
public partial class AuthenticationDialogView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private ArcInput? _usernameInput;
    private ArcPasswordField? _passwordInput;

    /// <summary>以模态窗口展示身份验证对话框并返回凭据结果；取消返回 null。</summary>
    public static Task<AuthenticationResult?> ShowAsync(
        AuthenticationDialogViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new AuthenticationDialogView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["Auth_Title"],
            width: 520,
            height: 460,
            minWidth: 440f,
            minHeight: 340f,
            owner: owner);
    }

    private string HeaderTitle { get { _ = _vmRevision.Value; return ViewModel?.HeaderTitle ?? Loc("Auth_Title"); } }
    private string TargetText { get { _ = _vmRevision.Value; return ViewModel?.TargetText ?? string.Empty; } }
    private string FingerprintText { get { _ = _vmRevision.Value; return ViewModel?.FingerprintText ?? string.Empty; } }
    private string UsernameLine { get { _ = _vmRevision.Value; return ViewModel?.UsernameLine ?? string.Empty; } }
    private bool IsStep1 { get { _ = _vmRevision.Value; return ViewModel?.IsStep1 == true; } }
    private bool IsStep2 { get { _ = _vmRevision.Value; return ViewModel?.IsStep2 == true; } }
    private bool HasSharedCredentialNotice { get { _ = _vmRevision.Value; return ViewModel?.HasSharedCredentialNotice == true; } }
    private string SharedCredentialNotice { get { _ = _vmRevision.Value; return ViewModel?.SharedCredentialNotice ?? string.Empty; } }
    private bool HasUnreadableSecretNotice { get { _ = _vmRevision.Value; return ViewModel?.HasUnreadableSecretNotice == true; } }
    private string UnreadableSecretNotice { get { _ = _vmRevision.Value; return ViewModel?.UnreadableSecretNotice ?? string.Empty; } }
    private string Username { get { _ = _vmRevision.Value; return ViewModel?.Username ?? string.Empty; } }
    private bool ShowsMethodSelector { get { _ = _vmRevision.Value; return ViewModel?.ShowsMethodSelector == true; } }
    private int MethodIndex { get { _ = _vmRevision.Value; return ViewModel?.MethodIndex ?? 0; } }
    private bool IsPasswordMethod { get { _ = _vmRevision.Value; return ViewModel?.IsPasswordMethod == true; } }
    private bool IsCertificateMethod { get { _ = _vmRevision.Value; return ViewModel?.IsCertificateMethod == true; } }
    private bool IsTailscaleMethod { get { _ = _vmRevision.Value; return ViewModel?.IsTailscaleMethod == true; } }
    private bool ShowsKeyFields { get { _ = _vmRevision.Value; return ViewModel?.ShowsKeyFields == true; } }
    private string Password { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Password) ?? string.Empty; } }
    private bool ShowPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowPassword == true; } }
    private bool ShowRememberPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowRememberPassword == true; } }
    private bool RememberPassword { get { _ = _vmRevision.Value; return ViewModel?.RememberPassword == true; } }
    private string CertificatePath { get { _ = _vmRevision.Value; return ViewModel?.CertificatePath ?? string.Empty; } }
    private string PrivateKeyPath { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPath ?? string.Empty; } }
    private string PrivateKeyPassphrase { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPassphrase ?? string.Empty; } }
    private bool CanUpdateSharedCredential { get { _ = _vmRevision.Value; return ViewModel?.CanUpdateSharedCredential == true; } }
    private bool UpdateSharedCredential { get { _ = _vmRevision.Value; return ViewModel?.UpdateSharedCredential == true; } }
    private string UpdateSharedCredentialText { get { _ = _vmRevision.Value; return ViewModel?.UpdateSharedCredentialText ?? string.Empty; } }
    private bool IsTemporaryProfile { get { _ = _vmRevision.Value; return ViewModel?.IsTemporaryProfile == true; } }
    private bool SaveAsConnection { get { _ = _vmRevision.Value; return ViewModel?.SaveAsConnection == true; } }

    private static IReadOnlyList<ArcSegmentedOption> MethodOptions =>
    [
        new("password", Loc("Password")),
        new("certificate", Loc("Auth_Certificate")),
        new("key", Loc("Auth_Key")),
        new("tailscale", Loc("Profile_TailscaleAuth"))
    ];

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
            disposables.Add(vm.LoginCommand.Subscribe(result => VelaUiDispatcher.Post(() => Close(result))));
            disposables.Add(vm.CancelCommand.Subscribe(result => VelaUiDispatcher.Post(() => Close(result))));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        FocusActiveInput();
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

    private void FocusActiveInput()
    {
        VelaUiDispatcher.Post(() =>
        {
            if (IsCompleted)
            {
                return;
            }
            if (IsStep1 && _usernameInput is { } user && !user.InputNode.IsNone)
            {
                DialogSession?.Context.Focus.Focus(user.InputNode);
            }
            else if (IsStep2 && IsPasswordMethod && _passwordInput is { } pwd && !pwd.RootNode.IsNone)
            {
                DialogSession?.Context.Focus.Focus(pwd.RootNode);
            }
        });
    }

    private void HandleUsernameChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.Username = value;
        }
    }

    private void HandleMethodIndexChange(int index)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        switch (index)
        {
            case 0: vm.SelectPasswordCommand.Execute().Subscribe(); break;
            case 1: vm.SelectCertificateCommand.Execute().Subscribe(); break;
            case 2: vm.SelectKeyCommand.Execute().Subscribe(); break;
            case 3: vm.SelectTailscaleCommand.Execute().Subscribe(); break;
        }
    }

    private void HandlePasswordChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.Password = SecureStringConvert.FromPlaintext(value);
        }
    }

    private void HandleShowPasswordChange(bool visible)
    {
        if (ViewModel is { } vm && vm.ShowPassword != visible)
        {
            vm.TogglePasswordVisibilityCommand.Execute().Subscribe();
        }
    }

    private void HandleRememberPasswordChange(bool value)
    {
        if (ViewModel is { } vm)
        {
            vm.RememberPassword = value;
        }
    }

    private void HandleCertificatePathChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.CertificatePath = value;
        }
    }

    private void HandlePrivateKeyPathChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.PrivateKeyPath = value;
        }
    }

    private void HandlePassphraseChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.PrivateKeyPassphrase = value;
        }
    }

    private void HandleUpdateSharedCredentialChange(bool value)
    {
        if (ViewModel is { } vm)
        {
            vm.UpdateSharedCredential = value;
        }
    }

    private void HandleSaveAsConnectionChange(bool value)
    {
        if (ViewModel is { } vm)
        {
            vm.SaveAsConnection = value;
        }
    }

    private void HandleBack()
    {
        if (ViewModel is { } vm && ((ICommand)vm.BackCommand).CanExecute(null))
        {
            vm.BackCommand.Execute().Subscribe();
            FocusActiveInput();
        }
    }

    private void HandleNext()
    {
        if (ViewModel is { } vm && ((ICommand)vm.NextCommand).CanExecute(null))
        {
            vm.NextCommand.Execute().Subscribe();
            FocusActiveInput();
        }
    }

    private void HandleLogin()
    {
        if (ViewModel is { } vm && ((ICommand)vm.LoginCommand).CanExecute(null))
        {
            vm.LoginCommand.Execute().Subscribe();
        }
    }

    private void HandleCancel()
    {
        if (ViewModel is { } vm)
        {
            vm.CancelCommand.Execute().Subscribe();
            return;
        }
        Close(null);
    }

    private void HandleStep1Submit(string _) => HandleNext();
    private void HandleStep2Submit(string _) => HandleLogin();

    private void HandleBrowsePrivateKey() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        string? initialDir = DialogFilePicker.GetSshDirectory();
        string? path = await DialogFilePicker.PickOpenFileAsync(Loc("Profile_SelectKeyFile"), initialDir, owner: DialogSession);
        if (!string.IsNullOrEmpty(path))
        {
            vm.PrivateKeyPath = path;
        }
    });

    private void HandleBrowseCertificate() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        string? initialDir = DialogFilePicker.GetSshDirectory();
        string? path = await DialogFilePicker.PickOpenFileAsync(Loc("Profile_SelectCertFile"), initialDir, owner: DialogSession);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        vm.CertificatePath = path;
        if (string.IsNullOrWhiteSpace(vm.PrivateKeyPath) && OpenSshCertificatePaths.InferPrivateKeyPath(path) is { } keyPath)
        {
            vm.PrivateKeyPath = keyPath;
        }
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
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (IsStep1)
            {
                HandleNext();
            }
            else
            {
                HandleLogin();
            }
        }
    }
}
