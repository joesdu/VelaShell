using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.ViewModels;

namespace VelaShell.Services;

/// <summary>
/// Linux(X11)上把远端条目拖到系统文件管理器。
/// </summary>
/// <remarks>
/// <para>
/// <b>主路径 XdndDirectSave(XDS)</b>:拖动时只交出名字;松手后目标(Dolphin、Thunar 等)把落点写进我们窗口上的
/// <c>XdndDirectSave0</c> 属性,再来要这个格式,我们读出落点、回 <c>S</c>,下载交给传输队列。
/// 没放下就没有下载;UI 线程只做读属性和回一个字节,不等任何网络。
/// </para>
/// <para>
/// <b>回退</b>:不认 XDS 的目标(GTK4 的 Nautilus 等)只收 <c>text/uri-list</c>,也就是已经在本机的文件。
/// 只对小选择(<see cref="XdndDirectSave.ShouldStage" />)在拖动开始时就在后台取到暂存目录,取完之后放下才有路径可交;
/// 还没取完就放下,这次不交任何东西(浮窗里看得到进度)。大选择或含目录时不暂存:一拖就下大量数据正是早期拖出被撤掉的原因。
/// </para>
/// <para>
/// 两条路都带着 <c>VFTP|</c> 文本,拖到本窗口的本地栏或双栏另一栏照旧走应用内的下载/中转。
/// 交给 Avalonia 自己的 X11 拖放源(它在目标请求时才调用取值函数),不另起一套 XDND。
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static class LinuxRemoteFileDrag
{
    private static readonly ILogger Log = AppLog.For("RemoteDragOut");

    /// <summary>XDS 的格式名(X atom 与它同名)。</summary>
    internal static readonly DataFormat<byte[]> DirectSaveFormat = DataFormat.CreateBytesPlatformFormat(XdndDirectSave.FormatName);

    /// <summary>
    /// 跑一次拖放,直到松手或取消。
    /// </summary>
    /// <param name="vm">来源面板。</param>
    /// <param name="entries">拖动开始时冻结的条目。</param>
    /// <param name="internalText">应用内识别用的 <c>VFTP|</c> 文本。</param>
    /// <param name="press">发起拖动的按下事件。</param>
    /// <param name="top">来源窗口。</param>
    internal static async Task RunAsync(
        FileBrowserViewModel vm,
        IReadOnlyList<RemoteFileInfoViewModel> entries,
        string internalText,
        PointerPressedEventArgs press,
        TopLevel top)
    {
        RemoteFileInfoViewModel[] items = [.. entries.Where(entry => !entry.IsParentEntry)];
        if (items.Length == 0)
        {
            return;
        }

        nint window = top.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle ? handle.Handle : 0;
        using X11DirectSaveProperty? property = window != 0 ? X11DirectSaveProperty.TryOpen(window) : null;
        var session = new Session(vm, items, property);

        using var stagingCancellation = new CancellationTokenSource();
        RemoteDragStaging? staging = null;
        Task? stagingTask = null;
        if (XdndDirectSave.ShouldStage(items))
        {
            try
            {
                staging = RemoteDragStaging.Create();
                stagingTask = session.StageAsync(staging.Directory, top.StorageProvider, stagingCancellation.Token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning("Drag-out staging unavailable: {Error}", ex.Message);
            }
        }
        session.StagingCancellation = stagingCancellation;

        var data = new DataTransfer();
        var main = new DataTransferItem();
        main.SetText(internalText);
        if (property?.Offer(items[0].Name) == true)
        {
            main.Set(DirectSaveFormat, session.OnDirectSaveRequested);
        }
        data.Add(main);
        if (stagingTask is not null)
        {
            for (int i = 0; i < items.Length; i++)
            {
                int index = i;
                data.Add(DataTransferItem.Create(DataFormat.File, () => session.StagedFile(index)));
            }
        }
        Log.LogInformation("Drag-out started: {Count} entries, direct save {DirectSave}, staging {Staging}",
            items.Length, property is not null, stagingTask is not null);

        try
        {
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
        }
        finally
        {
            property?.Withdraw();
            if (!session.StagedHandedOff)
            {
                await stagingCancellation.CancelAsync();
            }
            if (stagingTask is not null)
            {
                try { await stagingTask; }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException) { }
            }
            staging?.Complete(session.StagedHandedOff);
            Log.LogInformation("Drag-out ended: direct save {DirectSave}, staged handed off {Staged}",
                session.DirectSaveAccepted, session.StagedHandedOff);
        }
    }

    private sealed class Session(FileBrowserViewModel vm, RemoteFileInfoViewModel[] items, X11DirectSaveProperty? property)
    {
        private IStorageItem?[]? _staged;
        private byte[]? _reply;

        internal CancellationTokenSource? StagingCancellation { get; set; }
        internal bool StagedHandedOff { get; private set; }
        internal bool DirectSaveAccepted { get; private set; }

        internal async Task StageAsync(string directory, IStorageProvider storage, CancellationToken ct)
        {
            IReadOnlyList<string>? paths = await vm.StageForExternalDragAsync(items, directory, ct);
            if (paths is null || ct.IsCancellationRequested)
            {
                return;
            }
            var staged = new IStorageItem?[paths.Count];
            for (int i = 0; i < paths.Count; i++)
            {
                staged[i] = await storage.TryGetFileFromPathAsync(paths[i]);
            }
            _staged = staged;
            Log.LogInformation("Drag-out staging ready: {Count} files", staged.Length);
        }

        /// <summary>目标要 <c>text/uri-list</c>:暂存完了就交本地路径,还没完就什么都不交(返回 null)。</summary>
        internal IStorageItem? StagedFile(int index)
        {
            if (_staged is not { } staged || staged[index] is not { } item)
            {
                return null;
            }
            StagedHandedOff = true;
            return item;
        }

        /// <summary>目标要 <c>XdndDirectSave0</c>(在 UI 线程、X 事件处理当中):读落点、回一个字节,下载排进传输队列。</summary>
        internal byte[] OnDirectSaveRequested()
        {
            if (_reply is not null)
            {
                return _reply;
            }
            string? uri = property?.Read();
            if (!XdndDirectSave.TryParseUri(uri, Environment.MachineName, out string directory, out string fileName))
            {
                Log.LogWarning("Drag-out direct save rejected: {Uri}", uri);
                return _reply = XdndDirectSave.Failure;
            }
            DirectSaveAccepted = true;
            StagingCancellation?.Cancel();
            (RemoteFileInfoViewModel Entry, string LocalName)[] targets = items.Length == 1
                ? [(items[0], fileName)]
                : [.. items.Select(item => (item, item.Name))];
            Log.LogInformation("Drag-out direct save accepted into {Directory}", directory);
            // 回复先发出去,规划与下载随后在 UI 线程上异步进行(网络等待不占线程)。
            Dispatcher.UIThread.Post(() => FireAndForget.Run(() => vm.DownloadEntriesAsync(targets, directory, persist: true)));
            return _reply = XdndDirectSave.Success;
        }
    }
}

/// <summary>
/// XdndDirectSave(XDS)协议里与平台无关的部分:格式名、回复、落点解析,以及 Linux 暂存回退的门槛。
/// 单独放在不带平台标注的类里,三个平台的 CI 都能测。
/// </summary>
internal static class XdndDirectSave
{
    /// <summary>格式名,也是来源窗口上那个属性的名字。</summary>
    internal const string FormatName = "XdndDirectSave0";

    /// <summary>回复「已保存」(由我们接手写入)。</summary>
    internal static readonly byte[] Success = "S"u8.ToArray();

    /// <summary>回复「保存失败」。</summary>
    internal static readonly byte[] Failure = "F"u8.ToArray();

    /// <summary>暂存回退的上限:总大小。</summary>
    internal const long StagingLimitBytes = 64L * 1024 * 1024;

    /// <summary>暂存回退的上限:文件数。</summary>
    internal const int StagingMaxFiles = 64;

    /// <summary>这次选择要不要在拖动开始时就暂存(只限少量、总量小的文件,不含目录)。</summary>
    internal static bool ShouldStage(IReadOnlyList<RemoteFileInfoViewModel> entries) =>
        entries.Count is > 0 and <= StagingMaxFiles
        && entries.All(entry => !entry.IsDirectory && !entry.IsParentEntry)
        && entries.Sum(entry => Math.Max(0, entry.Model.Size)) <= StagingLimitBytes;

    /// <summary>
    /// 解析目标写回 <c>XdndDirectSave0</c> 的落点(<c>file://主机/路径/文件名</c>,路径百分号编码)。只接本机:主机为空、
    /// <c>localhost</c> 或本机名。返回落点目录与目标给的文件名(它可能让用户改过名)。
    /// </summary>
    internal static bool TryParseUri(string? value, string hostName, out string directory, out string fileName)
    {
        directory = fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        string uri = value.Trim('\0', ' ', '\r', '\n', '\t');
        const string scheme = "file://";
        if (!uri.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string rest = uri[scheme.Length..];
        int slash = rest.IndexOf('/');
        if (slash < 0)
        {
            return false;
        }
        string host = rest[..slash];
        if (host.Length > 0
            && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !host.Equals(hostName, StringComparison.OrdinalIgnoreCase)
            && !host.StartsWith(hostName + ".", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string path = Uri.UnescapeDataString(rest[slash..]);
        int last = path.LastIndexOf('/');
        if (path.Contains('\0') || last < 0 || last == path.Length - 1)
        {
            return false;
        }
        string parent = last == 0 ? "/" : path[..last];
        if (parent.Split('/').Any(segment => segment is "." or ".."))
        {
            return false;
        }
        directory = parent;
        fileName = path[(last + 1)..];
        return true;
    }
}

/// <summary>
/// 在来源窗口上读写 <c>XdndDirectSave0</c> 属性。用自己的一条 X 连接(属性在服务端,哪条连接都看得见),
/// 不碰 Avalonia 的连接;只在 UI 线程上用。X 错误交给进程里已装的错误处理(Avalonia 的 X11 平台装过,不会退出进程)。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class X11DirectSaveProperty : IDisposable
{
    private const string LibX11 = "libX11.so.6";
    private const int PropModeReplace = 0;
    private nint _display;
    private readonly nint _window, _property, _textPlain;

    private X11DirectSaveProperty(nint display, nint window)
    {
        _display = display;
        _window = window;
        _property = XInternAtom(display, XdndDirectSave.FormatName, 0);
        _textPlain = XInternAtom(display, "text/plain", 0);
    }

    /// <summary>连上 <c>$DISPLAY</c>;没有 X(Wayland 原生、库缺失)时为 null。</summary>
    internal static X11DirectSaveProperty? TryOpen(nint window)
    {
        try
        {
            nint display = XOpenDisplay(0);
            return display == 0 ? null : new X11DirectSaveProperty(display, window);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>拖动开始:把建议的文件名放上去(XDS 第 1 步)。</summary>
    internal bool Offer(string fileName)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(fileName);
        XChangeProperty(_display, _window, _property, _textPlain, 8, PropModeReplace, bytes, bytes.Length);
        XSync(_display, 0);
        return true;
    }

    /// <summary>松手后:读出目标写回的落点。</summary>
    internal string? Read()
    {
        int status = XGetWindowProperty(_display, _window, _property, 0, 16384, 0, 0,
            out _, out int format, out nint count, out _, out nint data);
        try
        {
            return status != 0 || data == 0 || format != 8 ? null : Marshal.PtrToStringUTF8(data, checked((int)count));
        }
        finally
        {
            if (data != 0)
            {
                XFree(data);
            }
        }
    }

    /// <summary>拖放结束:按协议删掉属性。</summary>
    internal void Withdraw()
    {
        XDeleteProperty(_display, _window, _property);
        XSync(_display, 0);
    }

    public void Dispose()
    {
        nint display = Interlocked.Exchange(ref _display, 0);
        if (display != 0)
        {
            XCloseDisplay(display);
        }
    }

    [LibraryImport(LibX11, EntryPoint = "XOpenDisplay")]
    private static partial nint XOpenDisplay(nint name);
    [LibraryImport(LibX11, EntryPoint = "XCloseDisplay")]
    private static partial int XCloseDisplay(nint display);
    [LibraryImport(LibX11, EntryPoint = "XInternAtom", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport(LibX11, EntryPoint = "XChangeProperty")]
    private static partial int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode, byte[] data, int count);
    [LibraryImport(LibX11, EntryPoint = "XGetWindowProperty")]
    private static partial int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length, int delete,
        nint requestedType, out nint actualType, out int actualFormat, out nint count, out nint bytesAfter, out nint data);
    [LibraryImport(LibX11, EntryPoint = "XDeleteProperty")]
    private static partial int XDeleteProperty(nint display, nint window, nint property);
    [LibraryImport(LibX11, EntryPoint = "XSync")]
    private static partial int XSync(nint display, int discard);
    [LibraryImport(LibX11, EntryPoint = "XFree")]
    private static partial int XFree(nint data);
}
