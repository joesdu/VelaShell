using System.Buffers.Binary;
using System.Text;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 普通权限的主程序与 UAC 提权后的终端宿主(<c>VelaShell.ElevatedPty.exe</c>)之间的管道协议(#854)。
/// </summary>
/// <remarks>
/// <para>
/// <b>这份源码编进两个程序集</b>(主程序侧的 <c>VelaShell.Infrastructure</c> 与宿主 <c>VelaShell.ElevatedPty</c>),
/// 两端因此不可能对帧格式各说各话;宿主与主程序又总是同一次发布出来的,协议版本只是一道防呆。
/// 与 <see cref="PseudoConsoleProcess" /> 同理,这里<b>只许用 BCL</b>。
/// </para>
/// <para>
/// 角色:主程序建管道(<b>服务端</b>),宿主连上来(<b>客户端</b>)。方向不能反 —— 高完整性级别的进程建出来的
/// 对象,普通权限的进程打不开(no-write-up);反过来高的写低的没有限制。
/// </para>
/// <para>
/// 帧:<c>[类型 1 字节][负载长度 4 字节,小端][负载]</c>,负载上限 <see cref="MaxPayload" />。
/// 握手:宿主连上 → 双方各自核对对端进程 → 宿主发 <see cref="FrameType.Hello" />(版本 + 一次性随机数)→
/// 主程序核对后回 <see cref="FrameType.Accept" /> → 宿主这才启动 shell,回 <see cref="FrameType.Started" />
/// 或 <see cref="FrameType.Failed" />。也就是说,双方都认过对方之前,不会有任何以管理员身份运行的 shell 存在。
/// </para>
/// </remarks>
internal static class ElevatedPtyProtocol
{
    /// <summary>协议版本。改帧语义就加一;宿主与主程序版本不一致时握手失败,而不是猜着解析。</summary>
    public const byte Version = 1;

    /// <summary>单帧负载上限(1 MiB)。输出帧实际不过 16 KiB,这只是防一端发疯时另一端跟着分配。</summary>
    public const int MaxPayload = 1 << 20;

    /// <summary>帧头长度:类型 1 字节 + 长度 4 字节。</summary>
    public const int HeaderLength = 5;

    /// <summary>宿主可执行文件名(与主程序放在同一目录)。</summary>
    public const string HostExecutableName = "VelaShell.ElevatedPty.exe";

    /// <summary>命令行参数名。</summary>
    public static class Args
    {
        /// <summary>主程序建好的管道名。</summary>
        public const string Pipe = "--pipe";

        /// <summary>主程序的进程 Id(宿主据此核对管道服务端)。</summary>
        public const string Parent = "--parent";

        /// <summary>要启动的 shell 标识,只认 <see cref="AllowedShellIds" /> 里的几个。</summary>
        public const string Shell = "--shell";

        /// <summary>起始目录。</summary>
        public const string WorkingDirectory = "--cwd";

        /// <summary>初始列数。</summary>
        public const string Columns = "--cols";

        /// <summary>初始行数。</summary>
        public const string Rows = "--rows";

        /// <summary>一次性随机数,宿主在 Hello 里原样带回。</summary>
        public const string Nonce = "--nonce";
    }

    /// <summary>
    /// 宿主肯启动的 shell。宿主只收标识、自己解析可执行文件路径,<b>不执行主程序递来的任意命令行</b>:
    /// UAC 弹窗的「显示详细信息」里能看到完整命令行,用户看到的 <c>--shell pwsh</c> 就是将要以管理员身份运行的东西;
    /// 宿主也因此不会变成一个「点一次 UAC、跑任意程序」的通用提权器。
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedShellIds = ["pwsh", "powershell", "cmd"];

    /// <summary>帧类型。</summary>
    public enum FrameType : byte
    {
        /// <summary>宿主 → 主程序:负载 = [版本 1 字节][随机数 UTF-8]。</summary>
        Hello = 0x01,

        /// <summary>主程序 → 宿主:握手通过,可以启动 shell。无负载。</summary>
        Accept = 0x02,

        /// <summary>宿主 → 主程序:shell 已启动,负载 = shell 进程 Id(int32 小端)。</summary>
        Started = 0x03,

        /// <summary>宿主 → 主程序:shell 的输出字节。</summary>
        Output = 0x04,

        /// <summary>宿主 → 主程序:shell 已退出,负载 = 退出码(int32 小端)。此后宿主关管道退出。</summary>
        Exited = 0x05,

        /// <summary>宿主 → 主程序:启动失败,负载 = 英文原因(UTF-8)。此后宿主关管道退出。</summary>
        Failed = 0x06,

        /// <summary>主程序 → 宿主:用户输入字节,原样写进伪控制台。</summary>
        Input = 0x10,

        /// <summary>主程序 → 宿主:调整尺寸,负载 = 列(uint16 小端)+ 行(uint16 小端)。</summary>
        Resize = 0x11,

        /// <summary>主程序 → 宿主:关标签,终止整棵进程树后退出。无负载。</summary>
        Terminate = 0x12,
    }

    /// <summary>一帧。</summary>
    /// <param name="Type">帧类型。</param>
    /// <param name="Payload">负载(可能为空数组)。</param>
    public readonly record struct Frame(FrameType Type, byte[] Payload);

    /// <summary>
    /// 读一整帧。对端关闭(帧边界上读到 EOF)返回 <see langword="null" />;
    /// 帧读到一半断开、负载超限时抛 <see cref="InvalidDataException" />。
    /// </summary>
    public static async ValueTask<Frame?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[HeaderLength];
        int got = await ReadAtMostAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (got == 0)
        {
            return null;
        }
        if (got < HeaderLength)
        {
            throw new InvalidDataException("Elevated PTY pipe closed in the middle of a frame header.");
        }
        var type = (FrameType)header[0];
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length is < 0 or > MaxPayload)
        {
            throw new InvalidDataException($"Elevated PTY frame payload length {length} is out of range.");
        }
        byte[] payload = length == 0 ? [] : new byte[length];
        if (length > 0 && await ReadAtMostAsync(stream, payload, cancellationToken).ConfigureAwait(false) < length)
        {
            throw new InvalidDataException("Elevated PTY pipe closed in the middle of a frame payload.");
        }
        return new Frame(type, payload);
    }

    /// <summary>把一帧编成一段连续字节(帧头 + 负载),一次写出,不会和别的帧交错。</summary>
    public static byte[] Encode(FrameType type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload exceeds {MaxPayload} bytes.");
        }
        byte[] frame = new byte[HeaderLength + payload.Length];
        frame[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderLength));
        return frame;
    }

    /// <summary>Hello 帧的负载:[版本][随机数 UTF-8]。</summary>
    public static byte[] EncodeHello(string nonce)
    {
        byte[] text = Encoding.UTF8.GetBytes(nonce);
        byte[] payload = new byte[1 + text.Length];
        payload[0] = Version;
        text.CopyTo(payload, 1);
        return payload;
    }

    /// <summary>解析 Hello 负载;格式不对返回 false。</summary>
    public static bool TryDecodeHello(byte[] payload, out byte version, out byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length < 1)
        {
            version = 0;
            nonce = [];
            return false;
        }
        version = payload[0];
        nonce = payload[1..];
        return true;
    }

    /// <summary>int32 小端负载(Started 的进程 Id、Exited 的退出码)。</summary>
    public static byte[] EncodeInt32(int value)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, value);
        return payload;
    }

    /// <summary>解析 int32 小端负载;长度不对返回 false。</summary>
    public static bool TryDecodeInt32(byte[] payload, out int value)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length != 4)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt32LittleEndian(payload);
        return true;
    }

    /// <summary>Resize 负载:列 + 行,各 uint16 小端(钳制在 2–500,与 ConPTY 的接受范围一致)。</summary>
    public static byte[] EncodeResize(int columns, int rows)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)Math.Clamp(columns, 2, 500));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), (ushort)Math.Clamp(rows, 2, 500));
        return payload;
    }

    /// <summary>解析 Resize 负载;长度不对返回 false。</summary>
    public static bool TryDecodeResize(byte[] payload, out int columns, out int rows)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length != 4)
        {
            columns = rows = 0;
            return false;
        }
        columns = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        rows = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2));
        return true;
    }

    /// <summary>
    /// 按 Win32 规则(<c>CommandLineToArgvW</c> 的逆过程)给单个参数加引号;不含空白与引号的原样返回。
    /// 主程序拼宿主命令行、宿主拼 shell 命令行都用它。
    /// </summary>
    public static string QuoteArgument(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return value;
        }
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(ch);
                backslashes = 0;
            }
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// 宿主为白名单 shell 拼出最终命令行:与普通本地终端(<c>LocalShellCatalog</c>)同口径 ——
    /// PowerShell 两种都带 <c>-NoLogo</c>,pwsh 另外显式给 <c>-WorkingDirectory</c>(它不认进程的起始目录)。
    /// </summary>
    /// <param name="shellId">白名单里的 shell 标识。</param>
    /// <param name="executablePath">宿主解析出的可执行文件绝对路径。</param>
    /// <param name="workingDirectory">起始目录(已核实存在)。</param>
    /// <returns>交给 <c>CreateProcessW</c> 的命令行。</returns>
    public static string BuildShellCommandLine(string shellId, string executablePath, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(shellId);
        ArgumentNullException.ThrowIfNull(executablePath);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        string exe = QuoteArgument(executablePath);
        return shellId switch
        {
            "pwsh" => $"{exe} -NoLogo -WorkingDirectory {QuoteArgument(workingDirectory)}",
            "powershell" => $"{exe} -NoLogo",
            "cmd" => exe,
            _ => throw new ArgumentOutOfRangeException(nameof(shellId), shellId, "Shell is not allowed to run elevated."),
        };
    }

    /// <summary>
    /// 在<b>只有管理员写得了</b>的位置里找白名单 shell 的可执行文件;找不到返回 null。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 刻意<b>不看 PATH、不看 ComSpec</b>:提权进程的环境变量取自注册表里的用户配置,而 <c>HKCU\Environment</c>
    /// 普通权限的程序就能改 —— 谁往用户 PATH 里塞一个 pwsh.exe、或者把 ComSpec 指向别处,用户在 UAC 上点的「是」
    /// 就替它点了。所以只认 System32、Program Files 和受保护的 WindowsApps 包目录。
    /// </para>
    /// <para>
    /// Microsoft Store 版 PowerShell 的 WindowsApps 执行别名只是用户目录里的转发文件,不能作为提权目标;
    /// 这里按包全名找包内真实的 <c>pwsh.exe</c>(规则见 <see cref="LocateStorePowerShellPackages" />)。
    /// 主程序用同一个函数决定显示哪些提权入口;提权宿主另外还会列举系统盘的 WindowsApps(管理员一般列得动,
    /// 列不了时与主程序一样只看注册信息),所以换另一个管理员账号过 UAC 时也能找到同一个包,
    /// 不会出现「入口在、点了却说找不到」。
    /// </para>
    /// </remarks>
    /// <param name="shellId">白名单里的 shell 标识。</param>
    /// <returns>可执行文件的绝对路径;不在白名单或不在可信位置时为 null。</returns>
    public static string? ResolveTrustedShellPath(string shellId)
    {
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        switch (shellId)
        {
            case "cmd":
                return ExistingOrNull(Path.Combine(system32, "cmd.exe"));
            case "powershell":
                return ExistingOrNull(Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe"));
            case "pwsh":
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (string.IsNullOrEmpty(programFiles))
                {
                    return null;
                }
                string root = Path.Combine(programFiles, "PowerShell");
                if (ExistingOrNull(Path.Combine(root, "7", "pwsh.exe")) is { } stable)
                {
                    return stable;
                }
                try
                {
                    // 7-preview 或其它版本目录:按目录名倒序挑第一个有 pwsh.exe 的。
                    if (Directory.Exists(root)
                        && Directory.GetDirectories(root)
                                   .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                                   .Select(d => Path.Combine(d, "pwsh.exe"))
                                   .FirstOrDefault(File.Exists) is { } traditional)
                    {
                        return traditional;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // WindowsApps is a separate protected root; an unreadable traditional
                    // install must not hide a valid Store installation.
                }

                string windowsApps = Path.Combine(programFiles, "WindowsApps");
                return ResolveStorePowerShellPath(LocateStorePowerShellPackages(
                    windowsApps,
                    RegisteredPowerShellPackages.GetNames(),
                    EnumerateStagedPowerShellPackages(windowsApps),
                    RegisteredPowerShellPackages.GetInstallDirectory,
                    IsTrustedRelocatedPackage));
            default:
                return null;
        }

        static string? ExistingOrNull(string path) => File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Microsoft.PowerShell 包的一个候选位置:包全名、安装目录,以及它是否注册给了当前账号。
    /// 只暂存(staged)、没有注册给当前账号的包,当前账号直接启动会被拒绝(<c>CreateProcess</c> 报 5)。
    /// </summary>
    internal readonly record struct StorePowerShellPackage(string FullName, string Directory, bool Registered);

    private const string StorePackagePrefix = "Microsoft.PowerShell_";
    private const string StorePackageSuffix = "__8wekyb3d8bbwe";

    /// <summary>
    /// 列出 Microsoft.PowerShell 包可以信任的安装位置(还没检查 <c>pwsh.exe</c> 在不在)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 信任来自目录权限,而不是包注册信息:<c>%ProgramFiles%\WindowsApps</c> 下的包目录只有部署服务写得进去,
    /// 所以按包全名拼出来的路径可以直接用。注册信息只是让普通权限的进程知道该拼哪些名字 —— 它列举不了 WindowsApps。
    /// </para>
    /// <para>
    /// <paramref name="stagedNames" /> 是提权宿主自己列举 WindowsApps 得到的包名(管理员一般列得动,列不了时为空):用另一个管理员账号
    /// 过 UAC 时,宿主以那个账号运行,包未必注册给了它,只靠注册信息会出现「入口在、点了却说找不到」。
    /// 列举出来的包里还可能有商店下载好、等 PowerShell 全部退出才注册的新版本:它们标成未注册,
    /// 只在没有已注册的候选时才用(见 <see cref="ResolveStorePowerShellPath" />)。
    /// </para>
    /// <para>
    /// 装到其它盘(设置 → 存储 → 新内容的保存位置)的包在 <c>X:\WindowsApps\包全名</c>,只能经系统接口查到安装目录;
    /// 这类位置由 <paramref name="isTrustedRelocated" /> 再核验一次(布局、包来源、所有者),见 <see cref="IsTrustedRelocatedPackage" />。
    /// </para>
    /// </remarks>
    internal static IEnumerable<StorePowerShellPackage> LocateStorePowerShellPackages(
        string windowsAppsRoot,
        IEnumerable<string> registeredNames,
        IEnumerable<string> stagedNames,
        Func<string, string?> installDirectory,
        Func<string, string, bool> isTrustedRelocated)
    {
        ArgumentNullException.ThrowIfNull(windowsAppsRoot);
        string[] registered = [.. registeredNames.Where(IsStorePackageName)];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in registered)
        {
            if (seen.Add(name))
            {
                yield return new(name, Path.Combine(windowsAppsRoot, name), Registered: true);
            }
        }
        foreach (string name in stagedNames.Where(IsStorePackageName))
        {
            if (seen.Add(name))
            {
                yield return new(name, Path.Combine(windowsAppsRoot, name), Registered: false);
            }
        }

        foreach (string name in registered)
        {
            string? directory = installDirectory(name);
            if (directory is null)
            {
                continue;
            }
            directory = Path.TrimEndingDirectorySeparator(directory);
            if (!string.Equals(directory, Path.Combine(windowsAppsRoot, name), StringComparison.OrdinalIgnoreCase)
                && isTrustedRelocated(name, directory))
            {
                yield return new(name, directory, Registered: true);
            }
        }

        static bool IsStorePackageName(string name) =>
            name == Path.GetFileName(name)
            && name.StartsWith(StorePackagePrefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(StorePackageSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从候选包里挑出 Microsoft Store 版 PowerShell 的真实可执行文件:注册给当前账号的优先,
    /// 其次与系统架构一致的优先,最后版本高的优先。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 只接受固定包名、包发布者 family name、已识别的处理器架构和可解析的版本号,且目录名必须就是包全名;
    /// 不接受 WindowsApps 下的执行别名,也不把 PATH 当成可信来源。
    /// </para>
    /// <para>
    /// 注册与否必须排在版本前面:商店把新版本暂存进 WindowsApps 后,要等 PowerShell 全部退出才注册,
    /// 这期间提权宿主列举得到它、版本又更高,按版本挑会选中一个当前账号启动不了的包(<c>CreateProcess</c> 报 5)。
    /// </para>
    /// </remarks>
    internal static string? ResolveStorePowerShellPath(IEnumerable<StorePowerShellPackage> packages)
    {
        string preferredArchitecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            System.Runtime.InteropServices.Architecture.Arm => "arm",
            _ => string.Empty,
        };

        var candidates = new List<(string Executable, bool Registered, bool Native, Version Version)>();
        foreach (StorePowerShellPackage package in packages)
        {
            if (!string.Equals(Path.GetFileName(package.Directory), package.FullName, StringComparison.OrdinalIgnoreCase)
                || ParseStorePackageName(package.FullName) is not { } parsed)
            {
                continue;
            }
            string executable = Path.Combine(package.Directory, "pwsh.exe");
            try
            {
                if (File.Exists(executable))
                {
                    candidates.Add((executable,
                        package.Registered,
                        string.Equals(parsed.Architecture, preferredArchitecture, StringComparison.OrdinalIgnoreCase),
                        parsed.Version));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 读不了的候选跳过,不影响别的候选。
            }
        }

        return candidates
            .OrderByDescending(candidate => candidate.Registered)
            .ThenByDescending(candidate => candidate.Native)
            .ThenByDescending(candidate => candidate.Version)
            .Select(candidate => candidate.Executable)
            .FirstOrDefault();

        static (string Architecture, Version Version)? ParseStorePackageName(string name)
        {
            if (name.Length <= StorePackagePrefix.Length + StorePackageSuffix.Length
                || !name.StartsWith(StorePackagePrefix, StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(StorePackageSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            string package = name[StorePackagePrefix.Length..^StorePackageSuffix.Length];
            int separator = package.LastIndexOf('_');
            if (separator <= 0 || separator == package.Length - 1
                || !System.Version.TryParse(package[..separator], out Version? version))
            {
                return null;
            }

            string architecture = package[(separator + 1)..];
            return architecture is "x64" or "x86" or "arm64" or "arm"
                ? (architecture, version)
                : null;
        }
    }

    /// <summary>
    /// 装到其它盘的包目录是否形如 <c>X:\WindowsApps\包全名</c>:卷根下的 WindowsApps,目录名就是包全名。
    /// 网络路径与更深的目录一律不认。
    /// </summary>
    internal static bool IsRelocatedWindowsAppsLayout(string directory, string fullName)
    {
        directory = Path.TrimEndingDirectorySeparator(directory);
        if (!Path.IsPathFullyQualified(directory)
            || !string.Equals(Path.GetFileName(directory), fullName, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(directory) is not { } windowsApps
            || !string.Equals(Path.GetFileName(windowsApps), "WindowsApps", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(windowsApps) is not { } volume)
        {
            return false;
        }
        return volume.Length == 3 && char.IsAsciiLetter(volume[0]) && volume[1] == ':'
            && string.Equals(volume, Path.GetPathRoot(directory), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 装到其它盘的 PowerShell 包能不能当提权目标:布局是 <c>X:\WindowsApps\包全名</c>;包来自商店、系统或签名的侧载
    /// (开发者模式注册的松散目录不算,它可以指向任意位置);包目录与 <c>pwsh.exe</c> 的所有者是 SYSTEM、TrustedInstaller
    /// 或 Administrators(普通用户建的目录所有者是他自己,也改不成这几个)。
    /// </summary>
    private static bool IsTrustedRelocatedPackage(string fullName, string directory) =>
        IsRelocatedWindowsAppsLayout(directory, fullName)
        && RegisteredPowerShellPackages.HasDeployedOrigin(fullName)
        && RegisteredPowerShellPackages.IsOwnedByAdministrators(directory)
        && RegisteredPowerShellPackages.IsOwnedByAdministrators(Path.Combine(directory, "pwsh.exe"));

    /// <summary>提权宿主列举 WindowsApps 里的 Microsoft.PowerShell 包目录;普通权限的进程列举不了,直接返回空。</summary>
    private static string[] EnumerateStagedPowerShellPackages(string windowsAppsRoot)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            return [];
        }
        try
        {
            return [.. Directory.EnumerateDirectories(windowsAppsRoot, StorePackagePrefix + "*" + StorePackageSuffix)
                .Select(Path.GetFileName)
                .OfType<string>()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
    private static async ValueTask<int> ReadAtMostAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }
}
