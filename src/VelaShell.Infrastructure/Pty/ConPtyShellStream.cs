using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Ssh;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 本地终端传输层(§12 P1-1):Windows ConPTY(CreatePseudoConsole)实现
/// <see cref="IShellStreamWrapper" />,把 PowerShell/CMD/WSL/Git Bash 等本地 shell
/// 接进既有的 SshTerminalBridge → VT 引擎 → 自绘控件管线,SSH 侧零改动。
/// 管道、伪控制台、Job Object 与建进程本身在 <see cref="PseudoConsoleProcess" />(与提权终端宿主共用,#854);
/// 这里只管把它接成一条流:子进程退出时关闭伪控制台,读端得到断管 → 归一化为 EOF(返回 0),
/// 桥的读循环据此走远端关闭路径(标签变为已断开,可重开)。
/// </summary>
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
public sealed class ConPtyShellStream : IShellStreamWrapper
{
    private static readonly ILogger Log = AppLog.For("LocalShell");

    private readonly PseudoConsoleProcess _pty;
    private bool _disposed;

    private ConPtyShellStream(PseudoConsoleProcess pty) => _pty = pty;

    /// <summary>桥不轮询数据可用性(读循环阻塞在 <see cref="ReadAsync" /> 上),故恒为 <c>false</c>。</summary>
    public bool DataAvailable => false; // 桥不轮询;读循环阻塞在 ReadAsync 上。

    /// <summary>流是否可读:未关闭且未释放时为 <c>true</c>。</summary>
    public bool CanRead => !_pty.IsConsoleClosed && !_disposed;

    /// <summary>流是否可写:未关闭且未释放时为 <c>true</c>。</summary>
    public bool CanWrite => !_pty.IsConsoleClosed && !_disposed;

    /// <summary>是否运行在随包分发的 conpty.dll + OpenConsole.exe 上(false = 系统自带 conhost.exe)。</summary>
    internal bool UsesBundledConPty => _pty.UsesBundledConPty;

    /// <summary>
    /// 读端走到头的原因。本地 shell 只有一种收场 —— 子进程自己退了(用户敲 <c>exit</c>、
    /// 或进程被杀),断管与句柄关闭说的都是同一件事。
    /// </summary>
    /// <remarks>
    /// 本地终端本就不参与自动重连(见 <c>ReconnectPolicy.ShouldReconnect</c> 的
    /// <c>isLocalShell</c>),这里如实填写只是为了让这个属性在每种流上含义一致。
    /// </remarks>
    public ShellCloseReason CloseReason => ShellCloseReason.RemoteExited;

    /// <summary>本地 shell 无登录握手,故恒返回 <c>null</c>(不参与 Expect 匹配)。</summary>
    public string? Expect(string regex, TimeSpan timeout) => null; // 本地 shell 无登录握手。

    /// <summary>向子进程 stdin 写入一行文本(以回车结尾)。</summary>
    public void WriteLine(string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\r");
        WriteAsync(bytes, 0, bytes.Length, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>从子进程输出读取字节;断管或句柄关闭均归一化为 EOF(返回 0)。</summary>
    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        try
        {
            return await _pty.Output.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 断管/句柄关闭 = 会话结束,归一化为 EOF。我们自己关掉的不记;伪控制台还开着就读不下去,
            // 说明是读端自己出了问题,不记一笔就只剩一个毫无线索的「会话已结束」(#847)。
            if (!_pty.IsConsoleClosed && !_disposed && ex is not OperationCanceledException)
            {
                Log.LogWarning("pid={Id} read failed, treating as EOF: {Name}: {Error}", _pty.Process.Id, ex.GetType().Name, ex.Message);
            }
            return 0;
        }
    }

    /// <summary>异步向子进程 stdin 写入并刷新;流已关闭或子进程已退出时静默丢弃。</summary>
    public async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (_pty.IsConsoleClosed || _disposed)
        {
            return;
        }
        try
        {
            await _pty.Input.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            await _pty.Input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 子进程已退出:丢弃输入。
        }
    }

    /// <summary>刷新输入缓冲区,把待写数据推给子进程 stdin。</summary>
    public void Flush()
    {
        try
        {
            _pty.Input.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 忽略
        }
    }

    /// <summary>调整伪控制台的列/行尺寸(数值钳制在 2–500)。ConPTY 只认字符格,像素不用。</summary>
    public void Resize(PtySize size)
    {
        if (_disposed)
        {
            return;
        }
        _pty.Resize(size.Columns, size.Rows);
    }

    /// <inheritdoc />
    public LocalProcessContext? TryQueryLocalProcessContext() =>
        _disposed || _pty.IsConsoleClosed
            ? null
            : LocalShellProcessProbe.QueryWindows(_pty.Process.Id);

    /// <summary>释放会话:优先经 Job Object 秒杀整棵进程树,关闭伪控制台与管道句柄。</summary>
    /// <remarks>
    /// 这一份释放**本来就是同步的** —— 全是内核句柄操作,没有一处要等的 I/O。
    /// 走 <see cref="IAsyncDisposable" /> 只是为了与 <see cref="IShellStreamWrapper" />
    /// 的契约一致(那条契约之所以是异步的,是因为 SSH 那个实现必须异步)。
    /// 这里不做任何假的异步包装:干完直接返回一个已完成的 <see cref="ValueTask" />。
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;

        // 用户关标签:优先关掉 Job Object —— 内核一次性终止整棵进程树(O(1),不枚举系统进程),
        // 避免 Process.Kill(true) 遍历全部进程带来的 UI 卡顿与成批 Win32Exception。
        // job 创建失败(极少数环境)时退回杀直接子进程(Kill() 亦不枚举进程树)。
        _pty.TerminateTree();
        _pty.CloseConsole();
        _pty.ReleaseHandles();
        return ValueTask.CompletedTask;
    }

    /// <summary>启动本地 shell 并挂上伪控制台。commandLine 含参数(如 "bash.exe --login -i")。</summary>
    public static ConPtyShellStream Start(
        string commandLine,
        string? workingDirectory,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("本地终端目前仅支持 Windows(ConPTY)。");
        }
        var pty = PseudoConsoleProcess.Start(commandLine, workingDirectory, columns, rows, environmentOverrides);
        var stream = new ConPtyShellStream(pty);
        Process process = pty.Process;
        int pid = process.Id;
        var lifetime = Stopwatch.StartNew();
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("started pid={DwProcessId} size={Columns}x{Rows} job={Value} backend={Backend}",
                pid, Math.Clamp(columns, 2, 500), Math.Clamp(rows, 2, 500), pty.HasJob ? "yes" : "no",
                pty.UsesBundledConPty ? "openconsole" : "inbox");
        }

        // 子进程退出(exit / 崩溃)→ 关伪控制台,读端断管 → EOF → 标签断开。
        // 注意:ClosePseudoConsole 会立刻终止 conhost 的输出泵,退出瞬间可能还有
        // 未写入管道的尾部输出(如 `cmd /c echo` 的结果),留一个短排空窗口再关。
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _ = Task.Run(async () =>
        {
            // 退出码是「shell 为什么一打开就没了」唯一的线索(0xC0000142 之类是被拦/初始化失败,0 是读到 EOF 正常退出)。
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("exited pid={DwProcessId} code={DescribeExitCode} after {ElapsedMilliseconds} ms", pid, PseudoConsoleProcess.DescribeExitCode(process), lifetime.ElapsedMilliseconds);
            }
            await Task.Delay(300).ConfigureAwait(false);
            pty.CloseConsole();
        });
        return stream;
    }
}
