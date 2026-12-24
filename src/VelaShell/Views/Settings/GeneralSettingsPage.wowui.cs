using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>常规设置页：启动行为、消息中心、界面语言、连接默认值、导入/导出设置、主密码与历史清理。</summary>
public partial class GeneralSettingsPage
{
    /// <summary>导入文件的大小上限（4 MiB）。</summary>
    private const long MaxImportBytes = 4L * 1024 * 1024;

    /// <summary>初始化常规设置页。</summary>
    public GeneralSettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化常规设置页。</summary>
    public GeneralSettingsPage(SettingsViewModel viewModel)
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
        npcTargets.Add(viewModel.General);
        npcTargets.Add(viewModel.Notifications);
        npcTargets.Add(viewModel.MasterPasswordSettings);
    }

    private static string PageTitle => L("SetGeneral_Title");
    private static string PageSubtitle => L("SetGeneral_Subtitle");
    private static string StartupSectionTitle => L("SetGeneral_StartupSection");
    private static string LaunchAtStartupLabel => L("SetGeneral_LaunchAtStartup");
    private static string LaunchAtStartupDesc => L("SetGeneral_LaunchAtStartupDesc");
    private static string RestoreSessionsLabel => L("SetGeneral_RestoreSessions");
    private static string RestoreSessionsDesc => L("SetGeneral_RestoreSessionsDesc");
    private static string RestoreLayoutLabel => L("SetGeneral_RestoreLayout");
    private static string RestoreLayoutDesc => L("SetGeneral_RestoreLayoutDesc");
    private static string MinimizeToTrayLabel => L("SetGeneral_MinimizeToTray");
    private static string MinimizeToTrayDesc => L("SetGeneral_MinimizeToTrayDesc");
    private static string CheckUpdatesOnStartupLabel => L("SetGeneral_CheckUpdatesOnStartup");
    private static string CheckUpdatesOnStartupDesc => L("SetGeneral_CheckUpdatesOnStartupDesc");
    private static string AutoDownloadUpdatesLabel => L("SetGeneral_AutoDownloadUpdates");
    private static string AutoDownloadUpdatesDesc => L("SetGeneral_AutoDownloadUpdatesDesc");
    private static string MessagesSectionTitle => L("SetGeneral_MessagesSection");
    private static string NotifyUpdatesLabel => L("SetGeneral_NotifyUpdates");
    private static string NotifyUpdatesDesc => L("SetGeneral_NotifyUpdatesDesc");
    private static string FeedUrlLabel => L("SetGeneral_FeedUrl");
    private static string FeedUrlDesc => L("SetGeneral_FeedUrlDesc");
    private static string FeedUrlPlaceholder => L("SetGeneral_FeedUrlPlaceholder");
    private static string FeedIntervalLabel => L("SetGeneral_FeedInterval");
    private static string FeedIntervalDesc => L("SetGeneral_FeedIntervalDesc");
    private static string AllowPromotionsLabel => L("SetGeneral_AllowPromotions");
    private static string AllowPromotionsDesc => L("SetGeneral_AllowPromotionsDesc");
    private static string LanguageSectionTitle => L("SetGeneral_LanguageSection");
    private static string LanguageLabel => L("Language");
    private static string UiLanguageDesc => L("SetGeneral_UiLanguageDesc");
    private static string ConnectionDefaultsSectionTitle => L("SetGeneral_ConnectionDefaultsSection");
    private static string DefaultPortLabel => L("DefaultPort");
    private static string ConnectTimeoutLabel => L("SetGeneral_ConnectTimeout");
    private static string KeepAliveIntervalLabel => L("SetGeneral_KeepAliveInterval");
    private static string AntiIdleIntervalLabel => L("SetGeneral_AntiIdleInterval");
    private static string AntiIdleIntervalDesc => L("SetGeneral_AntiIdleIntervalDesc");
    private static string DataSectionTitle => L("SetGeneral_DataSection");
    private static string SessionLoggingLabel => L("SetGeneral_SessionLogging");
    private static string SessionLoggingDesc => L("SetGeneral_SessionLoggingDesc");
    private static string LogRetentionDaysLabel => L("SetGeneral_LogRetentionDays");
    private static string LogRetentionDaysDesc => L("SetGeneral_LogRetentionDaysDesc");
    private static string ImportExportLabel => L("SetGeneral_ImportExport");
    private static string ImportExportDesc => L("SetGeneral_ImportExportDesc");
    private static string ExportLabel => L("SetGeneral_Export");
    private static string ImportLabel => L("SetGeneral_Import");
    private static string BehaviorSectionTitle => L("SetGeneral_BehaviorSection");
    private static string ConfirmBeforeCloseLabel => L("SetGeneral_ConfirmBeforeClose");
    private static string ConfirmBeforeCloseDesc => L("SetGeneral_ConfirmBeforeCloseDesc");
    private static string ConfirmCloseTabLabel => L("SetGeneral_ConfirmCloseTab");
    private static string ConfirmCloseTabDesc => L("SetGeneral_ConfirmCloseTabDesc");
    private static string StatusMetricsIntervalLabel => L("SetGeneral_StatusMetricsInterval");
    private static string StatusMetricsIntervalDesc => L("SetGeneral_StatusMetricsIntervalDesc");
    private static string FollowActiveTerminalLabel => L("SetGeneral_FollowActiveTerminal");
    private static string FollowActiveTerminalDesc => L("SetGeneral_FollowActiveTerminalDesc");
    private static string CollapseGroupsLabel => L("SetGeneral_CollapseGroups");
    private static string CollapseGroupsDesc => L("SetGeneral_CollapseGroupsDesc");
    private static string NotifyOnDisconnectLabel => L("SetGeneral_NotifyOnDisconnect");
    private static string NotifyOnDisconnectDesc => L("SetGeneral_NotifyOnDisconnectDesc");
    private static string SoundOnDisconnectLabel => L("SetGeneral_SoundOnDisconnect");
    private static string SoundOnDisconnectDesc => L("SetGeneral_SoundOnDisconnectDesc");
    private static string AutoReconnectLabel => L("SetGeneral_AutoReconnect");
    private static string AutoReconnectDesc => L("SetGeneral_AutoReconnectDesc");
    private static string MaxRetriesLabel => L("SetGeneral_MaxRetries");
    private static string MaxRetriesDesc => L("SetGeneral_MaxRetriesDesc");
    private static string ReconnectIntervalLabel => L("SetGeneral_ReconnectInterval");
    private static string ReconnectIntervalDesc => L("SetGeneral_ReconnectIntervalDesc");
    private static string PreserveOutputOnSshReconnectLabel => L("SetGeneral_PreserveOutputOnSshReconnect");
    private static string PreserveOutputOnSshReconnectDesc => L("SetGeneral_PreserveOutputOnSshReconnectDesc");
    private static string PrivacySectionTitle => L("SetGeneral_PrivacySection");
    private static string MasterPasswordLabel => L("SetGeneral_MasterPassword");
    private static string MasterPasswordDesc => L("SetGeneral_MasterPasswordDesc");
    private static string MasterPasswordEnableLabel => L("SetGeneral_MasterPasswordEnable");
    private static string MasterPasswordUnlockLabel => L("SetGeneral_MasterPasswordUnlock");
    private static string MasterPasswordLockNowLabel => L("SetGeneral_MasterPasswordLockNow");
    private static string MasterPasswordChangeLabel => L("SetGeneral_MasterPasswordChange");
    private static string MasterPasswordDisableLabel => L("SetGeneral_MasterPasswordDisable");
    private static string QuickUnlockLabel => L("SetGeneral_QuickUnlock");
    private static string QuickUnlockEnableLabel => L("SetGeneral_QuickUnlockEnable");
    private static string QuickUnlockDisableLabel => L("SetGeneral_QuickUnlockDisable");
    private static string AutoLockLabel => L("SetGeneral_AutoLock");
    private static string AutoLockDesc => L("SetGeneral_AutoLockDesc");
    private static string LockOnSystemLockLabel => L("SetGeneral_LockOnSystemLock");
    private static string LockOnSystemLockDesc => L("SetGeneral_LockOnSystemLockDesc");
    private static string RememberPasswordsLabel => L("SetGeneral_RememberPasswords");
    private static string RememberPasswordsDesc => L("SetGeneral_RememberPasswordsDesc");
    private static string ClearHistoryLabel => L("SetGeneral_ClearHistory");
    private static string ClearHistoryDesc => L("SetGeneral_ClearHistoryDesc");
    private static string ClearLabel => L("SetGeneral_Clear");

    private bool LaunchAtStartup { get { TrackRevision(); return ViewModel?.General.LaunchAtStartup ?? false; } }
    private bool RestoreSessionsOnStartup { get { TrackRevision(); return ViewModel?.General.RestoreSessionsOnStartup ?? false; } }
    private bool RestoreLayoutOnStartup { get { TrackRevision(); return ViewModel?.General.RestoreLayoutOnStartup ?? false; } }
    private bool MinimizeToTray { get { TrackRevision(); return ViewModel?.General.MinimizeToTray ?? false; } }
    private bool CheckUpdatesOnStartup { get { TrackRevision(); return ViewModel?.General.CheckUpdatesOnStartup ?? false; } }
    private bool CanSelfUpdate { get { TrackRevision(); return ViewModel?.CanSelfUpdate ?? false; } }
    private bool AutoDownloadUpdates { get { TrackRevision(); return ViewModel?.General.AutoDownloadUpdates ?? false; } }

    private bool NotifyUpdates { get { TrackRevision(); return ViewModel?.Notifications.NotifyUpdates ?? false; } }
    private string FeedUrl { get { TrackRevision(); return ViewModel?.Notifications.FeedUrl ?? string.Empty; } }
    private decimal FeedIntervalHours { get { TrackRevision(); return ViewModel?.Notifications.FeedIntervalHours ?? 12; } }
    private bool AllowPromotions { get { TrackRevision(); return ViewModel?.Notifications.AllowPromotions ?? false; } }

    private int LanguageIndex { get { TrackRevision(); return ViewModel?.LanguageIndex ?? 0; } }
    private IReadOnlyList<ArcSelectOption<int>> LanguageOptions
    {
        get
        {
            TrackRevision();
            string[] codes = ViewModel?.AvailableLanguages ?? ["", "zh-CN", "en", "zh-TW", "ja", "ko"];
            var list = new ArcSelectOption<int>[codes.Length];
            for (int i = 0; i < codes.Length; i++)
            {
                string code = codes[i];
                string label = string.IsNullOrEmpty(code)
                    ? L("SetGeneral_LanguageSystem")
                    : FormatLanguageAutonym(code);
                list[i] = new ArcSelectOption<int>(i, label);
            }
            return list;
        }
    }

    private decimal DefaultPort { get { TrackRevision(); return ViewModel?.DefaultPort ?? 22; } }
    private decimal ConnectTimeoutSeconds { get { TrackRevision(); return ViewModel?.General.ConnectTimeoutSeconds ?? 30; } }
    private decimal KeepAliveSeconds { get { TrackRevision(); return ViewModel?.General.KeepAliveSeconds ?? 60; } }
    private decimal AntiIdleSeconds { get { TrackRevision(); return ViewModel?.General.AntiIdleSeconds ?? 0; } }
    private bool SessionLogging { get { TrackRevision(); return ViewModel?.General.SessionLogging ?? false; } }
    private decimal LogRetentionDays { get { TrackRevision(); return ViewModel?.General.LogRetentionDays ?? 30; } }
    private string ImportExportStatus { get { TrackRevision(); return ViewModel?.ImportExportStatus ?? string.Empty; } }

    private bool ConfirmBeforeClose { get { TrackRevision(); return ViewModel?.General.ConfirmBeforeClose ?? false; } }
    private bool ConfirmCloseConnectedTab { get { TrackRevision(); return ViewModel?.General.ConfirmCloseConnectedTab ?? false; } }
    private decimal StatusMetricsIntervalSeconds { get { TrackRevision(); return ViewModel?.General.StatusMetricsIntervalSeconds ?? 3; } }
    private bool FollowActiveTerminalInExplorer { get { TrackRevision(); return ViewModel?.General.FollowActiveTerminalInExplorer ?? false; } }
    private bool CollapseGroupsByDefault { get { TrackRevision(); return ViewModel?.General.CollapseGroupsByDefault ?? false; } }
    private bool NotifyOnDisconnect { get { TrackRevision(); return ViewModel?.General.NotifyOnDisconnect ?? false; } }
    private bool SoundAlerts { get { TrackRevision(); return ViewModel?.General.SoundAlerts ?? false; } }
    private bool AutoReconnect { get { TrackRevision(); return ViewModel?.General.AutoReconnect ?? false; } }
    private decimal MaxRetries { get { TrackRevision(); return ViewModel?.General.MaxRetries ?? 3; } }
    private decimal ReconnectIntervalSeconds { get { TrackRevision(); return ViewModel?.General.ReconnectIntervalSeconds ?? 5; } }
    private bool PreserveOutputOnSshReconnect { get { TrackRevision(); return ViewModel?.General.PreserveOutputOnSshReconnect ?? false; } }

    private bool MasterPasswordAvailable { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.IsAvailable ?? false; } }
    private bool MasterPasswordEnabled { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.IsEnabled ?? false; } }
    private bool MasterPasswordLocked { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.IsLocked ?? false; } }
    private bool MasterPasswordUnlocked { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.IsUnlocked ?? false; } }
    private string MasterPasswordStatusText { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.StatusText ?? string.Empty; } }
    private bool ShowsQuickUnlock { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.ShowsQuickUnlock ?? false; } }
    private bool CanEnableQuickUnlock { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.CanEnableQuickUnlock ?? false; } }
    private bool CanDisableQuickUnlock { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.CanDisableQuickUnlock ?? false; } }
    private string QuickUnlockDescription { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.QuickUnlockDescription ?? string.Empty; } }
    private string QuickUnlockStatusText { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.QuickUnlockStatusText ?? string.Empty; } }
    private string MasterPasswordNotice { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.Notice ?? string.Empty; } }
    private decimal MasterPasswordAutoLockMinutes { get { TrackRevision(); return ViewModel?.General.MasterPasswordAutoLockMinutes ?? 0; } }
    private bool SystemLockSupported { get { TrackRevision(); return ViewModel?.MasterPasswordSettings.SystemLockSupported ?? false; } }
    private bool MasterPasswordLockOnSystemLock { get { TrackRevision(); return ViewModel?.General.MasterPasswordLockOnSystemLock ?? false; } }
    private bool RememberPasswords { get { TrackRevision(); return ViewModel?.General.RememberPasswords ?? false; } }
    private string ClearHistoryStatus { get { TrackRevision(); return ViewModel?.ClearHistoryStatus ?? string.Empty; } }

    private void OnLaunchAtStartupChanged(bool value) { if (ViewModel is { } vm) vm.General.LaunchAtStartup = value; }
    private void OnRestoreSessionsChanged(bool value) { if (ViewModel is { } vm) vm.General.RestoreSessionsOnStartup = value; }
    private void OnRestoreLayoutChanged(bool value) { if (ViewModel is { } vm) vm.General.RestoreLayoutOnStartup = value; }
    private void OnMinimizeToTrayChanged(bool value) { if (ViewModel is { } vm) vm.General.MinimizeToTray = value; }
    private void OnCheckUpdatesOnStartupChanged(bool value) { if (ViewModel is { } vm) vm.General.CheckUpdatesOnStartup = value; }
    private void OnAutoDownloadUpdatesChanged(bool value) { if (ViewModel is { } vm) vm.General.AutoDownloadUpdates = value; }
    private void OnNotifyUpdatesChanged(bool value) { if (ViewModel is { } vm) vm.Notifications.NotifyUpdates = value; }
    private void OnFeedUrlChanged(string value) { if (ViewModel is { } vm) vm.Notifications.FeedUrl = value; }
    private void OnFeedIntervalChanged(decimal value) { if (ViewModel is { } vm) vm.Notifications.FeedIntervalHours = (int)value; }
    private void OnAllowPromotionsChanged(bool value) { if (ViewModel is { } vm) vm.Notifications.AllowPromotions = value; }
    private void OnLanguageIndexChanged(int value) { if (ViewModel is { } vm) vm.LanguageIndex = value; }
    private void OnDefaultPortChanged(decimal value) { if (ViewModel is { } vm) vm.DefaultPort = (int)value; }
    private void OnConnectTimeoutChanged(decimal value) { if (ViewModel is { } vm) vm.General.ConnectTimeoutSeconds = (int)value; }
    private void OnKeepAliveChanged(decimal value) { if (ViewModel is { } vm) vm.General.KeepAliveSeconds = (int)value; }
    private void OnAntiIdleChanged(decimal value) { if (ViewModel is { } vm) vm.General.AntiIdleSeconds = (int)value; }
    private void OnSessionLoggingChanged(bool value) { if (ViewModel is { } vm) vm.General.SessionLogging = value; }
    private void OnLogRetentionDaysChanged(decimal value) { if (ViewModel is { } vm) vm.General.LogRetentionDays = (int)value; }
    private void OnConfirmBeforeCloseChanged(bool value) { if (ViewModel is { } vm) vm.General.ConfirmBeforeClose = value; }
    private void OnConfirmCloseConnectedTabChanged(bool value) { if (ViewModel is { } vm) vm.General.ConfirmCloseConnectedTab = value; }
    private void OnStatusMetricsIntervalChanged(decimal value) { if (ViewModel is { } vm) vm.General.StatusMetricsIntervalSeconds = (int)value; }
    private void OnFollowActiveTerminalChanged(bool value) { if (ViewModel is { } vm) vm.General.FollowActiveTerminalInExplorer = value; }
    private void OnCollapseGroupsChanged(bool value) { if (ViewModel is { } vm) vm.General.CollapseGroupsByDefault = value; }
    private void OnNotifyOnDisconnectChanged(bool value) { if (ViewModel is { } vm) vm.General.NotifyOnDisconnect = value; }
    private void OnSoundAlertsChanged(bool value) { if (ViewModel is { } vm) vm.General.SoundAlerts = value; }
    private void OnAutoReconnectChanged(bool value) { if (ViewModel is { } vm) vm.General.AutoReconnect = value; }
    private void OnMaxRetriesChanged(decimal value) { if (ViewModel is { } vm) vm.General.MaxRetries = (int)value; }
    private void OnReconnectIntervalChanged(decimal value) { if (ViewModel is { } vm) vm.General.ReconnectIntervalSeconds = (int)value; }
    private void OnPreserveOutputOnSshReconnectChanged(bool value) { if (ViewModel is { } vm) vm.General.PreserveOutputOnSshReconnect = value; }
    private void OnAutoLockMinutesChanged(decimal value) { if (ViewModel is { } vm) vm.General.MasterPasswordAutoLockMinutes = (int)value; }
    private void OnLockOnSystemLockChanged(bool value) { if (ViewModel is { } vm) vm.General.MasterPasswordLockOnSystemLock = value; }
    private void OnRememberPasswordsChanged(bool value) { if (ViewModel is { } vm) vm.General.RememberPasswords = value; }

    /// <summary>导出：先勾分类（敏感分类默认不勾），再选保存位置。</summary>
    private void HandleExportSettings() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        var transferVm = new SettingsTransferViewModel(SettingsTransferMode.Export, SettingsCategories.All);
        IReadOnlyList<string>? categories = await SettingsTransferView.ShowAsync(transferVm, OwnerSession);
        if (categories is not { Count: > 0 })
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("SetGeneral_ExportDialogTitle"),
            SuggestedFileName = "velashell-settings.json",
            InitialDirectory = initialDir,
            DefaultExtension = "json",
            Filters = [new FileDialogFilter("JSON", ["json"])],
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (file is null || string.IsNullOrEmpty(file.Path))
        {
            return;
        }
        try
        {
            await File.WriteAllTextAsync(file.Path, viewModel.BuildExportJson(categories));
            viewModel.ImportExportStatus = Strings.Format(
                "SetGeneral_ExportDone",
                file.Path,
                SettingsCategories.JoinLabels(SettingsCategories.All.Where(c => categories.Contains(c.Id))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            viewModel.ImportExportStatus = Strings.Format("SetGeneral_ExportFailed", ex.Message);
        }
    });

    /// <summary>导入：读文件、识别包含分类，再勾要覆盖的分类；只覆盖勾上的。</summary>
    private void HandleImportSettings() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("SetGeneral_ImportDialogTitle"),
            AllowMultiple = false,
            InitialDirectory = initialDir,
            Filters = [new FileDialogFilter("JSON", ["json"])],
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (files.Count == 0 || string.IsNullOrEmpty(files[0].Path))
        {
            return;
        }
        string path = files[0].Path;
        string json;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                viewModel.ImportExportStatus = Strings.Format("SetGeneral_ImportFailed", path);
                return;
            }
            if (info.Length > MaxImportBytes)
            {
                viewModel.ImportExportStatus = Strings.Format(
                    "SetGeneral_ImportTooLarge",
                    (info.Length / (1024.0 * 1024)).ToString("F1", CultureInfo.InvariantCulture),
                    (MaxImportBytes / (1024.0 * 1024)).ToString("F0", CultureInfo.InvariantCulture));
                return;
            }
            json = await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            viewModel.ImportExportStatus = Strings.Format("SetGeneral_ImportFailed", ex.Message);
            return;
        }

        if (SettingsViewModel.ParseImport(json) is not { } imported)
        {
            viewModel.ImportExportStatus = Strings.Get("SetGeneral_ImportInvalid");
            return;
        }
        var transferVm = new SettingsTransferViewModel(SettingsTransferMode.Import, imported.Categories, Path.GetFileName(path));
        IReadOnlyList<string>? categories = await SettingsTransferView.ShowAsync(transferVm, OwnerSession);
        if (categories is not { Count: > 0 })
        {
            return;
        }
        viewModel.ImportExportStatus = viewModel.ApplyImport(imported, categories).Describe();
    });

    /// <summary>清除历史前先弹确认框。</summary>
    private void HandleClearHistory() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("SetGeneral_ClearHistory"),
            Strings.Get("SetGeneral_ClearHistoryConfirm"),
            danger: true,
            owner: OwnerSession);
        if (confirmed)
        {
            ExecuteCommand(viewModel.ClearHistoryCommand);
        }
    });

    private void HandleMasterPasswordEnable() => OpenMasterPasswordDialog(MasterPasswordDialogMode.Enable);
    private void HandleMasterPasswordChange() => OpenMasterPasswordDialog(MasterPasswordDialogMode.Change);
    private void HandleMasterPasswordDisable() => OpenMasterPasswordDialog(MasterPasswordDialogMode.Disable);
    private void HandleQuickUnlockEnable() => OpenMasterPasswordDialog(MasterPasswordDialogMode.EnableQuickUnlock);

    private void HandleQuickUnlockDisable() => FireAndForget.Run(async () =>
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.MasterPasswordSettings.DisableQuickUnlockAsync();
        }
    });

    private void HandleMasterPasswordUnlock() => FireAndForget.Run(async () =>
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.MasterPasswordSettings.UnlockAsync();
        }
    });

    private void HandleMasterPasswordLockNow() => FireAndForget.Run(async () =>
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.MasterPasswordSettings.LockNowAsync();
        }
    });

    private void OpenMasterPasswordDialog(MasterPasswordDialogMode mode) => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel
            || viewModel.MasterPasswordSettings.CreateDialog(mode) is not { } dialogViewModel)
        {
            return;
        }
        _ = await MasterPasswordDialogView.ShowAsync(dialogViewModel, OwnerSession);
        await viewModel.MasterPasswordSettings.AfterDialogAsync(dialogViewModel);
    });

    private static string FormatLanguageAutonym(string cultureCode)
    {
        try
        {
            return CultureInfo.GetCultureInfo(cultureCode).NativeName;
        }
        catch (CultureNotFoundException)
        {
            return cultureCode;
        }
    }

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
