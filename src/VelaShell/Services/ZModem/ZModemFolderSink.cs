using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.ZModem;

namespace VelaShell.Services.ZModem;

/// <summary>
/// 基于「一次会话选一次目录 + 临时 <c>.part</c> 原子提交」的 ZMODEM 接收落地实现:
/// <list type="bullet">
///   <item>首个文件触发一次原生文件夹选择框,取消一次即中止整次会话;</item>
///   <item>严格归一远端文件名:剥离目录成分、替换非法字符、去尾随点/空格、隔离 Windows 保留设备名(<c>CON/NUL/COM1…</c>);</item>
///   <item>冲突检查同时检测同名文件与同名目录;</item>
///   <item>先写入同目录唯一 <c>.velashell.part</c> 临时文件,校验通过收到 <c>ZEOF</c> 后原子移到目标路径并按配置恢复修改时间;失败/取消时自动清理临时文件。</item>
/// </list>
/// </summary>
internal sealed class ZModemFolderSink(
    Func<ZModemFolderPromptRequest, CancellationToken, Task<string?>> pickFolderAsync,
    Func<Task<AppSettings>> getSettingsAsync) : IZModemSink, IAsyncDisposable
{
    private static readonly ILogger Log = AppLog.For("ZModem");

    // Windows 保留设备名(不含扩展名,大小写不敏感),即便加上扩展名(如 NUL.txt)在 Windows 上仍会被内核当设备打开。
    private static readonly FrozenSet<string> WindowsReservedDeviceNames = new[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly Func<ZModemFolderPromptRequest, CancellationToken, Task<string?>> _pickFolderAsync =
        pickFolderAsync ?? throw new ArgumentNullException(nameof(pickFolderAsync));
    private readonly Func<Task<AppSettings>> _getSettingsAsync =
        getSettingsAsync ?? throw new ArgumentNullException(nameof(getSettingsAsync));

    private sealed record OpenFileEntry(
        FileStream Stream,
        string TempPath,
        string TargetPath,
        bool OverwriteTarget,
        DateTimeOffset? ModifiedUtc,
        bool PreserveTimestamps);

    private readonly Dictionary<Guid, OpenFileEntry> _openFiles = [];
    private string? _sessionFolder;
    private bool _folderResolved;

    /// <inheritdoc />
    public async ValueTask<(ZModemDisposition Disposition, long ResumeOffset)> OnFileOfferedAsync(
        ZModemFileMetadata metadata,
        ZModemItem item,
        CancellationToken cancellationToken)
    {
        AppSettings settings = await _getSettingsAsync().ConfigureAwait(false);

        if (!_folderResolved)
        {
            string suggested = UserPathResolver.ResolveOrDownloads(settings.Transfer.LocalDownloadDirectory);
            var request = new ZModemFolderPromptRequest(suggested, metadata.FileName, metadata.Size);
            _sessionFolder = await _pickFolderAsync(request, cancellationToken).ConfigureAwait(false);
            _folderResolved = true;
        }

        if (string.IsNullOrWhiteSpace(_sessionFolder))
        {
            return (ZModemDisposition.Abort, 0);
        }

        string safeName = SanitizeFileName(metadata.FileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return (ZModemDisposition.Skip, 0);
        }

        try
        {
            Directory.CreateDirectory(_sessionFolder);
        }
        catch (Exception ex)
        {
            Log.LogWarning("Cannot create ZMODEM target directory {Folder}: {Error}", _sessionFolder, ex.Message);
            return (ZModemDisposition.Abort, 0);
        }

        (string? targetPath, bool overwriteTarget) = ResolveConflictPath(_sessionFolder, safeName, settings.Transfer.ConflictPolicy);
        if (targetPath is null)
        {
            return (ZModemDisposition.Skip, 0);
        }

        // 先落同目录的唯一临时 .part 文件,收满 ZEOF 才原子改名,避免断传/取消污染已有文件或留下坏文件。
        string tempPath = Path.Combine(_sessionFolder, $".{safeName}.{Guid.NewGuid():N}.velashell.part");
        FileStream stream;
        try
        {
            stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 128 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex)
        {
            Log.LogWarning("Cannot open ZMODEM temp file {Path}: {Error}", tempPath, ex.Message);
            return (ZModemDisposition.Abort, 0);
        }

        item.LocalPath = targetPath;
        item.Size = metadata.Size;
        _openFiles[item.Id] = new OpenFileEntry(
            stream,
            tempPath,
            targetPath,
            overwriteTarget,
            metadata.ModifiedUtc,
            settings.Transfer.PreserveTimestamps);
        return (ZModemDisposition.Accept, 0);
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(ZModemItem item, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_openFiles.TryGetValue(item.Id, out OpenFileEntry? entry))
        {
            await entry.Stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteAsync(ZModemItem item, CancellationToken cancellationToken)
    {
        if (!_openFiles.Remove(item.Id, out OpenFileEntry? entry))
        {
            return;
        }
        try
        {
            await entry.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await entry.Stream.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            string finalPath = entry.TargetPath;
            if (!entry.OverwriteTarget && (File.Exists(finalPath) || Directory.Exists(finalPath)))
            {
                string folder = Path.GetDirectoryName(finalPath) ?? string.Empty;
                string name = Path.GetFileName(finalPath);
                finalPath = CreateUniquePath(folder, name);
                item.LocalPath = finalPath;
            }
            File.Move(entry.TempPath, finalPath, overwrite: entry.OverwriteTarget && !Directory.Exists(finalPath));
            if (entry.PreserveTimestamps && entry.ModifiedUtc is { } modified)
            {
                try
                {
                    File.SetLastWriteTimeUtc(finalPath, modified.UtcDateTime);
                }
                catch
                {
                    // 设置时间戳失败不影响文件落盘成功。
                }
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("Failed to commit ZMODEM file {Temp} -> {Target}: {Error}",
                entry.TempPath, entry.TargetPath, ex.Message);
            TryDeleteQuietly(entry.TempPath);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask FailAsync(ZModemItem item, Exception? error, CancellationToken cancellationToken)
    {
        _ = error;
        _ = cancellationToken;
        if (!_openFiles.Remove(item.Id, out OpenFileEntry? entry))
        {
            return;
        }
        try
        {
            await entry.Stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 释放异常不阻断清理。
        }
        TryDeleteQuietly(entry.TempPath);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (OpenFileEntry entry in _openFiles.Values)
        {
            try
            {
                await entry.Stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略。
            }
            TryDeleteQuietly(entry.TempPath);
        }
        _openFiles.Clear();
    }

    /// <summary>
    /// 将远端文件名归一为安全的纯文件名:
    /// 剥离路径穿越段、替换非法字符、去尾随点/空格,并规避 Windows 保留设备名。
    /// </summary>
    internal static string SanitizeFileName(string remoteFileName)
    {
        if (string.IsNullOrWhiteSpace(remoteFileName))
        {
            return string.Empty;
        }
        string name = remoteFileName.Replace('\\', '/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }
        name = Path.GetFileName(name);
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }
        // Windows 禁止文件名以空格或点结尾(内核会静默截断,可能导致冲突或落到保留名)。
        name = name.TrimEnd(' ', '.');
        if (name.Length == 0 || name is "." or "..")
        {
            return string.Empty;
        }

        // 检查无扩展名的主干是否命中 Windows 保留设备名(如 CON / NUL / COM1.txt)。
        string stem = Path.GetFileNameWithoutExtension(name);
        int dot = stem.IndexOf('.');
        string root = dot >= 0 ? stem[..dot] : stem;
        if (WindowsReservedDeviceNames.Contains(root))
        {
            name = "_" + name;
        }
        return name;
    }

    /// <summary>按冲突策略解析落盘路径,同时防同名目录碰撞。</summary>
    internal static (string? TargetPath, bool Overwrite) ResolveConflictPath(
        string folder,
        string safeName,
        string conflictPolicy)
    {
        string path = Path.Combine(folder, safeName);
        bool existsAsFile = File.Exists(path);
        bool existsAsDir = Directory.Exists(path);
        if (!existsAsFile && !existsAsDir)
        {
            return (path, false);
        }

        // 同名目录无法用文件覆写:overwrite 也必须退回改名,避免 File.Move 崩溃。
        if (existsAsDir)
        {
            return conflictPolicy == "skip"
                ? (null, false)
                : (CreateUniquePath(folder, safeName), false);
        }

        return conflictPolicy switch
        {
            "overwrite" => (path, true),
            "skip" => (null, false),
            _ => (CreateUniquePath(folder, safeName), false)
        };
    }

    private static string CreateUniquePath(string folder, string safeName)
    {
        string stem = Path.GetFileNameWithoutExtension(safeName);
        string ext = Path.GetExtension(safeName);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不影响主流程。
        }
    }
}
