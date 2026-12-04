using System.Text;
using VelaShell.Core.Sftp;

namespace VelaShell.Core.Archives;

/// <summary>本机压缩包的格式(按文件名后缀认,不读文件头)。</summary>
public enum LocalArchiveFormat
{
    /// <summary><c>.zip</c>。</summary>
    Zip,

    /// <summary><c>.tar</c>:只归档、不压缩。</summary>
    Tar,

    /// <summary><c>.tar.gz</c> / <c>.tgz</c>。</summary>
    TarGz,

    /// <summary><c>.tar.bz2</c> / <c>.tbz2</c> / <c>.tbz</c>:只解压。</summary>
    TarBz2,

    /// <summary><c>.tar.xz</c> / <c>.txz</c>:只解压。</summary>
    TarXz,

    /// <summary><c>.tar.zst</c> / <c>.tzst</c>:三个平台都用 .NET 11 的 <c>ZstandardStream</c> 建与解。</summary>
    TarZst,

    /// <summary><c>.rar</c>:Windows 上装了 WinRAR 才能建;解压另可交给系统的 <c>tar.exe</c>。</summary>
    Rar,

    /// <summary><c>.7z</c>:只解压,只在 Windows 上(WinRAR 或系统的 <c>tar.exe</c>)。</summary>
    SevenZip,
}

/// <summary>谁来干这一次压缩 / 解压。</summary>
public enum LocalArchiveEngine
{
    /// <summary>.NET 自带的 <c>System.IO.Compression</c> / <c>System.Formats.Tar</c>,在进程内完成(三个平台的 zip / tar / tar.gz)。</summary>
    Managed,

    /// <summary>用户装的 WinRAR(<c>WinRAR.exe</c>,后台模式)。</summary>
    WinRar,

    /// <summary>Windows 自带的 <c>%SystemRoot%\System32\tar.exe</c>(bsdtar),只用来解压 .NET 不认的格式。</summary>
    WindowsTar,

    /// <summary>Linux / macOS 解 tar.bz2 / tar.xz(.NET 没有 bzip2 / xz 解压器):本机的 <c>/bin/sh</c> 跑与远端同一段 <c>tar</c> 脚本。</summary>
    PosixShell,
}

/// <summary>一次本机压缩 / 解压的结论。</summary>
public enum LocalArchiveStatus
{
    /// <summary>完成。</summary>
    Completed,

    /// <summary>用户取消:临时文件已删。</summary>
    Cancelled,

    /// <summary>本机缺 <c>tar</c> / <c>bzip2</c> / <c>xz</c>(只在 Linux / macOS 上解 tar.bz2 / tar.xz 时出现),见 <see cref="LocalArchiveOutcome.Missing" />。</summary>
    ToolMissing,

    /// <summary>这个格式在本机没有能用的工具(例如没装 WinRAR 时建 RAR)。</summary>
    Unsupported,

    /// <summary>压缩包有密码,而本机这条路解不了加密包(没装 WinRAR、交给系统 tar.exe 的 rar / 7z):提示用支持密码的工具打开。</summary>
    PasswordProtected,

    /// <summary>压缩包有密码,还没给:问用户要密码后带上密码再来一次。什么都没写。</summary>
    PasswordRequired,

    /// <summary>给的密码不对(传统加密时也可能是数据坏了):再问一次。</summary>
    WrongPassword,

    /// <summary>失败,原因见 <see cref="LocalArchiveOutcome.Detail" />。</summary>
    Failed,
}

/// <summary>本机压缩 / 解压的结论。</summary>
/// <param name="Status">结论。</param>
/// <param name="Detail">失败时的原因(工具的标准错误第一段、异常消息或退出码)。</param>
/// <param name="Missing">缺工具时缺的是什么、给出安装命令要的环境信息。</param>
/// <param name="Skipped">解压完成但没有写出来的条目(名字在本机不合法、试图写出目标目录、链接):界面要告诉用户。</param>
/// <param name="Merge">解到已有内容的文件夹时,同名文件替换 / 保留了几个(没有冲突处理时为 null)。</param>
public sealed record LocalArchiveOutcome(
    LocalArchiveStatus Status,
    string? Detail = null,
    RemoteToolMissing? Missing = null,
    IReadOnlyList<string>? Skipped = null,
    ArchiveMergeSummary? Merge = null);

/// <summary>本机建得了、解得了哪些格式的一份快照(右键菜单打开时查一次)。</summary>
/// <param name="CompressFormats">「压缩为」的子项。</param>
/// <param name="ExtractFormats">解得了的格式。</param>
public sealed record LocalArchiveCapabilities(IReadOnlyList<LocalArchiveFormat> CompressFormats, IReadOnlySet<LocalArchiveFormat> ExtractFormats)
{
    /// <summary>什么都做不了(没接服务时)。</summary>
    public static LocalArchiveCapabilities None { get; } = new([], new HashSet<LocalArchiveFormat>());

    /// <summary>这个文件名(按后缀)解得了吗。</summary>
    public bool CanExtract(string fileName) => LocalArchive.DetectFormat(fileName) is { } format && ExtractFormats.Contains(format);
}

/// <summary>
/// 本机有哪些压缩工具。每次用之前现查(<see cref="Detect" />):用户可能在 VelaShell 开着的时候装上或卸掉 WinRAR。
/// </summary>
/// <param name="IsWindows">是不是 Windows。</param>
/// <param name="WinRarPath">WinRAR.exe 的完整路径;没装为 null。</param>
/// <param name="WindowsTarPath">系统 tar.exe 的完整路径;没有为 null。</param>
/// <param name="PosixShellPath">Linux / macOS 上的 sh;没有为 null。</param>
public sealed record LocalArchiveEnvironment(bool IsWindows, string? WinRarPath, string? WindowsTarPath, string? PosixShellPath)
{
    /// <summary>查本机的工具。</summary>
    public static LocalArchiveEnvironment Detect()
    {
        if (OperatingSystem.IsWindows())
        {
            string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            return new(true, WinRarLocator.Find(), File.Exists(tar) ? tar : null, null);
        }
        return new(false, null, null, File.Exists("/bin/sh") ? "/bin/sh" : null);
    }
}

/// <summary>
/// 本机压缩 / 解压:格式、默认名、选哪个工具、给外部工具的参数、解压时条目名的安全检查。都是纯函数,执行见 <see cref="LocalArchiveService" />。
/// </summary>
/// <remarks>
/// <para>
/// <b>Windows 上 zip / tar / tar.gz 走 .NET 自带的压缩库,不走 <c>tar.exe</c>。</b>实测(bsdtar 3.8.9,系统代码页 936):
/// 只要有一个文件名在系统 ANSI 代码页之外(中文系统上的韩文、emoji;英文系统上的全部中文),<c>tar.exe</c> 压缩时直接访问冲突退出
/// (0xC0000005,文件在子文件夹里也一样),解压时把这些条目当「名字不可读」跳过;不带 <c>--options hdrcharset=UTF-8</c> 建的 zip
/// 还把名字按 GBK 写进去,拿到 Linux 上就是乱码。.NET 的实现按 UTF-8 写名字并打上 UTF-8 标记,在进程内跑,能取消。
/// </para>
/// <para>
/// <b>WinRAR 只用来建 RAR,以及解 .NET 不认的格式。</b>它建 zip 时,系统代码页里有的名字照旧按 GBK 写、不打 UTF-8 标记,
/// 上传到服务器后 <c>unzip</c> 出来是乱码 —— 所以 zip 不交给它。没装 WinRAR 时,tar.bz2 / tar.xz / rar / 7z 退给系统的 <c>tar.exe</c>
/// (libarchive 读得了),路径编不进系统代码页时直接说做不了,不让它崩。
/// </para>
/// <para>
/// <b>zip / tar / tar.gz 在三个平台上都走 .NET</b>:不依赖本机装没装 <c>zip</c> / <c>unzip</c>(很多 Linux 发行版与精简容器默认不带 <c>zip</c>),
/// 三个平台行为一致。.NET 没有 bzip2 / xz 解压器,Linux / macOS 上 tar.bz2 / tar.xz 的解压留给本机 <c>tar</c>
/// (与远端同一段脚本,<see cref="RemoteArchive.BuildExtractInvocation" />,缺工具时一样给出安装命令)。
/// 远端文件栏不受影响:那些文件在服务器上,仍在服务器上跑 <c>zip</c> / <c>tar</c>(<see cref="RemoteArchive" />)。
/// </para>
/// </remarks>
public static class LocalArchive
{
    /// <summary>后缀表:长后缀在前(<c>.tar.gz</c> 要先于 <c>.gz</c> 之类;这里不认单独的 <c>.gz</c>,它不是归档)。</summary>
    private static readonly (string Suffix, LocalArchiveFormat Format)[] Suffixes =
    [
        (".tar.gz", LocalArchiveFormat.TarGz),
        (".tar.bz2", LocalArchiveFormat.TarBz2),
        (".tar.xz", LocalArchiveFormat.TarXz),
        (".tar.zst", LocalArchiveFormat.TarZst),
        (".tgz", LocalArchiveFormat.TarGz),
        (".tbz2", LocalArchiveFormat.TarBz2),
        (".tbz", LocalArchiveFormat.TarBz2),
        (".txz", LocalArchiveFormat.TarXz),
        (".tzst", LocalArchiveFormat.TarZst),
        (".tar", LocalArchiveFormat.Tar),
        (".zip", LocalArchiveFormat.Zip),
        (".rar", LocalArchiveFormat.Rar),
        (".7z", LocalArchiveFormat.SevenZip),
    ];

    /// <summary>按文件名后缀认格式(大小写不敏感);认不出为 null。</summary>
    public static LocalArchiveFormat? DetectFormat(string fileName) => MatchSuffix(fileName, out _);

    /// <summary>格式的标准后缀(带点)。</summary>
    public static string Extension(LocalArchiveFormat format) => format switch
    {
        LocalArchiveFormat.Zip => ".zip",
        LocalArchiveFormat.Tar => ".tar",
        LocalArchiveFormat.TarGz => ".tar.gz",
        LocalArchiveFormat.TarBz2 => ".tar.bz2",
        LocalArchiveFormat.TarXz => ".tar.xz",
        LocalArchiveFormat.TarZst => ".tar.zst",
        LocalArchiveFormat.Rar => ".rar",
        LocalArchiveFormat.SevenZip => ".7z",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>去掉认得的压缩后缀(<c>site.tar.gz</c> → <c>site</c>);去掉后为空或认不出时原样返回。</summary>
    public static string StripArchiveExtension(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (MatchSuffix(fileName, out int suffixLength) is null)
        {
            return fileName;
        }
        string stem = fileName[..^suffixLength];
        return stem.Length == 0 ? fileName : stem;
    }

    /// <summary>
    /// 默认的压缩文件名:目录按全名、文件去掉最后一段扩展名,再接上格式后缀(与远端栏、资源管理器同一口径)。
    /// </summary>
    public static string DefaultArchiveName(string name, bool isDirectory, LocalArchiveFormat format)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        string stem = name;
        if (!isDirectory)
        {
            int dot = name.LastIndexOf('.');
            if (dot > 0)
            {
                stem = name[..dot];
            }
        }
        return stem + Extension(format);
    }

    /// <summary>
    /// 没带可识别的压缩后缀时补上所选格式的;带了另一种<b>本机建得了</b>的后缀时以用户写的为准。
    /// </summary>
    /// <param name="path">输出路径。</param>
    /// <param name="chosen">菜单里选的格式。</param>
    /// <param name="creatable">本机建得了的格式。</param>
    /// <param name="format">实际要用的格式。</param>
    public static string EnsureExtension(
        string path,
        LocalArchiveFormat chosen,
        IReadOnlyCollection<LocalArchiveFormat> creatable,
        out LocalArchiveFormat format)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (DetectFormat(path) is { } typed && creatable.Contains(typed))
        {
            format = typed;
            return path;
        }
        format = chosen;
        return path + Extension(chosen);
    }

    /// <summary>本机建得了哪些格式(菜单里「压缩为」的子项)。</summary>
    public static IReadOnlyList<LocalArchiveFormat> CompressFormats(LocalArchiveEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.IsWindows && environment.WinRarPath is not null
            ? [LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst, LocalArchiveFormat.Rar]
            : [LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst];
    }

    /// <summary>压缩交给谁;本机做不了为 null。</summary>
    public static LocalArchiveEngine? CompressEngine(LocalArchiveFormat format, LocalArchiveEnvironment environment)
    {
        if (!CompressFormats(environment).Contains(format))
        {
            return null;
        }
        return format == LocalArchiveFormat.Rar ? LocalArchiveEngine.WinRar : LocalArchiveEngine.Managed;
    }

    /// <summary>解压交给谁;本机做不了为 null。</summary>
    public static LocalArchiveEngine? ExtractEngine(LocalArchiveFormat format, LocalArchiveEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (format is LocalArchiveFormat.Zip or LocalArchiveFormat.Tar or LocalArchiveFormat.TarGz or LocalArchiveFormat.TarZst)
        {
            return LocalArchiveEngine.Managed;
        }
        if (!environment.IsWindows)
        {
            return environment.PosixShellPath is not null && format is LocalArchiveFormat.TarBz2 or LocalArchiveFormat.TarXz
                ? LocalArchiveEngine.PosixShell
                : null;
        }
        if (environment.WinRarPath is not null)
        {
            return LocalArchiveEngine.WinRar;
        }
        return environment.WindowsTarPath is not null ? LocalArchiveEngine.WindowsTar : null;
    }

    /// <summary>与远端脚本对应的格式;RAR / 7z 远端脚本不认,为 null。</summary>
    public static RemoteArchiveFormat? ToRemoteFormat(LocalArchiveFormat format) => format switch
    {
        LocalArchiveFormat.Zip => RemoteArchiveFormat.Zip,
        LocalArchiveFormat.Tar => RemoteArchiveFormat.Tar,
        LocalArchiveFormat.TarGz => RemoteArchiveFormat.TarGz,
        LocalArchiveFormat.TarBz2 => RemoteArchiveFormat.TarBz2,
        LocalArchiveFormat.TarXz => RemoteArchiveFormat.TarXz,
        LocalArchiveFormat.TarZst => RemoteArchiveFormat.TarZst,
        _ => null,
    };

    /// <summary>
    /// WinRAR 建 RAR 的参数。名字放在列表文件里(UTF-16,<c>-scul</c>),不上命令行:
    /// 不受 32767 字符的命令行上限所限,<c>@</c> 开头的文件名也不会被当成另一个列表文件。
    /// 工作目录要设成条目所在的目录,列表里写相对名;<c>-ep1</c> 让包里的路径从那里起算。
    /// </summary>
    /// <param name="archivePath">要写的压缩包(临时文件:<c>a</c> 对已存在的包是追加)。</param>
    /// <param name="listFile">列表文件。</param>
    /// <param name="password">密码;null 不加密。WinRAR 只能从命令行拿密码(后台模式不弹框),会在本机的进程列表里出现,仅限同一用户与管理员可见。</param>
    public static IReadOnlyList<string> WinRarCompressArguments(string archivePath, string listFile, string? password = null) =>
        // -ibck 后台跑(只在托盘里显示进度),-y 所有询问答是,-r 递归。
        // -hp 连文件名一起加密(RAR5 一律 AES-256);-p 只加密内容,不用。
        password is null
            ? ["a", "-r", "-ep1", "-ibck", "-y", "-scul", "--", archivePath, "@" + listFile]
            : ["a", "-r", "-ep1", "-ibck", "-y", "-scul", "-hp" + password, "--", archivePath, "@" + listFile];

    /// <summary>这个格式能不能加密:zip(.NET 实现)与 RAR(WinRAR);tar 格式本身没有加密。</summary>
    public static bool SupportsEncryption(LocalArchiveFormat format) => format is LocalArchiveFormat.Zip or LocalArchiveFormat.Rar;

    /// <summary>
    /// WinRAR 解压的参数:保留目录结构(<c>x</c>),同名覆盖(<c>-o+</c>,与远端的 <c>tar -x</c> / <c>unzip -o</c> 一致),
    /// 没给密码时不问(<c>-p-</c>:有密码就退出码 11,界面问到密码再来一次)。目标目录以分隔符结尾,WinRAR 才把它当目录。
    /// </summary>
    public static IReadOnlyList<string> WinRarExtractArguments(string archivePath, string destinationDirectory, string? password = null) =>
        ["x", "-ibck", "-y", "-o+", password is null ? "-p-" : "-p" + password, "--", archivePath, Path.TrimEndingDirectorySeparator(destinationDirectory) + Path.DirectorySeparatorChar];

    /// <summary>系统 tar.exe 解压的参数(只在没装 WinRAR 时解 tar.bz2 / tar.xz / rar / 7z)。</summary>
    public static IReadOnlyList<string> WindowsTarExtractArguments(string archivePath, string destinationDirectory) =>
        ["-x", "-f", archivePath, "-C", destinationDirectory];

    /// <summary>
    /// 这些路径能不能原样交给系统 tar.exe:它把命令行转成系统 ANSI 代码页,编不进去的字符变成 <c>?</c>,打开的就不是那个文件。
    /// </summary>
    /// <param name="ansi">系统 ANSI 代码页的编码;拿不到(非 Windows)为 null,此时按可以处理。</param>
    /// <param name="paths">要交给它的路径。</param>
    public static bool FitsAnsiCodePage(Encoding? ansi, params ReadOnlySpan<string> paths)
    {
        if (ansi is null || ansi.CodePage == Encoding.UTF8.CodePage)
        {
            return true;
        }
        // 复制一份再换回退策略:不依赖 CodePagesEncodingProvider 是否已注册。
        var strict = (Encoding)ansi.Clone();
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        foreach (string path in paths)
        {
            try
            {
                _ = strict.GetByteCount(path);
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 没打 UTF-8 标记的 zip 条目名按哪种编码读。这类名字可能是 Linux 上 Info-ZIP 写的 UTF-8(不打标记),
    /// 也可能是 Windows 老工具 / 资源管理器按 OEM 代码页写的(中文系统上就是 GBK)。
    /// 所有带非 ASCII 字节的名字都是合法 UTF-8 时按 UTF-8,否则按 <paramref name="fallback" />。
    /// </summary>
    /// <param name="latin1Names">用 Latin-1 打开得到的条目名(Latin-1 一个字节对应一个字符,等于拿到原始字节)。
    /// 打了 UTF-8 标记的条目 .NET 不管传什么编码都按 UTF-8 读,其中含 U+00FF 以上字符的一眼就能认出来,不参与判断。</param>
    /// <param name="fallback">不是 UTF-8 时用的编码(系统 OEM 代码页)。</param>
    public static Encoding ChooseZipNameEncoding(IEnumerable<string> latin1Names, Encoding fallback)
    {
        ArgumentNullException.ThrowIfNull(latin1Names);
        ArgumentNullException.ThrowIfNull(fallback);
        Encoding strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        foreach (string name in latin1Names)
        {
            if (name.All(static c => c < 0x80) || name.Any(static c => c > 0xFF))
            {
                continue;
            }
            try
            {
                _ = strictUtf8.GetCharCount(Encoding.Latin1.GetBytes(name));
            }
            catch (DecoderFallbackException)
            {
                return fallback;
            }
        }
        return Encoding.UTF8;
    }

    /// <summary>
    /// 压缩包里的一个条目名在本机落到哪里:按 <c>/</c> 与 <c>\</c> 分段,丢掉空段与 <c>.</c>;
    /// 出现 <c>..</c>、盘符或绝对路径、本机文件名里不允许的字符(Windows 上还有 <c>CON</c> 之类设备名与结尾的空格和点)时为 null ——
    /// 这样的条目不写,记进「跳过」告诉用户。<c>a:b</c> 在 Windows 上会写成备用数据流,也在此拦下。
    /// </summary>
    /// <param name="destinationRoot">目标目录(完整路径)。</param>
    /// <param name="entryName">条目名。</param>
    /// <param name="isWindows">按 Windows 的规则查(测试里可指定)。</param>
    public static string? SafeEntryPath(string destinationRoot, string entryName, bool isWindows)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationRoot);
        ArgumentNullException.ThrowIfNull(entryName);
        if (entryName.StartsWith('/') || entryName.StartsWith('\\'))
        {
            return null;
        }
        var segments = new List<string>();
        foreach (string segment in entryName.Split('/', '\\'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }
            if (segment == ".." || !IsSafeSegment(segment, isWindows))
            {
                return null;
            }
            segments.Add(segment);
        }
        if (segments.Count == 0)
        {
            return null;
        }
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        string full = Path.GetFullPath(Path.Combine([root, .. segments]));
        StringComparison comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root + Path.DirectorySeparatorChar, comparison) ? full : null;
    }

    private static bool IsSafeSegment(string segment, bool isWindows)
    {
        if (segment.Contains('\0'))
        {
            return false;
        }
        if (!isWindows)
        {
            return true;
        }
        if (segment.IndexOfAny(WindowsInvalidNameChars) >= 0 || segment.EndsWith(' ') || segment.EndsWith('.'))
        {
            return false;
        }
        string device = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return device is not ("CON" or "PRN" or "AUX" or "NUL")
               && !((device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal))
                    && device.Length == 4 && device[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }

    /// <summary>Windows 文件名里不允许的字符(与 <see cref="Path.GetInvalidFileNameChars" /> 在 Windows 上的结果相同;写死是为了在别的平台上也能按 Windows 的规则测)。</summary>
    private static readonly char[] WindowsInvalidNameChars =
    [
        '"', '<', '>', '|', ':', '*', '?', '\\', '/',
        .. Enumerable.Range(0, 32).Select(static i => (char)i),
    ];

    private static LocalArchiveFormat? MatchSuffix(string name, out int suffixLength)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach ((string suffix, LocalArchiveFormat format) in Suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                suffixLength = suffix.Length;
                return format;
            }
        }
        suffixLength = 0;
        return null;
    }
}
