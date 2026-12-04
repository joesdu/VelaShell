using System.Security.Cryptography;

namespace VelaShell.Core.Archives;

/// <summary>
/// 解到已有内容的文件夹时:先解在目标里的临时文件夹,问完同名文件怎么办再合并过去。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不边解边问:WinRAR、系统 tar 这些外部工具没法逐个文件回来问;先落在临时文件夹里,
/// 各引擎走同一条路,弹窗还能同时给出两边的大小与时间。临时文件夹在目标里面(同一个卷),合并只是改名,不多占空间。
/// </para>
/// <para>
/// 两步走:先把所有冲突问完,再动目标。用户在任何一个冲突上点「取消」,目标文件夹一个文件都没变。
/// 文件夹与同名文件夹合并、不问(与资源管理器一致);一边是文件夹、一边不是(含指向文件夹的链接)的不替换 ——
/// 那要整棵删掉对面的东西,或者顺着链接写到目标外面 —— 原样留着,记进 <see cref="ArchiveMergeSummary.Mismatched" />。
/// </para>
/// </remarks>
internal static class LocalArchiveMerge
{
    /// <summary>临时文件夹名的前缀(后接随机串)。</summary>
    public const string StagingPrefix = ".vela-extract-";

    private static readonly EnumerationOptions Children = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>目标文件夹已有内容,要先解到临时文件夹再合并。</summary>
    public static bool NeedsStaging(string destination) =>
        Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination, "*", Children).Any();

    /// <summary>在目标里建一个临时文件夹(Windows 上设为隐藏)。</summary>
    public static string CreateStaging(string destination)
    {
        string staging = Path.Combine(destination, StagingPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
        DirectoryInfo created = Directory.CreateDirectory(staging);
        if (OperatingSystem.IsWindows())
        {
            created.Attributes |= FileAttributes.Hidden;
        }
        return staging;
    }

    /// <summary>删掉临时文件夹(尽力而为:删不掉的留给用户,不让收尾的失败盖过解压本身的结论)。</summary>
    public static void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 把 <paramref name="staging" /> 并进 <paramref name="destination" />:先问完全部冲突,再搬。用户取消时返回 null,目标不动。
    /// 临时文件夹由调用方删。
    /// </summary>
    /// <remarks>
    /// 扫描与搬动在线程池上做(大文件夹不卡界面);问用户的回调留在调用方的上下文里(界面线程上调进来,弹窗就在界面线程上弹),
    /// 所以这里的 await 不加 <c>ConfigureAwait(false)</c>。
    /// </remarks>
    public static async Task<ArchiveMergeSummary?> MergeAsync(
        string staging,
        string destination,
        ArchiveConflictSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var conflicts = new List<ArchiveConflict>();
        var mismatched = new List<string>();
        await Task.Run(() => Scan(staging, destination, "", conflicts, mismatched), cancellationToken);

        var replace = new HashSet<string>(StringComparer.Ordinal);
        int kept = 0;
        foreach (ArchiveConflict conflict in conflicts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool? decision = await session.ShouldReplaceAsync(
                conflict with { Existing = Facts(conflict.ExistingPath), Incoming = Facts(conflict.IncomingPath) },
                cancellationToken);
            if (decision is null)
            {
                return null;
            }
            if (decision.Value)
            {
                replace.Add(conflict.RelativePath);
            }
            else
            {
                kept++;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // 一旦开始搬就搬完:中途停下会留下一半在目标、一半在临时文件夹(随后被删)。
        await Task.Run(() => Apply(staging, destination, "", replace), CancellationToken.None);
        return new(replace.Count, kept, mismatched);
    }

    /// <summary>找出冲突:目标已有同名、且不是「文件夹对文件夹」的项。</summary>
    private static void Scan(string source, string target, string prefix, List<ArchiveConflict> conflicts, List<string> mismatched)
    {
        foreach (FileSystemInfo item in new DirectoryInfo(source).EnumerateFileSystemInfos("*", Children).OrderBy(static i => i.Name, StringComparer.Ordinal))
        {
            string relative = prefix + item.Name;
            string destination = Path.Combine(target, item.Name);
            switch (Classify(destination))
            {
                case Kind.Missing:
                    break;
                case Kind.Directory when IsRealDirectory(item):
                    Scan(item.FullName, destination, relative + "/", conflicts, mismatched);
                    break;
                case Kind.Directory:
                    mismatched.Add(relative);
                    break;
                default:
                    if (IsRealDirectory(item))
                    {
                        mismatched.Add(relative);
                    }
                    else
                    {
                        conflicts.Add(new(relative, destination, item.FullName));
                    }
                    break;
            }
        }
    }

    /// <summary>搬:目标没有的整项改名过去;文件夹对文件夹往里走;冲突只搬用户同意替换的。</summary>
    private static void Apply(string source, string target, string prefix, HashSet<string> replace)
    {
        foreach (FileSystemInfo item in new DirectoryInfo(source).EnumerateFileSystemInfos("*", Children).ToList())
        {
            string relative = prefix + item.Name;
            string destination = Path.Combine(target, item.Name);
            Kind existing = Classify(destination);
            bool incomingDirectory = IsRealDirectory(item);
            if (existing == Kind.Missing)
            {
                Move(item, destination, incomingDirectory);
            }
            else if (existing == Kind.Directory && incomingDirectory)
            {
                Apply(item.FullName, destination, relative + "/", replace);
            }
            else if (existing != Kind.Directory && !incomingDirectory && replace.Contains(relative))
            {
                Replace(item, destination);
            }
        }
    }

    /// <summary>
    /// 替换一个现有项。现有的是普通文件、包里的也是普通文件:一次覆盖式改名,中途失败现有文件还在。
    /// 现有的是链接(含指向文件夹的链接)或包里的是链接:先删现有的那一项本身(不顺着链接动目标),再搬。
    /// </summary>
    private static void Replace(FileSystemInfo item, string destination)
    {
        bool existingIsLink = new FileInfo(destination).LinkTarget is not null;
        if (!existingIsLink && item.LinkTarget is null)
        {
            File.Move(item.FullName, destination, overwrite: true);
            return;
        }
        File.Delete(destination);
        Move(item, destination, incomingDirectory: false);
    }

    private static void Move(FileSystemInfo item, string destination, bool incomingDirectory)
    {
        if (item.LinkTarget is { } linkTarget && !OperatingSystem.IsWindows())
        {
            // 链接搬的是链接本身:原样重建再删掉临时那一个,不交给 File.Move 去猜它指的是文件还是文件夹。
            File.CreateSymbolicLink(destination, linkTarget);
            File.Delete(item.FullName);
        }
        else if (incomingDirectory)
        {
            Directory.Move(item.FullName, destination);
        }
        else
        {
            File.Move(item.FullName, destination);
        }
    }

    private enum Kind
    {
        Missing,
        Directory,
        Other,
    }

    /// <summary>目标位置上是什么:真文件夹、别的(文件、链接 —— 悬空的链接也算),还是没有。</summary>
    private static Kind Classify(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            return Kind.Other;
        }
        if (Directory.Exists(path))
        {
            return Kind.Directory;
        }
        return info.Exists ? Kind.Other : Kind.Missing;
    }

    private static bool IsRealDirectory(FileSystemInfo item) =>
        item is DirectoryInfo && item.LinkTarget is null;

    private static ArchiveFileFacts? Facts(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.Length, info.LastWriteTime) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
