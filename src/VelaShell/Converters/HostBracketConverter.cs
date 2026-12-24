using VelaShell.Core.Net;

namespace VelaShell.Converters;

/// <summary>
/// 主机拼在 <c>:端口</c> 前面显示时用：IPv6 字面量加方括号（<c>[2001:db8::1]</c>），
/// 主机名与 IPv4 原样返回。
/// </summary>
public static class HostBracketConverter
{
    /// <summary>按 <see cref="HostAddress.Bracket" /> 格式化主机地址；null 返回空串。</summary>
    public static string Format(string? host) =>
        host is null ? string.Empty : HostAddress.Bracket(host);

    /// <summary><see cref="Format" /> 的兼容别名。</summary>
    public static string Convert(string? host) => Format(host);
}
