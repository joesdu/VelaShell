using System.Security;
using Microsoft.Extensions.Logging;

using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;

namespace VelaShell.ViewModels;

/// <summary>本地快捷位置与物理根的分类,供侧栏与下拉列表按类型选择图标。</summary>
public enum LocalRootKind
{
    /// <summary>磁盘盘符或文件系统根(如 <c>C:\</c>、<c>/</c>)。</summary>
    Drive,

    /// <summary>用户主目录(<c>~</c>)。</summary>
    Home,

    /// <summary>桌面目录。</summary>
    Desktop,

    /// <summary>下载目录。</summary>
    Downloads,

    /// <summary>文档目录。</summary>
    Documents,
}

/// <summary>一个可选中的本地文件系统根或常用位置。</summary>
public sealed record LocalRootEntry(
    string DisplayName,
    string FullPath,
    bool IsAccessible,
    string Tooltip,
    LocalRootKind Kind = LocalRootKind.Drive
)
{
    /// <summary>是否为用户主目录。</summary>
    public bool IsHome => Kind == LocalRootKind.Home;

    /// <summary>是否为桌面目录。</summary>
    public bool IsDesktop => Kind == LocalRootKind.Desktop;

    /// <summary>是否为下载目录。</summary>
    public bool IsDownloads => Kind == LocalRootKind.Downloads;

    /// <summary>是否为文档目录。</summary>
    public bool IsDocuments => Kind == LocalRootKind.Documents;

    /// <summary>是否为磁盘或文件系统根。</summary>
    public bool IsDrive => Kind == LocalRootKind.Drive;
}

/// <summary>本地面板窄删除缝所用的文件系统元数据。</summary>
internal sealed record LocalFileSystemEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTime LastModified,
    bool IsReparsePoint = false,
    bool IsHiddenOrSystem = false
);

/// <summary>用于确定性本地面板遍历与删除测试的最小文件系统接缝。</summary>
internal interface ILocalFileSystem
{
    Task<IReadOnlyList<LocalFileSystemEntry>> EnumerateAsync(
        string path,
        CancellationToken cancellationToken
    );

    Task DeleteFileAsync(string path, CancellationToken cancellationToken);

    Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken);

    /// <summary>将本地文件或目录移动(重命名)到同一卷内的新路径。</summary>
    Task MoveAsync(string sourcePath, string destPath, CancellationToken cancellationToken);

    /// <summary>在给定路径创建目录(幂等)。</summary>
    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken);

    /// <summary>返回文件大小(字节);若路径不存在或是一个目录则返回 -1。</summary>
    Task<long> GetFileSizeAsync(string path, CancellationToken cancellationToken);

    /// <summary>以只读方式打开文件。</summary>
    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);

    /// <summary>以给定模式(如 Append 用于续传)打开文件写入。</summary>
    Task<Stream> OpenWriteAsync(string path, FileMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// 监视一个目录的直接子项变化;返回的句柄被释放即停止监视。
    /// </summary>
    /// <remarks>
    /// 监视不了(网络盘、句柄耗尽、目录已消失)时返回 null,调用方退化为"不自动刷新" ——
    /// 这不是错误,不该弹任何东西。
    /// </remarks>
    /// <param name="directory">要监视的目录。</param>
    /// <param name="onChanged">目录内容变化时回调(可能在任意线程上)。</param>
    /// <returns>停止监视用的句柄;无法监视时为 null。</returns>
    IDisposable? Watch(string directory, Action onChanged);
}

/// <summary>枚举平台本地根,避免面板与 DriveInfo 耦合。</summary>
internal interface ILocalRootProvider
{
    Task<IReadOnlyList<LocalRootEntry>> EnumerateAsync(CancellationToken cancellationToken);
}

internal sealed class PhysicalLocalFileSystem : ILocalFileSystem
{
    private static readonly ILogger Log = AppLog.For("LocalFilePane");

    /// <summary>
    /// 列举选项。
    /// <para>
    /// <c>IgnoreInaccessible</c>:用户主目录里散落着 Templates、"我的文档"这类
    /// Hidden+System+ReparsePoint 的兼容性联接点,它们带拒绝 ACL。无参的
    /// <c>EnumerateFileSystemInfos()</c> 用的是 <c>EnumerationOptions.Compatible</c>
    /// (IgnoreInaccessible = false),碰到任何一个进不去的子项就让整张列表抛
    /// <see cref="UnauthorizedAccessException" /> —— 一个打不开的子项不该连累整个目录。
    /// </para>
    /// <para>
    /// <c>AttributesToSkip = 0</c>:必须显式写,否则默认会跳过 Hidden|System,
    /// 悄悄改掉"隐藏文件照常显示"的既有行为(无参重载是不跳过的)。
    /// </para>
    /// </summary>
    private static readonly EnumerationOptions ListingOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        MatchType = MatchType.Win32,
    };

    public Task<IReadOnlyList<LocalFileSystemEntry>> EnumerateAsync(
        string path,
        CancellationToken cancellationToken
    ) =>
        Task.Run<IReadOnlyList<LocalFileSystemEntry>>(
            () =>
            {
                var entries = new List<LocalFileSystemEntry>();
                foreach (
                    FileSystemInfo info in new DirectoryInfo(path).EnumerateFileSystemInfos(
                        "*",
                        ListingOptions
                    )
                )
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        FileAttributes attributes = info.Attributes;
                        bool reparse = attributes.HasFlag(FileAttributes.ReparsePoint);
                        bool directory = attributes.HasFlag(FileAttributes.Directory);
                        bool hiddenOrSystem = attributes.HasFlag(FileAttributes.Hidden)
                            || attributes.HasFlag(FileAttributes.System)
                            || info.Name.StartsWith('.');
                        long size = directory || reparse ? 0 : ((FileInfo)info).Length;
                        entries.Add(
                            new(
                                info.Name,
                                info.FullName,
                                directory,
                                size,
                                info.LastWriteTime,
                                reparse,
                                hiddenOrSystem
                            )
                        );
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        // 条目在列举过程中被删除,或读属性被拒:跳过这一条,不要连累整张列表。
                    }
                }

                // IgnoreInaccessible 也会把"没权限进入这个目录本身"变成"空目录",那是对用户撒谎。
                // 只在空结果时再用严格模式探一次,把拒绝访问如实抛出来(真的空目录则安然通过)。
                if (entries.Count == 0)
                {
                    using IEnumerator<FileSystemInfo> probe = new DirectoryInfo(path)
                        .EnumerateFileSystemInfos()
                        .GetEnumerator();
                    probe.MoveNext();
                }
                return entries;
            },
            cancellationToken
        );

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Delete(path);
            },
            cancellationToken
        );

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Delete(path);
            },
            cancellationToken
        );

    public Task MoveAsync(string sourcePath, string destPath, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(sourcePath))
                {
                    Directory.Move(sourcePath, destPath);
                }
                else
                {
                    File.Move(sourcePath, destPath);
                }
            },
            cancellationToken
        );

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(path);
            },
            cancellationToken
        );

    public Task<long> GetFileSizeAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return File.Exists(path) ? new FileInfo(path).Length : -1;
            },
            cancellationToken
        );

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) =>
        Task.Run<Stream>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            },
            cancellationToken
        );

    public Task<Stream> OpenWriteAsync(string path, FileMode mode, CancellationToken cancellationToken) =>
        Task.Run<Stream>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new FileStream(path, mode, FileAccess.Write, FileShare.None);
            },
            cancellationToken
        );

    /// <inheritdoc />
    public IDisposable? Watch(string directory, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                // 只看直接子项:递归监视一个大目录树代价高,而面板只显示一层。
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.DirectoryName
                               | NotifyFilters.Size
                               | NotifyFilters.LastWrite
            };
            watcher.Created += (_, _) => onChanged();
            watcher.Deleted += (_, _) => onChanged();
            watcher.Renamed += (_, _) => onChanged();
            watcher.Changed += (_, _) => onChanged();
            // 缓冲区溢出(短时间大量变化)时 FileSystemWatcher 会丢事件并抛 Error。
            // 丢了就整体刷一次 —— 这正好是我们唯一要做的事。
            watcher.Error += (_, _) => onChanged();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            // 网络盘、已消失的目录、句柄耗尽:退化为"不自动刷新",不是错误,不弹任何东西。
            Log.LogWarning("无法监视 {Directory}:{Error}", directory, ex.Message);
            return null;
        }
    }
}

internal sealed class PhysicalLocalRootProvider : ILocalRootProvider
{
    private static readonly HashSet<string> LinuxPseudoFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "autofs", "binfmt_misc", "bpf", "cgroup", "cgroup2", "configfs", "debugfs",
        "devpts", "devtmpfs", "efivarfs", "fuse.gvfsd-fuse", "fuse.portal", "fusectl",
        "hugetlbfs", "mqueue", "nsfs", "overlay", "proc", "pstore", "ramfs",
        "rpc_pipefs", "securityfs", "squashfs", "sysfs", "tmpfs", "tracefs",
    };

    private static readonly string[] LinuxExcludedPrefixes =
    [
        "/boot", "/dev", "/etc", "/home", "/lib", "/lib64", "/opt",
        "/proc", "/root", "/sbin", "/snap", "/sys", "/tmp", "/usr", "/var",
    ];

    public Task<IReadOnlyList<LocalRootEntry>> EnumerateAsync(CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<LocalRootEntry>>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string home = Canonicalize(UserPathResolver.Home);
                var candidates = new List<(string DisplayName, string FullPath, LocalRootKind Kind, string Tooltip)>
                {
                    ("~", home, LocalRootKind.Home, home),
                };

                TryAddSpecialFolder(candidates, Strings.Get("Local_RootDesktop"),
                    UserPathResolver.Desktop, LocalRootKind.Desktop, home);
                TryAddSpecialFolder(candidates, Strings.Get("Local_RootDownloads"),
                    UserPathResolver.Downloads, LocalRootKind.Downloads, home);
                TryAddSpecialFolder(candidates, Strings.Get("Local_RootDocuments"),
                    UserPathResolver.Documents, LocalRootKind.Documents, home);

                if (OperatingSystem.IsWindows())
                {
                    foreach (DriveInfo drive in DriveInfo.GetDrives())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string path;
                        try
                        {
                            path = Canonicalize(drive.Name);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
                        {
                            continue;
                        }
                        string display = FormatDriveLabel(drive, path);
                        candidates.Add((display, path, LocalRootKind.Drive, display));
                    }
                }
                else if (OperatingSystem.IsMacOS())
                {
                    candidates.Add(("/", "/", LocalRootKind.Drive, "/"));
                    foreach ((string display, string fullPath) in EnumerateMacVolumes("/Volumes", cancellationToken))
                    {
                        candidates.Add((display, fullPath, LocalRootKind.Drive, fullPath));
                    }
                }
                else
                {
                    candidates.Add(("/", "/", LocalRootKind.Drive, "/"));
                    foreach ((string display, string fullPath) in EnumerateLinuxVolumes(cancellationToken))
                    {
                        candidates.Add((display, fullPath, LocalRootKind.Drive, fullPath));
                    }
                }

                return [.. candidates
                    .DistinctBy(candidate => candidate.FullPath, PathComparer)
                    .Select(candidate =>
                    {
                        bool accessible = IsAccessible(candidate.FullPath);
                        return new LocalRootEntry(
                            candidate.DisplayName,
                            candidate.FullPath,
                            accessible,
                            candidate.Tooltip,
                            candidate.Kind
                        );
                    })];
            },
            cancellationToken
        );

    /// <summary>
    /// macOS Finder「位置」风格:枚举 <c>/Volumes</c> 下的外接磁盘、DMG 与网络共享卷,
    /// 跳过隐藏项(<c>.timemachine</c> 等)以及指回系统根 <c>/</c> 的主卷符号链接,显示纯卷名、悬停给完整路径。
    /// </summary>
    internal static IReadOnlyList<(string DisplayName, string FullPath)> EnumerateMacVolumes(
        string volumesRoot,
        CancellationToken cancellationToken = default)
    {
        var results = new List<(string DisplayName, string FullPath)>();
        if (!Directory.Exists(volumesRoot))
        {
            return results;
        }
        try
        {
            foreach (string entry in Directory.EnumerateDirectories(volumesRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
                {
                    continue;
                }
                try
                {
                    var info = new DirectoryInfo(entry);
                    if (info.LinkTarget is not null)
                    {
                        FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                        string? resolved = target?.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (string.IsNullOrEmpty(resolved))
                        {
                            // /Volumes/Macintosh HD -> / : 根目录已在上方单独列出,不重复。
                            continue;
                        }
                    }
                    string canonical = Canonicalize(entry);
                    if (IsAccessible(canonical))
                    {
                        results.Add((name, canonical));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // 正在卸载或无权探测的卷直接跳过。
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return results;
        }
        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return results;
    }

    /// <summary>
    /// Linux Nautilus / Dolphin 风格:先收录当前用户在 <c>/run/media/$USER</c> 与 <c>/media/$USER</c> 下挂载的移动介质(显示卷名),
    /// 再收录 <see cref="DriveInfo.GetDrives" /> 中过滤掉伪文件系统与系统树后的数据挂载点(如 <c>/mnt/c</c>、<c>/mnt/nas</c>、<c>/data</c>)。
    /// </summary>
    private static List<(string DisplayName, string FullPath)> EnumerateLinuxVolumes(CancellationToken cancellationToken)
    {
        var results = new List<(string DisplayName, string FullPath)>();
        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user))
        {
            CollectUserMediaDirectories(results, Path.Combine("/run/media", user), cancellationToken);
            CollectUserMediaDirectories(results, Path.Combine("/media", user), cancellationToken);
        }

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string mountPoint;
                string? format = null;
                try
                {
                    mountPoint = Canonicalize(drive.Name);
                    format = drive.DriveFormat;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
                {
                    continue;
                }
                if (IsRelevantLinuxMount(mountPoint, format) && IsAccessible(mountPoint))
                {
                    results.Add((FormatLinuxMountLabel(mountPoint, user), mountPoint));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // /proc/mounts 不可读的受限沙盒中退回仅有 "/" 与已扫到的用户介质。
        }
        return results;
    }

    private static void CollectUserMediaDirectories(
        List<(string DisplayName, string FullPath)> results,
        string userMediaRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(userMediaRoot))
        {
            return;
        }
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(userMediaRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
                {
                    continue;
                }
                string canonical = Canonicalize(dir);
                if (IsAccessible(canonical))
                {
                    results.Add((name, canonical));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略无权访问的挂载父目录。
        }
    }

    /// <summary>判定一条 Linux 挂载记录是否属于用户有意义切换的数据卷或外接盘。</summary>
    internal static bool IsRelevantLinuxMount(string mountPoint, string? driveFormat)
    {
        if (string.IsNullOrWhiteSpace(mountPoint))
        {
            return false;
        }
        string normalized = mountPoint.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0 || !normalized.StartsWith('/'))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(driveFormat) && LinuxPseudoFileSystems.Contains(driveFormat.Trim()))
        {
            return false;
        }
        if (normalized.StartsWith("/run/media/", StringComparison.Ordinal))
        {
            // /run/media/<user>/<vol> 至少四段才是一块挂载卷(排除 /run/media 与 /run/media/<user> 空目录)。
            return normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 4;
        }
        if (normalized.StartsWith("/media/", StringComparison.Ordinal))
        {
            return normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
        }
        if (normalized == "/run" || normalized.StartsWith("/run/", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (string prefix in LinuxExcludedPrefixes)
        {
            if (string.Equals(normalized, prefix, StringComparison.Ordinal)
                || normalized.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                return false;
            }
        }
        return normalized != "/mnt";
    }

    /// <summary>Linux 挂载点的展示名:<c>/media/$USER/卷名</c> 与 <c>/run/media/$USER/卷名</c> 显示卷名,其余显示挂载路径。</summary>
    internal static string FormatLinuxMountLabel(string mountPoint, string? userName)
    {
        string normalized = mountPoint.Replace('\\', '/').TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(userName))
        {
            foreach (string root in (string[])[$"/run/media/{userName}/", $"/media/{userName}/"])
            {
                if (normalized.StartsWith(root, StringComparison.Ordinal))
                {
                    string rest = normalized[root.Length..];
                    if (rest.Length > 0 && !rest.Contains('/'))
                    {
                        return rest;
                    }
                }
            }
        }
        return normalized.Length == 0 ? "/" : normalized;
    }

    private static void TryAddSpecialFolder(
        List<(string DisplayName, string FullPath, LocalRootKind Kind, string Tooltip)> candidates,
        string displayName,
        string? rawPath,
        LocalRootKind kind,
        string homeCanonical)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }
        try
        {
            string canonical = Canonicalize(rawPath);
            // XDG 规范里把某目录指回 $HOME 表示禁用该目录;也不让它与顶部的 "~" 撞车。
            if (!PathComparer.Equals(canonical, homeCanonical) && IsAccessible(canonical))
            {
                candidates.Add((displayName, canonical, kind, canonical));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 系统未配置该已知文件夹或路径非法时跳过,不在侧栏留下死入口。
        }
    }

    private static string FormatDriveLabel(DriveInfo drive, string canonicalPath)
    {
        try
        {
            if (drive.IsReady && drive.VolumeLabel is { Length: > 0 } rawLabel)
            {
                string trimmed = rawLabel.Trim();
                if (trimmed.Length > 0)
                {
                    return $"{canonicalPath} ({trimmed})";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException or SecurityException)
        {
            // 光驱未就绪或网络盘卷标读取受限时退回裸盘符。
        }
        return canonicalPath;
    }

    private static string Canonicalize(string path) => Path.GetFullPath(path);

    private static bool IsAccessible(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
