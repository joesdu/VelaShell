using System.Net;
using VelaShell.Core.Sftp;

namespace VelaShell.Services;

/// <summary>
/// 目录补全把终端上报的目录换成真正去枚举的路径。上报来自终端输出(OSC 7 / 9;9 / 633 / 1337),
/// 终端里打印的任何内容都能伪造它,所以本机路径只接受盘符或 POSIX 绝对路径,不碰网络与设备路径。
/// </summary>
internal static class DirectoryCompletionPaths
{
    private static readonly string[] LocalHostNames = BuildLocalHostNames();

    /// <summary>
    /// 本地终端:把上报目录换成本机路径。<c>~/</c> 换成主目录,Git Bash 的 <c>/c/x</c> 与 OSC 7 的 <c>/C:/x</c> 换成 <c>C:/x</c>。
    /// Windows 上只接受 <c>X:\</c> 形式的盘符路径 —— UNC(<c>\\主机\共享</c>、<c>//主机/共享</c>)会让系统拿当前账户向那台主机做 SMB 认证,
    /// <c>\\?\</c>、<c>\\.\</c>、<c>\??\</c> 是设备路径,一律拒绝(返回 null)。
    /// </summary>
    internal static string? ToLocalPath(string directory, string home, bool windows)
    {
        if (directory.Contains('\0'))
        {
            return null;
        }
        string path = directory.StartsWith("~/", StringComparison.Ordinal)
            ? home.TrimEnd('/', '\\') + (windows ? "\\" : "/") + directory[2..]
            : directory;
        if (!windows)
        {
            return path.StartsWith('/') ? path : null;
        }
        if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == '/')
        {
            path = path[1] + ":" + path[2..];
        }
        else if (path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '/')
        {
            path = path[1..]; // OSC 7 在 Windows 上的写法:file://主机/C:/x
        }
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
            ? path
            : null;
    }

    /// <summary>
    /// Windows OpenSSH 对端:SFTP 用 <c>/C:/x</c> 形式。把 <c>C:\x\</c>、<c>C:/x/</c> 换过去,已是 <c>/C:/</c> 形式的原样返回;
    /// 其余(UNC、没有盘符的路径)返回 null。
    /// </summary>
    internal static string? ToWindowsSftpPath(string directory)
    {
        if (directory.Contains('\0'))
        {
            return null;
        }
        string path = directory.Replace('\\', '/');
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/')
        {
            path = "/" + path;
        }
        return path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '/'
            ? path
            : null;
    }

    /// <summary>
    /// OSC 7 上报的主机是不是本机:空、<c>localhost</c>、本机名或它的完全限定名。不是本机说明这是终端里嵌套的远端 shell(ssh、容器)在报目录,
    /// 那个路径不在本机。<paramref name="host" /> 为 null 表示上报方式不带主机(OSC 9;9 / 633 / 1337),无从判断时按本机处理。
    /// </summary>
    internal static bool IsLocalHost(string? host) => IsLocalHost(host, LocalHostNames);

    internal static bool IsLocalHost(string? host, IReadOnlyCollection<string> localNames)
    {
        if (host is null || host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return localNames.Any(name => SameHost(name, host));
    }

    /// <summary>两个上报主机是不是同一台:比较第一段(短名与完全限定名算同一台),不分大小写。</summary>
    internal static bool SameHost(string a, string b) => FirstLabel(a).Equals(FirstLabel(b), StringComparison.OrdinalIgnoreCase);

    private static string FirstLabel(string name) => name.Split('.', 2)[0];

    private static string[] BuildLocalHostNames()
    {
        var names = new List<string> { Environment.MachineName };
        try
        {
            // 只读本机名,不发网络请求;Windows 的 MachineName 是截到 15 个字符的 NetBIOS 名,DNS 名可能更长。
            names.Add(Dns.GetHostName());
        }
        catch (Exception)
        {
            // 取不到就只认 MachineName。
        }
        return [.. names.Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>
/// 本地终端的目录枚举。离线的网络盘会让枚举卡住,而取消令牌打断不了一个卡在系统调用里的线程,
/// 所以全应用同一时刻只放一个枚举出去,并且只等 <see cref="Patience" />:超时就放弃这一次(那个线程自己跑完才归还名额),
/// 最坏情况也只多堵一个线程池线程,不会每次按键再堵一个。
/// </summary>
internal static class LocalDirectoryLister
{
    /// <summary>等一次本机枚举最多多久。</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private static readonly SemaphoreSlim Slot = new(1, 1);

    /// <summary>列本机目录下的子目录名;<paramref name="reportedPath" /> 是 shell 报来的写法。</summary>
    internal static async Task<RemoteSubdirectoryNames> ListAsync(string reportedPath, int maxNames, CancellationToken cancellationToken)
    {
        bool windows = OperatingSystem.IsWindows();
        string path = DirectoryCompletionPaths.ToLocalPath(
                reportedPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), windows)
            ?? throw new NotSupportedException("The reported directory is not a local path.");
        if (windows && IsNetworkDrive(path))
        {
            throw new NotSupportedException("Directory completion does not enumerate network drives.");
        }
        if (!Slot.Wait(0, CancellationToken.None))
        {
            throw new DirectorySourceBusyException("A previous local directory listing is still running.");
        }
        Task<RemoteSubdirectoryNames> work = Task.Run(() =>
        {
            try
            {
                return Enumerate(path, maxNames, windows);
            }
            finally
            {
                Slot.Release();
            }
        }, CancellationToken.None);
        // 超时或取消后没人再等它:先挂上观察,它晚些失败也不会变成未观察的异常。
        _ = work.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            return await work.WaitAsync(Patience, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new DirectorySourceBusyException("Local directory listing timed out.");
        }
    }

    private static RemoteSubdirectoryNames Enumerate(string path, int maxNames, bool windows)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            // Windows 上跳过隐藏 / 系统目录($Recycle.Bin、System Volume Information);
            // Unix 上 .NET 把点开头的名字也当隐藏,那些要留给「键入了 . 才列」的规则处理。
            AttributesToSkip = windows ? FileAttributes.Hidden | FileAttributes.System : 0,
        };
        var names = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(path, "*", options))
        {
            if (names.Count >= maxNames)
            {
                return new(names, Truncated: true);
            }
            names.Add(Path.GetFileName(directory));
        }
        return new(names, Truncated: false);
    }

    private static bool IsNetworkDrive(string path)
    {
        try
        {
            return new DriveInfo(path[..2]).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
