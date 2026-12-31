using System.ComponentModel;
using System.Runtime.CompilerServices;
using VelaShell.Core.XServer;

namespace VelaShell.Core.Models;

/// <summary>应用全局设置的根模型:序列化为 SonnetDB app_config 文档,聚合各页面的分组选项。</summary>
public class AppSettings
{
    /// <summary>
    /// 界面显示语言(BCP-47 文化名,如 zh-CN);空 = 跟随系统。切换后实时应用。
    /// <para>
    /// 出厂为空:按系统界面语言在五种界面语言里挑,一个都对不上就用英文
    /// (<see cref="Localization.LocalizationService.ResolveSystemLanguage" />)。
    /// 旧出厂值是 zh-CN,非中文环境下全新安装也是一屏中文。存量配置里已经写着的语言照旧生效
    /// —— 分不清那是用户选的还是旧出厂值,不做迁移。
    /// </para>
    /// </summary>
    public string Language { get; set; } = "";

    /// <summary>界面主题标识(如 dark / light)。</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>
    /// 强调色覆盖(十六进制字符串,如 "#00D4AA");空 = 使用主题默认值。
    /// <para>
    /// 出厂为空:覆盖的优先级高于主题令牌,出厂给一个具体色值会把十二套主题各自的强调色
    /// 一并盖掉。存量配置里已经写着的色值照旧生效 —— 分不清那是用户选的还是旧出厂值,不做迁移。
    /// </para>
    /// </summary>
    public string AccentColor { get; set; } = "";

    /// <summary>
    /// 终端渲染使用的等宽字体族名。默认内置的 Cascadia Mono(随程序分发,Linux/macOS
    /// 无需安装;无连字——本终端按格钉排,连字无法正确呈现)。也可填任何系统已装字体;
    /// 已保存的旧值(如 JetBrains Mono)不受影响。CJK 走系统回退。
    /// </summary>
    public string TerminalFont { get; set; } = "Cascadia Mono";

    /// <summary>终端字体字号(磅)。</summary>
    public int TerminalFontSize { get; set; } = 14;

    /// <summary>
    /// 终端可回滚保留的最大历史行数。默认 10000(对齐 Windows Terminal 量级):
    /// 满载时每标签约 20 行宽 KB 级——旧默认 50000 满载单标签可达 100-240MB,
    /// 十个长会话标签就是 GB 级,是全应用内存占用的第一大头。
    /// 已保存 50000 的旧配置不强改(用户可自行调整),仅影响新配置。
    /// </summary>
    public int ScrollbackLines { get; set; } = 10000;

    /// <summary>新建 SSH 连接的默认端口。</summary>
    public int DefaultPort { get; set; } = 22;

    /// <summary>向对端宣告的终端模拟类型(即 TERM 变量,默认 xterm-256color)。</summary>
    public string TerminalType { get; set; } = "xterm-256color";

    /// <summary>与对端收发文本共用的字符集(解码输出与编码键入同一套,默认 UTF-8)。</summary>
    public string TerminalEncoding { get; set; } = "UTF-8";

    // —— 设计 §14 各页面的分组选项(SonnetDB app_config 文档,JSON 嵌套) ——
    // 部分选项当前仅持久化,由后续功能消费。

    /// <summary>「常规」页的分组选项。</summary>
    public GeneralOptions General { get; set; } = new();

    /// <summary>「外观」页的分组选项。</summary>
    public AppearanceOptions Appearance { get; set; } = new();

    /// <summary>「终端」页的行为分组选项。</summary>
    public TerminalBehaviorOptions TerminalBehavior { get; set; } = new();

    /// <summary>「文件传输」页的分组选项。</summary>
    public TransferOptions Transfer { get; set; } = new();

    /// <summary>「安全审计」页的分组选项。</summary>
    public SecurityOptions Security { get; set; } = new();

    /// <summary>「密钥管理」页的分组选项。</summary>
    public KeyOptions Keys { get; set; } = new();

    /// <summary>「网络代理」页的分组选项。</summary>
    public ProxyOptions Proxy { get; set; } = new();

    /// <summary>消息中心(侧边栏铃铛)的分组选项。</summary>
    public NotificationOptions Notifications { get; set; } = new();

    /// <summary>「X Server」页的分组选项(本机 X 服务端的启动参数)。</summary>
    public XServerOptions XServer { get; set; } = new();

    /// <summary>「快捷键」页改过的键位(没改过的一律用出厂键位)。</summary>
    public ShortcutOptions Shortcuts { get; set; } = new();

    /// <summary>
    /// 载入后的规整(由设置服务在反序列化后调用):把旧字段迁移到唯一权威字段,
    /// 保证每个行为只有一个数据来源(设置审计 C-01/M-01)。
    /// </summary>
    public void Normalize()
    {
        // 旧版独立“视觉闪烁”开关会覆盖 BellMode;迁移为三态 BellMode 后清除旧值。
        if (TerminalBehavior.VisualBell)
        {
            TerminalBehavior.BellMode = "visual";
            TerminalBehavior.VisualBell = false;
        }

        // 旧版把下载目录的默认值硬写成 "~/Downloads",于是 Windows 上把"下载"文件夹改到
        // 别处的用户,东西照样落在 %USERPROFILE%\Downloads(#257)。默认值已改为空串
        // (= 跟随系统下载目录),存量配置里残留的这个字面默认值一并迁移过去 —— 它是默认值
        // 而非用户选择;真要钉死在主目录下,填绝对路径即可。
        string downloadDirectory = Transfer.LocalDownloadDirectory?.Trim() ?? string.Empty;
        if (downloadDirectory is "~/Downloads" or "~\\Downloads")
        {
            Transfer.LocalDownloadDirectory = string.Empty;
        }

        // 会话录制早年默认开启,把终端原始输出整份落库,不少用户因此攒下几个 GB 还不知情。
        // 现改为默认关闭:存量配置统一关一次(旧的 true 分不清是用户选的还是旧默认值),
        // 打上标记后就不再插手,用户此后开关几次都算数。
        if (!Security.RecordingOptInMigrated)
        {
            Security.RecordProductionSessions = false;
            Security.RecordingOptInMigrated = true;
        }

        // 指纹变更从"直接阻断"改为"弹窗裁决"(见 SecurityOptions.BlockOnFingerprintChange)。
        // 老配置里落盘的那个 true 同样分不清是用户选的还是旧默认值 —— 只抬这一次,
        // 抬完打标记,此后主动打开的阻断永远算数。
        if (!Security.FingerprintChangeDefaultMigrated)
        {
            Security.BlockOnFingerprintChange = false;
            Security.FingerprintChangeDefaultMigrated = true;
        }

        // 首次连接的指纹确认从默认关改为默认开(见 SecurityOptions.ConfirmFirstFingerprint)。
        // 老配置里的 false 绝大多数是从来没动过的旧默认值,少数是用户主动关的,两者分不清 ——
        // 宁可让主动关过的人再关一次,也不让没动过的人继续首次即信任:只开这一次,打上标记后此后的选择都算数。
        if (!Security.FirstFingerprintDefaultMigrated)
        {
            Security.ConfirmFirstFingerprint = true;
            Security.FirstFingerprintDefaultMigrated = true;
        }

        // 自动下载更新以前默认开、却没有界面也没人读(设置审计 R-03)。现在接上了运行时、默认关:
        // 存量配置里的 true 必然是旧默认值而不是用户选的(没有地方能选),只关这一次。
        if (!General.AutoDownloadUpdatesOptInMigrated)
        {
            General.AutoDownloadUpdates = false;
            General.AutoDownloadUpdatesOptInMigrated = true;
        }

        // 代理默认值已改回 none(见 ProxyOptions.Type)。旧迁移会把落盘的 none 抬成 system,
        // 现在只打标记、不改类型:落盘的 none 原样保留;已落盘的 system 分不清是旧默认还是
        // 用户所选,同样不动。
        if (!Proxy.DefaultsMigrated)
        {
            Proxy.DefaultsMigrated = true;
        }

        // 侧栏的竖线原先画在折叠列里,开折叠才有(#586 拆成两个开关)。老配置里开着折叠的人
        // 一直看得到这条线,只迁这一次:线跟着折叠走;打上标记后两个开关各听各的。
        if (!TerminalBehavior.FoldGuideLineMigrated)
        {
            TerminalBehavior.ShowFoldGuideLine = TerminalBehavior.ShowFoldMarker;
            TerminalBehavior.FoldGuideLineMigrated = true;
        }

        // 双击行为是个字符串枚举,磁盘上的内容拦不住:认不出来的一律回落到默认的
        // "系统默认程序",而不是让面板双击变成什么都不做。
        if (Transfer.DoubleClickAction is not ("system" or "builtin" or "editor"))
        {
            Transfer.DoubleClickAction = "system";
        }

        // 启动画面样式同理:认不出来(手改的、更新版本写的)就回到出厂的经典样式。
        Appearance.SplashStyle = SplashStyles.Normalize(Appearance.SplashStyle);

        // 同理:窗口模式认不出来就回落到多窗口,而不是拼出一条 VcXsrv 不认识的命令行。
        // 老配置里没有 XServer 这一节时反序列化给的是 null(JSON 里显式写了 null 也一样)。
        XServer ??= new();
        if (!XServerEngines.All.Contains(XServer.Engine))
        {
            XServer.Engine = XServerEngines.BuiltIn;
        }
        if (!XServerWindowModes.All.Contains(XServer.WindowMode))
        {
            XServer.WindowMode = XServerWindowModes.MultiWindow;
        }

        // 老配置没有 Shortcuts 这一节(或写着 null)时补一个空的;值为 null 的条目是手改出来的,
        // 既不是「解绑」(空串)也不是手势,丢掉,回到出厂键位。手势本身认不认得由宿主
        // 解析时判断(这一层不认识按键),认不出的同样回到出厂键位。
        Shortcuts ??= new();
        Shortcuts.Overrides ??= [];
        foreach (string id in Shortcuts.Overrides.Where(pair => pair.Value is null).Select(pair => pair.Key).ToList())
        {
            Shortcuts.Overrides.Remove(id);
        }

        NormalizeOutputRules();
        ClampNumbers();
    }

    /// <summary>
    /// 把数值项夹回各自的合法区间。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Normalize" /> 此前只做字段迁移,不钳制任何数值 —— 于是一份损坏的、
    /// 手改过的、或来自更早版本的配置能把 <c>ScrollbackLines</c> 写成一个天文数字
    /// (200 列 × 20 万行 × 16 字节 ≈ 640 MB / 标签),把字号写成 0,把端口写成 -1。
    /// 设置页的 <c>NumericUpDown</c> 拦得住手输,拦不住磁盘上的内容。
    /// </para>
    /// <para>
    /// 区间与各设置页 <c>NumericUpDown</c> 的 <c>Minimum</c>/<c>Maximum</c> 取同一口径 ——
    /// 两处对不上的话,会出现"设置页显示的值一保存就变"这种说不清的行为。
    /// </para>
    /// </remarks>
    /// <summary>
    /// 输出规则的规整:磁盘上的内容拦不住(手改的、同步来的、更新版本写的)。
    /// </summary>
    /// <remarks>
    /// 只钳数值、丢空条目与超额的条目,不在这里判正则对不对 —— 那要编译,而判不过的规则留在表里、
    /// 由编译那一步跳过并在设置页标出来,比载入时悄悄删掉更好:用户看得见是哪一条、为什么不生效。
    /// 调色板下标越界的当「不改这一项」处理,而不是夹到 0 或 15 —— 夹出来的是一个用户没选过的颜色。
    /// </remarks>
    private void NormalizeOutputRules()
    {
        TerminalBehavior ??= new();
        TerminalBehavior.DefaultLocalShellId ??= string.Empty;
        TerminalBehavior.LocalShellStartupDirectory ??= string.Empty;
        TerminalBehavior.WslStartupDirectory ??= string.Empty;
        TerminalBehavior.TabPlusAction = TabPlusActions.Normalize(TerminalBehavior.TabPlusAction);
        List<OutputRule> rules = [.. (TerminalBehavior.OutputRules ?? []).Where(rule => rule is not null)];
        if (rules.Count > OutputRuleLimits.MaxRules)
        {
            rules.RemoveRange(OutputRuleLimits.MaxRules, rules.Count - OutputRuleLimits.MaxRules);
        }
        foreach (OutputRule rule in rules)
        {
            rule.Name ??= string.Empty;
            rule.Pattern ??= string.Empty;
            rule.Response ??= string.Empty;
            rule.Scope ??= OutputRuleScopes.Global;
            rule.Action ??= OutputRuleActions.Highlight;
            if (rule.Foreground is < 0 or > OutputRuleLimits.MaxPaletteIndex)
            {
                rule.Foreground = null;
            }
            if (rule.Background is < 0 or > OutputRuleLimits.MaxPaletteIndex)
            {
                rule.Background = null;
            }
            rule.CooldownSeconds = Math.Clamp(rule.CooldownSeconds, 1, OutputRuleLimits.MaxCooldownSeconds);
            rule.MaxPerMinute = Math.Clamp(rule.MaxPerMinute, 1, OutputRuleLimits.MaxPerMinuteCeiling);
        }
        TerminalBehavior.OutputRules = rules;
    }

    private void ClampNumbers()
    {
        ScrollbackLines = Math.Clamp(ScrollbackLines, 100, 200_000);
        TerminalFontSize = Math.Clamp(TerminalFontSize, 6, 40);
        DefaultPort = Math.Clamp(DefaultPort, 1, 65535);
        General.ConnectTimeoutSeconds = Math.Clamp(General.ConnectTimeoutSeconds, 1, 600);
        General.KeepAliveSeconds = Math.Clamp(General.KeepAliveSeconds, 0, 3600);
        General.AntiIdleSeconds = Math.Clamp(General.AntiIdleSeconds, 0, TerminalOverrides.MaxAntiIdleSeconds);
        General.MaxRetries = Math.Clamp(General.MaxRetries, 0, 100);
        General.ReconnectIntervalSeconds = Math.Clamp(General.ReconnectIntervalSeconds, 1, 300);
        General.StatusMetricsIntervalSeconds = Math.Clamp(General.StatusMetricsIntervalSeconds, 1, 60);
        General.MasterPasswordAutoLockMinutes = Math.Clamp(General.MasterPasswordAutoLockMinutes, 0, 1440);
        Transfer.MaxConcurrentTransfers = Math.Clamp(Transfer.MaxConcurrentTransfers, 1, 16);
        Transfer.TransferMaxRetries = Math.Clamp(Transfer.TransferMaxRetries, 0, 10);
        Security.AuditLogRetentionDays = Math.Clamp(
            Security.AuditLogRetentionDays, 1, SecurityOptions.MaxAuditLogRetentionDays);
        Security.SudoAutoAuthMinutes = Math.Clamp(
            Security.SudoAutoAuthMinutes, 1, SecurityOptions.MaxSudoAutoAuthMinutes);
        XServer.DisplayNumber = Math.Clamp(
            XServer.DisplayNumber, XServerOptions.AutoDisplayNumber, XServerOptions.MaxDisplayNumber);
    }
}

/// <summary>
/// 分组选项基类:实现 INPC,设置页直接 TwoWay 绑定选项对象时,
/// 单项修改可被其它绑定(条件显隐、即时预览)实时观察到。
/// </summary>
public abstract class ObservableOptions : INotifyPropertyChanged
{
    /// <summary>属性值变化时触发,用于设置页 TwoWay 绑定的实时观察。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>为字段赋值:值有变化时更新并触发 <see cref="PropertyChanged" />,值相同则跳过。</summary>
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
}

/// <summary>设置 - 常规(设计 2BIRD)。</summary>
public class GeneralOptions : ObservableOptions
{
    /// <summary>
    /// 离线 IP 归属地数据库(*.mmdb)的绝对路径;留空则自动使用
    /// <c>~/.velashell/geoip/</c> 下的第一个 .mmdb。
    /// 缺库时链路追踪照常工作,只是地图上没有落点。
    /// </summary>
    public string GeoIpDatabasePath
    {
        get;
        set => Set(ref field, value);
    } = string.Empty;

    // 启动
    /// <summary>是否开机自启动应用。</summary>
    public bool LaunchAtStartup
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>启动时是否恢复上次退出前已连接的会话。</summary>
    public bool RestoreSessionsOnStartup
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 「恢复会话」时是否连同上次的分屏一起还原:窗格的方向与比例、各窗格里的标签顺序、选中的标签、固定状态。
    /// 只在 <see cref="RestoreSessionsOnStartup" /> 开着时起作用。
    /// </summary>
    /// <remarks>
    /// 默认关:关着时恢复会话照旧是把上次在线的连接逐条重连进一个窗格(<see cref="LastOpenProfileIds" />)。
    /// 开着时退出时另记一份布局(SonnetDB 的 <c>layout_session</c> 集合,不进设置、不随同步与导出走),
    /// 启动时按它重连并排好;还原的范围与逐条重连同一口径 —— 退出时在线的连接,外加本地终端。
    /// </remarks>
    public bool RestoreLayoutOnStartup
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>启动时是否检查应用更新。</summary>
    public bool CheckUpdatesOnStartup
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>是否最小化到系统托盘而非任务栏。</summary>
    public bool MinimizeToTray
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>“恢复会话”的持久化槽位(不出现在设置界面):退出时已连接会话的配置 id。</summary>
    public List<Guid> LastOpenProfileIds { get; set; } = [];

    // 连接默认值
    /// <summary>建立连接的超时时间(秒)。</summary>
    public int ConnectTimeoutSeconds
    {
        get;
        set => Set(ref field, value);
    } = 30;

    /// <summary>连接保活心跳间隔(秒)。</summary>
    public int KeepAliveSeconds
    {
        get;
        set => Set(ref field, value);
    } = 60;

    /// <summary>
    /// 全局防空闲注入间隔(秒,0 = 关闭,出厂默认 0):每隔这么多秒向未单独覆写的远端终端会话
    /// (含临时会话)送一个不可见字节(NUL),防止服务端或堡垒机按空闲超时踢出。保存后对已打开的
    /// 远端会话立即热生效,不作用于本地终端(#935)。
    /// </summary>
    public int AntiIdleSeconds
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>最大自动重连次数(自动重连的唯一次数来源,设置审计 C-02/N-06)。</summary>
    public int MaxRetries
    {
        get;
        set => Set(ref field, value);
    } = 3;

    // 数据与存储
    /// <summary>是否记录终端会话日志。</summary>
    public bool SessionLogging
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>终端会话日志保留天数(区别于文件传输日志的保留天数,设置审计 N-08/N-09)。</summary>
    public int LogRetentionDays
    {
        get;
        set => Set(ref field, value);
    } = 7;

    // 更新
    /// <summary>更新通道(如 stable / beta)。</summary>
    public string UpdateChannel
    {
        get;
        set => Set(ref field, value);
    } = "stable";

    /// <summary>
    /// 启动时检查到新版本后,是否在后台自动下载并校验(设置 → 常规,紧挨「启动时检查更新」)。
    /// 下完只提示「重启即可更新」,不会自己重启;下载失败不打扰,下一次启动检查再试。
    /// </summary>
    /// <remarks>
    /// 默认关:它比单纯的检查多一次几十 MB 的外呼下载(维护约定第 6 条,见 PRIVACY.md)。
    /// 只在能原地换版的安装上生效(Windows / macOS 的可写目录);Linux、商店版与只读目录照旧只检查。
    /// 关于页手动「检查更新」本来就会接着下载,不受这个开关管。
    /// </remarks>
    public bool AutoDownloadUpdates
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// <see cref="AutoDownloadUpdates" />「改为默认关闭」的一次性迁移标记。这个字段早年默认 <see langword="true" />,
    /// 却从没有界面、也没有任何消费者,存量配置里落盘的那个 true 只能是旧默认值 —— 于是统一关一次并打上标记,
    /// 之后完全听用户的(见 <see cref="AppSettings.Normalize" />)。
    /// </summary>
    public bool AutoDownloadUpdatesOptInMigrated { get; set; }

    // 行为
    /// <summary>退出应用前确认;开启“最小化到托盘”后点关闭按钮只隐藏窗口,不触发本确认(设置审计 C-03)。</summary>
    public bool ConfirmBeforeClose
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 状态栏资源指标的采样间隔(秒):1 / 2 / 5 / 10,默认 2。
    /// </summary>
    /// <remarks>
    /// 每次采样对远端是**一次 fork/exec + 一条 SSH 通道的建立与拆除**,命令本身是一串
    /// <c>/proc</c> 读取 + <c>nproc</c> + <c>df</c>。原先钉死 1 秒:高 RTT 链路上一次采样
    /// 自身就要几百毫秒,低配 VPS 上用户会在自己的资源监视器里看到 VelaShell 制造的负载。
    /// 默认改为 2 秒并可调 —— 状态栏那几个数字并不需要秒级新鲜度。
    /// </remarks>
    public int StatusMetricsIntervalSeconds
    {
        get;
        set => Set(ref field, value);
    } = 2;

    /// <summary>
    /// 关闭**仍连着**的标签前先确认(默认开)。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="ConfirmBeforeClose" /> 是两回事:那条管整个应用退出,这条管单个会话。
    /// 一个误点的 × 意味着一条断掉的 SSH 会话 —— 跑着长任务时代价不小,
    /// 而且"关闭其他/左侧/右侧"一次能带走一整排。已断开的标签不询问。
    /// </remarks>
    public bool ConfirmCloseConnectedTab
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>切换终端标签时是否在资源管理器中展开、选中并滚动到对应连接。</summary>
    public bool FollowActiveTerminalInExplorer
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 启动时资源管理器的分组是否默认折叠(#474)。
    /// </summary>
    /// <remarks>
    /// 只决定<b>本次运行首次见到</b>某个分组时的初始状态:手动展开/折叠之后的选择由会话树
    /// 在进程内记着(见 <c>SessionTreeViewModel</c> 的展开态记忆),新建/编辑连接触发的
    /// 整树重建不会把它重新折回去 —— 否则每加一条连接就得把刚展开的分组再点开一遍。
    /// </remarks>
    public bool CollapseGroupsByDefault
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>连接断开时是否弹出通知。</summary>
    public bool NotifyOnDisconnect
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>连接断开后是否自动尝试重连。</summary>
    public bool AutoReconnect
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>在同一 SSH 标签重连时保留终端输出并显示会话分隔行。</summary>
    public bool PreserveOutputOnSshReconnect
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>自动重连的间隔时间(秒)。</summary>
    public int ReconnectIntervalSeconds
    {
        get;
        set => Set(ref field, value);
    } = 5;

    // 通知
    /// <summary>连接断开时播放提示音(作用域是 SSH 断开事件,设置审计 N-01)。</summary>
    public bool SoundAlerts
    {
        get;
        set => Set(ref field, value);
    }

    // 隐私与安全
    /// <summary>主密码保护开没开 —— <b>只是给界面看的镜像</b>(设置审计 R-04),不决定任何事。</summary>
    /// <remarks>
    /// <para>
    /// 事实来源是本机加密密钥的包裹格式本身(<c>secret.key.mp</c> 与 <c>VSMP1</c> 包裹,见 <c>MasterKeyResolver</c> /
    /// <c>MasterPasswordService</c>):设置导入、云同步都可能改这个布尔值,改成什么都不能让保护「看起来开了、其实没开」或反过来。
    /// 设置页开启 / 关闭之后照实际状态回写它。
    /// </para>
    /// <para>
    /// 登记在 <see cref="SettingsCategories.StateFields" />:导出不写、导入保留本机的、审计不算;云同步推送前清掉、拉取时保留本机的
    /// (主密码只管本机,不跨设备)。
    /// </para>
    /// </remarks>
    public bool MasterPasswordProtection
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 主密码开着时,VelaShell 的窗口这么多分钟没有键盘 / 鼠标操作就自动锁定(清零内存里的本机加密密钥);0 = 不自动锁(默认,
    /// 维护者 2026-10-31 定)。只看本应用的输入,终端里一直在刷的输出不算操作。主密码没开时不起作用。
    /// </summary>
    public int MasterPasswordAutoLockMinutes
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 主密码开着时,系统锁屏(Windows 的 Win+L、屏保要求登录)就自动锁定。默认关。只在读得到锁屏状态的平台上生效
    /// (目前是 Windows;别的平台设置页不显示这一项)。
    /// </summary>
    public bool MasterPasswordLockOnSystemLock
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>是否记住并保存连接密码。</summary>
    public bool RememberPasswords
    {
        get;
        set => Set(ref field, value);
    } = true;
}

/// <summary>
/// 设置 - 外观(设计 ZAbb9)。设置页直接 TwoWay 绑定本对象,
/// 单项修改需要能被设置 VM 观察到,用于外观「即时预览」与颜色色块的实时刷新。
/// </summary>
public class AppearanceOptions : ObservableOptions
{
    /// <summary>应用界面(非终端)使用的字体族名。</summary>
    public string UiFont
    {
        get;
        set => Set(ref field, value);
    } = "Inter";

    /// <summary>应用界面字体字号(磅)。</summary>
    public int UiFontSize
    {
        get;
        set => Set(ref field, value);
    } = 13;

    /// <summary>窗口整体不透明度(百分比,100 = 不透明)。</summary>
    public int WindowOpacityPercent
    {
        get;
        set => Set(ref field, value);
    } = 100;

    /// <summary>
    /// 应用背景图片的本地文件绝对路径。空 = 不使用背景图(默认,行为与旧版完全一致)。
    /// 设置后图片铺在窗口最底层(UniformToFill),透过半透明的终端与文件面板背景显示。
    /// </summary>
    public string BackgroundImagePath
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>背景图片图层的不透明度(百分比,0-100);越低图片越淡。仅在设置了背景图时生效。</summary>
    public int BackgroundImageOpacity
    {
        get;
        set => Set(ref field, value);
    } = 100;

    /// <summary>
    /// 内容背景(整窗遮罩)的不透明度(百分比,20-100);越高越盖住背景图、内容越实,越低越透出背景图。
    /// 统一作用于终端、SFTP 面板、侧边栏等所有内容区(由一层整窗 scrim 遮罩承担,不分区)。仅在设置了背景图时生效。
    /// </summary>
    public int ContentBackgroundOpacity
    {
        get;
        set => Set(ref field, value);
    } = 85;

    /// <summary>
    /// 每个窗格标签条的默认停靠位置:<c>top</c>(顶部,默认)、<c>bottom</c>(底部)、<c>left</c>(左侧)或
    /// <c>right</c>(右侧);其余值一律按顶部。所有未按窗格单独覆写的窗格一起变,设置页里一改就能看到
    /// (外观预览),取消即回滚;宿主灌进停靠层的 <c>DockWorkspace.DefaultTabsPosition</c>。
    /// 标签右键菜单里单独调整过位置的窗格不受影响;若保存的新默认正好与某窗格的右键覆写一致,
    /// 该窗格会随之恢复跟随默认。
    /// </summary>
    /// <remarks>设置审计 R-05:曾因停靠层只支持置顶撤下,恢复展示后先支持顶 / 底,现扩展到四边(#933)。</remarks>
    public string TabBarPosition
    {
        get;
        set => Set(ref field, value);
    } = "top";

    /// <summary>
    /// 标签一排放不下时是否换行成多排(#521)。默认关:一排里先收窄最宽的标签,
    /// 收到下限仍放不下再横向滚动。标签页右键菜单里的「多行显示标签页」改的也是这一项。
    /// </summary>
    public bool MultiRowTabs
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>是否显示菜单栏。</summary>
    public bool ShowMenuBar
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>侧边栏位置(如 left / right)。</summary>
    public string SidebarPosition
    {
        get;
        set => Set(ref field, value);
    } = "left";

    /// <summary>AI 专属区的首选宽度,由宿主布局记忆。</summary>
    public double AiPanelWidth
    {
        get;
        set => Set(ref field, value);
    } = 380;

    /// <summary>AI 专属区是否固定占用布局宽度。</summary>
    public bool AiPanelPinned
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>是否在左侧栏显示快捷命令面板;默认隐藏。</summary>
    public bool ShowQuickCommandsPanel
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>启动时的窗口状态(如 remember / maximized / normal)。</summary>
    public string StartupWindowState
    {
        get;
        set => Set(ref field, value);
    } = "remember";

    /// <summary>
    /// 启动画面的样式(<see cref="SplashStyles" /> 里的一个值);<c>none</c> 不显示。出厂为经典样式。
    /// </summary>
    /// <remarks>
    /// 启动画面在数据库打开之前就要画出来,读不到这份设置 —— 保存时它连同主题、强调色、语言一起
    /// 镜像进一个小文件,见 <c>VelaShellStoragePaths.StartupAppearanceFile</c>。
    /// </remarks>
    public string SplashStyle
    {
        get;
        set => Set(ref field, value);
    } = SplashStyles.Classic;

    /// <summary>
    /// 是否启用 GPU 硬件加速渲染;默认开启。关闭后改用软件渲染。
    /// </summary>
    /// <remarks>
    /// 这是目前最大的一项内存开关:开启时显卡驱动会把它自己的着色器编译器等一大批模块映射进
    /// 本进程(实测 Intel 核显上 igc64.dll 一个就 82MB),空载常驻约 376MB;软件渲染下约 206MB,
    /// 相差 170MB。代价是滚动与全屏 TUI 重绘由 CPU 承担。终端以文本为主,多数机器上感知不到差别,
    /// 但显卡好、内存充裕时保持开启更顺滑。改动需重启生效。
    /// </remarks>
    public bool HardwareAcceleration
    {
        get;
        set => Set(ref field, value);
    } = true;

    // “记住上次”窗口状态的持久化槽位(不出现在设置界面,由主窗口关闭时回写)。
    /// <summary>「记住上次」窗口宽度的持久化槽位(由主窗口关闭时回写)。</summary>
    public double LastWindowWidth
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>「记住上次」窗口高度的持久化槽位(由主窗口关闭时回写)。</summary>
    public double LastWindowHeight
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>「记住上次」窗口是否最大化的持久化槽位(由主窗口关闭时回写)。</summary>
    public bool LastWindowMaximized
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 「记住上次」窗口左上角横坐标的持久化槽位(屏幕物理像素,由主窗口关闭时回写)。
    /// <c>null</c> = 还没记过,启动时居中;0 是合法坐标,不能拿它当「没记过」。
    /// </summary>
    public int? LastWindowX
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>「记住上次」窗口左上角纵坐标的持久化槽位,口径同 <see cref="LastWindowX" />。</summary>
    public int? LastWindowY
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 终端配色是否跟随当前界面主题(即用主题配套的那套终端方案)。
    /// <para>
    /// <c>null</c> = 配置里没有这一项(1.4.x 及更早):按老口径推断 —— 那时"跟随"是**隐式**
    /// 编码为「颜色与出厂 Dracula 完全一致」。判定见 <see cref="TerminalColorScheme.FollowsTheme" />。
    /// 因此这里**不能**给初值:给了 true,老用户自定义过的配色会被当成跟随态一并丢掉。
    /// </para>
    /// <para>
    /// 这一项之所以必须显式存在:老口径下「用户明确选了 Dracula」与「跟随主题」写出来的设置
    /// 一模一样,于是在配套方案不是 Dracula 的主题(VelaLight、Nord…)上选 Dracula 会毫无反应。
    /// </para>
    /// </summary>
    public bool? TerminalColorsFollowTheme
    {
        get;
        set => Set(ref field, value);
    }

    // 终端颜色(默认 = Dracula 官方 Windows Terminal 方案)
    /// <summary>终端前景(文本)颜色(十六进制)。</summary>
    public string TerminalForeground
    {
        get;
        set => Set(ref field, value);
    } = "#F8F8F2";

    /// <summary>终端背景颜色(十六进制)。</summary>
    public string TerminalBackground
    {
        get;
        set => Set(ref field, value);
    } = "#282A36";

    /// <summary>终端光标颜色(十六进制)。</summary>
    public string CursorColor
    {
        get;
        set => Set(ref field, value);
    } = "#F8F8F2";

    /// <summary>终端选区高亮颜色(十六进制)。</summary>
    public string SelectionColor
    {
        get;
        set => Set(ref field, value);
    } = "#44475A";

    /// <summary>ANSI 标准色(0-7)调色板,共 8 个十六进制颜色。</summary>
    public List<string> AnsiNormal
    {
        get;
        set => Set(ref field, value);
    } = ["#21222C", "#FF5555", "#50FA7B", "#F1FA8C", "#BD93F9", "#FF79C6", "#8BE9FD", "#F8F8F2"];

    /// <summary>ANSI 高亮色(8-15)调色板,共 8 个十六进制颜色。</summary>
    public List<string> AnsiBright
    {
        get;
        set => Set(ref field, value);
    } = ["#6272A4", "#FF6E6E", "#69FF94", "#FFFFA5", "#D6ACFF", "#FF92DF", "#A4FFFF", "#FFFFFF"];
}

/// <summary>设置 - 终端(设计 08FpM;字体/字号/回滚沿用 AppSettings 顶层字段)。</summary>
public class TerminalBehaviorOptions : ObservableOptions
{
    /// <summary>行间距倍数;1.0 = 字体自然行高(与历史版本渲染一致)。</summary>
    public double LineHeight
    {
        get;
        set => Set(ref field, value);
    } = 1.0;

    /// <summary>
    /// 终端正文四周的内边距(px,0 = 历史行为)。留白从可用宽高中扣除后再算列/行数,
    /// 因此加大内边距会相应减少可显示的列与行。右侧另有一条固定的滚动条留白带
    /// (<c>VelaTerminalControl.DefaultRightPadding</c>),本项在其之外叠加。
    /// </summary>
    public double Padding
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 新连接的远程会话是否自动打开 SFTP 文件浏览器。只决定标签首次连接时面板的
    /// 初始状态,保存后即对之后的新连接生效;本项只由用户在设置页改动,标签上手动
    /// 开/关面板不会回写它(#377)。每个标签此后的开/关由用户在该标签上
    /// 的操作各自记忆,互不影响。面板不显示时不做任何 SFTP 拉取(文件列表、
    /// 属主/属组等),首次展开才加载。
    /// </summary>
    public bool AutoOpenFileBrowser
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 本地回显:终端把键入的可见字符自己显示一份,不等对端回传。
    /// <para>
    /// 默认关闭。SSH 场景下远端 shell 自己会回显,开了会**每个字符显示两遍**;
    /// 它是给对端不回显的链路用的(Telnet 半双工、串口设备)。
    /// 主机若以 <c>CSI 12 l</c> 复位 SRM 显式要求终端回显,即便本项为关也会生效。
    /// </para>
    /// </summary>
    public bool LocalEcho
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>光标形状(如 bar / block / underline)。</summary>
    public string CursorStyle
    {
        get;
        set => Set(ref field, value);
    } = "bar";

    /// <summary>光标是否闪烁。</summary>
    public bool CursorBlink
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>终端响铃行为(唯一权威):system(系统提示音)/ none(不提示)/ visual(视觉闪烁)。</summary>
    public string BellMode
    {
        get;
        set => Set(ref field, value);
    } = "system";

    /// <summary>
    /// 允许远端程序通过 OSC 52 写入本机剪贴板。默认关闭,避免不可信终端输出实施剪贴板投毒。
    /// </summary>
    public bool AllowRemoteClipboardWrite
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>后台标签收到响铃时是否闪烁标签提示。</summary>
    public bool TabFlashAlert
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 旧版“视觉闪烁”独立开关,仅作为迁移槽位保留(读旧配置用);
    /// 运行时不再消费,载入时经 <see cref="AppSettings.Normalize" /> 并入 <see cref="BellMode" />。
    /// </summary>
    public bool VisualBell { get; set; }

    /// <summary>开 = 新输出把翻看历史的视图拉回底部;关 = 保持锚定(#15 的既有行为)。</summary>
    public bool ScrollOnOutput
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 开 = 在备用屏(vim / less / man 等全屏程序)里滚轮转成光标上下键发给应用。
    /// 备用屏没有回滚区,关掉时未开鼠标追踪的程序里滚轮完全没反应。
    /// 默认开,与 xterm(alternateScroll)/ Windows Terminal / iTerm2 一致;
    /// 应用还能用 <c>CSI ?1007 l</c> 单独关掉自己那一份。
    /// </summary>
    public bool AlternateScroll
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>开 = 每行左侧显示 [HH:mm:ss.fff] 收行时间(默认关,占用左侧宽度)。与 <see cref="ShowLineNumber" /> 独立。</summary>
    public bool ShowLineTimestamp
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>开 = 行时间戳精确到毫秒 [HH:mm:ss.fff];关 = 只到秒 [HH:mm:ss](默认开,issue #460)。</summary>
    public bool ShowLineTimestampMillis
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>开 = 每行左侧显示缓冲区行号(默认关,占用左侧宽度)。与 <see cref="ShowLineTimestamp" /> 独立。</summary>
    public bool ShowLineNumber
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>开 = 侧栏显示折叠标记列,可折叠标记之前的历史内容(WindTerm 式,默认关)。与 <see cref="ShowFoldGuideLine" /> 独立。</summary>
    public bool ShowFoldMarker
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 开 = 侧栏与正文之间显示一条竖直分隔线(默认关)。原先是折叠列的一部分,开了折叠才有;
    /// #586 拆成独立开关,只要线不要折叠的人不再被折叠方框误伤。
    /// </summary>
    public bool ShowFoldGuideLine
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// <see cref="ShowFoldGuideLine" /> 从折叠里拆出来时的一次性迁移标记。拆之前开着折叠的人一直看得到这条线,
    /// 迁移时让线跟着折叠走一次,之后两个开关各听各的(见 <see cref="AppSettings.Normalize" />)。
    /// </summary>
    public bool FoldGuideLineMigrated { get; set; }

    /// <summary>开 = 在侧栏与命令输出之间插入约 5px 的空白间隔(默认关)。</summary>
    public bool GutterBlank
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>按键输入时是否把视图滚回底部。</summary>
    public bool ScrollOnKeystroke
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 选中即复制(默认开,设计 §8):开 = 松开鼠标/双击选词后选中内容自动进剪贴板;
    /// 关 = 选中只高亮不复制,复制需 Ctrl+Shift+C。
    /// </summary>
    public bool CopyOnSelect
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>是否右键点击即粘贴剪贴板内容。</summary>
    public bool RightClickPaste
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>复制时是否去除每行末尾空白。</summary>
    public bool TrimTrailingWhitespaceOnCopy
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>双击是否按单词选中。</summary>
    public bool DoubleClickSelectsWord
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>粘贴多行内容前是否弹出确认。</summary>
    public bool ConfirmMultilinePaste
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 键入 <c>cd</c> 参数时按 shell 上报的当前目录列出子目录(行内幽灵 + 多个候选时自动弹出列表)。
    /// 关掉后 <c>cd</c> 只按命令历史给幽灵,不读文件系统、不开 SFTP。
    /// </summary>
    public bool DirectoryCompletion
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>是否启用输入法(IME)支持。</summary>
    public bool ImeSupport
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 选中时 Ctrl+C 复制(默认关):开 = 有选区时 Ctrl+C 复制选中内容而不发送中断,
    /// 无选区仍发送中断;关 = Ctrl+C 始终发送中断信号 ^C。
    /// </summary>
    public bool CtrlCCopiesWhenSelected
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// macOS 上哪只 Option 键作 Meta 键(按下时字符前加 ESC,bash 的 Option+B / Option+F 按词移动靠它,#917):
    /// off(两只都打字符)/ left(默认:左 Option 作 Meta,右 Option 打字符)/ right / both。
    /// Windows / Linux 上 Alt 一律作 Meta,本项不起作用。
    /// </summary>
    public string MacOptionKey
    {
        get;
        set => Set(ref field, value);
    } = "left";

    /// <summary>
    /// 连接/重连成功后执行的用户初始化命令(空 = 不注入任何命令)。
    /// 静默注入远端 shell(回显被抑制,不在终端显示)。
    /// </summary>
    public string StartupCommand
    {
        get;
        set => Set(ref field, value);
    } = "";

    /// <summary>
    /// 连接后静默注入目录上报钩子(OSC 7),默认开(#286)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 注入哪一段由 <c>RemoteShellProbe</c> 探出的 shell 种类决定(bash / zsh / fish /
    /// POSIX sh 各一段,见 <c>ShellIntegrationScript</c>);探不出种类、或对端是
    /// cmd.exe / PowerShell 时一个字节都不发(#305)。
    /// </para>
    /// <para>
    /// 关 = 连探针那条 exec 通道都不开,终端里再不会出现那串
    /// <c>test -n "$BASH_VERSION" &amp;&amp; eval ...</c>;代价是 SFTP 文件浏览器的
    /// 「跟随终端目录」(map-pin)拿不到 cwd,除非用户自己的提示符发
    /// OSC 7 / 633 / 1337 / 9;9 —— 那几种解析端照样认。
    /// </para>
    /// </remarks>
    public bool ReportWorkingDirectory
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 终端输出规则(设置 → 输出规则):用户自己的高亮与自动应答,共用一张表(见 <see cref="OutputRule" />)。
    /// 出厂为空 —— 默认没有任何触发器;内置的语义高亮(URL / IP / 错误词…)不在这张表里,照旧生效。
    /// </summary>
    /// <remarks>
    /// 放在终端这一块里而不是另起一块:导出 / 导入、审计按「终端」分类走,云同步随应用设置走,
    /// 不必在 <see cref="SettingsCategories" /> 里再登记一类。整表替换才触发变更通知。
    /// </remarks>
    public List<OutputRule> OutputRules
    {
        get;
        set => Set(ref field, value ?? []);
    } = [];

    /// <summary>
    /// 默认本地 Shell 标识(如 pwsh / powershell / cmd / wsl / gitbash);留空 = 自动取本机探测到的第一项。
    /// </summary>
    public string DefaultLocalShellId
    {
        get;
        set => Set(ref field, value ?? string.Empty);
    } = string.Empty;

    /// <summary>
    /// Windows 本地 Shell(PowerShell / CMD / Git Bash)的默认启动目录;留空 = 用户主目录。
    /// </summary>
    public string LocalShellStartupDirectory
    {
        get;
        set => Set(ref field, value ?? string.Empty);
    } = string.Empty;

    /// <summary>
    /// WSL 的默认启动目录;留空或 <c>~</c> = Linux 发行版家目录。
    /// </summary>
    public string WslStartupDirectory
    {
        get;
        set => Set(ref field, value ?? string.Empty);
    } = string.Empty;

    /// <summary>
    /// 是否在「▾」菜单、命令面板与本地文件栏右键里列出「以管理员身份运行」的本地终端(#854,仅 Windows)。
    /// 默认列出 —— 每开一个都要过 UAC,入口本身不放开任何权限;不想看到的人在设置里关掉。
    /// 企业要整体禁用走策略(<c>HKLM\SOFTWARE\Policies\VelaShell</c> 的 <c>DisableElevatedLocalShell</c>),不靠这个开关。
    /// </summary>
    public bool ShowElevatedLocalShells
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 标签栏「+」主按钮的动作:<see cref="TabPlusActions.Connection" />(新建连接,默认)
    /// 或 <see cref="TabPlusActions.LocalShell" />(直接打开默认本地终端)。旁边的「▾」不受影响。
    /// </summary>
    public string TabPlusAction
    {
        get;
        set => Set(ref field, value ?? TabPlusActions.Connection);
    } = TabPlusActions.Connection;
}

/// <summary><see cref="TerminalBehaviorOptions.TabPlusAction" /> 的取值。</summary>
public static class TabPlusActions
{
    /// <summary>「+」打开新建连接对话框(默认)。</summary>
    public const string Connection = "connection";

    /// <summary>「+」直接打开默认本地终端;本机没有本地 shell 时仍走新建连接。</summary>
    public const string LocalShell = "localShell";

    /// <summary>不认识的值一律当默认。</summary>
    public static string Normalize(string? value) =>
        string.Equals(value, LocalShell, StringComparison.OrdinalIgnoreCase) ? LocalShell : Connection;
}

/// <summary>设置 - 文件传输(设计 HGwa7)。</summary>
public class TransferOptions : ObservableOptions
{
    /// <summary>
    /// 下载文件保存到的本地默认目录;<b>留空 = 跟随系统"下载"文件夹</b>
    /// (由 <see cref="UserPathResolver.ResolveOrDownloads" /> 解析)。
    /// </summary>
    /// <remarks>
    /// 默认值不能写死成 <c>~/Downloads</c>:Windows 上"下载"文件夹可被用户改到别处,
    /// 写死之后无论用户怎么改都还是往 <c>%USERPROFILE%\Downloads</c> 里放(#257)。
    /// </remarks>
    public string LocalDownloadDirectory
    {
        get;
        set => Set(ref field, value);
    } = string.Empty;

    /// <summary>同时进行的最大传输任务数。</summary>
    public int MaxConcurrentTransfers
    {
        get;
        set => Set(ref field, value);
    } = 3;

    /// <summary>传输时是否保留文件的原始时间戳。</summary>
    public bool PreserveTimestamps
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// SFTP 上传完、关闭之前要求服务端把文件落盘(<c>fsync@openssh.com</c>)。默认关:每个文件多一次往返,
    /// 还要等服务端的磁盘;配置文件、备份这类「传完之后服务器断电也不能丢」的才值得。服务端不支持时跳过。
    /// </summary>
    public bool FsyncAfterUpload
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>传输完成时是否弹出通知。</summary>
    public bool NotifyOnComplete
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>ask / overwrite / skip / rename。</summary>
    public string ConflictPolicy
    {
        get;
        set => Set(ref field, value);
    } = "ask";

    /// <summary>显示隐藏文件:文件浏览器工具栏切换会写回本设置(设置审计 C-04)。</summary>
    public bool ShowHiddenFiles
    {
        get;
        set => Set(ref field, value);
    }

    // —— 文件浏览器的列显示(表头右键切换即写回,与工具栏开关同构,设置审计 C-04)。
    //    “文件名”列不在其列:它是行的标识,关掉就只剩一排没有主语的元数据。

    /// <summary>文件浏览器是否显示“大小”列。</summary>
    public bool ShowSizeColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件浏览器是否显示“权限”列。</summary>
    public bool ShowPermissionsColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件浏览器是否显示“所有者”列。</summary>
    public bool ShowOwnerColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件浏览器是否显示“用户组”列。</summary>
    public bool ShowGroupColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件浏览器是否显示“类型”列。</summary>
    public bool ShowTypeColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件浏览器是否显示“修改时间”列。</summary>
    public bool ShowModifiedColumn
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>遗留字段(设置审计 M-02):早期与 <see cref="ResumeEnabled" /> 并存的重复开关,仅保留持久化兼容,运行时不消费。</summary>
    public bool AutoResume { get; set; } = true;

    /// <summary>是否启用传输带宽限速。</summary>
    public bool BandwidthLimitEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>上传速度上限(MB/s),0 = 不限。</summary>
    public int UploadLimitMBps
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>下载速度上限(MB/s),0 = 不限。</summary>
    public int DownloadLimitMBps
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>是否记录文件传输日志。</summary>
    public bool TransferLogging
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>文件传输日志保留天数(区别于终端会话日志的保留天数,设置审计 N-08/N-09)。</summary>
    public int TransferLogRetentionDays
    {
        get;
        set => Set(ref field, value);
    } = 7;

    /// <summary>传输日志的存放目录。</summary>
    public string LogDirectory
    {
        get;
        set => Set(ref field, value);
    } = "~/.velashell/logs";

    /// <summary>
    /// 断点续传(设置 → 文件传输 → 恢复中断的传输):检测到部分传输文件时自动从上次位置续传。
    /// 开启时失败/取消留下的半截文件<b>有意保留</b>(它是续传素材);起点核实与安全回退见
    /// SftpService.ResolveUploadResumeAsync / ResolveDownloadResumeAsync。
    /// </summary>
    public bool ResumeEnabled
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 失败自动重试(设置 → 文件传输):断线、超时这类临时失败,同一个文件在原会话上最多再试几次;0 = 不重试。
    /// </summary>
    /// <remarks>
    /// 哪些失败算「临时」见 <c>TransferRetryPolicy</c>:权限拒绝、磁盘满、路径不存在、用户取消一律不重试。
    /// 两次之间按 1 s、2 s、4 s……翻倍退避(封顶 30 s)。重试时 <see cref="ResumeEnabled" /> 开着就从这个文件
    /// 自己已经传过去的地方接着传(起点照常核实),关着就整份重来。上下限与设置页一致(0–10,见 Normalize)。
    /// </remarks>
    public int TransferMaxRetries
    {
        get;
        set => Set(ref field, value);
    } = 3;

    /// <summary>
    /// 删除远端目录时先试一条 <c>rm -rf</c>(#474),而不是用 SFTP 逐个条目递归删。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 删一棵上万文件的目录树,SFTP 协议这条路要先把整棵树<b>列一遍</b>算总数(为了那根进度条),
    /// 再对每个条目发一次 <c>SSH_FXP_REMOVE</c>/<c>RMDIR</c> —— 往返次数与文件数成正比,
    /// 跨洋链路上就是以分钟计。<c>rm -rf</c> 是一次往返。
    /// </para>
    /// <para>
    /// 只在**有 exec 通道的 SSH 会话**上成立:独立 SFTP 配置、FTP、S3 等插件协议没有命令通道,
    /// 一律照旧走 SFTP 递归。命令不存在(非 Unix 主机)、被策略禁掉、或只删了一半就退非零码时,
    /// 同样自动回退到 SFTP 递归 —— 回退路径会把真正的失败原因带出来。
    /// </para>
    /// <para>
    /// 代价是这条路上<b>没有逐条进度</b>(远端一条命令,中途无从计数),进度条转为不确定态;
    /// 取消只能关掉通道,远端的 rm 可能已经删完。删除前的二次确认不受影响,照旧。
    /// </para>
    /// </remarks>
    public bool UseRecursiveDeleteCommand
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 临时文件清理(设置 → 文件传输):失败/取消时删除半截目标文件(上传删远端、下载删本地)。
    /// 仅在 <see cref="ResumeEnabled" /> 关闭时生效 —— 续传开启时半截文件是续传素材,不清理。
    /// </summary>
    public bool AutoCleanTempFiles
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// SFTP「使用默认编辑器打开」调用的程序(命令名或完整路径,如 notepad、
    /// notepad++、"C:\Program Files\Notepad++\notepad++.exe")。空 = 未配置。
    /// </summary>
    public string DefaultEditorPath
    {
        get;
        set => Set(ref field, value);
    } = "";

    /// <summary>
    /// 编辑后自动上传(设置 → 文件传输):远程文件的本地副本一保存就传回服务器。
    /// </summary>
    /// <remarks>
    /// <b>关掉 = 根本不监视</b>:本地副本随便改,一个字节也不回传(想同步就手动上传那个文件)。
    /// 刻意不做成"攒着等人点一下" —— 界面上没有任何手动上传的入口,那笔账就没有出口;
    /// 而收尾时若把它补传上去,开关写着"不自动上传"、关掉标签页却传了,那是骗人。
    /// 默认开启:这是这条链路存在的理由。生产机上不想手一抖就写过去的人才关它。
    /// <para>
    /// <b>只管外部编辑会话</b>(<c>RemoteEditSessionManager</c>:配置的编辑器、系统默认程序,含双击走这两种的情形)。
    /// 内置编辑器(右键「打开」、双击选了内置编辑器)不经监视:用户点「保存」就是明确要写回,这个开关不拦 ——
    /// 设置页的说明照这个口径写,别写成「一律不回传」。
    /// </para>
    /// </remarks>
    public bool AutoUploadOnEdit
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 双击远端文件时做什么:<c>system</c>(系统默认程序,默认)、<c>builtin</c>(内置编辑器)、
    /// <c>editor</c>(<see cref="DefaultEditorPath" /> 配置的编辑器)。
    /// </summary>
    /// <remarks>
    /// 三者都会侦听保存并自动回传(#396),区别只在"谁来打开"。默认保持 <c>system</c>:
    /// 改默认值等于动所有存量用户的肌肉记忆,而这个 issue 要修的是回传,不是打开方式。
    /// </remarks>
    public string DoubleClickAction
    {
        get;
        set => Set(ref field, value);
    } = "system";

    /// <summary>
    /// 终端内 ZMODEM 文件传输(<c>rz</c>/<c>sz</c>,仅对 SSH 交互式会话生效)。
    /// 出厂默认关闭:避免不可信输出被动触发文件框,且正常走 SFTP 时零热路径开销;
    /// 堡垒机禁用 SFTP 时可全局打开,或在单条 SSH 连接的「SSH」页签按连接单独开启。
    /// </summary>
    public bool ZModemEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// ZMODEM 传输时默认转义全部控制字符(<c>ESCCTL</c>,对应 <c>rz -e</c>/<c>sz -e</c>)。
    /// 堡垒机审计代理或对控制字符敏感的链路打开此项可显著降低乱码与断传概率;默认关闭。
    /// </summary>
    public bool ZModemEscapeAllControl
    {
        get;
        set => Set(ref field, value);
    }
}

/// <summary>设置 - 安全审计(设计 glqQE;策略项持久化,审计数据在 SonnetDB audit_log)。</summary>
public class SecurityOptions : ObservableOptions
{
    /// <summary>
    /// 会话录制总开关(设置 → 安全审计 / 回放中心标题栏)。默认关闭:录制把终端原始输出
    /// 整份落库,一天挂几个会话就是几个 GB,默认开着等于替用户把磁盘吃满。要用的人自己开。
    /// </summary>
    public bool RecordProductionSessions { get; set; }

    /// <summary>
    /// 录制"改为默认关闭"的一次性迁移标记。此开关早年默认开启且从未征求过用户同意,
    /// 存量配置里的 <see langword="true" /> 分不清是用户选的还是旧默认值带的 ——
    /// 于是统一关一次并打上标记,之后完全听用户的(见 <see cref="AppSettings.Normalize" />)。
    /// </summary>
    public bool RecordingOptInMigrated { get; set; }

    /// <summary>规划中(输入脱敏,依赖会话录制):仅持久化,不出现在设置界面(设置审计 R-12)。</summary>
    public bool MaskSensitiveInput { get; set; } = true;

    /// <summary>
    /// 会话日志与会话录制落盘前,遮盖输出里形如口令、令牌、私钥的片段(<c>SessionOutputMasker</c>;设置 → 安全审计)。
    /// 默认开:记录是给事后看的,<c>cat .env</c> 的原文没必要跟着落盘。屏幕显示不受影响;只对之后开始的记录生效。
    /// </summary>
    public bool MaskSecretsInCaptures { get; set; } = true;

    /// <summary>审计日志与连接历史的默认保留天数。</summary>
    public const int DefaultAuditLogRetentionDays = 180;

    /// <summary>审计日志与连接历史的保留上限(十年)。</summary>
    public const int MaxAuditLogRetentionDays = 3650;

    /// <summary>提权(sudo)限时免批自动认证的默认有效时长(分钟)。</summary>
    public const int DefaultSudoAutoAuthMinutes = 15;

    /// <summary>提权(sudo)限时免批自动认证的最大有效时长(分钟)。</summary>
    public const int MaxSudoAutoAuthMinutes = 60;

    /// <summary>
    /// 是否开启提权(sudo)限时免批自动认证(设置 → 常规 → 隐私与安全,归属敏感安全分类)。
    /// 默认关闭:开启后同一条活 SSH 连接首次人工批准并验证通过 sudo 密码后,有效期内后续提权命令自动批准并自动认证;
    /// 密码仅以临时密钥加密保存在宿主内存中,断线、关标签或主密码锁定时立即清零。
    /// </summary>
    public bool SudoAutoAuthEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>提权(sudo)限时免批自动认证的有效时长(分钟,1–60,默认 15)。</summary>
    public int SudoAutoAuthMinutes
    {
        get;
        set => Set(ref field, value);
    } = DefaultSudoAutoAuthMinutes;

    /// <summary>
    /// 审计日志(<c>audit_log</c>)与连接历史(<c>conn_history</c>)保留多少天;启动时删掉更早的记录
    /// (见 <see cref="Data.AuditRetention" />)。
    /// </summary>
    /// <remarks>
    /// 默认半年:审计要能回头查「上个季度谁连过哪台」,又不该像原先那样只增不减。
    /// 区间 1–3650,与设置页 <c>NumericUpDown</c> 同一口径(<see cref="AppSettings.Normalize" /> 钳位)。
    /// </remarks>
    public int AuditLogRetentionDays
    {
        get;
        set => Set(ref field, value);
    } = DefaultAuditLogRetentionDays;

    /// <summary>
    /// 首次连接一台没见过的主机时,是否弹窗让用户核对指纹。默认开,与 OpenSSH 的
    /// <c>StrictHostKeyChecking=ask</c> 一致;关掉就是首次使用即信任(TOFU):第一次见到的钥直接永久记下。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 早先默认关,而用户手册一直说首次连接会弹窗核对 —— 维护者 2026-10-25 定为改代码对齐手册。
    /// TOFU 的问题在于第一次就是最该核对的时候:路上有人时,记下的正是冒名的那把钥,之后每次都「校验通过」。
    /// </para>
    /// <para>
    /// 自动重连(断线倒计时、睡眠唤醒、隧道自动恢复)没有人在等,本该弹窗的一律直接拒绝、不弹
    /// (<see cref="ConnectionInfo.IsAutomaticReconnect" />);用户手动重连时再核对。
    /// 存量配置里的 <see langword="false" /> 统一打开一次,见 <see cref="FirstFingerprintDefaultMigrated" />。
    /// </para>
    /// </remarks>
    public bool ConfirmFirstFingerprint
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// <see cref="ConfirmFirstFingerprint" />「改为默认开启」的一次性迁移标记。
    /// 存量配置里落盘的 <see langword="false" /> 分不清是用户选的还是旧默认值带的,
    /// 于是统一打开一次并打上标记,之后完全听用户的(见 <see cref="AppSettings.Normalize" />)。
    /// </summary>
    public bool FirstFingerprintDefaultMigrated { get; set; }

    /// <summary>
    /// 主机指纹变化时是否**直接阻断**(不询问)。默认关闭:变更走确认弹窗,由用户当场裁决
    /// (与 PuTTY / Xshell / SecureCRT 一致)。
    /// </summary>
    /// <remarks>
    /// 早先默认开启,于是"换了台机器、IP 没变"这种最常见的正当变更被当成一条连接错误报出来,
    /// 用户唯一的出路是去删 <c>.velashell</c> 里的记录(#476)。阻断本身仍留着给要严格 fail-closed
    /// 的人用,只是不再是默认。
    /// </remarks>
    public bool BlockOnFingerprintChange
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// <see cref="BlockOnFingerprintChange" />「改为默认不阻断」的一次性迁移标记。
    /// 存量配置里的 <see langword="true" /> 分不清是用户选的还是旧默认值带的,
    /// 于是统一关一次并打上标记,之后完全听用户的(见 <see cref="AppSettings.Normalize" />)。
    /// </summary>
    public bool FingerprintChangeDefaultMigrated { get; set; }

    /// <summary>安全事件发生时是否在应用内弹出告警。</summary>
    public bool AlertInApp
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>安全事件发生时播放系统提示音(作用域是主机指纹等安全事件,设置审计 N-02)。</summary>
    public bool AlertSound
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>安全事件发生时是否推送到 Webhook。</summary>
    public bool AlertWebhook
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>接收安全告警的 Webhook 地址(空 = 未配置)。</summary>
    public string WebhookUrl
    {
        get;
        set => Set(ref field, value);
    } = "";

    // 外部拉起(Xshell 兼容登录):第三方安全软件/堡垒机网页按 Xshell 的调用约定
    // (-url ssh://… / ssh:// 协议关联)拉起本应用去登录服务器。
    /// <summary>是否接受来自进程外的连接请求;关掉后 <c>-url</c> 与协议关联一律被忽略。</summary>
    public bool AllowExternalLaunch
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 外部拉起在连接前是否需要用户确认。默认开:凭据是别人递过来的,目标也是别人指定的,
    /// 没有这道确认,任何能在本机起进程的东西(包括浏览器里的一个链接)都能让终端静默连上任意主机。
    /// </summary>
    public bool ConfirmExternalLaunch
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 用户勾过「信任该目标,不再询问」的目标键(<c>scheme://user@host:port</c>)。
    /// 只记目标,**不记凭据**。
    /// </summary>
    public List<string> TrustedExternalLaunchTargets
    {
        get;
        // 旧配置里没有这一项、或 JSON 里显式写了 null 时归一为空表:
        // 消费方(外部拉起的确认闸门)直接 Contains/Add,不该为一条缺省字段做空判断。
        set => field = value ?? [];
    } = [];

    /// <summary>是否把 <c>ssh</c> / <c>sftp</c> 协议关联到本应用(Windows 写 HKCU,无需管理员)。</summary>
    public bool RegisterUrlProtocols
    {
        get;
        set => Set(ref field, value);
    }
}

/// <summary>设置 - 密钥管理(设计 UBP59)。</summary>
public class KeyOptions : ObservableOptions
{
    /// <summary>
    /// 新建连接时默认使用的密钥名称(~/.ssh 下的文件名)。null 归一为空串:
    /// “默认认证密钥”下拉在列表未就位/密钥被删除时会把 SelectedItem=null 写回来,
    /// 不允许它破坏模型的非空不变量。
    /// </summary>
    public string DefaultKeyName
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>
    /// 用私钥文件认证成功后,把这把私钥加进本机 ssh-agent(OpenSSH 的 <c>AddKeysToAgent yes</c>)。
    /// 默认关:往系统 agent 里放私钥是用户自己的决定,而 Windows 的 agent 会把它存进注册表、重启仍在。
    /// </summary>
    /// <remarks>
    /// 取代了旧字段 <c>AutoLoadToAgent</c>。旧字段默认 <see langword="true" /> 却从未有消费者,
    /// 存量配置里的那个 <c>true</c> 从来不是用户的选择 —— 换名字就是为了不把它当成同意。
    /// 旧键留在配置文件里会被反序列化忽略。
    /// </remarks>
    public bool AddKeysToAgent
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 「自动加载密钥到 Agent」加钥时附上目的地约束(OpenSSH 的 <c>ssh-add -h</c>,<c>restrict-destination-v00@openssh.com</c>):
    /// 这把钥在 agent 里只能用来以这个用户登录刚连上的那台主机(按这次连接核实过的主机钥认)。默认关。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 代价:经 agent 转发到远端之后,那边用不了这把钥(没有登记从那台主机出发的一跳)。
    /// 只有 OpenSSH 8.9 起的 ssh-agent 认这种约束;Windows 自带的 OpenSSH agent 与 Pageant 会拒收,
    /// 这时只记一行日志、不去掉约束重加(那样就违背了用户要的限制),连接照常。
    /// </para>
    /// <para>只在 <see cref="AddKeysToAgent" /> 开着时起作用;agent 里已经有这把钥时不重复加,原来那份的约束不变。</para>
    /// </remarks>
    public bool AddKeysToAgentRestrictDestination
    {
        get;
        set => Set(ref field, value);
    }
}

/// <summary>
/// 设置 - 网络代理:应用全部出站连接(SSH / FTP / HTTP 请求)共用的一份代理配置。
/// 仅 http / socks5 两种类型消费 Host/Port/Username/Password;none 与 system 不读它们。
/// </summary>
public class ProxyOptions : ObservableOptions
{
    /// <summary>代理类型:none(强制直连,默认)/ system(跟随系统代理)/ http(HTTP CONNECT)/ https(先与代理握 TLS 再 CONNECT,2026-12-05 起)/ socks5。</summary>
    /// <remarks>
    /// <para>
    /// 这几种模式只决定「VelaShell 自己连远程主机的第一跳 TCP 怎么走」,作用于**全部出站**
    /// (SSH / SFTP / FTP 控制与数据 / 更新检查 / Gist / 资讯源 / AI 插件 HTTP)。
    /// 隧道(<c>-L</c> / <c>-R</c> / <c>-D</c>)是**入站**,由 <see cref="TunnelType" /> 单独表达,
    /// 与这里无关。
    /// </para>
    /// <para>
    /// <b>默认 none(维护者 2026-11-15 定)。</b>不配置就直连,不隐式跟随系统代理。
    /// 注意 <c>VelaWebProxy.Install</c> 把本类型解析出的路由装成进程级 <c>HttpClient.DefaultProxy</c>,
    /// <b>顶掉 .NET 原本的系统代理</b>:需要经系统代理出网的用户必须在设置里显式选 system。
    /// </para>
    /// <para>
    /// <b>system 是解析器,不是协议</b>:读 OS 当前代理(Windows 为 Internet Settings,
    /// 含 PAC;其余平台为 <c>http_proxy</c> / <c>https_proxy</c> / <c>all_proxy</c>),
    /// 折成 http 或 socks5 再走;系统配的是 SOCKS 就按 SOCKS5,不硬套 HTTP CONNECT。
    /// 系统代理变更不需要重启:数据源是实时的,每次连接前重读。
    /// </para>
    /// </remarks>
    public string Type
    {
        get;
        set => Set(ref field, value ?? "none");
    } = "none";

    /// <summary>
    /// 默认值迁移标记。曾用于把老配置里的 none 一次性抬成 system;默认改回 none 后
    /// 迁移只打标记、不再改写类型,字段保留是为了兼容已落盘的配置。
    /// </summary>
    public bool DefaultsMigrated
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>代理服务器主机名或 IP(仅 http / socks5 类型消费)。</summary>
    public string Host
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>代理服务器端口(仅 http / socks5 类型消费);0 = 未配置。</summary>
    public int Port
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>代理认证用户名(空 = 不认证;仅 http / socks5 类型消费)。</summary>
    public string Username
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>代理认证密码(仅 http / socks5 类型消费)。</summary>
    public string Password
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>
    /// 是否使用代理执行 DNS 查找(默认开):开 = 把目标主机名交给代理端解析(SOCKS5 发域名、
    /// HTTP CONNECT 天然如此),本地不发 DNS 请求;关 = 本地先解析成 IP 再经代理连接。
    /// </summary>
    public bool ProxyDns
    {
        get;
        set => Set(ref field, value);
    } = true;
}

/// <summary>
/// 消息中心(侧边栏铃铛)的选项。
/// <para>
/// 默认订阅官方资讯源(<see cref="OfficialFeedUrl" />):安全资讯的价值在于「用户没去找的时候
/// 它自己到」,默认关掉等于绝大多数人永远收不到 CISA KEV 那几条「现在就有人在打这个洞」。
/// 代价必须说清楚,不能藏:每 <see cref="FeedIntervalHours" /> 小时一次的定期外呼是**默认发生**的,
/// 因而写进了 <c>PRIVACY.md</c> 的「网络连接」清单。**把地址清空,一个网络请求都不会发出** ——
/// 企业环境里要求客户端零外呼是正当诉求,那个退出口必须一直留着。
/// </para>
/// </summary>
public class NotificationOptions : ObservableOptions
{
    /// <summary>
    /// 官方资讯源(<see href="https://github.com/joesdu/velashell-feeds">velashell-feeds</see>):
    /// 聚合 CISA KEV + NVD 的漏洞情报,外加公告投放。<see cref="FeedUrl" /> 的默认值。
    /// </summary>
    public const string OfficialFeedUrl = "https://feeds.easilynet.top/feed.json";

    /// <summary>
    /// 资讯源地址(**仅 https**)。默认为 <see cref="OfficialFeedUrl" />;
    /// 留空 = 不订阅、不联网。可换成自行部署的源,格式见
    /// <c>Core/Notifications/AnnouncementFeedDocument</c> 的契约说明。
    /// </summary>
    public string FeedUrl
    {
        get;
        set => Set(ref field, value ?? "");
    } = OfficialFeedUrl;

    /// <summary>拉取间隔(小时);启动时先拉一次,之后按此节奏。下限 1 小时。</summary>
    public int FeedIntervalHours
    {
        get;
        set => Set(ref field, value < 1 ? 1 : value);
    } = 6;

    /// <summary>是否把「有可用更新」投进消息中心(本地检查,不依赖资讯源)。</summary>
    public bool NotifyUpdates
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>是否接收运营/推广类消息(资讯源里 kind = promotion 的条目)。</summary>
    public bool AllowPromotions
    {
        get;
        set => Set(ref field, value);
    } = true;
}

/// <summary>
/// 设置 - X Server:本机 X 服务端(Windows 上是用户自己装的 VcXsrv)的启动参数。
/// </summary>
/// <remarks>
/// <para>
/// 两种引擎(<see cref="Engine" />):内置的 X 服务端(<c>VelaShell.XServer</c>,默认,各平台可用),
/// 或者 Windows 上用户自己装的 VcXsrv —— 后者的参数由 <c>Core/XServer/XServerCommandLine</c> 翻成命令行。
/// 两者共用显示号、剪贴板与启动这几项;其余各项只对 VcXsrv 起作用。改动在下一次启动 X Server 时生效。
/// </para>
/// <para>
/// 字符串枚举(<see cref="WindowMode" />)磁盘上的内容拦不住,认不出来的值由
/// <see cref="AppSettings.Normalize" /> 回落到默认。
/// </para>
/// </remarks>
public class XServerOptions : ObservableOptions
{
    /// <summary>「自动」显示号:从 0 起挑第一个没人占用的。</summary>
    public const int AutoDisplayNumber = -1;

    /// <summary>显示号的上限(含)。设置页下拉给的是「自动 + 0..15」,自动模式也只在这个范围里找 —— 两处同一口径。</summary>
    public const int MaxDisplayNumber = 15;

    /// <summary>用哪个 X 服务端(<see cref="XServerEngines" />);默认内置。</summary>
    public string Engine
    {
        get;
        set => Set(ref field, value ?? XServerEngines.BuiltIn);
    } = XServerEngines.BuiltIn;

    /// <summary>VcXsrv 可执行文件的路径;留空 = 自动查找常见安装位置与 PATH。</summary>
    public string ExecutablePath
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>显示号(<c>:N</c> 里的 N);<see cref="AutoDisplayNumber" /> = 自动。</summary>
    public int DisplayNumber
    {
        get;
        set => Set(ref field, value);
    } = AutoDisplayNumber;

    /// <summary>
    /// 窗口模式:multiwindow(每个 X 窗口一个原生窗口,默认)/ windowed(一个大窗口)/
    /// nodecoration(一个无标题栏的大窗口)/ fullscreen / rootless(透明根窗口,需外部窗口管理器)。
    /// </summary>
    public string WindowMode
    {
        get;
        set => Set(ref field, value ?? "multiwindow");
    } = "multiwindow";

    /// <summary>剪贴板与 Windows 剪贴板互通(<c>-clipboard</c>)。</summary>
    public bool Clipboard
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 选中即复制:把 PRIMARY 选区也映射到 Windows 剪贴板(<c>-primary</c>);只在开了剪贴板时起作用。默认关(与内置 X 服务端的库默认一致):
    /// 开着时本机复制的内容在 X 程序里点一下鼠标中键就能粘出来,选中文字也随手改写系统剪贴板。
    /// </summary>
    public bool CopyOnSelection
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 内置 X Server:限制经 SSH 转发来的程序 —— 不能模拟输入(XTEST)、收不到原始按键事件、不能改输入设备。默认关(远端的 xdotool 靠 XTEST)。
    /// </summary>
    public bool RestrictForwardedClients
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 内置 X Server:每个 SSH 会话一个显示 —— 各会话的 X 程序彼此看不见窗口、读不到键盘与剪贴板、注入不了输入;本机的 X 程序照旧用共用的显示。
    /// 默认关(所有会话共用一个显示,与以往一样)。下次启动 X Server 时生效。
    /// </summary>
    public bool DisplayPerSession
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 内置 X Server:X 窗口里也用本机的输入法 —— 组好的字直接输入给远端程序(远端不用装 fcitx / ibus)。默认开;
    /// 关了之后 X 窗口里按键原样交给远端,远端自己的输入法框架照常工作。重启 X Server 后生效。
    /// </summary>
    public bool UseHostInputMethod
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 内置 X Server:告诉 X 程序有合成管理器(占住 <c>_NET_WM_CM_S0</c>)—— GTK 的圆角、Qt / Electron 的半透明窗口拿得到 alpha,
    /// 宿主按逐像素透明显示。默认关:带 alpha 的窗口要系统多合成一层,开销还没在真机上量过。重启 X Server 后生效。
    /// </summary>
    public bool CompositingManager
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 内置 X Server:经 SSH 转发来的 X 窗口在标题(以及任务栏、托盘图标的提示)前标出来源(<c>用户@主机:端口</c>)—— 同时转发几台主机时分得清,
    /// 远端程序画一个像本机凭据框的窗口也容易露馅(自己画标题栏的窗口只在任务栏上看得到)。本机直接连的程序不标。默认开,立即生效
    /// (运行中改了,开着的窗口当场改标题)。
    /// </summary>
    public bool ShowWindowSource
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 内置 X Server 在 Linux / macOS 上也开 TCP 端口(<c>127.0.0.1:6000+N</c>,要 cookie)。默认关:SSH 转发走进程内的连接器,本机程序走
    /// Unix 套接字(<c>DISPLAY=:N</c>,MIT-SHM 也能用),TCP 端口只是多一个本机别的进程、别的用户够得着的入口。经 TCP 连本机环回地址的程序
    /// (用主机网络的容器)才需要打开;桥接网络里的容器连不到环回地址,Linux 上把 <c>/tmp/.X11-unix</c> 挂进去用 <c>DISPLAY=:N</c>。
    /// Windows 上没有 Unix 套接字的 X 程序,TCP 一直开着,这一项不起作用。重启 X Server 后生效。
    /// </summary>
    public bool ListenTcpOnUnix
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>XKB 键盘布局(<c>-xkblayout</c>);留空 = 跟随 Windows 当前布局。</summary>
    public string KeyboardLayout
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>XKB 键盘型号(<c>-xkbmodel</c>);留空 = VcXsrv 默认(pc105)。</summary>
    public string KeyboardModel
    {
        get;
        set => Set(ref field, value ?? "");
    } = "pc105";

    /// <summary>捕获 Alt+Tab、Win 等 Windows 特殊按键并交给 X 程序(<c>-keyhook</c>)。</summary>
    public bool KeyHook
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>用 Windows 原生 WGL 做硬件加速 OpenGL(<c>-wgl</c>)。</summary>
    public bool NativeOpenGl
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// 关闭访问控制(<c>-ac</c>):任何能连到端口的主机都能在屏幕上开窗口、读键盘。
    /// </summary>
    /// <remarks>
    /// <b>默认关。</b>经 SSH X11 转发过来的连接在本机看来是 127.0.0.1,不需要它;
    /// 只有让局域网里的机器直连本机 X 服务端时才要打开。
    /// </remarks>
    public bool DisableAccessControl
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>附加给 VcXsrv 的原始参数,排在本页生成的参数之后(同一开关后写的覆盖先写的)。</summary>
    public string ExtraArguments
    {
        get;
        set => Set(ref field, value ?? "");
    } = "";

    /// <summary>VelaShell 启动时自动打开 X Server。</summary>
    public bool StartOnLaunch
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>显示 VcXsrv 自己的通知区域(托盘)图标(<c>-trayicon</c>)。</summary>
    public bool ShowTrayIcon
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// 开了 X11 转发的 SSH 会话连上时,X Server 没开就自动打开(本机 6000 端口已有别的 X 服务端时不插手)。
    /// </summary>
    public bool AutoStartForX11Forwarding
    {
        get;
        set => Set(ref field, value);
    } = true;
}

/// <summary>
/// 「快捷键」页的自定义键位。只存**改过的**那几条,没出现在这里的一律用出厂键位 ——
/// 出厂键位以后调整时,没改过的人自动跟上,改过的人保持自己的选择。
/// </summary>
/// <remarks>
/// 键是绑定 id(宿主 <c>ShortcutBindings</c> 里那张表的 <c>Id</c>,如 <c>palette.open</c>),
/// 值是 Avalonia 的手势写法(如 <c>Ctrl+Shift+P</c>);<b>空串 = 解绑</b>,那一按原样交给终端。
/// 认不出的 id 原样保留(可能是更新版本写的),认不出的手势按出厂键位处理。
/// </remarks>
public class ShortcutOptions : ObservableOptions
{
    /// <summary>绑定 id → 手势;空串表示解绑。整表替换才会触发变更通知。</summary>
    public Dictionary<string, string> Overrides
    {
        get;
        set => Set(ref field, value ?? []);
    } = [];
}
