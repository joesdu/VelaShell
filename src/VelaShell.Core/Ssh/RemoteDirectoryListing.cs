using System.Text;
using VelaShell.Core.Sftp;

namespace VelaShell.Core.Ssh;

/// <summary>一次轻量远端目录列举的结果(只含目录名,不含普通文件与完整属性)。</summary>
/// <param name="Names">子目录名称列表(不含路径分隔符、不含 <c>.</c> 与 <c>..</c>)。</param>
/// <param name="IsTruncated">是否触及扫描/数量上限而提前截断。</param>
public sealed record RemoteDirectoryListResult(IReadOnlyList<string> Names, bool IsTruncated);

/// <summary>
/// 终端 <c>cd</c> 目录补全用的轻量远端目录列举命令构造与输出解析。
/// </summary>
/// <remarks>
/// <para>
/// 与 <see cref="RemoteSearch" /> 同一套安全与兼容口径:脚本本体为写死常量,用户路径与前缀只作位置参数传递,
/// 按登录 shell 规则加单引号(<see cref="RemoteSearch.QuoteFor" />),不留命令注入口。
/// </para>
/// <para>
/// <b>只在服务端筛出目录(含指向目录的符号链接)</b>,用 NUL(<c>\0</c>) 分隔输出裸目录名:
/// 百万普通文件只有几个子目录时网络上只传几十字节;符号链接在服务端本地 <c>[ -d ]</c> 判定,
/// 零额外网络 STAT 往返;客户端通过 <see cref="ISshClientWrapper.StreamCommandRecordsAsync" /> 收满上限即取消并向远端发 <c>TERM</c>。
/// </para>
/// </remarks>
public static class RemoteDirectoryListing
{
    /// <summary>单次轻量列举默认最多收集多少个子目录。</summary>
    public const int DefaultMaxDirectories = 256;

    /// <summary>单次轻量列举默认最多扫描多少个原始目录项(供 SFTP 快路径防超大目录)。</summary>
    public const int DefaultMaxScannedEntries = 2048;

    private const string ScriptName = "vela-cd-ls";

    // 脚本正文不含单引号(外层由 QuoteFor 包进单引号)。
    // $1 = 目标目录(或 $4=1 时的相对 ~ 子路径,空串 = $HOME)
    // $2 = 可选的 fnmatch 名字模式(如 "ng*";空串 = 不过滤)
    // $3 = 回退循环的最大输出条数(maxEntries + 1)
    // $4 = "1" 表示基于 $HOME 展开,"0" 表示绝对路径
    private const string DecodeEncodedArgs =
        "LC_ALL=C; export LC_ALL; " +
        "a=$(printf \"$1_\"); b=$(printf \"$2_\"); " +
        "set -- \"${a%_}\" \"${b%_}\" \"$3\" \"$4\"; ";

    private const string Body =
        "trap \"trap - TERM HUP INT; kill 0\" TERM HUP INT; " +
        "if [ \"$4\" = 1 ]; then " +
        "  d=${HOME:-}; [ -n \"$d\" ] || exit 2; " +
        "  if [ -n \"$1\" ]; then d=\"${d%/}/$1\"; fi; " +
        "else d=$1; fi; " +
        "[ -d \"$d\" ] || exit 2; " +
        "if command -v find >/dev/null 2>&1 && find \"$d\" -maxdepth 0 -exec sh -c : vela-p {} + >/dev/null 2>&1; then " +
        "  { if [ -n \"$2\" ]; then " +
        "      find \"$d\" -mindepth 1 -maxdepth 1 \\( -type d -o -type l \\) -name \"$2\" " +
        "        -exec sh -c \"for p in \\\"\\$@\\\"; do [ -d \\\"\\$p\\\" ] && printf \\\"%s\\\\000\\\" \\\"\\${p##*/}\\\"; done\" vela-cd {} +; " +
        "    else " +
        "      find \"$d\" -mindepth 1 -maxdepth 1 \\( -type d -o -type l \\) " +
        "        -exec sh -c \"for p in \\\"\\$@\\\"; do [ -d \\\"\\$p\\\" ] && printf \\\"%s\\\\000\\\" \\\"\\${p##*/}\\\"; done\" vela-cd {} +; " +
        "    fi; } & wait; " +
        "else " +
        "  ( cd -- \"$d\" 2>/dev/null || exit 2; n=0; " +
        "    for p in * .*; do " +
        "      case $p in .|..) continue;; esac; " +
        "      [ -d \"$p\" ] || continue; " +
        "      printf \"%s\\000\" \"$p\"; n=$((n+1)); [ \"$n\" -ge \"$3\" ] && break; " +
        "    done ) & wait; " +
        "fi";

    /// <summary>
    /// 组装一条单次轻量列目录的 exec 命令。
    /// </summary>
    /// <param name="directory">目标绝对路径,或 <c>~</c> / <c>~/子路径</c>(此时自动在远端用 <c>$HOME</c> 展开,零额外往返)。</param>
    /// <param name="namePrefix">可选的前缀过滤(用于超大截断目录的二次精确收窄);null/空 = 不过滤。</param>
    /// <param name="maxDirectories">最多需要的目录条数(服务端多吐 1 条作截断哨兵)。</param>
    /// <param name="shell">远端登录 shell 种类(决定外层单引号规则)。</param>
    /// <param name="fileNameEncoding">会话文件名编码;null = UTF-8。</param>
    public static string BuildCommand(
        string directory,
        string? namePrefix,
        int maxDirectories,
        RemoteShellKind shell,
        Encoding? fileNameEncoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        int limit = Math.Clamp(maxDirectories, 1, 1024) + 1;

        bool tildeHome = false;
        string dirArg = directory;
        if (directory == "~")
        {
            tildeHome = true;
            dirArg = string.Empty;
        }
        else if (directory.StartsWith("~/", StringComparison.Ordinal))
        {
            tildeHome = true;
            dirArg = directory[2..].TrimEnd('/');
        }
        else if (directory.Length > 1)
        {
            dirArg = directory.TrimEnd('/');
        }

        string patternArg = string.IsNullOrEmpty(namePrefix)
            ? string.Empty
            : EscapeFnmatchLiteral(namePrefix) + "*";

        bool encodeAsOctal = fileNameEncoding is not null
            || !IsWellFormed(dirArg)
            || !IsWellFormed(patternArg);

        string script = Body;
        string effectiveDir = dirArg;
        string effectivePattern = patternArg;

        if (encodeAsOctal)
        {
            byte[]? dirBytes = dirArg.Length == 0 ? [] : RemoteFileNameEncoding.EncodeExact(dirArg, fileNameEncoding);
            byte[]? patternBytes = string.IsNullOrEmpty(namePrefix)
                ? []
                : EncodeFnmatchPrefixBytes(namePrefix, fileNameEncoding);
            if (dirBytes is not null && patternBytes is not null)
            {
                script = DecodeEncodedArgs + Body;
                effectiveDir = Octal(dirBytes);
                effectivePattern = Octal(patternBytes);
            }
        }

        return $"sh -c {RemoteSearch.QuoteFor(shell, script)} {ScriptName} " +
               $"{RemoteSearch.QuoteFor(shell, effectiveDir)} " +
               $"{RemoteSearch.QuoteFor(shell, effectivePattern)} " +
               $"{limit} {(tildeHome ? "1" : "0")}";
    }

    /// <summary>解析一条以 NUL 切分出的目录名记录;非法或 <c>.</c>/<c>..</c> 返回 false。</summary>
    public static bool TryParseRecord(ReadOnlySpan<byte> record, Encoding? fileNameEncoding, out string name)
    {
        name = string.Empty;
        if (record.IsEmpty)
        {
            return false;
        }
        string decoded = RemoteFileNameEncoding.Decode(record, fileNameEncoding);
        if (decoded.Length > 1 && decoded[^1] == '/')
        {
            decoded = decoded.TrimEnd('/');
        }
        if (decoded.Length == 0
            || decoded is "." or ".."
            || decoded.Contains('/', StringComparison.Ordinal)
            || decoded.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }
        name = decoded;
        return true;
    }

    private static string EscapeFnmatchLiteral(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        foreach (char c in value)
        {
            if (c is '\\' or '*' or '?' or '[' or ']')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static byte[]? EncodeFnmatchPrefixBytes(string prefix, Encoding? encoding)
    {
        byte[]? raw = RemoteFileNameEncoding.EncodeExact(prefix, encoding);
        if (raw is null)
        {
            return null;
        }
        var output = new List<byte>(raw.Length + 8);
        foreach (byte b in raw)
        {
            if (b is (byte)'\\' or (byte)'*' or (byte)'?' or (byte)'[' or (byte)']')
            {
                output.Add((byte)'\\');
            }
            output.Add(b);
        }
        output.Add((byte)'*');
        return [.. output];
    }

    private static string Octal(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 4);
        foreach (byte b in bytes)
        {
            sb.Append('\\')
              .Append((char)('0' + (b >> 6)))
              .Append((char)('0' + ((b >> 3) & 7)))
              .Append((char)('0' + (b & 7)));
        }
        return sb.ToString();
    }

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
