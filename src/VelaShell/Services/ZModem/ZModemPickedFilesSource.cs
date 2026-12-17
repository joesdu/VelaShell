using VelaShell.Core.ZModem;

namespace VelaShell.Services.ZModem;

/// <summary>
/// 基于原生多选文件框的 ZMODEM 上传来源:远端跑 <c>rz</c> 时弹一次选择框,
/// 选中的文件按顺序发送;取消一次返回空列表,促使发送方发 <c>ZFIN</c> 优雅退出。
/// </summary>
internal sealed class ZModemPickedFilesSource(
    Func<CancellationToken, Task<IReadOnlyList<string>>> pickFilesAsync) : IZModemSource
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _pickFilesAsync =
        pickFilesAsync ?? throw new ArgumentNullException(nameof(pickFilesAsync));

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ZModemOutgoingFile>> GetFilesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> paths = await _pickFilesAsync(cancellationToken).ConfigureAwait(false);
        var files = new List<ZModemOutgoingFile>(paths.Count);
        foreach (string path in paths)
        {
            try
            {
                FileInfo info = new(path);
                if (!info.Exists)
                {
                    continue;
                }
                files.Add(new(
                    info.FullName,
                    info.Name,
                    info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }
            catch (Exception)
            {
                // 路径已失效或无权访问:跳过单个文件,不拖垮整批。
            }
        }
        return files;
    }

    /// <inheritdoc />
    public ValueTask<Stream> OpenReadAsync(ZModemOutgoingFile file, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        Stream stream = new FileStream(
            file.LocalPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        return ValueTask.FromResult(stream);
    }
}
