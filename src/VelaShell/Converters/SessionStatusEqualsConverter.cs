using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Themes;
using WowUI.Style;

namespace VelaShell.Converters;

/// <summary>
/// <see cref="SessionStatus" /> 状态比对与语义颜色映射辅助。
/// </summary>
public static class SessionStatusEqualsConverter
{
    /// <summary>判断状态是否等于目标枚举值。</summary>
    public static bool Equals(SessionStatus status, SessionStatus expected) => status == expected;

    /// <summary>判断状态是否等于指定的枚举名称（忽略大小写）。</summary>
    public static bool Equals(SessionStatus status, string? statusName) =>
        !string.IsNullOrWhiteSpace(statusName)
        && Enum.TryParse(statusName, ignoreCase: true, out SessionStatus expected)
        && status == expected;

    /// <summary>是否为已连接状态。</summary>
    public static bool IsConnected(SessionStatus status) => status == SessionStatus.Connected;

    /// <summary>是否为连接中状态。</summary>
    public static bool IsConnecting(SessionStatus status) => status == SessionStatus.Connecting;

    /// <summary>是否为断开或错误状态。</summary>
    public static bool IsDisconnectedOrError(SessionStatus status) =>
        status is SessionStatus.Disconnected or SessionStatus.Error;

    /// <summary>按当前主题返回会话状态圆点颜色。</summary>
    public static ColorRgba ToColor(SessionStatus status, VelaThemeTokens? tokens = null) =>
        VelaShellDesignTokens.StatusDotColor(status, tokens);
}
