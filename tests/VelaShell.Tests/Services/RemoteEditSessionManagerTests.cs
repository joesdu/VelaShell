using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class RemoteEditSessionManagerTests
{
    [TestCleanup]
    public void CleanupRemoteEditSessions() => RemoteEditSessionManager.CleanupAll();

    [TestMethod]
    [TestCategory("ExternalEdit")]
    [DataRow("..")]
    [DataRow(".")]
    [DataRow("/escape.txt")]
    [DataRow("../escape.txt")]
    [DataRow("nested/name.txt")]
    [DataRow("nested\\name.txt")]
    public async Task OpenAsync_RejectsUnsafeRemoteLeafNameBeforeTempOrEditor(string fileName)
    {
        RemoteEditSessionManager.CleanupAll();
        ISftpService sftpService = Substitute.For<ISftpService>();

        // 数子目录,而不是断言 temp 根不存在:那个根是 %TEMP% 下的固定路径,
        // 上一次运行留下的草稿目录(上传失败时刻意保留的那些)会让"根不存在"永久失败,
        // 而它本来要说的只是"这次调用没在下面建东西"。
        int before = CountTempChildren();

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RemoteEditSessionManager.OpenAsync(
                new()
                {
                    SftpService = sftpService,
                    SessionId = Guid.NewGuid(),
                    RemotePath = "/home/user/" + fileName,
                    FileName = fileName,
                    OpenWith = RemoteEditOpenWith.ConfiguredEditor,
                    EditorCommand = "not-a-real-editor",
                }
            )
        );

        Assert.AreEqual(Strings.Get("KeySvc_InvalidName"), exception.Message);
        await sftpService
            .DidNotReceive()
            .DownloadFileAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<IProgress<TransferProgress>?>(),
                cancellationToken: Arg.Any<CancellationToken>()
            );
        Assert.AreEqual(before, CountTempChildren(), "非法文件名却已经在 temp 下建了目录。");
    }

    /// <summary>remote-edit 临时根下现有的子目录数(不存在算 0)。</summary>
    private static int CountTempChildren() =>
        Directory.Exists(RemoteEditSessionManager.TempRoot)
            ? Directory.GetFileSystemEntries(RemoteEditSessionManager.TempRoot).Length
            : 0;

    // ———————————————————— 反复保存(#396) ————————————————————
    //
    // 这条链路真正的失败形态不是"一次都不传",而是"传了一次之后就不动了" ——
    // 用户的原话:「第一次保存有效,后面再编辑保存就没有效果了」。
    // 旧用例只覆盖了收尾那一下,没有任何一条按住 watcher 连存几次。

    /// <summary>连着存三次就得传三次。一次都不能少,顺序也不能乱。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task ConsecutiveSaves_AreEachUploaded()
    {
        using var fixture = new SessionFixture();

        // 原子替换只通知完整文件,避免覆盖写的截断/写入事件在上一轮上传收尾时分别触发回传。
        await fixture.AtomicSaveAndWaitForUploadAsync("first", 1);
        await fixture.AtomicSaveAndWaitForUploadAsync("second", 2);
        await fixture.AtomicSaveAndWaitForUploadAsync("third", 3);

        Assert.AreSequenceEqual(
            ["first", "second", "third"], fixture.UploadedContents, "保存了三次,远端只拿到了其中一部分 —— 这就是 #396 报的那个形态。");
    }

    /// <summary>
    /// 「安全保存」(写临时文件 → 替换原文件)也算保存。
    /// </summary>
    /// <remarks>
    /// 很多编辑器不直接改原文件,而是写一个临时文件再顶上去(Notepad--、VS Code、
    /// 带 writebackup 的 vim)。这类保存只会触发 <see cref="FileSystemWatcher.Renamed" />
    /// / <see cref="FileSystemWatcher.Created" />,不订 <c>NotifyFilters.FileName</c> 的话一次都看不见。
    /// </remarks>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task AtomicSave_ViaReplace_IsUploaded()
    {
        using var fixture = new SessionFixture();

        await fixture.AtomicSaveAndWaitForUploadAsync("replaced by the editor", 1);

        Assert.AreEqual("replaced by the editor", fixture.UploadedContents.Single());
    }

    /// <summary>防抖窗口里连存两次只传一次,但传的必须是最后那份内容。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task SavesInsideOneDebounceWindow_UploadTheLatestContentOnce()
    {
        using var fixture = new SessionFixture();

        await File.WriteAllTextAsync(fixture.LocalPath, "intermediate");
        await fixture.WaitForPendingAsync();
        await File.WriteAllTextAsync(fixture.LocalPath, "final");
        await fixture.WaitForUploadCountAsync(1);

        Assert.AreEqual("final", fixture.UploadedContents[^1]);
    }

    /// <summary>
    /// 「编辑后自动上传」关掉 = <b>根本不监视</b>,一个字节也不回传。
    /// </summary>
    /// <remarks>
    /// 界面上没有任何手动上传的入口(「正在编辑」那一组已整块撤掉),所以"攒着等人点"
    /// 这个中间态没有出口。更糟的是收尾时 <c>ShutdownAsync</c> 还会把攒的那次传上去 ——
    /// 开关写着"不自动上传",关掉标签页却传了,那是骗人。
    /// </remarks>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task WithAutoUploadOff_NothingIsWatchedAndNothingIsUploaded()
    {
        using var fixture = new SessionFixture(autoUpload: false);

        await File.WriteAllTextAsync(fixture.LocalPath, "local only");
        // 等够防抖的 4 倍再断言"没动静",否则测的只是"还没轮到"。
        await Task.Delay(SessionFixture.Debounce * 4);

        Assert.IsFalse(fixture.Session.HasPendingChange, "开关关着却还在记账 —— 这笔账没有任何出口。");
        Assert.IsEmpty(fixture.UploadedContents, "自动上传关着却还是传了。");

        // 收尾也不能偷偷补一发。
        Assert.IsTrue(await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30)));
        Assert.IsEmpty(fixture.UploadedContents, "关标签页时把那份改动传上去了 —— 开关在骗人。");
    }

    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task AutoUploadOff_RefreshAndDisposePreserveLocalChanges()
    {
        using var fixture = new SessionFixture(autoUpload: false);
        await File.WriteAllTextAsync(fixture.LocalPath, "local changes that must survive");
        await fixture.Session.RefreshFromRemoteAsync();
        Assert.AreEqual("local changes that must survive", await File.ReadAllTextAsync(fixture.LocalPath));
        fixture.Session.Dispose();
        Assert.AreEqual("local changes that must survive", await File.ReadAllTextAsync(fixture.LocalPath));
        Assert.AreEqual(RemoteEditDrafts.Dirty, RemoteEditDrafts.Read(fixture.Directory)?.State);
        Assert.IsEmpty(fixture.UploadedContents);
    }

    [TestMethod]
    [TestCategory("ExternalEdit")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OpenAsync_ThrownDownloadRemovesPartialDirectory(bool cancel)
    {
        string? directory = null;
        Exception thrown = await Assert.ThrowsAsync<Exception>(() => RemoteEditSessionManager.OpenAsync(new()
        {
            SftpService = Substitute.For<ISftpService>(),
            SessionId = Guid.NewGuid(),
            RemotePath = "/etc/app.conf",
            FileName = "app.conf",
            DownloadAsync = (local, _) =>
            {
                directory = Path.GetDirectoryName(local);
                File.WriteAllText(local, "partial");
                return Task.FromException<bool>(cancel ? new OperationCanceledException() : new IOException("failed"));
            },
        }), "Download must fail.");
        Assert.IsTrue(thrown is IOException or OperationCanceledException, $"Unexpected failure: {thrown}");
        Assert.IsNotNull(directory);
        Assert.IsFalse(Directory.Exists(directory));
    }

    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task ShutdownTimeout_PreservesCopyAndLeaseUntilUploadCompletes()
    {
        // 上传只需明显长于下面 20 ms 的收尾时限
        using var fixture = new SessionFixture { UploadDelay = TimeSpan.FromMilliseconds(300) };
        await fixture.SaveAsync("upload in progress");
        Assert.IsFalse(await fixture.Session.ShutdownAsync(TimeSpan.FromMilliseconds(20)));
        fixture.Session.Dispose();
        Assert.IsTrue(File.Exists(fixture.LocalPath));
        using (IDisposable? lease = EditDirectoryLease.TryAcquireExisting(fixture.Directory))
        {
            Assert.IsNull(lease, "The in-flight upload must retain ownership.");
        }
        await fixture.WaitForUploadCountAsync(1);
        await fixture.WaitForStateAsync(RemoteEditState.Watching);
        Assert.IsTrue(File.Exists(fixture.LocalPath));
        Assert.AreEqual(RemoteEditDrafts.Dirty, RemoteEditDrafts.Read(fixture.Directory)?.State);
    }

    /// <summary>同一个远程文件重复打开只该有一个会话、一份本地副本。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task OpeningTheSameRemoteFileTwice_ReusesOneSession()
    {
        RemoteEditSessionManager.CleanupAll();
        var sessionId = Guid.NewGuid();
        ISftpService sftpService = Substitute.For<ISftpService>();

        RemoteEditRequest Request() => new()
        {
            SftpService = sftpService,
            SessionId = sessionId,
            RemotePath = "/etc/app.conf",
            FileName = "app.conf",
            OpenWith = RemoteEditOpenWith.Nothing,
            DownloadAsync = async (local, ct) =>
            {
                await File.WriteAllTextAsync(local, "original", ct);
                return true;
            },
            UploadAsync = (_, _) => Task.CompletedTask,
        };

        RemoteEditSession? first = await RemoteEditSessionManager.OpenAsync(Request());
        RemoteEditSession? second = await RemoteEditSessionManager.OpenAsync(Request());

        Assert.IsNotNull(first);
        Assert.AreSame(first, second, "同一个远程文件开出了两个会话 —— 两个 watcher 对着两份副本互相覆盖。");
        Assert.HasCount(1, RemoteEditSessionManager.ActiveSessions);
    }

    /// <summary>复用时若本地还有没传上去的改动,绝不能拿远端内容盖掉它。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task ReopeningWithUnuploadedChanges_KeepsTheLocalDraft()
    {
        RemoteEditSessionManager.CleanupAll();
        var sessionId = Guid.NewGuid();
        ISftpService sftpService = Substitute.For<ISftpService>();
        List<string> errors = [];

        RemoteEditRequest Request() => new()
        {
            SftpService = sftpService,
            SessionId = sessionId,
            RemotePath = "/etc/app.conf",
            FileName = "app.conf",
            OpenWith = RemoteEditOpenWith.Nothing,
            OnError = errors.Add,
            DownloadAsync = async (local, ct) =>
            {
                await File.WriteAllTextAsync(local, "server side", ct);
                return true;
            },
            // 让回传一直失败,改动就一直停在"没落地"的状态 —— 这正是复用时最怕被覆盖的那份。
            UploadAsync = (_, _) => throw new IOException("connection reset"),
        };

        RemoteEditSession session = (await RemoteEditSessionManager.OpenAsync(Request()))!;
        try
        {
            await File.WriteAllTextAsync(session.LocalPath, "my unsaved work");
            for (int i = 0; i < 3_000 && session.State != RemoteEditState.Failed; i++)
            {
                await Task.Delay(5);
            }
            Assert.AreEqual(RemoteEditState.Failed, session.State, "回传没能进入失败态,后面测的就不是那件事了。");

            await RemoteEditSessionManager.OpenAsync(Request());

            Assert.AreEqual("my unsaved work", await File.ReadAllTextAsync(session.LocalPath),
                            "重新打开时用远端内容盖掉了还没上传的本地改动 —— 那份改动就此没了。");
            Assert.IsNotEmpty(errors, "没告诉用户为什么看到的不是远端最新内容。");
        }
        finally
        {
            // 回传一直失败,收尾会按规则把这份副本留成草稿;测完自己删掉,不留给任何一次启动扫描。
            RemoteEditSessionManager.CleanupAll();
            string? directory = Path.GetDirectoryName(session.LocalPath);
            if (directory is not null && Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // ———————————————————— 编辑器退出后的上传收尾 ————————————————————
    //
    // 这里以前是"退出后无条件等 1.5 秒,然后停 watcher、删临时目录"。1.5 秒要同时装下
    // 600ms 防抖 + 等文件解锁 + 一次真实网络上传 —— 慢链路上根本不够。超时的后果不是慢,
    // 而是把用户刚存的内容连同本地副本一起删掉,远端还是旧的,且不报错。

    /// <summary>末次保存还在防抖窗口里就收尾:那一次必须被补传上去。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task Shutdown_FlushesASaveThatIsStillInsideTheDebounceWindow()
    {
        using var fixture = new SessionFixture();

        await fixture.SaveAsync("edited by the user");
        // 这里刻意在防抖(SessionFixture.Debounce)到点之前就收尾。
        bool landed = await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(landed);
        Assert.HasCount(1, fixture.UploadedContents, "防抖窗口里的那次保存被丢掉了。");
        Assert.AreEqual("edited by the user", fixture.UploadedContents[0]);
    }

    /// <summary>上传比旧的 1.5 秒还慢时,收尾要等它真的完成。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task Shutdown_WaitsForAnUploadSlowerThanTheOldFixedDelay()
    {
        // 1.8 秒:仍比旧的 1.5 秒固定等待长,这条要验的就是「比它慢也等」
        using var fixture = new SessionFixture { UploadDelay = TimeSpan.FromSeconds(1.8) };

        await fixture.SaveAsync("slow link");
        bool landed = await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(landed, "上传还没跑完就宣告收尾完成。");
        Assert.HasCount(1, fixture.UploadedContents);
    }

    /// <summary>上传成功后临时副本才可以删。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task AfterASuccessfulUpload_TheLocalCopyIsCleanedUp()
    {
        using var fixture = new SessionFixture();

        await fixture.SaveAsync("done");
        await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30));
        fixture.Session.Dispose();

        Assert.IsFalse(Directory.Exists(fixture.Directory));
    }

    /// <summary>
    /// 上传失败时保留本地副本,并把它在哪儿告诉用户。
    /// </summary>
    /// <remarks>
    /// 远端没拿到这份内容,本地副本就是它唯一的存身之处 —— 旧实现照删不误。
    /// </remarks>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task WhenTheUploadFails_TheDraftIsKeptAndReported()
    {
        using var fixture = new SessionFixture { FailUploads = true };

        await fixture.SaveAsync("precious changes");
        bool landed = await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30));
        fixture.Session.Dispose();

        Assert.IsFalse(landed);
        Assert.IsTrue(File.Exists(fixture.LocalPath), "上传失败却把本地副本删了 —— 改动就此丢失。");
        Assert.Contains(
            e => e.Contains(fixture.LocalPath, StringComparison.Ordinal), fixture.Errors,
            "没有告诉用户草稿留在哪儿。");
    }

    /// <summary>没有任何改动就收尾:不该凭空上传一次。</summary>
    [TestMethod]
    [TestCategory("ExternalEdit")]
    public async Task Shutdown_WithoutAnyEdit_UploadsNothing()
    {
        using var fixture = new SessionFixture();

        Assert.IsTrue(await fixture.Session.ShutdownAsync(TimeSpan.FromSeconds(30)));
        Assert.IsEmpty(fixture.UploadedContents);
    }

    /// <summary>
    /// 一个直接驱动的编辑会话:不起编辑器进程,上传走可控回调。
    /// </summary>
    private sealed class SessionFixture : IDisposable
    {
        private readonly List<string> _uploads = [];

        /// <param name="autoUpload">
        /// 会话的自动上传开关。<b>只能走构造参数</b>:对象初始化器在构造函数<i>之后</i>才赋值,
        /// 而 watcher 在构造时就挂上了 —— 写成 init 属性的话它永远只会读到默认值。
        /// </param>
        public SessionFixture(bool autoUpload = true)
        {
            Directory = Path.Combine(Path.GetTempPath(), $"vela-extedit-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(Directory);
            LocalPath = Path.Combine(Directory, "app.conf");
            File.WriteAllText(LocalPath, "original");
            Session = new(
                new()
                {
                    SftpService = Substitute.For<ISftpService>(),
                    SessionId = Guid.NewGuid(),
                    RemotePath = "/etc/app.conf",
                    FileName = "app.conf",
                    OpenWith = RemoteEditOpenWith.Nothing,
                    AutoUpload = autoUpload,
                    OnError = Errors.Add,
                    UploadAsync = UploadAsync,
                    DebounceWindow = Debounce,
                },
                LocalPath);
        }

        /// <summary>
        /// 会话的防抖(生产 600 ms)。一次保存触发的那几个事件彼此只差几毫秒,250 ms 照样把它们攒成一次;
        /// 只是每次上传不必真等满 600 ms。
        /// </summary>
        public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

        public string Directory { get; }

        public string LocalPath { get; }

        public RemoteEditSession Session { get; }

        /// <summary>每次上传时本地文件的内容(按上传顺序)。</summary>
        public string[] UploadedContents
        {
            get
            {
                lock (_uploads)
                {
                    return [.. _uploads];
                }
            }
        }

        public List<string> Errors { get; } = [];

        /// <summary>模拟慢链路。</summary>
        public TimeSpan UploadDelay { get; init; }

        /// <summary>模拟上传失败(断网、权限)。可中途改回,用来测重试。</summary>
        public bool FailUploads { get; set; }

        /// <summary>写一次文件,并等到 watcher 真的看见它 —— 不用固定 Sleep 赌时序。</summary>
        public async Task SaveAsync(string content)
        {
            await File.WriteAllTextAsync(LocalPath, content);
            await WaitForPendingAsync();
        }

        /// <summary>按"安全保存"的方式落盘:写临时文件再替换掉原文件。</summary>
        public async Task AtomicSaveAndWaitForUploadAsync(string content, int expectedUploads)
        {
            string staging = LocalPath + ".tmp";
            await File.WriteAllTextAsync(staging, content);
            File.Replace(staging, LocalPath, null, true);
            await WaitForUploadCountAsync(expectedUploads);
        }

        /// <summary>等 watcher 记下"有一次改动还没传"。</summary>
        public async Task WaitForPendingAsync()
        {
            for (int i = 0; i < 2_000 && !Session.HasPendingChange; i++)
            {
                await Task.Delay(5);
            }
            Assert.IsTrue(Session.HasPendingChange, "文件监视没能在超时内看到这次写入。");
        }

        public async Task WaitForUploadCountAsync(int expected)
        {
            for (int i = 0; i < 3_000 && UploadedContents.Length < expected; i++)
            {
                await Task.Delay(5);
            }
            Assert.HasCount(expected, UploadedContents,
                            $"等不到第 {expected} 次回传 —— 监视或防抖在第一次之后就不再工作了。");
        }

        public async Task WaitForStateAsync(RemoteEditState state)
        {
            for (int i = 0; i < 3_000 && Session.State != state; i++)
            {
                await Task.Delay(5);
            }
            Assert.AreEqual(state, Session.State);
        }

        public void Dispose()
        {
            Session.Dispose();
            try
            {
                if (System.IO.Directory.Exists(Directory))
                {
                    System.IO.Directory.Delete(Directory, true);
                }
            }
            catch (IOException)
            {
                // 清理是尽力而为。
            }
        }

        private async Task UploadAsync(string localPath, string remotePath)
        {
            if (UploadDelay > TimeSpan.Zero)
            {
                await Task.Delay(UploadDelay);
            }
            if (FailUploads)
            {
                throw new IOException("connection reset");
            }
            string content = await File.ReadAllTextAsync(localPath);
            lock (_uploads)
            {
                _uploads.Add(content);
            }
        }
    }
}
