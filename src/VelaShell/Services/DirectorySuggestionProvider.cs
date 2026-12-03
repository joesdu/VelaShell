using System.Globalization;
using System.Text;
using VelaShell.Core.Resources;

namespace VelaShell.Services;

/// <summary>目录参数的路径分隔符及转义规则。</summary>
public enum DirectoryCompletionStyle
{
    /// <summary>POSIX shell。</summary>
    Posix,
    /// <summary>Windows PowerShell。</summary>
    PowerShell,
    /// <summary>Windows cmd.exe。</summary>
    Cmd,
    /// <summary>
    /// Windows OpenSSH 对端(cmd.exe 或 PowerShell,探测分不出是哪一个):路径规则同 cmd,但只续写两种 shell 都不会另作解释的名称。
    /// </summary>
    WindowsRemote
}

/// <summary>
/// 按终端上报的当前目录补全 cd 参数。每个标签只缓存一份目录快照,在途枚举共享,
/// 切目录、断连或释放时取消旧枚举;逐字符过滤不会逐字符访问文件系统。
/// </summary>
public sealed class DirectorySuggestionProvider(
    Func<string?> workingDirectory,
    Func<string, CancellationToken, Task<IReadOnlyList<string>>> listDirectories,
    Func<DirectoryCompletionStyle>? style = null) : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly string[] PosixOptions = ["-- ", "-L ", "-P "];
    private static readonly string[] CmdOptions = ["/d "];
    private readonly Lock _gate = new();
    private string? _cachedPath;
    private Task<IReadOnlyList<string>?>? _pending;
    private CancellationTokenSource? _listingCancellation;
    private DateTime _loadedAt;
    private int _generation;
    private bool _disposed;

    /// <summary>
    /// null 表示此输入没有可用的目录上下文,可退回历史;空列表表示目录有效但没有匹配项。
    /// </summary>
    public async Task<IReadOnlyList<CommandSuggestion>?> GetSuggestionsAsync(
        string input, int max, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DirectoryCompletionStyle currentStyle = style?.Invoke() ?? DirectoryCompletionStyle.Posix;
        if (workingDirectory() is not { Length: > 0 } cwd
            || !TryParse(input, cwd, currentStyle, out DirectoryQuery? query) || query is null)
        {
            return null;
        }
        Task<IReadOnlyList<string>?>? pending = GetDirectory(query.Parent);
        if (pending is null)
        {
            return null;
        }
        IReadOnlyList<string>? names = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_pending, pending)) return null;
        }
        if (names is null)
        {
            return null;
        }
        var comparison = currentStyle == DirectoryCompletionStyle.Posix
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string source = Strings.Get("Svc_DirectorySuggestions");
        return names
            .Where(name => name is not "." and not ".."
                && !name.Any(IsUnsafeToDisplay)
                && name.StartsWith(query.Name, comparison)
                && (name.Length > query.Name.Length || query.Quote != '\0'))
            .Distinct(currentStyle == DirectoryCompletionStyle.Posix
                ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
            .Order(currentStyle == DirectoryCompletionStyle.Posix
                ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
            .Select(name => Encode(name, query.Quote, currentStyle) is { } encoded
                ? query.Head + encoded + (query.Quote == '\0' ? "" : query.Quote.ToString())
                : null)
            .OfType<string>()
            .Where(text => text.Length > input.Length && text.StartsWith(input, comparison))
            // Windows 路径不区分大小写,保留用户已经键入的大小写,续写只发送剩余部分。
            .Select(text => new CommandSuggestion(input + text[input.Length..], null, source))
            .Take(Math.Max(0, max))
            .ToArray();
    }

    private Task<IReadOnlyList<string>?>? GetDirectory(string path)
    {
        CancellationTokenSource? previous = null;
        Task<IReadOnlyList<string>?>? pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }
            if (_cachedPath == path && _pending is { } existing
                && (!existing.IsCompleted || DateTime.UtcNow - _loadedAt < CacheTtl))
            {
                return existing;
            }
            previous = _listingCancellation;
            _listingCancellation = new();
            CancellationToken token = _listingCancellation.Token;
            int generation = ++_generation;
            _cachedPath = path;
            pending = _pending = Task.Run(() => LoadAsync(path, generation, token));
        }
        previous?.Cancel();
        previous?.Dispose();
        return pending;
    }

    private async Task<IReadOnlyList<string>?> LoadAsync(string path, int generation, CancellationToken token)
    {
        IReadOnlyList<string>? names;
        try
        {
            token.ThrowIfCancellationRequested();
            names = (await listDirectories(path, token).ConfigureAwait(false)).ToArray();
        }
        catch
        {
            // 目录无权访问、连接中断或取消只让该来源暂不可用,不影响键入与历史。
            names = null;
        }
        lock (_gate)
        {
            if (generation == _generation)
            {
                _loadedAt = DateTime.UtcNow;
            }
        }
        return names;
    }

    /// <summary>目录上下文或连接变化后作废快照与在途枚举。</summary>
    public void Reset()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            ++_generation;
            previous = _listingCancellation;
            _listingCancellation = null;
            _pending = null;
            _cachedPath = null;
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
        Reset();
    }

    private sealed record DirectoryQuery(string Parent, string Name, string Head, char Quote);

    private static bool TryParse(string input, string cwd, DirectoryCompletionStyle style, out DirectoryQuery? query)
    {
        query = null;
        int commandEnd = input.IndexOf(' ');
        if (commandEnd < 0)
        {
            return false;
        }
        string command = input[..commandEnd];
        var comparison = style == DirectoryCompletionStyle.Posix
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!command.Equals("cd", comparison) && !command.Equals("chdir", comparison)
            && !command.Equals("Set-Location", comparison))
        {
            return false;
        }
        int argumentStart = commandEnd;
        while (argumentStart < input.Length && input[argumentStart] == ' ') argumentStart++;
        foreach (string option in IsCmdLike(style) ? CmdOptions : PosixOptions)
        {
            if (input.AsSpan(argumentStart).StartsWith(option, IsCmdLike(style) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                argumentStart += option.Length;
                break;
            }
        }
        string raw = input[argumentStart..];
        char quote = raw.Length > 0 && (raw[0] == '"' || (raw[0] == '\'' && !IsCmdLike(style)))
            ? raw[0] : '\0';
        var decoded = new StringBuilder();
        bool escaped = false;
        int rawSeparator = -1;
        for (int i = quote == '\0' ? 0 : 1; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (escaped)
            {
                decoded.Append(ch);
                escaped = false;
                continue;
            }
            if ((style == DirectoryCompletionStyle.Posix && ch == '\\' && quote != '\'')
                || (style == DirectoryCompletionStyle.PowerShell && ch == '`' && quote != '\''))
            {
                escaped = true;
                continue;
            }
            if (char.IsControl(ch) || ch == quote
                || (quote == '\0' && (char.IsWhiteSpace(ch) || "'\";$`|&<>()*?{}".Contains(ch)))
                || (quote == '"' && !IsCmdLike(style) && ch is '$' or '`'))
            {
                return false;
            }
            if (ch == '/' || (style != DirectoryCompletionStyle.Posix && ch == '\\')) rawSeparator = i;
            decoded.Append(ch);
        }
        if (escaped)
        {
            return false;
        }
        string value = decoded.ToString();
        int separator = style == DirectoryCompletionStyle.Posix ? value.LastIndexOf('/') : value.LastIndexOfAny(['/', '\\']);
        string directory = separator >= 0 ? value[..(separator + 1)] : "";
        if (directory.StartsWith('~') && !directory.StartsWith("~/", StringComparison.Ordinal))
        {
            return false; // ~otheruser 的展开属于 shell,不猜它的主目录。
        }
        string parent = directory.StartsWith('/') || directory.StartsWith("~/", StringComparison.Ordinal)
            || (style != DirectoryCompletionStyle.Posix
                && (directory.StartsWith("\\\\", StringComparison.Ordinal)
                    || (directory.Length >= 2 && char.IsLetter(directory[0]) && directory[1] == ':')))
            ? directory : cwd.TrimEnd('/', '\\') + "/" + directory;
        string head = input[..argumentStart]
            + (rawSeparator >= 0 ? raw[..(rawSeparator + 1)] : quote == '\0' ? "" : quote.ToString());
        query = new(parent, value[(separator + 1)..], head, quote);
        return true;
    }

    private static bool IsCmdLike(DirectoryCompletionStyle style) =>
        style is DirectoryCompletionStyle.Cmd or DirectoryCompletionStyle.WindowsRemote;

    /// <summary>
    /// 名称里有这些字符时不当候选:控制字符(换行会直接提交命令)、格式字符(双向覆盖可让显示与实际写入的内容不同)、行 / 段分隔符。
    /// </summary>
    private static bool IsUnsafeToDisplay(char ch) =>
        char.IsControl(ch)
        || char.GetUnicodeCategory(ch) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>PowerShell 把弯引号与 ASCII 引号同等对待(‘’‚‛ 同 <c>'</c>,“”„ 同 <c>"</c>),转义规则只覆盖 ASCII 引号时会被它们提前结束字符串。</summary>
    private static bool IsPowerShellTypographicQuote(char ch) => ch is >= '\u2018' and <= '\u201E';

    /// <summary>
    /// 把目录名编码成能接在已输入参数后面的文本;编码不了(写进去会被 shell 另作解释)时返回 null,该名称不当候选。
    /// </summary>
    private static string? Encode(string name, char quote, DirectoryCompletionStyle style)
    {
        var text = new StringBuilder();
        foreach (char ch in name)
        {
            if (style == DirectoryCompletionStyle.PowerShell && IsPowerShellTypographicQuote(ch))
            {
                return null;
            }
            if (style == DirectoryCompletionStyle.WindowsRemote)
            {
                // 对端可能是 cmd 也可能是 PowerShell:只续写在两者里都按字面理解的字符,空格只在双引号里。
                if (!(char.IsLetterOrDigit(ch) || "-_.+~".Contains(ch) || (ch == ' ' && quote == '"'))) return null;
                text.Append(ch);
                continue;
            }
            if (quote == '\'')
            {
                // fish 的单引号里 \ 仍是转义符(\' 不结束字符串),名称带 \ 时无法跨 shell 安全地写进单引号。
                if (ch == '\\' && style == DirectoryCompletionStyle.Posix) return null;
                if (ch == '\'') text.Append(style == DirectoryCompletionStyle.Posix ? "'\\''" : "''");
                else text.Append(ch);
            }
            else if (quote == '"')
            {
                // bash 交互模式在双引号里仍做 ! 历史展开。
                if (ch == '!' && style == DirectoryCompletionStyle.Posix) return null;
                if ("\\\"$`".Contains(ch) && style == DirectoryCompletionStyle.Posix) text.Append('\\');
                if ("\"$`".Contains(ch) && style == DirectoryCompletionStyle.PowerShell) text.Append('`');
                text.Append(ch);
            }
            else if (style == DirectoryCompletionStyle.Cmd)
            {
                if (" %!^&|<>()".Contains(ch)) return null; // cmd 展开不能作为目录名直接续写。
                text.Append(ch);
            }
            else
            {
                if (ch == '\\' || " \"'`$;&|<>(){}[]*?!#~".Contains(ch)
                    || (style == DirectoryCompletionStyle.PowerShell && ch is ',' or '@'))
                    text.Append(style == DirectoryCompletionStyle.Posix ? '\\' : '`');
                text.Append(ch);
            }
        }
        return text.ToString();
    }
}
