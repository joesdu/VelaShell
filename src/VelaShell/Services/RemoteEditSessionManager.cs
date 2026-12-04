using System.Diagnostics;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.ViewModels;

namespace VelaShell.Services;

/// <summary>本地副本下载完成后由谁把它打开。</summary>
public enum RemoteEditOpenWith
{
    /// <summary>谁也不打开:调用方自己弹窗(内置编辑器),会话只负责监视与回传。</summary>
    Nothing,

    /// <summary>设置 → 文件传输 → 默认编辑器 里配置的程序。</summary>
    ConfiguredEditor,

    /// <summary>平台默认处理程序(由宿主回调执行,它才拿得到 TopLevel.Launcher)。</summary>
    SystemDefault,
}

/// <summary>一个远程编辑会话此刻的处境。</summary>
public enum RemoteEditState
{
    /// <summary>正在监视本地副本,等下一次保存。</summary>
    Watching,

    /// <summary>正在把本地副本传回远端。</summary>
    Uploading,

    /// <summary>最近一次回传失败,本地副本是这份改动唯一的存身之处。</summary>
    Failed,
}

/// <summary>开一个远程编辑会话所需要的一切。</summary>
public sealed class RemoteEditRequest
{
    /// <summary>承载下载与回传的远程文件服务。</summary>
    public required ISftpService SftpService { get; init; }

    /// <summary>远程会话标识。</summary>
    public required Guid SessionId { get; init; }

    /// <summary>远端完整路径。</summary>
    public required string RemotePath { get; init; }

    /// <summary>远端文件名(会被当作本地副本的文件名,先过安全校验)。</summary>
    public required string FileName { get; init; }

    /// <summary>本地副本下载完成后由谁打开。</summary>
    public RemoteEditOpenWith OpenWith { get; init; } = RemoteEditOpenWith.Nothing;

    /// <summary><see cref="RemoteEditOpenWith.ConfiguredEditor" /> 时的编辑器命令。</summary>
    public string? EditorCommand { get; init; }

    /// <summary><see cref="RemoteEditOpenWith.SystemDefault" /> 时由宿主执行的打开动作。</summary>
    public Func<string, Task>? OpenLocalAsync { get; init; }

    /// <summary>把话说给用户听的通道(失败、草稿保留位置)。</summary>
    public Action<string>? OnError { get; init; }

    /// <summary>
    /// 把远端内容取到指定本地路径;返回是否真的落地了。
    /// </summary>
    /// <remarks>
    /// 为空时直接走 <see cref="ISftpService.DownloadFileAsync" />。调用方提供它,是为了让这次
    /// 下载走自己那套(进传输浮窗、按设置限速、可取消)—— 双击一个大文件时,
    /// 「什么都没发生」和「浮窗里有一行在跑」是两种体验。
    /// </remarks>
    public Func<string, CancellationToken, Task<bool>>? DownloadAsync { get; init; }

    /// <summary>回传实现;为空时直接走 <see cref="ISftpService.UploadFileAsync" />(不进传输浮窗)。</summary>
    public Func<string, string, Task>? UploadAsync { get; init; }

    /// <summary>保存后是否自动回传(设置 → 文件传输 → 编辑后自动上传)。</summary>
    public bool AutoUpload { get; init; } = true;

    /// <summary>哪台服务器(界面上的名字),写进状态标记,崩溃后在消息中心说清草稿是哪儿的;不知道时为 null。</summary>
    public string? Server { get; init; }

    /// <summary>连接配置;不知道时为 null。写进状态标记:崩溃或回传失败留下草稿时,消息中心的「重新上传」按它找连接。</summary>
    public Guid? ProfileId { get; init; }

    /// <summary>
    /// 保存之后攒多久再回传。生产恒为 <see cref="RemoteEditSession.DefaultDebounceWindow" />(600 ms);
    /// 测试经 init 缩短,不必为每次上传真等满防抖。
    /// </summary>
    internal TimeSpan DebounceWindow { get; init; } = RemoteEditSession.DefaultDebounceWindow;
}

/// <summary>
/// 远程文件的本地编辑会话(WinSCP / electerm 式):远程文件下载到本地 temp 的独立子目录,
/// 交给内置编辑器、配置的编辑器或系统默认程序;<see cref="FileSystemWatcher" /> 侦听保存
/// (600ms 防抖)后自动回传。
/// </summary>
/// <remarks>
/// <para>
/// <b>三个「打开」入口共用这一套</b>(#396)。此前只有右键「使用默认编辑器打开」挂了监视,
/// 而双击走的是"下载到本地 + 交给系统默认程序",全程没有 watcher —— 用户看到的是
/// 「第一次保存有效(那次用的是右键菜单),后面再存就没反应」,而两条路径在界面上长得一样。
/// 现在入口只决定"谁来打开",要不要回传是会话本身的事。
/// </para>
/// <para>
/// <b>会话不跟踪编辑器进程</b>(理由见 <see cref="RemoteEditSession.LaunchAsync" />:
/// 我们启动的进程不是最后拿着文件的那个,而"谁打开了这个文档"没有任何 OS 接口能回答)。
/// 会话由两件事结束:所属远程会话关闭(SFTP / 双栏文件标签关掉;终端标签关掉或断线时它的侧栏面板被拆掉)、
/// 应用退出(<see cref="CleanupAll" />)。<b>界面上完全不露面</b> —— 保存即回传是后台的事,
/// 回传本身会像普通传输一样在浮窗里出现一行,失败则标红并在文件面板报错。
/// </para>
/// <para>
/// 每个会话在自己的子目录里落一个状态标记(干净 / 有未传改动,见 <see cref="RemoteEditDrafts" />):进程崩溃、被结束时
/// 收尾没机会跑,下次启动据此把干净的副本按时间清掉、把草稿在消息中心列出来 —— 草稿永不自动删。
/// </para>
/// </remarks>
public static class RemoteEditSessionManager
{
    private static readonly ILogger Log = AppLog.For("RemoteEdit");

    private static readonly List<RemoteEditSession> Sessions = [];

    private static readonly Lock Gate = new();

    /// <summary>所有编辑副本的临时根目录:%TEMP%/VelaShell/remote-edit(跟着 <see cref="BuiltInEditTempFiles.TempBase" /> 走,测试里随之换掉)。</summary>
    public static string TempRoot { get; } = Path.Combine(BuiltInEditTempFiles.TempBase, "remote-edit");

    /// <summary>当前存活的会话(拷贝,可安全遍历)。</summary>
    public static IReadOnlyList<RemoteEditSession> ActiveSessions
    {
        get
        {
            lock (Gate)
            {
                return [.. Sessions];
            }
        }
    }
    /// <summary>
    /// 打开(或复用)一个远程文件的本地编辑会话:下载到独占临时目录 → 按
    /// <see cref="RemoteEditRequest.OpenWith" /> 打开 → 侦听保存并回传。
    /// </summary>
    /// <param name="request">会话参数。</param>
    /// <param name="cancellationToken">取消下载。</param>
    /// <returns>新建或复用的会话;下载没能落地(取消/失败)时为 <see langword="null" />。</returns>
    /// <exception cref="InvalidOperationException">远端文件名不能安全地落到本地。</exception>
    public static async Task<RemoteEditSession?> OpenAsync(
        RemoteEditRequest request,
        CancellationToken cancellationToken = default)
    {
        // 同一个远程文件重复打开就复用:再下一份等于开第二个 watcher 对着第二份副本,
        // 两边各存各的,最后谁覆盖谁看运气。
        // 打开是 UI 线程发起的动作,而 LaunchAsync 可能要回到 UI 线程(系统默认程序走的是
        // TopLevel.Launcher)。所以本方法这条链<b>刻意不写 ConfigureAwait(false)</b> ——
        // 让续体回到调用者的上下文,别把一个必须在 UI 线程上做的事甩到线程池去。
        RemoteEditSession? existing = FindByTarget(request.SessionId, request.RemotePath);
        if (existing is not null)
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("[open] reuse {RemotePath} -> {LocalPath}", request.RemotePath, existing.LocalPath);
            }
            await existing.RefreshFromRemoteAsync(cancellationToken);
            await existing.LaunchAsync();
            return existing;
        }

        // 每次编辑独占一个子目录,避免同名文件互相覆盖。
        string directory = Path.Combine(TempRoot, Guid.NewGuid().ToString("N")[..8]);
        if (!LocalPathSafety.TryResolveDestination(directory, request.FileName, out string localPath))
        {
            throw new InvalidOperationException(Strings.Get("KeySvc_InvalidName"));
        }
        Directory.CreateDirectory(directory);
        IDisposable? lease = null;
        RemoteEditSession session;
        try
        {
            lease = EditDirectoryLease.Acquire(directory);
            if (!await FetchAsync(request, localPath, cancellationToken))
            {
                TryDeleteDirectory(directory, lease);
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            session = new RemoteEditSession(request, localPath, lease);
            lease = null;
        }
        catch
        {
            TryDeleteDirectory(directory, lease);
            throw;
        }
        finally
        {
            lease?.Dispose();
        }
        lock (Gate)
        {
            Sessions.Add(session);
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("[open] new {RemotePath} -> {LocalPath} (openWith={OpenWith}, autoUpload={AutoUpload})", request.RemotePath, localPath, request.OpenWith, request.AutoUpload);
        }
        // 记下远端此刻的样子(长度与修改时间):崩溃之后从消息中心重传草稿时,拿它看远端在这之后有没有被别人改过。
        await session.CaptureRemoteBaselineAsync();
        await session.LaunchAsync();
        return session;
    }

    /// <summary>
    /// 所属远程会话(SFTP 标签 / 终端侧栏)关闭时,连带结束它名下的编辑会话。
    /// </summary>
    /// <remarks>
    /// 不做这一步的话,watcher 会一直挂到应用退出,而它对着的连接早就没了 ——
    /// 用户之后的保存只会换来一串上传失败。
    /// </remarks>
    /// <param name="sessionId">远程会话标识。</param>
    /// <param name="connectionLost">
    /// 不是关标签,而是连接断了(掉线、等着自动重连):给了就<b>一个本地副本都不删</b>,每个结束的会话经它说一声
    /// (见 <see cref="RemoteEditSession.Detach" />);null = 关标签,照旧收尾。
    /// </param>
    public static async Task CloseScopeAsync(Guid sessionId, Action<string>? connectionLost = null)
    {
        RemoteEditSession[] owned;
        lock (Gate)
        {
            owned = [.. Sessions.Where(s => s.SessionId == sessionId)];
        }
        if (owned.Length == 0)
        {
            return;
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("[close] scope {SessionId:N}: {OwnedLength} session(s)", sessionId, owned.Length);
        }
        foreach (RemoteEditSession session in owned)
        {
            await session.ShutdownAsync(RemoteEditSession.ShutdownUploadTimeout).ConfigureAwait(false);
            Remove(session);
            if (connectionLost is null)
            {
                session.Dispose();
            }
            else
            {
                session.Detach(connectionLost);
            }
        }
    }

    /// <summary>
    /// 应用退出时的同步入口(<c>desktop.Exit</c> 是同步事件)。
    /// </summary>
    /// <remarks>
    /// <b>收尾在线程池上跑,这里只限时等它。</b>上传回调可能要回 UI 线程(传输浮窗),
    /// 而退出事件本身就在 UI 线程上 —— 直接 <c>GetResult()</c> 会把两边锁死。
    /// 等不到就当作没落地:草稿保留、提示路径,退出照常继续,绝不让一条烂链路把关闭卡住。
    /// </remarks>
    public static void CleanupAll()
    {
        // 5 秒是"退出别卡住"和"局域网上一次小文件上传"之间的折中;超时不丢东西,只是留草稿。
        var budget = TimeSpan.FromSeconds(5);
        try
        {
            Task.Run(() => CleanupAllAsync(budget)).Wait(budget + TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 收尾本身不该阻止进程退出。
        }
    }

    /// <summary>
    /// 应用退出时调用:先把各会话未落地的改动传完,再删 remote-edit 临时树。
    /// </summary>
    /// <remarks>
    /// 退出路径和用户主动结束走同一套收尾规则,否则会出现"关编辑器安全、关应用丢改动"
    /// 这种只有特定顺序才复现的丢数据。传不完的那些会保留自己的临时子目录并提示路径,
    /// 所以这里<b>不再无条件删整棵树</b>。
    /// </remarks>
    /// <param name="timeout">等待全部收尾的总时限;退出流程不能被一条烂链路无限拖住。</param>
    public static async Task CleanupAllAsync(TimeSpan timeout)
    {
        RemoteEditSession[] pending;
        lock (Gate)
        {
            pending = [.. Sessions];
            Sessions.Clear();
        }
        try
        {
            await Task.WhenAll(pending.Select(s => s.ShutdownAsync(timeout))).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 超时的那些会在下面的 Dispose 里保留本地副本并提示路径。
        }
        foreach (RemoteEditSession session in pending)
        {
            session.Dispose();
        }
        if (pending.Length > 0)
        {
        }
        // 只清空壳:还留着草稿的子目录由 Dispose 决定保不保,这里不能一把全删。
        TryDeleteEmptyTree(TempRoot);
    }

    /// <summary>删掉临时树里的空目录,留下仍有草稿的那些。</summary>
    private static void TryDeleteEmptyTree(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            if (!Directory.EnumerateFileSystemEntries(root).Any())
            {
                Directory.Delete(root);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 尽力而为:清不掉留给下次启动。
        }
    }

    /// <summary>
    /// 取一次远端内容到本地副本:调用方给了下载实现就用它(进传输浮窗/可取消),
    /// 否则直接走服务。返回本地副本是否真的落地了。
    /// </summary>
    internal static async Task<bool> FetchAsync(RemoteEditRequest request, string localPath, CancellationToken cancellationToken)
    {
        if (request.DownloadAsync is not null)
        {
            // 回调说"成功"还不够,得地上真有这个文件:调用方那套下载会按「文件已存在时」的
            // 冲突策略跳过某些文件,跳过在它看来是正常收场,而对我们来说没有可监视的东西。
            return await request.DownloadAsync(localPath, cancellationToken).ConfigureAwait(false)
                   && File.Exists(localPath);
        }
        await request.SftpService
                     .DownloadFileAsync(request.SessionId, request.RemotePath, localPath, null, cancellationToken: cancellationToken)
                     .ConfigureAwait(false);
        return File.Exists(localPath);
    }

    private static RemoteEditSession? FindByTarget(Guid sessionId, string remotePath)
    {
        lock (Gate)
        {
            return Sessions.FirstOrDefault(s =>
                s.SessionId == sessionId && string.Equals(s.RemotePath, remotePath, StringComparison.Ordinal));
        }
    }

    internal static void Remove(RemoteEditSession session)
    {
        bool removed;
        lock (Gate)
        {
            removed = Sessions.Remove(session);
        }
        if (removed)
        {
        }
    }

    internal static void TryDeleteDirectory(string path, IDisposable? ownedLease = null)
    {
        try
        {
            if (Directory.Exists(path))
            {
                using IDisposable? acquiredLease = ownedLease is null ? EditDirectoryLease.TryAcquireExisting(path) : null;
                if ((ownedLease ?? acquiredLease) is { } lease)
                {
                    EditDirectoryLease.DeleteOwnedDirectory(path, lease);
                }
            }
        }
        catch
        {
            // 临时文件清理是尽力而为:被占用就留给下次启动/系统清理。
        }
    }
}

/// <summary>
/// 一个远程文件的本地编辑会话:盯住本地副本,保存后把它传回远端。
/// </summary>
public sealed class RemoteEditSession : IDisposable
{
    private static readonly ILogger Log = AppLog.For("RemoteEdit");

    /// <summary>
    /// 收尾时最多再等这么久让末次保存落到远端。
    /// </summary>
    /// <remarks>
    /// 这里以前是<b>无条件等 1.5 秒然后删目录</b>。1.5 秒要同时装下:600ms 防抖 +
    /// 等文件解锁(最多 3 次 × 300ms)+ 一次真实网络上传 —— 后者在慢链路或大文件上
    /// 根本不是 1.5 秒能完成的事。超时的后果不是"慢一点",而是把用户刚存的内容连同
    /// 本地副本一起删掉,远端还是旧的,且不报错。
    /// <para>
    /// 现在改成:等真实的上传结果;等不到就<b>保留本地副本</b>并告诉用户它在哪儿。
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan ShutdownUploadTimeout = TimeSpan.FromMinutes(2);

    /// <summary>编辑器保存往往触发多个事件(写入 + 改名 + 属性),攒这么久再传一次(生产值;见 <see cref="RemoteEditRequest.DebounceWindow" />)。</summary>
    internal static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(600);

    private readonly union LifecycleState(ActiveLifecycle, ClosingLifecycle, DisposedLifecycle);

    private readonly record struct ActiveLifecycle(RemoteEditState State);

    private readonly record struct ClosingLifecycle(RemoteEditState State, bool ShutdownTimedOut);

    private readonly record struct DisposedLifecycle(RemoteEditState State, bool ShutdownTimedOut);

    private readonly Action<string>? _onError;
    private readonly RemoteEditRequest _request;
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private readonly FileSystemWatcher _watcher;
    private readonly Lock _lifecycleGate = new();
    private LifecycleState _lifecycle = new ActiveLifecycle(RemoteEditState.Watching);
    private Timer? _debounce;
    private IDisposable? _directoryLease;

    /// <summary>有一次改动还没落到远端(防抖还没到点,或者刚攒下)。0/1,用 Interlocked 读写。</summary>
    private int _pendingSave;

    private int _uploadCount;

    /// <summary>状态标记的写入闸:watcher 线程(变脏)与上传线程(变干净)都会写。</summary>
    private readonly Lock _markerGate = new();

    /// <summary>上一次写进标记的状态,同一个状态不重复写(一次保存会来好几个事件)。</summary>
    private string? _markedState;

    /// <summary>上一次写下的标记(在 <see cref="_markerGate" /> 下读写):补远端样子时照它重写一遍。</summary>
    private RemoteEditMarker? _marker;

    /// <summary>
    /// 本地副本最近一次与远端一致时,远端文件的长度与修改时间(<see cref="CaptureRemoteBaselineAsync" /> 查的,在 <see cref="_markerGate" /> 下读写);
    /// 查不到为 null。每次写标记都带上它。
    /// </summary>
    private (long Length, DateTime ModifiedUtc)? _remoteBaseline;

    /// <summary>
    /// 最近一份与远端一致的副本的长度与修改时间(<see cref="MarkClean" /> 记下的,在 <see cref="_markerGate" /> 下读写);
    /// 副本还是它,就没有可传的东西。
    /// </summary>
    private (long Length, DateTime LastWriteUtc)? _clean;

    internal RemoteEditSession(RemoteEditRequest request, string localPath, IDisposable? directoryLease = null)
    {
        _directoryLease = directoryLease ?? EditDirectoryLease.Acquire(Path.GetDirectoryName(localPath)!);
        _request = request;
        _onError = request.OnError;
        LocalPath = localPath;
        // 刚下载下来:本地副本与远端一致。崩溃之后启动时据此判断这个子目录能不能按时间清(见 RemoteEditDrafts)。
        MarkClean(Snapshot());
        _watcher = new(Path.GetDirectoryName(localPath)!, Path.GetFileName(localPath))
        {
            // FileName 不能少:很多编辑器的"安全保存"是写临时文件再改名顶上去
            // (Notepad--、VS Code、vim 的 writebackup 都是这个套路),
            // 只订 LastWrite/Size 的话这类保存一次都看不见。
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _watcher.Changed += (_, e) => OnFileEvent("changed", e.Name);
        _watcher.Created += (_, e) => OnFileEvent("created", e.Name);
        _watcher.Renamed += (_, e) => OnFileEvent("renamed", e.Name);
        _watcher.Error += (_, e) => Log.LogWarning("[watch] error {RemotePath}: {Message}", RemotePath, e.GetException().Message);

        // 「编辑后自动上传」关掉 = <b>根本不监视</b>,而不是"攒着等人来点一下"。
        // 界面上没有任何手动上传的入口(那一组已经整块撤掉了),攒下来的改动就没人兑现得了;
        // 更糟的是收尾时 ShutdownAsync 还会把它传上去 —— 开关写着"不自动上传",
        // 关掉标签页却传了,那是骗人。关掉就是:本地副本随便改,一个字节也不回传。
        _watcher.EnableRaisingEvents = request.AutoUpload;
        if (!request.AutoUpload)
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("[open] auto-upload off; watching nothing for {RemotePath}", RemotePath);
            }
        }
    }

    /// <summary>会话标识(界面按它下发命令)。</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>所属远程会话标识。</summary>
    public Guid SessionId => _request.SessionId;

    /// <summary>远端完整路径。</summary>
    public string RemotePath => _request.RemotePath;

    /// <summary>本地临时副本路径。</summary>
    public string LocalPath { get; }

    /// <summary>文件名。</summary>
    public string FileName => Path.GetFileName(RemotePath);

    /// <summary>有改动还没落到远端(回归用例读它)。</summary>
    public bool HasPendingChange => Volatile.Read(ref _pendingSave) == 1;

    /// <summary>此刻的处境(回归用例与诊断日志读它)。</summary>
    public RemoteEditState State
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _lifecycle switch
                {
                    ActiveLifecycle active => active.State,
                    ClosingLifecycle closing => closing.State,
                    DisposedLifecycle disposed => disposed.State,
                    _ => throw new InvalidOperationException("Unknown remote edit lifecycle state."),
                };
            }
        }
    }

    private bool IsDisposed
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _lifecycle is DisposedLifecycle;
            }
        }
    }

    private bool IsClosing
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _lifecycle is ClosingLifecycle or DisposedLifecycle;
            }
        }
    }

    private bool IsShutdownTimedOut
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _lifecycle switch
                {
                    ClosingLifecycle closing => closing.ShutdownTimedOut,
                    DisposedLifecycle disposed => disposed.ShutdownTimedOut,
                    _ => false,
                };
            }
        }
    }

    private bool IsUploadFailed => State == RemoteEditState.Failed;

    private void BeginShutdown()
    {
        lock (_lifecycleGate)
        {
            _lifecycle = _lifecycle switch
            {
                ActiveLifecycle active => new ClosingLifecycle(active.State, ShutdownTimedOut: false),
                ClosingLifecycle or DisposedLifecycle => _lifecycle,
                _ => throw new InvalidOperationException("Unknown remote edit lifecycle state."),
            };
        }
    }

    private void MarkShutdownTimedOut()
    {
        lock (_lifecycleGate)
        {
            _lifecycle = _lifecycle switch
            {
                ClosingLifecycle closing => new ClosingLifecycle(closing.State, ShutdownTimedOut: true),
                DisposedLifecycle disposed => new DisposedLifecycle(disposed.State, ShutdownTimedOut: true),
                ActiveLifecycle active => new ActiveLifecycle(active.State),
                _ => throw new InvalidOperationException("Unknown remote edit lifecycle state."),
            };
        }
    }

    private void SetState(RemoteEditState state)
    {
        lock (_lifecycleGate)
        {
            _lifecycle = _lifecycle switch
            {
                ActiveLifecycle => new ActiveLifecycle(state),
                ClosingLifecycle closing => new ClosingLifecycle(state, closing.ShutdownTimedOut),
                DisposedLifecycle disposed => new DisposedLifecycle(state, disposed.ShutdownTimedOut),
                _ => throw new InvalidOperationException("Unknown remote edit lifecycle state."),
            };
        }
    }

    /// <summary>拆除会话。上传没能落地时<b>保留</b>本地副本,不删临时目录。</summary>
    public void Dispose()
    {
        if (!StopWatching())
        {
            return;
        }
        try
        {
            if (KeepDraft(_onError))
            {
                return;
            }
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("[close] done {RemotePath} (uploads={UploadCount})", RemotePath, _uploadCount);
            }
            RemoteEditSessionManager.TryDeleteDirectory(Path.GetDirectoryName(LocalPath)!, _directoryLease);
        }
        finally
        {
            _ = ReleaseLeaseWhenIdleAsync();
        }
    }

    /// <summary>
    /// 所属连接断了(掉线、等着自动重连)时拆会话:与 <see cref="Dispose" /> 一样停掉监视,但本地副本<b>一律不删</b>,
    /// 并经 <paramref name="notify" /> 把这件事说出来。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 断线时外部编辑器多半还开着这份副本。以前干净的会话照 <see cref="Dispose" /> 删目录、一声不吭:用户接着存,
    /// 要么存不进去,要么编辑器把文件和目录重新建出来(VS Code)—— 从此没人监视、一个字节也传不回去,
    /// 直到下次启动才以「草稿」露面(复查 file-panes F8)。重连拿到的是新会话,这些编辑会话跟不过去(回传绑的是旧面板),
    /// 所以只能结束它们,但得留着副本、把话说清楚。
    /// </para>
    /// <para>
    /// 干净的副本标记仍是「干净」(记着长度与修改时间):之后没再动过,启动时与别的干净副本一样到点清掉;
    /// 断线后又存过,对不上标记,启动时按草稿在消息中心列出来(见 <see cref="RemoteEditDrafts" />)。
    /// </para>
    /// </remarks>
    /// <param name="notify">把话说给用户听的通道(断线时文件面板已经被拆掉,它的报错栏没人看得见)。</param>
    internal void Detach(Action<string> notify)
    {
        if (!StopWatching())
        {
            return;
        }
        try
        {
            if (!KeepDraft(notify))
            {
                Log.LogWarning("[close] connection lost, copy kept {RemotePath} -> {LocalPath} (uploads={UploadCount})", RemotePath, LocalPath, _uploadCount);
                notify(Strings.Format("Svc_RemoteEditEndedByDisconnect", FileName, LocalPath));
            }
        }
        finally
        {
            _ = ReleaseLeaseWhenIdleAsync();
        }
    }

    private async Task ReleaseLeaseWhenIdleAsync()
    {
        await _uploadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _directoryLease, null)?.Dispose();
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    /// <summary>停掉监视与防抖;已经拆过时返回 false。</summary>
    private bool StopWatching()
    {
        lock (_lifecycleGate)
        {
            if (_lifecycle is DisposedLifecycle)
            {
                return false;
            }
            _lifecycle = _lifecycle switch
            {
                ActiveLifecycle active => new DisposedLifecycle(active.State, ShutdownTimedOut: false),
                ClosingLifecycle closing => new DisposedLifecycle(closing.State, closing.ShutdownTimedOut),
                _ => throw new InvalidOperationException("Unknown remote edit lifecycle state."),
            };
        }
        _watcher.EnableRaisingEvents = false;
        Interlocked.Exchange(ref _debounce, null)?.Dispose();
        _watcher.Dispose();
        return true;
    }

    /// <summary>有改动没落到远端时保留副本、标成草稿并说一声;返回是否保留了。</summary>
    private bool KeepDraft(Action<string>? notify)
    {
        if (!IsShutdownTimedOut && _uploadGate.CurrentCount != 0 && !IsUploadFailed
            && Volatile.Read(ref _pendingSave) == 0 && MatchesClean(Snapshot()))
        {
            return false;
        }
        // 远端没拿到这份内容 —— 本地副本是它唯一的存身之处,删了就真没了。
        // 标记照实写成「有未传改动」:下次启动在消息中心列出来,永不按时间删(见 RemoteEditDrafts)。
        MarkDirty();
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("[close] draft kept {RemotePath} -> {LocalPath}", RemotePath, LocalPath);
        }
        notify?.Invoke(Strings.Format("Svc_RemoteEditDraftKept", FileName, LocalPath));
        return true;
    }

    /// <summary>
    /// 收尾:停收新变化 → 把还没传的那一次传完 → 等在途上传结束。
    /// </summary>
    /// <param name="timeout">等待上传的时限。</param>
    /// <returns>全部内容都已落到远端时为 <see langword="true" />。</returns>
    public async Task<bool> ShutdownAsync(TimeSpan timeout)
    {
        BeginShutdown();
        _watcher.EnableRaisingEvents = false;
        // 防抖还没到点的那一次不能就这么丢掉 —— 那正是"改完立刻关编辑器"的常见情形。
        // 计时器停掉,但 _pendingSave 保持置位,下面的 UploadAsync 会把它兑现。
        Interlocked.Exchange(ref _debounce, null)?.Dispose();
        try
        {
            // UploadAsync 要先拿上传闸,所以 await 它同时也等掉了正在跑的那一次上传。
            await UploadAsync().WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            MarkShutdownTimedOut();
            MarkDirty();
            return false;
        }
        return !IsUploadFailed && Volatile.Read(ref _pendingSave) == 0;
    }

    /// <summary>
    /// 复用会话时把远端的最新内容取回本地副本。
    /// </summary>
    /// <remarks>
    /// <b>有未落地的改动时一步都不做</b>,只提示一句 —— 那份本地副本是用户改了还没传上去的
    /// 内容,盖掉它就是直接丢数据;宁可让用户看到旧内容,也不能把他刚写的东西冲掉。
    /// 干净时才刷新:期间关掉 watcher,回来前把这次下载本身触发的事件清掉,
    /// 否则"打开文件"会凭空换来一次把刚下下来的内容原样传回去的上传。
    /// </remarks>
    /// <param name="cancellationToken">取消下载。</param>
    public async Task RefreshFromRemoteAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisposed || IsClosing)
        {
            return;
        }
        if (HasPendingChange || IsUploadFailed || _uploadGate.CurrentCount == 0 || !MatchesClean(Snapshot()))
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("[open] skip refresh (pending changes) {RemotePath}", RemotePath);
            }
            _onError?.Invoke(Strings.Format("Svc_RemoteEditReusedDraft", FileName, LocalPath));
            return;
        }
        _watcher.EnableRaisingEvents = false;
        try
        {
            // 先删掉旧副本再取。下载走的是调用方那套(带"文件已存在时"冲突策略),
            // 留着它会让用户对着一个自己根本没见过的临时文件回答"要不要覆盖"。
            // 这一步只在<b>干净</b>时才走到:每一处本地改动都已经落到远端了,删掉不丢东西。
            File.Delete(LocalPath);

            // 不写 ConfigureAwait(false):调用方(OpenAsync)之后还要在 UI 线程上打开文件。
            if (await RemoteEditSessionManager.FetchAsync(_request, LocalPath, cancellationToken))
            {
                MarkClean(Snapshot());
                await CaptureRemoteBaselineAsync();
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("[open] refresh failed {RemotePath}: {Error}", RemotePath, ex.Message);
            _onError?.Invoke(ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _pendingSave, 0);
            Interlocked.Exchange(ref _debounce, null)?.Dispose();
            _watcher.EnableRaisingEvents = _request.AutoUpload;
        }
    }

    /// <summary>
    /// 把本地副本交给配置的编辑器 / 系统默认程序打开。
    /// </summary>
    /// <remarks>
    /// <b>起完就不管了 —— 不盯进程。</b>曾经在这里盯过两版(进程退出 → 收会话;
    /// 引导进程退出 → 轮询同名实例),都是为了让传输浮窗里那一行在"编辑器关掉时"消失。
    /// 两版都栽在同一处:<b>我们启动的进程不是最后拿着文件的那个</b> —— 单实例编辑器
    /// (VS Code、Notepad--)把路径通过 IPC 交给已有实例后引导进程立刻退出,
    /// 而真正打开文件的是一个我们从没启动过、也没有任何 OS 层面联系的进程。
    /// 文件占用也帮不上忙:文本编辑器读完就关句柄,你盯着屏幕改的那半小时里文件完全空闲。
    /// <para>
    /// 回传从来只靠 <see cref="FileSystemWatcher" />,跟进程一点关系都没有。既然那一行改成
    /// 只在出问题时才出现(见 <c>FileTransferViewModel.SyncEdits</c>),就不再需要
    /// 「编辑器关了没」这个答不出来的问题 —— 整段跟踪一并删掉。
    /// </para>
    /// </remarks>
    internal async Task LaunchAsync()
    {
        switch (_request.OpenWith)
        {
            case RemoteEditOpenWith.ConfiguredEditor when !string.IsNullOrWhiteSpace(_request.EditorCommand):
                LaunchEditor(_request.EditorCommand);
                break;
            case RemoteEditOpenWith.SystemDefault when _request.OpenLocalAsync is not null:
                await _request.OpenLocalAsync(LocalPath).ConfigureAwait(false);
                break;
            case RemoteEditOpenWith.Nothing:
            default:
                // 内置编辑器自己弹窗;会话只负责监视与回传。
                break;
        }
    }

    private void LaunchEditor(string editorCommand)
    {
        ProcessStartInfo startInfo = BuildEditorStartInfo(editorCommand.Trim().Trim('"'), LocalPath);
        try
        {
            if (startInfo.UseShellExecute)
            {
                // Windows App Paths 需要 ShellExecute，可能复用已有进程。
                Process.Start(startInfo)?.Dispose();
            }
            else
            {
                Process.StartAndForget(startInfo);
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("[open] launch failed {EditorCommand}: {Error}", editorCommand, ex.Message);
            _onError?.Invoke(ex.Message);
        }
    }

    /// <summary>
    /// 按平台组装编辑器启动方式:
    /// Windows — ShellExecute(支持 exe 完整路径、PATH 命令名与 App Paths 注册名,如 notepad++);
    /// macOS — 配置的不是现存可执行文件时按应用名/.app 包走 `open -a`(GUI 应用的正规启动方式);
    /// Linux — 直接 exec,命令名经 PATH 解析(如 gedit、kate、code)。
    /// </summary>
    private static ProcessStartInfo BuildEditorStartInfo(string editor, string filePath)
    {
        ProcessStartInfo startInfo;
        if (OperatingSystem.IsMacOS() && !File.Exists(editor))
        {
            startInfo = new() { FileName = "open", UseShellExecute = false };
            startInfo.ArgumentList.Add("-a");
            startInfo.ArgumentList.Add(editor);
            startInfo.ArgumentList.Add(filePath);
            return startInfo;
        }
        startInfo = new()
        {
            FileName = editor,
            UseShellExecute = OperatingSystem.IsWindows(),
            // 显式指定工作目录 = 被编辑文件所在的临时目录。不指定的话子进程继承 VelaShell 的
            // 工作目录(应用安装目录),编辑器的相对路径操作、swap/备份文件就会落到那儿 ——
            // 商店版的安装目录还是只读的,直接写失败(#120)。
            WorkingDirectory = Path.GetDirectoryName(filePath)
                               ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        startInfo.ArgumentList.Add(filePath);
        return startInfo;
    }

    private void OnFileEvent(string kind, string? name)
    {
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("[watch] {Kind} {Name} ({RemotePath})", kind, name, RemotePath);
        }
        ScheduleUpload();
    }

    private void ScheduleUpload()
    {
        if (IsDisposed || IsClosing)
        {
            return;
        }
        // 副本还是最近一份与远端一致的那一份(长度与修改时间都没变):这个事件不是保存。macOS 的 FSEvents 会在 watcher
        // 启用之后才补投下载那一下的创建事件,一份没动过的副本就被原样传了回去 —— 没有写权限的文件凭空报一次上传失败、
        // 留成「草稿」,有写权限的则可能盖掉别人这几百毫秒里对远端的改动(复查 build-ci-tests F2)。已经有一次改动在排队时不看,照常排。
        if (Volatile.Read(ref _pendingSave) == 0 && MatchesClean(Snapshot()))
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("[watch] unchanged since last clean, ignored ({RemotePath})", RemotePath);
            }
            return;
        }
        // 先记账再排防抖:计时器可能被收尾拆掉,而"有一次改动还没传"这件事必须留下来,
        // 否则改完立刻关编辑器就会把那次保存丢在防抖窗口里。磁盘上的标记同样先变脏:此刻崩溃,这份副本就是草稿。
        Interlocked.Exchange(ref _pendingSave, 1);
        MarkDirty();
        Interlocked.Exchange(ref _debounce, null)?.Dispose();
        // ReSharper disable once RedundantAssignment
        // ReSharper disable once AllUnderscoreLocalParameterName
        _debounce = new(_ => _ = UploadAsync(), null, _request.DebounceWindow, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 把待传的改动送上去。<b>拿到闸就说明在途的那一次已经结束</b>,所以 await 本方法
    /// 同时也是"等上传完成"。传完之后再看一眼:期间又存了就再传一轮,不留尾巴。
    /// </summary>
    private async Task UploadAsync()
    {
        if (IsDisposed)
        {
            return;
        }
        await _uploadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            while (!IsDisposed && Interlocked.Exchange(ref _pendingSave, 0) == 1)
            {
                if (!File.Exists(LocalPath))
                {
                    // 文件没了(编辑器改名保存后又删了?)—— 没有可传的东西。
                    Log.LogWarning("[upload] skip, local copy missing {LocalPath}", LocalPath);
                    return;
                }
                SetState(RemoteEditState.Uploading);
                try
                {
                    // 编辑器保存后可能短暂持锁:先等到文件可读再上传,保证传输浮窗里只出现一行。
                    await WaitUntilReadableAsync().ConfigureAwait(false);
                    // 传之前记下这份副本的长度与修改时间:传完写进「干净」标记的是它。传的途中又存了一次,
                    // 副本就对不上这两项,启动时照样按草稿算(下面的循环也会再传一轮)。
                    FileInfo uploaded = Snapshot();
                    if (MatchesClean(uploaded))
                    {
                        // 排队的那几个事件过后,副本又是与远端一致的那一份了(改名挪开再挪回来、保存后又原样还原):不传。
                        // 远端本来就是这份内容,之前那次失败(如果有)也就没什么要补的了。
                        SetState(RemoteEditState.Watching);
                        if (Volatile.Read(ref _pendingSave) == 0)
                        {
                            MarkClean(uploaded);
                        }
                        if (Log.IsEnabled(LogLevel.Information))
                        {
                            Log.LogInformation("[upload] skip, unchanged since last clean {RemotePath}", RemotePath);
                        }
                        continue;
                    }
                    if (_request.UploadAsync is not null)
                    {
                        await _request.UploadAsync(LocalPath, RemotePath).ConfigureAwait(false);
                    }
                    else
                    {
                        await _request.SftpService.UploadFileAsync(SessionId, LocalPath, RemotePath).ConfigureAwait(false);
                    }
                    _uploadCount++;
                    // 远端现在就是这一份:记下它的长度与修改时间,之后的标记(干净或又变脏)都带着
                    await CaptureRemoteBaselineAsync().ConfigureAwait(false);
                    SetState(RemoteEditState.Watching);
                    if (Volatile.Read(ref _pendingSave) == 0)
                    {
                        MarkClean(uploaded);
                    }
                    else
                    {
                        // 传的途中又来了事件:标记先不写干净(启动时照样按草稿算),但远端已经是这一份了 ——
                        // 下一轮副本若还是它,就不必再传。
                        RememberClean(uploaded);
                    }
                    if (Log.IsEnabled(LogLevel.Information))
                    {
                        Log.LogInformation("[upload] ok #{UploadCount} {RemotePath}", _uploadCount, RemotePath);
                    }
                }
                catch (Exception ex)
                {
                    // 失败要留痕:本地副本是这份改动唯一的存身之处,Dispose 据此决定不删目录。
                    SetState(RemoteEditState.Failed);
                    Interlocked.Exchange(ref _pendingSave, 1);
                    Log.LogWarning("[upload] failed {RemotePath}: {Error}", RemotePath, ex.Message);
                    _onError?.Invoke(Strings.Format("Svc_RemoteUpdateFailed", FileName, ex.Message));
                    return;
                }
            }
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    private FileInfo Snapshot()
    {
        var info = new FileInfo(LocalPath);
        info.Refresh();
        return info;
    }

    /// <summary>标记:本地副本(就是 <paramref name="copy" /> 这一份)与远端一致。</summary>
    private void MarkClean(FileInfo copy)
    {
        if (IsDisposed || IsShutdownTimedOut)
        {
            MarkDirty();
            return;
        }
        if (RememberClean(copy) is { } clean)
        {
            WriteMarker(RemoteEditDrafts.Clean, clean.Length, clean.LastWriteUtc);
        }
    }

    /// <summary>
    /// 只在内存里记下「远端此刻就是 <paramref name="copy" /> 这一份」(给 <see cref="MatchesClean" /> 比);读不了时返回 null。
    /// </summary>
    /// <remarks>
    /// 传完一次就该记,哪怕传的途中又来了事件、磁盘上的标记还不能写成干净:不然下一轮拿副本去比的还是更早那一份,
    /// 一次保存因为事件拖得比上传长,就会被原样再传一遍。
    /// </remarks>
    private (long Length, DateTime LastWriteUtc)? RememberClean(FileInfo copy)
    {
        long length;
        DateTime lastWriteUtc;
        try
        {
            if (!copy.Exists)
            {
                return null;
            }
            length = copy.Length;
            lastWriteUtc = copy.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        lock (_markerGate)
        {
            _clean = (length, lastWriteUtc);
        }
        return (length, lastWriteUtc);
    }

    /// <summary><paramref name="copy" /> 是不是最近一份与远端一致的副本(长度与修改时间都对得上);读不了时当作不是。</summary>
    private bool MatchesClean(FileInfo copy)
    {
        (long Length, DateTime LastWriteUtc)? clean;
        lock (_markerGate)
        {
            clean = _clean;
        }
        try
        {
            return clean is { } c && copy.Exists && copy.Length == c.Length && copy.LastWriteTimeUtc == c.LastWriteUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>标记:有改动还没落到远端。</summary>
    private void MarkDirty() => WriteMarker(RemoteEditDrafts.Dirty, 0, default);

    private void WriteMarker(string state, long length, DateTime lastWriteUtc)
    {
        lock (_markerGate)
        {
            if (state == RemoteEditDrafts.Clean && (IsDisposed || IsShutdownTimedOut))
            {
                state = RemoteEditDrafts.Dirty;
                length = 0;
                lastWriteUtc = default;
            }
            if (state == RemoteEditDrafts.Dirty && _markedState == RemoteEditDrafts.Dirty)
            {
                return;
            }
            _marker = new RemoteEditMarker(state, Path.GetFileName(LocalPath), RemotePath, _request.Server, _request.ProfileId, length,
                lastWriteUtc, _remoteBaseline?.Length, _remoteBaseline?.ModifiedUtc);
            RemoteEditDrafts.Write(Path.GetDirectoryName(LocalPath)!, _marker);
            _markedState = state;
        }
    }

    /// <summary>
    /// 查一次远端文件此刻的长度与修改时间,记成「本地与远端最近一次一致时远端的样子」,并把它补进已经写下的标记。
    /// 只在本地副本刚与远端一致时调(下载落地、干净地重新下载、传上去之后)。尽力而为,从不抛:查不到就记成不知道 ——
    /// 从消息中心重传这份草稿时,不知道就一律先问。
    /// </summary>
    /// <remarks>
    /// 传上去与查之间若恰好有别人改了远端,记下的就是别人的那一份,之后重传草稿不会问 —— 这一下只有一次往返那么长,不另外防。
    /// 反过来的乱序(早先那次查询的结果比后来的晚到)只会让记下的比远端旧,重传时多问一次,不会少问。
    /// </remarks>
    internal async Task CaptureRemoteBaselineAsync()
    {
        (long Length, DateTime ModifiedUtc)? baseline = null;
        try
        {
            RemoteFileInfo? info = await _request.SftpService.GetFileInfoAsync(SessionId, RemotePath).ConfigureAwait(false);
            if (info is { IsDirectory: false })
            {
                baseline = (info.Size, info.LastModified.ToUniversalTime());
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("[baseline] stat failed {RemotePath}: {Error}", RemotePath, ex.Message);
        }
        lock (_markerGate)
        {
            _remoteBaseline = baseline;
            if (_marker is { } marker)
            {
                _marker = marker with { RemoteLength = baseline?.Length, RemoteModifiedUtc = baseline?.ModifiedUtc };
                RemoteEditDrafts.Write(Path.GetDirectoryName(LocalPath)!, _marker);
            }
        }
    }

    private async Task WaitUntilReadableAsync()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await using FileStream _ = File.Open(LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
    }
}
