using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Views;

/// <summary>
/// 远端条目拖到系统文件管理器的跨平台部分:「放下后目标给出落点,再交传输队列下载」的共用核心、
/// Linux XdndDirectSave 的解析与暂存回退、以及 X11 / Objective-C 互操作(只在对应平台上跑)。
/// </summary>
[TestClass]
public sealed partial class RemoteDragOutTests
{
    private readonly Guid _session = Guid.NewGuid();
    private ISftpService _sftp = null!;
    private FileBrowserViewModel _vm = null!;
    private string _root = null!;

    [TestInitialize]
    public void Initialize()
    {
        _sftp = Substitute.For<ISftpService>();
        _vm = new FileBrowserViewModel(_sftp, _session);
        _vm.TransferOptions.TransferMaxRetries = 0;
        _vm.TransferOptions.TransferLogging = false;
        _vm.TransferOptions.NotifyOnComplete = false;
        _vm.TransferOptions.ResumeEnabled = false;
        _root = Path.Combine(Path.GetTempPath(), "vela-dragout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static RemoteFileInfoViewModel Entry(string name, long size = 3, bool directory = false) => new(new RemoteFileInfo
    {
        Name = name,
        FullPath = "/srv/" + name,
        Size = size,
        IsDirectory = directory,
        Permissions = directory ? "drwxr-xr-x" : "-rw-r--r--",
        LastModified = DateTime.UtcNow,
        Owner = "u",
        Group = "u",
    });

    private void DownloadsSucceed() => _sftp
        .DownloadFileAsync(_session, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IProgress<TransferProgress>?>(),
            Arg.Any<long>(), Arg.Any<CancellationToken>())
        .Returns(call => File.WriteAllTextAsync(call.ArgAt<string>(2), "abc"));

    // ---- 共用核心:目标给出落点之后交传输队列 ----

    [TestMethod]
    public async Task DownloadEntries_UsesTheLocalNameTheTargetChose_AndReportsSuccessOnlyWhenEveryFileArrived()
    {
        DownloadsSucceed();

        bool delivered = await _vm.DownloadEntriesAsync([(Entry("report.txt"), "report (2).txt")], _root, persist: true);

        Assert.IsTrue(delivered);
        string content = await File.ReadAllTextAsync(Path.Combine(_root, "report (2).txt"));
        Assert.AreEqual("abc", content);
        await _sftp.Received(1).DownloadFileAsync(_session, "/srv/report.txt", Path.Combine(_root, "report (2).txt"),
            Arg.Any<IProgress<TransferProgress>?>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task DownloadEntries_AFailedFileIsNotDelivered_SoFinderAndTheStagingFallbackSeeAFailure()
    {
        _sftp.DownloadFileAsync(_session, "/srv/a.txt", Arg.Any<string>(), Arg.Any<IProgress<TransferProgress>?>(),
                Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => File.WriteAllTextAsync(call.ArgAt<string>(2), "abc"));
        _sftp.DownloadFileAsync(_session, "/srv/b.txt", Arg.Any<string>(), Arg.Any<IProgress<TransferProgress>?>(),
                Arg.Any<long>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new UnauthorizedAccessException("denied"));

        bool delivered = await _vm.DownloadEntriesAsync([(Entry("a.txt"), "a.txt"), (Entry("b.txt"), "b.txt")], _root, persist: false);

        Assert.IsFalse(delivered, "批次跑完不等于每个文件都到了。");
    }

    [TestMethod]
    public async Task StageForExternalDrag_ReturnsTheLocalPaths_AndRefusesUnsafeNamesWithoutDownloading()
    {
        DownloadsSucceed();

        IReadOnlyList<string>? staged = await _vm.StageForExternalDragAsync([Entry("one.txt"), Entry("two.txt")], _root);

        Assert.IsNotNull(staged);
        Assert.AreSequenceEqual([Path.Combine(_root, "one.txt"), Path.Combine(_root, "two.txt")], [.. staged]);
        Assert.IsTrue(staged.All(File.Exists));

        _sftp.ClearReceivedCalls();
        IReadOnlyList<string>? unsafeName = await _vm.StageForExternalDragAsync([Entry("../escape.txt")], _root);

        Assert.IsNull(unsafeName);
        await _sftp.DidNotReceiveWithAnyArgs().DownloadFileAsync(default, null!, null!);
    }

    // ---- 暂存目录的生命周期 ----

    [TestMethod]
    public void Staging_NotHandedOffIsDeletedAtOnce_HandedOffIsKeptForTheReceiver_AndALeasedOneSurvivesCleanup()
    {
        string root = Path.Combine(_root, "stage");
        var cancelled = RemoteDragStaging.Create(root);
        Assert.IsTrue(File.Exists(Path.Combine(cancelled.Directory, RemoteDragDownload.LeaseName)));
        cancelled.Complete(handedOff: false);
        Assert.IsFalse(Directory.Exists(cancelled.Directory));

        var handed = RemoteDragStaging.Create(root);
        handed.Complete(handedOff: true);
        Assert.IsTrue(Directory.Exists(handed.Directory), "接收方在拖放结束后才拷,交出去的要留着。");

        using var active = RemoteDragStaging.Create(root);
        Directory.SetLastWriteTimeUtc(handed.Directory, DateTime.UtcNow.AddDays(-2));
        Directory.SetLastWriteTimeUtc(active.Directory, DateTime.UtcNow.AddDays(-2));
        RemoteDragDownload.Cleanup(root);

        Assert.IsFalse(Directory.Exists(handed.Directory), "交出去一天以后回收。");
        Assert.IsTrue(Directory.Exists(active.Directory), "还在拖放中的(租约被占着)不能删。");
    }

    // ---- XdndDirectSave ----

    [TestMethod]
    [DataRow("file:///home/u/Desktop/report.txt", "/home/u/Desktop", "report.txt")]
    [DataRow("file://localhost/home/u/report.txt", "/home/u", "report.txt")]
    [DataRow("file://box/home/u/report.txt", "/home/u", "report.txt")]
    [DataRow("file://box.lan/home/u/report.txt", "/home/u", "report.txt")]
    [DataRow("file:///report.txt", "/", "report.txt")]
    [DataRow("file:///home/u/%E6%A1%8C%E9%9D%A2/a%20b.txt\0", "/home/u/桌面", "a b.txt")]
    public void DirectSaveUri_LocalTargets_GiveTheDirectoryAndTheChosenName(string uri, string directory, string name)
    {
        Assert.IsTrue(XdndDirectSave.TryParseUri(uri, "box", out string parsedDirectory, out string parsedName));
        Assert.AreEqual(directory, parsedDirectory);
        Assert.AreEqual(name, parsedName);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("report.txt")]
    [DataRow("http://box/home/u/report.txt")]
    [DataRow("file://other-host/home/u/report.txt")]
    [DataRow("file:///home/u/")]
    [DataRow("file:///home/../etc/passwd")]
    [DataRow("file:///home/u/%00/x")]
    public void DirectSaveUri_AnythingElse_IsRejected(string? uri)
    {
        Assert.IsFalse(XdndDirectSave.TryParseUri(uri, "box", out _, out _));
    }

    [TestMethod]
    public void Staging_IsOnlyForAFewSmallFiles_NeverForDirectoriesOrLargeSelections()
    {
        Assert.IsTrue(XdndDirectSave.ShouldStage([Entry("a.txt"), Entry("b.txt")]));
        Assert.IsFalse(XdndDirectSave.ShouldStage([]));
        Assert.IsFalse(XdndDirectSave.ShouldStage([Entry("dir", directory: true)]));
        Assert.IsFalse(XdndDirectSave.ShouldStage([Entry("big.iso", XdndDirectSave.StagingLimitBytes + 1)]));
        Assert.IsFalse(XdndDirectSave.ShouldStage(
            [.. Enumerable.Range(0, XdndDirectSave.StagingMaxFiles + 1).Select(i => Entry(i + ".txt", 1))]));
    }

    // ---- X11:来源窗口上的 XdndDirectSave0 属性(CI 的 Linux 作业跑在 xvfb 下) ----

    [TestMethod]
    public void X11Property_OfferedNameIsReplacedByTheTargetsUri_AndWithdrawnAfterTheDrag()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Assert.Inconclusive("Needs an X server ($DISPLAY).");
            return;
        }
        RunX11PropertyRoundTrip();
    }

    [SupportedOSPlatform("linux")]
    private static void RunX11PropertyRoundTrip()
    {
        nint display = XOpenDisplay(0);
        Assert.AreNotEqual(0, display, "XOpenDisplay");
        nint window = XCreateSimpleWindow(display, XDefaultRootWindow(display), 0, 0, 1, 1, 0, 0, 0);
        _ = XSync(display, 0);
        try
        {
            using var property = X11DirectSaveProperty.TryOpen(window);
            Assert.IsNotNull(property);
            Assert.IsTrue(property.Offer("report.txt"));
            Assert.AreEqual("report.txt", property.Read());

            // 目标(另一条连接)按协议把落点写回同一个属性。
            byte[] uri = "file:///tmp/drop/report.txt"u8.ToArray();
            XChangeProperty(display, window, XInternAtom(display, XdndDirectSave.FormatName, 0),
                XInternAtom(display, "text/plain", 0), 8, 0, uri, uri.Length);
            _ = XSync(display, 0);
            Assert.AreEqual("file:///tmp/drop/report.txt", property.Read());

            property.Withdraw();
            Assert.IsNull(property.Read());
        }
        finally
        {
            _ = XDestroyWindow(display, window);
            _ = XCloseDisplay(display);
        }
    }

    private const string LibX11 = "libX11.so.6";
    [LibraryImport(LibX11, EntryPoint = "XOpenDisplay")]
    private static partial nint XOpenDisplay(nint name);
    [LibraryImport(LibX11, EntryPoint = "XCloseDisplay")]
    private static partial int XCloseDisplay(nint display);
    [LibraryImport(LibX11, EntryPoint = "XDefaultRootWindow")]
    private static partial nint XDefaultRootWindow(nint display);
    [LibraryImport(LibX11, EntryPoint = "XCreateSimpleWindow")]
    private static partial nint XCreateSimpleWindow(nint display, nint parent, int x, int y, uint width, uint height, uint border, nint borderColor, nint background);
    [LibraryImport(LibX11, EntryPoint = "XDestroyWindow")]
    private static partial int XDestroyWindow(nint display, nint window);
    [LibraryImport(LibX11, EntryPoint = "XInternAtom", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport(LibX11, EntryPoint = "XChangeProperty")]
    private static partial int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode, [In] byte[] data, int count);
    [LibraryImport(LibX11, EntryPoint = "XSync")]
    private static partial int XSync(nint display, int discard);

    // ---- macOS:文件承诺的运行时注册与回调(CI 的 macOS 作业;真实拖到 Finder 需手工验收) ----

    [TestMethod]
    [OSCondition(OperatingSystems.OSX)]
    [SupportedOSPlatform("macos")] // OSCondition skips the test elsewhere, but the platform analyzer cannot see it.
    public async Task MacFilePromise_NamesTheEntry_WritesThroughTheDeliverer_AndReportsFailureToFinder()
    {
        string delivered = Path.Combine(_root, "report.txt");
        (string? name, nuint mask, nint successError) = await RunPromiseAsync(delivered, succeed: true);
        Assert.AreEqual("report.txt", name);
        Assert.AreEqual((nuint)1, mask, "只给复制。");
        Assert.AreEqual(0, successError, "成功时完成块收到 nil。");
        string written = await File.ReadAllTextAsync(delivered);
        Assert.AreEqual("abc", written);

        (_, _, nint failureError) = await RunPromiseAsync(Path.Combine(_root, "failed.txt"), succeed: false);
        Assert.AreNotEqual(0, failureError, "失败时完成块收到 NSError,Finder 据此撤掉占位文件。");
    }

    private static TaskCompletionSource<nint>? _completion;

    [SupportedOSPlatform("macos")]
    private static unsafe Task<(string? Name, nuint Mask, nint Error)> RunPromiseAsync(string target, bool succeed)
    {
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        var session = new MacRemoteFileDrag.PromiseSession([("report.txt", false)], async (index, path) =>
        {
            Assert.AreEqual(0, index);
            Assert.AreEqual(target, path);
            if (succeed) { await File.WriteAllTextAsync(path, "abc"); }
            return succeed;
        });
        nint pool = MacRemoteFileDrag.objc_autoreleasePoolPush();
        try
        {
            nint source = MacRemoteFileDrag.CreateSource(session);
            nint provider = MacRemoteFileDrag.CreateProvider(session, 0);
            nint nsName = MacRemoteFileDrag.Send(source, "filePromiseProvider:fileNameForType:", provider, MacRemoteFileDrag.NSString("public.data"));
            string? name = Marshal.PtrToStringUTF8(MacRemoteFileDrag.Send(nsName, "UTF8String"));
            nuint mask = ((delegate* unmanaged<nint, nint, nint, nint, nuint>)MacRemoteFileDrag.MsgSendAddress)(
                source, MacRemoteFileDrag.Selector("draggingSession:sourceOperationMaskForDraggingContext:"), 0, 0);

            // 全局块:_Block_copy 原样返回、_Block_release 不做事,测试不用管它的生命周期。
            nint libSystem = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
            nuint* descriptor = (nuint*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(nuint)));
            descriptor[1] = (nuint)sizeof(MacRemoteFileDrag.BlockLiteral);
            var block = (MacRemoteFileDrag.BlockLiteral*)NativeMemory.AllocZeroed((nuint)sizeof(MacRemoteFileDrag.BlockLiteral));
            block->Isa = NativeLibrary.GetExport(libSystem, "_NSConcreteGlobalBlock");
            block->Flags = 1 << 28;
            block->Invoke = (nint)(delegate* unmanaged<nint, nint, void>)&OnPromiseCompleted;
            block->Descriptor = (nint)descriptor;

            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            nint url = MacRemoteFileDrag.Send(MacRemoteFileDrag.Class("NSURL"), "fileURLWithPath:", MacRemoteFileDrag.NSString(target));
            MacRemoteFileDrag.Send(source, "filePromiseProvider:writePromiseToURL:completionHandler:", provider, url, (nint)block);
            return Finish(_completion.Task, name, mask);
        }
        finally
        {
            MacRemoteFileDrag.objc_autoreleasePoolPop(pool);
        }

        static async Task<(string?, nuint, nint)> Finish(Task<nint> completion, string? name, nuint mask)
        {
            nint error = await completion.WaitAsync(TimeSpan.FromSeconds(10));
            return (name, mask, error);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnPromiseCompleted(nint block, nint error) => _completion?.TrySetResult(error);
}
