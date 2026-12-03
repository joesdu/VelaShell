using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 命名管道两端互相认人:取对端进程 Id、取某个进程的映像路径(#854)。
/// </summary>
/// <remarks>
/// 与 <see cref="PseudoConsoleProcess" /> 一样编进主程序与提权宿主两个程序集,只许用 BCL。
/// 管道名与随机数只保证「唯一」,不保证「是谁」—— 同一用户下的任何进程都能抢先连上同名管道、
/// 或者抢先建一个同名管道等宿主来连。所以两端都要按内核给的对端进程 Id 再认一遍:
/// 主程序认「连上来的就是我刚用 UAC 拉起的那个宿主」,宿主认「管道那头就是拉起我的那个主程序,
/// 而且它装在我旁边」。
/// </remarks>
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
internal static unsafe partial class PipePeer
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    /// <summary>管道服务端:连上来的客户端进程 Id;取不到时为 null。</summary>
    public static int? GetClientProcessId(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : null;
    }

    /// <summary>管道客户端:管道服务端进程 Id;取不到时为 null。</summary>
    public static int? GetServerProcessId(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : null;
    }

    /// <summary>
    /// 进程的映像全路径(Win32 形式,如 <c>C:\Program Files\VelaShell\VelaShell.exe</c>);进程不存在或打不开时为 null。
    /// 只要 <c>PROCESS_QUERY_LIMITED_INFORMATION</c>:提权进程查普通进程、普通进程查提权进程都给。
    /// </summary>
    public static string? GetProcessImagePath(int processId)
    {
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            char[] buffer = new char[32768];
            uint size = (uint)buffer.Length;
            fixed (char* p = buffer)
            {
                return QueryFullProcessImageNameW(process, 0, p, ref size) ? new string(buffer, 0, (int)size) : null;
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>两个路径是否指向同一目录(不区分大小写、忽略结尾分隔符)。</summary>
    public static bool IsSameDirectory(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    // EntryPoint 即 W 版本的真名:LibraryImport 不做 A/W 后缀探测。缓冲区按字符计(含结尾 NUL),
    // 返回时 size 改写为不含 NUL 的字符数。
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* exeName, ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
