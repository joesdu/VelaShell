using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;

namespace VelaShell.ViewModels;

/// <summary>
/// 本地栏右键「压缩为」「解压到」:把要上传的文件先打成一个包,或把下载下来的包直接解开。
/// 交互与远端栏一致(弹窗填名字或路径、三种解压落点、同名替换要确认),执行交给 <see cref="ILocalArchiveService" />:
/// Windows 上 zip / tar / tar.gz 用 .NET 自带的压缩库、RAR 与 .NET 不认的格式用 WinRAR(或系统 tar.exe),
/// Linux / macOS 用与远端同一段 zip / unzip / tar 脚本。
/// </summary>
public sealed partial class LocalFilePaneViewModel
{
    private enum ExtractTarget
    {
        Here,
        NamedFolder,
        Chosen,
    }

    private LocalArchiveCapabilities _archiveCapabilities = LocalArchiveCapabilities.None;
    private CancellationTokenSource? _archiveCts;

    /// <summary>压缩 / 解压服务;只在双栏文件标签的本地栏挂(本地路径选择框里不挂,右键里也就没有这几项)。</summary>
    public ILocalArchiveService? ArchiveService
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RefreshArchiveMenu();
        }
    }

    /// <summary>右键里有没有「压缩为」(接了服务、本机建得了至少一种格式)。</summary>
    public bool IsCompressMenuVisible => _archiveCapabilities.CompressFormats.Count > 0;

    /// <summary>「压缩为」能不能点:选区里有真实条目。</summary>
    public bool CanCompressSelection => SelectedEntries.Any(static entry => !entry.IsParentEntry);

    /// <summary>「压缩为 ▸ RAR」:装了 WinRAR 才有。</summary>
    public bool CanCompressRar => _archiveCapabilities.CompressFormats.Contains(LocalArchiveFormat.Rar);

    /// <summary>解压的三项出不出现:选区里有本机解得了的压缩包。</summary>
    public bool CanExtractSelection => ArchivesInSelection().Count > 0;

    /// <summary>压缩 / 解压进行中(列表上盖忙碌遮罩,可取消)。</summary>
    public bool IsArchiveBusy
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>忙碌遮罩上的文字。</summary>
    public string ArchiveBusyText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>压缩为 ZIP。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CompressZipCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => CompressAsync(LocalArchiveFormat.Zip, ct));

    /// <summary>压缩为 TAR。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CompressTarCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => CompressAsync(LocalArchiveFormat.Tar, ct));

    /// <summary>压缩为 TAR.GZ。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CompressTarGzCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => CompressAsync(LocalArchiveFormat.TarGz, ct));

    /// <summary>压缩为 TAR.ZST(.NET 11 的 Zstandard)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CompressTarZstCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => CompressAsync(LocalArchiveFormat.TarZst, ct));

    /// <summary>压缩为 RAR(WinRAR)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CompressRarCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => CompressAsync(LocalArchiveFormat.Rar, ct));

    /// <summary>解压到压缩包所在的文件夹。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ExtractHereCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => ExtractAsync(ExtractTarget.Here, ct));

    /// <summary>解压到压缩包旁边、以它去掉后缀的名字命名的文件夹。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ExtractToNamedFolderCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => ExtractAsync(ExtractTarget.NamedFolder, ct));

    /// <summary>解压到指定目录(弹窗输入)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ExtractToCommand =>
        field ??= ReactiveCommand.CreateFromTask(ct => ExtractAsync(ExtractTarget.Chosen, ct));

    /// <summary>取消进行中的压缩 / 解压(忙碌遮罩上的按钮)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CancelArchiveCommand =>
        field ??= ReactiveCommand.Create(() => _archiveCts?.Cancel());

    /// <summary>由视图设置:本机缺工具时提示安装。参数 = 缺的工具名、安装命令(认不出包管理器时为 null)。</summary>
    public Func<string, string?, Task>? ShowArchiveToolMissing { get; set; }

    /// <summary>由视图设置:压缩包已存在时问要不要替换 → true 表示替换。没设时直接替换。</summary>
    public Func<string, Task<bool>>? ConfirmReplaceArchive { get; set; }

    /// <summary>由视图设置:「压缩为」弹窗(名字或路径 + 可选的密码)。没设时退回 <see cref="PromptForText" />,不加密。</summary>
    public Func<ArchiveCompressPrompt, Task<ArchiveCompressAnswer?>>? PromptCompress { get; set; }

    /// <summary>由视图设置:解压时问密码;返回 null 表示用户取消(跳过这个包)。没设时有密码的包报「有密码」。</summary>
    public Func<ArchivePasswordPrompt, Task<string?>>? PromptArchivePassword { get; set; }

    /// <summary>
    /// 解压到已有内容的文件夹、遇到同名文件时问用户(替换 / 全部替换 / 跳过 / 全部跳过 / 取消)。
    /// 视图没接(测试里)时同名文件直接覆盖,与旧行为一致。
    /// </summary>
    public Func<ArchiveConflict, Task<ArchiveConflictChoice>>? ResolveArchiveConflict { get; set; }

    /// <summary>
    /// 重查本机的压缩工具与选区,刷新右键里几项的显隐。右键菜单打开时调用:WinRAR 可能刚装上或卸掉,
    /// 而在选区每次变化时都去查注册表不值得(框选一次就是几十次变化)。
    /// </summary>
    public void RefreshArchiveMenu()
    {
        _archiveCapabilities = ArchiveService?.GetCapabilities() ?? LocalArchiveCapabilities.None;
        this.RaisePropertyChanged(nameof(IsCompressMenuVisible));
        this.RaisePropertyChanged(nameof(CanCompressSelection));
        this.RaisePropertyChanged(nameof(CanCompressRar));
        this.RaisePropertyChanged(nameof(CanExtractSelection));
    }

    private List<LocalFileEntry> SelectedTargets() => [.. SelectedEntries.Where(static entry => !entry.IsParentEntry)];

    private List<LocalFileEntry> ArchivesInSelection() =>
        [.. SelectedEntries.Where(entry => entry.IsRegularFile && _archiveCapabilities.CanExtract(entry.Name))];

    /// <summary>把选区(文件与文件夹可混选)压成一个包:先弹窗问文件名或路径(相对路径以当前目录为准)。</summary>
    private async Task CompressAsync(LocalArchiveFormat format, CancellationToken ct)
    {
        if (ArchiveService is not { } service || (PromptCompress is null && PromptForText is null))
        {
            return;
        }
        List<LocalFileEntry> targets = SelectedTargets();
        if (targets.Count == 0)
        {
            return;
        }
        LocalArchiveCapabilities capabilities = service.GetCapabilities();
        if (!capabilities.CompressFormats.Contains(format))
        {
            // 菜单打开之后 WinRAR 被卸掉了之类。
            ErrorMessage = Strings.Get("Local_ArchiveUnsupported");
            return;
        }

        string suggested = LocalArchive.DefaultArchiveName(targets[0].Name, targets[0].IsDirectory, format);
        ArchivePasswordSupport passwordSupport = format switch
        {
            LocalArchiveFormat.Zip => ArchivePasswordSupport.Zip,
            LocalArchiveFormat.Rar => ArchivePasswordSupport.Rar,
            _ => ArchivePasswordSupport.None,
        };
        if (await ArchivePromptFlow.AskAsync(
                PromptCompress,
                PromptForText,
                new ArchiveCompressPrompt(Strings.Format("Sftp_CompressPrompt", FormatLabel(format)), suggested, passwordSupport, Remote: false))
            is not { } answer)
        {
            return;
        }
        string input = answer.Path;
        if (ResolveTypedLocalPath(input) is not { } resolved)
        {
            ErrorMessage = Strings.Format("Local_ArchiveInvalidPath", input.Trim());
            return;
        }
        // 只写了一个文件夹(以分隔符结尾):放进那个文件夹,用默认名。
        if (Path.GetFileName(resolved).Length == 0)
        {
            resolved = Path.Combine(resolved, suggested);
        }
        if (!LocalPathSafety.IsSafeLeafName(Path.GetFileName(resolved)))
        {
            ErrorMessage = Strings.Get("KeySvc_InvalidName");
            return;
        }
        string output = LocalArchive.EnsureExtension(resolved, format, [.. capabilities.CompressFormats], out LocalArchiveFormat actual);
        if (answer.Encryption is not null && !LocalArchive.SupportsEncryption(actual))
        {
            // 设了密码,后缀却写成了 .tar / .tar.gz(格式本身没有加密)。
            ErrorMessage = Strings.Get("Archive_EncryptionNeedsZip");
            return;
        }

        // 包不能落进被压缩的文件夹里(会把自己压进去),也不能顶掉被压缩的某一项。
        if (targets.Exists(t => string.Equals(output, t.FullPath, PathComparison)
                                || (t.IsDirectory && output.StartsWith(Path.TrimEndingDirectorySeparator(t.FullPath) + Path.DirectorySeparatorChar, PathComparison))))
        {
            ErrorMessage = Strings.Get("Sftp_ArchiveInsideSource");
            return;
        }
        if (Directory.Exists(output))
        {
            ErrorMessage = Strings.Format("Sftp_ArchiveTargetIsFolder", output);
            return;
        }
        if (File.Exists(output)
            && ConfirmReplaceArchive is { } confirm
            && !await confirm(Strings.Format("Sftp_ArchiveReplaceBody", Path.GetFileName(output))))
        {
            return;
        }

        string[] items = [.. targets.Select(static t => t.FullPath)];
        LocalArchiveOutcome outcome = await RunArchiveOperationAsync(
            Strings.Get("Local_Compressing"),
            token => service.CompressAsync(actual, output, items, answer.Encryption, token),
            ct);

        await RefreshAsync(ct);
        if (outcome.Status == LocalArchiveStatus.Completed
            && string.Equals(Path.GetDirectoryName(output), CurrentPath, PathComparison))
        {
            // 包就在当前目录:选中它,用户一眼看到结果,也好接着右键上传。
            RestoreSelection(new HashSet<string>([output], PathComparisonComparer));
        }
        await ReportArchiveOutcomeAsync(outcome, Path.GetFileName(output));
    }

    /// <summary>解压选区里本机解得了的压缩包(选区里别的条目忽略),一个接一个。</summary>
    private async Task ExtractAsync(ExtractTarget target, CancellationToken ct)
    {
        if (ArchiveService is not { } service)
        {
            return;
        }
        _archiveCapabilities = service.GetCapabilities();
        List<LocalFileEntry> archives = ArchivesInSelection();
        if (archives.Count == 0)
        {
            return;
        }

        string? chosen = null;
        if (target == ExtractTarget.Chosen)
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
            chosen = ResolveTypedLocalPath(input);
            if (chosen is null)
            {
                ErrorMessage = Strings.Format("Local_ArchiveInvalidPath", input.Trim());
                return;
            }
        }

        var failures = new List<string>();
        var skipped = new List<string>();
        var mismatched = new List<string>();
        var passwords = new ArchivePasswordMemo();
        ArchiveConflictResolver? resolveConflict = ResolveArchiveConflict is { } ask
            ? (conflict, _) => ask(conflict)
            : null;
        (LocalArchiveOutcome Outcome, string Name)? blocking = null;
        for (int i = 0; i < archives.Count; i++)
        {
            LocalFileEntry archive = archives[i];
            string destination = target switch
            {
                ExtractTarget.Here => ParentOf(archive.FullPath),
                ExtractTarget.NamedFolder => NamedFolderFor(archive),
                _ => chosen!,
            };
            string busy = archives.Count == 1
                ? Strings.Format("Sftp_Extracting", archive.Name)
                : Strings.Format("Sftp_ExtractingProgress", i + 1, archives.Count, archive.Name);
            (LocalArchiveOutcome outcome, bool userSkipped) = await ArchivePasswordFlow.RunAsync(
                password => RunArchiveOperationAsync(busy, token => service.ExtractAsync(archive.FullPath, destination, password, resolveConflict, token), ct),
                static o => o.Status switch
                {
                    LocalArchiveStatus.PasswordRequired => ArchivePasswordState.Required,
                    LocalArchiveStatus.WrongPassword => ArchivePasswordState.Wrong,
                    _ => ArchivePasswordState.None,
                },
                PromptArchivePassword,
                archive.Name,
                remote: false,
                passwords);
            if (userSkipped)
            {
                continue;
            }
            if (outcome.Status == LocalArchiveStatus.Cancelled)
            {
                break;
            }
            if (outcome.Status is LocalArchiveStatus.PasswordRequired or LocalArchiveStatus.WrongPassword)
            {
                // 视图没接问密码的弹窗(测试里):当成「有密码」报。
                outcome = outcome with { Status = LocalArchiveStatus.PasswordProtected };
            }
            if (outcome.Status is LocalArchiveStatus.Failed or LocalArchiveStatus.PasswordProtected)
            {
                // 一个包坏了不该拦住剩下的:跑完再一起报告。
                failures.Add(outcome.Status == LocalArchiveStatus.PasswordProtected
                    ? Strings.Format("Local_ArchivePasswordProtected", archive.Name)
                    : $"{archive.Name}: {FirstLine(outcome.Detail)}");
                continue;
            }
            if (outcome.Status != LocalArchiveStatus.Completed)
            {
                // 缺工具、本机做不了:换下一个包也一样,停下来说清楚。
                blocking = (outcome, archive.Name);
                break;
            }
            skipped.AddRange(outcome.Skipped ?? []);
            mismatched.AddRange(outcome.Merge?.Mismatched ?? []);
        }

        // 先刷新再报告:刷新会把 ErrorMessage 清掉。
        await RefreshAsync(ct);
        if (blocking is { } stop)
        {
            await ReportArchiveOutcomeAsync(stop.Outcome, stop.Name);
        }
        else if (failures.Count > 0)
        {
            ErrorMessage = Strings.Format("Sftp_ArchiveFailed", string.Join("; ", failures));
        }
        else if (skipped.Count > 0)
        {
            ErrorMessage = SkippedMessage(skipped);
        }
        else if (mismatched.Count > 0)
        {
            ErrorMessage = ArchiveMessages.Mismatched(mismatched);
        }
    }

    /// <summary>在忙碌遮罩后面跑一次压缩 / 解压;遮罩上的「取消」走 <see cref="CancelArchiveCommand" />。</summary>
    private async Task<LocalArchiveOutcome> RunArchiveOperationAsync(
        string busyText,
        Func<CancellationToken, Task<LocalArchiveOutcome>> run,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        _archiveCts = cts;
        try
        {
            ErrorMessage = null;
            ArchiveBusyText = busyText;
            IsArchiveBusy = true;
            return await run(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return new(LocalArchiveStatus.Cancelled);
        }
        catch (Exception ex)
        {
            return new(LocalArchiveStatus.Failed, ex.Message);
        }
        finally
        {
            _archiveCts = null;
            IsArchiveBusy = false;
        }
    }

    /// <summary>把结论翻成界面上的提示:缺工具弹窗给安装命令,其余写到错误条上;成功与取消只在有跳过的条目时说话。</summary>
    private async Task ReportArchiveOutcomeAsync(LocalArchiveOutcome outcome, string name)
    {
        switch (outcome.Status)
        {
            case LocalArchiveStatus.Completed:
                if (outcome.Skipped is { Count: > 0 } skipped)
                {
                    ErrorMessage = SkippedMessage(skipped);
                }
                return;
            case LocalArchiveStatus.Cancelled:
                return;
            case LocalArchiveStatus.ToolMissing:
                string tool = outcome.Missing?.Tool ?? "?";
                if (ShowArchiveToolMissing is { } show)
                {
                    await show(tool, outcome.Missing is { } missing ? RemoteArchive.InstallCommand(missing) : null);
                }
                else
                {
                    ErrorMessage = Strings.Format("Local_ArchiveToolMissingBodyGeneric", tool);
                }
                return;
            case LocalArchiveStatus.Unsupported:
                ErrorMessage = Strings.Get("Local_ArchiveUnsupported");
                return;
            case LocalArchiveStatus.PasswordProtected or LocalArchiveStatus.PasswordRequired or LocalArchiveStatus.WrongPassword:
                ErrorMessage = Strings.Format("Local_ArchivePasswordProtected", name);
                return;
            default:
                ErrorMessage = Strings.Format("Sftp_ArchiveFailed", FirstLine(outcome.Detail));
                return;
        }
    }

    /// <summary>跳过的条目:报个数,列前三个名字。</summary>
    private static string SkippedMessage(IReadOnlyList<string> skipped)
    {
        string sample = string.Join(", ", skipped.Take(3)) + (skipped.Count > 3 ? ", …" : string.Empty);
        return Strings.Format("Local_ArchiveSkippedEntries", skipped.Count, sample);
    }

    /// <summary>压缩包旁边、以它去掉后缀的名字命名的文件夹。</summary>
    private static string NamedFolderFor(LocalFileEntry archive) =>
        Path.Combine(ParentOf(archive.FullPath), LocalArchive.StripArchiveExtension(archive.Name));

    /// <summary>
    /// 弹窗里填的路径规整成完整路径:相对路径以当前目录为准,<c>~</c> / <c>~/…</c> 是用户主目录。
    /// 以分隔符结尾的保留结尾(调用方据此判断「只写了文件夹」)。规整不了(非法字符、盘符写错)为 null。
    /// </summary>
    private string? ResolveTypedLocalPath(string input)
    {
        string text = input.Trim();
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            text = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text[1..]);
        }
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(CurrentPath, text));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>菜单与弹窗标题里的格式名。</summary>
    private static string FormatLabel(LocalArchiveFormat format) => format switch
    {
        LocalArchiveFormat.Zip => "ZIP",
        LocalArchiveFormat.Tar => "TAR",
        LocalArchiveFormat.TarGz => "TAR.GZ",
        LocalArchiveFormat.TarZst => "TAR.ZST",
        LocalArchiveFormat.Rar => "RAR",
        _ => LocalArchive.Extension(format).TrimStart('.').ToUpperInvariant(),
    };

    /// <summary>报错可能有好几行,错误条上只放第一行(多半就是原因)。</summary>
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
