using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.ViewModels;

namespace VelaShell.Services;

/// <summary>
/// macOS 上把远端条目拖到 Finder:每个条目一个 <c>NSFilePromiseProvider</c>(文件承诺)。
/// </summary>
/// <remarks>
/// <para>
/// 拖动时只交出名字;松手后 Finder 在落点目录里给出带文件名的路径,回调
/// <c>filePromiseProvider:writePromiseToURL:completionHandler:</c>(在我们给的后台队列上),
/// 我们把下载交给传输队列,完成后调用回调块。没放下就没有下载;UI 线程不等任何网络。
/// </para>
/// <para>
/// <b>实验功能</b>:维护者没有 Mac 做手工验收,默认关闭,设环境变量
/// <see cref="RemoteDragOut.MacExperimentVariable" /><c>=1</c> 才启用。CI 的 macOS runner 只验证运行时注册、
/// 承诺回调与回调块的互操作,真实拖到 Finder 要在 Mac 上手工确认。
/// </para>
/// <para>
/// 拖动源与承诺代理是同一个运行时注册的类(<c>VelaShellRemoteFilePromise</c>)的实例,托管侧状态按实例指针登记在
/// <see cref="Sessions" /> 里;回调入口是 <see cref="UnmanagedCallersOnlyAttribute" /> 的静态方法,任何托管异常都不能穿出去。
/// </para>
/// </remarks>
[SupportedOSPlatform("macos")]
internal static unsafe partial class MacRemoteFileDrag
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string ClassName = "VelaShellRemoteFilePromise";
    private const nuint DragOperationCopy = 1;
    private static readonly ILogger Log = AppLog.For("RemoteDragOut");
    // objc_msgSend 按每个选择器的实参与返回形状调用(NSPoint、NSRect 按值等),一个 LibraryImport 声明表达不了;
    // 取导出地址后在调用点转成对应的 unmanaged 函数指针。
    private static readonly nint MsgSend = NativeLibrary.GetExport(NativeLibrary.Load(ObjC), "objc_msgSend");
    internal static nint MsgSendAddress => MsgSend;
    private static readonly ConcurrentDictionary<nint, PromiseSession> Sessions = new();
    private static readonly Lazy<nint> SourceClass = new(RegisterClass);
    private static readonly Lazy<nint> Queue = new(() => Send(Send(Class("NSOperationQueue"), "alloc"), "init"));

    /// <summary>一次拖放:承诺的条目、交付办法,以及各个 provider 对应哪一项。</summary>
    internal sealed class PromiseSession(IReadOnlyList<(string Name, bool IsDirectory)> entries, Func<int, string, Task<bool>> deliver)
    {
        private readonly ConcurrentDictionary<nint, int> _providers = new();
        private readonly List<nint> _owned = [];
        private int _unsettled;

        internal IReadOnlyList<(string Name, bool IsDirectory)> Entries { get; } = entries;
        internal Func<int, string, Task<bool>> Deliver { get; } = deliver;
        internal TaskCompletionSource<bool> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal nint Source { get; set; }

        internal void AddProvider(nint provider, int index)
        {
            _providers[provider] = index;
            Interlocked.Increment(ref _unsettled);
            lock (_owned) { _owned.Add(provider); }
        }

        internal bool TryIndex(nint provider, out int index) => _providers.TryGetValue(provider, out index);
        /// <summary>一个承诺写完(成功或失败)。每个承诺都结清了才释放:Finder 可能一个接一个地写。</summary>
        internal void WriteSettled()
        {
            if (Interlocked.Decrement(ref _unsettled) == 0)
            {
                Release();
            }
        }

        internal void DragEnded(bool accepted)
        {
            Ended.TrySetResult(accepted);
            // 接受了的话 Finder 随后(或已经)逐个来写;没接受就不会再有回调。
            if (!accepted)
            {
                Release();
            }
        }

        internal void Release()
        {
            if (Source == 0 || !Sessions.TryRemove(Source, out _))
            {
                return;
            }
            Ended.TrySetResult(true);
            nint[] owned;
            lock (_owned) { owned = [.. _owned]; _owned.Clear(); }
            foreach (nint provider in owned) { Send(provider, "release"); }
            Send(Source, "release");
        }
    }

    /// <summary>
    /// 在当前鼠标事件上开始拖动。必须在主线程、按下拖动的事件处理当中调用(用 <c>[NSApp currentEvent]</c> 定位)。
    /// </summary>
    /// <returns>拖放结束时完成,值为 Finder 是否接受;没能开始(拿不到视图或当前事件)时为 null,调用方退回应用内拖放。</returns>
    internal static Task<bool>? RunAsync(FileBrowserViewModel vm, IReadOnlyList<RemoteFileInfoViewModel> entries, TopLevel top)
    {
        RemoteFileInfoViewModel[] items = [.. entries.Where(entry => !entry.IsParentEntry)];
        if (items.Length == 0 || top.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle handle)
        {
            return null;
        }
        nint view = handle.GetNSViewRetained();
        if (view == 0)
        {
            return null;
        }
        nint pool = objc_autoreleasePoolPush();
        try
        {
            nint app = Send(Class("NSApplication"), "sharedApplication");
            nint currentEvent = Send(app, "currentEvent");
            if (currentEvent == 0)
            {
                return null;
            }
            NSPoint inWindow = ((delegate* unmanaged<nint, nint, NSPoint>)MsgSend)(currentEvent, Selector("locationInWindow"));
            NSPoint at = ((delegate* unmanaged<nint, nint, NSPoint, nint, NSPoint>)MsgSend)(view, Selector("convertPoint:fromView:"), inWindow, 0);

            var session = new PromiseSession(
                [.. items.Select(item => (item.Name, item.IsDirectory))],
                (index, path) => Dispatcher.UIThread.InvokeAsync(() => vm.DeliverDroppedEntryAsync(items[index], path)));
            nint source = CreateSource(session);
            nint[] dragging = new nint[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                nint provider = CreateProvider(session, i);
                nint item = Send(Send(Class("NSDraggingItem"), "alloc"), "initWithPasteboardWriter:", provider);
                var frame = new NSRect(at.X - 16 + (i * 6), at.Y - 16 - (i * 6), 32, 32);
                ((delegate* unmanaged<nint, nint, NSRect, nint, void>)MsgSend)(item, Selector("setDraggingFrame:contents:"), frame, Icon(items[i].IsDirectory));
                dragging[i] = item;
            }
            nint array;
            fixed (nint* pointers = dragging)
            {
                array = ((delegate* unmanaged<nint, nint, nint*, nuint, nint>)MsgSend)(Class("NSArray"), Selector("arrayWithObjects:count:"), pointers, (nuint)dragging.Length);
            }
            foreach (nint item in dragging) { Send(item, "release"); }
            Send(view, "beginDraggingSessionWithItems:event:source:", array, currentEvent, source);
            Log.LogInformation("Drag-out (file promises) started: {Count} entries", items.Length);
            return session.Ended.Task;
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
            Send(view, "release");
        }
    }

    /// <summary>为一次拖放建拖动源兼承诺代理(+1 引用,由会话结束时释放)。</summary>
    internal static nint CreateSource(PromiseSession session)
    {
        nint source = Send(Send(SourceClass.Value, "alloc"), "init");
        session.Source = source;
        Sessions[source] = session;
        return source;
    }

    /// <summary>为第 <paramref name="index" /> 项建一个文件承诺(+1 引用,由会话结束时释放)。</summary>
    internal static nint CreateProvider(PromiseSession session, int index)
    {
        nint type = NSString(session.Entries[index].IsDirectory ? "public.folder" : "public.data");
        nint provider = Send(Send(Class("NSFilePromiseProvider"), "alloc"), "initWithFileType:delegate:", type, session.Source);
        session.AddProvider(provider, index);
        return provider;
    }

    private static nint Icon(bool directory)
    {
        nint workspace = Send(Class("NSWorkspace"), "sharedWorkspace");
        return Send(workspace, "iconForFileType:", NSString(directory ? "public.folder" : "public.data"));
    }

    private static nint RegisterClass()
    {
        nint existing = objc_getClass(ClassName);
        if (existing != 0)
        {
            return existing;
        }
        nint cls = objc_allocateClassPair(Class("NSObject"), ClassName, 0);
        AddMethod(cls, "filePromiseProvider:fileNameForType:",
            (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&FileNameForType, "@@:@@");
        AddMethod(cls, "filePromiseProvider:writePromiseToURL:completionHandler:",
            (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&WritePromise, "v@:@@@?");
        AddMethod(cls, "operationQueueForFilePromiseProvider:",
            (nint)(delegate* unmanaged<nint, nint, nint, nint>)&OperationQueue, "@@:@");
        AddMethod(cls, "draggingSession:sourceOperationMaskForDraggingContext:",
            (nint)(delegate* unmanaged<nint, nint, nint, nint, nuint>)&OperationMask, "Q@:@q");
        AddMethod(cls, "draggingSession:endedAtPoint:operation:",
            (nint)(delegate* unmanaged<nint, nint, nint, NSPoint, nuint, void>)&SessionEnded, "v@:@{CGPoint=dd}Q");
        foreach (string protocol in (string[])["NSFilePromiseProviderDelegate", "NSDraggingSource"])
        {
            nint p = objc_getProtocol(protocol);
            if (p != 0) { class_addProtocol(cls, p); }
        }
        objc_registerClassPair(cls);
        return cls;
    }

    private static void AddMethod(nint cls, string selector, nint implementation, string types)
    {
        if (!class_addMethod(cls, Selector(selector), implementation, types))
        {
            throw new InvalidOperationException("Could not add " + selector);
        }
    }

    [UnmanagedCallersOnly]
    private static nint FileNameForType(nint self, nint command, nint provider, nint type)
    {
        try
        {
            return Sessions.TryGetValue(self, out PromiseSession? session) && session.TryIndex(provider, out int index)
                ? NSString(session.Entries[index].Name)
                : 0;
        }
        catch (Exception ex)
        {
            Log.LogWarning("File promise name failed: {Error}", ex.Message);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static void WritePromise(nint self, nint command, nint provider, nint url, nint completion)
    {
        nint block = _Block_copy(completion);
        try
        {
            if (!Sessions.TryGetValue(self, out PromiseSession? session) || !session.TryIndex(provider, out int index))
            {
                Complete(block, false);
                return;
            }
            string? path = Marshal.PtrToStringUTF8(Send(Send(url, "path"), "UTF8String"));
            _ = Task.Run(async () =>
            {
                bool delivered = false;
                try
                {
                    delivered = path is not null && await session.Deliver(index, path).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.LogWarning("File promise delivery failed: {Error}", ex.Message);
                }
                finally
                {
                    Complete(block, delivered);
                    session.WriteSettled();
                }
            });
        }
        catch (Exception ex)
        {
            Log.LogWarning("File promise write failed: {Error}", ex.Message);
            Complete(block, false);
        }
    }

    [UnmanagedCallersOnly]
    private static nint OperationQueue(nint self, nint command, nint provider) => Queue.Value;

    [UnmanagedCallersOnly]
    private static nuint OperationMask(nint self, nint command, nint session, nint context) => DragOperationCopy;

    [UnmanagedCallersOnly]
    private static void SessionEnded(nint self, nint command, nint draggingSession, NSPoint point, nuint operation)
    {
        try
        {
            if (Sessions.TryGetValue(self, out PromiseSession? session))
            {
                session.DragEnded(operation != 0);
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("Drag-out end handling failed: {Error}", ex.Message);
        }
    }

    /// <summary>调用 Finder 给的完成块:成功传 nil,失败传一个 NSError(Finder 据此撤掉占位文件)。随后释放块。</summary>
    private static void Complete(nint block, bool delivered)
    {
        nint pool = objc_autoreleasePoolPush();
        try
        {
            nint error = delivered ? 0 : ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)MsgSend)(
                Class("NSError"), Selector("errorWithDomain:code:userInfo:"), NSString("VelaShell"), 1, 0);
            var invoke = (delegate* unmanaged<nint, nint, void>)((BlockLiteral*)block)->Invoke;
            invoke(block, error);
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
            _Block_release(block);
        }
    }

    internal static nint Class(string name) => objc_getClass(name);
    internal static nint Selector(string name) => sel_registerName(name);
    internal static nint Send(nint receiver, string selector) =>
        ((delegate* unmanaged<nint, nint, nint>)MsgSend)(receiver, Selector(selector));
    internal static nint Send(nint receiver, string selector, nint a) =>
        ((delegate* unmanaged<nint, nint, nint, nint>)MsgSend)(receiver, Selector(selector), a);
    internal static nint Send(nint receiver, string selector, nint a, nint b) =>
        ((delegate* unmanaged<nint, nint, nint, nint, nint>)MsgSend)(receiver, Selector(selector), a, b);
    internal static nint Send(nint receiver, string selector, nint a, nint b, nint c) =>
        ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)MsgSend)(receiver, Selector(selector), a, b, c);

    /// <summary>自动释放的 NSString(调用方要在自动释放池里)。</summary>
    internal static nint NSString(string value)
    {
        byte[] bytes = [.. System.Text.Encoding.UTF8.GetBytes(value), 0];
        fixed (byte* pointer = bytes)
        {
            return Send(Class("NSString"), "stringWithUTF8String:", (nint)pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NSPoint(double x, double y) { public double X = x; public double Y = y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NSRect(double x, double y, double width, double height)
    {
        public double X = x; public double Y = y; public double Width = width; public double Height = height;
    }

    /// <summary>Clang 块的公共头:isa、flags、reserved、invoke(随后是描述符,这里用不到)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BlockLiteral { public nint Isa; public int Flags; public int Reserved; public nint Invoke; public nint Descriptor; }

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);
    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);
    [LibraryImport(ObjC, EntryPoint = "objc_allocateClassPair", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);
    [LibraryImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static partial void objc_registerClassPair(nint cls);
    [LibraryImport(ObjC, EntryPoint = "class_addMethod", StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool class_addMethod(nint cls, nint selector, nint implementation, string types);
    [LibraryImport(ObjC, EntryPoint = "objc_getProtocol", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getProtocol(string name);
    [LibraryImport(ObjC, EntryPoint = "class_addProtocol")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool class_addProtocol(nint cls, nint protocol);
    [LibraryImport(ObjC, EntryPoint = "objc_autoreleasePoolPush")]
    internal static partial nint objc_autoreleasePoolPush();
    [LibraryImport(ObjC, EntryPoint = "objc_autoreleasePoolPop")]
    internal static partial void objc_autoreleasePoolPop(nint pool);
    [LibraryImport(LibSystem, EntryPoint = "_Block_copy")]
    private static partial nint _Block_copy(nint block);
    [LibraryImport(LibSystem, EntryPoint = "_Block_release")]
    private static partial void _Block_release(nint block);
}
