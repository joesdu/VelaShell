using System.Runtime.InteropServices;

namespace VelaShell.Core.Models;

/// <summary>
/// 系统标准用户目录(桌面、下载、文档)的平台真实位置查询。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>Windows:<c>下载</c> 经 <c>SHGetKnownFolderPath(FOLDERID_Downloads)</c> 取重定向后的真实位置(#257),桌面与文档由系统已知文件夹给出;</item>
///   <item>Linux:按 freedesktop XDG 用户目录规范依次读 <c>XDG_DESKTOP_DIR</c> / <c>XDG_DOWNLOAD_DIR</c> / <c>XDG_DOCUMENTS_DIR</c> 环境变量与 <c>$XDG_CONFIG_HOME/user-dirs.dirs</c>(支持 <c>~/桌面</c>、<c>~/下载</c>、<c>~/文档</c> 等本地化目录;禁用项指向 <c>$HOME</c> 时由调用方去重);</item>
///   <item>macOS:.NET 的 <c>SpecialFolder.MyDocuments</c> 等同 <c>Personal</c> 返回 <c>$HOME</c>,因此由 <see cref="UserPathResolver" /> 显式按 Finder 约定落到 <c>~/Desktop</c>、<c>~/Downloads</c>、<c>~/Documents</c>。</item>
/// </list>
/// 取不到一律返回 null,由 <see cref="UserPathResolver" /> 按平台默认子目录兜底。
/// </remarks>
internal static partial class SystemFolders
{
    /// <summary>FOLDERID_Downloads。</summary>
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>KF_FLAG_DONT_VERIFY:目录暂时不可达(如重定向到未连接的移动盘)时也返回路径,存在性由调用方判。</summary>
    private const uint KfFlagDontVerify = 0x00004000;

    /// <summary>系统"桌面"目录;取不到返回 null。</summary>
    internal static string? Desktop()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) is { Length: > 0 } path ? path : null;
            }
            return OperatingSystem.IsLinux() ? LinuxXdgDirectory("XDG_DESKTOP_DIR") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            return null;
        }
    }

    /// <summary>系统"下载"目录;取不到返回 null。</summary>
    /// <remarks>不做缓存:用户在运行期改了下载目录位置,下一次用到时就该生效。</remarks>
    internal static string? Downloads()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsDownloads();
            }
            return OperatingSystem.IsLinux() ? LinuxXdgDirectory("XDG_DOWNLOAD_DIR") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            // 问不到就当没有:下载目录不值得让调用方炸掉。
            return null;
        }
    }

    /// <summary>系统"文档"目录;取不到返回 null。</summary>
    internal static string? Documents()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } path ? path : null;
            }
            return OperatingSystem.IsLinux() ? LinuxXdgDirectory("XDG_DOCUMENTS_DIR") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            return null;
        }
    }

    private static string? WindowsDownloads()
    {
        nint buffer = 0;
        try
        {
            return SHGetKnownFolderPath(in FolderIdDownloads, KfFlagDontVerify, 0, out buffer) == 0 && buffer != 0
                ? Marshal.PtrToStringUni(buffer)
                : null;
        }
        finally
        {
            if (buffer != 0)
            {
                // 无论成败都要还:SHGetKnownFolderPath 用 CoTaskMemAlloc 分配返回串。
                Marshal.FreeCoTaskMem(buffer);
            }
        }
    }

    /// <summary>
    /// XDG 用户目录:先看环境变量(桌面会话通常不导出,但用户可以自己导),
    /// 再读 <c>$XDG_CONFIG_HOME/user-dirs.dirs</c>(默认 <c>~/.config/user-dirs.dirs</c>)。
    /// </summary>
    private static string? LinuxXdgDirectory(string variableName)
    {
        string home = UserPathResolver.Home;
        if (Environment.GetEnvironmentVariable(variableName) is { Length: > 0 } fromEnv)
        {
            return ExpandXdgValue(fromEnv, home);
        }

        string configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdgConfig
            ? xdgConfig
            : Path.Combine(home, ".config");
        string file = Path.Combine(configHome, "user-dirs.dirs");
        return !File.Exists(file) ? null : ParseXdgUserDirs(File.ReadLines(file), variableName, home);
    }

    /// <summary>从 <c>user-dirs.dirs</c> 行序列中提取指定 XDG 目录键并展开 <c>$HOME</c>。</summary>
    internal static string? ParseXdgUserDirs(IEnumerable<string> lines, string variableName, string home)
    {
        string keyPrefix = variableName + "=";
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('#') || !line.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            string value = line[keyPrefix.Length..].Trim().Trim('"');
            return value.Length == 0 ? null : ExpandXdgValue(value, home);
        }
        return null;
    }

    /// <summary>展开 user-dirs.dirs 里的 <c>$HOME</c> / <c>${HOME}</c> 前缀(该文件只用这一个变量)。</summary>
    internal static string ExpandXdgValue(string value, string home)
    {
        ReadOnlySpan<string> prefixes = ["$HOME/", "${HOME}/"];
        foreach (string prefix in prefixes)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                string tail = value[prefix.Length..].TrimStart('/');
                return tail.Length == 0 ? home : Path.Combine(home, tail);
            }
        }
        return value is "$HOME" or "${HOME}" ? home : value;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetKnownFolderPath")]
    private static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);
}
