using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 一个挂在 Unix 伪终端(PTY)上的子进程:主端句柄、子进程本身,以及把主端输出搬进内存队列的读线程。
/// Linux 与 macOS 共用,对应 Windows 那边的 <see cref="PseudoConsoleProcess" />。
/// </summary>
/// <remarks>
/// <para>
/// <b>不用 <c>forkpty</c></b>:.NET 进程是多线程的,fork 出来的子进程在 exec 之前跑任何托管代码
/// (哪怕只是 P/Invoke 的封送桩)都可能撞上别的线程留下的锁而卡死。这里只在本进程里打开主端
/// (<c>/dev/ptmx</c>,带 <c>O_CLOEXEC</c>,本进程以后拉起的别的子进程不会继承它),
/// 子进程由 <c>posix_spawn</c> 建,经 .NET 11 的 <see cref="UnixProcessStartArguments.Start" /> 包成 <see cref="Process" />,
/// 回收子进程与取退出状态都归运行时管。
/// </para>
/// <para>
/// <b>控制终端</b>:<c>posix_spawn</c> 带 <c>POSIX_SPAWN_SETSID</c>,子进程是新会话的首进程;它以不带 <c>O_NOCTTY</c>
/// 的方式打开从端时,Linux 与 macOS 都会把从端设为它的控制终端。但 <c>posix_spawn</c> 里 setsid 与文件动作谁先谁后
/// 各家实现不一样(先打开、后 setsid 就拿不到控制终端,shell 报「no job control」),所以先 exec 一段
/// <c>/bin/sh</c> 跳板(<see cref="Trampoline" />):它此时已是会话首进程,重新打开一次从端、切到起始目录,再 exec 真正的 shell。
/// 跳板 exec 之后进程号不变,<see cref="Process" /> 跟到的就是 shell 本身。
/// </para>
/// <para>
/// <b>读</b>:主端在一条专用线程上读,先 <c>poll</c>(macOS 上是 <c>select</c> —— 它的 <c>poll</c> 对 PTY 不可靠)等可读、
/// 每 250 ms 醒一次看是否已关闭,再 <c>read</c>。不直接阻塞在 <c>read</c> 上:被 <c>setsid</c> / <c>disown</c> 带走的后台进程
/// 还拿着从端时,阻塞读永远不返回,<see cref="SafeHandle" /> 的引用计数又会让主端一直关不掉。
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class UnixPseudoTerminal
{
    /// <summary>
    /// 跳板脚本:<c>$1</c> 是从端路径,<c>$2</c> 是起始目录,其后是 shell 与它的参数。
    /// 重新打开从端是为了在会话首进程里拿到控制终端(见类型注释);<c>cd</c> 之后 sh 会导出 OLDPWD,
    /// 那是 VelaShell 自己的工作目录,对 shell 没有意义,删掉。
    /// </summary>
    internal const string Trampoline = "exec 0<>\"$1\" 1>&0 2>&0 || exit 126; cd -- \"$2\" && unset OLDPWD; shift 2; exec \"$@\"";

    /// <summary>跳板 <c>sh -c</c> 的 <c>$0</c>,只出现在 sh 自己的报错里。</summary>
    private const string TrampolineName = "velashell";

    /// <summary>
    /// 从 VelaShell 进程环境里继承下来、但不属于用户 shell 的变量。启动 shell 前删掉。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>APPDIR</c> / <c>APPIMAGE</c> / <c>ARGV0</c> / <c>OWD</c>:AppImage 运行时给 VelaShell 设的,留着会让用户在终端里跑的
    /// 程序以为自己也在 AppImage 里。</item>
    /// <item><c>COLUMNS</c> / <c>LINES</c>:从终端里启动 VelaShell 时会带进来,很多程序认它们而不问 PTY 的真实尺寸。</item>
    /// <item><c>PWD</c> / <c>OLDPWD</c> / <c>SHLVL</c>:是 VelaShell 启动时那个 shell 的状态,新 shell 自己会重新设。</item>
    /// <item>其余是别的终端的会话标记:shell 的集成脚本按它们判断「我在哪个终端里」,带进来就会判错。</item>
    /// </list>
    /// </remarks>
    internal static readonly IReadOnlyList<string> InheritedVariablesToDrop =
    [
        "APPDIR", "APPIMAGE", "ARGV0", "OWD",
        "COLUMNS", "LINES",
        "PWD", "OLDPWD", "SHLVL",
        "TERM_SESSION_ID", "ITERM_SESSION_ID", "ITERM_PROFILE", "VTE_VERSION", "WT_SESSION", "WT_PROFILE_ID",
        "KITTY_WINDOW_ID", "KITTY_PID", "KONSOLE_VERSION", "KONSOLE_DBUS_SESSION", "TERMINAL_EMULATOR",
        "ALACRITTY_WINDOW_ID", "WEZTERM_PANE", "TERM_PROGRAM_VERSION",
    ];

    private const int PollTimeoutMilliseconds = 250;

    /// <summary>
    /// <see cref="CloseAfterDrain" /> 之后最多再读多少字节:后台作业一直往终端里写时,不能因为「还有数据」永远关不掉。
    /// 按字节而不按时间算 —— 消费方慢(界面忙)时读线程大半时间在等队列,按时间算会把还压在内核里的输出当成「读不完」扔掉。
    /// 内核里压着的最多几十 KB(Linux 约 64 KB,macOS 更少),1 MiB 足够把真正积压的读完。
    /// </summary>
    private const long DrainByteLimit = 1 << 20;
    private const int ReadBufferSize = 16384;

    private static readonly Lock PtsNameGate = new();

    private readonly SafeFileHandle _master;
    private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _closeGate = new();
    private volatile bool _closed;
    private volatile bool _draining;
    private bool _released;
    private ReadOnlyMemory<byte> _pending;

    private UnixPseudoTerminal(SafeFileHandle master, Process process, string slavePath)
    {
        _master = master;
        Process = process;
        SlavePath = slavePath;
        var reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "VelaShell PTY reader",
        };
        reader.Start();
    }

    /// <summary>子进程(跳板 exec 之后就是 shell 本身)。</summary>
    public Process Process { get; }

    /// <summary>从端路径(<c>/dev/pts/N</c>、<c>/dev/ttysNNN</c>),仅供日志。</summary>
    public string SlavePath { get; }

    /// <summary>是否已经关闭(shell 退出后排空完毕,或者调用方拆掉了会话)。</summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// 新建一个 PTY,在上面以 <paramref name="executable" /> 启动 shell。
    /// </summary>
    /// <param name="executable">shell 的绝对路径。</param>
    /// <param name="arguments">shell 的参数(不含 argv[0])。</param>
    /// <param name="workingDirectory">起始目录(调用方已核实存在)。</param>
    /// <param name="columns">初始列数(钳制在 2–500)。</param>
    /// <param name="rows">初始行数(钳制在 2–500)。</param>
    /// <param name="environmentOverrides">在本进程环境之上追加/覆盖的变量;null 或空 = 只删 <see cref="InheritedVariablesToDrop" />。</param>
    public static UnixPseudoTerminal Start(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        int fd = Native.Open("/dev/ptmx", Native.O_RDWR | Native.O_NOCTTY | Native.O_CLOEXEC);
        if (fd < 0)
        {
            throw new InvalidOperationException($"open(/dev/ptmx) failed ({Marshal.GetLastPInvokeError()}).");
        }
        var master = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (Native.GrantPt(fd) != 0)
            {
                throw new InvalidOperationException($"grantpt failed ({Marshal.GetLastPInvokeError()}).");
            }
            if (Native.UnlockPt(fd) != 0)
            {
                throw new InvalidOperationException($"unlockpt failed ({Marshal.GetLastPInvokeError()}).");
            }
            string slavePath = GetSlavePath(fd);

            // 尺寸要在从端已经打开之后才设:XNU(与其它 BSD)在终端「第一次被打开」时把窗口尺寸清零,
            // 先设后开,shell 看到的就是 0×0(CI 的 macOS 作业实测)。所以本进程先拿一个从端句柄(O_NOCTTY,不抢控制终端),
            // 设好尺寸,等 posix_spawn 返回 —— 那时子进程已经按文件动作打开了从端 —— 再关掉它,不让本进程拿着从端拖住 EOF。
            int slaveFd = Native.Open(slavePath, Native.O_RDWR | Native.O_NOCTTY | Native.O_CLOEXEC);
            if (slaveFd < 0)
            {
                throw new InvalidOperationException($"open({slavePath}) failed ({Marshal.GetLastPInvokeError()}).");
            }
            using var slave = new SafeFileHandle(slaveFd, ownsHandle: true);
            SetWindowSize(fd, columns, rows, 0, 0);

            var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(Trampoline);
            startInfo.ArgumentList.Add(TrampolineName);
            startInfo.ArgumentList.Add(slavePath);
            startInfo.ArgumentList.Add(workingDirectory);
            startInfo.ArgumentList.Add(executable);
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
            foreach (string name in InheritedVariablesToDrop)
            {
                startInfo.Environment.Remove(name);
            }
            if (environmentOverrides is not null)
            {
                foreach ((string key, string value) in environmentOverrides)
                {
                    if (!string.IsNullOrEmpty(key) && !key.Contains('=') && !key.Contains('\0'))
                    {
                        startInfo.Environment[key] = (value ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal);
                    }
                }
            }

            Process process = UnixProcessStartArguments.Start(startInfo, args => Spawn(args, slavePath));
            return new(master, process, slavePath);
        }
        catch
        {
            master.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 读子进程输出;会话结束(shell 退出后排空完毕、从端全部关闭、或被 <see cref="Close" />)时返回 0。
    /// </summary>
    /// <remarks>
    /// 一次尽量填满 <paramref name="buffer" />:把队列里已经到了的块一并交出去。macOS 上程序往 tty 一行写一次、读线程又快,
    /// 一块常常只有一行;一次只交一块的话,按块数计的队列只缓冲得下百来字节,消费方每读一次也只拿到一行(CI 的 macOS 作业实测)。
    /// </remarks>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }
        if (_pending.IsEmpty)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                || !_output.Reader.TryRead(out byte[]? chunk))
            {
                return 0;
            }
            _pending = chunk;
        }
        int filled = 0;
        while (true)
        {
            int count = Math.Min(buffer.Length - filled, _pending.Length);
            _pending[..count].CopyTo(buffer[filled..]);
            _pending = _pending[count..];
            filled += count;
            if (filled == buffer.Length || !_output.Reader.TryRead(out byte[]? next))
            {
                return filled;
            }
            _pending = next;
        }
    }

    /// <summary>把字节写进主端(送到 shell 的输入);会话已关闭或从端已关闭时静默丢弃。</summary>
    /// <remarks>
    /// 主端是阻塞的:shell 忙着、输入缓冲满了(粘贴一大段)时 write 会等,所以放到线程池上,不卡调用方(多半是 UI 线程)。
    /// 闸门保证多次写入按调用顺序进去。
    /// </remarks>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_closed || data.IsEmpty)
        {
            return;
        }
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteAll(data.Span), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>调整窗口尺寸(列行钳制在 2–500);内核随之给前台进程组发 SIGWINCH。会话已关闭时什么也不做。</summary>
    public void Resize(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        if (_closed)
        {
            return;
        }
        WithMaster(fd => SetWindowSize(fd, columns, rows, pixelWidth, pixelHeight));
    }

    /// <summary>
    /// 标记会话结束(幂等):读线程在下一次醒来时停下,读端随即得到 EOF。
    /// shell 退出、而被它带走的后台进程还拿着从端时靠这一步收场,与 ConPTY 那边关闭伪控制台同一个意思。
    /// </summary>
    /// <returns>这一次调用真的关闭了会话时为 <see langword="true" />。</returns>
    public bool Close()
    {
        lock (_closeGate)
        {
            if (_closed)
            {
                return false;
            }
            _closed = true;
            // 读线程可能正等着往满了的队列里塞:先把队列关上,它的等待随之抛出、退出循环。
            _output.Writer.TryComplete();
            return true;
        }
    }

    /// <summary>
    /// shell 已经退出时的收场:把内核里已经写进来、还没读走的输出读完再关闭(幂等)。
    /// 读线程不再等新数据 —— 一次读不到就关;一直有数据时最多再读 <see cref="DrainByteLimit" /> 字节。
    /// 直接 <see cref="Close" /> 会让读线程立刻停下,shell 最后那一屏还在内核缓冲里就被扔掉了。
    /// </summary>
    public void CloseAfterDrain()
    {
        if (!_closed)
        {
            _draining = true;
        }
    }

    /// <summary>
    /// 结束 shell 与它的前台作业:先给两者的进程组发 SIGHUP(关终端窗口的标准语义,shell 收到后会转发给它的后台作业),
    /// 2 秒后 shell 还在就 SIGKILL。进程已自行退出时静默返回。
    /// </summary>
    public void Terminate()
    {
        try
        {
            if (Process.HasExited)
            {
                return;
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }
        int shellGroup = Process.Id; // setsid 之后 shell 自己就是进程组长
        int foreground = WithMaster(Native.TcGetPgrp);
        SignalGroup(shellGroup, Native.SIGHUP);
        SignalGroup(shellGroup, Native.SIGCONT);
        if (foreground > 0 && foreground != shellGroup)
        {
            SignalGroup(foreground, Native.SIGHUP);
            SignalGroup(foreground, Native.SIGCONT);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SignalGroup(shellGroup, Native.SIGKILL);
                if (foreground > 0 && foreground != shellGroup)
                {
                    SignalGroup(foreground, Native.SIGKILL);
                }
            }
            catch (InvalidOperationException)
            {
                // 进程对象已释放:没有什么可等的了。
            }
        });
    }

    /// <summary>释放主端与进程对象(幂等)。之前应先 <see cref="Terminate" /> 与 <see cref="Close" />。</summary>
    /// <remarks>
    /// 主端真正关掉要等读线程那一轮 <c>poll</c> 回来(最多 250 ms,SafeHandle 的引用计数保证不会关在它手里);
    /// 关掉之后内核给还留在这个终端上的会话发 SIGHUP。
    /// </remarks>
    public void ReleaseHandles()
    {
        if (_released)
        {
            return;
        }
        _released = true;
        Close();
        _master.Dispose();
        Process.Dispose();
    }

    /// <summary>退出码的可读形式(被信号终止时 .NET 报 128 + 信号号,与 shell 的 <c>$?</c> 一致);取不到时为 "unknown"。</summary>
    public static string DescribeExitCode(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            return process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return "unknown";
        }
    }

    private void ReadLoop()
    {
        byte[] buffer = new byte[ReadBufferSize];
        long drained = 0;
        try
        {
            while (!_closed)
            {
                int count;
                bool added = false;
                try
                {
                    _master.DangerousAddRef(ref added);
                    int fd = (int)_master.DangerousGetHandle();
                    bool draining = _draining;
                    if (draining && drained >= DrainByteLimit)
                    {
                        break;
                    }
                    int ready = WaitReadable(fd, draining ? 0 : PollTimeoutMilliseconds);
                    if (ready == 0)
                    {
                        if (draining)
                        {
                            break; // 排空了
                        }
                        continue;
                    }
                    if (ready < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == Native.EINTR)
                        {
                            continue;
                        }
                        break;
                    }
                    fixed (byte* p = buffer)
                    {
                        count = (int)Native.Read(fd, p, buffer.Length);
                    }
                    if (count < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Native.EINTR || errno == Native.EAGAIN)
                        {
                            continue;
                        }
                        break; // EIO:从端全部关闭(Linux 上的「对端挂断」)
                    }
                    if (count == 0)
                    {
                        break;
                    }
                    if (draining)
                    {
                        drained += count;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                finally
                {
                    if (added)
                    {
                        _master.DangerousRelease();
                    }
                }

                // 往队列里塞放在引用计数之外:队列满了要等,不能在等的时候拦着主端关闭。
                byte[] chunk = buffer.AsSpan(0, count).ToArray();
                while (!_output.Writer.TryWrite(chunk))
                {
                    if (!_output.Writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException)
        {
            // 会话已关闭。
        }
        finally
        {
            // 读到头(从端全部关闭)就是会话结束:标记关闭、封上队列。已经进了队列的输出照样读得到。
            Close();
        }
    }

    /// <summary>等主端可读,最多 <paramref name="timeoutMilliseconds" /> 毫秒(0 = 只看一眼)。返回 &gt;0 可读,0 超时,&lt;0 出错(errno 已设)。</summary>
    private static int WaitReadable(int fd, int timeoutMilliseconds)
    {
        if (OperatingSystem.IsMacOS())
        {
            // macOS 的 poll 对 PTY 不可靠,用 select。fd_set 是 1024 位的 int32 数组,
            // 超出范围(进程里开了上千个句柄)时只能退回不带超时的阻塞读。
            if (fd >= Native.FdSetSize)
            {
                return 1;
            }
            int* set = stackalloc int[Native.FdSetSize / 32];
            new Span<int>(set, Native.FdSetSize / 32).Clear();
            set[fd / 32] |= 1 << (fd % 32);
            var timeout = new Native.TimeVal { Seconds = 0, Microseconds = timeoutMilliseconds * 1000 };
            return Native.Select(fd + 1, set, null, null, &timeout);
        }
        var pollFd = new Native.PollFd { Fd = fd, Events = Native.POLLIN };
        int result = Native.Poll(&pollFd, 1, timeoutMilliseconds);
        return result;
    }

    private void WriteAll(ReadOnlySpan<byte> data)
    {
        bool added = false;
        try
        {
            _master.DangerousAddRef(ref added);
            int fd = (int)_master.DangerousGetHandle();
            fixed (byte* start = data)
            {
                int offset = 0;
                while (offset < data.Length && !_closed)
                {
                    nint written = Native.Write(fd, start + offset, data.Length - offset);
                    if (written < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Native.EINTR || errno == Native.EAGAIN)
                        {
                            continue;
                        }
                        return; // 从端已关闭:丢弃输入。
                    }
                    offset += (int)written;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // 会话已拆:丢弃输入。
        }
        finally
        {
            if (added)
            {
                _master.DangerousRelease();
            }
        }
    }

    private int WithMaster(Func<int, int> action)
    {
        bool added = false;
        try
        {
            _master.DangerousAddRef(ref added);
            return action((int)_master.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
        finally
        {
            if (added)
            {
                _master.DangerousRelease();
            }
        }
    }

    private void SignalGroup(int group, int signal)
    {
        // 进程组号就是 shell 的进程号:shell 已退出并被回收时这个号可能已经给了别人,所以每次发之前都再看一眼。
        try
        {
            if (group > 0 && (group != Process.Id || !Process.HasExited))
            {
                _ = Native.Kill(-group, signal);
            }
        }
        catch (InvalidOperationException)
        {
            // 进程对象已释放。
        }
    }

    private static string GetSlavePath(int fd)
    {
        // ptsname 返回静态缓冲区,不是线程安全的;本进程里只有这里调用它,串行化就够了。
        // (ptsname_r 在 macOS 上要到较新的版本才有。)
        lock (PtsNameGate)
        {
            nint name = Native.PtsName(fd);
            return name == 0
                ? throw new InvalidOperationException($"ptsname failed ({Marshal.GetLastPInvokeError()}).")
                : Marshal.PtrToStringUTF8(name) ?? throw new InvalidOperationException("ptsname returned an empty name.");
        }
    }

    private static int SetWindowSize(int fd, int columns, int rows, int pixelWidth, int pixelHeight)
    {
        var size = new Native.WinSize
        {
            Rows = (ushort)Math.Clamp(rows, 2, 500),
            Columns = (ushort)Math.Clamp(columns, 2, 500),
            PixelWidth = (ushort)Math.Clamp(pixelWidth, 0, ushort.MaxValue),
            PixelHeight = (ushort)Math.Clamp(pixelHeight, 0, ushort.MaxValue),
        };
        return Native.SetWindowSize(fd, &size);
    }

    /// <summary>
    /// <see cref="UnixProcessStartArguments.Start" /> 的回调:在本进程里用 <c>posix_spawn</c> 建子进程,返回进程号。
    /// argv / envp / 解析后的路径都由运行时按 <see cref="ProcessStartInfo" /> 备好。
    /// </summary>
    private static int Spawn(UnixProcessStartArguments args, string slavePath)
    {
        // posix_spawn_file_actions_t / posix_spawnattr_t / sigset_t 的大小各家不同(glibc 是结构体,macOS 是一个指针),
        // 按最大的给,清零。
        void* fileActions = NativeMemory.AllocZeroed(1024);
        void* attributes = NativeMemory.AllocZeroed(1024);
        void* defaultSignals = NativeMemory.AllocZeroed(256);
        void* emptyMask = NativeMemory.AllocZeroed(256);
        bool fileActionsReady = false, attributesReady = false;
        try
        {
            Check(Native.FileActionsInit(fileActions), "posix_spawn_file_actions_init");
            fileActionsReady = true;
            Check(Native.AttrInit(attributes), "posix_spawnattr_init");
            attributesReady = true;

            // 标准输入输出先接到从端:跳板在重新打开从端之前出的错也看得见。
            Check(Native.FileActionsAddOpen(fileActions, 0, slavePath, Native.O_RDWR, 0), "posix_spawn_file_actions_addopen");
            Check(Native.FileActionsAddDup2(fileActions, 0, 1), "posix_spawn_file_actions_adddup2");
            Check(Native.FileActionsAddDup2(fileActions, 0, 2), "posix_spawn_file_actions_adddup2");
            short flags = (short)(Native.POSIX_SPAWN_SETSID | Native.POSIX_SPAWN_SETSIGDEF | Native.POSIX_SPAWN_SETSIGMASK);
            if (OperatingSystem.IsMacOS())
            {
                // 其余句柄一律不继承(Skia、字体、X11 之类原生库开的句柄未必带 O_CLOEXEC)。
                flags |= Native.POSIX_SPAWN_CLOEXEC_DEFAULT;
            }
            else
            {
                TryCloseFrom(fileActions, 3);
            }
            Check(Native.AttrSetFlags(attributes, flags), "posix_spawnattr_setflags");

            // .NET 运行时把 SIGPIPE 设成了忽略,被忽略的信号会穿过 exec 一直传下去:shell 里 `yes | head` 这类管道
            // 就会变成写端报 EPIPE 而不是被信号悄悄结束。把常规信号全部恢复默认,信号屏蔽字清空。
            Check(Native.SigEmptySet(defaultSignals), "sigemptyset");
            for (int signal = 1; signal < 32; signal++)
            {
                if (signal != Native.SIGKILL && signal != Native.SIGSTOP)
                {
                    _ = Native.SigAddSet(defaultSignals, signal);
                }
            }
            Check(Native.SigEmptySet(emptyMask), "sigemptyset");
            Check(Native.AttrSetSigDefault(attributes, defaultSignals), "posix_spawnattr_setsigdefault");
            Check(Native.AttrSetSigMask(attributes, emptyMask), "posix_spawnattr_setsigmask");

            int pid;
            int error = Native.PosixSpawn(&pid, args.ResolvedPath, fileActions, attributes, args.Arguments, args.EnvironmentVariables);
            // 外层按界面语言包一句「启动 {shell} 失败:…」(Msg_LocalShellStartFailed),这里只给技术细节
            return error == 0 ? pid : throw new InvalidOperationException($"posix_spawn failed ({error}).");
        }
        finally
        {
            if (fileActionsReady)
            {
                _ = Native.FileActionsDestroy(fileActions);
            }
            if (attributesReady)
            {
                _ = Native.AttrDestroy(attributes);
            }
            NativeMemory.Free(fileActions);
            NativeMemory.Free(attributes);
            NativeMemory.Free(defaultSignals);
            NativeMemory.Free(emptyMask);
        }

        static void Check(int result, string function)
        {
            if (result != 0)
            {
                throw new InvalidOperationException($"{function} failed ({result}).");
            }
        }
    }

    /// <summary>glibc 2.34 起有 <c>posix_spawn_file_actions_addclosefrom_np</c>;更老的 glibc 与 musl 没有,跳过。</summary>
    private static void TryCloseFrom(void* fileActions, int lowest)
    {
        try
        {
            _ = Native.FileActionsAddCloseFrom(fileActions, lowest);
        }
        catch (EntryPointNotFoundException)
        {
            // 运行时开的句柄本来就带 O_CLOEXEC;原生库漏掉的那几个只能随它去。
        }
    }

    /// <summary>查询控制终端此刻的前台进程组号;已关闭或失败返回 -1。</summary>
    public int TryGetForegroundProcessGroup()
    {
        if (IsClosed || _master.IsInvalid || _master.IsClosed)
        {
            return -1;
        }
        bool addedRef = false;
        try
        {
            _master.DangerousAddRef(ref addedRef);
            return Native.TcGetPgrp((int)_master.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
        finally
        {
            if (addedRef)
            {
                _master.DangerousRelease();
            }
        }
    }

    /// <summary>libc 绑定与各平台常量。只覆盖 Linux(glibc / musl,x64 / arm64)与 macOS(x64 / arm64)。</summary>
    private static partial class Native
    {
        private const string Libc = "libc";

        public const int EINTR = 4;
        public static readonly int EAGAIN = OperatingSystem.IsMacOS() ? 35 : 11;

        public const int SIGHUP = 1;
        public const int SIGKILL = 9;
        public static readonly int SIGSTOP = OperatingSystem.IsMacOS() ? 17 : 19;
        public static readonly int SIGCONT = OperatingSystem.IsMacOS() ? 19 : 18;

        public const int O_RDWR = 2;
        public static readonly int O_NOCTTY = OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
        public static readonly int O_CLOEXEC = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;

        public const short POSIX_SPAWN_SETSIGDEF = 0x04;
        public const short POSIX_SPAWN_SETSIGMASK = 0x08;
        public static readonly short POSIX_SPAWN_SETSID = OperatingSystem.IsMacOS() ? (short)0x0400 : (short)0x80;
        public const short POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000; // 仅 macOS

        public const short POLLIN = 0x1;
        public const int FdSetSize = 1024;

        private static readonly nuint TIOCSWINSZ = OperatingSystem.IsMacOS() ? 0x80087467 : 0x5414;
        private static readonly bool AppleArm64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        [StructLayout(LayoutKind.Sequential)]
        public struct WinSize
        {
            public ushort Rows;
            public ushort Columns;
            public ushort PixelWidth;
            public ushort PixelHeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd
        {
            public int Fd;
            public short Events;
            public short Revents;
        }

        /// <summary>macOS 的 <c>struct timeval</c>:<c>long tv_sec</c> 加 <c>int tv_usec</c>,补齐到 16 字节。</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct TimeVal
        {
            public long Seconds;
            public int Microseconds;
            private readonly int _padding;
        }

        /// <summary>
        /// <c>ioctl(fd, TIOCSWINSZ, &amp;size)</c>。<c>ioctl</c> 是变参函数:Linux 与 x64 上变参和普通参数走同样的寄存器,
        /// 按普通签名调用即可;Apple arm64 的变参一律放在栈上,按普通签名调用,第三个参数会落进寄存器而被 ioctl 读错。
        /// 所以那里用补齐的签名:前 8 个整数参数占满 x0–x7,真正的参数排第 9 个,落到栈顶 —— 正是被调用方读第一个变参的位置。
        /// </summary>
        public static int SetWindowSize(int fd, WinSize* size) =>
            AppleArm64
                ? IoctlAppleArm64(fd, TIOCSWINSZ, 0, 0, 0, 0, 0, 0, size)
                : Ioctl(fd, TIOCSWINSZ, size);

        // open 也是变参(第三个是 mode,只有 O_CREAT 时才读),这里不传 mode,按两个固定参数调用在各平台上都对。
        [LibraryImport(Libc, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        public static partial int Open(string path, int flags);

        [LibraryImport(Libc, EntryPoint = "grantpt", SetLastError = true)]
        public static partial int GrantPt(int fd);

        [LibraryImport(Libc, EntryPoint = "unlockpt", SetLastError = true)]
        public static partial int UnlockPt(int fd);

        [LibraryImport(Libc, EntryPoint = "ptsname", SetLastError = true)]
        public static partial nint PtsName(int fd);

        [LibraryImport(Libc, EntryPoint = "read", SetLastError = true)]
        public static partial nint Read(int fd, byte* buffer, nint count);

        [LibraryImport(Libc, EntryPoint = "write", SetLastError = true)]
        public static partial nint Write(int fd, byte* buffer, nint count);

        [LibraryImport(Libc, EntryPoint = "poll", SetLastError = true)]
        public static partial int Poll(PollFd* fds, nuint count, int timeout);

        [LibraryImport(Libc, EntryPoint = "select", SetLastError = true)]
        public static partial int Select(int count, int* read, int* write, int* except, TimeVal* timeout);

        [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
        private static partial int Ioctl(int fd, nuint request, WinSize* size);

        [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
        private static partial int IoctlAppleArm64(int fd, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, WinSize* size);

        [LibraryImport(Libc, EntryPoint = "tcgetpgrp", SetLastError = true)]
        public static partial int TcGetPgrp(int fd);

        [LibraryImport(Libc, EntryPoint = "kill", SetLastError = true)]
        public static partial int Kill(int pid, int signal);

        // posix_spawn 系列返回错误码本身,不设 errno。
        [LibraryImport(Libc, EntryPoint = "posix_spawn")]
        public static partial int PosixSpawn(int* pid, byte* path, void* fileActions, void* attributes, byte** argv, byte** envp);

        [LibraryImport(Libc, EntryPoint = "posix_spawn_file_actions_init")]
        public static partial int FileActionsInit(void* fileActions);

        [LibraryImport(Libc, EntryPoint = "posix_spawn_file_actions_destroy")]
        public static partial int FileActionsDestroy(void* fileActions);

        [LibraryImport(Libc, EntryPoint = "posix_spawn_file_actions_addopen", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int FileActionsAddOpen(void* fileActions, int fd, string path, int flags, uint mode);

        [LibraryImport(Libc, EntryPoint = "posix_spawn_file_actions_adddup2")]
        public static partial int FileActionsAddDup2(void* fileActions, int fd, int newFd);

        [LibraryImport(Libc, EntryPoint = "posix_spawn_file_actions_addclosefrom_np")]
        public static partial int FileActionsAddCloseFrom(void* fileActions, int lowest);

        [LibraryImport(Libc, EntryPoint = "posix_spawnattr_init")]
        public static partial int AttrInit(void* attributes);

        [LibraryImport(Libc, EntryPoint = "posix_spawnattr_destroy")]
        public static partial int AttrDestroy(void* attributes);

        [LibraryImport(Libc, EntryPoint = "posix_spawnattr_setflags")]
        public static partial int AttrSetFlags(void* attributes, short flags);

        [LibraryImport(Libc, EntryPoint = "posix_spawnattr_setsigdefault")]
        public static partial int AttrSetSigDefault(void* attributes, void* signals);

        [LibraryImport(Libc, EntryPoint = "posix_spawnattr_setsigmask")]
        public static partial int AttrSetSigMask(void* attributes, void* signals);

        [LibraryImport(Libc, EntryPoint = "sigemptyset", SetLastError = true)]
        public static partial int SigEmptySet(void* set);

        [LibraryImport(Libc, EntryPoint = "sigaddset", SetLastError = true)]
        public static partial int SigAddSet(void* set, int signal);
    }
}
