namespace VelaShell.Core.Ssh;

/// <summary>
/// 交互式 SSH shell 流之上的库中立抽象,将调用方与底层 SSH 实现解耦。
/// </summary>
public interface IShellStreamWrapper : IAsyncDisposable
{
    /// <summary>获取一个值,指示流上当前是否缓冲有未读数据。</summary>
    bool DataAvailable { get; }

    /// <summary>获取一个值,指示流当前是否支持读取。</summary>
    bool CanRead { get; }

    /// <summary>获取一个值,指示流当前是否支持写入。</summary>
    bool CanWrite { get; }

    /// <summary>读端走到头的原因;<see cref="ReadAsync" /> 返回 0 之后才有意义。</summary>
    /// <remarks>
    /// 各实现都把「远端 shell 退出」与「连接中断」归一成了返回 0 —— 掉线不是崩溃,
    /// 抛出去只会让读循环带着异常收尾。但归一之后这两件事在上层就分不开了,
    /// 而自动重连恰恰只该管后者(#383):在远端敲 <c>exit</c> 之后又被自动连回来,
    /// 用户根本退不掉。于是结论仍然是 EOF,原因单独留一份在这里。
    /// 分不清的实现返回 <see cref="ShellCloseReason.Unknown" />,按连接中断处理,
    /// 即维持原有的自动重连行为。
    /// </remarks>
    ShellCloseReason CloseReason { get; }

    /// <summary>等待与给定正则表达式匹配的输出,直到指定的超时时间。</summary>
    /// <param name="regex">用于匹配到来输出的正则表达式。</param>
    /// <param name="timeout">等待匹配的最长时间。</param>
    /// <returns>匹配到的文本;若超时仍未匹配则返回 <c>null</c>。</returns>
    string? Expect(string regex, TimeSpan timeout);

    /// <summary>向 shell 写入一行文本,并附加行结束符。</summary>
    /// <param name="line">要发送给远端 shell 的文本。</param>
    void WriteLine(string line);

    /// <summary>异步从 shell 读取输出字节到缓冲区。</summary>
    /// <param name="buffer">接收所读取字节的缓冲区。</param>
    /// <param name="offset">在 <paramref name="buffer" /> 中开始存储数据的从零开始的字节偏移量。</param>
    /// <param name="count">要读取的最大字节数。</param>
    /// <param name="cancellationToken">用于取消读取操作的令牌。</param>
    /// <returns>实际读取的字节数。</returns>
    Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken);

    /// <summary>异步向 shell 写入字节。</summary>
    /// <param name="buffer">包含待写入字节的缓冲区。</param>
    /// <param name="offset">在 <paramref name="buffer" /> 中开始写入数据的从零开始的字节偏移量。</param>
    /// <param name="count">要写入的字节数。</param>
    /// <param name="cancellationToken">用于取消写入操作的令牌。</param>
    /// <returns>写入完成时完成的任务。</returns>
    Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken);

    /// <summary>将任何缓冲的输出刷新到远端 shell。</summary>
    void Flush();

    /// <summary>
    /// 让远端 PTY 匹配本地终端尺寸(SSH 上是一次 <c>window-change</c>)。
    /// </summary>
    /// <param name="size">新的行列与像素尺寸。只认行列的传输(ConPTY、插件协议)忽略像素。</param>
    void Resize(PtySize size);

    /// <summary>
    /// 打开这条流时顺带发生、值得让用户知道的事(已本地化,一条一行):
    /// X11 / agent 转发开成了没有、没开成是为什么。
    /// </summary>
    /// <remarks>
    /// 转发被服务端拒绝时 shell 照样打开(去掉那一项重开一次)—— 为一个附带功能让整条会话
    /// 连不上是本末倒置。但静默去掉又会让用户对着「cannot open display」不知所以,
    /// 所以原因留在这里,由宿主以一行灰字写进终端。没有这类事的实现返回空。
    /// </remarks>
    IReadOnlyList<ShellStreamNotice> Notices => [];

    /// <summary>这条流能不能发 BREAK(SSH 的 RFC 4335;串口控制台服务器、网络设备的 console 靠它进 ROMMON / 引导菜单)。</summary>
    /// <remarks>不支持的实现(本地终端、插件终端)保持默认的 <see langword="false" />,命令面板据此不让点。</remarks>
    bool SupportsBreak => false;

    /// <summary>发 BREAK,用设备的默认长度。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>对端有没有执行;不支持、或者流已经断了时为 <see langword="false" />。</returns>
    Task<bool> SendBreakAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// 本地终端进程此刻的实时状态(操作系统级读取,不向终端写入任何字符):工作目录与是否有前台子进程。
    /// SSH 流与不支持查询的实现返回 <see langword="null" />。
    /// </summary>
    LocalProcessContext? TryQueryLocalProcessContext() => null;
}

/// <summary>本地 shell 进程的操作系统级快照。</summary>
/// <param name="WorkingDirectory">内核报告的当前工作目录;该平台无法可靠直接读取时(如 Windows PowerShell)为 <see langword="null" />。</param>
/// <param name="HasForegroundChild">当前是否正有前台子进程运行(如本地 shell 里跑了 <c>ssh</c> / <c>wsl</c> / <c>python</c>)。</param>
public readonly record struct LocalProcessContext(string? WorkingDirectory, bool HasForegroundChild);

/// <summary>打开 shell 流时附带的一条提示。</summary>
/// <param name="Text">已本地化的提示文本。</param>
/// <param name="IsWarning">是不是「没开成」这一类(宿主用醒目一点的颜色)。</param>
public readonly record struct ShellStreamNotice(string Text, bool IsWarning);
