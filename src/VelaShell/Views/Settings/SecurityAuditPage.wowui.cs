using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Recording;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>安全审计设置页：会话录制、审计日志、主机指纹策略、已信任主机、受信主机 CA / 吊销记录、外部登录与告警通道。</summary>
public partial class SecurityAuditPage
{
    private const string RecordingPlayerLayoutKey = "recordingPlayer";
    private const string AuditLogLayoutKey = "auditLog";
    private const string MaskedHostPlaceholder = "••••••••••:•••";

    internal sealed record KnownHostRow(string Key, KnownHost Host, string AddressText, string KeyType, string Fingerprint);

    internal sealed record MarkerItemRow(
        string Key,
        KnownHostMarkerRow Row,
        bool IsRevoked,
        string KindText,
        string Patterns,
        string KeyType,
        string Fingerprint,
        string Comment,
        bool HasComment);

    /// <summary>初始化安全审计设置页。</summary>
    public SecurityAuditPage()
    {
    }

    /// <summary>以指定视图模型初始化安全审计设置页。</summary>
    public SecurityAuditPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Security);
        npcTargets.Add(viewModel.HostTrust);
        nccTargets.Add(viewModel.KnownHosts);
        nccTargets.Add(viewModel.HostTrust.Markers);
    }

    private static string PageTitle => L("SetSecurity_Title");
    private static string PageSubtitle => L("SetSecurity_Subtitle");
    private static string RecordingSectionTitle => L("SetSecurity_SectionRecording");
    private static string AutoRecordLabel => L("SetSecurity_AutoRecord");
    private static string AutoRecordDesc => L("SetSecurity_AutoRecordDesc");
    private static string MaskCapturesLabel => L("SetSecurity_MaskCaptures");
    private static string MaskCapturesDesc => L("SetSecurity_MaskCapturesDesc");
    private static string RecordingCenterLabel => L("SetSecurity_RecordingCenter");
    private static string RecordingCenterDesc => L("SetSecurity_RecordingCenterDesc");
    private static string OpenPlayerLabel => L("SetSecurity_OpenPlayer");
    private static string AuditLogSectionTitle => L("SetSecurity_SectionAuditLog");
    private static string AuditLogViewerLabel => L("SetSecurity_AuditLogViewer");
    private static string AuditLogViewerDesc => L("SetSecurity_AuditLogViewerDesc");
    private static string OpenAuditLogLabel => L("SetSecurity_OpenAuditLog");
    private static string AuditLogRetentionLabel => L("SetSecurity_AuditLogRetention");
    private static string AuditLogRetentionDesc => L("SetSecurity_AuditLogRetentionDesc");
    private static string TrustSectionTitle => L("SetSecurity_SectionTrust");
    private static string ConfirmFirstFingerprintLabel => L("SetSecurity_ConfirmFirstFingerprint");
    private static string ConfirmFirstFingerprintDesc => L("SetSecurity_ConfirmFirstFingerprintDesc");
    private static string BlockOnChangeLabel => L("SetSecurity_BlockOnChange");
    private static string BlockOnChangeDesc => L("SetSecurity_BlockOnChangeDesc");
    private static string KnownHostsSectionTitle => L("SetSecurity_SectionKnownHosts");
    private static string KnownHostsDesc => L("SetSecurity_KnownHostsDesc");
    private static string MaskAddressesLabel => L("SetSecurity_MaskAddresses");
    private static string MaskAddressesDesc => L("SetSecurity_MaskAddressesDesc");
    private static string NoKnownHostsLabel => L("SetSecurity_NoKnownHosts");
    private static string DeleteLabel => L("Delete");
    private static string KnownHostsInteropLabel => L("KnownHosts_InteropLabel");
    private static string KnownHostsInteropDesc => L("KnownHosts_InteropDesc");
    private static string KnownHostsImportLabel => L("KnownHosts_Import");
    private static string KnownHostsExportLabel => L("KnownHosts_Export");
    private static string HashOnExportLabel => L("KnownHosts_HashOnExport");
    private static string HashOnExportDesc => L("KnownHosts_HashOnExportDesc");
    private static string HostCaSectionTitle => L("HostCa_Section");
    private static string HostCaSectionDesc => L("HostCa_SectionDesc");
    private static string HostCaEmptyLabel => L("HostCa_Empty");
    private static string HostCaAddTitle => L("HostCa_AddTitle");
    private static string HostCaPatternsDesc => L("HostCa_PatternsDesc");
    private static string HostCaKeyDesc => L("HostCa_KeyDesc");
    private static string HostCaCommentPlaceholder => L("HostCa_CommentPlaceholder");
    private static string HostCaAddLabel => L("HostCa_Add");
    private static string ExternalLaunchSectionTitle => L("SetSecurity_SectionExternalLaunch");
    private static string AllowExternalLaunchLabel => L("SetSecurity_AllowExternalLaunch");
    private static string AllowExternalLaunchDesc => L("SetSecurity_AllowExternalLaunchDesc");
    private static string ConfirmExternalLaunchLabel => L("SetSecurity_ConfirmExternalLaunch");
    private static string ConfirmExternalLaunchDesc => L("SetSecurity_ConfirmExternalLaunchDesc");
    private static string RegisterProtocolsLabel => L("SetSecurity_RegisterProtocols");
    private static string RegisterProtocolsDesc => L("SetSecurity_RegisterProtocolsDesc");
    private static string TrustedLaunchTargetsLabel => L("SetSecurity_TrustedLaunchTargets");
    private static string TrustedLaunchTargetsDesc => L("SetSecurity_TrustedLaunchTargetsDesc");
    private static string ClearTrustedLaunchTargetsLabel => L("SetSecurity_ClearTrustedLaunchTargets");
    private static string AlertsSectionTitle => L("SetSecurity_SectionAlerts");
    private static string AlertInAppLabel => L("SetSecurity_AlertInApp");
    private static string AlertSoundLabel => L("SetSecurity_AlertSound");
    private static string AlertSoundDesc => L("SetSecurity_AlertSoundDesc");
    private static string WebhookDesc => L("SetSecurity_WebhookDesc");
    private static string WebhookPayloadDesc => L("SetSecurity_WebhookPayloadDesc");

    private bool RecordProductionSessions { get { TrackRevision(); return ViewModel?.Security.RecordProductionSessions ?? false; } }
    private bool MaskSecretsInCaptures { get { TrackRevision(); return ViewModel?.Security.MaskSecretsInCaptures ?? true; } }
    private decimal AuditLogRetentionDays { get { TrackRevision(); return ViewModel?.Security.AuditLogRetentionDays ?? 90; } }
    private bool ConfirmFirstFingerprint { get { TrackRevision(); return ViewModel?.Security.ConfirmFirstFingerprint ?? true; } }
    private bool BlockOnFingerprintChange { get { TrackRevision(); return ViewModel?.Security.BlockOnFingerprintChange ?? true; } }
    private bool HasKnownHosts { get { TrackRevision(); return ViewModel?.HasKnownHosts ?? false; } }
    private bool MaskKnownHostAddresses { get { TrackRevision(); return ViewModel?.MaskKnownHostAddresses ?? true; } }
    private bool HostTrustBusy { get { TrackRevision(); return ViewModel?.HostTrust.IsBusy ?? false; } }
    private bool HostTrustAvailable { get { TrackRevision(); return ViewModel?.HostTrust.IsAvailable ?? false; } }
    private bool HashHostNamesOnExport { get { TrackRevision(); return ViewModel?.HostTrust.HashHostNamesOnExport ?? false; } }
    private bool HasHostTrustStatus { get { TrackRevision(); return ViewModel?.HostTrust.HasStatus ?? false; } }
    private string HostTrustStatusText { get { TrackRevision(); return ViewModel?.HostTrust.StatusText ?? string.Empty; } }
    private bool HasMarkers { get { TrackRevision(); return ViewModel?.HostTrust.HasMarkers ?? false; } }
    private string NewMarkerPatterns { get { TrackRevision(); return ViewModel?.HostTrust.NewPatterns ?? string.Empty; } }
    private string NewMarkerPublicKey { get { TrackRevision(); return ViewModel?.HostTrust.NewPublicKey ?? string.Empty; } }
    private string NewMarkerComment { get { TrackRevision(); return ViewModel?.HostTrust.NewComment ?? string.Empty; } }
    private bool HasAddMarkerError { get { TrackRevision(); return ViewModel?.HostTrust.HasAddError ?? false; } }
    private string AddMarkerError { get { TrackRevision(); return ViewModel?.HostTrust.AddError ?? string.Empty; } }
    private bool AllowExternalLaunch { get { TrackRevision(); return ViewModel?.Security.AllowExternalLaunch ?? false; } }
    private bool ConfirmExternalLaunch { get { TrackRevision(); return ViewModel?.Security.ConfirmExternalLaunch ?? true; } }
    private bool RegisterUrlProtocols { get { TrackRevision(); return ViewModel?.Security.RegisterUrlProtocols ?? false; } }
    private bool HasTrustedLaunchTargets { get { TrackRevision(); return ViewModel?.HasTrustedLaunchTargets ?? false; } }
    private string TrustedLaunchTargetCountText { get { TrackRevision(); return (ViewModel?.TrustedLaunchTargetCount ?? 0).ToString(CultureInfo.InvariantCulture); } }
    private bool AlertInApp { get { TrackRevision(); return ViewModel?.Security.AlertInApp ?? true; } }
    private bool AlertSound { get { TrackRevision(); return ViewModel?.Security.AlertSound ?? false; } }
    private bool AlertWebhook { get { TrackRevision(); return ViewModel?.Security.AlertWebhook ?? false; } }
    private string WebhookUrl { get { TrackRevision(); return ViewModel?.Security.WebhookUrl ?? string.Empty; } }

    internal IReadOnlyList<KnownHostRow> KnownHostRows
    {
        get
        {
            TrackRevision();
            if (ViewModel is not { } vm)
            {
                return [];
            }
            bool mask = vm.MaskKnownHostAddresses;
            var rows = new KnownHostRow[vm.KnownHosts.Count];
            for (int i = 0; i < vm.KnownHosts.Count; i++)
            {
                KnownHost host = vm.KnownHosts[i];
                string addr = mask
                    ? MaskedHostPlaceholder
                    : string.Create(CultureInfo.InvariantCulture, $"{HostAddress.Bracket(host.Host)}:{host.Port}");
                rows[i] = new KnownHostRow(
                    string.Create(CultureInfo.InvariantCulture, $"{host.Host}:{host.Port}:{host.KeyType}:{i}"),
                    host,
                    addr,
                    host.KeyType,
                    host.Fingerprint);
            }
            return rows;
        }
    }

    internal IReadOnlyList<MarkerItemRow> MarkerRows
    {
        get
        {
            TrackRevision();
            if (ViewModel?.HostTrust is not { } trust)
            {
                return [];
            }
            var rows = new MarkerItemRow[trust.Markers.Count];
            for (int i = 0; i < trust.Markers.Count; i++)
            {
                KnownHostMarkerRow row = trust.Markers[i];
                rows[i] = new MarkerItemRow(
                    row.Marker.Id,
                    row,
                    row.IsRevoked,
                    row.KindText,
                    row.Patterns,
                    row.KeyType,
                    row.Fingerprint,
                    row.Comment,
                    row.HasComment);
            }
            return rows;
        }
    }

    private void OnRecordProductionChanged(bool value) { if (ViewModel is { } vm) vm.Security.RecordProductionSessions = value; }
    private void OnMaskSecretsInCapturesChanged(bool value) { if (ViewModel is { } vm) vm.Security.MaskSecretsInCaptures = value; }
    private void OnAuditLogRetentionDaysChanged(decimal value) { if (ViewModel is { } vm) vm.Security.AuditLogRetentionDays = (int)value; }
    private void OnConfirmFirstFingerprintChanged(bool value) { if (ViewModel is { } vm) vm.Security.ConfirmFirstFingerprint = value; }
    private void OnBlockOnFingerprintChangeChanged(bool value) { if (ViewModel is { } vm) vm.Security.BlockOnFingerprintChange = value; }
    private void OnMaskKnownHostAddressesChanged(bool value) { if (ViewModel is { } vm) vm.MaskKnownHostAddresses = value; }
    private void OnHashHostNamesOnExportChanged(bool value) { if (ViewModel is { } vm) vm.HostTrust.HashHostNamesOnExport = value; }
    private void OnNewMarkerPatternsChanged(string value) { if (ViewModel is { } vm) vm.HostTrust.NewPatterns = value; }
    private void OnNewMarkerPublicKeyChanged(string value) { if (ViewModel is { } vm) vm.HostTrust.NewPublicKey = value; }
    private void OnNewMarkerCommentChanged(string value) { if (ViewModel is { } vm) vm.HostTrust.NewComment = value; }
    private void OnAllowExternalLaunchChanged(bool value) { if (ViewModel is { } vm) vm.Security.AllowExternalLaunch = value; }
    private void OnConfirmExternalLaunchChanged(bool value) { if (ViewModel is { } vm) vm.Security.ConfirmExternalLaunch = value; }
    private void OnRegisterUrlProtocolsChanged(bool value) { if (ViewModel is { } vm) vm.Security.RegisterUrlProtocols = value; }
    private void OnAlertInAppChanged(bool value) { if (ViewModel is { } vm) vm.Security.AlertInApp = value; }
    private void OnAlertSoundChanged(bool value) { if (ViewModel is { } vm) vm.Security.AlertSound = value; }
    private void OnAlertWebhookChanged(bool value) { if (ViewModel is { } vm) vm.Security.AlertWebhook = value; }
    private void OnWebhookUrlChanged(string value) { if (ViewModel is { } vm) vm.Security.WebhookUrl = value; }

    private void HandleRemoveKnownHost(KnownHost host) => ExecuteCommand(ViewModel?.RemoveKnownHostCommand, host);
    private void HandleRemoveMarker(KnownHostMarkerRow row) => ExecuteCommand(ViewModel?.HostTrust.RemoveMarkerCommand, row);
    private void HandleAddMarker() => ExecuteCommand(ViewModel?.HostTrust.AddMarkerCommand);
    private void HandleClearTrustedLaunchTargets() => ExecuteCommand(ViewModel?.ClearTrustedLaunchTargetsCommand);

    private void HandleOpenRecordingPlayer() => FireAndForget.Run(async () =>
    {
        if (VelaUiHost.Services is not { } services
            || services.GetService<ISessionRecordingStore>() is not { } store)
        {
            return;
        }
        var viewModel = new RecordingPlayerViewModel(store, services.GetService<ISettingsService>());
        var window = new RecordingPlayerView(viewModel);
        WowUIDesktopSession? session = window.Open(OwnerSession);
        if (session is not null && services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(RecordingPlayerLayoutKey, session);
        }
        _ = viewModel.InitializeAsync();
    });

    private void HandleOpenAuditLog() => FireAndForget.Run(async () =>
    {
        if (VelaUiHost.Services is not { } services
            || services.GetService<IAuditLogService>() is not { } auditLog)
        {
            return;
        }
        var viewModel = new AuditLogViewModel(auditLog, services.GetService<ISessionRepository>());
        var window = new AuditLogView(viewModel);
        WowUIDesktopSession? session = window.Open(OwnerSession);
        if (session is not null && services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(AuditLogLayoutKey, session);
        }
        FireAndForget.Run(() => viewModel.LoadAsync());
    });

    private void HandleImportKnownHosts() => FireAndForget.Run(async () =>
    {
        if (ViewModel?.HostTrust is not { } trust)
        {
            return;
        }
        string? startDir = StorageDefaults.ExistingDirectory(Path.GetDirectoryName(HostTrustViewModel.DefaultKnownHostsPath))
                           ?? StorageDefaults.HomeDirectory();
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("KnownHosts_ImportDialogTitle"),
            AllowMultiple = false,
            InitialDirectory = startDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (files.Count > 0 && !string.IsNullOrEmpty(files[0].Path))
        {
            await trust.ImportFromFileAsync(files[0].Path);
        }
    });

    private void HandleExportKnownHosts() => FireAndForget.Run(async () =>
    {
        if (ViewModel?.HostTrust is not { } trust)
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("KnownHosts_ExportDialogTitle"),
            SuggestedFileName = "known_hosts",
            InitialDirectory = initialDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (file is not null && !string.IsNullOrEmpty(file.Path))
        {
            await trust.ExportToFileAsync(file.Path);
        }
    });

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        CompletePageBuild(ref ctx, rootNode, ref disposables);

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
