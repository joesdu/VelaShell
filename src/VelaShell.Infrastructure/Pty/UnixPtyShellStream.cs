using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Ssh;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 本地终端传输层的 Linux / macOS 实现:Unix 伪终端(PTY)上的 shell 接成 <see cref="IShellStreamWrapper" />,
/// 走与 SSH、ConPTY 相同的 SshTerminalBridge → VT 引擎 → 自绘控件管线。
/// 建 PTY、拉起进程与读写在 <see cref="UnixPseudoTerminal" />;这里只管把它接成一条流:
/// shell 退出后稍等排空再关闭会话,读端归一化为 EOF(返回 0),桥的读循环据此走远端关闭路径(标签变为已断开,可重开)。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class UnixPtyShellStream : IShellStreamWrapper
{
    private static readonly ILogger Log = AppLog.For("LocalShell");

    private readonly UnixPseudoTerminal _pty;
    private bool _disposed;

    private UnixPtyShellStream(UnixPseudoTerminal pty) => _pty = pty;

    /// <summary>桥不轮询数据可用性(读循环阻塞在 <see cref="ReadAsync" /> 上),故恒为 <c>false</c>。</summary>
    public bool DataAvailable => false;

    /// <summary>流是否可读:未关闭且未释放时为 <c>true</c>。</summary>
    public bool CanRead => !_pty.IsClosed && !_disposed;

    /// <summary>流是否可写:未关闭且未释放时为 <c>true</c>。</summary>
    public bool CanWrite => !_pty.IsClosed && !_disposed;

    /// <summary>本地 shell 只有一种收场 —— 子进程自己退了;与 <see cref="ConPtyShellStream.CloseReason" /> 同义。</summary>
    public ShellCloseReason CloseReason => ShellCloseReason.RemoteExited;

    /// <summary>shell 的进程号(跳板 exec 之后就是 shell 本身)。</summary>
    public int ProcessId => _pty.Process.Id;

    /// <summary>本地 shell 无登录握手,故恒返回 <c>null</c>(不参与 Expect 匹配)。</summary>
    public string? Expect(string regex, TimeSpan timeout) => null;

    /// <summary>向 shell 写入一行文本(以回车结尾;终端行规程把回车转成换行)。</summary>
    public void WriteLine(string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\r");
        WriteAsync(bytes, 0, bytes.Length, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>读 shell 的输出字节;会话结束时返回 0。</summary>
    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        try
        {
            return await _pty.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    /// <summary>写进 shell 的输入;会话已关闭或已释放时静默丢弃。</summary>
    public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _disposed ? Task.CompletedTask : _pty.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

    /// <summary>写入不经缓冲,没有可刷的。</summary>
    public void Flush()
    {
    }

    /// <summary>调整窗口尺寸:行列钳制在 2–500,像素一并告诉内核(有的程序按它算字符格大小)。</summary>
    public void Resize(PtySize size)
    {
        if (_disposed)
        {
            return;
        }
        _pty.Resize(size.Columns, size.Rows, size.PixelWidth, size.PixelHeight);
    }

    /// <inheritdoc />
    public LocalProcessContext? TryQueryLocalProcessContext()
    {
        if (_disposed || _pty.IsClosed)
        {
            return null;
        }
        if (OperatingSystem.IsLinux())
        {
            return LocalShellProcessProbe.QueryLinux(_pty.Process.Id);
        }
        if (OperatingSystem.IsMacOS())
        {
            return LocalShellProcessProbe.QueryMacOS(_pty.Process.Id, _pty.TryGetForegroundProcessGroup());
        }
        return null;
    }

    /// <summary>释放会话:SIGHUP 给 shell 与前台作业(2 秒不退再 SIGKILL),关闭会话与主端。</summary>
    /// <remarks>
    /// 与 <see cref="ConPtyShellStream" /> 一样,这一份释放本身是同步的(发信号、关句柄),
    /// 走 <see cref="IAsyncDisposable" /> 只为与 <see cref="IShellStreamWrapper" /> 的契约一致。
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        _pty.Terminate();
        _pty.Close();
        _pty.ReleaseHandles();
        return ValueTask.CompletedTask;
    }

    /// <summary>新建一个 PTY 并在上面启动 shell。</summary>
    /// <param name="executable">shell 的绝对路径。</param>
    /// <param name="arguments">shell 的参数(不含 argv[0]),如登录 shell 的 <c>-l</c>。</param>
    /// <param name="workingDirectory">起始目录(调用方已核实存在)。</param>
    /// <param name="columns">初始列数。</param>
    /// <param name="rows">初始行数。</param>
    /// <param name="environmentOverrides">在本进程环境之上追加/覆盖的变量(TERM 之类)。</param>
    public static UnixPtyShellStream Start(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Unix PTY local terminals are only supported on Linux and macOS.");
        }
        var pty = UnixPseudoTerminal.Start(executable, arguments, workingDirectory, columns, rows, environmentOverrides);
        var stream = new UnixPtyShellStream(pty);
        Process process = pty.Process;
        int pid = process.Id;
        var lifetime = Stopwatch.StartNew();
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("started pid={Pid} tty={Tty} size={Columns}x{Rows}",
                pid, pty.SlavePath, Math.Clamp(columns, 2, 500), Math.Clamp(rows, 2, 500));
        }

        // shell 退出(exit / 崩溃)→ 稍等,把已经写进来的输出读完再关闭会话 → 读端 EOF → 标签断开。
        // 从端全部关闭时读线程自己也会读到头;等这一下是为了 shell 退出、而被它带走的后台进程还拿着从端的情形,
        // 标签不至于一直挂在「已连接」。
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _ = Task.Run(async () =>
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("exited pid={Pid} status={Status} after {ElapsedMilliseconds} ms",
                    pid, UnixPseudoTerminal.DescribeExitCode(process), lifetime.ElapsedMilliseconds);
            }
            await Task.Delay(300).ConfigureAwait(false);
            pty.CloseAfterDrain();
        });
        return stream;
    }
}
