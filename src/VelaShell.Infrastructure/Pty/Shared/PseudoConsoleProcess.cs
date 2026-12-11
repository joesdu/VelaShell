using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 一个挂在 Windows 伪控制台(ConPTY)上的子进程:两对匿名管道、伪控制台、子进程本身,
/// 以及「随句柄关闭而整树终止」的 Job Object。
/// </summary>
/// <remarks>
/// <para>
/// <b>这份源码编进两个程序集</b>:<c>VelaShell.Infrastructure</c>(普通权限的本地终端,
/// 由 <c>ConPtyShellStream</c> 包一层)与 <c>VelaShell.ElevatedPty</c>(UAC 提权后的终端宿主,#854)。
/// 后者经 <c>&lt;Compile Include&gt;</c> 链接这个文件,所以这里<b>只许用 BCL</b>:不写日志、不引用任何
/// VelaShell.* 类型 —— 提权进程里多装一个程序集就多一份以管理员身份运行的代码,
/// 而它若往 <c>~/.velashell/logs</c> 写文件,建出来的文件归 Administrators 所有,普通权限的主程序随后就写不动了。
/// </para>
/// <para>
/// 管道拓扑:我们写 <see cref="Input" />(子进程 stdin ← ConPTY),读 <see cref="Output" />
/// (子进程 stdout → ConPTY,内容是 UTF-8 的 VT 序列)。关闭伪控制台后,conhost 那一侧的写端随之关闭,
/// 读端得到断管 —— 这是调用方判定「会话结束」的唯一信号。
/// </para>
/// </remarks>
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
internal sealed partial class PseudoConsoleProcess
{
    private static readonly Lazy<BundledConPty?> Bundled = new(BundledConPty.TryLoad, LazyThreadSafetyMode.ExecutionAndPublication);
    private static volatile bool _bundledFailed;

    private readonly IntPtr _console;
    private readonly IntPtr _job;
    private readonly BundledConPty? _bundled;
    private readonly Lock _consoleGate = new();
    private volatile bool _consoleClosed;
    private bool _released;

    private PseudoConsoleProcess(IntPtr console, BundledConPty? bundled, FileStream input, FileStream output, Process process, IntPtr job)
    {
        _console = console;
        _bundled = bundled;
        Input = input;
        Output = output;
        Process = process;
        _job = job;
    }

    /// <summary>写端:写进去的字节经伪控制台送到子进程 stdin。伪控制台关闭时随之释放。</summary>
    public FileStream Input { get; }

    /// <summary>读端:子进程经伪控制台写出的 VT 字节流;伪控制台关闭后读到断管。</summary>
    public FileStream Output { get; }

    /// <summary>子进程(shell 本身,不是 conhost)。</summary>
    public Process Process { get; }

    /// <summary>子进程有没有收进 Job Object;收不进(极少数受限环境)时终止只能杀直接子进程。</summary>
    public bool HasJob => _job != IntPtr.Zero;

    /// <summary>是否运行在随包分发的 conpty.dll + OpenConsole.exe 上(false = 系统自带 kernel32 / conhost.exe)。</summary>
    public bool UsesBundledConPty => _bundled is not null;

    /// <summary>按目录布局校验 <c>conpty.dll</c> 与匹配的 <c>OpenConsole.exe</c> 是否成对存在(供单元测试直接覆盖)。</summary>
    internal static string? ResolveBundledConPtyCandidate(string dllPath, string? processArch, string osArch) =>
        BundledConPty.ResolveCandidate(dllPath, processArch, osArch);

    /// <summary>伪控制台是否已经关闭(子进程退出或会话被拆)。</summary>
    public bool IsConsoleClosed => _consoleClosed;

    /// <summary>启动一个挂在新伪控制台上的子进程。commandLine 含参数(如 "bash.exe --login -i")。</summary>
    /// <param name="commandLine">完整命令行,原样交给 <c>CreateProcessW</c>。</param>
    /// <param name="workingDirectory">子进程的起始目录;空则落到用户主目录(绝不继承本进程的工作目录,#120)。</param>
    /// <param name="columns">初始列数(钳制在 2–500)。</param>
    /// <param name="rows">初始行数(钳制在 2–500)。</param>
    /// <param name="environmentOverrides">在本进程环境之上追加/覆盖的变量;null 或空 = 原样继承。</param>
    /// <returns>已启动的子进程与它的伪控制台。</returns>
    public static PseudoConsoleProcess Start(
        string commandLine,
        string? workingDirectory,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        columns = Math.Clamp(columns, 2, 500);
        rows = Math.Clamp(rows, 2, 500);

        // 不指定工作目录时落到用户主目录,而不是让 CreateProcess 继承本进程的工作目录:
        // 后者由外部环境决定(开机自启时曾是 C:\Windows\System32),绝不该成为 shell 的起点(#120)。
        workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.TrimEndingDirectorySeparator(workingDirectory.Trim());

        // 两对匿名管道:input(child ← us)、output(us ← child)。
        if (!NativeMethods.CreatePipe(out IntPtr inputRead, out IntPtr inputWrite, IntPtr.Zero, 0))
        {
            throw new InvalidOperationException($"CreatePipe(input) failed: {Marshal.GetLastWin32Error()}");
        }
        if (!NativeMethods.CreatePipe(out IntPtr outputRead, out IntPtr outputWrite, IntPtr.Zero, 0))
        {
            NativeMethods.CloseHandle(inputRead);
            NativeMethods.CloseHandle(inputWrite);
            throw new InvalidOperationException($"CreatePipe(output) failed: {Marshal.GetLastWin32Error()}");
        }
        NativeMethods.COORD size = new() { X = (short)columns, Y = (short)rows };
        BundledConPty? bundled = _bundledFailed ? null : Bundled.Value;
        int hr;
        IntPtr console;
        if (bundled is not null)
        {
            hr = bundled.Create(size, inputRead, outputWrite, 0, out console);
            if (hr != 0)
            {
                // 随包 OpenConsole 启动失败(例如精简版 Server Core 缺少其静态导入 DLL):降级回系统 kernel32。
                _bundledFailed = true;
                bundled = null;
                hr = NativeMethods.CreatePseudoConsole(size, inputRead, outputWrite, 0, out console);
            }
        }
        else
        {
            hr = NativeMethods.CreatePseudoConsole(size, inputRead, outputWrite, 0, out console);
        }
        // 伪控制台会复制管道端点(官方文档),我们这侧的子进程端句柄立即关闭;
        // 关掉 outputWrite 也是读端在 conhost 退出后能拿到 EOF 的前提。
        NativeMethods.CloseHandle(inputRead);
        NativeMethods.CloseHandle(outputWrite);
        if (hr != 0)
        {
            NativeMethods.CloseHandle(inputWrite);
            NativeMethods.CloseHandle(outputRead);
            throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{hr:X8}");
        }
        var startupInfo = new NativeMethods.STARTUPINFOEX();
        startupInfo.StartupInfo.cb = Marshal.SizeOf<NativeMethods.STARTUPINFOEX>();
        // 不设这一位,子进程会接过本进程的标准句柄,而不是伪控制台(#847):本进程被带着重定向的 stdio 拉起时
        // (启动器、计划任务、某些桌面管理软件),shell 读写的是那几根句柄 —— stdin 是 NUL 或已关闭的管道时一启动就读到 EOF 退出,
        // 屏幕上一个字也没有。显式声明「标准句柄由我给」并全部留空,子进程才会落到伪控制台上。
        startupInfo.StartupInfo.dwFlags = NativeMethods.STARTF_USESTDHANDLES;
        IntPtr attrListSize = IntPtr.Zero;
        NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);
        startupInfo.lpAttributeList = Marshal.AllocHGlobal(attrListSize);
        IntPtr environmentBlock = IntPtr.Zero;
        try
        {
            if (!NativeMethods.InitializeProcThreadAttributeList(startupInfo.lpAttributeList, 1, 0, ref attrListSize) ||
                !NativeMethods.UpdateProcThreadAttribute(startupInfo.lpAttributeList, 0,
                    NativeMethods.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new InvalidOperationException($"ProcThreadAttribute setup failed: {Marshal.GetLastWin32Error()}");
            }
            uint creationFlags = NativeMethods.EXTENDED_STARTUPINFO_PRESENT;
            if (environmentOverrides is { Count: > 0 })
            {
                environmentBlock = BuildUnicodeEnvironmentBlock(environmentOverrides);
                creationFlags |= NativeMethods.CREATE_UNICODE_ENVIRONMENT;
            }
            // 自己调 CreateProcessW(Process.Start 不支持 PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE),再把进程句柄交给
            // WindowsProcessStartArguments.Start(.NET 11)包成 Process。以前是关掉句柄后按 PID 重新 GetProcessById:
            // shell 一启动就退出时会抛「进程不存在」,PID 被复用时还会拿到别的进程。现在 Process 直接持有 CreateProcess 的句柄。
            IntPtr job = IntPtr.Zero;
            Process process = WindowsProcessStartArguments.Start(
                new ProcessStartInfo { FileName = commandLine, UseShellExecute = false },
                _ =>
                {
                    if (!NativeMethods.CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                            creationFlags, environmentBlock, workingDirectory,
                            ref startupInfo, out NativeMethods.PROCESS_INFORMATION processInfo))
                    {
                        // 外层按界面语言包一句「启动 {shell} 失败:…」(Msg_LocalShellStartFailed),这里只给技术细节,与上一行同样写英文
                        throw new InvalidOperationException($"CreateProcess failed ({Marshal.GetLastWin32Error()}).");
                    }

                    // 把刚启动的 shell 收进「随句柄关闭而整树终止」的 Job,关标签时据此秒杀进程树。
                    // 需在交出进程句柄前分配(AssignProcessToJobObject 要拿有效的进程句柄)。
                    job = CreateKillOnCloseJob(processInfo.hProcess);
                    NativeMethods.CloseHandle(processInfo.hThread);
                    return processInfo.hProcess;
                });
            var input = new FileStream(new(inputWrite, true), FileAccess.Write, 4096);
            var output = new FileStream(new(outputRead, true), FileAccess.Read, 16384);
            return new(console, bundled, input, output, process, job);
        }
        catch
        {
            ClosePseudoConsoleHandle(bundled, console);
            NativeMethods.CloseHandle(inputWrite);
            NativeMethods.CloseHandle(outputRead);
            throw;
        }
        finally
        {
            if (environmentBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(environmentBlock);
            }
            NativeMethods.DeleteProcThreadAttributeList(startupInfo.lpAttributeList);
            Marshal.FreeHGlobal(startupInfo.lpAttributeList);
        }
    }

    /// <summary>调整伪控制台的列/行尺寸(数值钳制在 2–500);伪控制台已关闭时什么也不做。ConPTY 只认字符格。</summary>
    public void Resize(int columns, int rows)
    {
        lock (_consoleGate)
        {
            if (_consoleClosed)
            {
                return;
            }
            NativeMethods.COORD size = new()
            {
                X = (short)Math.Clamp(columns, 2, 500),
                Y = (short)Math.Clamp(rows, 2, 500)
            };
            _ = _bundled is not null
                ? _bundled.Resize(_console, size)
                : NativeMethods.ResizePseudoConsole(_console, size);
        }
    }

    /// <summary>
    /// 关闭伪控制台并释放写端(幂等、线程安全)。之后读端会读到断管。
    /// </summary>
    /// <returns>这一次调用真的关掉了伪控制台时为 <see langword="true" />;此前已关闭时为 <see langword="false" />。</returns>
    public bool CloseConsole()
    {
        lock (_consoleGate)
        {
            if (_consoleClosed)
            {
                return false;
            }
            _consoleClosed = true;
            ClosePseudoConsoleHandle(_bundled, _console);
            try
            {
                Input.Dispose();
            }
            catch
            {
                // 忽略
            }
            return true;
        }
    }

    private static void ClosePseudoConsoleHandle(BundledConPty? bundled, IntPtr console)
    {
        if (bundled is not null)
        {
            bundled.Close(console);
        }
        else
        {
            NativeMethods.ClosePseudoConsole(console);
        }
    }

    /// <summary>
    /// 终止整棵进程树:有 Job 时关掉 Job(内核一次性终止,O(1),不枚举系统进程),
    /// 否则退回杀直接子进程(<c>Kill()</c> 同样不枚举进程树)。进程已自行退出时静默返回。
    /// </summary>
    public void TerminateTree()
    {
        try
        {
            if (_job != IntPtr.Zero)
            {
                NativeMethods.TerminateJobObject(_job, 0);
            }
            else if (!Process.HasExited)
            {
                Process.Kill();
            }
        }
        catch
        {
            // 进程可能已自行退出。
        }
    }

    /// <summary>释放读端、Job 句柄与进程对象(幂等)。调用前应先 <see cref="TerminateTree" /> 与 <see cref="CloseConsole" />。</summary>
    public void ReleaseHandles()
    {
        if (_released)
        {
            return;
        }
        _released = true;
        try
        {
            Output.Dispose();
        }
        catch
        {
            // 忽略
        }
        if (_job != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_job);
        }
        Process.Dispose();
    }

    /// <summary>退出码的可读形式:十进制加十六进制(0xC0000142 之类的 NTSTATUS 只有十六进制认得出);取不到时为 "unknown"。</summary>
    public static string DescribeExitCode(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            int code = process.ExitCode;
            return $"{code} (0x{code:X8})";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unknown";
        }
    }

    private static IntPtr BuildUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && key.Length > 0 && !key.Contains('\0'))
            {
                string val = (entry.Value as string ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal);
                merged[key] = val;
            }
        }
        foreach ((string key, string value) in overrides)
        {
            if (!string.IsNullOrEmpty(key) && !key.Contains('=') && !key.Contains('\0'))
            {
                merged[key] = (value ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal);
            }
        }
        var builder = new StringBuilder();
        foreach ((string key, string value) in merged)
        {
            builder.Append(key).Append('=').Append(value).Append('\0');
        }
        builder.Append('\0');
        if (builder.Length < 2)
        {
            builder.Append('\0');
        }
        byte[] utf16 = Encoding.Unicode.GetBytes(builder.ToString());
        IntPtr block = Marshal.AllocHGlobal(utf16.Length);
        Marshal.Copy(utf16, 0, block, utf16.Length);
        return block;
    }

    /// <summary>把进程收进一个 <c>KILL_ON_JOB_CLOSE</c> 的 Job Object;失败(如受限环境)返回 <see cref="IntPtr.Zero" />。</summary>
    private static IntPtr CreateKillOnCloseJob(IntPtr processHandle)
    {
        IntPtr job = NativeMethods.CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int length = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr infoPtr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, infoPtr, false);
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, infoPtr, (uint)length) ||
                !NativeMethods.AssignProcessToJobObject(job, processHandle))
            {
                NativeMethods.CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(infoPtr);
        }
        return job;
    }

    /// <summary>
    /// 随应用分发的 <c>conpty.dll</c> + <c>OpenConsole.exe</c>(来自 <c>Microsoft.Windows.Console.ConPTY</c>)。
    /// 只从 <see cref="AppContext.BaseDirectory" /> 下的绝对路径按 <c>LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32</c>
    /// 装载,绝不搜当前目录或 PATH;且先确认同位置存在与当前系统原生架构匹配的 <c>OpenConsole.exe</c>,避免 <c>conpty.dll</c>
    /// 静默退回系统 <c>conhost.exe</c>。
    /// </summary>
    private sealed unsafe class BundledConPty
    {
        private readonly delegate* unmanaged[Stdcall]<NativeMethods.COORD, IntPtr, IntPtr, uint, IntPtr*, int> _create;
        private readonly delegate* unmanaged[Stdcall]<IntPtr, NativeMethods.COORD, int> _resize;
        private readonly delegate* unmanaged[Stdcall]<IntPtr, void> _close;

        private BundledConPty(IntPtr create, IntPtr resize, IntPtr close)
        {
            _create = (delegate* unmanaged[Stdcall]<NativeMethods.COORD, IntPtr, IntPtr, uint, IntPtr*, int>)create;
            _resize = (delegate* unmanaged[Stdcall]<IntPtr, NativeMethods.COORD, int>)resize;
            _close = (delegate* unmanaged[Stdcall]<IntPtr, void>)close;
        }

        public int Create(NativeMethods.COORD size, IntPtr inputRead, IntPtr outputWrite, uint flags, out IntPtr console)
        {
            IntPtr handle;
            int hr = _create(size, inputRead, outputWrite, flags, &handle);
            console = handle;
            return hr;
        }

        public int Resize(IntPtr console, NativeMethods.COORD size) => _resize(console, size);

        public void Close(IntPtr console) => _close(console);

        public static BundledConPty? TryLoad()
        {
            string baseDir = AppContext.BaseDirectory;
            if (string.IsNullOrEmpty(baseDir))
            {
                return null;
            }
            string? processArch = ArchFolder(RuntimeInformation.ProcessArchitecture);
            string? osArch = ArchFolder(RuntimeInformation.OSArchitecture);
            if (osArch is null)
            {
                return null;
            }

            // 发布布局:conpty.dll 在根目录,OpenConsole.exe 在 {osArch}\OpenConsole.exe(或根目录)。
            // 无 RID 开发/测试布局:conpty.dll 与 OpenConsole.exe 并排在 runtimes\win-{processArch}\native\。
            string? candidate = ResolveCandidate(Path.Combine(baseDir, "conpty.dll"), processArch, osArch);
            if (candidate is null && processArch is not null)
            {
                candidate = ResolveCandidate(Path.Combine(baseDir, "runtimes", $"win-{processArch}", "native", "conpty.dll"), processArch, osArch);
            }
            if (candidate is null)
            {
                return null;
            }

            IntPtr module = NativeMethods.LoadLibraryExW(
                candidate,
                IntPtr.Zero,
                NativeMethods.LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | NativeMethods.LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (module == IntPtr.Zero)
            {
                return null;
            }
            if (NativeLibrary.TryGetExport(module, "ConptyCreatePseudoConsole", out IntPtr create)
                && NativeLibrary.TryGetExport(module, "ConptyResizePseudoConsole", out IntPtr resize)
                && NativeLibrary.TryGetExport(module, "ConptyClosePseudoConsole", out IntPtr close))
            {
                return new(create, resize, close);
            }
            NativeLibrary.Free(module);
            return null;
        }

        internal static string? ResolveCandidate(string dllPath, string? processArch, string osArch)
        {
            if (!File.Exists(dllPath))
            {
                return null;
            }
            string? dir = Path.GetDirectoryName(dllPath);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }
            // 与 winconpty.cpp 的查找次序对齐:先同目录 OpenConsole.exe(仅在进程架构等于系统原生架构时认可,
            // 避免 ARM64 系统跑 x64 进程时误启 x64 OpenConsole),再查 {osArch}\OpenConsole.exe。
            bool hasHost = (string.Equals(processArch, osArch, StringComparison.Ordinal)
                            && File.Exists(Path.Combine(dir, "OpenConsole.exe")))
                           || File.Exists(Path.Combine(dir, osArch, "OpenConsole.exe"));
            return hasHost ? dllPath : null;
        }

        private static string? ArchFolder(Architecture architecture) =>
            architecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => null
            };
    }

    private static partial class NativeMethods
    {
        public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        public const int STARTF_USESTDHANDLES = 0x00000100;
        public const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
        public const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", SetLastError = true,
            StringMarshalling = StringMarshalling.Utf16)]
        public static partial IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial IntPtr CreateJobObjectW(IntPtr lpJobAttributes, IntPtr lpName);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetInformationJobObject(IntPtr hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, uint cbJobObjectInformationLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool TerminateJobObject(IntPtr hJob, uint uExitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, int nSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CloseHandle(IntPtr hObject);

        [LibraryImport("kernel32.dll")]
        public static partial int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

        [LibraryImport("kernel32.dll")]
        public static partial int ResizePseudoConsole(IntPtr hPC, COORD size);

        [LibraryImport("kernel32.dll")]
        public static partial void ClosePseudoConsole(IntPtr hPC);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [LibraryImport("kernel32.dll")]
        public static partial void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        // EntryPoint 必须写全:LibraryImport 不做 DllImport 那套 CharSet 自动加 "W" 后缀,
        // 漏了就是运行期 EntryPointNotFoundException(编译期无感)。
        [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true,
            StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CreateProcess(
            string? lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [StructLayout(LayoutKind.Sequential)]
        public struct COORD
        {
            public short X;
            public short Y;
        }

        // 三个字符串字段本进程从不设置(始终 null),声明成指针即可让整个结构保持 blittable
        // —— LibraryImport 的源生成封送要求结构可直接按位传递,含 string 字段会拒绝生成。
        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
