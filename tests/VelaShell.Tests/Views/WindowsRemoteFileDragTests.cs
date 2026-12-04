using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Runtime.ExceptionServices;
using VelaShell.Services;

namespace VelaShell.Tests.Views;

[TestClass]
[SupportedOSPlatform("windows")]
[OSCondition(OperatingSystems.Windows)]
public sealed class WindowsRemoteFileDragTests
{
    [TestMethod]
    public void FileDescriptors_EncodeDirectoriesUnicodeAnd64BitSizes_WithoutOpeningContent()
    {
        const long large = (1L << 32) + 17;
        byte[] data = WindowsRemoteFileDrag.Descriptors([
            new("/empty", "empty", true, 0, DateTime.MinValue),
            new("/large", "目录\\large.bin", false, large, DateTime.UtcNow)]);
        Assert.AreEqual(2, BinaryPrimitives.ReadInt32LittleEndian(data));
        Assert.AreEqual(16u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4 + 36)));
        int second = 4 + WindowsRemoteFileDrag.DescriptorSize;
        Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(second + 64)));
        Assert.AreEqual(17u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(second + 68)));
        Assert.AreEqual("目录\\large.bin", System.Text.Encoding.Unicode.GetString(data, second + 72, 520).TrimEnd('\0'));
        byte[] withoutTime = WindowsRemoteFileDrag.Descriptors([new("/file", "file", false, 0, DateTime.UtcNow)], false);
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(withoutTime.AsSpan(4)) & 0x20u);
    }

    [TestMethod]
    public async Task DataObject_ExportsRealComInterfaces_AndOnlyReadsAfterDropOnAConsumerThread()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/file")]);
        var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/file");
        FORMATETC contents = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.ContentsFormat, TYMED.TYMED_ISTREAM, 0);
        Assert.AreEqual(0, data.QueryGetData(ref contents));
        Assert.AreEqual(unchecked((int)0x8000000A), data.GetData(ref contents, out _), "FileContents stays E_PENDING until the drop.");
        Assert.AreEqual(0, tree._downloads);
        nint unknown = Marshal.GetComInterfaceForObject(data, typeof(IWindowsRemoteDataObject));
        try
        {
            Guid iid = typeof(IWindowsRemoteDragAsync).GUID;
            Assert.AreEqual(0, Marshal.QueryInterface(unknown, in iid, out nint asyncPointer));
            try
            {
                // Call the native vtable, including the 32-bit BOOL output, rather than only the managed interface.
                GetBool getAsync = Function<GetBool>(asyncPointer, 4);
                Assert.AreEqual(0, getAsync(asyncPointer, out int enabled));
                Assert.AreEqual(1, enabled);
            }
            finally { Marshal.Release(asyncPointer); }
            data.StartOperation(0);
            Assert.AreEqual(0, data.GetData(ref contents, out STGMEDIUM medium));
            nint streamPointer = medium.unionmember;
            try
            {
                byte[] bytes = await Task.Run(() => ReadNative(streamPointer));
                Assert.AreEqual("abc", System.Text.Encoding.UTF8.GetString(bytes));
                Assert.AreEqual(1, tree._downloads);
                Assert.IsFalse(download.IsCompleted, "Reading the cache is not confirmation that the Shell saved the file.");
                data.EndOperation(0, 0, 1);
                Assert.IsTrue(download.IsCompleted);
            }
            finally
            {
                ((IDisposable)Marshal.GetObjectForIUnknown(streamPointer)).Dispose();
                WindowsRemoteFileDrag.ReleaseStgMedium(ref medium);
            }
            Assert.IsFalse(Directory.Exists(download.CacheDirectory));
        }
        finally { Marshal.Release(unknown); GC.KeepAlive(data); }
    }

    [TestMethod]
    public async Task ContentsStream_HandedOutOnTheUiApartment_IsAProxyToTheMta_SoReadsNeverRunOnTheUiThread()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/file")]);
        var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/file");
        data.StartOperation(0);
        Exception? failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                FORMATETC contents = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.ContentsFormat, TYMED.TYMED_ISTREAM, 0);
                Assert.AreEqual(0, data.GetData(ref contents, out STGMEDIUM medium));
                try
                {
                    // Explorer's cross-process calls run where the stream was marshaled. Our own CCW here would mean
                    // they run on this thread; a proxy means the stub, and every blocking Read, live in the MTA.
                    object handed = Marshal.GetObjectForIUnknown(medium.unionmember);
                    Assert.IsTrue(Marshal.IsComObject(handed), "The UI apartment must hand out a proxy to the MTA, not its own stream.");
                    Assert.AreEqual("abc", System.Text.Encoding.UTF8.GetString(ReadNative(medium.unionmember)));
                    Marshal.ReleaseComObject(handed);
                }
                finally { WindowsRemoteFileDrag.ReleaseStgMedium(ref medium); }
            }
            catch (Exception ex) { failure = ex; }
        })
        { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        Assert.IsTrue(ui.Join(TimeSpan.FromSeconds(15)), "Exporting the stream must not hang the UI apartment.");
        if (failure is not null) { ExceptionDispatchInfo.Capture(failure).Throw(); }
        Assert.AreEqual(1, tree._downloads);
        data.EndOperation(0, 0, 1);
        Assert.IsTrue(download.IsCompleted);
        GC.KeepAlive(data);
    }

    [TestMethod]
    public async Task Stream_CloneSeekCopyAndStatShareOneDownload_AndCancelIsNotSuccess()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/file")]);
        download.PermitContents();
        using var stream = new WindowsRemoteFileDrag.ExportStream(download, 0);
        stream.Stat(out STATSTG stat, 1);
        Assert.AreEqual(3L, stat.cbSize);
        Assert.IsNull(stat.pwcsName);
        stream.Seek(1, 0, 0);
        stream.Clone(out IStream clone);
        try
        {
            byte[] bytes = new byte[2];
            await Task.Run(() => clone.Read(bytes, 2, 0));
            Assert.AreEqual("bc", System.Text.Encoding.UTF8.GetString(bytes));
            stream.Seek(0, 0, 0);
            await Task.Run(() => stream.Read(bytes, 2, 0));
            Assert.AreEqual("ab", System.Text.Encoding.UTF8.GetString(bytes));
            Assert.AreEqual(1, tree._downloads);
            stream.Seek(0, 0, 0);
            using var received = new MemoryStream();
            stream.CopyTo(new WriteTarget(received), -1, 0, 0);
            Assert.AreEqual("abc", System.Text.Encoding.UTF8.GetString(received.ToArray()));
            var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/file");
            data.StartOperation(0);
            data.EndOperation(unchecked((int)0x800704C7), 0, 0);
            Assert.IsTrue(download.IsCompleted);
            Assert.ThrowsExactly<COMException>(() => stream.Read(bytes, 1, 0));
        }
        finally { ((IDisposable)clone).Dispose(); }
    }

    [TestMethod]
    public async Task HGlobalDescriptorAndEnumerator_HaveValidOwnershipAndBounds()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/empty", directory: true)]);
        var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/empty");
        FORMATETC descriptor = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.DescriptorFormat, TYMED.TYMED_HGLOBAL);
        Assert.AreEqual(0, data.GetData(ref descriptor, out STGMEDIUM medium));
        try
        {
            nint pointer = WindowsRemoteFileDrag.GlobalLock(medium.unionmember);
            try { Assert.AreEqual(1, Marshal.ReadInt32(pointer)); }
            finally { WindowsRemoteFileDrag.GlobalUnlock(medium.unionmember); }
        }
        finally { WindowsRemoteFileDrag.ReleaseStgMedium(ref medium); }
        Assert.AreEqual(0, medium.unionmember);
        FORMATETC invalid = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.ContentsFormat, TYMED.TYMED_ISTREAM, 0);
        Assert.AreEqual(WindowsRemoteFileDrag.IndexError, data.QueryGetData(ref invalid));
        Assert.AreEqual(0, data.EnumFormatEtc(DATADIR.DATADIR_GET, out IEnumFORMATETC? formats));
        Assert.IsNotNull(formats);
        var received = new FORMATETC[5];
        int[] fetched = [0];
        Assert.AreEqual(0, formats.Next(5, received, fetched));
        Assert.AreEqual(5, fetched[0]);
        Assert.AreEqual(1, formats.Next(1, received, fetched));
        Assert.AreEqual(0, tree._downloads);
        GC.KeepAlive(data);
    }

    [TestMethod]
    public async Task DataObject_RefusesProbedFormatsThroughTheNativeVtable_WithoutThrowing()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/file")]);
        var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/file");
        int thrown = 0;
        void Watch(object? _, FirstChanceExceptionEventArgs e)
        {
            if (e.Exception.TargetSite?.DeclaringType == typeof(WindowsRemoteFileDrag.ExportDataObject)) { Interlocked.Increment(ref thrown); }
        }
        nint unknown = Marshal.GetComInterfaceForObject(data, typeof(IWindowsRemoteDataObject));
        AppDomain.CurrentDomain.FirstChanceException += Watch;
        try
        {
            // Explorer asks for formats such as "Shell IDList Array" or "DropDescription" on every DragOver.
            GetDataNative getData = Function<GetDataNative>(unknown, 3);
            FORMATETC probe = WindowsRemoteFileDrag.Format(unchecked((short)0xC0FE), TYMED.TYMED_HGLOBAL);
            Assert.AreEqual(WindowsRemoteFileDrag.FormatError, getData(unknown, ref probe, out NativeMedium medium));
            Assert.AreEqual(0, medium.Union);
            FORMATETC icon = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.DescriptorFormat, TYMED.TYMED_HGLOBAL);
            icon.dwAspect = DVASPECT.DVASPECT_ICON;
            Assert.AreEqual(unchecked((int)0x8004006B), getData(unknown, ref icon, out _)); // DV_E_DVASPECT
            FORMATETC contents = WindowsRemoteFileDrag.Format(WindowsRemoteFileDrag.ContentsFormat, TYMED.TYMED_ISTREAM, 0);
            Assert.AreEqual(unchecked((int)0x8000000A), getData(unknown, ref contents, out _)); // E_PENDING inside the drag loop
            Assert.AreEqual(unchecked((int)0x80004001), Function<GetDataNative>(unknown, 4)(unknown, ref probe, out _)); // GetDataHere
            Assert.AreEqual(unchecked((int)0x80004001), Function<EnumFormats>(unknown, 8)(unknown, (int)DATADIR.DATADIR_SET, out nint enumerator));
            Assert.AreEqual(0, enumerator);
            Assert.AreEqual(unchecked((int)0x80040003), Function<Unadvise>(unknown, 10)(unknown, 1)); // OLE_E_ADVISENOTSUPPORTED
            Assert.AreEqual(0, Volatile.Read(ref thrown), "Refusing a probe is an HRESULT, not a first-chance COMException.");
            Assert.AreEqual(0, tree._downloads);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Watch;
            Marshal.Release(unknown);
            GC.KeepAlive(data);
        }
    }

    [TestMethod]
    public async Task CancelledSource_DoesNotEnterTheOleLoop_AndSourceCallbacksHaveTheCorrectAbi()
    {
        using var tree = new RemoteDragDownloadTests.ExportTree();
        using RemoteDragDownload download = tree.Download();
        await download.PrepareAsync([tree.Add("/file")]);
        var data = new WindowsRemoteFileDrag.ExportDataObject(download, "VFTP|/file");
        nint source = Marshal.GetComInterfaceForObject(WindowsRemoteFileDrag.CreateSource(download, data), typeof(IWindowsRemoteDragSource));
        try
        {
            QueryDrag query = Function<QueryDrag>(source, 3);
            Assert.AreEqual(0, query(source, 0, 1));
            Assert.AreEqual(WindowsRemoteFileDrag.Cancel, query(source, 1, 1));
            Assert.AreEqual(WindowsRemoteFileDrag.Drop, query(source, 0, 0));
        }
        finally { Marshal.Release(source); }
        download.Dispose();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { WindowsRemoteFileDrag.Run(download, "VFTP|/file"); }
            catch (Exception ex) { failure = ex; }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)));
        if (failure is not null) { ExceptionDispatchInfo.Capture(failure).Throw(); }
        Assert.AreEqual(0, tree._downloads);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ReadNative(nint pointer)
    {
        nint buffer = Marshal.AllocHGlobal(16), count = Marshal.AllocHGlobal(4);
        try
        {
            ReadStream read = Function<ReadStream>(pointer, 3);
            Marshal.ThrowExceptionForHR(read(pointer, buffer, 16, count));
            byte[] bytes = new byte[Marshal.ReadInt32(count)];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(buffer); Marshal.FreeHGlobal(count); }
    }
    private static T Function<T>(nint pointer, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), slot * IntPtr.Size));
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBool(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadStream(nint self, nint buffer, int count, nint read);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryDrag(nint self, int escape, uint keys);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDataNative(nint self, ref FORMATETC format, out NativeMedium medium);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumFormats(nint self, int direction, out nint enumerator);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Unadvise(nint self, int connection);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMedium { public int Type; public nint Union; public nint ReleaseOwner; }

    private sealed class WriteTarget(MemoryStream stream) : IStream
    {
        public void Write(byte[] buffer, int count, nint written)
        {
            stream.Write(buffer, 0, count);
            if (written != 0) { Marshal.WriteInt32(written, count); }
        }
        public void Read(byte[] buffer, int count, nint read) => throw new NotSupportedException();
        public void Seek(long offset, int origin, nint position) => throw new NotSupportedException();
        public void SetSize(long value) => throw new NotSupportedException();
        public void CopyTo(IStream target, long count, nint read, nint written) => throw new NotSupportedException();
        public void Commit(int flags) { }
        public void Revert() => throw new NotSupportedException();
        public void LockRegion(long offset, long count, int type) => throw new NotSupportedException();
        public void UnlockRegion(long offset, long count, int type) => throw new NotSupportedException();
        public void Stat(out STATSTG stat, int flags) => throw new NotSupportedException();
        public void Clone(out IStream result) => throw new NotSupportedException();
    }
}
