using System.Globalization;
using System.Text;

namespace VelaShell.Core.Ssh;

/// <summary>目录补全面向的 shell 语法族(决定引号、路径分隔符与安全白名单)。</summary>
public enum DirectoryCompletionShell
{
    /// <summary>未知 shell:采取最严格白名单,不做任何特殊字符转义。</summary>
    Unknown = 0,

    /// <summary>bash / zsh / dash / ash / ksh 等 POSIX shell。</summary>
    Posix,

    /// <summary>fish shell(单引号内 <c>\</c> 也是转义符)。</summary>
    Fish,

    /// <summary>PowerShell(Windows PowerShell / pwsh)。</summary>
    PowerShell,

    /// <summary>Windows cmd.exe。</summary>
    Cmd,

    /// <summary>Windows OpenSSH 远端(分不清 cmd 还是 PowerShell,只取两者安全交集)。</summary>
    WindowsRemote,
}

/// <summary>用户当前路径参数所处的引号状态。</summary>
public enum DirectoryQuoteStyle
{
    /// <summary>无引号。</summary>
    None = 0,

    /// <summary>处于未闭合的单引号内。</summary>
    Single,

    /// <summary>处于未闭合的双引号内。</summary>
    Double,
}

/// <summary>解析出的一次 <c>cd</c> 目录补全上下文。</summary>
/// <param name="CommandPrefix">路径参数之前保留原样的命令前缀(如 <c>"cd "</c>、<c>"cd -P "</c>、<c>"cd /d "</c>)。</param>
/// <param name="TypedArgument">用户已键入的原始路径参数文本。</param>
/// <param name="TargetDirectory">需要枚举子目录的目标父目录(已解析相对路径,可能为 <c>~</c> 或 <c>~/...</c>)。</param>
/// <param name="UsesTildeHome">目标目录是否基于 <c>~</c> 家目录(只在无引号且非 cmd 时为 true)。</param>
/// <param name="Prefix">在 <paramref name="TargetDirectory" /> 下待匹配的子目录名前缀(已去引号/反转义)。</param>
/// <param name="DisplayParentPrefix">拼接候选命令时,保留在目录名前面的已键入父路径前缀(如 <c>"/var/"</c>、<c>"\"my dir/"</c>、<c>""</c>)。</param>
/// <param name="QuoteStyle">当前参数末尾所处的引号状态。</param>
/// <param name="PathSeparator">续写路径时使用的分隔符(<c>'/'</c> 或 <c>'\\'</c>)。</param>
/// <param name="IsAbsolutePath">用户输入的是否为绝对路径(不依赖当前工作目录)。</param>
/// <param name="IsFirstSegment">当前补全的是否为第一个路径段(用来防前导 <c>-</c> 被当成 <c>cd</c> 选项)。</param>
public readonly record struct DirectoryCompletionQuery(
    string CommandPrefix,
    string TypedArgument,
    string TargetDirectory,
    bool UsesTildeHome,
    string Prefix,
    string DisplayParentPrefix,
    DirectoryQuoteStyle QuoteStyle,
    char PathSeparator,
    bool IsAbsolutePath,
    bool IsFirstSegment);

/// <summary>
/// 终端 <c>cd</c> 命令行解析、安全名称白名单编码与目录变更/会话切换命令识别。
/// </summary>
/// <remarks>
/// 目录名来自不可信文件系统(第三方仓库、共享 <c>/tmp</c>),写入命令行坚持<b>白名单优先(Fail-Closed)</b>:
/// 凡是目标 shell 可能重新解释为命令、展开、通配或视觉欺骗的名称,一律返回 <see langword="null" /> 跳过,
/// 留给 shell 自己的 Tab 补全处理。
/// </remarks>
public static class DirectoryCompletionParser
{
    private static readonly HashSet<string> MutatingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkdir", "rmdir", "mv", "rm", "cp", "ln", "tar", "unzip", "zip", "7z", "7za", "7zz",
        "md", "rd", "ren", "rename", "del", "move", "copy", "xcopy", "robocopy",
        "new-item", "ni", "remove-item", "ri", "move-item", "mi", "copy-item", "rename-item", "rni",
    };

    private static readonly HashSet<string> SessionSwitchingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ssh", "sftp", "ftp", "telnet", "su", "sudo", "doas", "dzdo",
        "docker", "podman", "kubectl", "oc", "crictl", "nerdctl", "lxc", "incus", "vagrant",
        "tmux", "screen", "byobu", "zellij", "wsl", "wsl.exe", "exec",
        "bash", "zsh", "fish", "sh", "dash", "ash", "ksh", "mksh", "csh", "tcsh", "nu",
        "pwsh", "pwsh.exe", "powershell", "powershell.exe", "cmd", "cmd.exe",
        "python", "python3", "ipython", "node", "irb", "pry", "lua", "ghci",
        "mysql", "mariadb", "psql", "sqlite3", "redis-cli", "mongosh", "mongo",
        "vim", "nvim", "vi", "nano", "emacs", "less", "more", "man", "top", "htop", "btop",
    };

    /// <summary>从 <see cref="RemoteShellKind" /> 映射到补全语法族。</summary>
    public static DirectoryCompletionShell FromRemoteShell(RemoteShellKind kind) => kind switch
    {
        RemoteShellKind.Bash or RemoteShellKind.Zsh or RemoteShellKind.PosixSh => DirectoryCompletionShell.Posix,
        RemoteShellKind.Fish => DirectoryCompletionShell.Fish,
        RemoteShellKind.NonPosix => DirectoryCompletionShell.WindowsRemote,
        _ => DirectoryCompletionShell.Unknown,
    };

    /// <summary>从本地 shell 标识(<c>LocalShellInfo.Id</c>)映射到补全语法族。</summary>
    public static DirectoryCompletionShell FromLocalShellId(string? shellId)
    {
        if (string.IsNullOrWhiteSpace(shellId))
        {
            return DirectoryCompletionShell.Unknown;
        }
        return shellId.ToLowerInvariant() switch
        {
            "pwsh" or "powershell" => DirectoryCompletionShell.PowerShell,
            "cmd" => DirectoryCompletionShell.Cmd,
            "bash" or "zsh" or "sh" or "dash" or "ash" or "ksh" or "mksh" or "gitbash" => DirectoryCompletionShell.Posix,
            "fish" => DirectoryCompletionShell.Fish,
            _ => DirectoryCompletionShell.Unknown,
        };
    }

    /// <summary>
    /// 尝试把当前命令行解析为一次 <c>cd</c> 目录补全查询。
    /// </summary>
    /// <param name="input">当前确定态命令行文本。</param>
    /// <param name="currentWorkingDirectory">shell 最近上报并确认新鲜的工作目录;null 表示未知(此时仅允许绝对路径与 <c>~</c>)。</param>
    /// <param name="shell">当前 shell 语法族。</param>
    /// <param name="isWindowsFileSystem">目标文件系统是否使用 Windows 盘符路径(本地 Windows shell 或 Windows OpenSSH 远端)。</param>
    /// <param name="query">解析成功时输出查询上下文。</param>
    public static bool TryParse(
        string input,
        string? currentWorkingDirectory,
        DirectoryCompletionShell shell,
        bool isWindowsFileSystem,
        out DirectoryCompletionQuery query)
    {
        query = default;
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        int pos = 0;
        while (pos < input.Length && input[pos] == ' ')
        {
            pos++;
        }

        // 只匹配独立命令 cd(PowerShell/cmd 不区分大小写,POSIX/Fish/Unknown 区分小写 cd)。
        bool ignoreCommandCase = shell is DirectoryCompletionShell.PowerShell or DirectoryCompletionShell.Cmd or DirectoryCompletionShell.WindowsRemote;
        if (input.Length - pos < 3
            || !input.AsSpan(pos, 2).Equals("cd", ignoreCommandCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || input[pos + 2] != ' ')
        {
            return false;
        }

        pos += 2;
        while (pos < input.Length && input[pos] == ' ')
        {
            pos++;
        }

        // 跳过合法的 cd 选项(如 POSIX 的 -L / -P / --,cmd 的 /d),不把选项当目录。
        bool optionsStopped = false;
        while (!optionsStopped && pos < input.Length)
        {
            if (TryConsumeOption(input, pos, shell, out int nextPos, out bool endOfOptions))
            {
                pos = nextPos;
                optionsStopped = endOfOptions;
                continue;
            }
            break;
        }

        string commandPrefix = input[..pos];
        string typedArg = input[pos..];

        // 裸 "-" 或 "-N" 是返回上一目录/目录栈,不做目录补全。
        if (!optionsStopped && (typedArg == "-" || (typedArg.Length >= 2 && typedArg[0] == '-' && char.IsAsciiDigit(typedArg[1]))))
        {
            return false;
        }

        // 逐字符解析参数,跟踪引号/转义,遇到未加引号的元字符、命令分隔符或第二个参数立即放弃。
        bool allowBackslashEscape = shell is DirectoryCompletionShell.Posix or DirectoryCompletionShell.Fish;
        var decoded = new StringBuilder(typedArg.Length);
        var quote = DirectoryQuoteStyle.None;
        bool hadAnyQuote = false;
        bool tildeEligible = typedArg.StartsWith('~') && shell != DirectoryCompletionShell.Cmd;

        int lastSepDecodedIndex = -1;
        int lastSepRawEndIndex = -1;

        for (int i = 0; i < typedArg.Length; i++)
        {
            char c = typedArg[i];
            if (c < 0x20 || c == 0x7F)
            {
                return false;
            }

            if (quote == DirectoryQuoteStyle.None)
            {
                if (c == ' ' || c == '\t')
                {
                    // 出现未转义/未加引号的空白 → 已经是第二个参数或尾随空格,不补全。
                    return false;
                }
                if (c is ';' or '&' or '|' or '<' or '>' or '`' or '(' or ')' or '{' or '}' or '\n' or '\r')
                {
                    return false;
                }
                if (c == '\'' && shell != DirectoryCompletionShell.Cmd)
                {
                    quote = DirectoryQuoteStyle.Single;
                    hadAnyQuote = true;
                    continue;
                }
                if (c == '"')
                {
                    quote = DirectoryQuoteStyle.Double;
                    hadAnyQuote = true;
                    continue;
                }
                if (c == '\\' && allowBackslashEscape)
                {
                    if (i + 1 >= typedArg.Length)
                    {
                        // 末尾悬空反斜杠:等待用户敲完下一个字符,不贸然补全。
                        return false;
                    }
                    char escaped = typedArg[++i];
                    if (escaped < 0x20 || escaped == 0x7F)
                    {
                        return false;
                    }
                    decoded.Append(escaped);
                    if (escaped == '/')
                    {
                        lastSepDecodedIndex = decoded.Length - 1;
                        lastSepRawEndIndex = i + 1;
                    }
                    continue;
                }
                decoded.Append(c);
                if (IsSeparator(c, isWindowsFileSystem))
                {
                    lastSepDecodedIndex = decoded.Length - 1;
                    lastSepRawEndIndex = i + 1;
                }
            }
            else if (quote == DirectoryQuoteStyle.Single)
            {
                if (c == '\'')
                {
                    quote = DirectoryQuoteStyle.None;
                    continue;
                }
                if (shell == DirectoryCompletionShell.Fish && c == '\\')
                {
                    if (i + 1 >= typedArg.Length)
                    {
                        return false;
                    }
                    char next = typedArg[++i];
                    decoded.Append(next);
                    if (next == '/')
                    {
                        lastSepDecodedIndex = decoded.Length - 1;
                        lastSepRawEndIndex = i + 1;
                    }
                    continue;
                }
                decoded.Append(c);
                if (IsSeparator(c, isWindowsFileSystem))
                {
                    lastSepDecodedIndex = decoded.Length - 1;
                    lastSepRawEndIndex = i + 1;
                }
            }
            else // Double quote
            {
                if (c == '"')
                {
                    quote = DirectoryQuoteStyle.None;
                    continue;
                }
                if (c == '\\' && allowBackslashEscape && i + 1 < typedArg.Length && typedArg[i + 1] is '"' or '\\' or '$' or '`')
                {
                    decoded.Append(typedArg[++i]);
                    continue;
                }
                if (c is '$' or '`' or '!' && shell is DirectoryCompletionShell.Posix or DirectoryCompletionShell.Fish)
                {
                    return false;
                }
                if (c is '%' or '!' && shell is DirectoryCompletionShell.Cmd or DirectoryCompletionShell.WindowsRemote)
                {
                    return false;
                }
                decoded.Append(c);
                if (IsSeparator(c, isWindowsFileSystem))
                {
                    lastSepDecodedIndex = decoded.Length - 1;
                    lastSepRawEndIndex = i + 1;
                }
            }
        }

        // 引号里的 ~/ 不是家目录;只有无引号开头且 ~ 后是结束或分隔符才算家目录。
        string decodedPath = decoded.ToString();
        bool usesTildeHome = tildeEligible && !hadAnyQuote
            && (decodedPath == "~" || (decodedPath.Length >= 2 && decodedPath[0] == '~' && IsSeparator(decodedPath[1], isWindowsFileSystem)));

        // 若用户刚敲了单个 "~" 且没敲 "/",不把 ~ 展开并覆盖成别的目录名。
        if (usesTildeHome && decodedPath == "~")
        {
            return false;
        }

        string parentDecoded = lastSepDecodedIndex >= 0 ? decodedPath[..(lastSepDecodedIndex + 1)] : string.Empty;
        string prefix = lastSepDecodedIndex >= 0 ? decodedPath[(lastSepDecodedIndex + 1)..] : decodedPath;
        string displayParentPrefix = lastSepRawEndIndex >= 0
            ? typedArg[..lastSepRawEndIndex]
            : (quote != DirectoryQuoteStyle.None ? typedArg[..1] : string.Empty);

        // 若用户在双/单引号内已有闭合引号且末尾没有分隔符(如 cd "foo"bar),不在这种复杂拼接上猜测。
        if (hadAnyQuote && quote == DirectoryQuoteStyle.None && lastSepRawEndIndex < 0)
        {
            return false;
        }

        char preferredSeparator = DetermineSeparator(typedArg, isWindowsFileSystem);

        if (!TryResolveTargetDirectory(
                parentDecoded,
                currentWorkingDirectory,
                usesTildeHome,
                isWindowsFileSystem,
                out string targetDirectory,
                out bool isAbsolute))
        {
            return false;
        }

        query = new DirectoryCompletionQuery(
            CommandPrefix: commandPrefix,
            TypedArgument: typedArg,
            TargetDirectory: targetDirectory,
            UsesTildeHome: usesTildeHome,
            Prefix: prefix,
            DisplayParentPrefix: displayParentPrefix,
            QuoteStyle: quote,
            PathSeparator: preferredSeparator,
            IsAbsolutePath: isAbsolute,
            IsFirstSegment: lastSepDecodedIndex < 0);
        return true;
    }

    /// <summary>
    /// 按目标 shell 与当前引号状态,把一个真实目录名安全地编码为完整候选命令行;
    /// 任何可能被 shell 误解释、含控制字符或视觉欺骗的名称返回 <see langword="null" />。
    /// </summary>
    public static string? BuildCandidateText(
        in DirectoryCompletionQuery query,
        string directoryName,
        DirectoryCompletionShell shell)
    {
        if (string.IsNullOrEmpty(directoryName) || directoryName is "." or "..")
        {
            return null;
        }
        if (!IsGloballySafeName(directoryName))
        {
            return null;
        }

        string? encodedName = EncodeDirectorySegment(directoryName, shell, query.QuoteStyle, query.IsFirstSegment, query.PathSeparator);
        if (encodedName is null)
        {
            return null;
        }

        // 为目录追加尾分隔符,接受后可立即向下一层钻取。
        // 若用户处于未闭合引号内,不在末尾补闭合引号(保持引号打开继续钻取;用户在最终目录闭合或用列表替换)。
        // 若由无引号自动包裹双引号(Windows 含空格名),保留完整闭合引号以便直接按 Enter 执行。
        bool autoWrappedInQuotes = query.QuoteStyle == DirectoryQuoteStyle.None
            && encodedName.Length >= 2
            && encodedName[0] == '"'
            && encodedName[^1] == '"';

        string suffix = autoWrappedInQuotes ? string.Empty : query.PathSeparator.ToString();
        return string.Concat(query.CommandPrefix, query.DisplayParentPrefix, encodedName, suffix);
    }

    /// <summary>判断一条已提交命令是否可能改动目录结构(用于精准失效缓存,而非短周期轮询)。</summary>
    public static bool IsMutatingDirectoryCommand(string commandLine)
    {
        string? verb = FirstCommandVerb(commandLine, unwrapSudo: true);
        if (verb is null)
        {
            return false;
        }
        if (MutatingCommands.Contains(verb))
        {
            return true;
        }
        if (string.Equals(verb, "git", StringComparison.OrdinalIgnoreCase))
        {
            string? sub = SecondToken(commandLine, verb);
            return sub is not null && (
                string.Equals(sub, "clone", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sub, "checkout", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sub, "switch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sub, "worktree", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sub, "clean", StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    /// <summary>判断一条已提交命令是否可能切换前台主机、用户或交互程序(避免继续按旧目录补全)。</summary>
    public static bool IsSessionSwitchingCommand(string commandLine)
    {
        string? verb = FirstCommandVerb(commandLine, unwrapSudo: false);
        return verb is not null && SessionSwitchingCommands.Contains(verb);
    }

    /// <summary>从命令行提取首个命令动词(可选择剥离前导 env 赋值和 sudo)。</summary>
    private static string? FirstCommandVerb(string commandLine, bool unwrapSudo)
    {
        ReadOnlySpan<char> span = commandLine.AsSpan().TrimStart();
        while (!span.IsEmpty)
        {
            int end = 0;
            while (end < span.Length && !char.IsWhiteSpace(span[end]))
            {
                end++;
            }
            ReadOnlySpan<char> token = span[..end];
            span = span[end..].TrimStart();
            if (token.IsEmpty)
            {
                break;
            }
            // 跳过 FOO=bar 形式的环境变量前缀。
            int eq = token.IndexOf('=');
            if (eq > 0 && IsEnvVarName(token[..eq]))
            {
                continue;
            }
            if (unwrapSudo && token.Equals("sudo", StringComparison.OrdinalIgnoreCase))
            {
                // 跳过 sudo 选项(-u user 等)。
                while (!span.IsEmpty && span[0] == '-')
                {
                    int optEnd = 0;
                    while (optEnd < span.Length && !char.IsWhiteSpace(span[optEnd]))
                    {
                        optEnd++;
                    }
                    ReadOnlySpan<char> opt = span[..optEnd];
                    span = span[optEnd..].TrimStart();
                    if (opt is "-u" or "-g" or "-h" or "-p" or "-C" && !span.IsEmpty)
                    {
                        int valEnd = 0;
                        while (valEnd < span.Length && !char.IsWhiteSpace(span[valEnd]))
                        {
                            valEnd++;
                        }
                        span = span[valEnd..].TrimStart();
                    }
                }
                continue;
            }
            int slash = token.LastIndexOfAny('/', '\\');
            if (slash >= 0 && slash + 1 < token.Length)
            {
                token = token[(slash + 1)..];
            }
            return token.ToString();
        }
        return null;
    }

    private static string? SecondToken(string commandLine, string firstVerb)
    {
        int idx = commandLine.IndexOf(firstVerb, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }
        ReadOnlySpan<char> rest = commandLine.AsSpan(idx + firstVerb.Length).TrimStart();
        if (rest.IsEmpty)
        {
            return null;
        }
        int end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
        {
            end++;
        }
        return rest[..end].ToString();
    }

    private static bool IsEnvVarName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }
        foreach (char c in name[1..])
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryConsumeOption(
        string input,
        int pos,
        DirectoryCompletionShell shell,
        out int nextPos,
        out bool endOfOptions)
    {
        nextPos = pos;
        endOfOptions = false;
        if (shell is DirectoryCompletionShell.Cmd or DirectoryCompletionShell.WindowsRemote)
        {
            if (pos + 2 < input.Length
                && input[pos] == '/'
                && input[pos + 1] is 'd' or 'D'
                && input[pos + 2] == ' ')
            {
                nextPos = SkipSpaces(input, pos + 2);
                return true;
            }
            return false;
        }
        if (shell is DirectoryCompletionShell.Posix or DirectoryCompletionShell.Fish)
        {
            if (pos + 2 < input.Length && input[pos] == '-' && input[pos + 1] == '-' && input[pos + 2] == ' ')
            {
                nextPos = SkipSpaces(input, pos + 2);
                endOfOptions = true;
                return true;
            }
            if (pos + 2 < input.Length
                && input[pos] == '-'
                && input[pos + 1] is 'L' or 'P' or 'e' or '@'
                && input[pos + 2] == ' ')
            {
                nextPos = SkipSpaces(input, pos + 2);
                return true;
            }
        }
        return false;
    }

    private static int SkipSpaces(string input, int pos)
    {
        while (pos < input.Length && input[pos] == ' ')
        {
            pos++;
        }
        return pos;
    }

    private static bool IsSeparator(char c, bool isWindows) =>
        isWindows ? c is '/' or '\\' : c == '/';

    private static char DetermineSeparator(string typedArg, bool isWindows)
    {
        if (!isWindows)
        {
            return '/';
        }
        for (int i = typedArg.Length - 1; i >= 0; i--)
        {
            if (typedArg[i] is '/' or '\\')
            {
                return typedArg[i];
            }
        }
        return '\\';
    }

    private static bool TryResolveTargetDirectory(
        string parentDecoded,
        string? cwd,
        bool usesTildeHome,
        bool isWindowsFileSystem,
        out string targetDirectory,
        out bool isAbsolute)
    {
        targetDirectory = string.Empty;
        isAbsolute = false;

        if (usesTildeHome)
        {
            isAbsolute = true;
            string trimmed = parentDecoded.TrimEnd('/', '\\');
            targetDirectory = string.IsNullOrEmpty(trimmed) ? "~" : trimmed.Replace('\\', '/');
            return true;
        }

        if (isWindowsFileSystem)
        {
            // 拒绝 UNC(\\server\share)、设备路径(\\?\、\\.\、\??\)。
            if (parentDecoded.StartsWith(@"\\", StringComparison.Ordinal)
                || parentDecoded.StartsWith("//", StringComparison.Ordinal)
                || parentDecoded.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                return false;
            }

            if (IsWindowsDrivePath(parentDecoded))
            {
                isAbsolute = true;
                targetDirectory = NormalizeWindowsPath(parentDecoded);
                return true;
            }
            // /C:/foo 形式(OSC 7 / SFTP Windows 写法)
            if (parentDecoded.Length >= 4
                && parentDecoded[0] == '/'
                && char.IsAsciiLetter(parentDecoded[1])
                && parentDecoded[2] == ':'
                && parentDecoded[3] is '/' or '\\')
            {
                isAbsolute = true;
                targetDirectory = NormalizeWindowsPath(parentDecoded[1..]);
                return true;
            }
            // 裸 / 或 \ 相对当前盘符根
            if (parentDecoded.Length > 0 && parentDecoded[0] is '/' or '\\')
            {
                if (string.IsNullOrWhiteSpace(cwd) || !IsWindowsDrivePath(cwd))
                {
                    return false;
                }
                isAbsolute = true;
                targetDirectory = NormalizeWindowsPath(string.Concat(cwd.AsSpan(0, 2), parentDecoded));
                return true;
            }
            // 相对路径必须依赖已确认的 Windows cwd
            if (string.IsNullOrWhiteSpace(cwd))
            {
                return false;
            }
            string normalizedCwd = cwd.Length >= 4 && cwd[0] == '/' && char.IsAsciiLetter(cwd[1]) && cwd[2] == ':'
                ? cwd[1..]
                : cwd;
            if (!IsWindowsDrivePath(normalizedCwd))
            {
                return false;
            }
            string combined = string.IsNullOrEmpty(parentDecoded)
                ? normalizedCwd
                : string.Concat(normalizedCwd.TrimEnd('\\', '/'), "\\", parentDecoded);
            targetDirectory = NormalizeWindowsPath(combined);
            return true;
        }

        // POSIX 文件系统
        if (parentDecoded.StartsWith('/'))
        {
            isAbsolute = true;
            targetDirectory = NormalizePosixPath(parentDecoded);
            return true;
        }
        if (string.IsNullOrWhiteSpace(cwd) || !cwd.StartsWith('/'))
        {
            return false;
        }
        string posixCombined = string.IsNullOrEmpty(parentDecoded)
            ? cwd
            : string.Concat(cwd.TrimEnd('/'), "/", parentDecoded);
        targetDirectory = NormalizePosixPath(posixCombined);
        return true;
    }

    private static bool IsWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>归一化 POSIX 路径中的 <c>.</c> / <c>..</c> 与多余斜杠。</summary>
    public static string NormalizePosixPath(string path)
    {
        var segments = new List<string>(8);
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                continue;
            }
            segments.Add(part);
        }
        return segments.Count == 0 ? "/" : "/" + string.Join('/', segments);
    }

    /// <summary>归一化 Windows 盘符路径中的 <c>.</c> / <c>..</c> 与分隔符。</summary>
    public static string NormalizeWindowsPath(string path)
    {
        string drive = string.Concat(char.ToUpperInvariant(path[0]).ToString(), ":");
        var segments = new List<string>(8);
        foreach (string part in path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                continue;
            }
            segments.Add(part);
        }
        return segments.Count == 0 ? drive + @"\" : drive + @"\" + string.Join('\\', segments);
    }

    /// <summary>所有 shell 通用拒绝的危险字符:控制字符、路径分隔符、Unicode 格式/双向覆盖字符、行/段分隔符。</summary>
    private static bool IsGloballySafeName(string name)
    {
        foreach (char c in name)
        {
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or '\u2028' or '\u2029')
            {
                return false;
            }
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                return false;
            }
        }
        return true;
    }

    private static string? EncodeDirectorySegment(
        string name,
        DirectoryCompletionShell shell,
        DirectoryQuoteStyle quote,
        bool isFirstSegment,
        char separator)
    {
        switch (shell)
        {
            case DirectoryCompletionShell.Unknown:
                return EncodeStrictSafeOnly(name, isFirstSegment, separator);

            case DirectoryCompletionShell.Posix:
            case DirectoryCompletionShell.Fish:
                return EncodePosixOrFish(name, shell == DirectoryCompletionShell.Fish, quote, isFirstSegment);

            case DirectoryCompletionShell.PowerShell:
                return EncodePowerShell(name, quote, isFirstSegment, separator);

            case DirectoryCompletionShell.Cmd:
                return EncodeCmd(name, quote);

            case DirectoryCompletionShell.WindowsRemote:
                return EncodeWindowsRemote(name, quote);

            default:
                return null;
        }
    }

    private static string? EncodeStrictSafeOnly(string name, bool isFirstSegment, char separator)
    {
        if (name[0] == '-' && isFirstSegment)
        {
            // 未知 shell 无法保证 ./ 或 .\ 哪种写法合适,直接拒绝前导 -。
            return null;
        }
        foreach (char c in name)
        {
            if (!IsStrictPlainChar(c))
            {
                return null;
            }
        }
        _ = separator;
        return name;
    }

    private static string? EncodePosixOrFish(string name, bool isFish, DirectoryQuoteStyle quote, bool isFirstSegment)
    {
        if (quote == DirectoryQuoteStyle.Single)
        {
            foreach (char c in name)
            {
                if (c == '\'' || (isFish && c == '\\'))
                {
                    return null;
                }
            }
            return name;
        }

        if (quote == DirectoryQuoteStyle.Double)
        {
            foreach (char c in name)
            {
                if (c is '"' or '\\' or '$' or '`' or '!')
                {
                    return null;
                }
            }
            return name;
        }

        // 无引号态:仅允许安全字符与普通空格(空格用反斜杠转义,既可直接 Enter 执行也可继续钻取下一层)。
        bool hasSpace = false;
        foreach (char c in name)
        {
            if (c == ' ')
            {
                hasSpace = true;
                continue;
            }
            if (!IsPosixUnquotedSafeChar(c))
            {
                return null;
            }
        }

        string prefix = isFirstSegment && name[0] == '-' ? "./" : string.Empty;
        if (!hasSpace)
        {
            return prefix.Length == 0 ? name : prefix + name;
        }
        return prefix + name.Replace(" ", @"\ ", StringComparison.Ordinal);
    }

    private static string? EncodePowerShell(string name, DirectoryQuoteStyle quote, bool isFirstSegment, char separator)
    {
        bool hasSpace = false;
        foreach (char c in name)
        {
            if (c == ' ')
            {
                hasSpace = true;
                continue;
            }
            if (IsPowerShellForbiddenChar(c))
            {
                return null;
            }
        }

        string leading = isFirstSegment && quote == DirectoryQuoteStyle.None && name[0] == '-'
            ? "." + separator
            : string.Empty;

        if (quote != DirectoryQuoteStyle.None)
        {
            return name;
        }
        if (hasSpace)
        {
            // 仅在第一个段允许整段双引号包裹(如 cd "Program Files"),且名字已通过全禁字符校验。
            return isFirstSegment ? "\"" + leading + name + "\"" : null;
        }
        return leading.Length == 0 ? name : leading + name;
    }

    private static string? EncodeCmd(string name, DirectoryQuoteStyle quote)
    {
        bool hasSpace = false;
        foreach (char c in name)
        {
            if (c == ' ')
            {
                hasSpace = true;
                continue;
            }
            if (c is '%' or '!' or '^' or '&' or '|' or '<' or '>' or '(' or ')' or '"' or ';' or ',' or '=' or '*' or '?')
            {
                return null;
            }
        }
        if (quote == DirectoryQuoteStyle.Double)
        {
            return name;
        }
        if (quote == DirectoryQuoteStyle.Single)
        {
            return null;
        }
        return hasSpace ? "\"" + name + "\"" : name;
    }

    private static string? EncodeWindowsRemote(string name, DirectoryQuoteStyle quote)
    {
        // Windows OpenSSH 对端分不清 cmd 还是 PowerShell:仅取两者交集的白名单。
        bool hasSpace = false;
        foreach (char c in name)
        {
            if (c == ' ')
            {
                hasSpace = true;
                continue;
            }
            if (!IsStrictPlainChar(c) && c != '~')
            {
                return null;
            }
        }
        if (quote == DirectoryQuoteStyle.Double)
        {
            return name;
        }
        if (quote == DirectoryQuoteStyle.Single)
        {
            return null;
        }
        return hasSpace ? null : name;
    }

    private static bool IsStrictPlainChar(char c) =>
        char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+';

    private static bool IsPosixUnquotedSafeChar(char c) =>
        char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+' or ':' or '@';

    private static bool IsPowerShellForbiddenChar(char c) =>
        c is '\'' or '"' or '`' or '$' or ';' or '|' or '&' or '(' or ')' or '{' or '}'
            or '[' or ']' or ',' or '@' or '#' or '*' or '?' or '<' or '>'
            or '\u2018' or '\u2019' or '\u201A' or '\u201B'
            or '\u201C' or '\u201D' or '\u201E' or '\u201F'
            or '\u2032' or '\u2033';
}
