using System.Text;
using VelaShell.Core.Archives;
using VelaShell.Core.Models;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Sftp;

/// <summary>一次远端压缩 / 解压是怎么收场的。</summary>
public enum RemoteArchiveStatus
{
    /// <summary>做完了。</summary>
    Completed,

    /// <summary>用户停的(远端进程与临时文件一并收掉)。</summary>
    Cancelled,

    /// <summary>会话已经不在(或不是 SSH 会话)。</summary>
    NoSession,

    /// <summary>远端登录 shell 不认 sh 语法(Windows 的 cmd.exe / PowerShell 一类):一条命令都没发。</summary>
    NotPosix,

    /// <summary>判定不了远端的 shell(exec 被禁、只开了 SFTP 的账号、超时):一条命令都没发。</summary>
    ShellUnknown,

    /// <summary>远端缺工具,见 <see cref="RemoteArchiveOutcome.Missing" />。</summary>
    ToolMissing,

    /// <summary>路径编不进会话的文件名编码,没法原样交给命令:一条命令都没发。</summary>
    PathNotPassable,

    /// <summary>压缩包有密码、还没给:问用户要密码后带上密码再来一次。没写任何文件。</summary>
    PasswordRequired,

    /// <summary>给的密码不对:再问一次。</summary>
    WrongPassword,

    /// <summary>问完同名文件、合并之前,目标文件夹又被改过(同名文件的个数对不上):一个文件都没搬。</summary>
    DestinationChanged,

    /// <summary>命令失败了,原因在 <see cref="RemoteArchiveOutcome.Detail" />(远端标准错误的原文)。</summary>
    Failed,
}

/// <summary>一次远端压缩 / 解压的结论。</summary>
/// <param name="Status">怎么收场的。</param>
/// <param name="Detail">失败时的原因(给界面直接显示)。</param>
/// <param name="Missing">缺的工具与远端的包管理器、提权方式(<see cref="RemoteArchiveStatus.ToolMissing" /> 时;用来给安装命令)。</param>
/// <param name="Merge">解到已有的文件夹时,同名文件替换 / 保留了几个(没有冲突处理时为 null)。</param>
public sealed record RemoteArchiveOutcome(
    RemoteArchiveStatus Status,
    string? Detail = null,
    RemoteToolMissing? Missing = null,
    ArchiveMergeSummary? Merge = null);

/// <summary>远端压缩 / 解压(<c>zip</c> / <c>unzip</c> / <c>tar</c>):文件面板右键菜单的「压缩为」「解压到」用它。</summary>
public interface IRemoteArchiveService
{
    /// <summary>这个会话能不能压缩 / 解压 —— 要有 SSH 连接(FTP 与插件协议没有 exec 通道)。不发任何东西。</summary>
    /// <param name="sessionId">会话标识。</param>
    bool IsAvailable(Guid sessionId);

    /// <summary>把 <paramref name="items" /> 压缩成 <paramref name="outputPath" />(已存在则替换)。</summary>
    /// <param name="sessionId">会话标识。</param>
    /// <param name="format">格式(<see cref="RemoteArchive.CompressFormats" /> 之一)。</param>
    /// <param name="outputPath">压缩包的绝对路径。</param>
    /// <param name="items">要压缩的条目的绝对路径。</param>
    /// <param name="encryption">zip 的加密设置(AES-256 要远端有 7z,传统加密用 zip);null 不加密。密码限可打印 ASCII。</param>
    /// <param name="cancellationToken">取消即停(远端进程一并收掉,不留半截文件)。</param>
    Task<RemoteArchiveOutcome> CompressAsync(
        Guid sessionId,
        RemoteArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        ArchiveEncryption? encryption = null,
        CancellationToken cancellationToken = default);

    /// <summary>把 <paramref name="archivePath" /> 解到 <paramref name="destinationDirectory" />(不存在就建)。</summary>
    /// <param name="sessionId">会话标识。</param>
    /// <param name="format">格式。</param>
    /// <param name="archivePath">压缩包的绝对路径。</param>
    /// <param name="destinationDirectory">目标目录的绝对路径。</param>
    /// <param name="password">zip 的密码;null 先不给(包有密码时返回 <see cref="RemoteArchiveStatus.PasswordRequired" />)。限可打印 ASCII。</param>
    /// <param name="resolveConflict">
    /// 同名文件怎么办。给了且目标文件夹已存在时,先解进目标里的临时文件夹(<see cref="RemoteArchive.StagingPrefix" />),
    /// 逐个问完再合并;用户取消返回 <see cref="RemoteArchiveStatus.Cancelled" />、目标不动。冲突里不带大小与时间(由调用方经 SFTP 查)。
    /// null 时同名文件直接覆盖(旧行为)。
    /// </param>
    /// <param name="cancellationToken">取消即停。</param>
    Task<RemoteArchiveOutcome> ExtractAsync(
        Guid sessionId,
        RemoteArchiveFormat format,
        string archivePath,
        string destinationDirectory,
        string? password = null,
        ArchiveConflictResolver? resolveConflict = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 经会话现有 SSH 连接的独立 exec 通道跑一条 <c>zip</c> / <c>unzip</c> / <c>tar</c>,命令由 <see cref="RemoteArchive" /> 拼。
/// </summary>
/// <remarks>
/// <b>先判 POSIX,判否就一条命令都不发</b>,与 <see cref="RemoteSearchService" /> 同一条纪律:Windows OpenSSH 的 cmd.exe
/// 会把整行原样回显,看起来像「成功了」。结论由 <see cref="RemoteShellProbe" /> 按主机缓存。
/// 不设时间上限:压一个大目录要多久是数据量的事,界面上有「取消」。
/// </remarks>
/// <param name="connections">SSH 连接服务。</param>
public sealed class RemoteArchiveService(ISshConnectionService connections) : IRemoteArchiveService
{
    /// <summary>失败时最多带回几行标准错误(压一万个读不了的文件时不把内存撑大)。</summary>
    private const int MaxErrorLines = 20;

    private readonly ISshConnectionService _connections = connections ?? throw new ArgumentNullException(nameof(connections));

    /// <inheritdoc />
    public bool IsAvailable(Guid sessionId) => _connections.GetClient(sessionId) is not null;

    /// <inheritdoc />
    public Task<RemoteArchiveOutcome> CompressAsync(
        Guid sessionId,
        RemoteArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        ArchiveEncryption? encryption = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        ArgumentNullException.ThrowIfNull(items);
        return RunAsync(
            sessionId,
            (shell, encoding) => RemoteArchive.BuildCompressCommand(format, outputPath, items, shell, encoding, encryption: encryption),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RemoteArchiveOutcome> ExtractAsync(
        Guid sessionId,
        RemoteArchiveFormat format,
        string archivePath,
        string destinationDirectory,
        string? password = null,
        ArchiveConflictResolver? resolveConflict = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationDirectory);
        if (resolveConflict is not null)
        {
            bool exists = false;
            RemoteArchiveOutcome probe = await RunAsync(
                sessionId,
                (shell, encoding) => RemoteArchive.BuildDirectoryProbeCommand(destinationDirectory, shell, encoding),
                cancellationToken,
                line => exists |= line.Trim() == RemoteArchive.DirectoryMarker);
            if (probe.Status != RemoteArchiveStatus.Completed)
            {
                return probe;
            }
            if (exists)
            {
                return await ExtractThroughStagingAsync(sessionId, format, archivePath, destinationDirectory, password, resolveConflict, cancellationToken);
            }
        }
        return await RunAsync(
            sessionId,
            (shell, encoding) => RemoteArchive.BuildExtractCommand(format, archivePath, destinationDirectory, shell, encoding, password),
            cancellationToken);
    }

    /// <summary>
    /// 目标文件夹已存在:解进目标里的临时文件夹 → 扫描同名 → 逐个问 → 合并(合并命令最后删临时文件夹)。
    /// 解压没成、用户取消、合并前目标被改过时,删掉临时文件夹,目标一个文件都没动。
    /// </summary>
    private async Task<RemoteArchiveOutcome> ExtractThroughStagingAsync(
        Guid sessionId,
        RemoteArchiveFormat format,
        string archivePath,
        string destinationDirectory,
        string? password,
        ArchiveConflictResolver resolveConflict,
        CancellationToken cancellationToken)
    {
        string staging = RemoteArchive.StagingPath(destinationDirectory, Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)));
        bool merged = false;
        try
        {
            RemoteArchiveOutcome extracted = await RunAsync(
                sessionId,
                (shell, encoding) => RemoteArchive.BuildExtractCommand(format, archivePath, staging, shell, encoding, password),
                cancellationToken);
            if (extracted.Status != RemoteArchiveStatus.Completed)
            {
                return extracted;
            }

            var conflicts = new List<string>();
            var mismatched = new List<string>();
            RemoteArchiveOutcome scanned = await RunAsync(
                sessionId,
                (shell, encoding) => RemoteArchive.BuildConflictScanCommand(staging, destinationDirectory, shell, encoding),
                cancellationToken,
                line =>
                {
                    if (RemoteArchive.TryParseConflict(line, out bool isFile, out string relative))
                    {
                        (isFile ? conflicts : mismatched).Add(relative);
                    }
                });
            if (scanned.Status != RemoteArchiveStatus.Completed)
            {
                return scanned;
            }

            var session = new ArchiveConflictSession(resolveConflict);
            var decisions = new StringBuilder(conflicts.Count);
            string root = destinationDirectory.TrimEnd('/');
            foreach (string relative in conflicts)
            {
                bool? replace = await session.ShouldReplaceAsync(new ArchiveConflict(relative, root + "/" + relative, staging + "/" + relative), cancellationToken);
                if (replace is null)
                {
                    return new(RemoteArchiveStatus.Cancelled);
                }
                decisions.Append(replace.Value ? 'r' : 'k');
            }
            cancellationToken.ThrowIfCancellationRequested();

            bool changed = false;
            merged = true;
            string decided = decisions.ToString();
            // 合并一旦开始就做完(取消会留下一半在目标里、一半在临时文件夹)。
            RemoteArchiveOutcome merge = await RunAsync(
                sessionId,
                (shell, encoding) => RemoteArchive.BuildMergeCommand(staging, destinationDirectory, decided, shell, encoding),
                CancellationToken.None,
                line => changed |= line.Trim() == RemoteArchive.ChangedMarker);
            if (changed)
            {
                return new(RemoteArchiveStatus.DestinationChanged);
            }
            if (merge.Status != RemoteArchiveStatus.Completed)
            {
                return merge;
            }
            int replaced = decided.Count(static c => c == 'r');
            return new(RemoteArchiveStatus.Completed, Merge: new ArchiveMergeSummary(replaced, decided.Length - replaced, mismatched));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(RemoteArchiveStatus.Cancelled);
        }
        finally
        {
            if (!merged)
            {
                // 合并命令自己收尾;没走到合并的(没成、取消、问到一半)在这里删。
                await RunAsync(
                    sessionId,
                    (shell, encoding) => RemoteArchive.BuildRemoveStagingCommand(staging, shell, encoding),
                    CancellationToken.None);
            }
        }
    }

    private async Task<RemoteArchiveOutcome> RunAsync(
        Guid sessionId,
        Func<RemoteShellKind, Encoding?, string?> build,
        CancellationToken cancellationToken,
        Action<string>? onOutput = null)
    {
        if (_connections.GetClient(sessionId) is not { IsConnected: true } client)
        {
            return new(RemoteArchiveStatus.NoSession);
        }
        ConnectionInfo? info = _connections.GetSession(sessionId)?.ConnectionInfo;
        RemoteShellKind shell = await RemoteShellProbe
            .DetectAsync(client, RemoteShellProbe.CacheKey(info?.Host, info?.Port ?? 22, info?.Username), cancellationToken)
            .ConfigureAwait(false);
        switch (shell)
        {
            case RemoteShellKind.NonPosix:
                return new(RemoteArchiveStatus.NotPosix);
            case RemoteShellKind.Unknown:
                // 探针被取消也落在这里:那是用户停的,不是「判定不了」。
                return new(cancellationToken.IsCancellationRequested ? RemoteArchiveStatus.Cancelled : RemoteArchiveStatus.ShellUnknown);
        }

        // 路径按会话编码(与 SFTP 文件名同一个来源):GBK 服务器上的中文名,命令碰到的才是 SFTP 列出来的那个文件。
        Encoding? fileNameEncoding = RemoteFileNameEncoding.Resolve(info?.FileNameEncoding);
        if (build(shell, fileNameEncoding) is not { } command)
        {
            return new(RemoteArchiveStatus.PathNotPassable);
        }

        RemoteToolMissing? missingTool = null;
        bool? wrongPassword = null;
        var errors = new List<string>();
        try
        {
            RemoteCommandStreamResult result = await client.StreamCommandAsync(
                command,
                includeStandardError: true,
                (isError, line) =>
                {
                    if (!isError && RemoteArchive.TryParseToolMissing(line, out RemoteToolMissing missing))
                    {
                        missingTool = missing;
                    }
                    else if (!isError && RemoteArchive.TryParsePassword(line, out bool wrong))
                    {
                        wrongPassword = wrong;
                    }
                    else if (!isError && onOutput is not null)
                    {
                        onOutput(line);
                    }
                    else if (isError && errors.Count < MaxErrorLines && !string.IsNullOrWhiteSpace(line))
                    {
                        errors.Add(line.Trim());
                    }
                    return ValueTask.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);
            if (missingTool is not null)
            {
                return new(RemoteArchiveStatus.ToolMissing, Missing: missingTool);
            }
            if (wrongPassword is { } wrongOne)
            {
                return new(wrongOne ? RemoteArchiveStatus.WrongPassword : RemoteArchiveStatus.PasswordRequired);
            }
            // 连 sh 都没有(127):同样是缺工具,只是探不到包管理器与提权方式。
            if (result.ExitCode == 127)
            {
                return new(RemoteArchiveStatus.ToolMissing, string.Join('\n', errors),
                    new RemoteToolMissing("sh", null, RemoteInstallPrivilege.Sudo));
            }
            if (result.ExitCode != 0)
            {
                string detail = errors.Count > 0
                    ? string.Join('\n', errors)
                    : $"exit code {result.ExitCode}";
                return new(RemoteArchiveStatus.Failed, detail);
            }
            return new(RemoteArchiveStatus.Completed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(RemoteArchiveStatus.Cancelled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(RemoteArchiveStatus.Failed, ex.Message);
        }
    }
}
