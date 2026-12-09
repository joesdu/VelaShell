using System.Text;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Pty;

namespace VelaShell.Services;

/// <summary>本机可用的一种本地 shell(§12 P1-1)。CommandLine 含参数,直接交给 ConPTY 启动。</summary>
/// <param name="Id">shell 标识(pwsh / powershell / cmd / wsl / gitbash);管理员版本与普通版本同一个 Id。</param>
/// <param name="Name">显示名;管理员版本带「(管理员)」后缀。</param>
/// <param name="CommandLine">普通版本:交给 ConPTY 的完整命令行。管理员版本:提权宿主将要启动的可执行文件(仅供日志与诊断,宿主自己解析路径)。</param>
/// <param name="Elevated">以管理员身份运行(#854):经 UAC 拉起提权宿主,由 <c>ElevatedShellStream</c> 接入,而不是直接走 ConPTY。</param>
public sealed record LocalShellInfo(string Id, string Name, string CommandLine, bool Elevated = false);

/// <summary>解析后的本地 shell 启动计划:最终命令行、Win32 工作目录、附加环境变量,以及因不存在而回退的原配置目录。</summary>
public sealed record LocalShellLaunchPlan(
    string CommandLine,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? EnvironmentOverrides,
    string? MissingConfiguredDirectory);

/// <summary>设置页「默认本地 Shell」下拉的一项;Id 为空表示「自动(取首个探测到的)」。</summary>
public sealed record LocalShellChoice(string Id, string Name)
{
    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// 探测本机安装的 shell:PowerShell 7 / Windows PowerShell / CMD / WSL / Git Bash。
/// 只做文件存在性检查,构造命令注册表时同步调用足够便宜;非 Windows 返回空。
/// </summary>
public static class LocalShellCatalog
{
    /// <summary>探测本机已安装的 shell 并返回其列表;非 Windows 平台返回空列表。</summary>
    public static IReadOnlyList<LocalShellInfo> DetectShells()
    {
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
    /// 配置的本机目录不存在时自动回退到用户主目录,并通过 <see cref="LocalShellLaunchPlan.MissingConfiguredDirectory" /> 回报。
    /// </summary>
    public static LocalShellLaunchPlan BuildLaunchPlan(
        LocalShellInfo shell,
        TerminalBehaviorOptions? behavior,
        string? explicitWorkingDirectory = null,
        Func<string, bool>? directoryExists = null,
        string? homeDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        string home = Path.TrimEndingDirectorySeparator(
            string.IsNullOrWhiteSpace(homeDirectory) ? UserPathResolver.Home : homeDirectory.Trim());
        Func<string, bool> exists = directoryExists ?? Directory.Exists;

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
