using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using VelaShell.Core.Sftp;

namespace VelaShell.Core.Archives;

/// <summary>本地文件栏的压缩 / 解压。</summary>
public interface ILocalArchiveService
{
    /// <summary>本机现在建得了、解得了哪些格式。每次现查(WinRAR 可能刚装上或卸掉);一次查询给一份快照,别按条目逐个查。</summary>
    LocalArchiveCapabilities GetCapabilities();

    /// <summary>把 <paramref name="items" />(同一目录下的文件与文件夹)压成 <paramref name="outputPath" />;同名文件被替换。</summary>
    /// <param name="format">格式。</param>
    /// <param name="outputPath">压缩包。</param>
    /// <param name="items">要压缩的条目。</param>
    /// <param name="encryption">加密设置(只有 <see cref="LocalArchive.SupportsEncryption" /> 的格式能给);null 不加密。</param>
    /// <param name="cancellationToken">取消。</param>
    Task<LocalArchiveOutcome> CompressAsync(
        LocalArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        ArchiveEncryption? encryption = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 把 <paramref name="archivePath" /> 解到 <paramref name="destinationDirectory" />(不存在就建)。
    /// 有密码而没给时返回 <see cref="LocalArchiveStatus.PasswordRequired" />,给错了返回 <see cref="LocalArchiveStatus.WrongPassword" />,
    /// 这两种情况下都不留下新建的空文件夹。
    /// </summary>
    /// <param name="archivePath">压缩包。</param>
    /// <param name="destinationDirectory">目标目录。</param>
    /// <param name="password">密码;null 表示先不给。</param>
    /// <param name="resolveConflict">
    /// 同名文件怎么办。给了且目标文件夹已有内容时,先解在目标里的临时文件夹,逐个问完再合并(见 <see cref="LocalArchiveMerge" />),
    /// 用户取消返回 <see cref="LocalArchiveStatus.Cancelled" />、目标不动;null 时同名文件直接覆盖(旧行为)。
    /// </param>
    /// <param name="cancellationToken">取消。</param>
    Task<LocalArchiveOutcome> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        string? password = null,
        ArchiveConflictResolver? resolveConflict = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ILocalArchiveService" /> 的实现:按 <see cref="LocalArchive.CompressEngine" /> / <see cref="LocalArchive.ExtractEngine" />
/// 选工具。压缩一律先写同目录下的临时文件(<c>.名字.vela-随机.后缀</c>),成功才改名成目标名:失败或取消不留半截包,也不先毁掉同名旧文件。
/// </summary>
public sealed partial class LocalArchiveService : ILocalArchiveService
{
    /// <summary>标准错误最多留几行(报错只用到第一段)。</summary>
    private const int MaxErrorLines = 20;

    private readonly Func<LocalArchiveEnvironment> _environment;
    private readonly Encoding? _zipNameFallback;
    private readonly Encoding? _ansiCodePage;

    /// <summary>用本机实际的工具。</summary>
    public LocalArchiveService()
        : this(LocalArchiveEnvironment.Detect) { }

    /// <summary>测试用:指定环境与编码。</summary>
    /// <param name="environment">每次操作前现查的工具环境。</param>
    /// <param name="zipNameFallback">没打 UTF-8 标记的 zip 条目名退回的编码;null = 系统 OEM 代码页。</param>
    /// <param name="ansiCodePage">系统 ANSI 代码页(判断路径能不能交给 tar.exe);null = 现查。</param>
    internal LocalArchiveService(Func<LocalArchiveEnvironment> environment, Encoding? zipNameFallback = null, Encoding? ansiCodePage = null)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _zipNameFallback = zipNameFallback;
        _ansiCodePage = ansiCodePage;
    }

    /// <inheritdoc />
    public LocalArchiveCapabilities GetCapabilities()
    {
        LocalArchiveEnvironment environment = _environment();
        return new(
            LocalArchive.CompressFormats(environment),
            Enum.GetValues<LocalArchiveFormat>().Where(format => LocalArchive.ExtractEngine(format, environment) is not null).ToHashSet());
    }

    /// <inheritdoc />
    public async Task<LocalArchiveOutcome> CompressAsync(
        LocalArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        ArchiveEncryption? encryption = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("Nothing to compress.", nameof(items));
        }
        if (encryption is not null && (!LocalArchive.SupportsEncryption(format) || string.IsNullOrEmpty(encryption.Password)))
        {
            return new(LocalArchiveStatus.Unsupported);
        }
        LocalArchiveEnvironment environment = _environment();
        if (LocalArchive.CompressEngine(format, environment) is not { } engine)
        {
            return new(LocalArchiveStatus.Unsupported);
        }
        if (Directory.Exists(outputPath))
        {
            return new(LocalArchiveStatus.Failed, outputPath);
        }

        string outputDirectory = Path.GetDirectoryName(outputPath)!;
        Directory.CreateDirectory(outputDirectory);
        string temp = Path.Combine(
            outputDirectory,
            "." + LocalArchive.StripArchiveExtension(Path.GetFileName(outputPath)) + ".vela-" + Guid.NewGuid().ToString("N")[..12] + LocalArchive.Extension(format));
        string? listFile = null;
        try
        {
            if (engine == LocalArchiveEngine.Managed)
            {
                await Task.Run(() => ManagedArchive.CompressAsync(format, temp, items, encryption, cancellationToken), cancellationToken);
            }
            else
            {
                // WinRAR:列表文件里写相对名,工作目录设成条目所在的目录(本地栏的选区都在当前目录里)。
                string baseDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(items[0]))!;
                listFile = Path.Combine(Path.GetTempPath(), "vela-winrar-" + Guid.NewGuid().ToString("N")[..12] + ".lst");
                await File.WriteAllLinesAsync(
                    listFile,
                    items.Select(item => Path.GetRelativePath(baseDirectory, item)),
                    new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
                    cancellationToken);
                ProcessResult result = await RunProcessAsync(
                    environment.WinRarPath!, LocalArchive.WinRarCompressArguments(temp, listFile, encryption?.Password), baseDirectory, cancellationToken);
                if (result.ExitCode != 0)
                {
                    TryDelete(temp);
                    return WinRarFailure(result.ExitCode, password: null);
                }
            }
            File.Move(temp, outputPath, overwrite: true);
            return new(LocalArchiveStatus.Completed);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temp);
            return new(LocalArchiveStatus.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            TryDelete(temp);
            return new(LocalArchiveStatus.Failed, ex.Message);
        }
        finally
        {
            if (listFile is not null)
            {
                TryDelete(listFile);
            }
        }
    }

    /// <inheritdoc />
    public async Task<LocalArchiveOutcome> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        string? password = null,
        ArchiveConflictResolver? resolveConflict = null,
        CancellationToken cancellationToken = default)
    {
        if (resolveConflict is not null && LocalArchiveMerge.NeedsStaging(destinationDirectory))
        {
            return await ExtractThroughStagingAsync(archivePath, destinationDirectory, password, resolveConflict, cancellationToken);
        }
        bool existed = Directory.Exists(destinationDirectory);
        LocalArchiveOutcome outcome = await ExtractCoreAsync(archivePath, destinationDirectory, password, cancellationToken);
        if (!existed && outcome.Status is LocalArchiveStatus.PasswordRequired or LocalArchiveStatus.WrongPassword or LocalArchiveStatus.PasswordProtected)
        {
            // 「解压到同名文件夹」问密码前不该先留下一个空文件夹;里面已经有东西(别人放的)就不动。
            TryDeleteEmptyDirectory(destinationDirectory);
        }
        return outcome;
    }

    /// <summary>
    /// 目标已有内容:解到目标里的临时文件夹,问完同名文件再合并;不论怎么收场临时文件夹都删掉。
    /// 解压本身没成(要密码、密码错、失败、取消)时目标一个文件都没动。
    /// </summary>
    private async Task<LocalArchiveOutcome> ExtractThroughStagingAsync(
        string archivePath,
        string destinationDirectory,
        string? password,
        ArchiveConflictResolver resolveConflict,
        CancellationToken cancellationToken)
    {
        string staging;
        try
        {
            staging = LocalArchiveMerge.CreateStaging(destinationDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(LocalArchiveStatus.Failed, ex.Message);
        }
        try
        {
            LocalArchiveOutcome extracted = await ExtractCoreAsync(archivePath, staging, password, cancellationToken);
            if (extracted.Status != LocalArchiveStatus.Completed)
            {
                return extracted;
            }
            ArchiveMergeSummary? merge = await LocalArchiveMerge.MergeAsync(
                staging, destinationDirectory, new ArchiveConflictSession(resolveConflict), cancellationToken);
            if (merge is null)
            {
                return new(LocalArchiveStatus.Cancelled);
            }
            return extracted with { Merge = merge };
        }
        catch (OperationCanceledException)
        {
            return new(LocalArchiveStatus.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(LocalArchiveStatus.Failed, ex.Message);
        }
        finally
        {
            await Task.Run(() => LocalArchiveMerge.DeleteStaging(staging), CancellationToken.None);
        }
    }

    private async Task<LocalArchiveOutcome> ExtractCoreAsync(
        string archivePath,
        string destinationDirectory,
        string? password,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationDirectory);
        LocalArchiveEnvironment environment = _environment();
        if (LocalArchive.DetectFormat(Path.GetFileName(archivePath)) is not { } format
            || LocalArchive.ExtractEngine(format, environment) is not { } engine)
        {
            return new(LocalArchiveStatus.Unsupported);
        }
        try
        {
            switch (engine)
            {
                case LocalArchiveEngine.PosixShell:
                    return await RunShellAsync(
                        environment.PosixShellPath!,
                        RemoteArchive.BuildExtractInvocation(LocalArchive.ToRemoteFormat(format)!.Value, archivePath, destinationDirectory),
                        cancellationToken);
                case LocalArchiveEngine.Managed:
                    // 目标目录由 ManagedArchive 在确认不缺密码之后才建。
                    Encoding fallback = _zipNameFallback ?? SystemOemEncoding();
                    IReadOnlyList<string> skipped = await Task.Run(
                        () => ManagedArchive.ExtractAsync(format, archivePath, destinationDirectory, fallback, environment.IsWindows, password, cancellationToken),
                        cancellationToken);
                    return new(LocalArchiveStatus.Completed, Skipped: skipped);
                case LocalArchiveEngine.WinRar:
                    Directory.CreateDirectory(destinationDirectory);
                    ProcessResult rar = await RunProcessAsync(
                        environment.WinRarPath!, LocalArchive.WinRarExtractArguments(archivePath, destinationDirectory, password), destinationDirectory, cancellationToken);
                    return rar.ExitCode == 0 ? new(LocalArchiveStatus.Completed) : WinRarFailure(rar.ExitCode, password);
                default:
                    if (!LocalArchive.FitsAnsiCodePage(_ansiCodePage ?? SystemAnsiEncoding(), archivePath, destinationDirectory))
                    {
                        // tar.exe 会把编不进系统代码页的字符换成 ?,打开的不是这个文件 —— 直接说做不了,建议装 WinRAR。
                        return new(LocalArchiveStatus.Unsupported);
                    }
                    Directory.CreateDirectory(destinationDirectory);
                    ProcessResult tar = await RunProcessAsync(
                        environment.WindowsTarPath!, LocalArchive.WindowsTarExtractArguments(archivePath, destinationDirectory), destinationDirectory, cancellationToken);
                    if (tar.ExitCode == 0)
                    {
                        return new(LocalArchiveStatus.Completed);
                    }
                    // libarchive 解不了加密的 rar / 7z(「Encryption is not supported」「Passphrase required」):给了密码也没用,提示换工具。
                    return tar.Errors.Any(static line => line.Contains("ncrypt", StringComparison.OrdinalIgnoreCase)
                                                         || line.Contains("assphrase", StringComparison.OrdinalIgnoreCase))
                        ? new(LocalArchiveStatus.PasswordProtected)
                        : new(LocalArchiveStatus.Failed, FirstOrExitCode(tar, "tar.exe"));
            }
        }
        catch (ArchivePasswordRequiredException)
        {
            return new(LocalArchiveStatus.PasswordRequired);
        }
        catch (ArchiveWrongPasswordException)
        {
            return new(LocalArchiveStatus.WrongPassword);
        }
        catch (OperationCanceledException)
        {
            return new(LocalArchiveStatus.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            return new(LocalArchiveStatus.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Linux / macOS 解 tar.bz2 / tar.xz:直接起 <c>sh -c 脚本 vela-archive 参数…</c>,参数不经任何引号;取消时整棵进程树结束。
    /// </summary>
    private static async Task<LocalArchiveOutcome> RunShellAsync(string shell, ArchiveShellInvocation invocation, CancellationToken ct)
    {
        ProcessResult result = await RunProcessAsync(
            shell, ["-c", invocation.Script, RemoteArchive.ShellScriptName, .. invocation.Arguments], null, ct);
        foreach (string line in result.Output)
        {
            if (RemoteArchive.TryParseToolMissing(line.Trim(), out RemoteToolMissing missing))
            {
                return new(LocalArchiveStatus.ToolMissing, Missing: missing);
            }
        }
        return result.ExitCode == 0
            ? new(LocalArchiveStatus.Completed)
            : new(LocalArchiveStatus.Failed, FirstOrExitCode(result, "sh"));
    }

    /// <summary>WinRAR 的退出码:11 是密码不对或没给密码;其余照退出码报(WinRAR 后台模式不写标准错误)。</summary>
    private static LocalArchiveOutcome WinRarFailure(int exitCode, string? password) =>
        exitCode == 11
            ? new(password is null ? LocalArchiveStatus.PasswordRequired : LocalArchiveStatus.WrongPassword)
            : new(LocalArchiveStatus.Failed, $"WinRAR exit code {exitCode}");

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string FirstOrExitCode(ProcessResult result, string tool) =>
        result.Errors.Count > 0 ? string.Join('\n', result.Errors) : $"{tool} exit code {result.ExitCode}";

    private sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Output, IReadOnlyList<string> Errors);

    /// <summary>起进程、收标准输出与标准错误(各留前若干行)、等它退出;取消时整棵进程树杀掉再抛出。</summary>
    private static async Task<ProcessResult> RunProcessAsync(string fileName, IEnumerable<string> arguments, string? workingDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workingDirectory is not null)
        {
            info.WorkingDirectory = workingDirectory;
        }
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using var process = new Process { StartInfo = info };
        var output = new List<string>();
        var errors = new List<string>();
        process.OutputDataReceived += (_, e) => Collect(output, e.Data);
        process.ErrorDataReceived += (_, e) => Collect(errors, e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 刚好自己退出了。
            }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        // WaitForExitAsync 返回时输出流已读完(它会等 EOF)。
        lock (output)
        {
            lock (errors)
            {
                return new(process.ExitCode, [.. output], [.. errors]);
            }
        }
    }

    private static void Collect(List<string> lines, string? line)
    {
        if (line is null)
        {
            return;
        }
        lock (lines)
        {
            if (lines.Count < MaxErrorLines && (line.Length > 0 || lines.Count > 0))
            {
                lines.Add(line);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>系统 ANSI 代码页(要先在程序入口注册 CodePagesEncodingProvider;非 Windows 为 null)。</summary>
    private static Encoding? SystemAnsiEncoding() =>
        OperatingSystem.IsWindows() ? CodePagesEncodingProvider.Instance.GetEncoding(0) : null;

    /// <summary>系统 OEM 代码页:Windows 资源管理器与老压缩工具写不带 UTF-8 标记的 zip 名字用的就是它;拿不到时退回 zip 规范的 CP437 近似 Latin-1。</summary>
    private static Encoding SystemOemEncoding()
    {
        if (OperatingSystem.IsWindows() && CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) is { } oem)
        {
            return oem;
        }
        return CodePagesEncodingProvider.Instance.GetEncoding(437) ?? Encoding.Latin1;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();
}
