namespace VelaShell.Core.Models;

/// <summary>
/// 一条连接配置对全局终端设置的覆盖项;每个字段 null = 跟随全局。
/// </summary>
/// <remarks>
/// <para>
/// 全局设置只能有一套,但机器不是一样的:堡垒机的输出是 GBK、开发机是 UTF-8;生产环境希望
/// 标签一眼看出是红的、测试环境是绿的;某台老设备只认 <c>vt220</c>。这些差异按机器走,
/// 挤进一个全局开关里就只能二选一。
/// </para>
/// <para>
/// <b>每个字段都是可空的,null 表示"这一项不覆盖"</b> —— 而不是用哨兵值(空串、0、
/// "跟随全局"这样的伪枚举项)。哨兵值分不清"用户明确选了空"和"用户没选",
/// 而这两件事在设置迁移与界面回填时行为不同。
/// </para>
/// </remarks>
public sealed class TerminalOverrides
{
    /// <summary>
    /// 与对端收发文本共用的字符集(取值来自 <see cref="TerminalEncodings.All" />);null = 跟随全局。
    /// <b>解码远端输出与编码用户键入是同一套</b>。
    /// </summary>
    /// <remarks>
    /// 覆盖需求最强的一项:同一个人同时连 UTF-8 的容器和 GBK 的老服务器,全局只能配一个,
    /// 另一边就是满屏乱码。
    /// </remarks>
    public string? Encoding { get; set; }

    /// <summary>向对端宣告的 <c>TERM</c>(如 <c>xterm-256color</c>);null = 跟随全局。</summary>
    public string? TerminalType { get; set; }

    /// <summary>
    /// 标签页强调色(<c>#RRGGBB</c>);null = 按配置 id 自动配色。
    /// </summary>
    /// <remarks>
    /// 「生产标红、测试标绿」是运维最常提的诉求。此前这个颜色是按 profileId 哈希在 8 色里
    /// 取一个,用户完全选不了 —— 而自动配色恰恰保证了同一批机器颜色各不相同,
    /// 正好与"按环境分色"的意图相反。
    /// </remarks>
    public string? TabColor { get; set; }

    /// <summary>
    /// 标签页图标(<see cref="SessionTabIcons" /> 里的 id,如 <c>database</c>);null = 跟协议(§68 的默认图标)。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="TabColor" /> 放在一起:两者都是「这个标签长什么样」,颜色答「哪一台」,图标答「干什么的」。
    /// 它对每一种协议都生效(SFTP / FTP / 插件标签也画),所以在对话框的「常规」页挑,而不是只有 SSH 才有的「终端」页。
    /// 存 id 不存几何;认不出的 id 当作没挑。资源管理器的会话行也按它画。
    /// </remarks>
    public string? TabIcon { get; set; }

    /// <summary>登录后自动切换到的目录;null 或空 = 不切换。</summary>
    public string? StartupDirectory { get; set; }

    /// <summary>保活心跳间隔(秒,0 = 关闭);null = 跟随全局。</summary>
    /// <remarks>
    /// 上限与全局设置同为 3600:配置文件可以手改,一个 <c>99999</c> 等于悄悄关掉了保活。
    /// </remarks>
    public int? KeepAliveSeconds
    {
        get;
        set => field = value is null ? null : Math.Clamp(value.Value, 0, MaxKeepAliveSeconds);
    }

    /// <summary>保活心跳间隔的上限秒数;与 <c>AppSettings.General.KeepAliveSeconds</c> 同一口径。</summary>
    public const int MaxKeepAliveSeconds = 3600;

    /// <summary>
    /// 防空闲断开:每隔这么多秒往会话的输入流里送一个不可见字节(0 = 本连接关闭);null = 跟随全局。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与 <see cref="KeepAliveSeconds" /> 是两件事,互补,不能互相替代。保活是 SSH <b>协议层</b>
    /// 的心跳,防的是 NAT 与防火墙把闲置的 TCP 连接悄悄回收;这一项防的是<b>服务端</b>按空闲
    /// 把人踢掉(bash 的 <c>TMOUT</c>、sshd 的 <c>ClientAliveCountMax</c>、堡垒机的会话超时)——
    /// 那些是按"有没有人往 tty 里输入"计时的,协议层的心跳包它们根本看不见。
    /// </para>
    /// <para>
    /// 全局默认值出厂为 <c>0</c>(关闭),不影响不需要它的用户;开启全局防空闲后(例如使用临时会话登录堡垒机,#935),
    /// 单条连接仍可显式设成 <c>0</c> 以排除对 <c>NUL</c> 敏感的特定主机,或设为自定义间隔。
    /// </para>
    /// </remarks>
    public int? AntiIdleSeconds
    {
        get;
        set => field = value is null ? null : Math.Clamp(value.Value, 0, MaxAntiIdleSeconds);
    }

    /// <summary>防空闲注入间隔的上限秒数;与 <see cref="MaxKeepAliveSeconds" /> 同一口径。</summary>
    public const int MaxAntiIdleSeconds = 3600;

    /// <summary>是否一项都没覆盖(等价于整个对象为 null)。</summary>
    /// <remarks>
    /// 界面把各项都清空之后应当存回 <c>null</c> 而不是一个全空对象:后者会让每条老配置
    /// 的落盘 JSON 平白多出一段,也让"有没有覆盖"这件事有了两种表示。
    /// </remarks>
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Encoding)
        && string.IsNullOrWhiteSpace(TerminalType)
        && string.IsNullOrWhiteSpace(TabColor)
        && string.IsNullOrWhiteSpace(TabIcon)
        && string.IsNullOrWhiteSpace(StartupDirectory)
        && KeepAliveSeconds is null
        && AntiIdleSeconds is null;

    /// <summary>返回本对象的副本。</summary>
    /// <returns>与本实例等值的新实例。</returns>
    public TerminalOverrides Clone() =>
        new()
        {
            Encoding = Encoding,
            TerminalType = TerminalType,
            TabColor = TabColor,
            TabIcon = TabIcon,
            StartupDirectory = StartupDirectory,
            KeepAliveSeconds = KeepAliveSeconds,
            AntiIdleSeconds = AntiIdleSeconds
        };
}
