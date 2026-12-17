using VelaShell.Core.ZModem;

namespace VelaShell.Core.Models;

/// <summary>
/// 合成单条会话实际生效的 ZMODEM 策略(全局设置 + 连接级覆盖)的唯一入口。
/// 仅对 SSH 交互式终端生效;非 SSH 连接一律返回 <see cref="ZModemSessionPolicy.Disabled" />。
/// </summary>
public static class ZModemSessionSettings
{
    /// <summary>解析当前连接应使用的 ZMODEM 策略。</summary>
    /// <param name="settings">全局设置;<see langword="null" /> 按默认(关闭)处理。</param>
    /// <param name="profile">连接配置;<see langword="null" /> 表示无连接级覆盖。</param>
    public static ZModemSessionPolicy Resolve(AppSettings? settings, SessionProfile? profile)
    {
        if (profile is not null && profile.ConnectionType != ConnectionType.SSH)
        {
            return ZModemSessionPolicy.Disabled;
        }
        TransferOptions? global = settings?.Transfer;
        bool enabled = profile?.Ssh?.ZModemEnabled ?? global?.ZModemEnabled ?? false;
        bool escapeAllControl = profile?.Ssh?.ZModemEscapeAllControl ?? global?.ZModemEscapeAllControl ?? false;
        return new ZModemSessionPolicy(enabled, escapeAllControl);
    }
}
