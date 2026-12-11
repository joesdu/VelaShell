using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.Core.Ssh;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 本地 shell 进程的轻量操作系统探针(仅在用户输入 <c>cd </c> 时按需调用,不轮询、不向 PTY 发任何字符):
/// <list type="bullet">
///   <item>Linux:读 <c>/proc/&lt;pid&gt;/cwd</c> 与 <c>/proc/&lt;pid&gt;/stat</c>(<c>pgrp != tpgid</c>);</item>
///   <item>macOS:经 <c>libSystem</c> 的 <c>proc_pidinfo(PROC_PIDVNODEPATHINFO)</c> 与 <c>tcgetpgrp</c>;</item>
///   <item>Windows:经 <c>CreateToolhelp32Snapshot</c> 检查 shell 是否有子进程(如 <c>ssh.exe</c>、<c>wsl.exe</c>)。</item>
/// </list>
/// </summary>
internal static unsafe partial class LocalShellProcessProbe
{
    private const uint Th32CsSnapProcess = 0x00000002;
    private const int ProcPidVnodePathInfo = 9;
    private const int ProcVnodePathInfoSize = 2352;
    private const int VnodePathOffset = 152;
    private const int MaxPathLen = 1024;

    [SupportedOSPlatform("windows")]
    public static LocalProcessContext QueryWindows(int shellPid)
    {
        if (shellPid <= 0)
        {
            return new(null, false);
        }
        bool hasChild = HasWindowsChildProcess((uint)shellPid);
        return new(WorkingDirectory: null, HasForegroundChild: hasChild);
    }

    [SupportedOSPlatform("linux")]
    public static LocalProcessContext QueryLinux(int shellPid)
    {
        if (shellPid <= 0)
        {
            return new(null, false);
        }
        bool hasForegroundChild = false;
        try
        {
            string stat = File.ReadAllText($"/proc/{shellPid}/stat");
            int closeParen = stat.LastIndexOf(')');
            if (closeParen > 0 && closeParen + 2 < stat.Length)
            {
                // ')' 之后依次为: state(0) ppid(1) pgrp(2) session(3) tty_nr(4) tpgid(5)
                string[] fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 5
                    && int.TryParse(fields[2], out int pgrp)
                    && int.TryParse(fields[5], out int tpgid)
                    && tpgid > 0)
                {
                    hasForegroundChild = tpgid != pgrp;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 进程刚退出或 /proc 不可读时按保守处理。
        }

        string? cwd = null;
        try
        {
            FileSystemInfo? target = File.ResolveLinkTarget($"/proc/{shellPid}/cwd", returnFinalTarget: false);
            if (target is { FullName.Length: > 0 } && target.FullName.StartsWith('/'))
            {
                cwd = target.FullName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new(cwd, hasForegroundChild);
    }

    [SupportedOSPlatform("macos")]
    public static LocalProcessContext QueryMacOS(int shellPid, int foregroundProcessGroup)
    {
        if (shellPid <= 0)
        {
            return new(null, false);
        }
        bool hasForegroundChild = false;
        if (foregroundProcessGroup > 0)
        {
            int pgrp = GetProcessGroupId(shellPid);
            if (pgrp > 0)
            {
                hasForegroundChild = foregroundProcessGroup != pgrp;
            }
        }

        string? cwd = TryReadMacOsCwd(shellPid);
        return new(cwd, hasForegroundChild);
    }

    [SupportedOSPlatform("windows")]
    private static bool HasWindowsChildProcess(uint shellPid)
    {
        nint snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == -1)
        {
            return false;
        }
        try
        {
            PROCESSENTRY32W entry = default;
            entry.dwSize = (uint)sizeof(PROCESSENTRY32W);
            if (!Process32FirstW(snapshot, ref entry))
            {
                return false;
            }

            string? rootExe = null;
            List<(uint Pid, uint ParentPid, string Exe)> processes = [];
            do
            {
                string exe = ReadFixedString(entry.szExeFile, 260);
                if (entry.th32ProcessID == shellPid)
                {
                    rootExe = exe;
                    continue;
                }
                if (entry.th32ProcessID != entry.th32ParentProcessID && !IsConsoleInfrastructureProcess(exe))
                {
                    processes.Add((entry.th32ProcessID, entry.th32ParentProcessID, exe));
                }
            }
            while (Process32NextW(snapshot, ref entry));

            // 找出 shell 的直接非控制台子进程。
            uint effectivePid = shellPid;
            List<(uint Pid, string Exe)> directChildren = [];
            foreach ((uint pid, uint parentPid, string exe) in processes)
            {
                if (parentPid == shellPid)
                {
                    directChildren.Add((pid, exe));
                }
            }
            if (directChildren.Count == 0)
            {
                return false;
            }

            // Git for Windows 的 Git\bin\bash.exe 是常驻包装器,会唯一拉起一个同名子进程 Git\usr\bin\bash.exe:
            // 遇到"唯一同名子进程"时往下走一跳,看真正交互的 shell 下有没有子进程(如 ssh.exe / python.exe)。
            if (directChildren.Count == 1
                && rootExe is not null
                && string.Equals(directChildren[0].Exe, rootExe, StringComparison.OrdinalIgnoreCase))
            {
                effectivePid = directChildren[0].Pid;
                foreach ((_, uint parentPid, _) in processes)
                {
                    if (parentPid == effectivePid)
                    {
                        return true;
                    }
                }
                return false;
            }

            return true;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    private static string ReadFixedString(char* buffer, int maxChars)
    {
        int len = 0;
        while (len < maxChars && buffer[len] != '\0')
        {
            len++;
        }
        return new string(buffer, 0, len);
    }

    private static bool IsConsoleInfrastructureProcess(string exeName) =>
        string.Equals(exeName, "conhost.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(exeName, "OpenConsole.exe", StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("macos")]
    private static string? TryReadMacOsCwd(int pid)
    {
        byte* buffer = stackalloc byte[ProcVnodePathInfoSize];
        int written = ProcPidInfo(pid, ProcPidVnodePathInfo, 0, buffer, ProcVnodePathInfoSize);
        if (written < VnodePathOffset + 2)
        {
            return null;
        }
        int maxLen = Math.Min(MaxPathLen, written - VnodePathOffset);
        int len = 0;
        byte* pathStart = buffer + VnodePathOffset;
        while (len < maxLen && pathStart[len] != 0)
        {
            len++;
        }
        if (len == 0 || pathStart[0] != (byte)'/')
        {
            return null;
        }
        return Encoding.UTF8.GetString(pathStart, len);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateToolhelp32Snapshot", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [SupportedOSPlatform("macos")]
    [LibraryImport("libSystem.B.dylib", EntryPoint = "getpgid", SetLastError = true)]
    private static partial int GetProcessGroupId(int pid);

    [SupportedOSPlatform("macos")]
    [LibraryImport("libSystem.B.dylib", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static partial int ProcPidInfo(int pid, int flavor, ulong arg, byte* buffer, int bufferSize);
}
