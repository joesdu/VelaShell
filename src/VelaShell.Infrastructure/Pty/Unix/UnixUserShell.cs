using System.Runtime.InteropServices;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 当前用户的登录 shell(用户数据库里的 <c>pw_shell</c>):Linux 的 <c>/etc/passwd</c> / NSS,macOS 的目录服务。
/// </summary>
/// <remarks>
/// 先问用户数据库、再看 <c>$SHELL</c>:从桌面(Finder、启动器)打开的程序不一定带 <c>$SHELL</c>,
/// 而用户用 <c>chsh</c> 改过的登录 shell 只有用户数据库里那份是准的。
/// </remarks>
public static unsafe partial class UnixUserShell
{
    /// <summary>当前用户的登录 shell 的绝对路径;非 Linux / macOS、或者哪里都查不到时为 null。</summary>
    public static string? LoginShell()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return null;
        }
        string? shell = null;
        try
        {
            shell = FromUserDatabase();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 极简的 libc(没有 NSS)里查不到,退回环境变量。
        }
        if (string.IsNullOrWhiteSpace(shell))
        {
            shell = Environment.GetEnvironmentVariable("SHELL");
        }
        return string.IsNullOrWhiteSpace(shell) || !shell.StartsWith('/') ? null : shell.Trim();
    }

    private static string? FromUserDatabase()
    {
        // struct passwd 里 pw_shell 的偏移(64 位):
        //   glibc / musl:pw_name, pw_passwd, pw_uid, pw_gid, pw_gecos, pw_dir, pw_shell → 40
        //   macOS:       pw_name, pw_passwd, pw_uid, pw_gid, pw_change, pw_class, pw_gecos, pw_dir, pw_shell → 56
        int shellOffset = OperatingSystem.IsMacOS() ? 56 : 40;
        uint uid = GetUid();
        byte* entry = stackalloc byte[128];
        for (int size = 16 * 1024; size <= 1024 * 1024; size *= 4)
        {
            byte[] buffer = new byte[size];
            nint result;
            int error;
            fixed (byte* strings = buffer)
            {
                error = GetPwUidR(uid, entry, strings, (nuint)size, &result);
                if (error == 0)
                {
                    return result == 0 ? null : Marshal.PtrToStringUTF8(*(nint*)(entry + shellOffset));
                }
            }
            if (error != Erange)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>ERANGE:缓冲区不够大。Linux 与 macOS 都是 34。</summary>
    private const int Erange = 34;

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();

    // 返回错误码本身(0 = 成功;找不到用户时也是 0,result 为 NULL),不设 errno。
    [LibraryImport("libc", EntryPoint = "getpwuid_r")]
    private static partial int GetPwUidR(uint uid, byte* entry, byte* buffer, nuint size, nint* result);
}
