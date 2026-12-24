using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
using VelaShell.Core.Import;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// 资源管理器发起的批量操作与导入导出(#571):弹哪个对话框、做完刷新什么、怎么告诉用户。
/// </summary>
internal sealed class SessionTreeActions(
    WowUIDesktopSession? owner,
    MainWindowViewModel viewModel,
    IServiceProvider services)
{
    /// <summary>一次打开超过这么多条连接时先确认。</summary>
    public const int OpenManyConfirmThreshold = 10;

    /// <summary>导入文件的大小上限(16 MiB)。</summary>
    private const long MaxImportBytes = 16L * 1024 * 1024;

    /// <summary>导入完成后的说明里最多列几条提示。</summary>
    private const int MaxListedWarnings = 15;

    private WowUIDesktopSession? EffectiveOwner => owner ?? VelaUiHost.MainSession;

    /// <summary>把会话树的各个请求接到对应的流程上。</summary>
    public void Attach(SessionTreeViewModel tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        tree.OpenManyRequested += profiles => FireAndForget.Run(() => OpenManyAsync(profiles));
        tree.OpenManyInSyncChannelRequested += profiles => FireAndForget.Run(() => OpenManyInSyncChannelAsync(profiles));
        tree.BatchEditRequested += profiles => FireAndForget.Run(() => BatchEditAsync(profiles));
        tree.ExportRequested += request => FireAndForget.Run(() => ExportAsync(request));
        tree.ImportFileRequested += target => FireAndForget.Run(() => ImportFileAsync(target));
        tree.CsvTemplateRequested += () => FireAndForget.Run(SaveCsvTemplateAsync);
        tree.ConfirmDeleteSessions = message => MessageDialog.ConfirmAsync(
            Strings.Get("Tree_DeleteSelectedTitle"),
            message,
            Strings.Delete,
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true,
            owner: EffectiveOwner);
    }

    /// <summary>整组打开 / 多选打开:条数多时先确认,再按限定的并发度依次连。</summary>
    internal async Task OpenManyAsync(IReadOnlyList<SessionProfile> profiles)
    {
        bool confirmed = await ConfirmOpenManyAsync(profiles.Count);
        if (profiles.Count == 0 || !confirmed)
        {
            return;
        }
        await viewModel.OpenProfilesAsync(profiles);
    }

    /// <summary>整组 / 多选打开并拉进同一个同步输入频道。</summary>
    internal async Task OpenManyInSyncChannelAsync(IReadOnlyList<SessionProfile> profiles)
    {
        bool confirmed = await ConfirmOpenManyAsync(profiles.Count);
        if (profiles.Count == 0 || !confirmed)
        {
            return;
        }
        await viewModel.OpenProfilesInSyncChannelAsync(profiles);
    }

    private async Task<bool> ConfirmOpenManyAsync(int count)
    {
        if (count <= OpenManyConfirmThreshold)
        {
            return true;
        }
        return await MessageDialog.ConfirmAsync(
            Strings.Get("Tree_OpenManyTitle"),
            Strings.Format("Tree_OpenManyConfirm", count),
            Strings.Get("Tree_OpenManyAction"),
            Strings.Cancel,
            owner: EffectiveOwner);
    }

    private async Task BatchEditAsync(IReadOnlyList<SessionProfile> profiles)
    {
        if (services.GetService<ISessionRepository>() is not { } repository)
        {
            return;
        }
        List<SessionProfile> all = await repository.GetAllSessionsAsync();
        List<SharedCredential> credentials = [];
        if (services.GetService<ISharedCredentialRepository>() is { } shared)
        {
            credentials = await shared.GetAllAsync();
        }
        HashSet<Guid> ids = [.. profiles.Select(static p => p.Id)];
        List<SessionProfile> targets = [.. all.Where(p => ids.Contains(p.Id))];
        if (targets.Count == 0)
        {
            return;
        }
        var editor = new SessionBatchEditViewModel(targets, all, credentials, repository);
        SessionBatchEditOutcome? outcome = await SessionBatchEditView.ShowAsync(editor, EffectiveOwner);
        if (outcome is not null || editor.HasWritten)
        {
            await viewModel.RefreshSessionTreeAsync();
        }
        if (outcome is null)
        {
            return;
        }
        List<string> parts = [Strings.Format("BatchEdit_DoneFmt", outcome.Changed)];
        if (outcome.AuthSkipped > 0)
        {
            parts.Add(Strings.Format("BatchEdit_PreviewAuthSkippedFmt", outcome.AuthSkipped));
        }
        if (outcome.JumpHostSkipped > 0)
        {
            parts.Add(Strings.Format("BatchEdit_PreviewJumpSkippedFmt", outcome.JumpHostSkipped));
        }
        string message = string.Join(Strings.Get("BatchEdit_PreviewSeparator"), parts);
        if (outcome.AuthSkipped > 0 || outcome.JumpHostSkipped > 0)
        {
            viewModel.Toasts.Warning(message);
        }
        else
        {
            viewModel.Toasts.Info(message);
        }
    }

    private async Task ExportAsync(SessionExportRequest request)
    {
        if ((request.ProfileIds.Count == 0 && request.GroupId is null && !request.ExportAll)
            || services.GetService<ISessionArchiveService>() is not { } archive)
        {
            return;
        }
        SessionExportResult? result = await SessionExportView.ShowAsync(
            new SessionExportViewModel(archive, request),
            EffectiveOwner);
        if (result is null)
        {
            return;
        }
        string file = Path.GetFileName(result.Path);
        viewModel.Toasts.Info(result.Format == SessionFileFormat.Csv
            ? Strings.Format("SessExport_DoneCsv", result.SessionCount, file)
            : result.Format == SessionFileFormat.SshConfig
                ? Strings.Format("SessExport_DoneSshConfig", result.SessionCount, file)
                : result.SecretsIncluded
                    ? Strings.Format("SessExport_DoneWithSecrets", result.SessionCount, file)
                    : Strings.Format("SessExport_Done", result.SessionCount, file));
    }

    private async Task ImportFileAsync(Guid? targetGroupId)
    {
        if (services.GetService<ISessionArchiveService>() is not { } archive)
        {
            return;
        }
        string? startDir = await StorageDefaults.DownloadsDirectoryAsync();
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(
            new OpenFileDialogOptions
            {
                Title = Strings.Get("SessImport_PickTitle"),
                AllowMultiple = false,
                InitialDirectory = startDir,
                OwnerWindowHandle = EffectiveOwner?.Window.NativeWindowHandle ?? 0,
                Filters =
                [
                    new FileDialogFilter(Strings.Get("SessFile_AnyType"), ["json", "csv", "tsv", "txt"]),
                    new FileDialogFilter(Strings.Get("SessFile_JsonType"), ["json"]),
                    new FileDialogFilter(Strings.Get("SessFile_CsvType"), ["csv", "tsv", "txt"]),
                ],
            });
        if (files.Count == 0 || string.IsNullOrEmpty(files[0].Path))
        {
            return;
        }
        string path = files[0].Path;

        SessionImportDocument document;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxImportBytes)
            {
                await ShowImportProblemAsync(Strings.Format(
                    "SessImport_TooLarge",
                    (info.Length / (1024.0 * 1024)).ToString("F1"),
                    MaxImportBytes / (1024 * 1024)));
                return;
            }
            byte[] rawBytes = await File.ReadAllBytesAsync(path);
            document = archive.Parse(path, rawBytes);
        }
        catch (SessionFileFormatException ex)
        {
            await ShowImportProblemAsync(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ShowImportProblemAsync(Strings.Format("SessImport_ReadFailed", ex.Message));
            return;
        }
        if (document.Candidates.Count == 0 && document.Groups.Count == 0)
        {
            await ShowImportProblemAsync(Strings.Get("SessImport_Empty"));
            return;
        }

        await WarnIfImportingWhileLockedAsync(services, viewModel);
        var importer = new SessionFileImportViewModel(archive, document, targetGroupId);
        SessionFileImportOutcome? outcome = await SessionFileImportView.ShowAsync(importer, EffectiveOwner);
        if (outcome is not null || importer.HasWritten)
        {
            await viewModel.RefreshSessionTreeAsync();
        }
        if (outcome is null)
        {
            return;
        }
        string summary = Strings.Format("SessImport_DoneFmt", outcome.Created, outcome.Updated, outcome.Skipped);
        if (outcome.GroupsCreated > 0)
        {
            summary += Environment.NewLine + Strings.Format("SessImport_GroupCountFmt", outcome.GroupsCreated);
        }
        if (outcome.Warnings.Count == 0)
        {
            viewModel.Toasts.Info(summary);
            return;
        }
        IEnumerable<string> listed = outcome.Warnings.Take(MaxListedWarnings);
        string more = outcome.Warnings.Count > MaxListedWarnings
            ? Environment.NewLine + Strings.Format("SessImport_MoreWarnings", outcome.Warnings.Count - MaxListedWarnings)
            : string.Empty;
        await MessageDialog.ShowMessageAsync(
            Strings.Get("SessImport_DoneTitle"),
            summary + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, listed) + more,
            MessageDialogKind.Warning,
            owner: EffectiveOwner);
    }

    private async Task SaveCsvTemplateAsync()
    {
        if (services.GetService<ISessionArchiveService>() is not { } archive)
        {
            return;
        }
        string? startDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(
            new SaveFileDialogOptions
            {
                Title = Strings.Get("Tree_SaveCsvTemplate"),
                SuggestedFileName = "velashell-connections-template.csv",
                InitialDirectory = startDir,
                DefaultExtension = "csv",
                OwnerWindowHandle = EffectiveOwner?.Window.NativeWindowHandle ?? 0,
                Filters = [new FileDialogFilter(Strings.Get("SessFile_CsvType"), ["csv"])],
            });
        if (file is null || string.IsNullOrEmpty(file.Path))
        {
            return;
        }
        try
        {
            await File.WriteAllBytesAsync(file.Path, archive.CreateCsvTemplate());
            viewModel.Toasts.Info(Strings.Format("SessExport_TemplateSaved", Path.GetFileName(file.Path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            viewModel.Toasts.Error(Strings.Format("SessExport_Failed", ex.Message));
        }
    }

    private Task ShowImportProblemAsync(string message) =>
        MessageDialog.ShowMessageAsync(Strings.Get("SessImport_Title"), message, MessageDialogKind.Error, owner: EffectiveOwner);

    /// <summary>主密码锁着:导入前提示解锁。</summary>
    internal static async Task WarnIfImportingWhileLockedAsync(IServiceProvider services, MainWindowViewModel viewModel)
    {
        if (services.GetService<IMasterPasswordGate>() is not { } masterPassword)
        {
            return;
        }
        bool isLocked = await masterPassword.IsLockedAsync();
        if (!isLocked)
        {
            return;
        }
        bool unlocked = await masterPassword.EnsureUnlockedAsync(interactive: true);
        if (!unlocked)
        {
            viewModel.Toasts.Warning(Strings.Get("MasterPassword_ImportWhileLocked"));
        }
    }
}
