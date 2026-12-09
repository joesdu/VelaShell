using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using static VelaShell.Infrastructure.Pty.ElevatedPtyProtocol;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 提权终端宿主的命令行参数(#854)。主程序用 <c>ElevatedShellStream.BuildHostArguments</c> 拼,宿主用 <see cref="TryParse" /> 解。
/// </summary>
/// <remarks>
/// 隔离插件宿主把参数放在环境变量里(不进进程列表),这里做不到:UAC 拉起的进程拿到的是按用户配置<b>新建</b>的环境,
/// 父进程设的环境变量传不过去。随机数因此只能走命令行 —— 它本来也不是密钥:真正认人的是双方按内核给的对端进程 Id 核对,
/// 随机数只是把「这一次连接」与「这一次 UAC」绑在一起的防呆。
/// 解析从严:未知参数、重复参数、缺必填项、shell 不在白名单,一律判失败,宿主直接退出。
/// </remarks>
/// <param name="PipeName">主程序建好的管道名。</param>
/// <param name="ParentProcessId">主程序的进程 Id。</param>
/// <param name="ShellId">白名单里的 shell 标识。</param>
/// <param name="WorkingDirectory">起始目录;null = 用户主目录。</param>
/// <param name="Columns">初始列数。</param>
/// <param name="Rows">初始行数。</param>
/// <param name="Nonce">一次性随机数。</param>
internal sealed record ElevatedPtyHostArguments(
    string PipeName,
    int ParentProcessId,
    string ShellId,
    string? WorkingDirectory,
    int Columns,
    int Rows,
    string Nonce)
{
    /// <summary>解析;任何一处不对都返回 false。</summary>
    public static bool TryParse(IReadOnlyList<string> args, [NotNullWhen(true)] out ElevatedPtyHostArguments? result)
    {
        ArgumentNullException.ThrowIfNull(args);
        result = null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] known = [Args.Pipe, Args.Parent, Args.Shell, Args.WorkingDirectory, Args.Columns, Args.Rows, Args.Nonce];
        for (int i = 0; i < args.Count; i += 2)
        {
            if (i + 1 >= args.Count || !known.Contains(args[i]) || !values.TryAdd(args[i], args[i + 1]))
            {
                return false;
            }
        }
        if (!values.TryGetValue(Args.Pipe, out string? pipe) || !IsPipeName(pipe)
            || !values.TryGetValue(Args.Parent, out string? parentText) || !TryPositive(parentText, out int parent)
            || !values.TryGetValue(Args.Shell, out string? shell) || !AllowedShellIds.Contains(shell)
            || !values.TryGetValue(Args.Nonce, out string? nonce) || nonce.Length is 0 or > 128)
        {
            return false;
        }
        int columns = 80;
        int rows = 25;
        if ((values.TryGetValue(Args.Columns, out string? columnsText) && !TryPositive(columnsText, out columns))
            || (values.TryGetValue(Args.Rows, out string? rowsText) && !TryPositive(rowsText, out rows)))
        {
            return false;
        }
        values.TryGetValue(Args.WorkingDirectory, out string? workingDirectory);
        result = new(pipe, parent, shell, string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
            Math.Clamp(columns, 2, 500), Math.Clamp(rows, 2, 500), nonce);
        return true;
    }

    /// <summary>
    /// 起始目录:必须是存在的绝对路径,否则落到(本进程身份下的)用户主目录。
    /// 宿主不信任主程序给的目录是否存在 —— 主程序那边核实过,但以另一个管理员身份运行时,主目录都不是同一个。
    /// </summary>
    public string ResolveWorkingDirectory()
    {
        if (WorkingDirectory is { } dir && Path.IsPathFullyQualified(dir) && Directory.Exists(dir))
        {
            return Path.TrimEndingDirectorySeparator(dir);
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // 管道名只可能是主程序生成的那种短名:字母、数字与连字符。挡住 "\\server\pipe\x" 这类指向别处的写法。
    private static bool IsPipeName(string value) =>
        value.Length is > 0 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool TryPositive(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
}
