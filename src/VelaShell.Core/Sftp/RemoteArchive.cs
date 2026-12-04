using System.Text;
using VelaShell.Core.Archives;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Sftp;

/// <summary>远端压缩包的格式(按文件名后缀认,不读文件头)。</summary>
public enum RemoteArchiveFormat
{
    /// <summary><c>.zip</c>:压缩用 <c>zip</c>,解压用 <c>unzip</c>。</summary>
    Zip,

    /// <summary><c>.tar</c>:只归档、不压缩。</summary>
    Tar,

    /// <summary><c>.tar.gz</c> / <c>.tgz</c>:<c>tar -z</c>,要 <c>gzip</c>。</summary>
    TarGz,

    /// <summary><c>.tar.bz2</c> / <c>.tbz2</c> / <c>.tbz</c>:只解压,要 <c>bzip2</c>。</summary>
    TarBz2,

    /// <summary><c>.tar.xz</c> / <c>.txz</c>:只解压,要 <c>xz</c>。</summary>
    TarXz,

    /// <summary><c>.tar.zst</c> / <c>.tzst</c>:要 <c>zstd</c>。</summary>
    TarZst,
}

/// <summary>在远端装软件要怎么提权(缺工具时由脚本探出来,决定安装命令的写法)。</summary>
public enum RemoteInstallPrivilege
{
    /// <summary>登录的就是 root:命令不加前缀。</summary>
    Root,

    /// <summary>不是 root、有 <c>sudo</c>:每一步加 <c>sudo</c>。</summary>
    Sudo,

    /// <summary>不是 root、也没有 <c>sudo</c>(精简容器常见):整串包进 <c>su -c '…'</c>。</summary>
    Su,
}

/// <summary>远端缺的工具,以及给出安装命令所需的环境信息。</summary>
/// <param name="Tool">缺的工具。</param>
/// <param name="PackageManager">远端找到的包管理器;一个都没有时为 null。</param>
/// <param name="Privilege">装软件要怎么提权。</param>
public sealed record RemoteToolMissing(string Tool, string? PackageManager, RemoteInstallPrivilege Privilege);

/// <summary>
/// 一次压缩 / 解压的脚本与位置参数,没有经过任何 shell 的引号:本机直接以
/// <c>sh -c 脚本 vela-archive 参数…</c> 起进程时用(见 <see cref="RemoteArchive.BuildExtractInvocation" />)。
/// </summary>
/// <param name="Script">脚本本体。</param>
/// <param name="Arguments">位置参数(<c>$1</c>、<c>$2</c>…)。</param>
public sealed record ArchiveShellInvocation(string Script, IReadOnlyList<string> Arguments);

/// <summary>
/// 远端压缩 / 解压:把一次操作拼成<b>一条</b> exec 命令(<c>zip</c> / <c>unzip</c> / <c>tar</c>),认出它的「缺工具」标记。
/// 与连接无关的纯函数,单独拎出来才测得到引号与转义;执行见 <see cref="RemoteArchiveService" />。
/// </summary>
/// <remarks>
/// <para>
/// <b>不留注入口。</b>与 <see cref="RemoteSearch" /> 同一套做法:脚本本体是写死的常量,用户给的路径一个字节都不进脚本,
/// 全部作为 <c>sh -c '脚本' 名字 参数…</c> 的位置参数传进去,脚本里只以 <c>"$1"</c> / <c>"$@"</c> 引用;
/// 命令行上的每个参数按登录 shell 的单引号规则转义(<see cref="RemoteSearch.QuoteFor" />)。
/// </para>
/// <para>
/// <b>以 <c>-</c> 开头的名字</b>前面补 <c>./</c>,不靠 <c>--</c>:Info-ZIP 的 <c>zip</c> 与 BusyBox 的 <c>tar</c> 对 <c>--</c> 的支持不一。
/// 其余路径都是绝对路径,不会被当成选项。
/// </para>
/// <para>
/// <b>先写临时文件再改名。</b>压缩写到输出目录里的 <c>.名字.vela-随机.后缀</c>,成功才 <c>mv -f</c> 成目标名:
/// 失败或取消不会留下半截压缩包,也不会先毁掉同名的旧文件;<c>zip</c> 对已存在的压缩包是「往里追加」,直接写目标名会把旧内容混进来。
/// 临时名保留原后缀,因为 <c>zip</c> 遇到没有后缀的名字会自己补 <c>.zip</c>。
/// </para>
/// <para>
/// <b>缺工具</b>时脚本打印 <see cref="ToolMissingMarker" /> 加工具名与找到的包管理器,由 <see cref="TryParseToolMissing" /> 认出来,
/// 界面据此给出安装命令(<see cref="InstallCommand" />)。
/// </para>
/// <para>
/// <b>能停。</b>取消时 SSH 库先给远端发 <c>TERM</c>,脚本的 <c>trap</c> 删掉临时文件、再把整个进程组(<c>zip</c> / <c>tar</c> / <c>gzip</c>)收掉;
/// 主命令放在后台再 <c>wait</c>,因为 sh 在前台命令跑完之前不执行 trap。
/// </para>
/// <para>
/// <b>加密。</b>zip 的 AES-256 用远端的 <c>7z</c>(<c>7z</c> / <c>7za</c> / <c>7zz</c> 有哪个用哪个),传统加密用 <c>zip -P</c>;
/// 解压给了密码时优先 <c>7z</c>(先 <c>7z t</c> 核对密码与数据,对了才写文件),没有就 <c>unzip -P</c>(只认传统加密)。
/// 没给密码而包有密码时脚本打印 <see cref="PasswordMarker" /> <c>required</c>,密码不对打印 <c>wrong</c>(<see cref="TryParsePassword" />)。
/// 密码只能经命令行交给这些工具,压缩 / 解压期间会出现在服务器的进程列表里;密码限可打印 ASCII(<see cref="ArchiveEncryption.IsRemotePassable" />)。
/// </para>
/// <para>
/// <b>按会话编码。</b>与 <see cref="RemoteSearch" /> 相同:会话不是 UTF-8(或路径里带着 SFTP 记原始字节的 U+DC80–DCFF)时,
/// 所有参数写成全八进制转义(纯 ASCII),脚本开头用 <c>printf</c> 还原成会话编码的字节,并切到 C locale。
/// 编不进会话编码的路径整次拒绝(<see cref="BuildCompressCommand" /> 返回 null),而不是让命令去碰一个字节不同的同名文件。
/// </para>
/// </remarks>
public static class RemoteArchive
{
    /// <summary>
    /// 远端缺工具时脚本打印的标记;其后依次是工具名、找到的包管理器(没有为 <c>-</c>)、
    /// 装软件要怎么提权(<c>root</c> / <c>sudo</c> / <c>su</c>,见 <see cref="RemoteInstallPrivilege" />)。
    /// </summary>
    public const string ToolMissingMarker = "VELA-ARCHIVE-NO-TOOL";

    /// <summary>压缩包要密码时脚本打印的标记,其后是 <c>required</c>(没给密码)或 <c>wrong</c>(给的不对)。</summary>
    public const string PasswordMarker = "VELA-ARCHIVE-PASSWORD";

    /// <summary>扫描冲突的输出:后接 <c>C</c>(同名文件,要问)或 <c>M</c>(一边文件夹一边不是,不替换)与相对路径。</summary>
    public const string ConflictMarker = "VELA-ARCHIVE-CONFLICT";

    /// <summary>目标文件夹存在的标记(<see cref="BuildDirectoryProbeCommand" />)。</summary>
    public const string DirectoryMarker = "VELA-ARCHIVE-DIR";

    /// <summary>合并时发现冲突的个数与扫描时不一样(目标在这期间被改过):一个文件都没搬。</summary>
    public const string ChangedMarker = "VELA-ARCHIVE-CHANGED";

    /// <summary>解到已有内容的文件夹时,先解进去的临时文件夹名的前缀(后接随机串)。删除前脚本核对这个前缀。</summary>
    public const string StagingPrefix = ".vela-x-";

    /// <summary>
    /// 遍历临时文件夹并与目标逐项对照的公共部分(扫描与合并共用,保证两边顺序一致):
    /// <c>$S</c> = 临时文件夹,<c>$D</c> = 目标。目标没有的调 <c>miss 源 目标</c>,一边是文件夹、一边不是的调 <c>odd 相对路径</c>,
    /// 同名文件(含链接)调 <c>hit 源 目标 相对路径</c>;文件夹对文件夹往里走。
    /// </summary>
    /// <remarks>
    /// 顺序靠 <c>LC_ALL=C</c> 下通配符展开的字节序,两次遍历一样;三组通配符覆盖普通名、点开头的名与 <c>..</c> 开头的名。
    /// 递归里的变量是全局的,但递归返回后本轮不再用它们;函数的位置参数由 shell 按调用保存与恢复。
    /// </remarks>
    private const string WalkFunction =
        "LC_ALL=C; export LC_ALL; " +
        "walk() { for p in \"$S/$1\"* \"$S/$1\".[!.]* \"$S/$1\"..?*; do " +
        "[ -e \"$p\" ] || [ -L \"$p\" ] || continue; r=$1${p##*/}; d=$D/$r; " +
        "if [ ! -e \"$d\" ] && [ ! -L \"$d\" ]; then miss \"$p\" \"$d\" || return 1; " +
        "elif [ -d \"$p\" ] && [ ! -L \"$p\" ]; then if [ -d \"$d\" ] && [ ! -L \"$d\" ]; then walk \"$r/\" || return 1; else odd \"$r\"; fi; " +
        "elif [ -d \"$d\" ] && [ ! -L \"$d\" ]; then odd \"$r\"; " +
        "else hit \"$p\" \"$d\" \"$r\" || return 1; fi; done; }; ";

    /// <summary>只删以 <see cref="StagingPrefix" /> 起名的文件夹:参数出了岔子也不会 <c>rm -rf</c> 到别处。</summary>
    private const string RemoveStaging =
        "case ${S##*/} in " + StagingPrefix + "?*) rm -rf \"$S\";; esac; ";

    /// <summary>安装命令里允许出现的工具名:标记来自远端输出,不在这张表里的一律不拼命令(命令要给用户复制去跑)。</summary>
    private static readonly HashSet<string> KnownTools = ["zip", "unzip", "tar", "gzip", "bzip2", "xz", "zstd", "7z"];

    /// <summary>找远端的 7-Zip:p7zip 装的是 <c>7z</c> / <c>7za</c>,7-Zip 官方的 Linux 版与 Homebrew 的 sevenzip 是 <c>7zz</c>。结果在 <c>$z</c>,没有为空。</summary>
    private const string FindSevenZip =
        "z=; for c in 7z 7za 7zz; do if command -v $c >/dev/null 2>&1; then z=$c; break; fi; done; ";

    /// <summary>
    /// 不带密码解 zip:<c>unzip</c> 没有终端时遇到加密条目报「unable to get password」、退出码 5;AES 条目报「compression method 99」;
    /// BusyBox 的 unzip 报「(encryption) is not supported」—— 都当成「要密码」。目标目录是这次新建的而没解出东西时删掉(<c>rmdir</c> 只删空目录)。
    /// 输出写进临时文件,失败时把最后 20 行转到标准错误。
    /// </summary>
    private const string ZipExtractBody =
        "c=; [ -d \"$2\" ] || c=1; mkdir -p \"$2\" || exit 1; l=$(mktemp) || exit 1; t=$l; " +
        "unzip -o \"$1\" -d \"$2\" >\"$l\" 2>&1 & wait $!; rc=$?; " +
        "if [ \"$rc\" -eq 5 ] || grep -q -e \"compression method 99\" -e \"unable to get password\" -e \"encryption) is not supported\" \"$l\"; then " +
        "rm -f \"$l\"; t=; [ -n \"$c\" ] && rmdir \"$2\" 2>/dev/null; echo \"" + PasswordMarker + " required\"; exit 4; fi; " +
        "[ \"$rc\" -eq 1 ] && rc=0; [ \"$rc\" -ne 0 ] && tail -n 20 \"$l\" >&2; rm -f \"$l\"; exit $rc";

    /// <summary>
    /// 带密码解 zip($3 = 密码)。有 7z:先 <c>7z t</c> 核对密码与数据(<c>7z x</c> 遇到错密码可能已经建出空文件,先核对就一个都不写),再 <c>7z x</c>。
    /// 没有 7z:<c>unzip -P</c>,密码错退出码 82;遇到 AES 条目或 BusyBox 的 unzip(不认加密)时要 7z。
    /// </summary>
    private const string ZipExtractPasswordBody =
        "pw=$3; " + FindSevenZip + "[ -n \"$z\" ] || need unzip; c=; [ -d \"$2\" ] || c=1; l=$(mktemp) || exit 1; t=$l; " +
        "if [ -n \"$z\" ]; then " +
        "\"$z\" t -bd -p\"$pw\" \"$1\" >\"$l\" 2>&1 & wait $!; rc=$?; " +
        "if grep -q -i \"wrong password\" \"$l\"; then rm -f \"$l\"; t=; echo \"" + PasswordMarker + " wrong\"; exit 5; fi; " +
        "if [ \"$rc\" -ne 0 ]; then tail -n 20 \"$l\" >&2; rm -f \"$l\"; exit $rc; fi; " +
        "mkdir -p \"$2\" || exit 1; \"$z\" x -bd -y -p\"$pw\" -o\"$2\" \"$1\" >\"$l\" 2>&1 & wait $!; rc=$?; " +
        "else " +
        "mkdir -p \"$2\" || exit 1; unzip -o -P \"$pw\" \"$1\" -d \"$2\" >\"$l\" 2>&1 & wait $!; rc=$?; " +
        "if grep -q -e \"compression method 99\" -e \"encryption) is not supported\" -e \"invalid option\" \"$l\"; then " +
        "rm -f \"$l\"; t=; [ -n \"$c\" ] && rmdir \"$2\" 2>/dev/null; need 7z; fi; " +
        "if [ \"$rc\" -eq 82 ] || grep -q \"incorrect password\" \"$l\"; then " +
        "rm -f \"$l\"; t=; [ -n \"$c\" ] && rmdir \"$2\" 2>/dev/null; echo \"" + PasswordMarker + " wrong\"; exit 5; fi; " +
        "[ \"$rc\" -eq 1 ] && rc=0; " +
        "fi; " +
        "[ \"$rc\" -ne 0 ] && tail -n 20 \"$l\" >&2; rm -f \"$l\"; exit $rc";

    /// <summary><c>sh -c</c> 的 <c>$0</c>(出现在远端的报错与进程列表里)。</summary>
    private const string ScriptName = "vela-archive";

    /// <summary>压缩时可选的格式(解压另外认得 <see cref="RemoteArchiveFormat.TarBz2" /> 与 <see cref="RemoteArchiveFormat.TarXz" />)。</summary>
    public static IReadOnlyList<RemoteArchiveFormat> CompressFormats { get; } =
        [RemoteArchiveFormat.Zip, RemoteArchiveFormat.Tar, RemoteArchiveFormat.TarGz, RemoteArchiveFormat.TarZst];

    /// <summary>按顺序探的包管理器(长后缀在前无关紧要,只取第一个有的)。</summary>
    private const string PackageManagers = "apt-get dnf yum zypper apk pacman brew pkg opkg";

    // 脚本片段里不能出现单引号(整段要被单引号包着交给 sh -c)。
    // t = 临时文件(压缩时才有);cleanup 在取消与失败时删掉它。
    private const string Prologue =
        "t=; cleanup() { [ -n \"$t\" ] && rm -f \"$t\"; }; " +
        "trap \"cleanup; trap - TERM HUP INT; kill 0\" TERM HUP INT; " +
        "need() { command -v \"$1\" >/dev/null 2>&1 && return 0; pm=-; " +
        "for m in " + PackageManagers + "; do if command -v $m >/dev/null 2>&1; then pm=$m; break; fi; done; " +
        // 已是 root 不必提权;否则有 sudo 用 sudo,精简容器里常常没有 sudo,只能 su。id 读不出来按非 root 处理。
        "if [ \"$(id -u 2>/dev/null)\" = 0 ]; then pr=root; elif command -v sudo >/dev/null 2>&1; then pr=sudo; else pr=su; fi; " +
        "echo \"" + ToolMissingMarker + " $1 $pm $pr\"; exit 3; }; ";

    /// <summary>参数是八进制转义时,逐个还原成会话编码的字节;<c>_</c> 挡住命令替换吞掉末尾的换行。</summary>
    private const string DecodeArguments =
        "LC_ALL=C; export LC_ALL; n=$#; while [ \"$n\" -gt 0 ]; do v=$(printf \"${1}_\"); shift; set -- \"$@\" \"${v%_}\"; n=$((n-1)); done; ";

    /// <summary>
    /// 压缩的主体:$1 = 输出目录,$2 = 临时文件,$3 = 输出文件,$4 = 基准目录,其后是相对基准目录的条目。
    /// <c>{0}</c> 是真正干活的那条命令(写到 <c>"$t"</c>,条目是 <c>"$@"</c>)。
    /// </summary>
    private const string CompressBody =
        "mkdir -p \"$1\" || exit 1; cd \"$4\" || exit 1; t=$2; o=$3; shift 4; " +
        "{0} & wait $!; rc=$?; " +
        "if [ \"$rc\" -eq 0 ]; then mv -f \"$t\" \"$o\" || { rc=$?; cleanup; }; else cleanup; fi; exit $rc";

    /// <summary>解压的主体:$1 = 压缩包,$2 = 目标目录。<c>{0}</c> 是解压命令,<c>{1}</c> 是退出码修正(可为空)。</summary>
    private const string ExtractBody =
        "mkdir -p \"$2\" || exit 1; {0} & wait $!; rc=$?; {1}exit $rc";

    /// <summary>按文件名后缀认格式(不分大小写);认不出为 null。</summary>
    /// <param name="fileName">文件名或路径。</param>
    public static RemoteArchiveFormat? DetectFormat(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return MatchSuffix(fileName, out _);
    }

    /// <summary>格式的标准后缀(压缩时给默认文件名用)。</summary>
    /// <param name="format">格式。</param>
    public static string Extension(RemoteArchiveFormat format) => format switch
    {
        RemoteArchiveFormat.Zip => ".zip",
        RemoteArchiveFormat.Tar => ".tar",
        RemoteArchiveFormat.TarGz => ".tar.gz",
        RemoteArchiveFormat.TarBz2 => ".tar.bz2",
        RemoteArchiveFormat.TarXz => ".tar.xz",
        RemoteArchiveFormat.TarZst => ".tar.zst",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>
    /// 去掉压缩包后缀后的名字(「解压到同名文件夹」用):<c>site.tar.gz</c> → <c>site</c>。
    /// 不是压缩包、或去掉后什么都不剩(名字就叫 <c>.zip</c>)时原样返回。
    /// </summary>
    /// <param name="fileName">文件名(不含目录)。</param>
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
    /// 压缩时的默认文件名(不含目录):目录按全名、文件去掉最后一段扩展名,再接上格式后缀 —— 与资源管理器「发送到压缩文件夹」同一口径
    /// (<c>logs</c> → <c>logs.zip</c>、<c>report.txt</c> → <c>report.zip</c>)。
    /// </summary>
    /// <param name="name">右键所指那一项的名字。</param>
    /// <param name="isDirectory">它是不是目录。</param>
    /// <param name="format">格式。</param>
    public static string DefaultArchiveName(string name, bool isDirectory, RemoteArchiveFormat format)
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
    /// 用户填的输出名没带可识别的压缩后缀时,补上所选格式的后缀;带了别的可识别后缀(选 ZIP 却写了 <c>.tar.gz</c>)时以用户写的为准。
    /// </summary>
    /// <param name="path">规整后的输出路径。</param>
    /// <param name="chosen">菜单里选的格式。</param>
    /// <param name="format">实际要用的格式。</param>
    /// <returns>补好后缀的路径。</returns>
    public static string EnsureExtension(string path, RemoteArchiveFormat chosen, out RemoteArchiveFormat format)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (DetectFormat(path) is { } typed && CompressFormats.Contains(typed))
        {
            format = typed;
            return path;
        }
        format = chosen;
        return path + Extension(chosen);
    }

    /// <summary>
    /// 一组条目的基准目录与相对路径:基准目录取它们父目录的最长公共前缀(通常就是当前目录),
    /// 压缩包里的路径从那里起算。以 <c>-</c> 开头的相对路径补 <c>./</c>。
    /// </summary>
    /// <param name="items">要压缩的条目的绝对路径(至少一个,不能是 <c>/</c>)。</param>
    /// <param name="relative">相对基准目录的路径,与 <paramref name="items" /> 一一对应。</param>
    /// <returns>基准目录。</returns>
    public static string ResolveBase(IReadOnlyList<string> items, out IReadOnlyList<string> relative)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("Nothing to compress.", nameof(items));
        }
        var trimmed = new List<string>(items.Count);
        foreach (string item in items)
        {
            string path = item.Length > 1 ? item.TrimEnd('/') : item;
            if (path.Length < 2 || path[0] != '/')
            {
                throw new ArgumentException($"Not an absolute remote path below the root: {item}", nameof(items));
            }
            trimmed.Add(path);
        }

        string[] common = ParentSegments(trimmed[0]);
        int length = common.Length;
        foreach (string path in trimmed.Skip(1))
        {
            string[] segments = ParentSegments(path);
            int i = 0;
            while (i < length && i < segments.Length && string.Equals(common[i], segments[i], StringComparison.Ordinal))
            {
                i++;
            }
            length = i;
        }
        string baseDir = "/" + string.Join('/', common.Take(length));
        int prefix = baseDir == "/" ? 1 : baseDir.Length + 1;
        relative = [.. trimmed.Select(path => path[prefix..]).Select(rel => rel.StartsWith('-') ? "./" + rel : rel)];
        return baseDir;
    }

    /// <summary>
    /// 拼出压缩命令。
    /// </summary>
    /// <param name="format">格式(只能是 <see cref="CompressFormats" /> 里的)。</param>
    /// <param name="outputPath">压缩包的绝对路径。</param>
    /// <param name="items">要压缩的条目的绝对路径。</param>
    /// <param name="shell">远端登录 shell 的种类。</param>
    /// <param name="fileNameEncoding">会话的文件名编码;null = UTF-8。</param>
    /// <param name="tempToken">临时文件名里的随机段(测试里固定)。</param>
    /// <param name="encryption">zip 的加密设置;null 不加密。只有 zip 能加密,密码限可打印 ASCII。</param>
    /// <returns>命令行;有路径编不进会话编码时为 null。</returns>
    public static string? BuildCompressCommand(
        RemoteArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        RemoteShellKind shell,
        Encoding? fileNameEncoding = null,
        string? tempToken = null,
        ArchiveEncryption? encryption = null)
    {
        EnsureShell(shell);
        ArchiveShellInvocation composed = ComposeCompress(format, outputPath, items, tempToken, encryption);
        return Assemble(composed.Script, [.. composed.Arguments], shell, fileNameEncoding);
    }

    /// <summary>
    /// 本机版的解压:同一段脚本与位置参数,不经过任何 shell 的引号,由调用方直接
    /// <c>/bin/sh -c 脚本 vela-archive 参数…</c> 起进程(Linux / macOS 的本地文件栏解 tar.bz2 / tar.xz 用;
    /// 本地栏的 zip / tar / tar.gz 走 .NET,不用这段脚本)。
    /// </summary>
    /// <param name="format">格式。</param>
    /// <param name="archivePath">压缩包的绝对路径。</param>
    /// <param name="destinationDirectory">目标目录的绝对路径。</param>
    public static ArchiveShellInvocation BuildExtractInvocation(
        RemoteArchiveFormat format,
        string archivePath,
        string destinationDirectory) =>
        Raw(ComposeExtract(format, archivePath, destinationDirectory, password: null));

    /// <summary><c>sh -c</c> 的 <c>$0</c>:本机起进程时放在脚本后面的那个参数。</summary>
    public static string ShellScriptName => ScriptName;

    /// <summary>本机直接起进程:参数原样(UTF-8)交给 sh,脚本里不需要还原转义那一段。</summary>
    private static ArchiveShellInvocation Raw(ArchiveShellInvocation composed) =>
        composed with { Script = composed.Script.Replace("{DECODE}", string.Empty, StringComparison.Ordinal) };

    private static ArchiveShellInvocation ComposeCompress(
        RemoteArchiveFormat format,
        string outputPath,
        IReadOnlyList<string> items,
        string? tempToken,
        ArchiveEncryption? encryption)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        if (outputPath[0] != '/' || outputPath.EndsWith('/'))
        {
            throw new ArgumentException("The archive path must be an absolute remote file path.", nameof(outputPath));
        }
        if (encryption is not null)
        {
            if (format != RemoteArchiveFormat.Zip)
            {
                throw new ArgumentException("Only zip archives can be encrypted.", nameof(encryption));
            }
            if (!ArchiveEncryption.IsRemotePassable(encryption.Password))
            {
                throw new ArgumentException("Remote archive passwords must be printable ASCII.", nameof(encryption));
            }
        }
        // 查工具(need)必须在主命令的 & 之外:后台子 shell 里的 exit 只退子 shell,标记照打、退出码却丢了。
        (string checks, string command) = (format, encryption?.Method) switch
        {
            // -r 递归,-q 不刷屏,-y 把符号链接存成链接(不跟进去:不会因为一个指向 / 的链接把整台机器打进包里,也与 tar 一致)。
            (RemoteArchiveFormat.Zip, null) => ("need zip; ", "zip -r -q -y \"$t\" \"$@\""),
            (RemoteArchiveFormat.Zip, ArchiveEncryptionMethod.ZipCrypto) => ("need zip; ", "zip -r -q -y -P \"$pw\" \"$t\" \"$@\""),
            // -mem=AES256 用 WinZip AES;-mcu=on 名字一律 UTF-8;-bd 不画进度;标准输出逐个文件刷屏,丢掉(错误在标准错误)。
            (RemoteArchiveFormat.Zip, _) => (FindSevenZip + "[ -n \"$z\" ] || need 7z; ",
                "\"$z\" a -tzip -mem=AES256 -mcu=on -bd -y -p\"$pw\" \"$t\" \"$@\" >/dev/null"),
            (RemoteArchiveFormat.Tar, _) => ("need tar; ", "tar -cf \"$t\" \"$@\""),
            (RemoteArchiveFormat.TarGz, _) => ("need tar; need gzip; ", "tar -czf \"$t\" \"$@\""),
            // GNU tar 与 bsdtar 都认 --use-compress-program(写入时把 tar 流交给 zstd 压,zstd 失败 tar 也报失败);
            // 不用 --zstd:GNU tar 1.31 起才有,CentOS 7 之类的 1.26 不认。
            (RemoteArchiveFormat.TarZst, _) => ("need tar; need zstd; ", "tar --use-compress-program=zstd -cf \"$t\" \"$@\""),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Only zip, tar and tar.gz can be created."),
        };
        string baseDir = ResolveBase(items, out IReadOnlyList<string> relative);
        string outputDir = RemotePathParent(outputPath);
        string outputName = outputPath[(outputPath.LastIndexOf('/') + 1)..];
        string token = tempToken ?? Guid.NewGuid().ToString("N")[..12];
        string temp = (outputDir == "/" ? "/" : outputDir + "/") + "." + StripArchiveExtension(outputName) + ".vela-" + token + Extension(format);
        string body = CompressBody.Replace("{0}", command, StringComparison.Ordinal);
        if (encryption is not null)
        {
            // 密码是第 5 个参数,条目从第 6 个起。
            body = body.Replace("shift 4; ", "pw=$5; shift 5; ", StringComparison.Ordinal);
            return new(Prologue + "{DECODE}" + checks + body, [outputDir, temp, outputPath, baseDir, encryption.Password, .. relative]);
        }
        return new(Prologue + "{DECODE}" + checks + body, [outputDir, temp, outputPath, baseDir, .. relative]);
    }

    /// <summary>
    /// 拼出解压命令:把 <paramref name="archivePath" /> 解到 <paramref name="destinationDirectory" />(不存在就建)。
    /// </summary>
    /// <param name="format">格式。</param>
    /// <param name="archivePath">压缩包的绝对路径。</param>
    /// <param name="destinationDirectory">目标目录的绝对路径。</param>
    /// <param name="shell">远端登录 shell 的种类。</param>
    /// <param name="fileNameEncoding">会话的文件名编码;null = UTF-8。</param>
    /// <param name="password">zip 的密码(用户在「要密码」之后填的);null 先不给。限可打印 ASCII。</param>
    /// <returns>命令行;有路径编不进会话编码时为 null。</returns>
    public static string? BuildExtractCommand(
        RemoteArchiveFormat format,
        string archivePath,
        string destinationDirectory,
        RemoteShellKind shell,
        Encoding? fileNameEncoding = null,
        string? password = null)
    {
        EnsureShell(shell);
        ArchiveShellInvocation composed = ComposeExtract(format, archivePath, destinationDirectory, password);
        return Assemble(composed.Script, [.. composed.Arguments], shell, fileNameEncoding);
    }

    private static ArchiveShellInvocation ComposeExtract(RemoteArchiveFormat format, string archivePath, string destinationDirectory, string? password)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationDirectory);
        if (archivePath[0] != '/' || destinationDirectory[0] != '/')
        {
            throw new ArgumentException("Archive and destination must be absolute remote paths.");
        }
        if (format == RemoteArchiveFormat.Zip)
        {
            if (password is null)
            {
                return new(Prologue + "{DECODE}need unzip; " + ZipExtractBody, [archivePath, destinationDirectory]);
            }
            if (!ArchiveEncryption.IsRemotePassable(password))
            {
                throw new ArgumentException("Remote archive passwords must be printable ASCII.", nameof(password));
            }
            return new(Prologue + "{DECODE}" + ZipExtractPasswordBody, [archivePath, destinationDirectory, password]);
        }
        (string checks, string command) = format switch
        {
            RemoteArchiveFormat.Tar => ("need tar; ", "tar -xf \"$1\" -C \"$2\""),
            RemoteArchiveFormat.TarGz => ("need tar; need gzip; ", "tar -xzf \"$1\" -C \"$2\""),
            RemoteArchiveFormat.TarBz2 => ("need tar; need bzip2; ", "tar -xjf \"$1\" -C \"$2\""),
            RemoteArchiveFormat.TarXz => ("need tar; need xz; ", "tar -xJf \"$1\" -C \"$2\""),
            // 解压用管道:bsdtar 的 --use-compress-program 读取时是否自动加 -d 因版本而异,管道哪种 tar 都认。
            // 退出码是 tar 的:zstd 解到一半出错时 tar 读到截断的流,同样报失败。
            RemoteArchiveFormat.TarZst => ("need tar; need zstd; ", "zstd -dcq -- \"$1\" | tar -xf - -C \"$2\""),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
        };
        string body = ExtractBody.Replace("{0}", command, StringComparison.Ordinal).Replace("{1}", string.Empty, StringComparison.Ordinal);
        string script = Prologue + "{DECODE}" + checks + body;
        return new(script, [archivePath, destinationDirectory]);
    }

    /// <summary>
    /// 这一行是不是「缺工具」的标记;是的话交出缺的工具、远端找到的包管理器与提权方式。
    /// 缺了提权那一段(旧格式)时按 <see cref="RemoteInstallPrivilege.Sudo" />。
    /// </summary>
    /// <param name="line">一行标准输出。</param>
    /// <param name="missing">认出来的内容。</param>
    public static bool TryParseToolMissing(string line, out RemoteToolMissing missing)
    {
        missing = null!;
        string[] parts = (line ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != ToolMissingMarker)
        {
            return false;
        }
        string? packageManager = parts.Length > 2 && parts[2] != "-" ? parts[2] : null;
        RemoteInstallPrivilege privilege = parts.Length > 3
            ? parts[3] switch
            {
                "root" => RemoteInstallPrivilege.Root,
                "su" => RemoteInstallPrivilege.Su,
                _ => RemoteInstallPrivilege.Sudo,
            }
            : RemoteInstallPrivilege.Sudo;
        missing = new(parts[1], packageManager, privilege);
        return true;
    }

    /// <summary>临时文件夹的完整路径:目标里的 <see cref="StagingPrefix" /> 加随机串。</summary>
    /// <param name="destinationDirectory">目标目录的绝对路径。</param>
    /// <param name="token">随机串(由调用方生成,测试里固定)。</param>
    public static string StagingPath(string destinationDirectory, string token) =>
        destinationDirectory.TrimEnd('/') + "/" + StagingPrefix + token;

    /// <summary>拼出「目标文件夹在不在」的命令:在就打印 <see cref="DirectoryMarker" />。</summary>
    public static string? BuildDirectoryProbeCommand(string directory, RemoteShellKind shell, Encoding? fileNameEncoding = null)
    {
        EnsureShell(shell);
        RequireAbsolute(directory);
        return Assemble("{DECODE}[ -d \"$1\" ] && echo " + DirectoryMarker + "; exit 0", [directory], shell, fileNameEncoding);
    }

    /// <summary>
    /// 拼出扫描冲突的命令:对照临时文件夹与目标,每处同名打印一行 <see cref="ConflictMarker" />(见 <see cref="TryParseConflict" />)。
    /// 只读,不改任何东西。
    /// </summary>
    public static string? BuildConflictScanCommand(string stagingDirectory, string destinationDirectory, RemoteShellKind shell, Encoding? fileNameEncoding = null)
    {
        EnsureShell(shell);
        RequireAbsolute(stagingDirectory);
        RequireAbsolute(destinationDirectory);
        const string script =
            "{DECODE}S=$1; D=$2; " + WalkFunction +
            "miss() { :; }; odd() { printf '%s M %s\\n' " + ConflictMarker + " \"$1\"; }; " +
            "hit() { printf '%s C %s\\n' " + ConflictMarker + " \"$3\"; }; walk ''";
        return Assemble(script, [stagingDirectory, destinationDirectory], shell, fileNameEncoding);
    }

    /// <summary>
    /// 拼出合并命令:把临时文件夹并进目标,然后删掉临时文件夹。<paramref name="decisions" /> 按扫描时同名文件出现的顺序,
    /// 每个一个字符(<c>r</c> 替换、<c>k</c> 保留)。先重数一遍同名文件:个数对不上(目标在这期间被改过)打印 <see cref="ChangedMarker" />、
    /// 一个文件都不搬。现有的是链接时删的是链接本身,不顺着它写。
    /// </summary>
    /// <remarks>按顺序对决定,不把文件名传回去:换行、会话编码解不回原字节的名字都不影响;同名文件再多,命令行也只多一串字符。</remarks>
    public static string? BuildMergeCommand(
        string stagingDirectory,
        string destinationDirectory,
        string decisions,
        RemoteShellKind shell,
        Encoding? fileNameEncoding = null)
    {
        EnsureShell(shell);
        RequireAbsolute(stagingDirectory);
        RequireAbsolute(destinationDirectory);
        ArgumentNullException.ThrowIfNull(decisions);
        if (decisions.Any(static c => c is not ('r' or 'k')))
        {
            throw new ArgumentException("Decisions are one 'r' (replace) or 'k' (keep) per conflict.", nameof(decisions));
        }
        const string script =
            "{DECODE}S=$1; D=$2; R=$3; " + WalkFunction +
            // 第一遍只数:与扫描时的个数对不上就不动。
            "n=0; miss() { :; }; odd() { :; }; hit() { n=$((n+1)); }; walk ''; " +
            "if [ \"$n\" -ne ${#R} ]; then echo " + ChangedMarker + "; " + RemoveStaging + "exit 6; fi; " +
            "miss() { mv \"$1\" \"$2\"; }; " +
            "hit() { c=${R%\"${R#?}\"}; R=${R#?}; [ \"$c\" = r ] || return 0; if [ -L \"$2\" ]; then rm -f \"$2\" || return 1; fi; mv -f \"$1\" \"$2\"; }; " +
            "walk ''; rc=$?; " + RemoveStaging + "exit $rc";
        // 决定串只含 r / k,不经会话编码转义;编码转换对它是原样。
        return Assemble(script, [stagingDirectory, destinationDirectory, decisions], shell, fileNameEncoding);
    }

    /// <summary>拼出删临时文件夹的命令(取消、要密码、失败时收尾);名字不是 <see cref="StagingPrefix" /> 开头的一律不删。</summary>
    public static string? BuildRemoveStagingCommand(string stagingDirectory, RemoteShellKind shell, Encoding? fileNameEncoding = null)
    {
        EnsureShell(shell);
        RequireAbsolute(stagingDirectory);
        return Assemble("{DECODE}S=$1; " + RemoveStaging + "exit 0", [stagingDirectory], shell, fileNameEncoding);
    }

    /// <summary>这一行是不是扫描冲突的输出;是的话交出种类(true = 同名文件,false = 文件夹与非文件夹同名)与相对路径。</summary>
    /// <param name="line">一行标准输出。</param>
    /// <param name="isFile">true = 同名文件(要问);false = 一边文件夹一边不是(不替换)。</param>
    /// <param name="relativePath">相对目标的路径。</param>
    public static bool TryParseConflict(string line, out bool isFile, out string relativePath)
    {
        isFile = false;
        relativePath = string.Empty;
        string prefix = ConflictMarker + " ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal) || line.Length < prefix.Length + 3 || line[prefix.Length + 1] != ' ')
        {
            return false;
        }
        char kind = line[prefix.Length];
        if (kind is not ('C' or 'M'))
        {
            return false;
        }
        isFile = kind == 'C';
        relativePath = line[(prefix.Length + 2)..];
        return true;
    }

    private static void RequireAbsolute(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/')
        {
            throw new ArgumentException("Remote paths must be absolute.", nameof(path));
        }
    }

    /// <summary>这一行是不是「要密码」的标记;是的话 <paramref name="wrong" /> 表示给过密码但不对。</summary>
    /// <param name="line">一行标准输出。</param>
    /// <param name="wrong">true = 密码不对;false = 还没给密码。</param>
    public static bool TryParsePassword(string line, out bool wrong)
    {
        string[] parts = (line ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        wrong = parts.Length > 1 && parts[1] == "wrong";
        return parts.Length > 0 && parts[0] == PasswordMarker;
    }

    /// <summary>
    /// 给出在远端装上缺的工具的命令;工具或包管理器认不得时为 null。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>提权按 <see cref="RemoteToolMissing.Privilege" />:root 原样;sudo 给每一步加 <c>sudo</c>;
    ///   没有 sudo 时整串包进 <c>su -c '…'</c>(问 root 口令)。Homebrew 拒绝以 root 跑,永远不提权。</item>
    ///   <item>先刷新软件源的:<c>apt-get update</c>(新装的系统与容器里包列表是空的,直接 install 报「找不到包」)、
    ///   <c>opkg update</c>(OpenWrt 的列表放在 /tmp,重启即无)。<c>apk</c> 用 <c>--no-cache</c>,不依赖本地索引。</item>
    ///   <item>包名:xz 在 Debian 系是 <c>xz-utils</c>;7z 各家不同(Debian 系 <c>p7zip-full</c>,Fedora / RHEL 系 <c>p7zip p7zip-plugins</c>
    ///   —— RHEL 要先开 EPEL,Alpine 与 Arch <c>7zip</c>,Homebrew <c>sevenzip</c>,FreeBSD <c>7-zip</c>;openSUSE 与 OpenWrt 各版本不一,不给命令);
    ///   其余工具各家都与命令同名。</item>
    /// </list>
    /// </remarks>
    /// <param name="missing">缺工具的标记内容。</param>
    public static string? InstallCommand(RemoteToolMissing missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        if (!KnownTools.Contains(missing.Tool))
        {
            return null;
        }
        string? package = (missing.Tool, missing.PackageManager) switch
        {
            ("xz", "apt-get") => "xz-utils",
            ("7z", "apt-get") => "p7zip-full",
            ("7z", "dnf" or "yum") => "p7zip p7zip-plugins",
            ("7z", "apk" or "pacman") => "7zip",
            ("7z", "brew") => "sevenzip",
            ("7z", "pkg") => "7-zip",
            ("7z", _) => null,
            _ => missing.Tool,
        };
        if (package is null)
        {
            return null;
        }
        string[]? steps = missing.PackageManager switch
        {
            "apt-get" => ["apt-get update", $"apt-get install -y {package}"],
            "dnf" => [$"dnf install -y {package}"],
            "yum" => [$"yum install -y {package}"],
            "zypper" => [$"zypper install -y {package}"],
            "apk" => [$"apk add --no-cache {package}"],
            "pacman" => [$"pacman -S --needed --noconfirm {package}"],
            "brew" => [$"brew install {package}"],
            "pkg" => [$"pkg install -y {package}"],
            "opkg" => ["opkg update", $"opkg install {package}"],
            _ => null,
        };
        if (steps is null)
        {
            return null;
        }
        if (missing.PackageManager == "brew")
        {
            return string.Join(" && ", steps);
        }
        return missing.Privilege switch
        {
            RemoteInstallPrivilege.Root => string.Join(" && ", steps),
            // 步骤里只有固定文字与白名单里的包名,没有单引号,整串可以直接包进单引号。
            RemoteInstallPrivilege.Su => "su -c '" + string.Join(" && ", steps) + "'",
            _ => string.Join(" && ", steps.Select(static step => "sudo " + step)),
        };
    }

    private static void EnsureShell(RemoteShellKind shell)
    {
        if (shell is not (RemoteShellKind.Bash or RemoteShellKind.Zsh or RemoteShellKind.PosixSh or RemoteShellKind.Fish))
        {
            throw new NotSupportedException($"Remote archive commands need a POSIX shell or fish, not {shell}.");
        }
    }

    /// <summary>拼出 <c>sh -c '脚本' vela-archive 参数…</c>;需要时把参数转成八进制、脚本前加还原那一段。</summary>
    private static string? Assemble(string script, List<string> args, RemoteShellKind shell, Encoding? fileNameEncoding)
    {
        bool raw = fileNameEncoding is null && args.TrueForAll(IsWellFormed);
        List<string> passed = args;
        if (!raw)
        {
            passed = [with(args.Count)];
            foreach (string arg in args)
            {
                if (RemoteFileNameEncoding.EncodeExact(arg, fileNameEncoding) is not { } bytes)
                {
                    return null;
                }
                passed.Add(Octal(bytes));
            }
        }
        string body = script.Replace("{DECODE}", raw ? string.Empty : DecodeArguments, StringComparison.Ordinal);
        var command = new StringBuilder("sh -c ");
        command.Append(RemoteSearch.QuoteFor(shell, body)).Append(' ').Append(ScriptName);
        foreach (string arg in passed)
        {
            command.Append(' ').Append(RemoteSearch.QuoteFor(shell, arg));
        }
        return command.ToString();
    }

    private static RemoteArchiveFormat? MatchSuffix(string name, out int suffixLength)
    {
        // 长后缀在前:.tar.gz 要先于 .gz 之类的判断(这里不认单独的 .gz,它不是归档)。
        ReadOnlySpan<(string Suffix, RemoteArchiveFormat Format)> table =
        [
            (".tar.gz", RemoteArchiveFormat.TarGz),
            (".tar.bz2", RemoteArchiveFormat.TarBz2),
            (".tar.xz", RemoteArchiveFormat.TarXz),
            (".tar.zst", RemoteArchiveFormat.TarZst),
            (".tgz", RemoteArchiveFormat.TarGz),
            (".tbz2", RemoteArchiveFormat.TarBz2),
            (".tbz", RemoteArchiveFormat.TarBz2),
            (".txz", RemoteArchiveFormat.TarXz),
            (".tzst", RemoteArchiveFormat.TarZst),
            (".tar", RemoteArchiveFormat.Tar),
            (".zip", RemoteArchiveFormat.Zip),
        ];
        foreach ((string suffix, RemoteArchiveFormat format) in table)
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

    /// <summary>路径的父目录各段(<c>/a/b/c</c> → <c>[a, b]</c>)。</summary>
    private static string[] ParentSegments(string path) =>
        RemotePathParent(path).Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string RemotePathParent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    /// <summary>一串字节写成全八进制转义(纯 ASCII,拿它当 <c>printf</c> 的格式串只会还原字节)。</summary>
    private static string Octal(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 4);
        foreach (byte b in bytes)
        {
            // 一律三位:「\0」后面紧跟数字时,短写会把下一个字节的数字并进来。
            builder.Append('\\').Append((char)('0' + (b >> 6))).Append((char)('0' + ((b >> 3) & 7))).Append((char)('0' + (b & 7)));
        }
        return builder.ToString();
    }

    /// <summary>有没有落单的代理项(编进 UTF-8 命令行会变成 <c>EF BF BD</c>)。</summary>
    private static bool IsWellFormed(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(value[i]))
            {
                return false;
            }
        }
        return true;
    }
}
