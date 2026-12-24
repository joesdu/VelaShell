using VelaShell.Core.Resources;
using VelaShell.Infrastructure.XServer;
using VelaShell.XServer;
using WowUI.Core;

namespace VelaShell.Views.XServer;

/// <summary>
/// X 程序往本机拖出来(F16 的另一半): 服务端接住拖到所有 X 窗口以外的 XDND、把数据取了过来
/// (<see cref="IX11ServerHost.OutgoingDragStarted" />), 这里构造 WowUI <see cref="DragDataTransfer" />:
/// 文字原样给; 文件按程序位置区分 —— 经 SSH 转发来的程序先经该会话的 SFTP 取回本机临时目录
/// (<see cref="IXServerDragDownloader" />), 本机直接连进来的程序直接取本机路径。与 <see cref="XDropTarget" /> 方向相反。
/// </summary>
internal static class XDragSource
{
    /// <summary>
    /// 标记格式: 这份拖放数据是从 X 程序拖出来的。拖回 X 窗口时 <see cref="XDropTarget" /> 不接 ——
    /// 那只是把刚取回本机的文件再传回远端, 而发起拖放的 X 程序仍在抓取指针。
    /// </summary>
    internal const string MarkerFormat = "application/x-velashell-xdrag";

    /// <summary>这份拖放数据是不是从 X 程序拖出来的。</summary>
    internal static bool IsFromX(DragDataTransfer? data) =>
        data is not null && data.HasFormat(MarkerFormat);

    /// <summary>
    /// <c>file:</c> URI 指的路径(RFC 8089; 主机名不看 —— 程序给的就是它自己那台机器上的文件):
    /// <paramref name="local" /> 时按本机写法(Windows 上是盘符路径), 否则是远端 POSIX 路径(解码后的 URI 路径部分)。
    /// 不是 <c>file:</c> 的为 <see langword="null" />。
    /// </summary>
    internal static string? FilePath(string uri, bool local)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) || parsed.Scheme != Uri.UriSchemeFile)
        {
            return null;
        }
        return local ? parsed.LocalPath : Uri.UnescapeDataString(parsed.AbsolutePath);
    }

    /// <summary>
    /// 构造本机拖放所需的 <see cref="DragDataTransfer" />: 有文件给文件列表, 否则给文字(无文字时给 URI 列表)。
    /// 经 SSH 转发来的程序的文件先取回本机; 取不回来或无可用数据时返回 <see langword="null" />(已经提示过用户)。
    /// </summary>
    internal static async Task<DragDataTransfer?> BuildAsync(
        NodeId sourceNode,
        XOutgoingDrag drag,
        IXServerDragDownloader? downloader,
        Action<string, bool> notify,
        CancellationToken cancellationToken)
    {
        bool local = drag.ClientLabel is null;
        string[] paths = [.. drag.Uris.Select(uri => FilePath(uri, local)).OfType<string>().Where(static p => p.Length > 0)];
        DragDataTransfer? data = null;

        if (paths.Length > 0)
        {
            IReadOnlyList<string>? files;
            if (local)
            {
                files = [.. paths.Where(static p => File.Exists(p) || Directory.Exists(p))];
            }
            else
            {
                files = await DownloadAsync(drag.ClientLabel!, paths, downloader, notify, cancellationToken);
            }
            if (files is not { Count: > 0 })
            {
                return null;
            }
            var droppedFiles = new List<DroppedFile>(files.Count);
            foreach (string file in files)
            {
                string fullPath = Path.GetFullPath(file);
                droppedFiles.Add(DroppedFile.FromLocalPath(fullPath));
            }
            data = new DragDataTransfer(
                DragDropOrigin.Internal,
                sourceNode,
                DragDropEffect.Copy,
                droppedFiles);
            data.SetData(DragDataTransfer.UriListFormat,
                string.Concat(droppedFiles.Select(static f => new Uri(f.Path).AbsoluteUri + "\r\n")));
            data.SetData(DragDataTransfer.TextPlainFormat,
                string.Join('\n', droppedFiles.Select(static f => f.Path)));
        }
        else if ((drag.Text ?? (drag.Uris.Count > 0 ? string.Join('\n', drag.Uris) : null)) is { Length: > 0 } text)
        {
            data = DragDataTransfer.CreateInternal(
                sourceNode,
                DragDataTransfer.TextPlainFormat,
                text,
                allowedEffects: DragDropEffect.Copy);
            if (drag.Uris.Count > 0)
            {
                data.SetData(DragDataTransfer.UriListFormat,
                    string.Concat(drag.Uris.Select(static u => u + "\r\n")));
            }
        }

        if (data is null)
        {
            return null;
        }
        data.SetData(MarkerFormat, "1");
        return data;
    }

    /// <summary>经 SSH 转发来的程序拖出的文件: 经那个会话的 SFTP 取回本机。取不回来为 <see langword="null" />(已经提示过用户)。</summary>
    private static async Task<IReadOnlyList<string>?> DownloadAsync(
        string label,
        string[] paths,
        IXServerDragDownloader? downloader,
        Action<string, bool> notify,
        CancellationToken cancellationToken)
    {
        if (downloader is null || !downloader.CanDownload(label))
        {
            notify(Strings.Format("XServer_DragOutNoSession", label), true);
            return null;
        }
        notify(Strings.Format("XServer_DragOutDownloading", paths.Length, label), false);
        try
        {
            IReadOnlyList<string>? files = await downloader.DownloadAsync(label, paths, cancellationToken);
            if (files is not { Count: > 0 })
            {
                notify(Strings.Format("XServer_DragOutNoSession", label), true);
                return null;
            }
            return files;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notify(Strings.Format("XServer_DragOutFailed", ex.Message), true);
            return null;
        }
    }
}
