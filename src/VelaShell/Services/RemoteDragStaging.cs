namespace VelaShell.Services;

/// <summary>
/// 拖到不认 XdndDirectSave 的 Linux 文件管理器(如 GTK4 的 Nautilus)前,先把小选择取到这里,再以 <c>text/uri-list</c> 交出本地路径。
/// </summary>
/// <remarks>
/// 每次一个 <c>临时目录/velashell-drag-stage/随机串/</c>,内放 <see cref="RemoteDragDownload.LeaseName" /> 独占租约:
/// 拖放期间与接收方拷走之前不会被清理。交出去了就留一天(接收方在拖放结束后才慢慢拷),没交出去当场删。
/// 过期目录由 <see cref="RemoteDragDownload.Cleanup" /> 按同一口径回收(启动时)。
/// </remarks>
internal sealed class RemoteDragStaging : IDisposable
{
    private FileStream? _lease;

    private RemoteDragStaging(string directory, FileStream lease)
    {
        Directory = directory;
        _lease = lease;
    }

    internal static string DefaultRoot => Path.Combine(Path.GetTempPath(), "velashell-drag-stage");

    /// <summary>这一次的暂存目录。</summary>
    internal string Directory { get; }

    /// <summary>建一个带租约的暂存目录。</summary>
    /// <exception cref="IOException">根目录是链接(可能被人换成指向别处)。</exception>
    internal static RemoteDragStaging Create(string? root = null)
    {
        root ??= DefaultRoot;
        System.IO.Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(VelaShell.Core.Resources.Strings.Get("Sftp_DragUnsafeCache"));
        }
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var lease = new FileStream(Path.Combine(directory, RemoteDragDownload.LeaseName), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        return new RemoteDragStaging(directory, lease);
    }

    /// <summary>
    /// 结束这次暂存:<paramref name="handedOff" /> 为 true(接收方拿到了路径)时留给它拷,一天后回收;否则当场删除。
    /// </summary>
    internal void Complete(bool handedOff)
    {
        FileStream? lease = Interlocked.Exchange(ref _lease, null);
        if (lease is null)
        {
            return;
        }
        lease.Dispose();
        if (handedOff)
        {
            try
            {
                // 期限从交出去算起,慢下载也有完整的一天留给接收方。
                System.IO.Directory.SetLastWriteTimeUtc(Directory, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return;
        }
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉的留给启动清理。
        }
    }

    public void Dispose() => Complete(handedOff: false);
}
