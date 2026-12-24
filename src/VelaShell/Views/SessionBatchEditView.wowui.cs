using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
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

/// <summary>批量修改连接对话框：统一修改用户名、端口、身份验证与跳板机，结果返回 <see cref="SessionBatchEditOutcome" />。</summary>
public partial class SessionBatchEditView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);

    /// <summary>以模态窗口展示批量修改对话框。</summary>
    public static Task<SessionBatchEditOutcome?> ShowAsync(
        SessionBatchEditViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SessionBatchEditView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 560,
            height: 560,
            minWidth: 480f,
            minHeight: 420f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? Loc("BatchEdit_Title"); } }
    private string SummaryText { get { _ = _vmRevision.Value; return ViewModel?.Summary ?? string.Empty; } }
    private bool ChangeUsername { get { _ = _vmRevision.Value; return ViewModel?.ChangeUsername == true; } }
    private string Username { get { _ = _vmRevision.Value; return ViewModel?.Username ?? string.Empty; } }
    private bool ChangePort { get { _ = _vmRevision.Value; return ViewModel?.ChangePort == true; } }
    private decimal PortValue { get { _ = _vmRevision.Value; return ViewModel?.Port ?? 22m; } }
    private bool ChangeAuth { get { _ = _vmRevision.Value; return ViewModel?.ChangeAuth == true; } }
    private bool IsSharedCredentialAuth { get { _ = _vmRevision.Value; return ViewModel?.IsSharedCredentialAuth == true; } }
    private bool IsPasswordAuth { get { _ = _vmRevision.Value; return ViewModel?.IsPasswordAuth == true; } }
    private bool IsKeyAuth { get { _ = _vmRevision.Value; return ViewModel?.IsKeyAuth == true; } }
    private bool IsAgentAuth { get { _ = _vmRevision.Value; return ViewModel?.IsAgentAuth == true; } }
    private bool IsTailscaleAuth { get { _ = _vmRevision.Value; return ViewModel?.IsTailscaleAuth == true; } }
    private bool HasCredentials { get { _ = _vmRevision.Value; return ViewModel?.HasCredentials == true; } }
    private string PasswordText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Password) ?? string.Empty; } }
    private bool ShowPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowPassword == true; } }
    private string PrivateKeyPath { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPath ?? string.Empty; } }
    private string PrivateKeyPassphrase { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPassphrase ?? string.Empty; } }
    private bool ChangeJumpHost { get { _ = _vmRevision.Value; return ViewModel?.ChangeJumpHost == true; } }
    private string PreviewText { get { _ = _vmRevision.Value; return ViewModel?.PreviewText ?? string.Empty; } }
    private string ValidationError { get { _ = _vmRevision.Value; return ViewModel?.ValidationError ?? string.Empty; } }
    private string ErrorMessage { get { _ = _vmRevision.Value; return ViewModel?.ErrorMessage ?? string.Empty; } }
    private bool IsBusy { get { _ = _vmRevision.Value; return ViewModel?.IsBusy == true; } }
    private bool CanApply { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.ApplyCommand).CanExecute(null); } }

    private int AuthKindIndex
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.AuthKind switch
            {
                SessionBatchAuthKind.SharedCredential => 0,
                SessionBatchAuthKind.Password => 1,
                SessionBatchAuthKind.PrivateKey => 2,
                SessionBatchAuthKind.Agent => 3,
                SessionBatchAuthKind.Tailscale => 4,
                _ => 0
            };
        }
    }

    private static IReadOnlyList<ArcSegmentedOption> AuthKindOptions =>
    [
        new("shared", Loc("BatchEdit_AuthShared")),
        new("password", Loc("Profile_PasswordAuth")),
        new("key", Loc("Profile_KeyAuth")),
        new("agent", Loc("Profile_AgentAuth")),
        new("tailscale", Loc("Profile_TailscaleAuth"))
    ];

    private IReadOnlyList<ArcSelectOption<string>> CredentialSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ArcSelectOption<string>[vm.CredentialOptions.Count];
            for (int i = 0; i < vm.CredentialOptions.Count; i++)
            {
                SessionBatchCredentialOption opt = vm.CredentialOptions[i];
                list[i] = new ArcSelectOption<string>(opt.Credential.Id.ToString("D"), opt.ToString());
            }
            return list;
        }
    }

    private string? SelectedCredentialValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.SelectedCredential?.Credential.Id.ToString("D");
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> JumpHostSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ArcSelectOption<string>[vm.JumpHostOptions.Count];
            for (int i = 0; i < vm.JumpHostOptions.Count; i++)
            {
                SessionBatchJumpOption opt = vm.JumpHostOptions[i];
                list[i] = new ArcSelectOption<string>(opt.Id?.ToString("D") ?? string.Empty, opt.Name);
            }
            return list;
        }
    }

    private string? SelectedJumpHostValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.SelectedJumpHost?.Id?.ToString("D") ?? string.Empty;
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
            disposables.Add(vm.ApplyCommand.Subscribe(outcome => VelaUiDispatcher.Post(() => Close(outcome))));
            disposables.Add(vm.CancelCommand.Subscribe(_ => VelaUiDispatcher.Post(() =>
            {
                if (!vm.IsBusy)
                {
                    Close(null);
                }
            })));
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

    private void HandleChangeUsername(bool value) { if (ViewModel is { } vm) vm.ChangeUsername = value; }
    private void HandleUsernameChange(string value) { if (ViewModel is { } vm) vm.Username = value; }
    private void HandleChangePort(bool value) { if (ViewModel is { } vm) vm.ChangePort = value; }
    private void HandlePortChange(decimal value) { if (ViewModel is { } vm) vm.Port = value; }
    private void HandleChangeAuth(bool value) { if (ViewModel is { } vm) vm.ChangeAuth = value; }
    private void HandlePasswordChange(string value) { if (ViewModel is { } vm) vm.Password = SecureStringConvert.FromPlaintext(value); }
    private void HandleShowPasswordChange(bool value) { if (ViewModel is { } vm) vm.ShowPassword = value; }
    private void HandlePrivateKeyPathChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPath = value; }
    private void HandlePassphraseChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPassphrase = value; }
    private void HandleChangeJumpHost(bool value) { if (ViewModel is { } vm) vm.ChangeJumpHost = value; }

    private void HandleAuthKindIndexChange(int index)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        SessionBatchAuthKind kind = index switch
        {
            1 => SessionBatchAuthKind.Password,
            2 => SessionBatchAuthKind.PrivateKey,
            3 => SessionBatchAuthKind.Agent,
            4 => SessionBatchAuthKind.Tailscale,
            _ => SessionBatchAuthKind.SharedCredential
        };
        vm.SelectAuthKindCommand.Execute(kind).Subscribe();
    }

    private void HandleCredentialChange(string? id)
    {
        if (ViewModel is { } vm)
        {
            vm.SelectedCredential = vm.CredentialOptions.FirstOrDefault(o => string.Equals(o.Credential.Id.ToString("D"), id, StringComparison.Ordinal));
        }
    }

    private void HandleJumpHostChange(string? id)
    {
        if (ViewModel is { } vm)
        {
            vm.SelectedJumpHost = vm.JumpHostOptions.FirstOrDefault(o => string.Equals(o.Id?.ToString("D") ?? string.Empty, id ?? string.Empty, StringComparison.Ordinal));
        }
    }

    private void HandleBrowseKeyFile() => FireAndForget.Run(async () =>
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

    private void HandleApply()
    {
        if (ViewModel is { } vm && ((ICommand)vm.ApplyCommand).CanExecute(null))
        {
            vm.ApplyCommand.Execute().Subscribe();
        }
    }

    private void HandleCancel()
    {
        if (ViewModel is { IsBusy: true })
        {
            return;
        }
        Close(null);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
        }
    }
}
