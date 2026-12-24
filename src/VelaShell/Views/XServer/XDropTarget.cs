using System.Text;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.XServer;
using VelaShell.XServer;
using WowUI.Core;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.XServer;

/// <summary>
/// X 原生窗口接住本机的拖放(F16): 文本、本机文件拖进 X 程序的窗口。服务端替宿主扮演 XDND 的源
/// (<see cref="X11Server.InjectDragOver" />), 这里把 WowUI 的 <see cref="EventKind.DragEnter" /> /
/// <see cref="EventKind.DragOver" /> / <see cref="EventKind.DragLeave" /> / <see cref="EventKind.Drop" />
/// 与 <see cref="RoutedEvent.DataTransfer" /> 转过去: 拖着时报位置、按目标回应显示能不能放; 松手时交数据。
/// 经 SSH 转发来的程序先把文件经该会话的 SFTP 传到远端临时目录(<see cref="IXServerDropUploader" />),
/// 本机直接连进来的程序交本机路径。
/// </summary>
internal sealed class XDropTarget
{
    /// <summary>文件拖进来时给出的类型: <c>text/uri-list</c> 在前, 再给纯文本路径。</summary>
    private static readonly string[] FileTypes = ["text/uri-list", "text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING"];

    /// <summary>文本拖进来时给出的类型: UTF-8 MIME 与 UTF8_STRING, 以及 XDND 默认按 Latin-1 解释的类型。</summary>
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT"];

    private readonly XTopLevelWindow _handle;
    private readonly Func<X11Server?> _server;
    private readonly Func<float, float, (int X, int Y)> _toPixels;
    private readonly IXServerDropUploader? _uploader;
    private readonly Action<string, bool> _notify;

    private XDropTarget(
        XTopLevelWindow handle,
        Func<X11Server?> server,
        Func<float, float, (int X, int Y)> toPixels,
        IXServerDropUploader? uploader,
        Action<string, bool> notify)
    {
        _handle = handle;
        _server = server;
        _toPixels = toPixels;
        _uploader = uploader;
        _notify = notify;
    }

    /// <summary>在 WowUI 节点树上为 <paramref name="surfaceNode" /> 挂接拖放事件监听器, 返回注销句柄。</summary>
    public static IDisposable Attach(
        NodeArena arena,
        NodeId surfaceNode,
        XTopLevelWindow handle,
        Func<X11Server?> server,
        Func<float, float, (int X, int Y)> toPixels,
        IXServerDropUploader? uploader,
        Action<string, bool> notify)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var target = new XDropTarget(handle, server, toPixels, uploader, notify);

        Action<RoutedEvent> onOver = target.OnDragOver;
        Action<RoutedEvent> onLeave = target.OnDragLeave;
        Action<RoutedEvent> onDrop = target.OnDrop;

        arena.AddEventListener(surfaceNode, EventKind.DragEnter, onOver);
        arena.AddEventListener(surfaceNode, EventKind.DragOver, onOver);
        arena.AddEventListener(surfaceNode, EventKind.DragLeave, onLeave);
        arena.AddEventListener(surfaceNode, EventKind.Drop, onDrop);

        return new DetachHandle(arena, surfaceNode, onOver, onLeave, onDrop);
    }

    /// <summary>拖进来的是什么: 本机文件(路径)或文本; 都不是为 null。</summary>
    private sealed record Payload(IReadOnlyList<string> Files, string? Text)
    {
        public string[] Types => Files.Count > 0 ? FileTypes : TextTypes;
    }

    private static Payload? Read(DragDataTransfer? data)
    {
        if (data is null || XDragSource.IsFromX(data))
        {
            return null;
        }
        if (data.HasFiles)
        {
            string[] files = [.. data.Files.Select(static f => f.Path).Where(static p => !string.IsNullOrEmpty(p))];
            if (files.Length > 0)
            {
                return new Payload(files, null);
            }
        }
        if (data.TryGetData(DragDataTransfer.TextPlainFormat, out string text) && text.Length > 0)
        {
            return new Payload([], text);
        }
        return null;
    }

    /// <summary>经 SSH 转发来的程序要文件, 得先传上去: 会话不在了就接不了。</summary>
    private bool CanAccept(Payload payload) =>
        payload.Files.Count == 0 || _handle.Snapshot.ClientLabel is not { } label || _uploader?.CanUpload(label) == true;

    internal void OnDragOver(RoutedEvent evt)
    {
        DragDataTransfer? data = evt.DataTransfer;
        if (_server() is not { } server || Read(data) is not { } payload || !CanAccept(payload))
        {
            if (data is not null)
            {
                data.DropEffect = DragDropEffect.None;
            }
            return;
        }
        (int x, int y) = _toPixels(evt.PointerX, evt.PointerY);
        server.InjectDragOver(_handle, x, y, payload.Types);
        if (server.IsDragAccepted)
        {
            evt.PreventDefault();
            if (data is not null)
            {
                data.DropEffect = DragDropEffect.Copy;
            }
        }
        else if (data is not null)
        {
            data.DropEffect = DragDropEffect.None;
        }
        evt.StopPropagation();
    }

    internal void OnDragLeave(RoutedEvent evt) => _server()?.InjectDragLeave();

    internal void OnDrop(RoutedEvent evt)
    {
        DragDataTransfer? data = evt.DataTransfer;
        if (_server() is not { } server || Read(data) is not { } payload || !CanAccept(payload))
        {
            _server()?.InjectDragLeave();
            return;
        }
        evt.PreventDefault();
        evt.StopPropagation();
        if (data is not null)
        {
            data.DropEffect = DragDropEffect.Copy;
        }
        (int x, int y) = _toPixels(evt.PointerX, evt.PointerY);
        string? label = _handle.Snapshot.ClientLabel;
        FireAndForget.Run(async () =>
        {
            Dictionary<string, ReadOnlyMemory<byte>>? resolved = payload.Files.Count == 0
                ? TextData(payload.Text!)
                : await FileDataAsync(payload.Files, label);
            if (resolved is null)
            {
                server.InjectDragLeave();
                return;
            }
            server.InjectDrop(_handle, x, y, resolved);
        });
    }

    /// <summary>文件的数据: 本机程序交本机路径; 经 SSH 来的程序先传到远端、交远端路径。传不上去为 null(已经提示过用户)。</summary>
    private async Task<Dictionary<string, ReadOnlyMemory<byte>>?> FileDataAsync(IReadOnlyList<string> files, string? label)
    {
        if (label is null)
        {
            return FileData([.. files.Select(static p => new Uri(Path.GetFullPath(p)).AbsoluteUri)], files);
        }
        if (_uploader is null)
        {
            return null;
        }
        _notify(Strings.Format("XServer_DropUploading", files.Count, label), false);
        try
        {
            IReadOnlyList<string>? remote = await _uploader.UploadAsync(label, files);
            if (remote is not { Count: > 0 })
            {
                _notify(Strings.Format("XServer_DropNoSession", label), true);
                return null;
            }
            return FileData([.. remote.Select(RemoteFileUri)], remote);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify(Strings.Format("XServer_DropFailed", ex.Message), true);
            return null;
        }
    }

    /// <summary><c>text/uri-list</c>(RFC 2483: 一行一个 URI, 行尾 CRLF)与纯文本路径(一行一个)。</summary>
    private static Dictionary<string, ReadOnlyMemory<byte>> FileData(IReadOnlyList<string> uris, IReadOnlyList<string> paths)
    {
        byte[] list = Encoding.UTF8.GetBytes(string.Concat(uris.Select(static u => u + "\r\n")));
        Dictionary<string, ReadOnlyMemory<byte>> data = TextData(string.Join('\n', paths));
        data.Remove("TEXT");
        data["text/uri-list"] = list;
        return data;
    }

    /// <summary>远端的 POSIX 路径 → <c>file:///…</c>, 每一段按 URI 的规矩转义。</summary>
    internal static string RemoteFileUri(string path) =>
        "file://" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>文本按各个类型编码: UTF-8 的给 UTF-8, text/plain 与 STRING 按 Latin-1。</summary>
    internal static Dictionary<string, ReadOnlyMemory<byte>> TextData(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        byte[] latin1 = Encoding.Latin1.GetBytes(text);
        return new()
        {
            ["text/plain;charset=utf-8"] = utf8,
            ["UTF8_STRING"] = utf8,
            ["text/plain"] = latin1,
            ["STRING"] = latin1,
            ["TEXT"] = utf8,
        };
    }

    private sealed class DetachHandle(
        NodeArena arena,
        NodeId node,
        Action<RoutedEvent> onOver,
        Action<RoutedEvent> onLeave,
        Action<RoutedEvent> onDrop) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (arena.IsAlive(node))
            {
                arena.RemoveEventListener(node, EventKind.DragEnter, onOver);
                arena.RemoveEventListener(node, EventKind.DragOver, onOver);
                arena.RemoveEventListener(node, EventKind.DragLeave, onLeave);
                arena.RemoveEventListener(node, EventKind.Drop, onDrop);
            }
        }
    }
}
