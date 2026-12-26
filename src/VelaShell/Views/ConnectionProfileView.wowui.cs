using System.Globalization;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI.Primitives;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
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

/// <summary>连接配置编辑对话框，用于新建或编辑连接档案并支持测试连接、保存与立即连接。</summary>
public partial class ConnectionProfileView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<IDisposable> _nestedSubs = [];

    /// <summary>以模态窗口展示连接配置对话框，返回已保存或待连接的 <see cref="SessionProfile" />；取消返回 null。</summary>
    public static Task<SessionProfile?> ShowAsync(
        ConnectionProfileViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new ConnectionProfileView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["Profile_Title"],
            width: 952,
            height: 720,
            minWidth: 720f,
            minHeight: 500f,
            owner: owner);
    }

    // Protocol rail
    private bool IsSshSelected { get { _ = _vmRevision.Value; return ViewModel?.IsSshSelected == true; } }
    private bool IsSftpSelected { get { _ = _vmRevision.Value; return ViewModel?.IsSftpSelected == true; } }
    private bool IsFtpSelected { get { _ = _vmRevision.Value; return ViewModel?.IsFtpSelected == true; } }
    private bool IsPluginSelected { get { _ = _vmRevision.Value; return ViewModel?.IsPluginSelected == true; } }
    private bool HasPluginProtocols { get { _ = _vmRevision.Value; return ViewModel?.HasPluginProtocols == true; } }
    private string PluginProtocolCountText { get { _ = _vmRevision.Value; return (ViewModel?.PluginProtocols.Count ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool CanOpenPluginManager { get { _ = _vmRevision.Value; return ViewModel?.CanOpenPluginManager == true; } }

    // Type picker & section tabs
    private bool IsPickingType { get { _ = _vmRevision.Value; return ViewModel?.IsPickingType == true; } }
    private bool ShowTypeHeader { get { _ = _vmRevision.Value; return ViewModel?.ShowTypeHeader == true; } }
    private string CurrentTypeLabel { get { _ = _vmRevision.Value; return ViewModel?.CurrentTypeLabel ?? string.Empty; } }
    private bool ShowChangeTypeLink { get { _ = _vmRevision.Value; return ViewModel?.ShowChangeTypeLink == true; } }
    private bool IsGeneralSection { get { _ = _vmRevision.Value; return ViewModel?.IsGeneralSection == true; } }
    private bool IsTerminalSection { get { _ = _vmRevision.Value; return ViewModel?.IsTerminalSection == true; } }
    private bool IsSshOptionsSection { get { _ = _vmRevision.Value; return ViewModel?.IsSshOptionsSection == true; } }
    private bool IsForwardingSection { get { _ = _vmRevision.Value; return ViewModel?.IsForwardingSection == true; } }
    private bool IsAdvancedSection { get { _ = _vmRevision.Value; return ViewModel?.IsAdvancedSection == true; } }
    private bool IsPluginPageSection { get { _ = _vmRevision.Value; return ViewModel?.IsPluginPageSection == true; } }
    private bool ShowTerminalSection { get { _ = _vmRevision.Value; return ViewModel?.ShowTerminalSection == true; } }
    private bool ShowSshOptionsSection { get { _ = _vmRevision.Value; return ViewModel?.ShowSshOptionsSection == true; } }
    private bool ShowForwardingSection { get { _ = _vmRevision.Value; return ViewModel?.ShowForwardingSection == true; } }
    private bool ShowPluginPageTabs { get { _ = _vmRevision.Value; return ViewModel?.ShowPluginPageTabs == true; } }
    private bool ShowAdvancedSection { get { _ = _vmRevision.Value; return ViewModel?.ShowAdvancedSection == true; } }
    private bool IsTerminalSectionModified { get { _ = _vmRevision.Value; return ViewModel?.IsTerminalSectionModified == true; } }
    private bool IsSshOptionsSectionModified { get { _ = _vmRevision.Value; return ViewModel?.IsSshOptionsSectionModified == true; } }
    private bool IsForwardingSectionModified { get { _ = _vmRevision.Value; return ViewModel?.IsForwardingSectionModified == true; } }
    private bool IsAdvancedSectionModified { get { _ = _vmRevision.Value; return ViewModel?.IsAdvancedSectionModified == true; } }
    private bool HasAdvancedBadge { get { _ = _vmRevision.Value; return ViewModel?.HasAdvancedBadge == true; } }
    private string AdvancedBadge { get { _ = _vmRevision.Value; return ViewModel?.AdvancedBadge ?? string.Empty; } }

    // General: Target
    private string HostLabel { get { _ = _vmRevision.Value; return ViewModel?.HostLabel ?? Loc("Profile_HostIp"); } }
    private string Host { get { _ = _vmRevision.Value; return ViewModel?.Host ?? string.Empty; } }
    private string HostPlaceholder { get { _ = _vmRevision.Value; return ViewModel?.HostPlaceholder ?? string.Empty; } }
    private bool HostIsText { get { _ = _vmRevision.Value; return ViewModel?.HostIsText != false; } }
    private bool HostIsChoice { get { _ = _vmRevision.Value; return ViewModel?.HostIsChoice == true; } }
    private bool HostIsEditableChoice { get { _ = _vmRevision.Value; return ViewModel?.HostIsEditableChoice == true; } }
    private bool HostIsDynamicChoice { get { _ = _vmRevision.Value; return ViewModel?.HostIsDynamicChoice == true; } }
    private string HostError { get { _ = _vmRevision.Value; return ViewModel?.HostError ?? string.Empty; } }
    private bool ShowPortField { get { _ = _vmRevision.Value; return ViewModel?.ShowPortField != false; } }
    private decimal PortDecimal { get { _ = _vmRevision.Value; return ViewModel?.Port ?? 22; } }
    private string PortError { get { _ = _vmRevision.Value; return ViewModel?.PortError ?? string.Empty; } }
    private bool ShowJumpHostField { get { _ = _vmRevision.Value; return ViewModel?.ShowJumpHostField == true; } }

    // General: Auth
    private bool ShowCredentialFields { get { _ = _vmRevision.Value; return ViewModel?.ShowCredentialFields == true; } }
    private bool ShowCredentialSourceSelector { get { _ = _vmRevision.Value; return ViewModel?.ShowCredentialSourceSelector == true; } }
    private string SharedCredentialSummary { get { _ = _vmRevision.Value; return ViewModel?.SharedCredentialSummary ?? string.Empty; } }
    private string CredentialSourceError { get { _ = _vmRevision.Value; return ViewModel?.CredentialSourceError ?? string.Empty; } }
    private string UsernameLabel { get { _ = _vmRevision.Value; return ViewModel?.UsernameLabel ?? Loc("Username"); } }
    private string Username { get { _ = _vmRevision.Value; return ViewModel?.Username ?? string.Empty; } }
    private string UsernamePlaceholder { get { _ = _vmRevision.Value; return ViewModel?.UsernamePlaceholder ?? string.Empty; } }
    private string UsernameError { get { _ = _vmRevision.Value; return ViewModel?.UsernameError ?? string.Empty; } }
    private string FtpEncryptionIndexText { get { _ = _vmRevision.Value; return (ViewModel?.FtpEncryptionIndex ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool ShowAuthMethodSelector { get { _ = _vmRevision.Value; return ViewModel?.ShowAuthMethodSelector == true; } }
    private bool FtpAnonymous { get { _ = _vmRevision.Value; return ViewModel?.FtpAnonymous == true; } }
    private bool FtpPassive { get { _ = _vmRevision.Value; return ViewModel?.FtpPassive == true; } }
    private bool ShowFtpPlaintextWarning { get { _ = _vmRevision.Value; return ViewModel?.ShowFtpPlaintextWarning == true; } }
    private bool ShowInlinePassword { get { _ = _vmRevision.Value; return ViewModel?.ShowInlinePassword == true; } }
    private string PasswordLabel { get { _ = _vmRevision.Value; return ViewModel?.PasswordLabel ?? Loc("Password"); } }
    private string PasswordText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Password) ?? string.Empty; } }
    private bool ShowPassword { get { _ = _vmRevision.Value; return ViewModel?.ShowPassword == true; } }
    private bool ShowInlineKeyFields { get { _ = _vmRevision.Value; return ViewModel?.ShowInlineKeyFields == true; } }
    private bool RequiresSshAuth { get { _ = _vmRevision.Value; return ViewModel?.RequiresSshAuth == true; } }
    private bool IsCertAuth { get { _ = _vmRevision.Value; return ViewModel?.IsCertAuth == true; } }
    private string CertificatePath { get { _ = _vmRevision.Value; return ViewModel?.CertificatePath ?? string.Empty; } }
    private string CertificatePathError { get { _ = _vmRevision.Value; return ViewModel?.CertificatePathError ?? string.Empty; } }
    private string PrivateKeyPath { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPath ?? string.Empty; } }
    private string PrivateKeyPathError { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPathError ?? string.Empty; } }
    private string PrivateKeyPassphrase { get { _ = _vmRevision.Value; return ViewModel?.PrivateKeyPassphrase ?? string.Empty; } }
    private bool ShowAgentHint { get { _ = _vmRevision.Value; return ViewModel?.ShowAgentHint == true; } }
    private bool ShowTailscaleHint { get { _ = _vmRevision.Value; return ViewModel?.ShowTailscaleHint == true; } }
    private bool ShowKerberosFields { get { _ = _vmRevision.Value; return ViewModel?.ShowKerberosFields == true; } }
    private string KerberosServiceHost { get { _ = _vmRevision.Value; return ViewModel?.KerberosServiceHost ?? string.Empty; } }
    private bool KerberosDelegation { get { _ = _vmRevision.Value; return ViewModel?.KerberosDelegation == true; } }
    private bool ShowKeyStoreFields { get { _ = _vmRevision.Value; return ViewModel?.ShowKeyStoreFields == true; } }
    private bool KeyStoreUnsupportedHere { get { _ = _vmRevision.Value; return ViewModel?.KeyStoreUnsupportedHere == true; } }
    private bool HasNoSystemKeys { get { _ = _vmRevision.Value; return ViewModel?.HasNoSystemKeys == true; } }
    private string SelectedSystemKeyDetail { get { _ = _vmRevision.Value; return ViewModel?.SelectedSystemKey?.Detail ?? string.Empty; } }
    private bool SelectedSystemKeyMissing { get { _ = _vmRevision.Value; return ViewModel?.SelectedSystemKey?.IsMissing == true; } }
    private bool RememberPassword { get { _ = _vmRevision.Value; return ViewModel?.RememberPassword == true; } }

    // General: Plugin & Organize
    private bool ShowPluginGeneralFields { get { _ = _vmRevision.Value; return ViewModel?.ShowPluginGeneralFields == true; } }
    private string PluginSectionTitle { get { _ = _vmRevision.Value; return ViewModel?.PluginSectionTitle ?? string.Empty; } }
    private bool IsPluginLoading { get { _ = _vmRevision.Value; return ViewModel?.IsPluginLoading == true; } }
    private string Name { get { _ = _vmRevision.Value; return ViewModel?.Name ?? string.Empty; } }
    private string GroupText { get { _ = _vmRevision.Value; return ViewModel?.GroupText ?? string.Empty; } }
    private string TagsText { get { _ = _vmRevision.Value; return ViewModel?.TagsText ?? string.Empty; } }
    private string? TabIcon { get { _ = _vmRevision.Value; return ViewModel?.TabIcon; } }
    private string? TabIconDefaultKey { get { _ = _vmRevision.Value; return ViewModel?.TabIconDefaultKey; } }
    private string Notes { get { _ = _vmRevision.Value; return ViewModel?.Notes ?? string.Empty; } }

    // Terminal
    private string PostAuthCommand { get { _ = _vmRevision.Value; return ViewModel?.PostAuthCommand ?? string.Empty; } }
    private decimal PostAuthCommandDelayDecimal { get { _ = _vmRevision.Value; return ViewModel?.PostAuthCommandDelaySeconds ?? 0; } }
    private decimal MaxPostAuthCommandDelayDecimal { get { _ = _vmRevision.Value; return ViewModel?.MaxPostAuthCommandDelaySeconds ?? 30; } }
    private string OverrideEncoding { get { _ = _vmRevision.Value; return ViewModel?.OverrideEncoding ?? string.Empty; } }
    private string OverrideTerminalType { get { _ = _vmRevision.Value; return ViewModel?.OverrideTerminalType ?? string.Empty; } }
    private string? OverrideTabColor { get { _ = _vmRevision.Value; return ViewModel?.OverrideTabColor; } }
    private string OverrideStartupDirectory { get { _ = _vmRevision.Value; return ViewModel?.OverrideStartupDirectory ?? string.Empty; } }
    private decimal OverrideKeepAliveDecimal { get { _ = _vmRevision.Value; return ViewModel?.OverrideKeepAliveSeconds ?? -1; } }
    private decimal FollowGlobalKeepAliveDecimal { get { _ = _vmRevision.Value; return ViewModel?.FollowGlobalKeepAlive ?? -1; } }
    private decimal MaxKeepAliveDecimal { get { _ = _vmRevision.Value; return ViewModel?.MaxKeepAliveSeconds ?? 3600; } }
    internal ArcNumberField? AntiIdleField { get; private set; }
    private decimal AntiIdleDecimal { get { _ = _vmRevision.Value; return ViewModel?.AntiIdleSeconds ?? FollowGlobalAntiIdleDecimal; } }
    private decimal FollowGlobalAntiIdleDecimal { get { _ = _vmRevision.Value; return ViewModel?.FollowGlobalAntiIdle ?? -1; } }
    private decimal MaxAntiIdleDecimal { get { _ = _vmRevision.Value; return ViewModel?.MaxAntiIdleSeconds ?? TerminalOverrides.MaxAntiIdleSeconds; } }

    // SSH Options
    private bool SupportsPostAuthCommand { get { _ = _vmRevision.Value; return ViewModel?.SupportsPostAuthCommand == true; } }
    private string TerminalCompressionIndexText { get { _ = _vmRevision.Value; return (ViewModel?.TerminalCompressionIndex ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool IsBidirectionalCompression { get { _ = _vmRevision.Value; return ViewModel?.IsBidirectionalCompression == true; } }
    private bool TerminalCompressionConfirmed { get { _ = _vmRevision.Value; return ViewModel?.TerminalCompressionConfirmed == true; } }
    private bool SshObscureKeystrokeTiming { get { _ = _vmRevision.Value; return ViewModel?.SshObscureKeystrokeTiming == true; } }
    private string SshZModemEnabledIndexText { get { _ = _vmRevision.Value; return (ViewModel?.SshZModemEnabledIndex ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool ShowSshZModemEscapeOption { get { _ = _vmRevision.Value; return ViewModel?.ShowSshZModemEscapeOption == true; } }
    private string SshZModemEscapeIndexText { get { _ = _vmRevision.Value; return (ViewModel?.SshZModemEscapeAllControlIndex ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool SshLegacyAlgorithms { get { _ = _vmRevision.Value; return ViewModel?.SshLegacyAlgorithms == true; } }
    private bool SshCustomAlgorithms { get { _ = _vmRevision.Value; return ViewModel?.SshCustomAlgorithms == true; } }
    private string SshKexAlgorithms { get { _ = _vmRevision.Value; return ViewModel?.SshKexAlgorithms ?? string.Empty; } }
    private string SshKexAlgorithmsTip { get { _ = _vmRevision.Value; return ViewModel?.SshKexAlgorithmsTip ?? string.Empty; } }
    private string SshHostKeyAlgorithms { get { _ = _vmRevision.Value; return ViewModel?.SshHostKeyAlgorithms ?? string.Empty; } }
    private string SshHostKeyAlgorithmsTip { get { _ = _vmRevision.Value; return ViewModel?.SshHostKeyAlgorithmsTip ?? string.Empty; } }
    private string SshCiphers { get { _ = _vmRevision.Value; return ViewModel?.SshCiphers ?? string.Empty; } }
    private string SshCiphersTip { get { _ = _vmRevision.Value; return ViewModel?.SshCiphersTip ?? string.Empty; } }
    private string SshMacs { get { _ = _vmRevision.Value; return ViewModel?.SshMacs ?? string.Empty; } }
    private string SshMacsTip { get { _ = _vmRevision.Value; return ViewModel?.SshMacsTip ?? string.Empty; } }
    private string SshAlgorithmsError { get { _ = _vmRevision.Value; return ViewModel?.SshAlgorithmsError ?? string.Empty; } }
    private string SshAgentEndpoint { get { _ = _vmRevision.Value; return ViewModel?.SshAgentEndpoint ?? string.Empty; } }
    private static string SshAgentEndpointPlaceholder => ConnectionProfileViewModel.SshAgentEndpointPlaceholder;
    private string SshAgentEndpointError { get { _ = _vmRevision.Value; return ViewModel?.SshAgentEndpointError ?? string.Empty; } }
    private bool SshTlsTunnel { get { _ = _vmRevision.Value; return ViewModel?.SshTlsTunnel == true; } }
    private string SshTlsServerName { get { _ = _vmRevision.Value; return ViewModel?.SshTlsServerName ?? string.Empty; } }
    private string SshTlsCertificateFingerprint { get { _ = _vmRevision.Value; return ViewModel?.SshTlsCertificateFingerprint ?? string.Empty; } }
    private string SshTlsFingerprintError { get { _ = _vmRevision.Value; return ViewModel?.SshTlsFingerprintError ?? string.Empty; } }

    // Forwarding
    private bool SshAgentForwarding { get { _ = _vmRevision.Value; return ViewModel?.SshAgentForwarding == true; } }
    private bool SshAgentForwardRestrict { get { _ = _vmRevision.Value; return ViewModel?.SshAgentForwardRestrict == true; } }
    private bool HasNoAgentForwardKeyChoices { get { _ = _vmRevision.Value; return ViewModel?.HasNoAgentForwardKeyChoices == true; } }
    private bool SshAgentForwardConfirm { get { _ = _vmRevision.Value; return ViewModel?.SshAgentForwardConfirm == true; } }
    private bool SshX11Forwarding { get { _ = _vmRevision.Value; return ViewModel?.SshX11Forwarding == true; } }
    private string SshX11Display { get { _ = _vmRevision.Value; return ViewModel?.SshX11Display ?? string.Empty; } }
    private static string SshX11DisplayPlaceholder => ConnectionProfileViewModel.SshX11DisplayPlaceholder;
    private bool SshX11Trusted { get { _ = _vmRevision.Value; return ViewModel?.SshX11Trusted == true; } }

    // Advanced FTP
    private string FtpInitialRemotePath { get { _ = _vmRevision.Value; return ViewModel?.FtpInitialRemotePath ?? string.Empty; } }

    // Feedback & Footer
    private bool HasFeedback { get { _ = _vmRevision.Value; return ViewModel?.HasFeedback == true; } }
    private bool HasError { get { _ = _vmRevision.Value; return ViewModel?.HasError == true; } }
    private string ErrorMessage { get { _ = _vmRevision.Value; return ViewModel?.ErrorMessage ?? string.Empty; } }
    private bool ErrorCopied { get { _ = _vmRevision.Value; return ViewModel?.ErrorCopied == true; } }
    private bool HasAlgorithmRemedy { get { _ = _vmRevision.Value; return ViewModel?.HasAlgorithmRemedy == true; } }
    private string AlgorithmRemedyTip { get { _ = _vmRevision.Value; return ViewModel?.AlgorithmRemedyTip ?? string.Empty; } }
    private bool ShowTestSuccess { get { _ = _vmRevision.Value; return ViewModel?.ShowTestSuccess == true; } }
    private string EndpointPreview { get { _ = _vmRevision.Value; return ViewModel?.EndpointPreview ?? string.Empty; } }
    private bool ShowEndpointPreview => !IsPickingType && !string.IsNullOrEmpty(EndpointPreview);
    private string EndpointPreviewIconKey => IsSshSelected ? "Icon.square-terminal" : (IsSftpSelected || IsFtpSelected) ? "Icon.hard-drive" : "Icon.plug";
    private bool ShowBackButton { get { _ = _vmRevision.Value; return ViewModel?.ShowBackButton == true; } }
    private bool CanNext { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.NextCommand).CanExecute(null); } }
    private bool CanTest { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.TestConnectionCommand).CanExecute(null); } }
    private bool CanSave { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.SaveCommand).CanExecute(null); } }
    private bool CanConnect { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.ConnectCommand).CanExecute(null); } }

    private string SelectedAuthMethodValue { get { _ = _vmRevision.Value; return (ViewModel?.AuthMethod ?? AuthMethod.Password).ToString(); } }

    private IReadOnlyList<ArcSegmentedOption> AuthMethodOptions
    {
        get
        {
            _ = _vmRevision.Value;
            List<ArcSegmentedOption> opts =
            [
                new(nameof(AuthMethod.Password), Loc("Profile_PasswordAuth")),
                new(nameof(AuthMethod.PrivateKey), Loc("Profile_KeyAuth")),
                new(nameof(AuthMethod.Certificate), Loc("Profile_CertAuth")),
                new(nameof(AuthMethod.Agent), Loc("Profile_AgentAuth")),
                new(nameof(AuthMethod.Tailscale), Loc("Profile_TailscaleAuth"))
            ];
            if (ViewModel?.ShowKeyStoreAuthOption == true)
            {
                opts.Add(new(nameof(AuthMethod.KeyStore), Loc("Profile_KeyStoreAuth")));
            }
            opts.Add(new(nameof(AuthMethod.Kerberos), Loc("Profile_KerberosAuth")));
            return opts;
        }
    }

    private static IReadOnlyList<ArcSelectOption<string>> FtpEncryptionOptions =>
    [
        new("0", Loc("Ftp_EncryptionAuto")),
        new("1", Loc("Ftp_EncryptionExplicit")),
        new("2", Loc("Ftp_EncryptionImplicit")),
        new("3", Loc("Ftp_EncryptionNone"))
    ];

    private static IReadOnlyList<ArcSelectOption<string>> CompressionOptions =>
    [
        new("0", Loc("Profile_TerminalCompressionOff")),
        new("1", Loc("Profile_TerminalCompressionInput")),
        new("2", Loc("Profile_TerminalCompressionBoth"))
    ];

    private static IReadOnlyList<ArcSelectOption<string>> TriStateOverrideOptions =>
    [
        new("0", Loc("Profile_FollowGlobal")),
        new("1", Loc("Profile_OverrideEnable")),
        new("2", Loc("Profile_OverrideDisable"))
    ];

    private IReadOnlyList<ArcSelectOption<string>> HostSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.HostChoices.Select(c => new ArcSelectOption<string>(c.Value, c.Label))];
        }
    }

    private string? SelectedHostChoiceValue { get { _ = _vmRevision.Value; return ViewModel?.SelectedHostChoice?.Value; } }

    private IReadOnlyList<ArcComboboxOption> HostComboboxOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.HostChoices.Select(c => new ArcComboboxOption(c.Value, c.Label))];
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> JumpHostSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.JumpHostOptions.Select(o => new ArcSelectOption<string>(o.Id?.ToString("D") ?? string.Empty, o.DisplayName))];
        }
    }

    private string? SelectedJumpHostValue { get { _ = _vmRevision.Value; return ViewModel?.SelectedJumpHost?.Id?.ToString("D") ?? string.Empty; } }

    private IReadOnlyList<ArcSelectOption<string>> CredentialSourceSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.CredentialSources.Select((o, idx) => new ArcSelectOption<string>(idx.ToString(CultureInfo.InvariantCulture), o.Display))];
        }
    }

    private string? SelectedCredentialSourceValue
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return null;
            int idx = vm.CredentialSources.IndexOf(vm.SelectedCredentialSource);
            return idx >= 0 ? idx.ToString(CultureInfo.InvariantCulture) : "0";
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> SystemKeySelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.SystemKeyChoices.Select((k, idx) => new ArcSelectOption<string>(idx.ToString(CultureInfo.InvariantCulture), k.Title, k.Detail))];
        }
    }

    private string? SelectedSystemKeyValue
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { SelectedSystemKey: { } sel } vm) return null;
            int idx = vm.SystemKeyChoices.IndexOf(sel);
            return idx >= 0 ? idx.ToString(CultureInfo.InvariantCulture) : null;
        }
    }

    private IReadOnlyList<ArcComboboxOption> GroupComboboxOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.Groups.Select(g => new ArcComboboxOption(g.DisplayName, g.DisplayName))];
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> EncodingSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.EncodingOptions.Select(e => new ArcSelectOption<string>(e, e))];
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> TerminalTypeSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.TerminalTypeOptions.Select(t => new ArcSelectOption<string>(t, t))];
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> FtpTimeZoneSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.FtpTimeZoneOptions.Select(tz => new ArcSelectOption<string>(tz.Minutes?.ToString(CultureInfo.InvariantCulture) ?? "local", tz.Label))];
        }
    }

    private string? SelectedFtpTimeZoneValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.SelectedFtpTimeZone.Minutes?.ToString(CultureInfo.InvariantCulture) ?? "local";
        }
    }

    private IReadOnlyList<PluginProtocolItem> PluginProtocolItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.PluginProtocols.Select(p => new PluginProtocolItem(p.Id, p.DisplayName, p.IsSelected))];
        }
    }

    private IReadOnlyList<TypeCardItem> TypeCardItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.TypeCards.Select(c => new TypeCardItem(c.Value, c.Label, c.Icon?.PathData ?? string.Empty, c.IsSelected))];
        }
    }

    private IReadOnlyList<PluginPageItem> PluginPageTabItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            return [.. vm.PluginPages.Where(p => p.HasVisibleFields).Select(p => new PluginPageItem(p.Key, p.Label, p.IsSelected))];
        }
    }

    private IReadOnlyList<AgentForwardKeyItem> AgentForwardKeys
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            var list = new AgentForwardKeyItem[vm.AgentForwardKeyChoices.Count];
            for (int i = 0; i < vm.AgentForwardKeyChoices.Count; i++)
            {
                AgentForwardKeyChoice k = vm.AgentForwardKeyChoices[i];
                list[i] = new AgentForwardKeyItem(i, k.Label, $"{k.KeyType}  {k.Fingerprint}  · {k.Source}", k.IsSelected);
            }
            return list;
        }
    }

    private IReadOnlyList<PluginFieldView> VisiblePluginFields
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            List<PluginFieldView> rows = [];
            foreach (PluginFormRow formRow in vm.PluginFieldRows)
            {
                if (formRow.Field is { IsRowVisible: true } f)
                {
                    rows.Add(new PluginFieldView(
                        f.Key,
                        f.Label,
                        f.Placeholder,
                        f.Hint,
                        f.HasHint,
                        f.Text ?? string.Empty,
                        f.Toggle,
                        f.IsText,
                        f.IsPassword,
                        f.IsChoice,
                        f.IsEditableChoice,
                        f.IsDynamicChoice,
                        f.IsSshSession,
                        f.IsToggle,
                        [.. f.Choices.Select(c => new ArcSelectOption<string>(c.Value, c.Label))],
                        f.SelectedChoice?.Value,
                        [.. f.Choices.Select(c => new ArcComboboxOption(c.Value, c.Label))],
                        [.. f.SshSessions.Select(s => new ArcSelectOption<string>(s.Id, s.Display))],
                        f.SelectedSshSession?.Id));
                }
            }
            return rows;
        }
    }

    private IReadOnlyList<PluginGroupView> VisiblePluginGroups
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm) return [];
            List<PluginGroupView> groups = [];
            for (int i = 0; i < vm.PluginFieldRows.Count; i++)
            {
                if (vm.PluginFieldRows[i].Group is { IsVisible: true } g)
                {
                    List<PluginGroupChildView> children = [];
                    for (int c = 0; c < g.Children.Count; c++)
                    {
                        PluginSelectionNode ch = g.Children[c];
                        if (ch.IsVisible)
                        {
                            children.Add(new PluginGroupChildView(c, ch.Label, ch.Hint ?? string.Empty, ch.IsChecked == true));
                        }
                    }
                    groups.Add(new PluginGroupView(i, g.Label, g.SelectionCount, g.IsChecked, g.IsExpanded, children));
                }
            }
            return groups;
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
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.PluginProtocols, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.PluginFieldRows, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.PluginPages, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.TypeCards, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Groups, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.JumpHostOptions, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.CredentialSources, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.SystemKeyChoices, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.AgentForwardKeyChoices, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.HostChoices, _vmRevision));

            AttachNestedListeners(vm);
            vm.PluginFieldRows.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            vm.PluginProtocols.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            vm.PluginPages.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            vm.TypeCards.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            vm.AgentForwardKeyChoices.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            disposables.Add(new ActionDisposable(ClearNestedListeners));

            disposables.Add(vm.SaveCommand.Subscribe(profile => VelaUiDispatcher.Post(() => Close(profile))));
            disposables.Add(vm.ConnectCommand.Subscribe(profile => VelaUiDispatcher.Post(() => Close(profile))));
            disposables.Add(vm.CancelCommand.Subscribe(profile => VelaUiDispatcher.Post(() => Close(profile))));
            disposables.Add(new ActionDisposable(() => vm.Dispose()));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        if (ViewModel is { } vm)
        {
            vm.CopyToClipboard = text =>
            {
                VelaUiHost.Clipboard.SetText(text);
                return Task.CompletedTask;
            };
            vm.AllowAlgorithmsConfirmer = (title, body, action) =>
                MessageDialog.ConfirmAsync(title, body, action, kind: MessageDialogKind.Warning, owner: DialogSession);
            vm.CreateSharedCredential = CreateSharedCredentialAsync;

            FireAndForget.Run(async () =>
            {
                await vm.LoadGroupsAsync();
                await vm.LoadSharedCredentialsAsync();
            });
        }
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

    private void AttachNestedListeners(ConnectionProfileViewModel vm)
    {
        ClearNestedListeners();
        foreach (PluginProtocolTabViewModel p in vm.PluginProtocols) _nestedSubs.Add(DialogReactiveHelper.Observe(p, _vmRevision));
        foreach (PluginPageTabViewModel p in vm.PluginPages) _nestedSubs.Add(DialogReactiveHelper.Observe(p, _vmRevision));
        foreach (PluginTypeCardViewModel c in vm.TypeCards) _nestedSubs.Add(DialogReactiveHelper.Observe(c, _vmRevision));
        foreach (AgentForwardKeyChoice k in vm.AgentForwardKeyChoices) _nestedSubs.Add(DialogReactiveHelper.Observe(k, _vmRevision));
        foreach (PluginFormRow row in vm.PluginFieldRows)
        {
            _nestedSubs.Add(DialogReactiveHelper.Observe(row, _vmRevision));
            if (row.Field is { } f)
            {
                _nestedSubs.Add(DialogReactiveHelper.Observe(f, _vmRevision));
                _nestedSubs.Add(DialogReactiveHelper.ObserveCollection(f.Choices, _vmRevision));
            }
            if (row.Group is { } g)
            {
                _nestedSubs.Add(DialogReactiveHelper.Observe(g, _vmRevision));
                foreach (PluginSelectionNode ch in g.Children)
                {
                    _nestedSubs.Add(DialogReactiveHelper.Observe(ch, _vmRevision));
                }
            }
        }
    }

    private void ClearNestedListeners()
    {
        foreach (IDisposable sub in _nestedSubs)
        {
            sub.Dispose();
        }
        _nestedSubs.Clear();
    }

    private async Task<SharedCredential?> CreateSharedCredentialAsync(SharedCredential draft)
    {
        if (VelaUiHost.Services is not { } services
            || services.GetService<ISharedCredentialRepository>() is not { } repository)
        {
            return null;
        }
        List<SessionProfile> profiles = services.GetService<ISessionRepository>() is { } sessions
            ? await sessions.GetAllSessionsAsync()
            : [];
        var editorVm = new SharedCredentialEditorViewModel(null, profiles, showUsers: false, draft: draft);
        SharedCredentialEditResult? result = await SharedCredentialEditorView.ShowAsync(editorVm, owner: DialogSession);
        if (result is null)
        {
            return null;
        }
        await repository.SaveAsync(result.Credential);
        return result.Credential;
    }

    // Protocol & tab handlers
    private void HandleSelectBuiltInProtocol(ConnectionType type) => ViewModel?.SelectConnectionTypeCommand.Execute(type).Subscribe();
    private void HandleSelectPluginProtocol(string id) => ViewModel?.SelectPluginProtocolCommand.Execute(id).Subscribe();
    private void HandleOpenPluginManager() { if (ViewModel is { } vm && ((ICommand)vm.OpenPluginManagerCommand).CanExecute(null)) vm.OpenPluginManagerCommand.Execute().Subscribe(); }
    private void HandleSelectTypeCard(string value) => ViewModel?.SelectTypeCardCommand.Execute(value).Subscribe();
    private void HandleConfirmTypeCard(string value) => ViewModel?.ConfirmTypeCardCommand.Execute(value).Subscribe();
    private void HandleChangeType() { if (ViewModel is { } vm && ((ICommand)vm.ChangeTypeCommand).CanExecute(null)) vm.ChangeTypeCommand.Execute().Subscribe(); }
    private void HandleSelectSection(ConnectionProfileSection section) => ViewModel?.SelectSectionCommand.Execute(section).Subscribe();
    private void HandleSelectPluginPage(string key) => ViewModel?.SelectPluginPageCommand.Execute(key).Subscribe();

    // General handlers
    private void HandleHostChange(string value) { if (ViewModel is { } vm) vm.Host = value; }
    private void HandleHostBlur() => ViewModel?.SplitPortFromHost();
    private void HandleHostChoiceChange(string? value) { if (ViewModel is { } vm) vm.SelectedHostChoice = vm.HostChoices.FirstOrDefault(c => string.Equals(c.Value, value, StringComparison.Ordinal)); }
    private void HandleHostEditableChange(string? value) { if (ViewModel is { } vm) vm.Host = value ?? string.Empty; }
    private void HandleRefreshHostChoices() { if (ViewModel is { } vm && ((ICommand)vm.RefreshHostChoicesCommand).CanExecute(null)) vm.RefreshHostChoicesCommand.Execute().Subscribe(); }
    private void HandlePortChange(decimal value) { if (ViewModel is { } vm) vm.Port = (int)Math.Clamp(value, 1m, 65535m); }
    private void HandleJumpHostChange(string? id) { if (ViewModel is { } vm) vm.SelectedJumpHost = vm.JumpHostOptions.FirstOrDefault(o => string.Equals(o.Id?.ToString("D") ?? string.Empty, id ?? string.Empty, StringComparison.Ordinal)); }
    private void HandleCredentialSourceChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx) && (uint)idx < (uint)vm.CredentialSources.Count) vm.SelectedCredentialSource = vm.CredentialSources[idx]; }
    private void HandleNewSharedCredential() { if (ViewModel is { } vm && ((ICommand)vm.NewSharedCredentialCommand).CanExecute(null)) vm.NewSharedCredentialCommand.Execute().Subscribe(); }
    private void HandleUsernameChange(string value) { if (ViewModel is { } vm) vm.Username = value; }
    private void HandleFtpEncryptionChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx)) vm.FtpEncryptionIndex = idx; }
    private void HandleAuthMethodChange(string value) { if (ViewModel is { } vm && Enum.TryParse(value, out AuthMethod method)) vm.SelectAuthMethodCommand.Execute(method).Subscribe(); }
    private void HandleFtpAnonymousChange(bool value) { if (ViewModel is { } vm) vm.FtpAnonymous = value; }
    private void HandleFtpPassiveChange(bool value) { if (ViewModel is { } vm) vm.FtpPassive = value; }
    private void HandlePasswordChange(string value) { if (ViewModel is { } vm) vm.Password = SecureStringConvert.FromPlaintext(value); }
    private void HandleShowPasswordChange(bool visible) { if (ViewModel is { } vm && vm.ShowPassword != visible) vm.TogglePasswordVisibilityCommand.Execute().Subscribe(); }
    private void HandleCertificatePathChange(string value) { if (ViewModel is { } vm) vm.CertificatePath = value; }
    private void HandlePrivateKeyPathChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPath = value; }
    private void HandlePassphraseChange(string value) { if (ViewModel is { } vm) vm.PrivateKeyPassphrase = value; }
    private void HandleKerberosServiceHostChange(string value) { if (ViewModel is { } vm) vm.KerberosServiceHost = value; }
    private void HandleKerberosDelegationChange(bool value) { if (ViewModel is { } vm) vm.KerberosDelegation = value; }
    private void HandleSystemKeyChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx) && (uint)idx < (uint)vm.SystemKeyChoices.Count) vm.SelectedSystemKey = vm.SystemKeyChoices[idx]; }
    private void HandleRefreshSystemKeys() { if (ViewModel is { } vm && ((ICommand)vm.RefreshSystemKeysCommand).CanExecute(null)) vm.RefreshSystemKeysCommand.Execute().Subscribe(); }
    private void HandleCopySystemKeyPublicKey() { if (ViewModel is { } vm && ((ICommand)vm.CopySystemKeyPublicKeyCommand).CanExecute(null)) vm.CopySystemKeyPublicKeyCommand.Execute().Subscribe(); }
    private void HandleRememberPasswordChange(bool value) { if (ViewModel is { } vm) vm.RememberPassword = value; }
    private void HandleNameChange(string value) { if (ViewModel is { } vm) vm.Name = value; }
    private void HandleGroupChange(string? value)
    {
        if (ViewModel is not { } vm) return;
        string text = value ?? string.Empty;
        vm.GroupText = text;
        vm.SelectedGroup = vm.Groups.FirstOrDefault(g => string.Equals(g.DisplayName, text, StringComparison.Ordinal));
    }
    private void HandleTagsChange(string value) { if (ViewModel is { } vm) vm.TagsText = value; }
    private void HandleTabIconChange(string? value) { if (ViewModel is { } vm) vm.TabIcon = value; }
    private void HandleNotesChange(string value) { if (ViewModel is { } vm) vm.Notes = value; }

    // Terminal handlers
    private void HandlePostAuthCommandChange(string value) { if (ViewModel is { } vm) vm.PostAuthCommand = value; }
    private void HandlePostAuthDelayChange(decimal value) { if (ViewModel is { } vm) vm.PostAuthCommandDelaySeconds = (int)value; }
    private void HandleEncodingChange(string? value) { if (ViewModel is { } vm && value is not null) vm.OverrideEncoding = value; }
    private void HandleTerminalTypeChange(string? value) { if (ViewModel is { } vm && value is not null) vm.OverrideTerminalType = value; }
    private void HandleTabColorChange(string? value) { if (ViewModel is { } vm) vm.OverrideTabColor = value; }
    private void HandleStartupDirectoryChange(string value) { if (ViewModel is { } vm) vm.OverrideStartupDirectory = value; }
    private void HandleKeepAliveChange(decimal value) { if (ViewModel is { } vm) vm.OverrideKeepAliveSeconds = (int)value; }
    private void HandleAntiIdleChange(decimal value) { if (ViewModel is { } vm) vm.AntiIdleSeconds = (int)value; }

    // SSH Options handlers
    private void HandleCompressionChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx)) vm.TerminalCompressionIndex = idx; }
    private void HandleCompressionConfirmChange(bool value) { if (ViewModel is { } vm) vm.TerminalCompressionConfirmed = value; }
    private void HandleObscureTimingChange(bool value) { if (ViewModel is { } vm) vm.SshObscureKeystrokeTiming = value; }
    private void HandleZModemEnabledChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx)) vm.SshZModemEnabledIndex = idx; }
    private void HandleZModemEscapeChange(string? idxText) { if (ViewModel is { } vm && int.TryParse(idxText, CultureInfo.InvariantCulture, out int idx)) vm.SshZModemEscapeAllControlIndex = idx; }
    private void HandleLegacyAlgorithmsChange(bool value) { if (ViewModel is { } vm) vm.SshLegacyAlgorithms = value; }
    private void HandleCustomAlgorithmsChange(bool value) { if (ViewModel is { } vm) vm.SshCustomAlgorithms = value; }
    private void HandleKexAlgorithmsChange(string value) { if (ViewModel is { } vm) vm.SshKexAlgorithms = value; }
    private void HandleHostKeyAlgorithmsChange(string value) { if (ViewModel is { } vm) vm.SshHostKeyAlgorithms = value; }
    private void HandleCiphersChange(string value) { if (ViewModel is { } vm) vm.SshCiphers = value; }
    private void HandleMacsChange(string value) { if (ViewModel is { } vm) vm.SshMacs = value; }
    private void HandleAgentEndpointChange(string value) { if (ViewModel is { } vm) vm.SshAgentEndpoint = value; }
    private void HandleTlsTunnelChange(bool value) { if (ViewModel is { } vm) vm.SshTlsTunnel = value; }
    private void HandleTlsServerNameChange(string value) { if (ViewModel is { } vm) vm.SshTlsServerName = value; }
    private void HandleTlsFingerprintChange(string value) { if (ViewModel is { } vm) vm.SshTlsCertificateFingerprint = value; }

    // Forwarding handlers
    private void HandleAgentForwardingChange(bool value) { if (ViewModel is { } vm) vm.SshAgentForwarding = value; }
    private void HandleAgentForwardRestrictChange(bool value) { if (ViewModel is { } vm) vm.SshAgentForwardRestrict = value; }
    private void HandleAgentForwardKeyToggle(int index, bool value) { if (ViewModel is { } vm && (uint)index < (uint)vm.AgentForwardKeyChoices.Count) vm.AgentForwardKeyChoices[index].IsSelected = value; }
    private void HandleAgentForwardConfirmChange(bool value) { if (ViewModel is { } vm) vm.SshAgentForwardConfirm = value; }
    private void HandleX11ForwardingChange(bool value) { if (ViewModel is { } vm) vm.SshX11Forwarding = value; }
    private void HandleX11DisplayChange(string value) { if (ViewModel is { } vm) vm.SshX11Display = value; }
    private void HandleX11TrustedChange(bool value) { if (ViewModel is { } vm) vm.SshX11Trusted = value; }

    // Advanced FTP handlers
    private void HandleFtpInitialPathChange(string value) { if (ViewModel is { } vm) vm.FtpInitialRemotePath = value; }
    private void HandleFtpTimeZoneChange(string? key)
    {
        if (ViewModel is not { } vm) return;
        FtpTimeZoneOption? match = vm.FtpTimeZoneOptions.FirstOrDefault(tz => string.Equals(tz.Minutes?.ToString(CultureInfo.InvariantCulture) ?? "local", key, StringComparison.Ordinal));
        if (match is not null) vm.SelectedFtpTimeZone = match;
    }

    // Plugin field & group handlers
    private PluginProtocolFieldViewModel? FindPluginField(string key) =>
        ViewModel?.PluginFieldRows.Select(static r => r.Field).FirstOrDefault(f => f is not null && string.Equals(f.Key, key, StringComparison.Ordinal));

    private void HandlePluginFieldTextChange(string key, string value) { if (FindPluginField(key) is { } f) f.Text = value; }
    private void HandlePluginFieldToggleChange(string key, bool value) { if (FindPluginField(key) is { } f) f.Toggle = value; }
    private void HandlePluginFieldChoiceChange(string key, string? value) { if (FindPluginField(key) is { } f) f.SelectedChoice = f.Choices.FirstOrDefault(c => string.Equals(c.Value, value, StringComparison.Ordinal)); }
    private void HandlePluginFieldSshSessionChange(string key, string? id) { if (FindPluginField(key) is { } f) f.SelectedSshSession = f.SshSessions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal)); }
    private void HandlePluginFieldRefresh(string key) { if (FindPluginField(key) is { } f && ((ICommand)f.RefreshChoicesCommand).CanExecute(null)) f.RefreshChoicesCommand.Execute().Subscribe(); }
    private void HandlePluginGroupToggle(int rowIndex) { if (ViewModel is { } vm && (uint)rowIndex < (uint)vm.PluginFieldRows.Count && vm.PluginFieldRows[rowIndex].Group is { } g) g.ToggleCommand.Execute().Subscribe(); }
    private void HandlePluginGroupExpand(int rowIndex) { if (ViewModel is { } vm && (uint)rowIndex < (uint)vm.PluginFieldRows.Count && vm.PluginFieldRows[rowIndex].Group is { } g) g.IsExpanded = !g.IsExpanded; }
    private void HandlePluginGroupChildToggle(int rowIndex, int childIndex)
    {
        if (ViewModel is { } vm
            && (uint)rowIndex < (uint)vm.PluginFieldRows.Count
            && vm.PluginFieldRows[rowIndex].Group is { } g
            && (uint)childIndex < (uint)g.Children.Count)
        {
            g.Children[childIndex].ToggleCommand.Execute().Subscribe();
        }
    }

    // File pickers
    private void HandleBrowseKeyFile() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm) return;
        string? initialDir = DialogFilePicker.GetSshDirectory();
        string? path = await DialogFilePicker.PickOpenFileAsync(Loc("Profile_SelectKeyFile"), initialDir, owner: DialogSession);
        if (!string.IsNullOrEmpty(path)) vm.PrivateKeyPath = path;
    });

    private void HandleBrowseCertificate() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm) return;
        string? initialDir = DialogFilePicker.GetSshDirectory();
        string? path = await DialogFilePicker.PickOpenFileAsync(Loc("Profile_SelectCertFile"), initialDir, owner: DialogSession);
        if (string.IsNullOrEmpty(path)) return;
        vm.CertificatePath = path;
        if (vm.IsCertAuth && string.IsNullOrWhiteSpace(vm.PrivateKeyPath) && OpenSshCertificatePaths.InferPrivateKeyPath(path) is { } keyPath)
        {
            vm.PrivateKeyPath = keyPath;
        }
    });

    // Footer & Feedback handlers
    private void HandleCopyError() { if (ViewModel is { } vm && ((ICommand)vm.CopyErrorCommand).CanExecute(null)) vm.CopyErrorCommand.Execute().Subscribe(); }
    private void HandleAllowAlgorithms() { if (ViewModel is { } vm && ((ICommand)vm.AllowAlgorithmsCommand).CanExecute(null)) vm.AllowAlgorithmsCommand.Execute().Subscribe(); }
    private void HandleBack() { if (ViewModel is { } vm && ((ICommand)vm.BackCommand).CanExecute(null)) vm.BackCommand.Execute().Subscribe(); }
    private void HandleNext() { if (ViewModel is { } vm && ((ICommand)vm.NextCommand).CanExecute(null)) vm.NextCommand.Execute().Subscribe(); }
    private void HandleTest() { if (ViewModel is { } vm) { vm.SplitPortFromHost(); if (((ICommand)vm.TestConnectionCommand).CanExecute(null)) vm.TestConnectionCommand.Execute().Subscribe(); } }
    private void HandleSave() { if (ViewModel is { } vm) { vm.SplitPortFromHost(); if (((ICommand)vm.SaveCommand).CanExecute(null)) vm.SaveCommand.Execute().Subscribe(); } }
    private void HandleConnect() { if (ViewModel is { } vm) { vm.SplitPortFromHost(); if (((ICommand)vm.ConnectCommand).CanExecute(null)) vm.ConnectCommand.Execute().Subscribe(); } }
    private void HandleCancel()
    {
        if (ViewModel is { } vm)
        {
            vm.CancelCommand.Execute().Subscribe();
            return;
        }
        Close(null);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && IsPickingType && CanNext)
        {
            evt.StopPropagation();
            HandleNext();
        }
    }

    private readonly record struct PluginProtocolItem(string Id, string DisplayName, bool IsSelected);
    private readonly record struct TypeCardItem(string Value, string Label, string IconPathData, bool IsSelected);
    private readonly record struct PluginPageItem(string Key, string Label, bool IsSelected);
    private readonly record struct AgentForwardKeyItem(int Index, string Label, string Detail, bool IsSelected);

    private readonly record struct PluginFieldView(
        string Key,
        string Label,
        string Placeholder,
        string Hint,
        bool HasHint,
        string Text,
        bool Toggle,
        bool IsText,
        bool IsPassword,
        bool IsChoice,
        bool IsEditableChoice,
        bool IsDynamicChoice,
        bool IsSshSession,
        bool IsToggle,
        IReadOnlyList<ArcSelectOption<string>> SelectOptions,
        string? SelectedValue,
        IReadOnlyList<ArcComboboxOption> ComboboxOptions,
        IReadOnlyList<ArcSelectOption<string>> SshSessionOptions,
        string? SelectedSshSessionId);

    private readonly record struct PluginGroupView(
        int Index,
        string Label,
        string SelectionCount,
        bool? IsChecked,
        bool IsExpanded,
        IReadOnlyList<PluginGroupChildView> Children);

    private readonly record struct PluginGroupChildView(int Index, string Label, string Hint, bool IsChecked);
}
