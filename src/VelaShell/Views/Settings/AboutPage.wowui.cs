using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>关于页：展示应用版本、系统与框架元数据、检查/修复更新、更新日志、诊断包导出、开源依赖与贡献者。</summary>
public partial class AboutPage
{
    internal sealed record DependencyRow(string Key, string Name, string License, string Url, string LicenseUrl);
    internal sealed record ContributorRow(string Handle, string Display, string Initial, string Url, bool HasAvatar, string AvatarUri);

    private bool _showingChangelog;
    private bool _exportingDiagnostics;

    /// <summary>初始化关于页。</summary>
    public AboutPage()
    {
    }

    /// <summary>以指定视图模型初始化关于页。</summary>
    public AboutPage(SettingsViewModel viewModel)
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
        foreach (ContributorViewModel contributor in viewModel.Contributors)
        {
            npcTargets.Add(contributor);
        }
    }

    private static string PageTitle => L("SetAbout_Title");
    private static string PageSubtitle => L("SetAbout_Subtitle");
    private static string InDevelopmentLabel => L("SetAbout_InDevelopment");
    private static string SystemInfoTitle => L("SetAbout_SystemInfo");
    private static string FrameworkLabel => L("SetAbout_Framework");
    private static string RuntimeLabel => L("SetAbout_Runtime");
    private static string SshLibraryLabel => L("SetAbout_SshLibrary");
    private static string OperatingSystemLabel => L("SetAbout_OperatingSystem");
    private static string ConfigPathLabel => L("SetAbout_ConfigPath");
    private static string CheckUpdatesLabel => L("SetAbout_CheckUpdates");
    private static string RestartToUpdateLabel => L("SetAbout_RestartToUpdate");
    private static string ChangelogLabel => L("SetAbout_Changelog");
    private static string ChangelogTip => L("SetAbout_ChangelogTip");
    private static string RepairUpdateLabel => L("SetAbout_RepairUpdate");
    private static string RepairUpdateTip => L("SetAbout_RepairUpdateTip");
    private static string OpenLogsLabel => L("SetAbout_OpenLogs");
    private static string ExportDiagnosticsLabel => L("SetAbout_ExportDiagnostics");
    private static string ExportDiagnosticsTip => L("SetAbout_ExportDiagnosticsTip");
    private static string StoreWarningLabel => L("SetAbout_StoreWarning");
    private static string StoreInstallLabel => L("SetAbout_StoreInstall");
    private static string OpenSourceDepsTitle => L("SetAbout_OpenSourceDeps");
    private static string OpenSourceDepsDesc => L("SetAbout_OpenSourceDepsDesc");
    private static string ViewLicenseTip => L("SetAbout_ViewLicense");
    private static string ContributorsTitle => L("SetAbout_Contributors");
    private static string ContributorsDesc => L("SetAbout_ContributorsDesc");
    private static string Tagline => L("SetAbout_Tagline");
    private static string Copyright => L("SetAbout_Copyright");
    private static string LicenseNotice => L("SetAbout_LicenseNotice");
    private static string FreeNotice => L("SetAbout_FreeNotice");

    private string AppVersion { get { TrackRevision(); return ViewModel?.AppVersion ?? string.Empty; } }
    private static string AboutFramework => SettingsViewModel.AboutFramework;
    private static string AboutRuntime => SettingsViewModel.AboutRuntime;
    private static string AboutSshLibrary => SettingsViewModel.AboutSshLibrary;
    private static string AboutOs => SettingsViewModel.AboutOs;
    private static string AboutConfigPath => SettingsViewModel.AboutConfigPath;

    private bool ShowStoreCheck { get { TrackRevision(); return ViewModel?.ShowStoreCheck ?? false; } }
    private bool ShowInAppUpdateControls { get { TrackRevision(); return ViewModel?.ShowInAppUpdateControls ?? true; } }
    private bool IsUpdating { get { TrackRevision(); return ViewModel?.IsUpdating ?? false; } }
    private bool UpdateReady { get { TrackRevision(); return ViewModel?.UpdateReady ?? false; } }
    private bool StoreUpdateAvailable { get { TrackRevision(); return ViewModel?.StoreUpdateAvailable ?? false; } }
    private string UpdateStatus { get { TrackRevision(); return ViewModel?.UpdateStatus ?? string.Empty; } }
    private string DiagnosticsStatus { get { TrackRevision(); return ViewModel?.DiagnosticsStatus ?? string.Empty; } }
    private bool IsExportingDiagnostics { get { TrackRevision(); return _exportingDiagnostics; } }

    internal IReadOnlyList<DependencyRow> DependencyRows
    {
        get
        {
            DependencyInfo[] deps = ViewModel?.AboutDependencies ?? [];
            var rows = new DependencyRow[deps.Length];
            for (int i = 0; i < deps.Length; i++)
            {
                DependencyInfo dep = deps[i];
                rows[i] = new DependencyRow(dep.Name, dep.Name, dep.License, dep.Url, dep.LicenseUrl);
            }
            return rows;
        }
    }

    internal IReadOnlyList<ContributorRow> ContributorRows
    {
        get
        {
            TrackRevision();
            ContributorViewModel[] contributors = ViewModel?.Contributors ?? [];
            RenderFramePipeline? pipeline = MountedArena is { } arena
                ? NodeImageBinding.TryGetPipeline(arena) ?? OwnerSession?.Pipeline
                : OwnerSession?.Pipeline;
            var rows = new ContributorRow[contributors.Length];
            for (int i = 0; i < contributors.Length; i++)
            {
                ContributorViewModel c = contributors[i];
                if (c.Avatar is { } avatar && pipeline is not null)
                {
                    pipeline.Images.Register(c.AvatarKey, avatar);
                }
                rows[i] = new ContributorRow(
                    c.Handle,
                    c.Display,
                    c.Initial,
                    c.Url,
                    c.HasAvatar,
                    c.HasAvatar ? $"velashell://contributor/{c.Handle}" : string.Empty);
            }
            return rows;
        }
    }

    private void HandleStoreCheck() => RunStoreUpdate(install: false);
    private void HandleStoreInstall() => RunStoreUpdate(install: true);
    private void HandleCheckUpdates() => ExecuteCommand(ViewModel?.CheckUpdatesCommand);
    private void HandleRestartToUpdate() => ExecuteCommand(ViewModel?.RestartToUpdateCommand);
    private void HandleRepairUpdate() => ExecuteCommand(ViewModel?.RepairUpdateCommand);
    private void HandleOpenLogs() => ExecuteCommand(ViewModel?.OpenLogsDirectoryCommand);
    private static void OpenExternalUrl(string url) => _ = VelaUiHost.TryOpenExternalUrl(url);

    private void RunStoreUpdate(bool install)
    {
        if (ViewModel is { } vm && StoreUpdateService.Current is { } store)
        {
            nint owner = OwnerSession?.Window.NativeWindowHandle ?? 0;
            FireAndForget.Run(() => vm.RunStoreUpdateAsync(store, owner, install));
        }
    }

    private void HandleChangelog() => FireAndForget.Run(async () =>
    {
        if (VelaUiHost.Services?.GetService<IReleaseNotesSource>() is { } source)
        {
            await ShowChangelogAsync(source);
        }
    });

    internal async Task ShowChangelogAsync(IReleaseNotesSource source)
    {
        if (_showingChangelog)
        {
            return;
        }
        _showingChangelog = true;
        try
        {
            if (ViewModel is { } updates)
            {
                await ReleaseNotesDialog.ShowAsync(source, updates, OwnerSession);
            }
            else
            {
                await ReleaseNotesDialog.ShowAsync(source, OwnerSession);
            }
        }
        finally
        {
            _showingChangelog = false;
        }
    }

    private void HandleExportDiagnostics() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel || _exportingDiagnostics)
        {
            return;
        }
        IReadOnlyList<DiagnosticLogOption> availableOptions = await viewModel.FindDiagnosticLogOptionsAsync();
        var pickerVm = new DiagnosticExportViewModel(availableOptions);
        IReadOnlyList<DiagnosticLogOption>? optional = await DiagnosticExportView.ShowAsync(pickerVm, OwnerSession);
        if (optional is null)
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("SetAbout_ExportDiagnosticsDialogTitle"),
            SuggestedFileName = $"velashell-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            InitialDirectory = initialDir,
            DefaultExtension = "zip",
            Filters = [new FileDialogFilter("ZIP", ["zip"])],
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (file is null || string.IsNullOrEmpty(file.Path))
        {
            return;
        }
        await ExportDiagnosticsToAsync(viewModel, file.Path, optional);
    });

    /// <summary>执行诊断包导出并更新状态回显（便于测试直接调用）。</summary>
    internal async Task ExportDiagnosticsToAsync(
        SettingsViewModel viewModel,
        string path,
        IReadOnlyList<DiagnosticLogOption> optional)
    {
        viewModel.DiagnosticsStatus = string.Empty;
        _exportingDiagnostics = true;
        BumpRevision();
        try
        {
            DiagnosticBundleResult result = await viewModel.ExportDiagnosticsAsync(path, optional);
            viewModel.DiagnosticsStatus = Strings.Format("SetAbout_ExportDiagnosticsDone", path, result.LogFiles);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            viewModel.DiagnosticsStatus = Strings.Format("SetAbout_ExportDiagnosticsFailed", ex.Message);
        }
        finally
        {
            _exportingDiagnostics = false;
            BumpRevision();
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
