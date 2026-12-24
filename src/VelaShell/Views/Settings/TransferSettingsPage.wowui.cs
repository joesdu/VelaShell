using System.Collections.Specialized;
using System.ComponentModel;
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

/// <summary>文件传输设置页：下载目录、外部编辑器、远程编辑、并发数、冲突策略、断点续传、带宽限制、ZMODEM 与传输日志。</summary>
public partial class TransferSettingsPage
{
    /// <summary>初始化文件传输设置页。</summary>
    public TransferSettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化文件传输设置页。</summary>
    public TransferSettingsPage(SettingsViewModel viewModel)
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
        npcTargets.Add(viewModel.Transfer);
    }

    private static string PageTitle => L("SetTransfer_Title");
    private static string PageSubtitle => L("SetTransfer_Subtitle");
    private static string DefaultPathsSectionTitle => L("SetTransfer_SectionDefaultPaths");
    private static string DownloadDirLabel => L("SetTransfer_DownloadDir");
    private static string DownloadDirDesc => L("SetTransfer_DownloadDirDesc");
    private static string DefaultEditorLabel => L("SetTransfer_DefaultEditor");
    private static string DefaultEditorDesc => L("SetTransfer_DefaultEditorDesc");
    private static string BrowseLabel => L("SetTransfer_Browse");
    private static string RemoteEditSectionTitle => L("SetTransfer_SectionRemoteEdit");
    private static string DoubleClickActionLabel => L("SetTransfer_DoubleClickAction");
    private static string DoubleClickActionDesc => L("SetTransfer_DoubleClickActionDesc");
    private static string AutoUploadOnEditLabel => L("SetTransfer_AutoUploadOnEdit");
    private static string AutoUploadOnEditDesc => L("SetTransfer_AutoUploadOnEditDesc");
    private static string BehaviorSectionTitle => L("SetTransfer_SectionBehavior");
    private static string MaxConcurrentLabel => L("SetTransfer_MaxConcurrent");
    private static string MaxConcurrentDesc => L("SetTransfer_MaxConcurrentDesc");
    private static string PreserveTimestampsLabel => L("SetTransfer_PreserveTimestamps");
    private static string FsyncAfterUploadLabel => L("SetTransfer_FsyncAfterUpload");
    private static string FsyncAfterUploadDesc => L("SetTransfer_FsyncAfterUploadDesc");
    private static string NotifyOnCompleteLabel => L("SetTransfer_NotifyOnComplete");
    private static string NotifyOnCompleteDesc => L("SetTransfer_NotifyOnCompleteDesc");
    private static string ConflictSectionTitle => L("SetTransfer_SectionConflict");
    private static string FileExistsLabel => L("SetTransfer_FileExists");
    private static string FileExistsDesc => L("SetTransfer_FileExistsDesc");
    private static string ShowHiddenFilesLabel => L("ShowHiddenFiles");
    private static string ShowHiddenDesc => L("SetTransfer_ShowHiddenDesc");
    private static string FastRecursiveDeleteLabel => L("SetTransfer_FastRecursiveDelete");
    private static string FastRecursiveDeleteDesc => L("SetTransfer_FastRecursiveDeleteDesc");
    private static string ResumeLabel => L("SetTransfer_Resume");
    private static string ResumeDesc => L("SetTransfer_ResumeDesc");
    private static string AutoCleanTempLabel => L("SetTransfer_AutoCleanTemp");
    private static string AutoCleanTempDesc => L("SetTransfer_AutoCleanTempDesc");
    private static string MaxRetriesLabel => L("SetTransfer_MaxRetries");
    private static string MaxRetriesDesc => L("SetTransfer_MaxRetriesDesc");
    private static string BandwidthSectionTitle => L("SetTransfer_SectionBandwidth");
    private static string BandwidthEnableLabel => L("SetTransfer_BandwidthEnable");
    private static string BandwidthEnableDesc => L("SetTransfer_BandwidthEnableDesc");
    private static string UploadLimitLabel => L("SetTransfer_UploadLimit");
    private static string DownloadLimitLabel => L("SetTransfer_DownloadLimit");
    private static string ZeroUnlimitedDesc => L("SetTransfer_ZeroUnlimited");
    private static string ZModemSectionTitle => L("SetTransfer_SectionZModem");
    private static string ZModemEnableLabel => L("SetTransfer_ZModemEnable");
    private static string ZModemEnableDesc => L("SetTransfer_ZModemEnableDesc");
    private static string ZModemEscapeCtrlLabel => L("SetTransfer_ZModemEscapeCtrl");
    private static string ZModemEscapeCtrlDesc => L("SetTransfer_ZModemEscapeCtrlDesc");
    private static string LoggingSectionTitle => L("SetTransfer_SectionLogging");
    private static string TransferLoggingLabel => L("SetTransfer_TransferLogging");
    private static string TransferLoggingDesc => L("SetTransfer_TransferLoggingDesc");
    private static string LogRetentionDaysLabel => L("SetTransfer_LogRetentionDays");
    private static string LogRetentionDaysDesc => L("SetTransfer_LogRetentionDaysDesc");
    private static string LogDirectoryLabel => L("SetTransfer_LogDirectory");

    private static string DownloadsPathPlaceholder => UserPathResolver.Downloads;

    private string LocalDownloadDirectory { get { TrackRevision(); return ViewModel?.Transfer.LocalDownloadDirectory ?? string.Empty; } }
    private string DefaultEditorPath { get { TrackRevision(); return ViewModel?.Transfer.DefaultEditorPath ?? string.Empty; } }
    private int DoubleClickActionIndex { get { TrackRevision(); return ViewModel?.DoubleClickActionIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> DoubleClickActionOptions =>
    [
        new(0, L("SetTransfer_DoubleClickSystem")),
        new(1, L("SetTransfer_DoubleClickBuiltin")),
        new(2, L("SetTransfer_DoubleClickEditor"))
    ];

    private bool AutoUploadOnEdit { get { TrackRevision(); return ViewModel?.Transfer.AutoUploadOnEdit ?? false; } }
    private decimal MaxConcurrentTransfers { get { TrackRevision(); return ViewModel?.Transfer.MaxConcurrentTransfers ?? 3; } }
    private bool PreserveTimestamps { get { TrackRevision(); return ViewModel?.Transfer.PreserveTimestamps ?? true; } }
    private bool FsyncAfterUpload { get { TrackRevision(); return ViewModel?.Transfer.FsyncAfterUpload ?? false; } }
    private bool NotifyOnComplete { get { TrackRevision(); return ViewModel?.Transfer.NotifyOnComplete ?? true; } }

    private int ConflictPolicyIndex { get { TrackRevision(); return ViewModel?.ConflictPolicyIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> ConflictPolicyOptions =>
    [
        new(0, L("SetTransfer_ConflictAsk")),
        new(1, L("SetTransfer_ConflictOverwrite")),
        new(2, L("SetTransfer_ConflictSkip")),
        new(3, L("Rename"))
    ];

    private bool ShowHiddenFiles { get { TrackRevision(); return ViewModel?.Transfer.ShowHiddenFiles ?? false; } }
    private bool UseRecursiveDeleteCommand { get { TrackRevision(); return ViewModel?.Transfer.UseRecursiveDeleteCommand ?? false; } }
    private bool ResumeEnabled { get { TrackRevision(); return ViewModel?.Transfer.ResumeEnabled ?? true; } }
    private bool AutoCleanTempFiles { get { TrackRevision(); return ViewModel?.Transfer.AutoCleanTempFiles ?? true; } }
    private decimal TransferMaxRetries { get { TrackRevision(); return ViewModel?.Transfer.TransferMaxRetries ?? 0; } }
    private bool BandwidthLimitEnabled { get { TrackRevision(); return ViewModel?.Transfer.BandwidthLimitEnabled ?? false; } }
    private decimal UploadLimitMBps { get { TrackRevision(); return ViewModel?.Transfer.UploadLimitMBps ?? 0; } }
    private decimal DownloadLimitMBps { get { TrackRevision(); return ViewModel?.Transfer.DownloadLimitMBps ?? 0; } }
    private bool ZModemEnabled { get { TrackRevision(); return ViewModel?.Transfer.ZModemEnabled ?? false; } }
    private bool ZModemEscapeAllControl { get { TrackRevision(); return ViewModel?.Transfer.ZModemEscapeAllControl ?? false; } }
    private bool TransferLogging { get { TrackRevision(); return ViewModel?.Transfer.TransferLogging ?? false; } }
    private decimal TransferLogRetentionDays { get { TrackRevision(); return ViewModel?.Transfer.TransferLogRetentionDays ?? 30; } }
    private string LogDirectory { get { TrackRevision(); return ViewModel?.Transfer.LogDirectory ?? string.Empty; } }

    private void OnLocalDownloadDirectoryChanged(string value) { if (ViewModel is { } vm) vm.Transfer.LocalDownloadDirectory = value; }
    private void OnDefaultEditorPathChanged(string value) { if (ViewModel is { } vm) vm.Transfer.DefaultEditorPath = value; }
    private void OnDoubleClickActionChanged(int value) { if (ViewModel is { } vm) vm.DoubleClickActionIndex = value; }
    private void OnAutoUploadOnEditChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.AutoUploadOnEdit = value; }
    private void OnMaxConcurrentTransfersChanged(decimal value) { if (ViewModel is { } vm) vm.Transfer.MaxConcurrentTransfers = (int)value; }
    private void OnPreserveTimestampsChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.PreserveTimestamps = value; }
    private void OnFsyncAfterUploadChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.FsyncAfterUpload = value; }
    private void OnNotifyOnCompleteChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.NotifyOnComplete = value; }
    private void OnConflictPolicyChanged(int value) { if (ViewModel is { } vm) vm.ConflictPolicyIndex = value; }
    private void OnShowHiddenFilesChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.ShowHiddenFiles = value; }
    private void OnUseRecursiveDeleteChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.UseRecursiveDeleteCommand = value; }
    private void OnResumeEnabledChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.ResumeEnabled = value; }
    private void OnAutoCleanTempFilesChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.AutoCleanTempFiles = value; }
    private void OnTransferMaxRetriesChanged(decimal value) { if (ViewModel is { } vm) vm.Transfer.TransferMaxRetries = (int)value; }
    private void OnBandwidthLimitEnabledChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.BandwidthLimitEnabled = value; }
    private void OnUploadLimitChanged(decimal value) { if (ViewModel is { } vm) vm.Transfer.UploadLimitMBps = (int)value; }
    private void OnDownloadLimitChanged(decimal value) { if (ViewModel is { } vm) vm.Transfer.DownloadLimitMBps = (int)value; }
    private void OnZModemEnabledChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.ZModemEnabled = value; }
    private void OnZModemEscapeAllControlChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.ZModemEscapeAllControl = value; }
    private void OnTransferLoggingChanged(bool value) { if (ViewModel is { } vm) vm.Transfer.TransferLogging = value; }
    private void OnTransferLogRetentionDaysChanged(decimal value) { if (ViewModel is { } vm) vm.Transfer.TransferLogRetentionDays = (int)value; }
    private void OnLogDirectoryChanged(string value) { if (ViewModel is { } vm) vm.Transfer.LogDirectory = value; }

    private void HandleBrowseDownloadDir() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        string? startDir = StorageDefaults.ExistingDirectory(UserPathResolver.ResolveOrDownloads(viewModel.Transfer.LocalDownloadDirectory))
                           ?? StorageDefaults.HomeDirectory();
        IReadOnlyList<string> folders = await VelaUiHost.FileDialogs.ShowOpenFolderDialogAsync(new OpenFolderDialogOptions
        {
            Title = Strings.Get("SelectDownloadFolder"),
            AllowMultiple = false,
            InitialDirectory = startDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (folders.Count > 0 && !string.IsNullOrEmpty(folders[0]))
        {
            viewModel.Transfer.LocalDownloadDirectory = folders[0];
            viewModel.RaisePropertyChangedForTransfer();
            BumpRevision();
        }
    });

    private void HandleBrowseEditor() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        string? currentDir = Path.GetDirectoryName(viewModel.Transfer.DefaultEditorPath);
        string? startDir = StorageDefaults.ExistingDirectory(currentDir)
                           ?? StorageDefaults.ExistingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var options = new OpenFileDialogOptions
        {
            Title = Strings.Get("SetTransfer_SelectEditorTitle"),
            AllowMultiple = false,
            InitialDirectory = startDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        };
        if (OperatingSystem.IsWindows())
        {
            options.Filters = [new FileDialogFilter(Strings.Get("SetTransfer_ExecutableFilter"), ["exe", "bat", "cmd"])];
        }
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(options);
        if (files.Count > 0 && !string.IsNullOrEmpty(files[0].Path))
        {
            viewModel.Transfer.DefaultEditorPath = files[0].Path;
            viewModel.RaisePropertyChangedForTransfer();
            BumpRevision();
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
