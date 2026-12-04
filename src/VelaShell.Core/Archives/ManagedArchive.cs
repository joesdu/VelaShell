using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VelaShell.Core.Archives;

/// <summary>
/// 用 .NET 自带的 <c>System.IO.Compression</c> / <c>System.Formats.Tar</c> 在进程内建 / 解 zip、tar、tar.gz,三个平台同一份实现
/// (不依赖本机装没装 <c>zip</c> / <c>unzip</c>,见 <see cref="LocalArchive" />)。
/// </summary>
/// <remarks>
/// <para>
/// <b>建包</b>写到调用方给的临时文件,调用方成功后再改名。zip 的条目名按 UTF-8 写并打 UTF-8 标记(.NET 对非 ASCII 名字的默认做法);
/// tar 用 PAX 格式,名字同样是 UTF-8。链接不跟进去(与远端的 <c>zip -y</c> / <c>tar</c> 一致,一个指向根目录的链接不会把整块盘打进包里):
/// tar 里存成链接条目(<see cref="TarWriter" /> 自己处理);zip 在 Linux / macOS 上照 Info-ZIP 的做法存成链接条目
/// (外部属性高 16 位是 <c>S_IFLNK</c>、内容是链接目标),Windows 上文件链接存目标内容、文件夹链接与目录联接存成空文件夹。
/// Linux / macOS 上 zip 条目的外部属性记下权限(<c>unzip</c> 认这个),可执行位不丢。
/// </para>
/// <para>
/// <b>解包</b>同名覆盖(只读文件先去掉只读属性;同名的是链接就先删掉链接,不顺着它写)。每个条目落地前过 <see cref="LocalArchive.SafeEntryPath" />,
/// 落点所在的目录链上有链接或联接时不写 —— 包里先放一个指向别处的链接 <c>dir</c>、再放 <c>dir/x</c>,第二个条目就会经由链接写出目标目录。
/// Linux / macOS 上恢复权限(只取 rwx 九位,不恢复 setuid / setgid / sticky;文件夹的权限最后才设,免得先设成只读后写不进子项)、
/// 建符号链接;Windows 上不建符号链接(要开发者模式或管理员),记进「跳过」。硬链接照它指向的、已经解出来的文件复制一份内容。
/// 有加密条目的 zip 一个文件都不写,抛 <see cref="ArchivePasswordRequiredException" />(这里不问密码)。
/// </para>
/// <para>
/// <b>开销</b>:内容一律流式处理,内存与包的大小无关。逐个文件的读写流不带 <see cref="FileStream" /> 自己的缓冲区
/// (每个文件新分配一块 80 KB:实测解 2 万个小文件因此多分配 1.7 GB),写出时用 <see cref="ArrayPool{T}" /> 租的缓冲区读满一块再写
/// (解压流一次只交出几 KB,直接写会把一个大文件拆成几万次小写入);
/// 修改时间与权限经已打开的句柄设,不为此再开一次文件;目录链检查记住已确认是真文件夹的路径,同一个文件夹只查一次。
/// </para>
/// </remarks>
internal static class ManagedArchive
{
    /// <summary>整包读写(压缩包本身)的缓冲区;逐个条目的文件流不带缓冲区,见 <see cref="UnbufferedRead" />。</summary>
    private const int BufferSize = 81920;

    /// <summary>Unix 文件类型位(<c>st_mode</c> 的高四位)。</summary>
    private const int TypeMask = 0xF000;

    private const int TypeDirectory = 0x4000;
    private const int TypeRegular = 0x8000;
    private const int TypeSymlink = 0xA000;

    /// <summary>只恢复 rwx 九位。</summary>
    private const int PermissionMask = 0x1FF;

    /// <summary>zip 能记的修改时间范围(DOS 时间)。</summary>
    private static readonly DateTime ZipMinTime = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);

    private static readonly DateTime ZipMaxTime = new(2107, 12, 31, 23, 59, 58, DateTimeKind.Local);

    /// <summary>把 <paramref name="items" />(同一目录下的条目,文件与文件夹可混)压进 <paramref name="tempPath" />。</summary>
    /// <param name="format">zip / tar / tar.gz。</param>
    /// <param name="tempPath">输出(临时文件)。</param>
    /// <param name="items">要压缩的条目。</param>
    /// <param name="encryption">zip 的加密设置;null 不加密。tar 没有加密,给了也不看(调用方先挡掉)。</param>
    /// <param name="ct">取消。</param>
    public static async Task CompressAsync(LocalArchiveFormat format, string tempPath, IReadOnlyList<string> items, ArchiveEncryption? encryption, CancellationToken ct)
    {
        await using var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BufferSize, useAsync: true);
        switch (format)
        {
            case LocalArchiveFormat.Zip when encryption is not null:
                var writer = new EncryptedZipWriter(file, encryption, unixHost: !OperatingSystem.IsWindows());
                var encryptedSink = new EncryptedZipSink(writer);
                foreach (string item in items)
                {
                    await AddToZipAsync(encryptedSink, item, Path.GetFileName(Path.TrimEndingDirectorySeparator(item)), ct);
                }
                await writer.FinishAsync(ct);
                break;
            case LocalArchiveFormat.Zip:
                await using (ZipArchive zip = await ZipArchive.CreateAsync(file, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct))
                {
                    var sink = new ZipArchiveSink(zip);
                    foreach (string item in items)
                    {
                        await AddToZipAsync(sink, item, Path.GetFileName(Path.TrimEndingDirectorySeparator(item)), ct);
                    }
                }
                break;
            case LocalArchiveFormat.Tar:
            case LocalArchiveFormat.TarGz:
            case LocalArchiveFormat.TarZst:
                Stream target = format switch
                {
                    LocalArchiveFormat.TarGz => new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true),
                    // zstd 命令行的默认:级别 3、帧尾带校验和(解压时核对,坏包能查出来)。
                    LocalArchiveFormat.TarZst => new ZstandardStream(
                        file,
                        new ZstandardCompressionOptions { Quality = ZstandardCompressionOptions.DefaultQuality, AppendChecksum = true },
                        leaveOpen: true),
                    _ => file,
                };
                try
                {
                    await using var tar = new TarWriter(target, TarEntryFormat.Pax, leaveOpen: true);
                    foreach (string item in items)
                    {
                        await AddToTarAsync(tar, item, Path.GetFileName(Path.TrimEndingDirectorySeparator(item)), ct);
                    }
                }
                finally
                {
                    if (!ReferenceEquals(target, file))
                    {
                        await target.DisposeAsync();
                    }
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Only zip, tar, tar.gz and tar.zst are built in-process.");
        }
    }

    /// <summary>把 <paramref name="archivePath" /> 解到 <paramref name="destination" />;返回跳过的条目名。</summary>
    /// <param name="format">zip / tar / tar.gz。</param>
    /// <param name="archivePath">压缩包。</param>
    /// <param name="destination">目标目录。</param>
    /// <param name="zipNameFallback">没打 UTF-8 标记、又不是合法 UTF-8 的 zip 条目名按什么编码读(系统 OEM 代码页)。</param>
    /// <param name="isWindows">按 Windows 的文件名规则检查条目名。</param>
    /// <param name="password">加密 zip 的密码;null 时遇到加密条目抛 <see cref="ArchivePasswordRequiredException" />。</param>
    /// <param name="ct">取消。</param>
    public static async Task<IReadOnlyList<string>> ExtractAsync(
        LocalArchiveFormat format,
        string archivePath,
        string destination,
        Encoding zipNameFallback,
        bool isWindows,
        string? password,
        CancellationToken ct)
    {
        var context = new ExtractContext(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)), isWindows);
        switch (format)
        {
            case LocalArchiveFormat.Zip:
                await ExtractZipAsync(archivePath, zipNameFallback, password, context, ct);
                break;
            case LocalArchiveFormat.Tar:
            case LocalArchiveFormat.TarGz:
            case LocalArchiveFormat.TarZst:
                await ExtractTarAsync(archivePath, format, context, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Only zip, tar, tar.gz and tar.zst are extracted in-process.");
        }
        context.ApplyDirectoryModes();
        return context.Skipped;
    }

    // ── 建包 ─────────────────────────────────────────────

    /// <summary>zip 的写入端:普通 zip 走 <see cref="ZipArchive" />,加密 zip 走 <see cref="EncryptedZipWriter" />;遍历与链接的处理两边共用。</summary>
    private interface IZipSink
    {
        Task AddDirectoryAsync(string name, DateTime modified, int? unixMode, CancellationToken ct);

        /// <summary>Info-ZIP(<c>zip -y</c>)的写法:类型位是 <c>S_IFLNK</c>,内容是链接目标。<c>unzip</c> 与下面的解包都认它。</summary>
        Task AddSymlinkAsync(string name, string linkTarget, CancellationToken ct);

        Task AddFileAsync(string name, string path, FileInfo info, int? unixMode, CancellationToken ct);
    }

    private static async Task AddToZipAsync(IZipSink sink, string path, string entryName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        bool isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
        bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;

        if (isLink && !OperatingSystem.IsWindows() && info.LinkTarget is { } linkTarget)
        {
            await sink.AddSymlinkAsync(entryName, linkTarget, ct);
            return;
        }

        int? unixMode = OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path);
        if (isDirectory)
        {
            await sink.AddDirectoryAsync(entryName, info.LastWriteTime, unixMode, ct);
            if (isLink)
            {
                // Windows 的文件夹链接与目录联接:不跟进去,存成空文件夹。
                return;
            }
            foreach (FileSystemInfo child in Children(path))
            {
                await AddToZipAsync(sink, child.FullName, entryName + "/" + child.Name, ct);
            }
            return;
        }

        await sink.AddFileAsync(entryName, path, info, unixMode, ct);
    }

    private static DateTime ClampZipTime(DateTime modified) =>
        modified < ZipMinTime ? ZipMinTime : modified > ZipMaxTime ? ZipMaxTime : modified;

    private sealed class ZipArchiveSink(ZipArchive zip) : IZipSink
    {
        public Task AddDirectoryAsync(string name, DateTime modified, int? unixMode, CancellationToken ct)
        {
            ZipArchiveEntry directory = zip.CreateEntry(name + "/");
            directory.LastWriteTime = ClampZipTime(modified);
            if (unixMode is { } mode)
            {
                directory.ExternalAttributes = UnixAttributes(TypeDirectory, mode);
            }
            return Task.CompletedTask;
        }

        public async Task AddSymlinkAsync(string name, string linkTarget, CancellationToken ct)
        {
            ZipArchiveEntry link = zip.CreateEntry(name, CompressionLevel.NoCompression);
            link.ExternalAttributes = UnixAttributes(TypeSymlink, PermissionMask);
            await using Stream content = await link.OpenAsync(ct);
            await content.WriteAsync(Encoding.UTF8.GetBytes(linkTarget), ct);
        }

        public async Task AddFileAsync(string name, string path, FileInfo info, int? unixMode, CancellationToken ct)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = ClampZipTime(info.LastWriteTime);
            if (unixMode is { } mode)
            {
                entry.ExternalAttributes = UnixAttributes(TypeRegular, mode);
            }
            await using var source = new FileStream(path, UnbufferedRead);
            await using Stream content = await entry.OpenAsync(ct);
            await source.CopyToAsync(content, ct);
        }
    }

    private sealed class EncryptedZipSink(EncryptedZipWriter writer) : IZipSink
    {
        /// <summary>MS-DOS 的「目录」属性:Windows 上建的包没有 Unix 类型位,有的工具靠它认文件夹。</summary>
        private const uint DosDirectory = 0x10;

        public Task AddDirectoryAsync(string name, DateTime modified, int? unixMode, CancellationToken ct) =>
            writer.AddDirectoryAsync(name, modified, unixMode is { } mode ? (uint)UnixAttributes(TypeDirectory, mode) : DosDirectory, ct);

        public async Task AddSymlinkAsync(string name, string linkTarget, CancellationToken ct)
        {
            byte[] target = Encoding.UTF8.GetBytes(linkTarget);
            using var content = new MemoryStream(target, writable: false);
            await writer.AddFileAsync(name, content, target.Length, DateTime.Now, (uint)UnixAttributes(TypeSymlink, PermissionMask), ct);
        }

        public async Task AddFileAsync(string name, string path, FileInfo info, int? unixMode, CancellationToken ct)
        {
            await using var source = new FileStream(path, UnbufferedRead);
            uint attributes = unixMode is { } mode ? (uint)UnixAttributes(TypeRegular, mode) : 0;
            await writer.AddFileAsync(name, source, info.Length, info.LastWriteTime, attributes, ct);
        }
    }

    private static async Task AddToTarAsync(TarWriter tar, string path, string entryName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        bool isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
        bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
        // 权限、属主、链接都由 TarWriter 按文件本身写(链接写成链接条目,不跟进去);普通文件夹写一个目录条目再逐个写子项。
        await tar.WriteEntryAsync(path, isDirectory && !isLink ? entryName + "/" : entryName, ct);
        if (isDirectory && !isLink)
        {
            foreach (FileSystemInfo child in Children(path))
            {
                await AddToTarAsync(tar, child.FullName, entryName + "/" + child.Name, ct);
            }
        }
    }

    /// <summary>逐个读要压进包的文件:顺序读、不带缓冲区(<c>CopyToAsync</c> 自己按块读),别人正在写也读得了。</summary>
    private static readonly FileStreamOptions UnbufferedRead = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        BufferSize = 0,
    };

    /// <summary>逐个写解出来的文件:不带缓冲区,数据写完即落到文件,随后经句柄设的修改时间不会再被冲掉。</summary>
    private static readonly FileStreamOptions UnbufferedWrite = new()
    {
        Mode = FileMode.Create,
        Access = FileAccess.Write,
        Share = FileShare.None,
        Options = FileOptions.Asynchronous,
        BufferSize = 0,
    };

    /// <summary>按名字排好的子项:同一批文件每次压出来的条目顺序一致。</summary>
    private static IEnumerable<FileSystemInfo> Children(string directory) =>
        new DirectoryInfo(directory)
            .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false })
            .OrderBy(static child => child.Name, StringComparer.Ordinal);

    /// <summary>zip 外部属性:高 16 位是 Unix 的 <c>st_mode</c>(类型 + 权限)。</summary>
    private static int UnixAttributes(int type, int permissions) =>
        unchecked((int)((uint)(type | (permissions & 0xFFF)) << 16));

    // ── 解包 ─────────────────────────────────────────────

    /// <summary>zip 里的一个条目,来自 <see cref="ZipArchive" /> 或 <see cref="EncryptedZipReader" />,解包逻辑两边共用。</summary>
    private sealed record ZipItem(string FullName, uint ExternalAttributes, DateTime LastWriteTime, Func<CancellationToken, Task<Stream>> OpenAsync);

    /// <summary>
    /// 解 zip。不加密的走 <see cref="ZipArchive" />;有加密条目时没给密码抛 <see cref="ArchivePasswordRequiredException" />(一个文件都不写),
    /// 给了密码先核对(<see cref="EncryptedZipReader.VerifyPasswordAsync" />)再改用 <see cref="EncryptedZipReader" /> 解整个包。
    /// </summary>
    private static async Task ExtractZipAsync(string archivePath, Encoding fallback, string? password, ExtractContext context, CancellationToken ct)
    {
        await using (ZipArchive zip = await OpenZipAsync(archivePath, fallback, ct))
        {
            if (!zip.Entries.Any(static e => e.IsEncrypted))
            {
                Directory.CreateDirectory(context.Root);
                await ExtractZipItemsAsync(
                    zip.Entries.Select(static e => new ZipItem(e.FullName, (uint)e.ExternalAttributes, e.LastWriteTime.LocalDateTime, token => e.OpenAsync(token))),
                    context,
                    ct);
                return;
            }
        }
        if (password is null)
        {
            throw new ArchivePasswordRequiredException();
        }
        await using EncryptedZipReader reader = await EncryptedZipReader.OpenAsync(archivePath, fallback, ct);
        byte[] key = await PasswordBytesAsync(reader, password, fallback, ct);
        Directory.CreateDirectory(context.Root);
        await ExtractZipItemsAsync(
            reader.Entries.Select(e => new ZipItem(e.FullName, e.ExternalAttributes, e.LastWriteTime, token => reader.OpenEntryAsync(e, key, token))),
            context,
            ct);
    }

    /// <summary>
    /// 密码转字节:先按 UTF-8(7-Zip、WinRAR、Linux 上的 Info-ZIP);对不上且密码有非 ASCII 字符时再按系统 OEM 代码页试一次
    /// (Windows 上一些老工具的传统加密按 OEM 代码页转)。都不对抛 <see cref="ArchiveWrongPasswordException" />。
    /// </summary>
    private static async Task<byte[]> PasswordBytesAsync(EncryptedZipReader reader, string password, Encoding fallback, CancellationToken ct)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(password);
        try
        {
            await reader.VerifyPasswordAsync(utf8, ct);
            return utf8;
        }
        catch (ArchiveWrongPasswordException) when (!Ascii.IsValid(password) && fallback.CodePage != Encoding.UTF8.CodePage)
        {
            byte[] legacy = fallback.GetBytes(password);
            await reader.VerifyPasswordAsync(legacy, ct);
            return legacy;
        }
    }

    private static async Task ExtractZipItemsAsync(IEnumerable<ZipItem> items, ExtractContext context, CancellationToken ct)
    {
        foreach (ZipItem entry in items)
        {
            ct.ThrowIfCancellationRequested();
            // Windows 上建的包高 16 位是 0;Linux / macOS 上建的包(Info-ZIP、.NET)记着类型与权限。
            int mode = (int)(entry.ExternalAttributes >> 16);
            if ((mode & TypeMask) == TypeSymlink)
            {
                if (await OpenOrSkipAsync(entry, context, ct) is not { } linkContent)
                {
                    continue;
                }
                string linkTarget;
                await using (linkContent)
                {
                    using var reader = new StreamReader(linkContent, Encoding.UTF8);
                    linkTarget = await reader.ReadToEndAsync(ct);
                }
                context.CreateSymlink(entry.FullName, linkTarget);
                continue;
            }
            bool isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || (mode & TypeMask) == TypeDirectory;
            if (context.Resolve(entry.FullName) is not { } target)
            {
                continue;
            }
            if (isDirectory)
            {
                context.CreateDirectory(target, mode & PermissionMask);
                continue;
            }
            if (await OpenOrSkipAsync(entry, context, ct) is not { } source)
            {
                continue;
            }
            await using (source)
            {
                await ExtractContext.WriteFileAsync(target, source, entry.LastWriteTime, mode & PermissionMask, ct);
            }
        }
    }

    /// <summary>打开条目内容;压缩方法或加密方式不认得(bzip2、LZMA、强加密…)时记进跳过。</summary>
    private static async Task<Stream?> OpenOrSkipAsync(ZipItem entry, ExtractContext context, CancellationToken ct)
    {
        try
        {
            return await entry.OpenAsync(ct);
        }
        catch (NotSupportedException)
        {
            context.Skipped.Add(entry.FullName);
            return null;
        }
    }

    /// <summary>
    /// 打开 zip 读条目。先按 Latin-1 读中央目录(一字节对一字符,原始字节不丢),据此挑没打 UTF-8 标记的名字该用的编码;
    /// 名字全是 ASCII(最常见)时任何编码读出来都一样,直接用这一份,不再读第二遍中央目录。
    /// </summary>
    private static async Task<ZipArchive> OpenZipAsync(string archivePath, Encoding fallback, CancellationToken ct)
    {
        ZipArchive probe = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Read, Encoding.Latin1, ct);
        Encoding names;
        try
        {
            if (probe.Entries.All(static e => Ascii.IsValid(e.FullName)))
            {
                return probe;
            }
            names = LocalArchive.ChooseZipNameEncoding(probe.Entries.Select(static e => e.FullName), fallback);
        }
        catch
        {
            await probe.DisposeAsync();
            throw;
        }
        await probe.DisposeAsync();
        return await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Read, names, ct);
    }

    private static async Task ExtractTarAsync(string archivePath, LocalArchiveFormat format, ExtractContext context, CancellationToken ct)
    {
        Directory.CreateDirectory(context.Root);
        await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using Stream source = format switch
        {
            LocalArchiveFormat.TarGz => new GZipStream(file, CompressionMode.Decompress),
            LocalArchiveFormat.TarZst => new ZstandardStream(file, CompressionMode.Decompress),
            _ => file,
        };
        await using var reader = new TarReader(source);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            int permissions = (int)entry.Mode & PermissionMask;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    if (context.Resolve(entry.Name) is { } directory)
                    {
                        context.CreateDirectory(directory, permissions);
                    }
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                    if (context.Resolve(entry.Name) is { } target)
                    {
                        await ExtractContext.WriteFileAsync(target, entry.DataStream ?? Stream.Null, entry.ModificationTime.LocalDateTime, permissions, ct);
                    }
                    break;
                case TarEntryType.SymbolicLink:
                    context.CreateSymlink(entry.Name, entry.LinkName);
                    break;
                case TarEntryType.HardLink:
                    context.CopyHardLink(entry.Name, entry.LinkName);
                    break;
                case TarEntryType.GlobalExtendedAttributes:
                case TarEntryType.ExtendedAttributes:
                case TarEntryType.LongLink:
                case TarEntryType.LongPath:
                    // 元数据条目:TarReader 已经把它们并进下一个条目,不会单独落地。
                    break;
                default:
                    // 设备文件、FIFO:不建,告诉用户。
                    context.Skipped.Add(entry.Name);
                    break;
            }
        }
    }

    /// <summary>一次解包的落点检查、跳过清单与待设的文件夹权限。</summary>
    private sealed class ExtractContext(string root, bool isWindows)
    {
        private readonly List<(string Path, int Permissions)> _directoryModes = [];

        /// <summary>
        /// 已确认是真文件夹(不是链接)的路径。解包过程中它们不会变成链接:<see cref="CreateSymlink" /> 不替换真文件夹,
        /// <see cref="ClearTarget" /> 只删链接。按字节比较:大小写不敏感的文件系统上只是多查几次,反过来在 Linux 上会放过 <c>A</c> 与 <c>a</c> 之别。
        /// </summary>
        private readonly HashSet<string> _realDirectories = [with(StringComparer.Ordinal)];

        public string Root { get; } = root;

        public List<string> Skipped { get; } = [];

        /// <summary>条目落点;名字不安全或落点的目录链上有链接时记进跳过,返回 null。</summary>
        public string? Resolve(string entryName)
        {
            string? target = LocalArchive.SafeEntryPath(Root, entryName, isWindows);
            if (target is null || ParentChainHasLink(target))
            {
                Skipped.Add(entryName);
                return null;
            }
            return target;
        }

        public void CreateDirectory(string path, int permissions)
        {
            Directory.CreateDirectory(path);
            if (permissions != 0 && !OperatingSystem.IsWindows())
            {
                _directoryModes.Add((path, permissions));
            }
        }

        /// <summary>文件夹的权限最后再设,深的先设:先设成只读,子项就写不进去了。</summary>
        public void ApplyDirectoryModes()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }
            foreach ((string path, int permissions) in _directoryModes.OrderByDescending(static d => d.Path.Length))
            {
                TrySetMode(path, permissions);
            }
        }

        public static async Task WriteFileAsync(string target, Stream source, DateTime modified, int permissions, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            ClearTarget(target);
            try
            {
                await using var sink = new FileStream(target, UnbufferedWrite);
                await CopyInBlocksAsync(source, sink, ct);
                // 没有缓冲区:数据已经全部写进文件,此后关闭句柄不会再改修改时间。经句柄设,不为此再开一次文件。
                SetTimeAndMode(sink.SafeFileHandle, modified, permissions);
            }
            catch
            {
                // 取消、密码不对、数据坏了:写了一半的文件不留(同名旧文件此时已被截断,留着只会是一个看似完整的坏文件)。
                TryDelete(target);
                throw;
            }
        }

        /// <summary>读满一块再写:解压流一次只交出几 KB,攒成整块写,不论文件大小都只用一块租来的缓冲区。</summary>
        private static async Task CopyInBlocksAsync(Stream source, FileStream sink, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)) > 0)
                {
                    await sink.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void SetTimeAndMode(SafeFileHandle handle, DateTime modified, int permissions)
        {
            try
            {
                File.SetLastWriteTime(handle, modified);
            }
            catch (ArgumentOutOfRangeException)
            {
                // 包里记的时间本机表示不了(早于 1601 年之类):保留写出时的时间。
            }
            if (permissions == 0 || OperatingSystem.IsWindows())
            {
                return;
            }
            try
            {
                File.SetUnixFileMode(handle, (UnixFileMode)permissions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 设不了权限(别人的文件、只读文件系统)不算解压失败。
            }
        }

        /// <summary>
        /// 建符号链接。Windows 上不建(要开发者模式或管理员),记进跳过。链接本身指向哪里都可以(GNU tar 也照建),
        /// 危险在于之后的条目经由它写出去 —— 那由 <see cref="Resolve" /> 的目录链检查拦住。
        /// </summary>
        public void CreateSymlink(string entryName, string linkTarget)
        {
            if (isWindows || string.IsNullOrEmpty(linkTarget))
            {
                Skipped.Add(entryName);
                return;
            }
            if (Resolve(entryName) is not { } path)
            {
                return;
            }
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                // 同名的是个真文件夹:不为一个链接删掉整个文件夹。
                Skipped.Add(entryName);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ClearTarget(path);
            File.CreateSymbolicLink(path, linkTarget);
        }

        /// <summary>硬链接:.NET 建不了硬链接,照它指向的、包里先解出来的那个文件复制一份内容(连同权限)。</summary>
        public void CopyHardLink(string entryName, string linkName)
        {
            string? source = LocalArchive.SafeEntryPath(Root, linkName, isWindows);
            if (source is null || !File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0
                || ParentChainHasLink(source) || Resolve(entryName) is not { } target)
            {
                if (!Skipped.Contains(entryName))
                {
                    Skipped.Add(entryName);
                }
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            ClearTarget(target);
            File.Copy(source, target);
        }

        /// <summary>从目标目录往下到落点(不含落点本身)之间,有没有已存在的链接或联接。</summary>
        private bool ParentChainHasLink(string target)
        {
            string[] segments = Path.GetRelativePath(Root, target).Split(Path.DirectorySeparatorChar);
            string current = Root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                current = Path.Combine(current, segments[i]);
                if (_realDirectories.Contains(current))
                {
                    continue;
                }
                if (AttributesOrNull(current) is not { } attributes)
                {
                    return false;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    _realDirectories.Add(current);
                }
            }
            return false;
        }

        /// <summary>
        /// 落点上已有的东西让位:链接删掉链接本身(不顺着它写到别处),只读文件去掉只读属性。真文件夹不动,交给写入时报真实的错。
        /// </summary>
        private static void ClearTarget(string path)
        {
            if (AttributesOrNull(path) is not { } attributes)
            {
                return;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0 && OperatingSystem.IsWindows())
                {
                    Directory.Delete(path);
                }
                else
                {
                    File.Delete(path);
                }
                return;
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return;
            }
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }

        /// <summary>
        /// 不跟随链接取属性(链接本身,哪怕它指向的东西不存在);不存在返回 null。不靠捕获 <see cref="FileNotFoundException" />:
        /// 解到新文件夹时每个文件都走到这里,2 万个文件就是 2 万次异常。<see cref="FileSystemInfo.Attributes" /> 对不存在的路径给 -1。
        /// </summary>
        private static FileAttributes? AttributesOrNull(string path)
        {
            FileAttributes attributes = new FileInfo(path).Attributes;
            return (int)attributes == -1 ? null : attributes;
        }

        private static void TrySetMode(string path, int permissions)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }
            try
            {
                File.SetUnixFileMode(path, (UnixFileMode)permissions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 设不了权限(别人的文件、只读文件系统)不算解压失败。
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>zip 里有加密条目:这里不问密码,一个文件都没写(.NET 11 的 <see cref="ZipArchiveEntry.IsEncrypted" /> 判断)。</summary>
internal sealed class ArchivePasswordRequiredException() : Exception("The archive has encrypted entries.");
