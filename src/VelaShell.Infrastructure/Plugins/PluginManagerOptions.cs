using VelaShell.Core.Localization;
using VelaShell.Core.Services;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Commands;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Infrastructure.Plugins;

/// <summary>
/// <see cref="PluginManager" /> 的装配选项。可选服务缺席时对应能力退化
/// (会话列表为空、远程能力抛"能力不可用"),插件不因此崩溃 —— 便于 headless 测试。
/// </summary>
public sealed class PluginManagerOptions
{
    /// <summary>独立上传的逐任务可信授权闸;未配置时上传失败关闭,不影响旧文件 API。</summary>
    public PluginPermissionGate? UploadPermissions { get; init; }

    /// <summary>
    /// 插件发往消息中心的通知(与界面能力共用同一个实例);卸载插件时经它删掉那个插件发过的消息与静音记录。
    /// 缺省时不清理(headless 测试路径,也没有消息中心)。
    /// </summary>
    public PluginNotificationService? Notifications { get; init; }

    /// <summary>
    /// 插件在「插件管理」那一行上的状态(与界面能力共用同一个实例);卸载插件时经它删掉存下的那一句。
    /// 缺省时不清理(headless 测试路径)。
    /// </summary>
    public PluginStatusService? Statuses { get; init; }

    /// <summary>插件发现根目录(按序;同 id 先到先得)。不存在的目录自动跳过。</summary>
    public required IReadOnlyList<string> PluginRoots { get; init; }

    /// <summary>
    /// 开发期插件根目录:与 <see cref="PluginRoots" /> 同样被扫描(排在其后),但发现出的插件
    /// 会被标记为 <see cref="PluginDescriptor.IsDevelopment" />,在管理页显示 DEV 角标。
    /// 用途是把插件工程的 <c>bin/Debug/net11.0</c> 直接挂进宿主 —— 改完 <c>dotnet build</c>
    /// 重启即生效,不必打包、不必安装。来源见 <see cref="DevPluginRootResolver" />。
    /// </summary>
    public IReadOnlyList<string> DevPluginRoots { get; init; } = [];

    /// <summary>
    /// 开发期插件的影子副本根目录。非空时,来自 <see cref="DevPluginRoots" /> 的插件
    /// 在装载前被整份复制到 <c>&lt;root&gt;/&lt;pluginId&gt;/</c> 再从副本加载。
    /// <para>
    /// 为的是 Windows 上的文件锁:ALC 用 <c>LoadFromAssemblyPath</c> 装载,插件活着时
    /// 入口 dll 的句柄不放,于是内环退化成"关掉宿主 → 重编 → 再启动"。从副本装载后,
    /// 工程的 <c>bin</c> 随时可以重编,改完点一下"重新加载"即可(见 <see cref="PluginManager.ReloadAsync" />)。
    /// </para>
    /// <para>缺省(<see langword="null" />)时就地装载,行为与影子拷贝引入前一致。</para>
    /// </summary>
    public string? DevShadowRootDirectory { get; init; }

    /// <summary>
    /// 已安装(<see cref="UserPluginRoot" /> 下)进程内插件的影子副本根目录。非空时,这类插件在装载前
    /// 被整份复制到 <c>&lt;root&gt;/&lt;pluginId&gt;/gen-GUID</c> 再从副本加载。
    /// <para>
    /// 与 <see cref="DevShadowRootDirectory" /> 同一个理由,只是锁的是安装目录:ALC 的卸载要等 GC 真正回收才放句柄,
    /// 而插件只要漏一个静态事件 / 计时器,它的 ALC 就永远收不回来 —— 安装目录随之被锁到宿主退出,
    /// 表现为「停用了、连接也断了,更新仍报 Access denied,必须重启宿主」。从副本装载后,
    /// 安装目录在任何时刻都可以被整体换名(升级)或删除(卸载),不再取决于插件有没有漏引用。
    /// </para>
    /// <para>隔离插件不走这条:它的进程被杀掉时句柄随之释放。缺省(<see langword="null" />)时就地装载。</para>
    /// </summary>
    public string? InstalledShadowRootDirectory { get; init; }

    /// <summary>
    /// 开发期插件的禁用登记文件(每行一个插件 id)。已安装插件的禁用标记写在插件目录里,
    /// 但开发期插件的目录是构建产物目录,写进去只会让人困惑(重编后标记还在)。
    /// 缺省时开发期插件的禁用状态不持久(仅本次运行有效)。
    /// </summary>
    public string? DevDisabledStateFile { get; init; }

    /// <summary>
    /// 应用自带插件(不在 <see cref="UserPluginRoot" /> 下的正式插件)的禁用登记文件(每行一个插件 id)。
    /// 自带插件装在安装目录里,那里通常只读(Program Files、签过名的 .app、商店包),
    /// 而且每次升级 VelaShell 都会被整体替换 —— <c>.disabled</c> 标记要么写不进,要么活不过一次升级。
    /// 缺省时退回写插件目录里的标记(headless 测试路径)。
    /// </summary>
    public string? DisabledStateFile { get; init; }

    /// <summary>
    /// 统计插件名下开着的标签(工作台文档、协议会话…)的宿主侧来源。插件自己弹出的面板由它的
    /// 界面能力实例统计(<see cref="UiFactory" /> 产出的实例实现 <see cref="IPluginSurfaceSource" /> 即可),
    /// 不必登记在这里。缺省为空(headless 测试路径:管理页一律按"后台运行"显示已激活插件)。
    /// </summary>
    public IReadOnlyList<IPluginSurfaceSource> SurfaceSources { get; init; } = [];

    /// <summary>
    /// 是否监视开发期插件根,检测到构建产物变化后自动重载(启动参数 <c>--dev-watch</c>)。
    /// 默认关:文件监视器在共享盘/网络盘上会抖,不该是所有人默认承担的成本。
    /// </summary>
    public bool DevAutoReload { get; init; }

    /// <summary>
    /// 诊断文件目录(等待调试器的隔离插件在此落一个 <c>plugin-host-&lt;id&gt;.pid</c>)。
    /// 缺省时不落文件,pid 仍会打进日志。
    /// </summary>
    public string? DiagnosticsDirectory { get; init; }

    /// <summary>
    /// 每插件一份的日志文件(插件管理页「查看日志」读它)。缺省时插件日志只进宿主的诊断日志(headless 测试路径)。
    /// </summary>
    public PluginLogFiles? LogFiles { get; init; }

    /// <summary>插件私有数据根目录:每插件一个 <c>&lt;root&gt;/&lt;pluginId&gt;/</c> 子目录。</summary>
    public required string DataRootDirectory { get; init; }

    /// <summary>
    /// 用户可写的插件安装根目录(<c>.vpx</c> 安装落此处;仅此目录下的插件可卸载)。
    /// 应用自带插件(<c>&lt;应用目录&gt;/plugins</c>)只读,不可卸载。缺省时无安装/卸载能力。
    /// </summary>
    public string? UserPluginRoot { get; init; }

    /// <summary>
    /// 受信的包签名公钥(Base64 SPKI)。为空表示没有可信发布者;有效自签名包仍属于不受信来源,
    /// 必须由安装入口取得用户的单次明确授权。
    /// </summary>
    public IReadOnlyCollection<string>? TrustedPackageKeys { get; init; }

    /// <summary>受 AES-GCM 完整性保护的发布者信任与安装凭据仓储。</summary>
    public PluginTrustRepository? TrustRepository { get; init; }

    /// <summary>
    /// 是否只安装带受信签名的包。打开后未签名与不受信签名的包都会被拒,不能通过单次授权绕过。
    /// </summary>
    public bool RequireTrustedPackageSignature { get; init; }

    /// <summary>
    /// 需要等待调试器的插件 id 集合(<c>"*"</c> 表示全部)。命中的隔离插件:
    /// 子进程在装载插件程序集**之前**挂起等调试器附加,同时宿主放宽激活超时并停掉心跳 ——
    /// 否则你停在断点上的那几分钟会被判成"插件挂死"而遭强杀。
    /// 由环境变量 <c>VELA_PLUGIN_WAIT_DEBUGGER</c> 填充,默认空(生产路径分文不动)。
    /// </summary>
    public IReadOnlyCollection<string> DebugPluginIds { get; init; } = [];

    /// <summary>宿主版本(用于 minHostVersion 兼容检查与 <see cref="IHostInfo.AppVersion" />)。</summary>
    public string HostVersion { get; init; } = "0.0.0";

    /// <summary>SSH 连接服务(会话/远程执行能力与会话事件的来源)。</summary>
    public ISshConnectionService? Connections { get; init; }

    /// <summary>
    /// 代理解析器(出站网络能力 <c>IPluginContext.Network</c> 按它选路,与 SSH / FTP 同一个)。
    /// 缺席时插件的出站连接一律直连(只装了插件运行时的测试宿主)。
    /// </summary>
    public Core.Net.IProxyResolver? ProxyResolver { get; init; }

    /// <summary>
    /// 已保存连接配置的仓储(<c>ISessionsApi.ListSavedAsync</c> 与
    /// <c>OpenAsync</c> 的 id 解析)。缺席时已保存列表为空、开会话一律报"找不到这条配置"。
    /// </summary>
    public Core.Data.ISessionRepository? SessionProfiles { get; init; }

    /// <summary>
    /// 「按已保存配置开一条会话」的实现(由 UI 层提供:确认框 + 凭据弹窗 + 开标签页)。
    /// 缺席时 <c>ISessionsApi.OpenAsync</c> 一律拒绝 —— 没人可问不等于可以自己放行。
    /// </summary>
    public IPluginSessionOpener? SessionOpener { get; init; }

    /// <summary>宿主可信 sudo 授权及认证交互;缺席必须明确不支持,不读取 SSH 登录密码。</summary>
    public ISudoPrompt? SudoPrompt { get; init; }

    /// <summary>AI 与对外 MCP 远端命令的实时活动流记录器;缺席时不记录。</summary>
    public RemoteExecActivityService? ExecActivity { get; init; }

    /// <summary>对外 MCP 服务端连接状态跟踪器;缺席时不拦截。</summary>
    public McpServerRuntimeTracker? McpRuntimeTracker { get; init; }

    /// <summary>SFTP 服务(远程文件能力的来源)。</summary>
    public ISftpService? Sftp { get; init; }

    /// <summary>主题服务(宿主信息与主题事件)。</summary>
    public IThemeService? Theme { get; init; }

    /// <summary>本地化服务(宿主信息与语言事件)。</summary>
    public ILocalizationService? Localization { get; init; }

    /// <summary>
    /// 每插件命令能力工厂(由 UI 层提供,桥到命令注册表);实例若实现
    /// <see cref="IDisposable" />,停用插件时被释放(注销其全部命令)。
    /// </summary>
    public Func<string, IPluginLogger, ICommandsApi>? CommandsFactory { get; init; }

    /// <summary>
    /// 每插件界面能力工厂(由 UI 层提供,呈现插件自己创建的 Avalonia 控件);实例若实现
    /// <see cref="IDisposable" />,停用插件时被释放(关闭其全部面板)。
    /// </summary>
    public Func<string, IPluginLogger, IUiApi>? UiFactory { get; init; }

    /// <summary>
    /// 进程内插件卸载 ALC 之前,释放共享框架(Avalonia)里按插件类型缓存的状态(由 UI 层提供)。
    /// 缺席时(headless 宿主)不做 —— 那里没有 Avalonia,也就没有这类缓存。
    /// </summary>
    public IPluginSharedStateReleaser? SharedStateReleaser { get; init; }

    /// <summary>
    /// 主题令牌快照提供者(由 UI 层提供,按当前明暗变体解析 <c>Vela*</c> 资源):
    /// 隔离插件握手后与每次主题切换时下发,使 <c>{DynamicResource VelaXxx}</c>
    /// 跨进程同样生效。缺席时隔离插件只拿到明暗变体跟随。
    /// </summary>
    public Func<Task<IReadOnlyList<ThemeTokenDto>>>? ThemeTokensProvider { get; init; }

    /// <summary>
    /// 系统是否偏好暗色(由 UI 层提供:Avalonia 的 <c>ActualThemeVariant</c>)。
    /// 只在用户选了“跟随系统”时用得到 —— 那时 <see cref="IThemeService.CurrentTheme" />
    /// 是字面量 <c>system</c>,光看它不知道此刻该报哪一套主题给插件。
    /// 缺席时按暗色兜底(与 <c>UiThemeCatalog.Resolve</c> 对未知值的兜底一致)。
    /// </summary>
    public SystemDarkModeProbe? SystemPrefersDark { get; init; }

    /// <summary>
    /// 插件数据后端(SonnetDB):KV 与机密按插件 id 命名空间化落库,卸载可整体清除。
    /// 缺席时退回插件数据目录下的 JSON/加密 JSON 文件(headless 测试路径)。
    /// </summary>
    public IPluginDataStore? DataStore { get; init; }

    /// <summary>机密保护器(<see cref="DataStore" /> 缺席时文件路径机密能力的加密后端);缺席时机密能力报不可用,绝不明文兜底。</summary>
    public Core.Data.ISecretProtector? SecretProtector { get; init; }

    /// <summary>
    /// 可选主密码的闸口:锁着时插件读写机密先等交互式解锁(取消则报权限被拒,绝不交回 null);
    /// 信任库要等解锁才读得出来 —— 启动时不弹框、等用户在主窗口的解锁框里解开。缺席时(测试、没有主密码的宿主)不过闸。
    /// </summary>
    public Core.Data.IMasterPasswordGate? MasterPassword { get; init; }

    /// <summary>剪贴板能力实现(由 UI 层提供);缺席时报不可用。</summary>
    public PluginSdk.Clipboard.IClipboardApi? Clipboard { get; init; }

    /// <summary>停靠嵌入宿主(由 UI 层提供,仅 Windows);缺席时隔离插件的停靠请求回退为独立窗口。</summary>
    public Isolated.IPluginEmbedHost? EmbedHost { get; init; }

    /// <summary>每插件终端能力工厂(由 UI 层提供:缓冲读取 + 授权回写);缺席时报不可用。</summary>
    public Func<string, IPluginLogger, PluginSdk.Terminal.ITerminalApi>? TerminalFactory { get; init; }

    /// <summary>
    /// 终端视图能力(由 UI 层提供:出借宿主的终端仿真器控件);缺席时报不可用。
    /// <para>
    /// 与 <see cref="TerminalFactory" /> 不同,这一项**不按插件分实例** ——
    /// 它不持有任何每插件状态,每次 <c>Create</c> 都新建一个独立的控件,
    /// 生命周期归调用它的插件自己管(<c>Dispose</c> 即销毁)。
    /// </para>
    /// </summary>
    public PluginSdk.TerminalView.ITerminalViewApi? TerminalView { get; init; }

    /// <summary>
    /// 插件协议注册表:清单声明的协议页签在发现期登记于此,插件激活后再补上实现。
    /// 缺席时协议能力报不可用(headless 测试路径),声明的页签也不会出现。
    /// </summary>
    public Protocols.PluginProtocolRegistry? ProtocolRegistry { get; init; }

    /// <summary>
    /// 隔离插件崩溃后的重启退避序列(第 N 次崩溃等待第 N 项);
    /// <see cref="CrashRestartWindow" /> 内崩溃次数超过序列长度即判 Failed 不再重启。
    /// </summary>
    public IReadOnlyList<TimeSpan> CrashRestartBackoff { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <summary>崩溃计数的滑动窗口(窗口外的历史崩溃不计入退避上限)。</summary>
    public TimeSpan CrashRestartWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>隔离插件心跳间隔;连续两次 ping 失败判挂死并强杀重启。零或负值关闭心跳。</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 隔离插件的空闲回收阈值(蓝图 04,<c>idlePolicy: "recyclable"</c>):
    /// 连续无 RPC 往来且无打开面板达到该时长即停用回收进程,占位命令留守待再触发。
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// 进程内**惰性**插件的空闲回收阈值:名下的面板、工作台文档、协议会话全部关掉,
    /// 且没有执行中的命令、没有打开的隧道,持续该时长即停用并卸载;清单占位(命令、连接页签)留守,
    /// 再触发即重新激活。
    /// <para>
    /// 进程内插件原先激活后一律常驻:插件程序集与它攥着的对象一直占着宿主内存,
    /// 用过几个插件、关掉标签之后,用户看到的就是"内存越来越大"。
    /// 声明了 <c>onStartup</c> 的插件本来就要常驻(如 AI 助手的 IM 桥接),不在此列。
    /// </para>
    /// <para><see cref="Timeout.InfiniteTimeSpan" /> 关闭进程内回收。</para>
    /// </summary>
    public TimeSpan InProcessIdleTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>空闲巡检间隔(实际回收时刻 = 阈值 + 至多一个巡检间隔)。</summary>
    public TimeSpan IdleCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>单插件激活时限;超时判 Failed 并卸载。</summary>
    public TimeSpan ActivationTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 隔离插件的**启动**预算:从拉起 PluginHost 子进程到管道连上、握手完成为止,
    /// 不含插件自己的 <c>ActivateAsync</c>(那段仍按 <see cref="ActivationTimeout" /> 计)。
    /// </summary>
    /// <remarks>
    /// 与激活时限分开,是因为两者量级根本不同:一边是"插件的一个方法该多快返回"(秒级,
    /// 长了就是挂死),另一边是"一个 .NET 进程冷启动 + Avalonia 初始化该多慢" ——
    /// 后者在冷机器、忙机器、Linux 首次建字体缓存时轻松上十秒。合成一个数只能取大的那个,
    /// 等于把插件挂死的判定也一并放宽;各给各的,两边才都守得住自己那件事。
    /// </remarks>
    public TimeSpan IsolatedStartupTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 后台活动账本(状态栏右下角的圆环据此显示)。缺席时插件加载静默进行,
    /// 行为与引入指示器之前完全一致 —— headless 测试与无界面宿主不受影响。
    /// </summary>
    public IBackgroundActivityService? Activity { get; init; }

    /// <summary>
    /// 是否对惰性等待中的插件做冷启动预读(把程序集抬进操作系统文件缓存)。
    /// <para>
    /// **只读文件,不装载程序集、不跑 <c>ActivateAsync</c>** —— 惰性激活的语义分毫不动,
    /// 省下的是用户点击那一刻的磁盘时间。默认开;
    /// 环境变量 <c>VELASHELL_DISABLE_PLUGIN_PREWARM=1</c> 为排障急停开关。
    /// </para>
    /// </summary>
    public bool PrewarmLazyPlugins { get; init; } = true;

    /// <summary>预读的起始延时:让主窗口先把首帧画完,预读绝不与启动争磁盘。</summary>
    public TimeSpan PrewarmDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>预读的总字节上限:超过即停,避免为一个巨型插件把文件缓存整个冲掉。</summary>
    public long PrewarmByteBudget { get; init; } = 128L * 1024 * 1024;

    /// <summary>单插件停用时限;应用退出路径上超时即放弃等待。</summary>
    public TimeSpan DeactivationTimeout { get; init; } = TimeSpan.FromSeconds(2);
}
