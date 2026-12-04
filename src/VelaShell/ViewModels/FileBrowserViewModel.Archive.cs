using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Archives;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Services;

namespace VelaShell.ViewModels;

/// <summary>「解压到」的三种落点,与资源管理器的解压菜单对应。</summary>
public enum ArchiveExtractTarget
{
    /// <summary>解压到压缩包所在的文件夹。</summary>
    Here,

    /// <summary>解压到压缩包旁边、以它的名字(去掉后缀)命名的文件夹。</summary>
    NamedFolder,

    /// <summary>解压到用户填的目录。</summary>
    Chosen,
}

/// <summary>
/// 远端压缩 / 解压(右键菜单的「压缩为」「解压到」):命令在服务器上跑(<see cref="IRemoteArchiveService" />),字节不经过本机。
/// </summary>
/// <remarks>
/// 只在有 SSH exec 通道的面板上出现(<see cref="CanUseArchive" />):FTP、插件协议、纯 SFTP 账号没有地方跑命令。
/// 进行中复用删除的忙碌遮罩与「取消」按钮 —— 远端一条命令跑完才返回,中途没有可数的进度,只给一个不确定态。
/// </remarks>
public partial class FileBrowserViewModel
{
    /// <summary>远端压缩 / 解压的服务;由宿主在 SSH 会话的面板上挂(FTP 与插件协议的面板不挂)。</summary>
    public IRemoteArchiveService? ArchiveService
    {
        get;
        set
        {
            field = value;
            this.RaisePropertyChanged(nameof(CanUseArchive));
        }
    }

    /// <summary>右键菜单里的「压缩为」「解压到」是否出现:要有服务,且这个会话有 SSH 连接。</summary>
    public bool CanUseArchive => ArchiveService?.IsAvailable(_sessionId) == true;

    /// <summary>压缩为 ZIP;参数是右键所指的那一行(作用对象是整个选区,见 <see cref="SelectionOrRow" />)。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? CompressZipCommand { get; private set; }

    /// <summary>压缩为 TAR(只归档)。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? CompressTarCommand { get; private set; }

    /// <summary>压缩为 TAR.GZ。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? CompressTarGzCommand { get; private set; }

    /// <summary>压缩为 TAR.ZST(服务器上要有 <c>zstd</c>)。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? CompressTarZstCommand { get; private set; }
    /// <summary>解压到当前文件夹(压缩包所在的文件夹)。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? ExtractHereCommand { get; private set; }

    /// <summary>解压到以压缩包名命名的文件夹。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? ExtractToNamedFolderCommand { get; private set; }

    /// <summary>解压到指定目录(弹窗输入)。</summary>
    public ReactiveCommand<RemoteFileInfoViewModel?, RxVoid>? ExtractToCommand { get; private set; }

    /// <summary>
    /// 由视图设置:远端缺工具时提示安装。参数 = 缺的工具名、对应的安装命令(认不出包管理器时为 null)。
    /// </summary>
    public Func<string, string?, Task>? ShowArchiveToolMissing { get; set; }

    /// <summary>由视图设置:压缩包已存在时问要不要替换(参数 = 提示消息) → true 表示替换。没设时直接替换。</summary>
    public Func<string, Task<bool>>? ConfirmReplaceArchive { get; set; }

    /// <summary>由视图设置:「压缩为」弹窗(名字或路径 + 可选的密码)。没设时退回 <see cref="PromptForText" />,不加密。</summary>
    public Func<ArchiveCompressPrompt, Task<ArchiveCompressAnswer?>>? PromptCompress { get; set; }

    /// <summary>由视图设置:解压时问密码;返回 null 表示用户取消(跳过这个包)。没设时有密码的包按失败报。</summary>
    public Func<ArchivePasswordPrompt, Task<string?>>? PromptArchivePassword { get; set; }

    /// <summary>
    /// 解压到已存在的文件夹、遇到同名文件时问用户(替换 / 全部替换 / 跳过 / 全部跳过 / 取消)。
    /// 视图没接(测试里)时同名文件直接覆盖,与旧行为一致。两边的大小与时间由这里经 SFTP 查好再交给视图。
    /// </summary>
    public Func<ArchiveConflict, Task<ArchiveConflictChoice>>? ResolveArchiveConflict { get; set; }

    /// <summary>构造函数里调用:建压缩 / 解压的几条命令。</summary>
    private void InitializeArchiveCommands()
    {
        CompressZipCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => CompressAsync(row, RemoteArchiveFormat.Zip, ct));
        CompressTarCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => CompressAsync(row, RemoteArchiveFormat.Tar, ct));
        CompressTarGzCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => CompressAsync(row, RemoteArchiveFormat.TarGz, ct));
        CompressTarZstCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => CompressAsync(row, RemoteArchiveFormat.TarZst, ct));
        ExtractHereCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => ExtractAsync(row, ArchiveExtractTarget.Here, ct));
        ExtractToNamedFolderCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => ExtractAsync(row, ArchiveExtractTarget.NamedFolder, ct));
        ExtractToCommand = ReactiveCommand.CreateFromTask<RemoteFileInfoViewModel?>((row, ct) => ExtractAsync(row, ArchiveExtractTarget.Chosen, ct));
    }

    /// <summary>
    /// 把选区(文件与文件夹可以混选)压成一个包:先弹窗问文件名或路径(相对路径以当前目录为准),
    /// 再在服务器上跑 <c>zip</c> / <c>tar</c>。
    /// </summary>
    private async Task CompressAsync(RemoteFileInfoViewModel? row, RemoteArchiveFormat format, CancellationToken ct)
    {
        if (ArchiveService is not { } service || (PromptCompress is null && PromptForText is null))
        {
            return;
        }
        List<RemoteFileInfoViewModel> targets = SelectionOrRow(row);
        if (targets.Count == 0)
        {
            return;
        }
        // 默认名跟着右键所指的那一项走(资源管理器同款);从别处触发时取选区第一项。
        RemoteFileInfoViewModel anchor = row is { IsParentEntry: false } ? row : targets[0];
        string suggested = RemoteArchive.DefaultArchiveName(anchor.Name, anchor.IsDirectory, format);
        if (await ArchivePromptFlow.AskAsync(
                PromptCompress,
                PromptForText,
                new ArchiveCompressPrompt(
                    Strings.Format("Sftp_CompressPrompt", FormatLabel(format)),
                    suggested,
                    format == RemoteArchiveFormat.Zip ? ArchivePasswordSupport.Zip : ArchivePasswordSupport.None,
                    Remote: true))
            is not { } answer)
        {
            return;
        }
        string? resolved = await ResolveTypedPathAsync(answer.Path);
        if (resolved is null or "/")
        {
            return;
        }
        // 没写后缀就补上所选格式的;写了另一种认得的后缀(选 ZIP 却写 .tar.gz)以写的为准。
        string output = RemoteArchive.EnsureExtension(resolved, format, out RemoteArchiveFormat actual);
        if (answer.Encryption is { } encryption
            && (actual != RemoteArchiveFormat.Zip || !ArchiveEncryption.IsRemotePassable(encryption.Password)))
        {
            ErrorMessage = Strings.Get(actual != RemoteArchiveFormat.Zip ? "Archive_EncryptionNeedsZip" : "Archive_RemoteAsciiOnly");
            return;
        }

        // 包不能落进被压缩的文件夹里(会把自己压进去),也不能顶掉被压缩的某一项。
        if (targets.Exists(t => string.Equals(output, t.FullPath, StringComparison.Ordinal)
                                || (t.IsDirectory && output.StartsWith(t.FullPath.TrimEnd('/') + "/", StringComparison.Ordinal))))
        {
            ErrorMessage = Strings.Get("Sftp_ArchiveInsideSource");
            return;
        }
        if (!await ConfirmArchiveOutputAsync(output, ct))
        {
            return;
        }

        string[] items = [.. targets.Select(t => t.FullPath)];
        RemoteArchiveOutcome outcome = await RunArchiveOperationAsync(
            Strings.Get("Sftp_Compressing"),
            token => service.CompressAsync(_sessionId, actual, output, items, answer.Encryption, token),
            ct);
        await ReportArchiveOutcomeAsync(outcome);
        if (outcome.Status == RemoteArchiveStatus.Completed
            && string.Equals(RemotePath.Parent(output), CurrentPath, StringComparison.Ordinal))
        {
            // 包就在当前目录:刷新并选中它,用户一眼看到结果。
            await RevealAsync(output, isDirectory: false, ct);
        }
        else if (outcome.Status is RemoteArchiveStatus.Completed or RemoteArchiveStatus.Cancelled)
        {
            await RefreshPreservingErrorAsync(ct);
        }
    }

    /// <summary>
    /// 解压选区里的压缩包(按后缀认 zip / tar / tar.gz / tar.bz2 / tar.xz;选区里别的条目忽略),一个接一个在服务器上跑。
    /// </summary>
    private async Task ExtractAsync(RemoteFileInfoViewModel? row, ArchiveExtractTarget target, CancellationToken ct)
    {
        if (ArchiveService is not { } service)
        {
            return;
        }
        List<RemoteFileInfoViewModel> archives = [.. SelectionOrRow(row).Where(f => f.IsArchive)];
        if (archives.Count == 0)
        {
            return;
        }

        string? chosen = null;
        if (target == ArchiveExtractTarget.Chosen)
        {
            if (PromptForText is null)
            {
                return;
            }
            // 单个包预填「旁边的同名文件夹」(资源管理器「全部解压」同款),多个包预填当前目录。
            string suggested = archives.Count == 1 ? NamedFolderFor(archives[0]) : CurrentPath;
            string? input = await PromptForText(Strings.Get("Sftp_ExtractToPrompt"), suggested);
            if (string.IsNullOrWhiteSpace(input))
            {
                return;
            }
            chosen = await ResolveTypedPathAsync(input);
            if (chosen is null)
            {
                return;
            }
        }

        var failures = new List<string>();
        var mismatched = new List<string>();
        var passwords = new ArchivePasswordMemo();
        RemoteArchiveOutcome? blocking = null;
        bool cancelled = false;
        ArchiveConflictResolver? resolveConflict = ResolveArchiveConflict is { } ask
            ? async (conflict, token) =>
            {
                ArchiveFileFacts? existing = await RemoteFactsAsync(conflict.ExistingPath, token);
                ArchiveFileFacts? incoming = await RemoteFactsAsync(conflict.IncomingPath, token);
                return await ask(conflict with { Existing = existing, Incoming = incoming });
            }
        : null;
        for (int i = 0; i < archives.Count; i++)
        {
            RemoteFileInfoViewModel archive = archives[i];
            RemoteArchiveFormat format = RemoteArchive.DetectFormat(archive.Name)!.Value;
            string destination = target switch
            {
                ArchiveExtractTarget.Here => RemotePath.Parent(archive.FullPath),
                ArchiveExtractTarget.NamedFolder => NamedFolderFor(archive),
                _ => chosen!,
            };
            string busy = archives.Count == 1
                ? Strings.Format("Sftp_Extracting", archive.Name)
                : Strings.Format("Sftp_ExtractingProgress", i + 1, archives.Count, archive.Name);
            (RemoteArchiveOutcome outcome, bool userSkipped) = await ArchivePasswordFlow.RunAsync(
                password => RunArchiveOperationAsync(
                    busy,
                    token => service.ExtractAsync(_sessionId, format, archive.FullPath, destination, password, resolveConflict, token),
                    ct),
                static o => o.Status switch
                {
                    RemoteArchiveStatus.PasswordRequired => ArchivePasswordState.Required,
                    RemoteArchiveStatus.WrongPassword => ArchivePasswordState.Wrong,
                    _ => ArchivePasswordState.None,
                },
                PromptArchivePassword,
                archive.Name,
                remote: true,
                passwords);
            if (userSkipped)
            {
                continue;
            }
            if (outcome.Status == RemoteArchiveStatus.Cancelled)
            {
                cancelled = true;
                break;
            }
            if (outcome.Status is RemoteArchiveStatus.PasswordRequired or RemoteArchiveStatus.WrongPassword)
            {
                // 视图没接问密码的弹窗(测试里):记成失败。
                failures.Add(Strings.Format("Local_ArchivePasswordProtected", archive.Name));
                continue;
            }
            if (outcome.Status == RemoteArchiveStatus.Failed)
            {
                // 一个包坏了不该拦住剩下的:跑完再一起报告(与批量移动同一口径)。
                failures.Add($"{archive.Name}: {FirstLine(outcome.Detail)}");
                continue;
            }
            if (outcome.Status == RemoteArchiveStatus.DestinationChanged)
            {
                failures.Add($"{archive.Name}: {Strings.Get("Archive_DestinationChanged")}");
                continue;
            }
            mismatched.AddRange(outcome.Merge?.Mismatched ?? []);
            if (outcome.Status != RemoteArchiveStatus.Completed)
            {
                // 缺工具、不是 POSIX、会话断了:换下一个包也一样,停下来说清楚。
                blocking = outcome;
                break;
            }
        }

        // 先刷新再报告:RefreshAsync 会把 ErrorMessage 清掉,反过来写就等于什么都没报。
        await RefreshAsync(ct);
        if (blocking is not null)
        {
            await ReportArchiveOutcomeAsync(blocking);
        }
        else if (!cancelled)
        {
            ReportBatchFailures(failures);
            if (failures.Count == 0 && mismatched.Count > 0)
            {
                ErrorMessage = ArchiveMessages.Mismatched(mismatched);
            }
        }
    }

    /// <summary>冲突弹窗里一边的大小与时间;查不到(权限、断线)就不显示,不拦着问。</summary>
    private async Task<ArchiveFileFacts?> RemoteFactsAsync(string path, CancellationToken ct)
    {
        try
        {
            RemoteFileInfo info = await UploadDirectoryService.GetFileInfoAsync(_sessionId, path, ct);
            return new ArchiveFileFacts(info.Size, new DateTimeOffset(info.LastModified));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>压缩包旁边、以它去掉后缀的名字命名的文件夹。</summary>
    private static string NamedFolderFor(RemoteFileInfoViewModel archive) =>
        RemotePath.Combine(RemotePath.Parent(archive.FullPath), RemoteArchive.StripArchiveExtension(archive.Name));

    /// <summary>
    /// 输出位置已有东西时:是文件夹就拒绝(<c>mv</c> 会把包挪进那个文件夹里),是文件就问一句要不要替换。
    /// 查不到(权限、网络)不拦 —— 真有问题命令自己会报。
    /// </summary>
    private async Task<bool> ConfirmArchiveOutputAsync(string output, CancellationToken ct)
    {
        RemoteFileInfo? existing;
        try
        {
            existing = await UploadDirectoryService.ExistsAsync(_sessionId, output, ct)
                ? await UploadDirectoryService.GetFileInfoAsync(_sessionId, output, ct)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
        if (existing is null)
        {
            return true;
        }
        if (existing.IsDirectory)
        {
            ErrorMessage = Strings.Format("Sftp_ArchiveTargetIsFolder", output);
            return false;
        }
        return ConfirmReplaceArchive is null
               || await ConfirmReplaceArchive(WithServerTag(Strings.Format("Sftp_ArchiveReplaceBody", existing.Name)));
    }

    /// <summary>
    /// 在忙碌遮罩后面跑一次压缩 / 解压。遮罩的「取消」按钮与删除共用(<see cref="CancelDeleteCommand" />):
    /// 取消时 SSH 库给远端发 <c>TERM</c>,脚本把临时文件删掉、进程组收掉。
    /// </summary>
    private async Task<RemoteArchiveOutcome> RunArchiveOperationAsync(
        string busyText,
        Func<CancellationToken, Task<RemoteArchiveOutcome>> run,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _deleteCts = cts;
        try
        {
            ErrorMessage = null;
            BusyText = busyText;
            IsDeleteProgressVisible = true;
            IsDeleteProgressIndeterminate = true;
            DeleteProgressPercent = 0;
            IsLoading = true;
            return await run(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return new(RemoteArchiveStatus.Cancelled);
        }
        catch (Exception ex)
        {
            return new(RemoteArchiveStatus.Failed, ex.Message);
        }
        finally
        {
            _deleteCts = null;
            IsDeleteProgressVisible = false;
            IsDeleteProgressIndeterminate = false;
            IsLoading = false;
        }
    }

    /// <summary>把结论翻成界面上的提示:缺工具弹窗给安装命令,其余写到错误条上;成功与取消什么都不说。</summary>
    private async Task ReportArchiveOutcomeAsync(RemoteArchiveOutcome outcome)
    {
        switch (outcome.Status)
        {
            case RemoteArchiveStatus.Completed:
            case RemoteArchiveStatus.Cancelled:
                return;
            case RemoteArchiveStatus.ToolMissing:
                string tool = outcome.Missing?.Tool ?? "?";
                if (ShowArchiveToolMissing is { } show)
                {
                    await show(tool, outcome.Missing is { } missing ? RemoteArchive.InstallCommand(missing) : null);
                }
                else
                {
                    ErrorMessage = Strings.Format("Sftp_ArchiveToolMissingBodyGeneric", tool);
                }
                return;
            case RemoteArchiveStatus.NoSession:
                ErrorMessage = Strings.Get("Sftp_ArchiveNoSession");
                return;
            case RemoteArchiveStatus.NotPosix:
                ErrorMessage = Strings.Get("Sftp_ArchiveNotPosix");
                return;
            case RemoteArchiveStatus.ShellUnknown:
                ErrorMessage = Strings.Get("Sftp_ArchiveShellUnknown");
                return;
            case RemoteArchiveStatus.PathNotPassable:
                ErrorMessage = Strings.Get("Sftp_ArchivePathNotPassable");
                return;
            default:
                ErrorMessage = Strings.Format("Sftp_ArchiveFailed", FirstLine(outcome.Detail));
                return;
        }
    }

    /// <summary>刷新目录但留住刷新前的错误提示(<see cref="RefreshAsync" /> 会清掉它)。</summary>
    private async Task RefreshPreservingErrorAsync(CancellationToken ct)
    {
        string? error = ErrorMessage;
        await RefreshAsync(ct);
        ErrorMessage ??= error;
    }

    /// <summary>
    /// 弹窗里填的路径规整成绝对路径,口径同路径栏:相对路径以当前目录为准,<c>~</c> / <c>~/…</c> 是家目录,
    /// <c>~用户名</c> 请服务端展开(展开不了就原样拼,让命令报真实的错)。
    /// </summary>
    private async Task<string?> ResolveTypedPathAsync(string input)
    {
        string text = input.Trim();
        if (text.StartsWith('~') && await ExpandHomeAsync(text) is { } expanded)
        {
            return RemotePathInput.Normalize(expanded, CurrentPath, null);
        }
        return RemotePathInput.Normalize(text, CurrentPath, _homePath);
    }

    /// <summary>菜单与弹窗标题里的格式名。</summary>
    private static string FormatLabel(RemoteArchiveFormat format) => format switch
    {
        RemoteArchiveFormat.Zip => "ZIP",
        RemoteArchiveFormat.Tar => "TAR",
        RemoteArchiveFormat.TarGz => "TAR.GZ",
        RemoteArchiveFormat.TarZst => "TAR.ZST",
        RemoteArchiveFormat.TarBz2 => "TAR.BZ2",
        _ => "TAR.XZ",
    };

    /// <summary>远端报错可能有好几行,错误条上只放第一行(多半就是原因)。</summary>
    private static string FirstLine(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return string.Empty;
        }
        int newline = detail.IndexOf('\n', StringComparison.Ordinal);
        return newline < 0 ? detail.Trim() : detail[..newline].Trim();
    }
}
