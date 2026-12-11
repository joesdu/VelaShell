using System.Globalization;
using System.Text;

namespace VelaShell.Services;

/// <summary>前台 shell 的语法家族:决定认哪些切目录命令、哪些字符可以不加引号直接写进命令行。</summary>
public enum DirectoryCompletionStyle
{
    /// <summary>POSIX 系(bash / zsh / fish / sh,含 Windows 上的 Git Bash)。</summary>
    Posix,

    /// <summary>PowerShell(pwsh / Windows PowerShell)。</summary>
    PowerShell,

    /// <summary>Windows cmd.exe。</summary>
    Cmd,

    /// <summary>Windows OpenSSH 对端:cmd 还是 PowerShell 分不出来,只用两者都按字面理解的写法。</summary>
    WindowsRemote
}

/// <summary>
/// 一次目录补全所依据的终端状态:shell 上报的当前目录,以及这个 shell 的语法与路径规则。
/// </summary>
/// <param name="WorkingDirectory">shell 上报的当前目录(原样,未换成本机 / SFTP 路径)。</param>
/// <param name="Style">语法家族。</param>
/// <param name="WindowsPaths">路径是 Windows 写法:认盘符,<c>\</c> 与 <c>/</c> 都是分隔符。</param>
/// <param name="IgnoreCase">
/// 名称不区分大小写(文件系统在 Windows 上;Windows 上的 Git Bash 用 POSIX 写法,名称同样不分大小写)。
/// 这时候选保留已键入部分的大小写,只续写剩下的。
/// </param>
public sealed record DirectoryCompletionContext(string WorkingDirectory, DirectoryCompletionStyle Style, bool WindowsPaths, bool IgnoreCase)
{
    /// <summary>接受候选时接在目录名后面的分隔符:接上之后立刻就能补下一层(与 shell 的 Tab 补全一致)。</summary>
    public char Separator => WindowsPaths ? '\\' : '/';

    /// <summary>认不认 <c>~/</c>(cmd 不展开 <c>~</c>)。</summary>
    public bool AllowsHome => Style is DirectoryCompletionStyle.Posix or DirectoryCompletionStyle.PowerShell;
}

/// <summary>一次解析出来的 <c>cd</c> 参数。</summary>
/// <param name="Input">整行输入。</param>
/// <param name="Parent">要列的目录:绝对路径、<c>~/…</c>,或按当前目录拼好的路径(仍是 shell 的写法)。</param>
/// <param name="Name">最后一段已键入的名称前缀。</param>
/// <param name="Context">解析时依据的终端状态。</param>
public sealed record DirectoryQuery(string Input, string Parent, string Name, DirectoryCompletionContext Context);

/// <summary>
/// 认出「正在给切目录命令敲参数」,并决定哪些目录名能当候选。
/// </summary>
/// <remarks>
/// <para>
/// <b>只处理不需要引号的写法。</b>目录名来自文件系统,不受用户控制(克隆下来的仓库、共享主机的 <c>/tmp</c>),
/// 却会被写进命令行。逐种 shell、逐种引号去论证转义规则,补了一处还有下一处(plan.md §396);
/// 这里改为白名单:参数与候选只由字母、数字(含各国文字与组合附标)和 <c>._-+</c> 组成
/// (POSIX 系另认 <c>@,:=%</c>),首字符只能是字母、数字、<c>_</c> 或 <c>.</c> ——
/// 这样的名称在 bash / zsh / fish / sh / PowerShell / cmd 里都按字面理解,写进去就是它本身,不需要任何转义。
/// 含空格、引号、<c>$</c>、通配符、<c>[]</c>、以 <c>-</c> / <c>~</c> / <c>+</c> 开头的名称一律不当候选,交给 shell 自己的 Tab 补全。
/// </para>
/// <para>
/// 参数里一旦出现白名单以外的字符(引号、反斜杠转义、变量……)就不解析,退回命令历史:
/// 那是 shell 的语法,宿主不去猜它展开成什么。
/// </para>
/// </remarks>
public static class DirectoryCompletionSyntax
{
    private static readonly string[] PosixCommands = ["cd", "pushd"];
    private static readonly string[] PowerShellCommands = ["cd", "chdir", "sl", "Set-Location", "pushd", "Push-Location"];
    private static readonly string[] CmdCommands = ["cd", "chdir", "pushd"];
    private static readonly string[] WindowsRemoteCommands = [.. PowerShellCommands.Union(CmdCommands, StringComparer.OrdinalIgnoreCase)];
    private static readonly string[] PosixOptions = ["-P", "-L", "--"];
    private static readonly string[] CmdOptions = ["/d"];

    /// <summary>
    /// 解析一行输入;不是「切目录命令 + 一个不带引号的参数」时返回 null(调用方退回命令历史)。
    /// </summary>
    public static DirectoryQuery? Parse(string input, DirectoryCompletionContext context)
    {
        int index = SkipSpaces(input, 0);
        int commandStart = index;
        while (index < input.Length && input[index] != ' ')
        {
            index++;
        }
        if (index >= input.Length || !CommandsFor(context.Style).Contains(input[commandStart..index], CommandComparer(context.Style)))
        {
            return null;
        }
        index = SkipSpaces(input, index);
        int optionEnd = index;
        while (optionEnd < input.Length && input[optionEnd] != ' ')
        {
            optionEnd++;
        }
        if (optionEnd < input.Length
            && OptionsFor(context.Style).Contains(input[index..optionEnd], CommandComparer(context.Style)))
        {
            index = SkipSpaces(input, optionEnd);
        }
        string argument = input[index..];
        if (!IsPlainArgument(argument, context))
        {
            return null;
        }
        int separator = LastSeparator(argument, context);
        string directory = argument[..(separator + 1)];
        string name = argument[(separator + 1)..];
        if (name.Length > 0 && !IsAllowedFirst(name[0]))
        {
            return null;
        }
        return ResolveParent(directory, context) is { } parent ? new(input, parent, name, context) : null;
    }

    /// <summary>这个目录名能不能当候选:每个字符都在白名单里、首字符合规、不是 <c>.</c> / <c>..</c>。</summary>
    public static bool IsOfferable(string name, DirectoryCompletionStyle style)
    {
        if (name.Length == 0 || name is "." or ".." || !IsAllowedFirst(name[0]))
        {
            return false;
        }
        foreach (Rune rune in name.EnumerateRunes())
        {
            if (!IsNameRune(rune, style))
            {
                return false;
            }
        }
        return true;
    }

    private static string[] CommandsFor(DirectoryCompletionStyle style) => style switch
    {
        DirectoryCompletionStyle.PowerShell => PowerShellCommands,
        DirectoryCompletionStyle.Cmd => CmdCommands,
        DirectoryCompletionStyle.WindowsRemote => WindowsRemoteCommands,
        _ => PosixCommands
    };

    private static string[] OptionsFor(DirectoryCompletionStyle style) => style switch
    {
        DirectoryCompletionStyle.Posix => PosixOptions,
        DirectoryCompletionStyle.Cmd or DirectoryCompletionStyle.WindowsRemote => CmdOptions,
        _ => []
    };

    private static StringComparer CommandComparer(DirectoryCompletionStyle style) =>
        style == DirectoryCompletionStyle.Posix ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static int SkipSpaces(string text, int index)
    {
        while (index < text.Length && text[index] == ' ')
        {
            index++;
        }
        return index;
    }

    private static bool IsSeparator(char ch, DirectoryCompletionContext context) =>
        ch == '/' || (context.WindowsPaths && ch == '\\');

    private static int LastSeparator(string argument, DirectoryCompletionContext context) =>
        context.WindowsPaths ? argument.LastIndexOfAny(['/', '\\']) : argument.LastIndexOf('/');

    /// <summary>
    /// 参数只由名称字符、分隔符组成;另认开头的 <c>~/</c>(允许时)与 Windows 盘符 <c>X:</c>。
    /// </summary>
    private static bool IsPlainArgument(string argument, DirectoryCompletionContext context)
    {
        // 开头的 - 是选项、+N 是 zsh / PowerShell 的目录栈、= 是 zsh 的命令路径展开、% 是旧版 fish 的进程展开:
        // 参数开头只认名称首字符、分隔符,以及下面两种前缀。
        if (argument.Length > 0 && !IsAllowedFirst(argument[0]) && !IsSeparator(argument[0], context) && argument[0] != '~')
        {
            return false;
        }
        int start = 0;
        if (context.AllowsHome && argument.Length >= 2 && argument[0] == '~' && IsSeparator(argument[1], context))
        {
            start = 2;
        }
        else if (context.WindowsPaths && argument.Length >= 2 && char.IsAsciiLetter(argument[0]) && argument[1] == ':')
        {
            if (argument.Length == 2 || !IsSeparator(argument[2], context))
            {
                return false; // C: 本身(或 C:相对路径)指的是那个盘的当前目录,宿主不知道。
            }
            start = 3;
        }
        foreach (Rune rune in argument[start..].EnumerateRunes())
        {
            if (!(rune.IsAscii && IsSeparator((char)rune.Value, context)) && !IsNameRune(rune, context.Style))
            {
                return false;
            }
        }
        return true;
    }

    private static string? ResolveParent(string directory, DirectoryCompletionContext context)
    {
        if (context.AllowsHome && directory.Length >= 2 && directory[0] == '~')
        {
            return "~/" + directory[2..];
        }
        if (context.WindowsPaths)
        {
            if (directory.Length >= 3 && directory[1] == ':')
            {
                return directory;
            }
            if (directory.Length > 0 && IsSeparator(directory[0], context))
            {
                return null; // \x:当前盘的根,宿主不知道当前是哪个盘。
            }
        }
        else if (directory.StartsWith('/'))
        {
            return directory;
        }
        string cwd = context.WorkingDirectory.TrimEnd('/', '\\');
        return cwd + "/" + directory;
    }

    private static bool IsAllowedFirst(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '.';

    private static bool IsNameRune(Rune rune, DirectoryCompletionStyle style)
    {
        if (Rune.IsLetterOrDigit(rune))
        {
            return true;
        }
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
        {
            return true;
        }
        return rune.IsAscii && ((char)rune.Value is '.' or '_' or '-' or '+'
            || (style == DirectoryCompletionStyle.Posix && (char)rune.Value is '@' or ',' or ':' or '=' or '%'));
    }
}
