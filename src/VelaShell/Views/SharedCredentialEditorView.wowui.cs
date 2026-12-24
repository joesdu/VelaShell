using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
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

/// <summary>共享凭据的新建 / 编辑对话框，结果返回 <see cref="SharedCredentialEditResult" />，取消返回 null。</summary>
public partial class SharedCredentialEditorView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<IDisposable> _userSubs = [];

    /// <summary>以模态窗口展示共享凭据编辑框。</summary>
    public static Task<SharedCredentialEditResult?> ShowAsync(
        SharedCredentialEditorViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SharedCredentialEditorView { ViewModel = viewModel };
        int height = viewModel.ShowUsers ? 660 : 470;
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 580,
            height: height,
            minWidth: 480f,
            minHeight: 380f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? string.Empty; } }
    private bool HasCopySources { get { _ = _vmRevision.Value; return ViewModel?.HasCopySources == true; } }
    private string Name { get { _ = _vmRevision.Value; return ViewModel?.Name ?? string.Empty; } }
    private string NameError { get { _ = _vmRevision.Value; return ViewModel?.NameError ?? string.Empty; } }
    private string Username { get { _ = _vmRevision.Value; return ViewModel?.Username ?? string.Empty; } }
    private bool IsPasswordAuth { get { _ = _vmRevision.Value; return ViewModel?.IsPasswordAuth == true; } }
    private bool IsCertAuth { get { _ = _vmRevision.Value; return ViewModel?.IsCertAuth == true; } }
    private bool IsAgentAuth { get { _ = _vmRevision.Value; return ViewModel?.IsAgentAuth == true; } }
    private bool ShowsPrivateKeyFields { get { _ = _vmRevision.Value; return ViewModel?.ShowsPrivateKeyFields == true; } }
    private string PasswordText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Password) ?? string.Empty; } }
    private bool ShowPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowPassword == true; } }
    private string CertificatePath { get { _ = _vmRevision.Value; return ViewModel?.CertificatePath ?? string.Empty; } }
    private string PrivateKeyPath { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPath ?? string.Empty; } }
    private string PrivateKeyPassphrase { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPassphrase ?? string.Empty; } }
    private string SecretError { get { _ = _vmRevision.Value; return ViewModel?.SecretError ?? string.Empty; } }
    private string Notes { get { _ = _vmRevision.Value; return ViewModel?.Notes ?? string.Empty; } }
    private bool ShowUsers { get { _ = _vmRevision.Value; return ViewModel?.ShowUsers == true; } }
    private string FilterText { get { _ = _vmRevision.Value; return ViewModel?.FilterText ?? string.Empty; } }
    private string UsersSummary { get { _ = _vmRevision.Value; return ViewModel?.UsersSummary ?? string.Empty; } }
    private string MatchStatus { get { _ = _vmRevision.Value; return ViewModel?.MatchStatus ?? string.Empty; } }
    private bool CanSave { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.SaveCommand).CanExecute(null); } }

    private int AuthMethodIndex
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.AuthMethod switch
            {
                AuthMethod.PrivateKey => 1,
                AuthMethod.Certificate => 2,
                AuthMethod.Agent => 3,
                _ => 0
            };
        }
    }

    private static IReadOnlyList<ArcSegmentedOption> AuthMethodOptions =>
    [
        new("password", Loc("Profile_PasswordAuth")),
        new("key", Loc("Profile_KeyAuth")),
        new("cert", Loc("Profile_CertAuth")),
        new("agent", Loc("Profile_AgentAuth"))
    ];

    private IReadOnlyList<ArcSelectOption<string>> CopySourceOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ArcSelectOption<string>[vm.CopySources.Count];
            for (int i = 0; i < vm.CopySources.Count; i++)
            {
                SharedCredentialCopySource src = vm.CopySources[i];
                list[i] = new ArcSelectOption<string>(src.Profile.Id.ToString("D"), src.ToString());
            }
            return list;
        }
    }

    private string? SelectedCopySourceValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.SelectedCopySource?.Profile.Id.ToString("D");
        }
    }

    private IReadOnlyList<UserRowView> VisibleUsers
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            List<UserRowView> list = [];
            for (int i = 0; i < vm.Users.Count; i++)
            {
                SharedCredentialUserItem u = vm.Users[i];
                if (u.IsVisible)
                {
                    list.Add(new UserRowView(u.Profile.Id, u.Name, u.Detail, u.IsChecked, u.IsCompatible));
                }
            }
            return list;
        }
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Users, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.CopySources, _vmRevision));
            AttachUserListeners(vm);
            vm.Users.CollectionChanged += (_, _) => AttachUserListeners(vm);
            disposables.Add(new ActionDisposable(ClearUserListeners));
            disposables.Add(vm.SaveCommand.Subscribe(result => VelaUiDispatcher.Post(() => Close(result))));
            disposables.Add(vm.CancelCommand.Subscribe(_ => VelaUiDispatcher.Post(() => Close(null))));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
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

    private void AttachUserListeners(SharedCredentialEditorViewModel vm)
    {
        ClearUserListeners();
        foreach (SharedCredentialUserItem user in vm.Users)
        {
            _userSubs.Add(DialogReactiveHelper.Observe(user, _vmRevision));
        }
    }

    private void ClearUserListeners()
    {
        foreach (IDisposable sub in _userSubs)
        {
            sub.Dispose();
        }
        _userSubs.Clear();
    }

    private void HandleCopySourceChange(string? id)
    {
        if (ViewModel is { } vm)
        {
            vm.SelectedCopySource = vm.CopySources.FirstOrDefault(s => string.Equals(s.Profile.Id.ToString("D"), id, StringComparison.Ordinal));
        }
    }

    private void HandleNameChange(string value) { if (ViewModel is { } vm) vm.Name = value; }
    private void HandleUsernameChange(string value) { if (ViewModel is { } vm) vm.Username = value; }
    private void HandlePasswordChange(string value) { if (ViewModel is { } vm) vm.Password = SecureStringConvert.FromPlaintext(value); }
    private void HandleShowPasswordChange(bool visible)
    {
        if (ViewModel is { } vm && vm.ShowPassword != visible)
        {
            vm.TogglePasswordVisibilityCommand.Execute().Subscribe();
        }
    }
    private void HandleCertificatePathChange(string value) { if (ViewModel is { } vm) vm.CertificatePath = value; }
    private void HandlePrivateKeyPathChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPath = value; }
    private void HandlePassphraseChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPassphrase = value; }
    private void HandleNotesChange(string value) { if (ViewModel is { } vm) vm.Notes = value; }
    private void HandleFilterChange(string value) { if (ViewModel is { } vm) vm.FilterText = value; }

    private void HandleAuthMethodIndexChange(int index)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        AuthMethod method = index switch
        {
            1 => AuthMethod.PrivateKey,
            2 => AuthMethod.Certificate,
            3 => AuthMethod.Agent,
            _ => AuthMethod.Password
        };
        vm.SelectAuthMethodCommand.Execute(method).Subscribe();
    }

    private void HandleCheckMatching()
    {
        if (ViewModel is { } vm && ((ICommand)vm.CheckMatchingCommand).CanExecute(null))
        {
            vm.CheckMatchingCommand.Execute().Subscribe();
        }
    }

    private void HandleUserToggle(Guid profileId, bool isChecked)
    {
        if (ViewModel is { } vm && vm.Users.FirstOrDefault(u => u.Profile.Id == profileId) is { } user)
        {
            user.IsChecked = isChecked;
        }
    }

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

    private void HandleSave()
    {
        if (ViewModel is { } vm && ((ICommand)vm.SaveCommand).CanExecute(null))
        {
            vm.SaveCommand.Execute().Subscribe();
        }
    }

    private void HandleCancel() => Close(null);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
        }
    }

    private readonly record struct UserRowView(Guid ProfileId, string Name, string Detail, bool IsChecked, bool IsCompatible);
}
