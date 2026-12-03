namespace VelaShell.Core.Ssh;

/// <summary>
/// SSH 客户端的库中立抽象:Core/App 只依赖此接口与本命名空间的中立类型
/// (<see cref="SftpEntry" />、<see cref="PortForwardRequest" />、SshClientException 层级),
/// 具体 SSH 库被隔离在 Infrastructure 的实现里,更换底层库时
/// 只需提供新的实现与异常翻译。
/// </summary>
/// <remarks>
/// <b>释放是异步的,而且只能是异步的。</b>关一条 SSH 连接要关掉各条通道、
/// 让收发泵收尾、再关传输 —— 全是 I/O。把它挤进同步的 <see cref="IDisposable" />
/// 只有两种写法:阻塞等,或者甩出去不等。前者**会死锁**(迁移到 VelaShell.Ssh 时实测撞上,
/// 表现是关会话时界面卡死,而且单独跑不复现);后者则让释放时机不可控。
/// <para>
/// 所以这条链路从上到下都走 <see cref="IAsyncDisposable" />:调用方一律 <c>await using</c>
/// 或 <c>await x.DisposeAsync()</c>。<see cref="ISftpClientWrapper" />、
/// <see cref="IShellStreamWrapper" />、<see cref="IPortForwardHandle" /> 同此。
/// </para>
/// </remarks>
public interface ISshClientWrapper : IAsyncDisposable
{
    /// <summary>当前是否已与远程主机建立连接。</summary>
    bool IsConnected { get; }

    /// <summary>
    /// 当底层 SSH 连接丢失时被取消的令牌(远端关闭/网络中断)。
    /// 提供快速断线检测,无需轮询或定时器。
    /// </summary>
    CancellationToken Disconnected { get; }

    /// <summary>建立连接时的超时时长。</summary>
    TimeSpan ConnectionTimeout { get; set; }

    /// <summary>异步连接到远程主机。</summary>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 在当前连接上异步创建一条交互式 shell 流(打开通道 + pty-req + shell,2~3 个网络往返),
    /// 使用给定的终端类型、行列尺寸、像素尺寸、缓冲区大小及可选的终端模式参数。
    /// </summary>
    Task<IShellStreamWrapper> CreateShellStreamAsync(
        string terminalName,
        uint columns,
        uint rows,
        uint width,
        uint height,
        int bufferSize,
        IReadOnlyDictionary<TerminalMode, uint>? terminalModeValues = null,
        CancellationToken cancellationToken = default);

    /// <summary>取走握手时缓存的、已清洗的服务端提示。仅供独占连接的文件标签显示;共用终端连接的调用方应留给 shell。</summary>
    IReadOnlyList<ShellStreamNotice> TakeServerNotices() => [];

    /// <summary>在远端主机上执行一次性命令并返回其标准输出。</summary>
    Task<string> RunCommandAsync(string commandText, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在远端主机上执行一次性命令,取回**标准输出、标准错误与退出码**。
    /// <para>
    /// 与 <see cref="RunCommandAsync" /> 的区别只在于不丢东西:后者为了调用点简单
    /// 把标准错误与退出码都扔了,而任何要**如实报告失败**的调用方(插件的远程执行能力
    /// 就是其一)都需要这两样 —— 没有它们,"命令失败了"和"命令没有输出"长得一模一样。
    /// </para>
    /// </summary>
    /// <param name="commandText">命令行。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>标准输出、标准错误与退出码。</returns>
    Task<RemoteCommandResult> RunCommandDetailedAsync(string commandText, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在远端主机上执行命令,并**边跑边按行**回调输出;进程结束后返回退出码。
    /// <para>
    /// 用于长驻命令(<c>docker logs -f</c>、<c>tail -F</c>、<c>docker events</c>)。
    /// 取消令牌触发时向远端进程发 <c>TERM</c> 再关闭通道,而不是干等它自己结束。
    /// </para>
    /// </summary>
    /// <param name="commandText">命令行。</param>
    /// <param name="includeStandardError">是否也回调标准错误。</param>
    /// <param name="onLine">
    /// 逐行回调(参数为「是否来自标准错误」与「行文本」);在 I/O 线程上调用。它返回的任务完成前不读下一行 ——
    /// 慢接收方(隔离插件的 RPC 通知)由此经 SSH 窗口把远端也慢下来,而不是被一段输出里的几百行冲爆。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码与行数。</returns>
    Task<RemoteCommandStreamResult> StreamCommandAsync(
        string commandText,
        bool includeStandardError,
        Func<bool, string, ValueTask> onLine,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 在远端主机上执行命令,把<b>标准输出的原始字节</b>按 <paramref name="separator" /> 切成一条条交给回调
    /// (不含分隔符、不解码、不认 <c>\r</c>);标准错误丢弃。进程结束后返回退出码与条数。
    /// <para>
    /// 给输出里是文件名的调用方用(远端搜索):文件名可能不是 UTF-8(GBK 服务器),也可能含 <c>\r</c>,
    /// 按行解码的 <see cref="StreamCommandAsync" /> 在这两处都会把名字弄坏。取消、背压与
    /// <see cref="StreamCommandAsync" /> 相同:取消时先向远端进程发 <c>TERM</c>,回调完成前不读下一条。
    /// 一条超过 64 KiB 还没等到分隔符的整条丢弃(不是任何合法路径,只会把内存撑大)。
    /// </para>
    /// </summary>
    /// <param name="commandText">命令行。</param>
    /// <param name="separator">记录分隔字节。</param>
    /// <param name="onRecord">逐条回调(在 I/O 线程上);交出的内存只在回调期间有效。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码与条数。</returns>
    Task<RemoteCommandStreamResult> StreamCommandRecordsAsync(
        string commandText,
        byte separator,
        Func<ReadOnlyMemory<byte>, ValueTask> onRecord,
        CancellationToken cancellationToken = default) =>
        Task.FromException<RemoteCommandStreamResult>(
            new NotSupportedException("This SSH client cannot stream raw command output."));

    /// <summary>
    /// 在独立 PTY exec 通道受控提权；不支持的实现必须关闭失败，不降级为普通执行。
    /// <paramref name="onEvent" /> 与 <see cref="StreamCommandAsync" /> 的逐行回调一样逐条等待(背压)。
    /// </summary>
    Task<SudoExecutionResult> StreamSudoCommandAsync(
        string commandText, SudoExecutionContext context, ISudoPrompt prompt,
        Func<SudoExecutionEvent, ValueTask> onEvent, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SudoExecutionResult(SudoExecutionOutcome.NotSupported));

    /// <summary>
    /// 量一次到服务端的往返时间(SSH 层的保活请求,经代理、跳板也量得到);没连上或量不到时为 <see langword="null" />(不抛)。
    /// </summary>
    Task<TimeSpan?> MeasureRoundTripAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 这条连接此刻的样子(连接信息面板的数据);没连上、不是 SSH 库建的连接时为 <see langword="null" />(不抛)。
    /// </summary>
    /// <remarks>只读库已经交出来的属性,不往线上发任何东西 —— 打开面板、点刷新都不算一次探测。</remarks>
    SshConnectionDetails? GetConnectionDetails() => null;

    /// <summary>
    /// 异步建立并启动一条端口转发;返回的句柄负责其停止与清理。
    /// 启动失败时抛出且不留下半挂的监听。
    /// </summary>
    Task<IPortForwardHandle> StartPortForwardAsync(PortForwardRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在当前连接上开一条到远端 <b>unix 域套接字</b>的双工字节流
    /// (SSH 的 <c>direct-streamlocal@openssh.com</c> 通道)。
    /// <para>
    /// 与 <see cref="StartPortForwardAsync" /> 的区别是**不在本机开监听端口**:
    /// 流直接交给调用方,同机的其它进程连不上去。对 <c>/var/run/docker.sock</c>
    /// 这种 root 等价的端点,这个区别不是优化而是前提。
    /// </para>
    /// </summary>
    /// <param name="socketPath">远端 socket 的绝对路径。</param>
    /// <param name="cancellationToken">取消令牌(只作用于建立阶段)。</param>
    /// <returns>双工字节流;调用方负责释放。</returns>
    Task<Stream> OpenUnixConnectionAsync(string socketPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在当前连接上开一条到远端 TCP 端点的双工字节流(SSH 的 <c>direct-tcpip</c> 通道)。
    /// 地址从**远端主机**的角度解析,因此 <c>localhost</c> 指远端的环回。
    /// </summary>
    /// <param name="host">远端可解析的主机名或 IP。</param>
    /// <param name="port">端口。</param>
    /// <param name="cancellationToken">取消令牌(只作用于建立阶段)。</param>
    /// <returns>双工字节流;调用方负责释放。</returns>
    Task<Stream> OpenTcpConnectionAsync(string host, int port, CancellationToken cancellationToken = default);
}
