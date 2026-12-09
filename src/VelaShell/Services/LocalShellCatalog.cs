using System.Text;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Pty;

namespace VelaShell.Services;

/// <summary>本机可用的一种本地 shell(§12 P1-1)。</summary>
/// <param name="Id">
/// shell 标识。Windows:pwsh / powershell / cmd / wsl / gitbash;Linux / macOS:可执行文件名(zsh / bash / fish / pwsh / nu …)。
/// pwsh 在各平台上同名,从别的机器同步来的「默认本地 Shell」照样认得。管理员版本与普通版本同一个 Id。
/// </param>
/// <param name="Name">显示名;管理员版本带「(管理员)」后缀。</param>
/// <param name="CommandLine">
/// Windows 普通版本:交给 ConPTY 的完整命令行。Windows 管理员版本:提权宿主将要启动的可执行文件(仅供日志与诊断,宿主自己解析路径)。
/// Linux / macOS:shell 可执行文件的绝对路径,不含参数(参数由 <see cref="LocalShellCatalog.BuildLaunchPlan" /> 给出)。
/// </param>
/// <param name="Elevated">以管理员身份运行(#854,仅 Windows):经 UAC 拉起提权宿主,由 <c>ElevatedShellStream</c> 接入,而不是直接走 ConPTY。</param>
public sealed record LocalShellInfo(string Id, string Name, string CommandLine, bool Elevated = false);

/// <summary>解析后的本地 shell 启动计划:最终命令行、工作目录、附加环境变量,以及因不存在而回退的原配置目录。</summary>
/// <param name="CommandLine">Windows:交给 ConPTY 的完整命令行。Linux / macOS:shell 可执行文件的绝对路径。</param>
/// <param name="WorkingDirectory">起始目录(已核实存在,或者回退后的用户主目录)。</param>
/// <param name="EnvironmentOverrides">在本进程环境之上追加/覆盖的变量;null = 原样继承。</param>
/// <param name="MissingConfiguredDirectory">配置的目录不存在而回退时的原值;没回退为 null。</param>
/// <param name="Arguments">Linux / macOS:shell 的参数(不含 argv[0]);Windows 为 null(参数已在命令行里)。</param>
public sealed record LocalShellLaunchPlan(
    string CommandLine,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? EnvironmentOverrides,
    string? MissingConfiguredDirectory,
    IReadOnlyList<string>? Arguments = null);

/// <summary>设置页「默认本地 Shell」下拉的一项;Id 为空表示「自动(取首个探测到的)」。</summary>
public sealed record LocalShellChoice(string Id, string Name)
{
    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// 探测本机安装的 shell。Windows:PowerShell 7 / Windows PowerShell / CMD / WSL / Git Bash;
/// Linux / macOS:用户的登录 shell 排第一,其后是装了的 zsh / bash / fish / PowerShell / Nushell。
/// 只做文件存在性检查(外加一次用户数据库查询),构造命令注册表时同步调用足够便宜;其它系统返回空。
/// </summary>
public static class LocalShellCatalog
{
    /// <summary>Linux / macOS 上除登录 shell 之外列出的 shell,按菜单里的顺序:可执行文件名与显示名。</summary>
    private static readonly (string Id, string Name)[] UnixShells =
    [
        ("zsh", "Zsh"),
        ("bash", "Bash"),
        ("fish", "Fish"),
        ("pwsh", "PowerShell"),
        ("nu", "Nushell"),
    ];

    /// <summary>
    /// 登录 shell 是这些时显示名照样取下表;它们不在 <see cref="UnixShells" /> 里,只是登录 shell 恰好是它们时才列出来。
    /// </summary>
    private static readonly (string Id, string Name)[] OtherUnixShellNames =
    [
        ("sh", "sh"), ("dash", "Dash"), ("ksh", "Ksh"), ("mksh", "Mksh"), ("tcsh", "Tcsh"), ("csh", "Csh"),
        ("xonsh", "Xonsh"), ("elvish", "Elvish"),
    ];

    /// <summary>认得 <c>-l</c>(登录 shell)这个参数的 shell。别的登录 shell 不带参数启动(交互但非登录)。</summary>
    private static readonly HashSet<string> LoginFlagShells = new(StringComparer.Ordinal)
    {
        "zsh", "bash", "fish", "pwsh", "nu", "sh", "dash", "ksh", "mksh", "tcsh", "csh", "xonsh", "elvish",
    };

    /// <summary>用户数据库里表示「不许登录」的 shell:这种账户不给登录 shell 那一项。</summary>
    private static readonly HashSet<string> NonInteractiveShells = new(StringComparer.Ordinal)
    {
        "nologin", "false", "true", "git-shell", "sync", "shutdown", "halt",
    };

    /// <summary>
    /// <c>/etc/shells</c> 里没登记时,再去这些目录找 <see cref="UnixShells" />:Homebrew(Apple 芯片 / Intel)、
    /// 手动安装、发行版包、Snap。从 Finder 或桌面启动的程序 PATH 里没有前几个,不能靠 PATH 找。
    /// </summary>
    private static readonly string[] UnixShellDirectories = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", "/snap/bin"];

    /// <summary>探测本机已安装的 shell 并返回其列表;不是 Windows / Linux / macOS 时返回空列表。</summary>
    public static IReadOnlyList<LocalShellInfo> DetectShells()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return DetectUnixShells(UnixUserShell.LoginShell(), ReadEtcShells(), File.Exists);
        }
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }
        var shells = new List<LocalShellInfo>();
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

        // PowerShell 7(pwsh)优先于 Windows PowerShell;都装了就都给。
        if (FindOnPath("pwsh.exe") is { } pwsh)
        {
            shells.Add(new("pwsh", "PowerShell", Quote(pwsh) + " -NoLogo"));
        }
        string windowsPowerShell = Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(windowsPowerShell))
        {
            shells.Add(new("powershell", "Windows PowerShell", Quote(windowsPowerShell) + " -NoLogo"));
        }
        string cmd = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(system32, "cmd.exe");
        if (File.Exists(cmd))
        {
            shells.Add(new("cmd", Strings.Get("Shell_Cmd"), Quote(cmd)));
        }
        string wsl = Path.Combine(system32, "wsl.exe");
        if (File.Exists(wsl))
        {
            shells.Add(new("wsl", "WSL", Quote(wsl)));
        }
        if (FindGitBash() is { } gitBash)
        {
            shells.Add(new("gitbash", "Git Bash", Quote(gitBash) + " --login -i"));
        }
        return shells;
    }

    /// <summary>
    /// Linux / macOS 的 shell 列表:登录 shell 排第一(「自动」取的就是它,和系统终端打开的是同一个),
    /// 其后按 <see cref="UnixShells" /> 的顺序列出装了的那几个,每种只列一次。
    /// </summary>
    /// <remarks>
    /// 位置先认 <c>/etc/shells</c>(管理员登记过的才算正式 shell),没登记的再到 <see cref="UnixShellDirectories" /> 里找 ——
    /// Homebrew 装的 fish、pwsh 一般不在 <c>/etc/shells</c> 里。sh / dash / csh 之类只在它就是登录 shell 时出现,免得菜单被一长串老 shell 占满。
    /// 一个都没有时退回 <c>/bin/sh</c>,保证本地终端至少能开。
    /// </remarks>
    /// <param name="loginShell">用户数据库里的登录 shell(<see cref="UnixUserShell.LoginShell" />);查不到为 null。</param>
    /// <param name="etcShells"><c>/etc/shells</c> 的内容行(注释、空行由这里过滤)。</param>
    /// <param name="fileExists">文件存在性判断;测试替换。</param>
    internal static IReadOnlyList<LocalShellInfo> DetectUnixShells(
        string? loginShell,
        IEnumerable<string> etcShells,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(etcShells);
        ArgumentNullException.ThrowIfNull(fileExists);
        var shells = new List<LocalShellInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (loginShell?.Trim() is { Length: > 1 } login
            && login.StartsWith('/')
            && UnixShellId(login) is { Length: > 0 } loginId
            && !NonInteractiveShells.Contains(loginId)
            && fileExists(login))
        {
            shells.Add(new(loginId, UnixShellName(loginId), login));
            seen.Add(loginId);
        }

        string[] listed =
        [
            .. etcShells
                .Select(line => line.Trim())
                .Where(line => line.StartsWith('/') && !line.Contains(' ', StringComparison.Ordinal)),
        ];
        foreach ((string id, string name) in UnixShells)
        {
            if (seen.Contains(id))
            {
                continue;
            }
            string? path = listed.FirstOrDefault(candidate => UnixShellId(candidate) == id && fileExists(candidate))
                ?? UnixShellDirectories.Select(dir => dir + "/" + id).FirstOrDefault(fileExists);
            if (path is not null)
            {
                shells.Add(new(id, name, path));
                seen.Add(id);
            }
        }

        if (shells.Count == 0 && fileExists("/bin/sh"))
        {
            shells.Add(new("sh", UnixShellName("sh"), "/bin/sh"));
        }
        return shells;
    }

    /// <summary>shell 的 Id:可执行文件名(<c>/usr/bin/zsh</c> → <c>zsh</c>)。</summary>
    private static string UnixShellId(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string UnixShellName(string id) =>
        UnixShells.Concat(OtherUnixShellNames).FirstOrDefault(s => s.Id == id).Name ?? id;

    /// <summary><c>/etc/shells</c> 的内容行;读不到(没有这个文件、没有权限)时为空。</summary>
    private static string[] ReadEtcShells()
    {
        try
        {
            return File.ReadAllLines("/etc/shells");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// 普通 shell 里能以管理员身份运行的那几个(#854),顺序与普通列表一致。
    /// </summary>
    /// <remarks>
    /// 只有 PowerShell 7 / Windows PowerShell / CMD,而且要求可执行文件在只有管理员写得了的位置
    /// (System32、Program Files、商店版 PowerShell 受保护的 WindowsApps 包目录;判定与提权宿主是同一个函数,
    /// 见 <see cref="ElevatedShellSupport.ResolveTrustedShellPath" />)——
    /// 装在用户目录里的 pwsh 没有管理员入口,免得出现「入口在、点了宿主却拒绝启动」。
    /// 「此刻能不能用」(商店版、策略、是否已经是管理员、宿主在不在)不在这里判,由调用方按 <see cref="ElevatedAvailability" /> 决定要不要调用。
    /// </remarks>
    /// <param name="shells">普通 shell 列表(<see cref="DetectShells" /> 的结果)。</param>
    /// <param name="resolveTrustedPath">可信路径解析;测试替换,默认走提权宿主同一份解析。</param>
    /// <returns>管理员版本的 shell。</returns>
    public static IReadOnlyList<LocalShellInfo> ElevatedVariants(
        IReadOnlyList<LocalShellInfo> shells,
        Func<string, string?>? resolveTrustedPath = null)
    {
        ArgumentNullException.ThrowIfNull(shells);
        resolveTrustedPath ??= ElevatedShellSupport.ResolveTrustedShellPath;
        var variants = new List<LocalShellInfo>();
        foreach (LocalShellInfo shell in shells)
        {
            if (!shell.Elevated
                && ElevatedShellSupport.ElevatableShellIds.Contains(shell.Id)
                && resolveTrustedPath(shell.Id) is { } path)
            {
                variants.Add(new(shell.Id, Strings.Format("LocalShell_ElevatedName", shell.Name), path, Elevated: true));
            }
        }
        return variants;
    }

    /// <summary>
    /// 「以管理员身份打开本地终端」此刻能不能用(#854)。主程序里所有管理员入口都经这里判断:
    /// 商店版(MSIX 包身份,<see cref="AppPackaging.IsPackaged" />)一律 <see cref="ElevatedShellAvailability.PackagedApp" />,
    /// 入口、设置开关与布局还原全部不出现 —— 和商店版关闭应用内自更新是同一个判据。
    /// </summary>
    /// <param name="isPackagedApp">包身份;测试替换,默认取 <see cref="AppPackaging.IsPackaged" />。</param>
    public static ElevatedShellAvailability ElevatedAvailability(bool? isPackagedApp = null) =>
        ElevatedShellSupport.GetAvailability(isPackagedApp ?? AppPackaging.IsPackaged);

    /// <summary>按设置里的首选 Id 挑选默认本地 shell;未配置或本机未安装该项时回退到首个可用项。</summary>
    public static LocalShellInfo? ResolveDefaultShell(IReadOnlyList<LocalShellInfo> shells, string? configuredId)
    {
        ArgumentNullException.ThrowIfNull(shells);
        if (shells.Count == 0)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(configuredId) &&
            shells.FirstOrDefault(s => string.Equals(s.Id, configuredId.Trim(), StringComparison.OrdinalIgnoreCase)) is { } matched)
        {
            return matched;
        }
        return shells[0];
    }

    /// <summary>
    /// 结合设置与显式覆盖目录生成启动计划:
    /// Windows shell 解析到绝对目录(pwsh 同步追加 -WorkingDirectory,Git Bash 注入 CHERE_INVOKING=1);
    /// WSL 默认追加 <c>--cd ~</c> 进入 Linux 家目录,避免落入 /mnt/c 或 System32。
    /// Linux / macOS 见 <see cref="BuildUnixLaunchPlan" />。
    /// 配置的本机目录不存在时自动回退到用户主目录,并通过 <see cref="LocalShellLaunchPlan.MissingConfiguredDirectory" /> 回报。
    /// </summary>
    /// <param name="shell">要启动的 shell。</param>
    /// <param name="behavior">终端设置(启动目录)。</param>
    /// <param name="explicitWorkingDirectory">显式起始目录(「在此处打开本地终端」),压过设置。</param>
    /// <param name="directoryExists">目录存在性判断;测试替换。</param>
    /// <param name="homeDirectory">用户主目录;测试替换。</param>
    /// <param name="unix">按 Linux / macOS 的规则生成;默认取当前系统。测试替换。</param>
    /// <param name="environment">读本进程环境变量(决定要不要补 LANG);测试替换。</param>
    public static LocalShellLaunchPlan BuildLaunchPlan(
        LocalShellInfo shell,
        TerminalBehaviorOptions? behavior,
        string? explicitWorkingDirectory = null,
        Func<string, bool>? directoryExists = null,
        string? homeDirectory = null,
        bool? unix = null,
        Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        Func<string, bool> exists = directoryExists ?? Directory.Exists;
        if (unix ?? !OperatingSystem.IsWindows())
        {
            return BuildUnixLaunchPlan(shell, behavior, explicitWorkingDirectory, exists,
                string.IsNullOrWhiteSpace(homeDirectory) ? UserPathResolver.Home : homeDirectory.Trim(),
                environment ?? Environment.GetEnvironmentVariable,
                macOS: OperatingSystem.IsMacOS());
        }
        string home = Path.TrimEndingDirectorySeparator(
            string.IsNullOrWhiteSpace(homeDirectory) ? UserPathResolver.Home : homeDirectory.Trim());

        if (string.Equals(shell.Id, "wsl", StringComparison.OrdinalIgnoreCase))
        {
            return BuildWslLaunchPlan(shell, behavior, explicitWorkingDirectory, home, exists);
        }

        string raw = (explicitWorkingDirectory ?? behavior?.LocalShellStartupDirectory)?.Trim() ?? string.Empty;
        string workingDirectory = home;
        string? missingDir = null;
        if (raw.Length > 0)
        {
            string expanded = ExpandEnvVars(raw);
            string resolved = Path.TrimEndingDirectorySeparator(ResolveAgainstHome(expanded, home));
            if (exists(resolved))
            {
                workingDirectory = resolved;
            }
            else
            {
                missingDir = resolved;
            }
        }

        string commandLine = shell.CommandLine;
        IReadOnlyDictionary<string, string>? envOverrides = null;
        if (string.Equals(shell.Id, "pwsh", StringComparison.OrdinalIgnoreCase) &&
            !commandLine.Contains("-WorkingDirectory", StringComparison.OrdinalIgnoreCase))
        {
            commandLine = $"{commandLine} -WorkingDirectory {QuoteWin32Argument(workingDirectory)}";
        }
        else if (string.Equals(shell.Id, "gitbash", StringComparison.OrdinalIgnoreCase))
        {
            envOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["CHERE_INVOKING"] = "1"
            };
        }

        return new(commandLine, workingDirectory, envOverrides, missingDir);
    }

    /// <summary>
    /// Linux / macOS 的启动计划:shell 以登录 shell 启动(<c>-l</c>),起始目录交给 PTY 层切过去,并补上终端身份的环境变量。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>登录 shell</b>:从 Finder 或桌面启动器打开的程序拿到的 PATH 只有系统目录,Homebrew、<c>~/.local/bin</c> 这些
    /// 要靠登录 shell 读 <c>/etc/zprofile</c>、<c>~/.profile</c> 之类才加进来 —— macOS 的「终端」默认也是登录 shell。
    /// </para>
    /// <para>
    /// <b>起始目录</b>:绝对路径、<c>~</c>、<c>~/…</c>,其余按相对主目录处理。Windows 形式的路径(<c>D:\work</c>、<c>\\server\share</c>)
    /// 是从另一台 Windows 机器同步来的设置,在这里没有意义,当作没配,也不提示 —— 否则每开一个本地终端都弹一次「目录不存在」。
    /// </para>
    /// <para>
    /// <b>环境变量</b>:<c>TERM=xterm-256color</c>(与本地标签的终端类型一致)、<c>COLORTERM=truecolor</c>(VT 引擎支持 24 位色)、
    /// <c>TERM_PROGRAM=VelaShell</c>。LANG / LC_ALL / LC_CTYPE 一个都没有时(从 Finder 启动的 macOS 程序就是这样)补一个 UTF-8 的 LANG,
    /// 不然 shell 与程序按 C 区域设置把中文当成乱码字节:macOS 用 <c>en_US.UTF-8</c>,Linux 用 <c>C.UTF-8</c>(各自一定有的那个)。
    /// </para>
    /// </remarks>
    private static LocalShellLaunchPlan BuildUnixLaunchPlan(
        LocalShellInfo shell,
        TerminalBehaviorOptions? behavior,
        string? explicitWorkingDirectory,
        Func<string, bool> exists,
        string home,
        Func<string, string?> environment,
        bool macOS)
    {
        home = TrimUnixDirectory(home);
        string raw = (explicitWorkingDirectory ?? behavior?.LocalShellStartupDirectory)?.Trim() ?? string.Empty;
        string workingDirectory = home;
        string? missingDir = null;
        if (raw.Length > 0 && !IsWindowsStylePath(raw))
        {
            string resolved = raw switch
            {
                "~" => home,
                _ when raw.StartsWith("~/", StringComparison.Ordinal) => home + "/" + raw[2..].TrimStart('/'),
                _ when raw.StartsWith('/') => raw,
                _ => home + "/" + raw,
            };
            resolved = TrimUnixDirectory(resolved);
            if (exists(resolved))
            {
                workingDirectory = resolved;
            }
            else
            {
                missingDir = resolved;
            }
        }

        string id = shell.Id;
        IReadOnlyList<string> arguments = LoginFlagShells.Contains(id) ? ["-l"] : [];
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
            ["TERM_PROGRAM"] = "VelaShell",
        };
        if (string.IsNullOrEmpty(environment("LC_ALL"))
            && string.IsNullOrEmpty(environment("LC_CTYPE"))
            && string.IsNullOrEmpty(environment("LANG")))
        {
            env["LANG"] = macOS ? "en_US.UTF-8" : "C.UTF-8";
        }
        return new(shell.CommandLine, workingDirectory, env, missingDir, arguments);

        // 去掉末尾的斜杠,根目录 "/" 保留。
        static string TrimUnixDirectory(string path)
        {
            string trimmed = path.TrimEnd('/');
            return trimmed.Length == 0 && path.Length > 0 ? "/" : trimmed;
        }

        // D:\work、D:/work、\\server\share、%USERPROFILE%\code
        static bool IsWindowsStylePath(string path) =>
            (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith('%');
    }

    private static LocalShellLaunchPlan BuildWslLaunchPlan(
        LocalShellInfo shell,
        TerminalBehaviorOptions? behavior,
        string? explicitWorkingDirectory,
        string home,
        Func<string, bool> exists)
    {
        string raw = (explicitWorkingDirectory ?? behavior?.WslStartupDirectory)?.Trim() ?? string.Empty;
        string commandLine = shell.CommandLine;
        if (commandLine.Contains("--cd", StringComparison.Ordinal))
        {
            return new(commandLine, home, null, null);
        }

        // wsl.exe --cd 只认三种取值:恰好 "~"、"/" 开头的 Linux 绝对路径、Windows 绝对路径;
        // 且目标不存在时直接报错退出(标签一开就断)。所以:
        //  - "~" / 留空 → --cd ~
        //  - Linux 路径("/…" 或 "~/…")→ 先 --cd ~ 落到家目录,再由 sh 尝试 cd 过去并 exec 用户的登录 shell;
        //    目录不存在时 sh 自己打印一行错误,终端留在家目录里照常可用。
        //  - Windows 路径 → 解析存在后 --cd "<dir>",不存在则回退 ~ 并回报。
        string linuxPath = raw.Replace('\\', '/');
        if (raw.Length == 0 || raw == "~")
        {
            return new($"{commandLine} --cd ~", home, null, null);
        }
        if (raw.StartsWith('/') || linuxPath.StartsWith("~/", StringComparison.Ordinal))
        {
            string target = raw.StartsWith('/') ? QuoteShellLiteral(raw) : "\"$HOME\"/" + QuoteShellLiteral(linuxPath[2..]);
            string script = $"cd -- {target}; exec \"${{SHELL:-/bin/sh}}\" -l";
            return new($"{commandLine} --cd ~ -e sh -c {QuoteWin32Argument(script)}", home, null, null);
        }

        string resolvedWin = Path.TrimEndingDirectorySeparator(ResolveAgainstHome(ExpandEnvVars(raw), home));
        return exists(resolvedWin)
            ? new($"{commandLine} --cd {QuoteWin32Argument(resolvedWin)}", home, null, null)
            : new($"{commandLine} --cd ~", home, null, resolvedWin);
    }

    private static string ExpandEnvVars(string value) =>
        value.Contains('%') ? Environment.ExpandEnvironmentVariables(value) : value;

    private static string ResolveAgainstHome(string configured, string home)
    {
        if (configured == "~")
        {
            return home;
        }
        if (configured.StartsWith("~/", StringComparison.Ordinal) ||
            configured.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.GetFullPath(Path.Combine(home, configured[2..].TrimStart('/', '\\')));
        }
        return Path.IsPathRooted(configured)
            ? UserPathResolver.Resolve(configured, home)
            : Path.GetFullPath(Path.Combine(home, configured.TrimStart('/', '\\')));
    }

    /// <summary>POSIX sh 单引号字面量:内部的 ' 换成 '\'' 。</summary>
    private static string QuoteShellLiteral(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static string QuoteWin32Argument(string value)
    {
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

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    private static string? FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // PATH 里的非法片段,跳过。
            }
        }
        return null;
    }

    private static string? FindGitBash()
    {
        string?[] roots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        ];
        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }
            string candidate = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Git 在 PATH 时,git.exe 兄弟目录里找 bash
        if (FindOnPath("git.exe") is { } git)
        {
            string? gitRoot = Path.GetDirectoryName(Path.GetDirectoryName(git));
            if (gitRoot is null)
            {
                return null;
            }
            string candidate = Path.Combine(gitRoot, "bin", "bash.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
