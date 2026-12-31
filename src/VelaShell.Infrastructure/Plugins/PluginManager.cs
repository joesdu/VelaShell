using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Infrastructure.Plugins.Capabilities;
using VelaShell.Infrastructure.Plugins.Isolated;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Commands;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Manifest;
using VelaShell.PluginSdk.Packaging;
using VelaShell.PluginSdk.RemoteExec;
using VelaShell.PluginSdk.RemoteFs;
using VelaShell.PluginSdk.RemoteTunnel;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Storage;
using VelaShell.PluginSdk.Versioning;
using SecretsLockedException = VelaShell.Core.Data.SecretsLockedException;

namespace VelaShell.Infrastructure.Plugins;

/// <summary>
/// 进程内插件运行时:发现(只读 manifest,不碰程序集)→ 装载(每插件一个可收集 ALC)
/// → 激活 → 停用/卸载。故障完全隔离:单个插件的任何异常只把它自己标记为 Failed,
/// 绝不影响宿主与其它插件。发现与激活都应在后台线程调用(<see cref="StartAsync" />
/// 不碰 UI),启动路径零开销 —— 没有插件时只有两次目录存在性检查。
/// </summary>
public sealed class PluginManager(PluginManagerOptions options) : IAsyncDisposable
{
    private static readonly ILogger AppLogger = AppLog.For("PluginManager");

    private readonly HashSet<string> _trustedPackageKeys = new(options.TrustedPackageKeys ?? [], StringComparer.Ordinal);
    private readonly Lock _trustedPackageKeysGate = new();
    private readonly SemaphoreSlim _trustStateGate = new(1, 1);
    private PluginTrustState? _trustState;
    private string? _trustLoadError;
    private bool _trustInitialized;
    private readonly union PluginTransition(Discovered, Disabled, Invalid, Incompatible, Active, Failed, Crashed, Deactivated);
    private readonly record struct Discovered;
    private readonly record struct Disabled;
    private sealed record Invalid(string Reason);
    private sealed record Incompatible(string Reason);
    private readonly record struct Active;
    private sealed record Failed(string Reason);
    private sealed record Crashed(string Reason, TimeSpan RestartDelay);
    private readonly record struct Deactivated;

    private static PluginDescriptor ApplyTransition(PluginDescriptor descriptor, PluginTransition transition)
    {
        (PluginState state, string? error) = transition switch
        {
            Discovered => (PluginState.Discovered, null),
            Disabled => (PluginState.Disabled, null),
            Invalid invalid => (PluginState.Invalid, invalid.Reason),
            Incompatible incompatible => (PluginState.Incompatible, incompatible.Reason),
            Active => (PluginState.Active, null),
            Failed failed => (PluginState.Failed, failed.Reason),
            Crashed crashed => (PluginState.Crashed, crashed.Reason),
            Deactivated => (PluginState.Deactivated, null)
        };
        descriptor.State = state;
        // 重启成功或随后停机时,公开描述仍保留上一次崩溃的诊断。
        if (transition is not (Active or Deactivated))
        {
            descriptor.Error = error;
        }
        return descriptor;
    }

    private sealed class PluginRuntime
    {
        public required PluginDescriptor Descriptor { get; init; }
        public PluginAssemblyLoadContext? LoadContext { get; set; }

        /// <summary>这一次激活所用影子副本的租约;就地装载时为 null。ALC 被回收后才释放(删副本)。</summary>
        public PluginArtifactLease? ShadowLease { get; set; }

        public IVelaPlugin? Instance { get; set; }
        public PluginContext? Context { get; set; }

        /// <summary>隔离模式的进程句柄;进程内模式为 null。</summary>
        public PluginProcessClient? Process { get; set; }

        /// <summary>滑动窗口内的崩溃时间戳(TickCount64),驱动退避重启上限。</summary>
        public List<long> CrashTimes { get; } = [];

        /// <summary>每插件的日志(占位命令与上下文共用,先于激活存在)。</summary>
        public HostPluginLogger? Logger { get; set; }

        /// <summary>
        /// 每插件的命令能力实例:占位命令与激活后的真实注册共用同一实例,
        /// 真实注册按 id 替换占位。停用/失败后置空,下次激活/回挂重建。
        /// </summary>
        public ActivityTrackingCommands? CommandsApi { get; set; }

        /// <summary>激活/回收互斥闸:惰性触发、崩溃重启与空闲回收不并发换态。</summary>
        public SemaphoreSlim ActivationGate { get; } = new(1, 1);

        /// <summary>最近一次 RPC 往来(TickCount64),空闲回收依据(仅隔离模式)。</summary>
        public long LastActivityTicks { get; set; }

        /// <summary>插件进程当前打开的面板数(插件上报);非零时不回收。</summary>
        public int OpenSurfaces { get; set; }

        /// <summary>
        /// 是否需要安装凭据校验(用户目录下的已安装插件)。自带插件与开发期插件不在此列。
        /// </summary>
        public bool NeedsVerification { get; set; }

        /// <summary>
        /// 安装凭据校验的记忆化结果:<see langword="null" /> 结果表示通过,非空字符串是拒绝原因。
        /// 一次进程生命周期内只算一遍 —— 它要读遍插件目录的每个字节,
        /// 而"回收后再激活"这种循环里重复付这个代价是纯浪费。
        /// </summary>
        public Task<string?>? Verification { get; set; }

        /// <summary>校验过程是否已把该插件的文件读了一遍(读过就等于预读过,不必再预热)。</summary>
        public bool ContentRead { get; set; }

        /// <summary>
        /// 该插件这一次激活的停机令牌源(交给插件的 <c>IPluginContext.Shutdown</c>)。
        /// 与宿主总令牌联动,但停用这一个插件时单独触发。未激活时为 null。
        /// </summary>
        public CancellationTokenSource? Lifetime { get; set; }

        /// <summary>正在执行的插件命令数(Interlocked 读写);非零时不回收。</summary>
        public int RunningCommands;
    }

    private readonly List<PluginRuntime> _plugins = [];
    /// <summary>
    /// 主题快照的共享采集点。惰性:一个插件都没有的宿主不该为此订阅主题服务、
    /// 更不该去遍历资源树。见 <see cref="HostThemeSource" />。
    /// </summary>
    private readonly Lazy<HostThemeSource> _themeSource = new(() =>
        new(options.Theme, options.SystemPrefersDark, options.ThemeTokensProvider));
    private readonly Lock _gate = new();
    private readonly List<PluginArtifactLease> _shadowLeases = [];
    private readonly CancellationTokenSource _shutdown = new();
    /// <summary>开发期插件的重建监视(见 <see cref="PluginDevWatcher" />);未开启自动重载时为 null。</summary>
    private PluginDevWatcher? _devWatcher;
    private readonly DisabledPluginList _devDisabled = new(options.DevDisabledStateFile);
    private readonly DisabledPluginList _hostDisabled = new(options.DisabledStateFile);
    private bool _started;
    private bool _disposed;

    /// <summary>发现插件时用于兼容性检查的宿主版本。</summary>
    public string HostVersion => options.HostVersion;

    /// <summary>全部已发现插件的描述快照(含失败/禁用者及其原因)。</summary>
    public IReadOnlyList<PluginDescriptor> Plugins
    {
        get
        {
            lock (_gate)
            {
                return [.. _plugins.Select(p => p.Descriptor)];
            }
        }
    }

    /// <summary>插件集合或某插件状态变化时触发(供管理页刷新);在后台线程触发。</summary>
    public event Action? Changed;

    /// <summary>
    /// 某个隔离插件的宿主进程正挂起等待调试器附加时触发(插件 id,进程 id)。
    /// 界面据此提示开发者"附加到哪个进程" —— 这个数字只打进日志的话,
    /// 等于要求开发者在最需要专注的时刻去翻日志。在后台线程触发。
    /// </summary>
    public event Action<string, int>? DebugAttachRequested;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // 通知订阅方异常不回灌运行时。
        }
    }

    /// <summary>
    /// 禁用插件(管理页):落 <c>.disabled</c> 标记(重启后仍禁用),运行中的即刻停用,
    /// 惰性占位命令撤下。数据保留(禁用 ≠ 卸载)。
    /// </summary>
    public async Task DisableAsync(string pluginId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is null || runtime.Descriptor.State == PluginState.Disabled)
        {
            return;
        }
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetDisabledMarker(runtime.Descriptor, disabled: true);
            if (runtime.Descriptor.State == PluginState.Active
                || runtime.Instance is not null
                || runtime.Process is not null
                || runtime.Context is not null)
            {
                await DeactivateAsync(runtime).ConfigureAwait(false);
            }
            runtime.CommandsApi?.Dispose();
            runtime.CommandsApi = null;
            // 先写终态再撤注册,顺序固定:反过来的话,撤注册与写状态之间的窗口里
            // 若有激活线程完成,它会把 State 覆盖回 Active 并重新注册协议。
            ApplyTransition(runtime.Descriptor, new Disabled());
            // 连声明一起撤:禁用后连接页不该还留着一个点了就报"协议不可用"的页签。
            options.ProtocolRegistry?.RemovePlugin(pluginId);
            Log($"Disabled plugin '{pluginId}'.");
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
        RaiseChanged();
    }

    /// <summary>
    /// 启用插件(管理页):移除 <c>.disabled</c> 标记;按其激活策略立即激活(onStartup)
    /// 或重挂占位命令(惰性)。
    /// </summary>
    public async Task EnableAsync(string pluginId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is null || runtime.Descriptor.State != PluginState.Disabled || runtime.Descriptor.Manifest is null)
        {
            return;
        }
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await EnsureVerifiedAsync(runtime).ConfigureAwait(false) is { } rejection)
            {
                RejectAsTampered(runtime, rejection);
                return;
            }
            SetDisabledMarker(runtime.Descriptor, disabled: false);
            ApplyTransition(runtime.Descriptor, new Discovered());
            DeclareProtocols(runtime);
            if (runtime.Descriptor.Manifest.ActivatesOnStartup)
            {
                await ActivateAsync(runtime, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                RegisterActivationTriggers(runtime);
            }
            Log($"Enabled plugin '{pluginId}'.");
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
        RaiseChanged();
    }

    /// <summary>是否支持 <c>.vpx</c> 安装(存在可写用户插件目录)。</summary>
    public bool IsInstallSupported => options.UserPluginRoot is not null;

    /// <summary>
    /// 该插件是否为用户安装(位于 <see cref="PluginManagerOptions.UserPluginRoot" /> 下),
    /// 从而可卸载。应用自带插件(只读安装目录)不可卸载。
    /// </summary>
    public bool IsUninstallable(string pluginId)
    {
        if (options.UserPluginRoot is null)
        {
            return false;
        }
        lock (_gate)
        {
            return _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId) is { } runtime
                   && IsUserPluginDirectory(runtime.Descriptor.Directory);
        }
    }

    /// <summary>
    /// 卸载插件(仅用户安装的):停用 → 删除插件目录 → 清除其 DB 数据与数据目录 →
    /// 从集合移除。应用自带插件拒绝(返回 false)。
    /// </summary>
    public async Task<bool> UninstallAsync(string pluginId)
    {
        if (!IsUninstallable(pluginId))
        {
            return false;
        }
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is null)
        {
            return false;
        }
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (runtime.Descriptor.State == PluginState.Active)
            {
                await DeactivateAsync(runtime).ConfigureAwait(false);
            }
            runtime.CommandsApi?.Dispose();
            runtime.CommandsApi = null;
            options.ProtocolRegistry?.RemovePlugin(pluginId);
            TryDeleteDirectory(runtime.Descriptor.Directory);
            await PurgePluginDataAsync(pluginId).ConfigureAwait(false);
            await RemoveInstallReceiptAsync(pluginId).ConfigureAwait(false);
            await ForgetNotificationsAsync(pluginId).ConfigureAwait(false);
            if (options.Statuses is { } statuses)
            {
                await statuses.ForgetPluginAsync(pluginId).ConfigureAwait(false);
            }
            lock (_gate)
            {
                _plugins.Remove(runtime);
            }
            Log($"Uninstalled plugin '{pluginId}'.");
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
        RaiseChanged();
        return true;
    }

    /// <summary>
    /// 商店上那一版装不装得到这台宿主上;装得上时为 <see langword="null" />,
    /// 装不上时给出"缺什么"的简短说明(如 <c>VelaShell 0.6.0</c>、<c>apiLevel 3</c>)。
    /// </summary>
    /// <remarks>
    /// 判据与发现期那三闸(见 <see cref="Describe" />)**是同一套**:apiLevel、minHostVersion、
    /// minSdkVersion。另写一套的下场是管理页说"可以升",装下去却变成 Incompatible ——
    /// 用户点了更新、等完下载,换来一行红字,而且插件还退不回去。
    /// </remarks>
    /// <param name="apiLevel">那一版声明的 apiLevel。</param>
    /// <param name="minHostVersion">那一版要求的最低宿主版本。</param>
    /// <param name="minSdkVersion">那一版要求的最低 SDK 版本。</param>
    public string? DescribeUpdateBlocker(int apiLevel, string? minHostVersion, string? minSdkVersion)
    {
        if (apiLevel > VelaPluginApi.Level)
        {
            return $"apiLevel {apiLevel}";
        }
        if (minHostVersion is { } minHost && IsHostOlderThan(minHost))
        {
            return $"VelaShell {minHost}";
        }
        return minSdkVersion is { } minSdk && IsOlder(VelaPluginApi.SdkVersion, minSdk) ? $"SDK {minSdk}" : null;
    }

    /// <summary>
    /// 从 <c>.vpx</c> 包安装插件(专属容器:魔数头 + SHA-256 + 可选签名,内含 zip 载荷)。
    /// 解包到用户插件目录(zip-slip 与解压炸弹防护),校验清单;同 id 已存在则先卸载旧版。
    /// 安装后按激活策略激活。返回安装的插件 id。
    /// </summary>
    /// <exception cref="InvalidOperationException">无用户插件目录、清单校验失败或签名策略拒绝。</exception>
    /// <exception cref="PluginPublisherChangedException">
    /// 包的发布者与该插件安装时钉住的那一个对不上,且调用方没有给出明确授权。
    /// </exception>
    /// <exception cref="VpxFormatException">包不是合法的 <c>.vpx</c> 容器,或已损坏/被篡改。</exception>
    /// <param name="vpxPath">包路径。</param>
    /// <param name="allowUntrustedPackage">是否单次放行"未签名 / 发布者陌生"的包(由界面取得用户明确授权)。</param>
    /// <param name="allowPublisherChange">
    /// 是否单次放行"换了发布者"的覆盖安装。与 <paramref name="allowUntrustedPackage" /> 分开,
    /// 因为它们问的是两件事:一件是"这个包我认不认识",另一件是"它还是不是上次那个人"。
    /// 合成一个开关的话,用户为前者点一次"仍要安装",就顺带把后者也答了。
    /// </param>
    /// <param name="expectedPluginId">商店选择的插件 ID;提供时还会校验实际兼容性。</param>
    /// <param name="expectedVersion">商店选择的版本;覆盖旧版前必须与包内版本一致。</param>
    /// <param name="beforeReplace">
    /// 所有校验(签名、清单、发布者连续性)都已通过、即将停用旧版时调用,参数为插件 ID。
    /// 用来在<b>确定会替换</b>之后才断开用户的连接 —— 放在校验之前,被拒或校验失败时连接就白断了。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<string> InstallFromVpxAsync(
        string vpxPath,
        bool allowUntrustedPackage = false,
        bool allowPublisherChange = false,
        string? expectedPluginId = null,
        string? expectedVersion = null,
        Func<string, CancellationToken, Task>? beforeReplace = null,
        CancellationToken cancellationToken = default)
    {
        if (options.UserPluginRoot is not { } userRoot)
        {
            throw new InvalidOperationException("Plugin installation is unavailable (no writable plugin directory).");
        }
        ArgumentException.ThrowIfNullOrEmpty(vpxPath);
        if (!File.Exists(vpxPath))
        {
            throw new InvalidOperationException($"Package not found: {vpxPath}");
        }

        // 暂存目录必须位于用户插件根下:Linux 上 /tmp 可能是独立 tmpfs,
        // 与用户目录不在同一文件系统,跨设备 Directory.Move 会失败(EXDEV)。
        // 同根暂存还保留校验完成后的原子目录替换,避免坏包污染插件目录。
        using var stagingLease = PluginArtifactLease.Create(
            PackageStagingRoot(userRoot), "", "", directory: true);
        string staging = stagingLease.Path;
        using FileStream installationLease = PluginArtifactMaintenance.AcquireInstallationLease(userRoot);
        PluginManifest? manifest = null;
        // 安装是纯等待的几秒:验签 → 解压 → 对整个目录算哈希落安装凭据。
        // 用户从商店下完包点"安装"之后,这段时间界面上必须有东西在动。
        // 进度是按阶段给的粗刻度 —— 每一步内部都拿不到细粒度回调,与其编一个平滑的假进度,
        // 不如让弧一段一段地跳:它至少每一跳都对应真的完成了一件事。
        using IBackgroundActivityScope? activity = options.Activity?.Begin(
            Strings.Get("Msg_PluginInstalling"), Path.GetFileName(vpxPath), progress: 0);
        try
        {
            await EnsureTrustInitializedAsync(cancellationToken, TrustUnlock.Prompt).ConfigureAwait(false);
            activity?.Report(0.1);
            VpxPackageInfo packageInfo = ExtractPackage(vpxPath, staging, allowUntrustedPackage);
            activity?.Report(0.5);
            string manifestPath = Path.Combine(staging, PluginManifestReader.FileName);
            if (!File.Exists(manifestPath))
            {
                throw new InvalidOperationException("Package has no plugin.json at its root.");
            }
            manifest = PluginManifestReader.Load(manifestPath); // 坏清单在此抛 PluginManifestException
            if ((expectedPluginId is not null && !string.Equals(manifest.Id, expectedPluginId, StringComparison.Ordinal))
                || (expectedVersion is not null && !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal)))
            {
                throw new PluginManifestException(Strings.Get("PluginMarket_PackageMismatch"));
            }

            if (expectedPluginId is not null
                && DescribeUpdateBlocker(manifest.ApiLevel, manifest.MinHostVersion, manifest.MinSdkVersion) is { } blocker)
            {
                throw new PluginManifestException(Strings.Format("PluginMarket_IncompatiblePackage", blocker));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (DescribeManifestVersionProblem(manifest) is { } versionProblem)
            {
                // 与发现期同一套收紧(见 DescribeManifestVersionProblem):装上了也只会是一行 Invalid,不如在这里就拒。
                throw new PluginManifestException(versionProblem);
            }
            // 清单读出来了,副标题就从包文件名换成插件的显示名 —— 那才是用户认得的东西。
            activity?.Report(0.55, DisplayNameOf(manifest));
            string entryPath = Path.Combine(staging, manifest.Entry);
            if (!File.Exists(entryPath))
            {
                throw new InvalidOperationException($"Entry assembly '{manifest.Entry}' is missing from the package.");
            }

            // 发布者连续性:到这里才做得了 —— 要比对哪一条收据,得先从包里读出插件 id。
            // 位置卡在"卸载旧版"之前:被拒时用户手上那个还装着的插件必须一根毫毛都没动。
            await CheckPublisherContinuityAsync(manifest, packageInfo, allowPublisherChange, cancellationToken)
                .ConfigureAwait(false);

            // 同 id 已装 → 换掉它(用户目录的)或拒绝(应用自带的,避免覆盖只读自带件)。
            lock (_gate)
            {
                if (_plugins.FirstOrDefault(p => p.Descriptor.Id == manifest.Id) is { } existing
                    && !IsUserPluginDirectory(existing.Descriptor.Directory))
                {
                    throw new InvalidOperationException(
                        $"A built-in plugin with id '{manifest.Id}' already exists and cannot be replaced.");
                }
            }
            // 覆盖安装走"停用 → 换目录",而不是卸载重装。卸载会连带清掉插件的 KV、机密与
            // 时序数据(UninstallAsync → PurgePluginDataAsync),那是"用户不要这个插件了"
            // 才该发生的事 —— 升一版就把 API Key 与聊天记录一并抹掉,没有人会预料到。
            // 旁装那条路(vela-plugin update)一直只换文件,两边行为本来就该是一套。
            if (beforeReplace is not null)
            {
                await beforeReplace(manifest.Id, cancellationToken).ConfigureAwait(false);
            }
            bool upgrade = await DetachForUpgradeAsync(manifest.Id).ConfigureAwait(false);

            string target = Path.Combine(userRoot, manifest.Id);
            Directory.CreateDirectory(userRoot);
            string? backup;
            try
            {
                backup = await MoveAsideForUpgradeAsync(userRoot, manifest.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 旧目录没挪动:它原封不动地还在原位,但运行时已经把它摘下来了 —— 必须挂回去,
                // 否则插件从管理页与连接页上消失,直到重启宿主。
                if (upgrade && Directory.Exists(target))
                {
                    await AttachAsync(target, CancellationToken.None).ConfigureAwait(false);
                }
                throw new IOException(Strings.Format("PluginManager_UpgradeDirectoryLocked", manifest.Id, ex.Message), ex);
            }
            try
            {
                Directory.Move(staging, target);
                staging = target; // 已搬走,finally 不再删
                activity?.Report(0.7);
                await SaveInstallReceiptAsync(manifest.Id, target, packageInfo, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 没有受保护收据的目录绝不能留下来被下次启动误认为已安装;旧版则原样搬回去
                // 重新挂上 —— 它那张收据从头到尾没被动过,恢复之后仍然对得上。
                TryDeleteDirectory(target);
                await RestoreUpgradeBackupAsync(backup, target, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            CleanUpgradeBackup(backup);

            activity?.Report(0.9);
            await AttachAsync(target, cancellationToken).ConfigureAwait(false);
            activity?.Report(1);
            Log(upgrade
                ? $"Upgraded plugin '{manifest.Id}' to v{manifest.Version} from package; its data was kept."
                : $"Installed plugin '{manifest.Id}' v{manifest.Version} from package.");
        }
        finally
        {
            if (Directory.Exists(staging) && !string.Equals(staging, Path.Combine(userRoot, manifest?.Id ?? ""), StringComparison.Ordinal))
            {
                TryDeleteDirectory(staging);
            }
        }
        RaiseChanged();
        return manifest.Id;
    }

    /// <summary>
    /// 打开插件包并安全解包。只认 <c>.vpx</c> 专属容器(魔数 + 摘要 + 可选签名,见
    /// <see cref="VpxContainer" />)—— 改了后缀的 zip 一律拒绝,拒绝原因里带重新打包的办法。
    /// </summary>
    private VpxPackageInfo ExtractPackage(string packagePath, string destination, bool allowUntrustedPackage)
    {
        // 格式非法(裸 zip / 截断 / 头部损坏 / 根本不是包)在此抛出并带可读原因。
        using Stream payload = VpxContainer.OpenPayload(packagePath, out VpxPackageInfo info);
        CheckSignature(packagePath, info, allowUntrustedPackage);
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
        PluginPackageExtractor.ExtractSafely(archive, destination);
        return info;
    }

    /// <summary>
    /// 签名闸。坏签名一律拒绝(哪怕没开强制签名)—— 签名对不上意味着内容被动过,
    /// 这比"未签名"严重得多,不该因为策略宽松就放行。
    /// </summary>
    private void CheckSignature(string packagePath, VpxPackageInfo info, bool allowUntrustedPackage)
    {
        VpxSignatureState state = GetSignatureState(info);
        string name = Path.GetFileName(packagePath);
        switch (state)
        {
            case VpxSignatureState.Invalid:
                throw new VpxFormatException(
                    $"'{name}' carries an invalid signature: the package was modified after it was signed.");
            case VpxSignatureState.Untrusted when options.RequireTrustedPackageSignature:
                throw new InvalidOperationException(
                    $"'{name}' is signed by an unknown publisher and this host only installs packages from trusted keys.");
            case VpxSignatureState.Untrusted when !allowUntrustedPackage:
                throw new InvalidOperationException(
                    $"'{name}' is signed by an unknown publisher. Explicit approval is required to install it.");
            case VpxSignatureState.Unsigned when options.RequireTrustedPackageSignature:
                throw new InvalidOperationException(
                    $"'{name}' is not signed and this host only installs packages from trusted keys.");
            case VpxSignatureState.Unsigned when !allowUntrustedPackage:
                throw new InvalidOperationException(
                    $"'{name}' is not signed. Explicit approval is required to install it.");
            case VpxSignatureState.Trusted:
                Log($"Package '{name}' carries a trusted signature.");
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// 校验容器摘要并返回发布者信任状态,供交互安装入口在落盘前显示准确警告。
    /// 坏包会像正式安装一样抛出 <see cref="VpxFormatException" />。
    /// </summary>
    public VpxSignatureState InspectPackageSignature(string packagePath)
    {
        using Stream _ = VpxContainer.OpenPayload(packagePath, out VpxPackageInfo info);
        return GetSignatureState(info);
    }

    /// <summary>
    /// 发布者身份连续性:同一个插件 id 的后续版本,必须仍由安装时钉住的那把私钥签名。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 验签只回答一件事:<b>这个包从签完之后没被人动过</b>。它<b>不回答</b>"签它的人还是不是上次那个人" ——
    /// 而少了后面这一问,任何一个能骗你点下"安装"的 <c>.vpx</c> 只要复用同一个 id,就能把已经装着的
    /// 插件整个换掉,且它自己的签名完全有效。容器那三道闸挡的是畸形包,挡不住这个;
    /// 真正挡住坏作者的是这一条。
    /// </para>
    /// <para>
    /// <b>只有管理页装的插件钉得住发布者</b>:它的收据是宿主在解包那一刻亲手落的,里面才有公钥。
    /// 旁装(命令行 <c>vela-plugin install</c>、或者直接把目录放进插件根)的收据是 TOFU 基线,
    /// 没有公钥也没有任何东西能替它补一个 —— 这类插件在这里一律放行,与
    /// <see cref="VerifyOrAdoptInstallReceiptAsync" /> 收养基线是同一条纪律。
    /// <b>命令行装的插件不受本闸影响</b>,后续无论从哪条路更新都不会因为"没钉过发布者"被拦。
    /// </para>
    /// <para>
    /// 从"有签名"退回"没签名"同样拦下:那是降级的形状,不是一次密钥轮换。
    /// 放行与否不由宿主判断(机器判不了),而是抛 <see cref="PluginPublisherChangedException" />
    /// 让界面把两个指纹摆给用户;用户认了,调用方带着 <c>allowPublisherChange</c> 再来一次,
    /// 新公钥随即被安装收据钉成新的基线。
    /// </para>
    /// </remarks>
    private async Task CheckPublisherContinuityAsync(
        PluginManifest manifest,
        VpxPackageInfo packageInfo,
        bool allowPublisherChange,
        CancellationToken cancellationToken)
    {
        if (options.TrustRepository is null || _trustState is null)
        {
            return;
        }
        string? pinnedKey;
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            pinnedKey = _trustState.Receipts.GetValueOrDefault(manifest.Id)?.PublisherPublicKey;
        }
        finally
        {
            _trustStateGate.Release();
        }
        // 没钉过发布者:首装,或者上一次是旁装/未签名装的。没有可比对的身份,这一闸不该发言。
        if (string.IsNullOrEmpty(pinnedKey))
        {
            return;
        }
        string? packageKey = packageInfo.Signature?.PublicKey;
        if (string.Equals(pinnedKey, packageKey, StringComparison.Ordinal))
        {
            return;
        }
        string pinned = Fingerprint(pinnedKey) ?? pinnedKey;
        string? incoming = Fingerprint(packageKey);
        if (!allowPublisherChange)
        {
            throw new PluginPublisherChangedException(manifest.Id, DisplayNameOf(manifest), pinned, incoming,
                incoming is null
                    ? $"'{manifest.Id}' was installed from a package signed by {pinned}, but this package is not signed. "
                      + "Explicit approval is required to replace it."
                    : $"'{manifest.Id}' was installed from a package signed by {pinned}, but this package is signed by "
                      + $"{incoming}. Explicit approval is required to replace it.");
        }
        Log(incoming is null
            ? $"Publisher signature of '{manifest.Id}' is gone (was {pinned}); replaced with explicit user approval."
            : $"Publisher key of '{manifest.Id}' changed ({pinned} -> {incoming}); replaced with explicit user approval.");
    }

    /// <summary>
    /// 该插件安装时钉住的发布者指纹(<c>SHA256:…</c>);没钉过就是 <see langword="null" />。
    /// </summary>
    /// <remarks>
    /// 三种情况都是 <see langword="null" />,而且这三种在界面上本来就该看起来一样("这条没有可核对的身份"):
    /// 应用自带插件(没有收据)、旁装的(TOFU 基线里没有公钥)、以及从未签名的包装上的。
    /// </remarks>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>指纹,或 <see langword="null" />。</returns>
    public async Task<string?> GetPinnedPublisherFingerprintAsync(
        string pluginId, CancellationToken cancellationToken = default)
    {
        await EnsureTrustInitializedAsync(cancellationToken, TrustUnlock.DontWait).ConfigureAwait(false);
        if (_trustState is null)
        {
            return null;
        }
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Fingerprint(_trustState.Receipts.GetValueOrDefault(pluginId)?.PublisherPublicKey);
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    /// <summary>
    /// 信任库读不出来时的原因;可用(或根本没配信任库)时为 <see langword="null" />。
    /// </summary>
    /// <remarks>
    /// 读不出来时一切安装与"信任发布者"都会被拒 —— 后者要写进的正是这个读不出来的库。
    /// 界面据此在安装之前先把问题摆出来,而不是让用户点完"信任并安装"再收一个看不懂的错。
    /// </remarks>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<string?> GetTrustStoreErrorAsync(CancellationToken cancellationToken = default)
    {
        // 主密码锁着:信任库此刻读不出来,但它没坏 —— 不能报成「无法读取」,那条提示会劝人去重置。
        if (!_trustInitialized && options.TrustRepository is not null && options.MasterPassword is { } gate
            && await gate.IsLockedAsync().ConfigureAwait(false))
        {
            return Strings.Get("MasterPassword_PluginTrustLocked");
        }
        await EnsureTrustInitializedAsync(cancellationToken, TrustUnlock.DontWait).ConfigureAwait(false);
        return _trustLoadError;
    }

    /// <summary>
    /// 放弃读不出来的信任库,重建一份空的(见 <see cref="PluginTrustRepository.ResetAsync" />)。
    /// **只在用户明确确认之后调用。**
    /// </summary>
    /// <remarks>
    /// 代价:已信任的发布者要重新信任;已安装插件的收据丢失,下次启动按旁装目录收养成 TOFU 基线。
    /// 这一次进程里已经因信任库不可用被拒的插件不在这里就地复活 —— 它们的页签与命令已经撤下,
    /// 重启一次宿主就会重新走完整的发现与校验。
    /// </remarks>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>旧文档的备份 id;原本就没有文档时为 <see langword="null" />。</returns>
    public async Task<string?> ResetTrustStoreAsync(CancellationToken cancellationToken = default)
    {
        if (options.TrustRepository is not { } repository)
        {
            return null;
        }
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? backupId = await repository.ResetAsync(cancellationToken).ConfigureAwait(false);
            _trustState = new PluginTrustState();
            _trustLoadError = null;
            _trustInitialized = true;
            lock (_trustedPackageKeysGate)
            {
                _trustedPackageKeys.Clear();
                foreach (string configuredKey in options.TrustedPackageKeys ?? [])
                {
                    _trustedPackageKeys.Add(configuredKey);
                }
            }
            Log(backupId is null
                ? "Plugin trust store reset by the user."
                : $"Plugin trust store reset by the user; the unreadable document was kept as '{backupId}'.");
            return backupId;
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    /// <summary>读取包签名及可供用户通过独立渠道核对的 SHA-256 公钥指纹。</summary>
    public PluginPackageTrustInfo InspectPackageTrust(string packagePath)
    {
        using Stream _ = VpxContainer.OpenPayload(packagePath, out VpxPackageInfo info);
        return new(GetSignatureState(info), Fingerprint(info.Signature?.PublicKey));
    }

    /// <summary>
    /// 把一个签名有效但发布者未知的公钥加入本机信任库。未签名、坏签名或已经可信的包拒绝走此入口。
    /// </summary>
    public async Task<string> TrustPackagePublisherAsync(string packagePath, CancellationToken cancellationToken = default)
    {
        await EnsureTrustInitializedAsync(cancellationToken, TrustUnlock.Prompt).ConfigureAwait(false);
        if (options.TrustRepository is not null && _trustState is null)
        {
            throw new InvalidOperationException($"Plugin trust store is unavailable: {_trustLoadError ?? "unknown error"}");
        }
        using Stream _ = VpxContainer.OpenPayload(packagePath, out VpxPackageInfo info);
        if (info.Signature is not { PublicKey: { Length: > 0 } publicKey }
            || GetSignatureState(info) != VpxSignatureState.Untrusted)
        {
            throw new InvalidOperationException("Only a valid package from an unknown publisher can establish publisher trust.");
        }
        string fingerprint = VpxContainer.PublicKeyFingerprint(publicKey);
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool added;
            lock (_trustedPackageKeysGate)
            {
                added = _trustedPackageKeys.Add(publicKey);
            }
            TrustedPluginPublisher? publisher = null;
            try
            {
                if (options.TrustRepository is not null && _trustState is not null
                    && !_trustState.Publishers.Any(p => p.PublicKey == publicKey))
                {
                    publisher = new(publicKey, fingerprint, DateTimeOffset.UtcNow);
                    _trustState.Publishers.Add(publisher);
                    await options.TrustRepository.SaveAsync(_trustState, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                if (publisher is not null)
                {
                    _trustState!.Publishers.Remove(publisher);
                }
                if (added)
                {
                    lock (_trustedPackageKeysGate)
                    {
                        _trustedPackageKeys.Remove(publicKey);
                    }
                }
                throw;
            }
        }
        finally
        {
            _trustStateGate.Release();
        }
        return fingerprint;
    }

    private VpxSignatureState GetSignatureState(VpxPackageInfo info)
    {
        lock (_trustedPackageKeysGate)
        {
            return VpxContainer.VerifySignature(info, _trustedPackageKeys);
        }
    }

    private static string? Fingerprint(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey))
        {
            return null;
        }
        try
        {
            return VpxContainer.PublicKeyFingerprint(publicKey);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>信任库要等主密码解锁才读得出来时怎么等。</summary>
    private enum TrustUnlock
    {
        /// <summary>不弹框,一直等到用户在主窗口的解锁框里解开(启动、插件校验)。</summary>
        Wait,

        /// <summary>用户主动的操作(安装、信任发布者):锁着就弹解锁框,取消则报已锁定。</summary>
        Prompt,

        /// <summary>只是查询(管理页):锁着就不初始化,当作此刻没有信任状态。</summary>
        DontWait
    }

    private async Task EnsureTrustInitializedAsync(CancellationToken cancellationToken, TrustUnlock unlock = TrustUnlock.Wait)
    {
        if (_trustInitialized)
        {
            return;
        }
        // 信任库经同一个机密保护器认证加密:主密码锁着时读出来只会是「认证失败」,被当成坏了、用户插件一律拒载。
        // 先等解锁(在信号量之外等,查询类的调用不被堵在后面);没解开就这一轮不初始化,解开之后的下一次调用再读。
        if (options.TrustRepository is not null && options.MasterPassword is { } gate && await gate.IsLockedAsync().ConfigureAwait(false))
        {
            switch (unlock)
            {
                case TrustUnlock.DontWait:
                    return;
                case TrustUnlock.Prompt:
                    if (!await gate.EnsureUnlockedAsync(interactive: true, cancellationToken).ConfigureAwait(false))
                    {
                        throw new SecretsLockedException(Strings.Get("MasterPassword_PluginTrustLocked"));
                    }
                    break;
                default:
                    Log("Plugin trust store is waiting for the master password to be entered.");
                    await gate.WaitUntilUnlockedAsync(cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_trustInitialized)
            {
                return;
            }
            if (options.TrustRepository is null)
            {
                _trustInitialized = true;
                return;
            }
            try
            {
                _trustState = await options.TrustRepository.LoadAsync(cancellationToken).ConfigureAwait(false);
                lock (_trustedPackageKeysGate)
                {
                    foreach (TrustedPluginPublisher publisher in _trustState.Publishers)
                    {
                        _trustedPackageKeys.Add(publisher.PublicKey);
                    }
                }
                if (PruneReceiptsWithoutDirectory(_trustState))
                {
                    await options.TrustRepository.SaveAsync(_trustState, cancellationToken).ConfigureAwait(false);
                }
                _trustInitialized = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _trustState = null;
                _trustLoadError = ex.Message;
                _trustInitialized = true;
                lock (_trustedPackageKeysGate)
                {
                    _trustedPackageKeys.Clear();
                    foreach (string configuredKey in options.TrustedPackageKeys ?? [])
                    {
                        _trustedPackageKeys.Add(configuredKey);
                    }
                }
                Log($"Plugin trust store unavailable; user plugins will be rejected: {ex.Message}");
            }
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    /// <summary>
    /// 丢掉目录已经不在了的收据。返回是否真的改动过状态。
    /// <para>
    /// 卸载有两条路:管理页那条会顺手删收据,命令行 <c>vela-plugin uninstall</c> 只删目录 ——
    /// 它够不着宿主进程里的信任库。留着那份孤儿收据的后果是:同一个 id 下次再装回来时,
    /// 内容哈希必然与旧收据对不上,插件会以"文件被改过"被拒,而用户什么都没改过。
    /// 目录都不在了,收据保护的东西也就不在了,启动时清掉是安全的。
    /// </para>
    /// </summary>
    private bool PruneReceiptsWithoutDirectory(PluginTrustState state)
    {
        if (options.UserPluginRoot is not { } root || !Directory.Exists(root))
        {
            return false;
        }
        string[] orphans = [.. state.Receipts.Keys.Where(id => !Directory.Exists(Path.Combine(root, id))
            && !PluginArtifactMaintenance.HasBackup(root, id))];
        foreach (string id in orphans)
        {
            state.Receipts.Remove(id);
        }
        return orphans.Length > 0;
    }

    private async Task SaveInstallReceiptAsync(
        string pluginId,
        string directory,
        VpxPackageInfo packageInfo,
        CancellationToken cancellationToken)
    {
        if (options.TrustRepository is null)
        {
            return;
        }
        if (_trustState is null)
        {
            throw new InvalidOperationException($"Plugin trust store is unavailable: {_trustLoadError ?? "unknown error"}");
        }
        await _trustStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstalledPluginReceipt? previous = _trustState.Receipts.GetValueOrDefault(pluginId);
            _trustState.Receipts[pluginId] = new(pluginId, PluginContentHash.Compute(directory),
                packageInfo.PayloadSha256, packageInfo.Signature?.PublicKey, LegacyAdopted: false, DateTimeOffset.UtcNow);
            try
            {
                await options.TrustRepository.SaveAsync(_trustState, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (previous is null)
                {
                    _trustState.Receipts.Remove(pluginId);
                }
                else
                {
                    _trustState.Receipts[pluginId] = previous;
                }
                throw;
            }
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    private async Task RemoveInstallReceiptAsync(string pluginId)
    {
        if (options.TrustRepository is null || _trustState is null)
        {
            return;
        }
        await _trustStateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_trustState.Receipts.Remove(pluginId, out InstalledPluginReceipt? removed))
            {
                return;
            }
            try
            {
                await options.TrustRepository.SaveAsync(_trustState).ConfigureAwait(false);
            }
            catch
            {
                _trustState.Receipts[pluginId] = removed;
                throw;
            }
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    /// <summary>删除某插件的 DB 命名空间与数据目录(只有卸载才走这里,覆盖安装不清数据)。</summary>
    private async Task PurgePluginDataAsync(string pluginId)
    {
        if (options.DataStore is { } dataStore)
        {
            try
            {
                await dataStore.PurgeAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Could not purge database data of '{pluginId}': {ex.Message}");
            }
        }
        TryDeleteDirectory(Path.Combine(options.DataRootDirectory, pluginId));
        // 插件自己的日志也算它留下的数据(里面可能有它处理过的主机名、路径),随卸载一起清。
        options.LogFiles?.Delete(pluginId);
    }

    private static bool IsUnder(string path, string root)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison)
               || string.Equals(full, rootFull, comparison);
    }

    /// <summary>覆盖安装前把旧版从运行时摘下来:停用、释放命令能力、撤掉协议登记、移出集合。</summary>
    /// <remarks>
    /// 与 <see cref="UninstallAsync" /> 的区别全在**没做**的那三件事:不删目录(交给换名),
    /// 不清数据,不动安装收据。升级换的是插件的代码,不是用户在它里面攒下来的东西;
    /// 而收据要留到新版那张落盘为止 —— 换名失败时它还得替搬回来的旧版作数。
    /// </remarks>
    /// <param name="pluginId">插件 id。</param>
    /// <returns>确实摘下了一个旧版(即本次安装是升级)时为 <see langword="true" />。</returns>
    private async Task<bool> DetachForUpgradeAsync(string pluginId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is null)
        {
            return false;
        }
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (runtime.Descriptor.State == PluginState.Active)
            {
                await DeactivateAsync(runtime).ConfigureAwait(false);
            }
            runtime.CommandsApi?.Dispose();
            runtime.CommandsApi = null;
            options.ProtocolRegistry?.RemovePlugin(pluginId);
            lock (_gate)
            {
                _plugins.Remove(runtime);
            }
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
        return true;
    }

    /// <summary>升级时旧插件目录的临时窝(用户插件根下的一个子目录)。</summary>
    /// <remarks>
    /// 放在用户插件根**下面**是因为 <see cref="Directory.Move(string,string)" /> 要求同卷;
    /// 而发现期只认根下一层里带 <c>plugin.json</c> 的目录(见 <see cref="Discover" />),
    /// 备份被套了一层,扫不进来 —— 不会变成一个与正版撞 id 的幽灵插件。
    /// </remarks>
    private const string UpgradeBackupDirectoryName = ".upgrade";

    /// <summary>
    /// 把旧插件目录挪进备份窝并返回备份路径;没有旧目录(全新安装)时返回 <see langword="null" />。
    /// 历史备份保留给启动恢复,不在新一轮安装开始时删除。
    /// </summary>
    /// <param name="userRoot">用户插件安装根。</param>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="cancellationToken">取消令牌(只打断重试之间的等待)。</param>
    private static async Task<string?> MoveAsideForUpgradeAsync(string userRoot, string pluginId, CancellationToken cancellationToken)
    {
        string backupRoot = Path.Combine(userRoot, UpgradeBackupDirectoryName);
        string target = Path.Combine(userRoot, pluginId);
        if (!Directory.Exists(target))
        {
            return null;
        }
        Directory.CreateDirectory(backupRoot);
        string backup = Path.Combine(backupRoot, $"{pluginId}-{Guid.CreateVersion7():n}");
        PluginArtifactMaintenance.MarkBackup(backup);
        // 换名失败多半是短暂的占用(杀毒软件正在扫刚落盘的 dll、资源管理器开着这个目录),
        // 或者就地装载的旧 ALC 刚 Unload 还没被回收。逼一轮 GC、稍等片刻再试几次;
        // 仍不成就把标记收回去并照原样抛出,由调用方把旧版挂回去。
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.Move(target, backup);
                    return backup;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < UpgradeMoveAttempts)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                await Task.Delay(UpgradeMoveRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            PluginArtifactMaintenance.RemoveBackupMarker(backup);
            throw;
        }
    }

    /// <summary>旧版目录换名的重试次数与间隔:合计约两秒,够短暂占用自行退去,又不至于让安装看起来卡死。</summary>
    private const int UpgradeMoveAttempts = 4;

    private static readonly TimeSpan UpgradeMoveRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>删掉换名成功后的备份,顺带收掉空了的备份窝 —— 插件根下不留看不懂的空目录。</summary>
    /// <param name="backup"><see cref="MoveAsideForUpgradeAsync" /> 给出的备份路径;<see langword="null" /> 时什么都不做。</param>
    private static void CleanUpgradeBackup(string? backup)
    {
        if (backup is null)
        {
            return;
        }
        TryDeleteDirectory(backup);
        if (!Directory.Exists(backup)) PluginArtifactMaintenance.RemoveBackupMarker(backup);
        try
        {
            string backupRoot = Path.GetDirectoryName(backup)!;
            if (Directory.Exists(backupRoot) && !Directory.EnumerateFileSystemEntries(backupRoot).Any())
            {
                Directory.Delete(backupRoot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 空窝删不掉无所谓,下次升级照样用它。
        }
    }

    /// <summary>
    /// 升级失败后把旧版搬回原位并重新挂上。搬不回去只记一行 —— 这已经是失败路径,
    /// 再抛一个异常只会盖掉用户真正该看到的那个原因。
    /// </summary>
    /// <param name="backup"><see cref="MoveAsideForUpgradeAsync" /> 给出的备份路径;<see langword="null" /> 表示本次是全新安装。</param>
    /// <param name="target">插件的正式目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task RestoreUpgradeBackupAsync(string? backup, string target, CancellationToken cancellationToken)
    {
        if (backup is null || !Directory.Exists(backup))
        {
            return;
        }
        try
        {
            Directory.Move(backup, target);
            PluginArtifactMaintenance.RemoveBackupMarker(backup);
            await AttachAsync(target, cancellationToken).ConfigureAwait(false);
            Log($"Restored the previous version of '{Path.GetFileName(target)}' after a failed upgrade.");
        }
        catch (Exception ex)
        {
            Log($"Could not restore '{Path.GetFileName(target)}' after a failed upgrade: {ex.Message}");
        }
    }

    /// <summary>
    /// 把一个刚落到用户插件根下的目录挂进运行时:读清单定状态、登记协议与命令触发器,
    /// 该开机激活的就激活。安装成功与回滚恢复走同一条,两条路因此不会长歪。
    /// </summary>
    /// <remarks>
    /// 装完随即激活会把 <see cref="SaveInstallReceiptAsync" /> 刚算过的目录哈希再算一遍。
    /// 看着是浪费,但**不要**在这里预置校验结果去省它:那等于把"落凭据 → 首次装载"之间的
    /// 窗口排除在校验之外,而省下的只是一次热缓存目录的哈希(几十毫秒)。
    /// 这个仓库对插件信任面的态度一贯是宁可多算一遍,别为这点时间换窗口。
    /// </remarks>
    /// <param name="directory">插件目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task AttachAsync(string directory, CancellationToken cancellationToken)
    {
        PluginDescriptor descriptor = Describe(directory, Path.Combine(directory, PluginManifestReader.FileName), [],
            false, out bool needsVerification);
        var runtime = new PluginRuntime { Descriptor = descriptor, NeedsVerification = needsVerification };
        lock (_gate)
        {
            _plugins.Add(runtime);
        }
        if (descriptor.State != PluginState.Discovered)
        {
            return;
        }
        DeclareProtocols(runtime);
        if (descriptor.Manifest!.ActivatesOnStartup)
        {
            await EnsureActivatedAsync(runtime, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RegisterActivationTriggers(runtime);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        // 进程内插件的入口 dll 可能仍被刚 Unload() 的可收集 ALC 锁着(卸载是异步的,
        // 要等 GC 回收才释放文件句柄)。删失败就逼一轮 GC 再试,几轮后仍不成才放弃。
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    return;
                }
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 3)
                {
                    AppLogger.LogWarning("Could not delete '{Directory}': {Error}", directory, ex.Message);
                    return;
                }
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    /// <summary>
    /// 落/清禁用状态。用户安装的插件写插件目录里的 <c>.disabled</c>(命令行工具也认这个标记);
    /// 另外两类记在数据根一侧的登记文件里:
    /// <list type="bullet">
    /// <item>
    /// 开发期插件:它的"插件目录"是工程的构建产物目录,标记写进去既会被 <c>dotnet clean</c>
    /// 顺手抹掉,又不会被 <c>dotnet build</c> 清除,于是表现为"我明明重编了怎么还是禁用状态"。
    /// </item>
    /// <item>
    /// 应用自带插件:安装目录在装好之后多半只读,写失败原先被静默吞掉 —— 禁用只在本次运行有效,
    /// 重启后插件又回到"运行中";就算写得进,下一次升级替换安装目录也会把标记一并抹掉。
    /// </item>
    /// </list>
    /// </summary>
    private void SetDisabledMarker(PluginDescriptor descriptor, bool disabled)
    {
        if (descriptor.IsDevelopment)
        {
            _devDisabled.Set(descriptor.Id, disabled);
            return;
        }
        if (UsesHostDisabledList(descriptor.Directory))
        {
            _hostDisabled.Set(descriptor.Id, disabled);
            if (disabled)
            {
                return;
            }
            // 启用时继续往下走:顺手清掉旧版本写进安装目录的标记,否则发现期仍会认它。
        }
        string marker = Path.Combine(descriptor.Directory, PluginContentHash.DisabledMarkerName);
        try
        {
            if (disabled)
            {
                File.WriteAllText(marker, "");
            }
            else if (File.Exists(marker))
            {
                File.Delete(marker);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 运行时状态仍已切换,只是这一次落不了盘 —— 至少留一行,别再静默。
            Log($"Could not {(disabled ? "write" : "remove")} the disabled marker of '{descriptor.Id}': {ex.Message}");
        }
    }

    /// <summary>该插件的禁用状态是否记在数据根一侧(应用自带插件,且宿主配了登记文件)。</summary>
    private bool UsesHostDisabledList(string directory) =>
        options.DisabledStateFile is not null && !IsUserPluginDirectory(directory);

    /// <summary>
    /// 数据根一侧的禁用登记(每行一个插件 id)。懒加载;登记文件缺席或读不出时为空集,
    /// 没配文件时只在本次运行内有效(headless 测试路径)。
    /// </summary>
    private sealed class DisabledPluginList(string? file)
    {
        private readonly Lock _gate = new();
        private HashSet<string>? _ids;

        public bool Contains(string pluginId)
        {
            lock (_gate)
            {
                return Load().Contains(pluginId);
            }
        }

        public void Set(string pluginId, bool disabled)
        {
            lock (_gate)
            {
                HashSet<string> ids = Load();
                if (disabled ? !ids.Add(pluginId) : !ids.Remove(pluginId))
                {
                    return; // 状态没变,不必落盘。
                }
                if (file is null)
                {
                    return;
                }
                try
                {
                    string? directory = Path.GetDirectoryName(file);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    File.WriteAllLines(file, ids.Order(StringComparer.OrdinalIgnoreCase));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log($"Could not persist the plugin disable list '{file}': {ex.Message}");
                }
            }
        }

        private HashSet<string> Load()
        {
            if (_ids is not null)
            {
                return _ids;
            }
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (file is not null && File.Exists(file))
                {
                    foreach (string line in File.ReadAllLines(file))
                    {
                        string id = line.Trim();
                        if (id.Length > 0 && !id.StartsWith('#'))
                        {
                            ids.Add(id);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"Could not read the plugin disable list '{file}': {ex.Message}");
            }
            return _ids = ids;
        }
    }

    /// <summary>发现并激活全部可用插件。幂等:重复调用为空操作。应在后台线程调用。</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }
            _started = true;
        }
        if (options.ProtocolRegistry is { } registry)
        {
            registry.ActivationRequested = ActivateForProtocolAsync;
        }
        foreach (IPluginSurfaceSource source in options.SurfaceSources)
        {
            source.SurfacesChanged += RaiseChanged;
        }
        // 主密码锁着时不在这里等:发现、应用自带插件照常;用户目录里的插件要校验收据,校验那一步自己等解锁(EnsureVerifiedAsync)。
        PluginArtifactMaintenance.Sweep(options.UserPluginRoot, options.DevShadowRootDirectory);
        PluginArtifactMaintenance.SweepShadows(options.InstalledShadowRootDirectory);
        await EnsureTrustInitializedAsync(cancellationToken, TrustUnlock.DontWait).ConfigureAwait(false);
        Discover();
        List<PluginRuntime> discovered;
        lock (_gate)
        {
            discovered = [.. _plugins.Where(p => p.Descriptor.State == PluginState.Discovered)];
        }

        // 惰性触发器先挂:注册占位命令是纯内存操作,把它排在启动激活之前,
        // 命令面板与协议页签就在最慢那个 onStartup 插件还在装载时已经可用了。
        PluginRuntime[] startup = [.. discovered.Where(r => r.Descriptor.Manifest!.ActivatesOnStartup)];
        foreach (PluginRuntime runtime in discovered.Except(startup))
        {
            // 惰性激活(蓝图 D7):只注册清单声明的占位命令,不碰程序集/不拉进程。
            RegisterActivationTriggers(runtime);
        }

        // 内容校验并行开跑,但**不在这里等** —— 它要读遍每个已安装插件的每个字节,
        // 而下面的 onStartup 激活只关心自己那一个插件校验完没有(经同一份记忆化结果,
        // 见 EnsureVerifiedAsync,不会重复算)。等在 StartAsync 末尾即可。
        Task verification = VerifyDiscoveredAsync(discovered);

        // onStartup 插件并行激活:它们互不相干(每个都有自己的 ALC / 进程与激活闸),
        // 串行只是让最慢的那一个决定所有人的等待。共享的命令注册表是线程安全的。
        if (startup.Length > 0 && !cancellationToken.IsCancellationRequested)
        {
            using IBackgroundActivityScope? activity = options.Activity?.Begin(
                Strings.Get("Msg_PluginActivating"), progress: startup.Length > 1 ? 0 : null);
            int done = 0;
            await Task.WhenAll(startup.Select(async runtime =>
            {
                // 走激活闸而不是直调:启动激活跑在后台线程上、耗时可达数秒,
                // 这期间用户完全来得及在管理页把它禁用掉。
                await EnsureActivatedAsync(runtime, cancellationToken).ConfigureAwait(false);
                if (startup.Length > 1)
                {
                    activity?.Report((double)Interlocked.Increment(ref done) / startup.Length);
                }
            })).ConfigureAwait(false);
        }

        StartDevWatchers();
        _ = IdleMonitorAsync();
        // 陈旧数据清理与冷启动预读都与"插件现在能不能用"无关,排到后台链上 ——
        // 尤其预读,它得等主窗口把首帧画完才开始,绝不与启动争磁盘。
        _ = HousekeepAsync(discovered);
        // 校验在这里收口:StartAsync 返回即意味着"被改动过的插件已经标红了"。
        // 它全程跑在后台线程上(见 App 的 Task.Run),等它不占用户任何可见时间。
        await verification.ConfigureAwait(false);
    }

    /// <summary>
    /// 启动后的后台家务:清理孤儿影子副本与已卸载插件的残留数据,随后做冷启动预读。
    /// 全程失败不上抛:家务做不成不该把插件运行时拖下水。
    /// </summary>
    private async Task HousekeepAsync(IReadOnlyList<PluginRuntime> discovered)
    {
        try
        {
            PurgeOrphanShadows();
            options.LogFiles?.CleanupExpired();
            await PurgeUninstalledDataAsync().ConfigureAwait(false);
            await PrewarmAsync(discovered).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停机,正常路径。
        }
        catch (Exception ex)
        {
            Log($"Plugin housekeeping failed: {ex.Message}");
        }
    }

    /// <summary>把清单声明的命令注册为占位:首次触发即激活插件并转交真实处理器。</summary>
    private void RegisterActivationTriggers(PluginRuntime runtime)
    {
        PluginManifest manifest = runtime.Descriptor.Manifest!;
        CommandContribution[] contributions = manifest.Contributes?.Commands ?? [];
        int protocols = (manifest.Contributes?.Protocols.Length ?? 0) + (manifest.Contributes?.Workspaces.Length ?? 0);
        if (contributions.Length == 0 && protocols == 0)
        {
            Log($"Plugin '{manifest.Id}' has no onStartup activation and no contributed commands, protocols or workspaces; it will never activate.");
            return;
        }
        if (contributions.Length == 0)
        {
            // 只贡献连接类型的插件(S3、Redis 都是):触发器是"用户在连接页选中这个页签",
            // 由注册表经 ActivationRequested 回调驱动,这里没有占位命令要挂。
            Log($"Plugin '{manifest.Id}' waiting lazily behind {protocols} connection tab(s).");
            return;
        }
        ICommandsApi commands = GetOrCreateCommandsApi(runtime);
        foreach (CommandContribution contribution in contributions)
        {
            string commandId = contribution.Id;
            try
            {
                commands.Register(new(commandId, contribution.Title, contribution.Category,
                    _ => OnTriggerCommandAsync(runtime, commandId)));
            }
            catch (Exception ex)
            {
                Log($"Failed to register placeholder command '{commandId}': {ex.Message}");
            }
        }
        Log(protocols == 0
            ? $"Plugin '{manifest.Id}' waiting lazily behind {contributions.Length} command trigger(s)."
            : $"Plugin '{manifest.Id}' waiting lazily behind {contributions.Length} command trigger(s) and {protocols} protocol tab(s).");
    }

    /// <summary>占位命令命中:激活插件,然后把这次触发转交激活期间注册的真实处理器。</summary>
    private async Task OnTriggerCommandAsync(PluginRuntime runtime, string commandId)
    {
        if (runtime.Descriptor.State == PluginState.Active)
        {
            // 已激活还进到占位回调 = 插件激活时没有按清单重注册该命令。
            ((IPluginLogger?)runtime.Logger)?.Warn($"Command '{commandId}' is declared in the manifest but was not registered during activation.");
            return;
        }
        if (await EnsureActivatedAsync(runtime).ConfigureAwait(false))
        {
            runtime.CommandsApi?.TryExecute(commandId); // 此刻已被插件的真实注册替换
        }
    }

    /// <summary>
    /// 串行化的按需激活;返回激活后是否 Active(Failed/Disabled 等不由命令救活)。
    /// <para>
    /// **所有激活入口都必须走这里**,而不是直接调 <see cref="ActivateAsync" />。
    /// 闸内会复核 <c>State == Discovered</c>,于是"装载途中用户在管理页点了禁用"这类
    /// check-then-act 被挡住 —— 否则 DisableAsync 会因为此刻 State 还不是 Active 而
    /// 跳过 DeactivateAsync,随后激活线程再把 State 覆盖回 Active:磁盘上写着已禁用、
    /// 进程里却仍在提供协议,注册表里还留下一份永远卸不掉的幽灵注册。
    /// </para>
    /// </summary>
    private async Task<bool> EnsureActivatedAsync(PluginRuntime runtime, CancellationToken cancellationToken = default)
    {
        await runtime.ActivationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (runtime.Descriptor.State == PluginState.Active)
            {
                return true;
            }
            if (runtime.Descriptor.State != PluginState.Discovered || _shutdown.IsCancellationRequested)
            {
                return false;
            }
            // 安全边界就在这一句:发现期不再做内容校验,但**任何**装载路径都得先过这道闸。
            if (await EnsureVerifiedAsync(runtime).ConfigureAwait(false) is { } rejection)
            {
                RejectAsTampered(runtime, rejection);
                return false;
            }
            await ActivateAsync(runtime, cancellationToken).ConfigureAwait(false);
            return runtime.Descriptor.State == PluginState.Active;
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
    }

    /// <summary>
    /// 已安装插件的内容校验(记忆化):比对目录内容 SHA256 与安装凭据。
    /// 通过返回 <see langword="null" />,否则返回面向用户的拒绝原因。
    /// <para>
    /// 一次进程生命周期内每个插件只算一遍 —— 校验要读遍插件目录的每个字节,
    /// 而"空闲回收 → 再触发激活"这种循环会反复走到这里。
    /// 目录内容中途被改的场景由重载路径负责(见 <see cref="ReloadAsync" />,它清掉记忆)。
    /// </para>
    /// </summary>
    private Task<string?> EnsureVerifiedAsync(PluginRuntime runtime)
    {
        if (!runtime.NeedsVerification)
        {
            return Task.FromResult<string?>(null);
        }
        lock (_gate)
        {
            return runtime.Verification ??= Task.Run(async () =>
            {
                // 校验读的是信任仓储里的凭据,仓储没初始化就无从比对。
                await EnsureTrustInitializedAsync(_shutdown.Token).ConfigureAwait(false);
                string? error = await VerifyOrAdoptInstallReceiptAsync(
                    runtime.Descriptor.Id, runtime.Descriptor.Directory).ConfigureAwait(false);
                runtime.ContentRead = true; // 刚把整个目录读了一遍 —— 预热不必再来一次。
                return error;
            });
        }
    }

    /// <summary>
    /// 把校验未通过的插件打成 Invalid,并撤下发现期已经挂出去的协议页签与占位命令。
    /// <para>
    /// 撤注册这一步不能省:校验推迟到发现之后,意味着页签与占位命令在校验有结论之前
    /// 就已经摆在用户面前了。留着它们,用户点下去只会得到一次静默的无反应
    /// (激活闸看到 Invalid 直接返回 false),而真正的原因写在管理页上没人会去看。
    /// </para>
    /// </summary>
    private void RejectAsTampered(PluginRuntime runtime, string rejection)
    {
        // 先写终态再撤注册(与 DisableAsync 同一顺序):反过来的话,两步之间的窗口里
        // 若有激活线程完成,它会把 State 覆盖回 Active 并重新注册协议。
        ApplyTransition(runtime.Descriptor, new Invalid(rejection));
        runtime.CommandsApi?.Dispose();
        runtime.CommandsApi = null;
        options.ProtocolRegistry?.RemovePlugin(runtime.Descriptor.Id);
        Log($"Refusing to load '{runtime.Descriptor.Id}': {rejection}");
        RaiseChanged();
    }

    /// <summary>
    /// 后台内容校验巡检:把发现期省下的那遍全量哈希并行补上,发现被改动的插件即刻标红。
    /// <para>
    /// 这不是安全边界(边界在 <see cref="EnsureActivatedAsync" /> 的闸上),而是"提前告知" ——
    /// 让管理页在用户点开它之前就把问题摆出来。并行度按 CPU 收敛:这活儿是磁盘密集型,
    /// 开太多线程只会让磁头/队列互相打架。
    /// </para>
    /// </summary>
    private async Task VerifyDiscoveredAsync(IReadOnlyList<PluginRuntime> candidates)
    {
        PluginRuntime[] pending = [.. candidates.Where(r =>
            r.NeedsVerification && r.Descriptor.State == PluginState.Discovered)];
        if (pending.Length == 0)
        {
            return;
        }
        using IBackgroundActivityScope? activity = options.Activity?.Begin(
            Strings.Get("Msg_PluginVerifying"), progress: 0);
        int done = 0;
        try
        {
            await Parallel.ForEachAsync(
                pending,
                new ParallelOptions
                {
                    // 这活儿是磁盘密集型:线程开多了只会让 IO 队列互相打架,4 条足够压住 SSD。
                    MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount),
                    CancellationToken = _shutdown.Token
                },
                async (runtime, _) =>
                {
                    string? rejection = await EnsureVerifiedAsync(runtime).ConfigureAwait(false);
                    // 状态复核:校验期间用户完全来得及禁用/卸载它,别把终态覆盖回去。
                    if (rejection is not null && runtime.Descriptor.State == PluginState.Discovered)
                    {
                        RejectAsTampered(runtime, rejection);
                    }
                    activity?.Report((double)Interlocked.Increment(ref done) / pending.Length,
                        DisplayNameOf(runtime.Descriptor));
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停机:未校验完的插件保持 Discovered,下次启动重来 ——
            // 装载路径上另有一道同样的闸,漏掉这一遍不构成放行。
        }
    }

    /// <summary>
    /// 惰性插件的冷启动预读:把插件目录里的程序集顺序读一遍,只为把它们抬进操作系统的文件缓存。
    /// <para>
    /// **不装载程序集、不创建 ALC、不跑 <c>ActivateAsync</c>** —— 惰性激活的语义分毫不动,
    /// 内存也不多占一个字节(读进去的是内核页缓存,吃紧时系统自己会回收)。
    /// 省掉的是用户按下命令那一刻的磁盘时间:那是首次激活里唯一一段与插件代码无关、
    /// 却又完全可以提前付掉的成本。
    /// </para>
    /// <para>
    /// 内容校验刚刚读过整个目录的插件直接跳过(<see cref="PluginRuntime.ContentRead" />) ——
    /// 已安装插件的预读实际上是免费搭了那遍哈希的车。
    /// </para>
    /// </summary>
    private async Task PrewarmAsync(IReadOnlyList<PluginRuntime> discovered)
    {
        if (!options.PrewarmLazyPlugins)
        {
            return;
        }
        // 起手先让路:主窗口的首帧、会话恢复与自动连接都排在预读前面。
        if (await DelayObservedAsync(options.PrewarmDelay).ConfigureAwait(false))
        {
            return;
        }
        PluginRuntime[] targets = [.. discovered.Where(r =>
            !r.ContentRead && r.Descriptor.State == PluginState.Discovered)];
        if (targets.Length == 0)
        {
            return;
        }
        using IBackgroundActivityScope? activity = options.Activity?.Begin(
            Strings.Get("Msg_PluginPrewarming"), progress: 0);
        long budget = options.PrewarmByteBudget;
        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < targets.Length && budget > 0; i++)
        {
            PluginRuntime runtime = targets[i];
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }
            // 逐个复核而不是一次性快照:预读期间插件完全可能已被触发激活,那就没必要再读了。
            if (runtime.Descriptor.State != PluginState.Discovered)
            {
                continue;
            }
            activity?.Report((double)i / targets.Length, DisplayNameOf(runtime.Descriptor));
            budget -= await PrewarmDirectoryAsync(runtime.Descriptor.Directory, budget).ConfigureAwait(false);
        }
        Log($"Prewarmed {targets.Length} lazily waiting plugin(s) in {stopwatch.ElapsedMilliseconds}ms " +
            $"({(options.PrewarmByteBudget - budget) / 1024}KB read into the file cache).");
    }

    /// <summary>顺序读一个插件目录下的程序集(只读不留);返回实际读取的字节数。</summary>
    private async Task<long> PrewarmDirectoryAsync(string directory, long budget)
    {
        long read = 0;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            // 只读顶层 dll:runtimes/ 下是按 RID 分叉的原生库,当前平台用得上的那几个
            // 会随首次 P/Invoke 自己进缓存,提前把所有平台的都读一遍纯属浪费。
            foreach (string file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                if (_shutdown.IsCancellationRequested || read >= budget)
                {
                    break;
                }
                try
                {
                    // SequentialScan 明确告诉内核这是"读一遍就走"的顺序访问;
                    // Asynchronous 让这条链不占线程池线程(预读是背景工作,不该挤占前台)。
                    await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        buffer.Length, FileOptions.SequentialScan | FileOptions.Asynchronous);
                    int chunk;
                    while ((chunk = await stream.ReadAsync(buffer, _shutdown.Token).ConfigureAwait(false)) > 0)
                    {
                        read += chunk;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 预读失败没有任何后果:该文件在真正装载时照常会被打开。
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return read;
    }

    /// <summary>面向用户的插件名:清单里的显示名,缺失时退回插件 id。</summary>
    private static string DisplayNameOf(PluginDescriptor descriptor) =>
        descriptor.Manifest is { } manifest ? DisplayNameOf(manifest) : descriptor.Id;

    /// <inheritdoc cref="DisplayNameOf(PluginDescriptor)" />
    private static string DisplayNameOf(PluginManifest manifest) =>
        manifest is { DisplayName: { Length: > 0 } name } ? name : manifest.Id;

    /// <summary>
    /// 空闲巡检。两类插件会被回收,清单占位(命令、连接页签)留守,再触发即重新激活:
    /// <list type="bullet">
    /// <item>
    /// 隔离插件(<c>idlePolicy: "recyclable"</c>,蓝图 04 §资源控制):连续无 RPC 往来且无打开面板,
    /// 超过 <see cref="PluginManagerOptions.IdleTimeout" />。
    /// </item>
    /// <item>
    /// 进程内惰性插件:名下没有开着的界面、没有执行中的命令、没有打开的隧道,
    /// 持续 <see cref="PluginManagerOptions.InProcessIdleTimeout" />。
    /// </item>
    /// </list>
    /// </summary>
    private async Task IdleMonitorAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            if (await DelayObservedAsync(options.IdleCheckInterval).ConfigureAwait(false))
            {
                return; // 停机
            }
            List<PluginRuntime> isolated;
            List<PluginRuntime> inProcess;
            long now = Environment.TickCount64;
            lock (_gate)
            {
                isolated = [.. _plugins.Where(r => IsRecyclableIsolated(r)
                                                   && now - r.LastActivityTicks >= options.IdleTimeout.TotalMilliseconds)];
                inProcess = [.. _plugins.Where(IsRecyclableInProcess)];
            }
            foreach (PluginRuntime runtime in isolated)
            {
                await RecycleAsync(runtime).ConfigureAwait(false);
            }
            foreach (PluginRuntime runtime in inProcess)
            {
                // 数界面要进各来源自己的锁,所以放在 _gate 外面做。
                // 忙就把起点挪到现在:阈值量的是"最后一个标签关掉之后",不是"激活之后"。
                if (IsInProcessBusy(runtime))
                {
                    runtime.LastActivityTicks = now;
                }
                else if (now - runtime.LastActivityTicks >= options.InProcessIdleTimeout.TotalMilliseconds)
                {
                    await RecycleAsync(runtime).ConfigureAwait(false);
                }
            }
        }
    }

    private static bool IsRecyclableIsolated(PluginRuntime runtime) =>
        runtime is { Process.IsBusy: false, OpenSurfaces: 0 }
        && runtime.Descriptor.State == PluginState.Active
        && runtime.Descriptor.Manifest is { IdlePolicy: PluginIdlePolicy.Recyclable } manifest
        && (manifest.Contributes?.Commands.Length ?? 0) > 0; // 没有回程触发器就不回收

    private bool IsRecyclableInProcess(PluginRuntime runtime) =>
        options.InProcessIdleTimeout >= TimeSpan.Zero
        && runtime is { Process: null, LoadContext: not null }
        && runtime.Descriptor is { State: PluginState.Active, Manifest: { ActivatesOnStartup: false } manifest }
        && HasReactivationTrigger(manifest);

    /// <summary>回收之后还有没有东西能把它叫回来:占位命令、协议页签或工作台页签。</summary>
    private static bool HasReactivationTrigger(PluginManifest manifest) =>
        manifest.Contributes is { } contributes
        && (contributes.Commands.Length > 0 || contributes.Protocols.Length > 0 || contributes.Workspaces.Length > 0);

    /// <summary>
    /// 进程内插件此刻是否还在被用:开着的面板 / 文档 / 会话(含正在打开的)、执行中的命令、打开的隧道。
    /// 数不出来时按"忙"处理 —— 宁可晚回收,也不把正在用的插件卸掉。
    /// </summary>
    private bool IsInProcessBusy(PluginRuntime runtime)
    {
        try
        {
            return runtime.Context?.Workers is PluginWorkers { HasRunningWorkers: true }
                   || Volatile.Read(ref runtime.RunningCommands) > 0
                   || runtime.Context?.RemoteTunnel.ActiveTunnels > 0
                   || runtime.Context?.RemoteExec is RemoteExecCapability { ActiveStreams: > 0 }
                   || runtime.Context?.RemoteFs is RemoteFsCapability { ActiveTransfers: > 0 }
                   || runtime.Descriptor.Manifest is not { } manifest
                   || CountOpenSurfaces(runtime, manifest) > 0;
        }
        catch (Exception ex)
        {
            Log($"Could not tell whether plugin '{runtime.Descriptor.Id}' is idle; keeping it loaded: {ex.Message}");
            return true;
        }
    }

    /// <summary>回收一个空闲插件:干净停用(隔离插件连进程一起)→ 回到 Discovered → 占位命令回挂。</summary>
    private async Task RecycleAsync(PluginRuntime runtime)
    {
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (runtime.Descriptor.State != PluginState.Active || _shutdown.IsCancellationRequested)
            {
                return;
            }
            bool isolated = runtime.Process is not null;
            // 闸内复核:排队等闸的这段时间里,用户完全可能刚打开了一个标签或触发了一条命令。
            if (!isolated && IsInProcessBusy(runtime))
            {
                runtime.LastActivityTicks = Environment.TickCount64;
                return;
            }
            Log(isolated
                ? $"Recycling idle plugin '{runtime.Descriptor.Id}' (no RPC activity and no open panels)."
                : $"Recycling idle in-process plugin '{runtime.Descriptor.Id}' "
                  + "(no open panels, documents or sessions, no running commands or tunnels).");
            await DeactivateAsync(runtime).ConfigureAwait(false);
            ApplyTransition(runtime.Descriptor, new Discovered());
            RegisterActivationTriggers(runtime);
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
        // 管理页开着时要看得到它从"后台运行"回到"待激活"。
        RaiseChanged();
    }

    /// <summary>可取消延时,经 ContinueWith 观察取消(不制造首发异常);返回是否已停机。</summary>
    private async Task<bool> DelayObservedAsync(TimeSpan delay)
    {
        var wait = Task.Delay(delay, _shutdown.Token);
        await wait.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
        return wait.IsCanceled;
    }

    /// <summary>插件卸载:删掉它发进消息中心的消息与静音记录(插件不能自己撤回已发的消息,卸载是唯一的收尾)。</summary>
    private async Task ForgetNotificationsAsync(string pluginId)
    {
        if (options.Notifications is not { } notifications)
        {
            return;
        }
        try
        {
            await notifications.ForgetPluginAsync(pluginId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"Could not remove notifications of '{pluginId}': {ex.Message}");
        }
    }

    /// <summary>
    /// 卸载清理(蓝图 03 §7):插件目录已不存在(≠ 被 .disabled 禁用,禁用者仍在盘上、
    /// 数据保留)即视为已卸载,其 SonnetDB 命名空间与数据目录整体删除,发进消息中心的消息与它自己的日志一并删掉。
    /// </summary>
    private async Task PurgeUninstalledDataAsync()
    {
        HashSet<string> installed;
        lock (_gate)
        {
            // 一切仍在盘上的插件都算"在装"(含 Invalid/Disabled/Incompatible —— 修好清单
            // 或重新启用后数据应仍在);Invalid 无清单者以目录名兜底。
            installed = [.. _plugins.Select(p => p.Descriptor.Id)];
        }
        try
        {
            if (options.UserPluginRoot is { } userRoot
                && Directory.Exists(Path.Combine(userRoot, UpgradeBackupDirectoryName)))
            {
                foreach (string backup in Directory.EnumerateDirectories(Path.Combine(userRoot, UpgradeBackupDirectoryName)))
                {
                    string name = Path.GetFileName(backup);
                    if (name.Length > 33 && PluginArtifactLease.IsArtifactName(name, name[..^32], "") && name[^33] == '-')
                        installed.Add(name[..^33]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Skipping plugin data cleanup while upgrade backups are unreadable: {ex.Message}");
            return;
        }
        if (options.Notifications is { } notifications)
        {
            try
            {
                await notifications.SweepUninstalledAsync(installed, _shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"Uninstalled-plugin notification sweep failed: {ex.Message}");
            }
        }
        if (options.Statuses is { } statuses)
        {
            await statuses.SweepUninstalledAsync(installed).ConfigureAwait(false);
        }
        if (options.DataStore is { } dataStore)
        {
            try
            {
                foreach (string orphan in await dataStore.ListPluginIdsAsync(_shutdown.Token).ConfigureAwait(false))
                {
                    if (!installed.Contains(orphan))
                    {
                        await dataStore.PurgeAsync(orphan, _shutdown.Token).ConfigureAwait(false);
                        Log($"Purged database data of uninstalled plugin '{orphan}'.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Uninstalled-plugin database sweep failed: {ex.Message}");
            }
        }
        try
        {
            if (Directory.Exists(options.DataRootDirectory))
            {
                foreach (string dir in Directory.EnumerateDirectories(options.DataRootDirectory))
                {
                    string id = Path.GetFileName(dir);
                    if (installed.Contains(id))
                    {
                        continue;
                    }
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        Log($"Purged data directory of uninstalled plugin '{id}'.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log($"Could not purge data directory of '{id}': {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Uninstalled-plugin directory sweep failed: {ex.Message}");
        }
        // 插件自己的日志也算它留下的数据(见 PurgePluginDataAsync):目录是在宿主没运行时删掉的,
        // 卸载那一路的 LogFiles.Delete 没机会跑,只能在这里按同一份名单清。顺带认领旧版本的轮转件名(不抛)。
        options.LogFiles?.SweepUninstalled(installed);
    }

    /// <summary>
    /// 该插件此刻开着的界面数:它弹出的面板、名下的工作台文档与协议会话;隔离插件另加其进程上报的面板数。
    /// 不在 <see cref="PluginState.Active" /> 时恒为 0。
    /// </summary>
    /// <remarks>
    /// 管理页据此区分"运行中"与"后台运行"。进程内插件激活后常驻,关掉标签不会停用它 ——
    /// 这是有意的(停用会丢掉插件的内存态,再开要重付激活成本),但界面上得说清楚。
    /// </remarks>
    /// <param name="pluginId">插件 id。</param>
    /// <returns>开着的界面数。</returns>
    public int GetOpenSurfaceCount(string pluginId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is not { Descriptor: { State: PluginState.Active, Manifest: { } manifest } })
        {
            return 0;
        }
        return CountOpenSurfaces(runtime, manifest);
    }

    /// <summary>该插件名下当前打开的协议连接数。</summary>
    public int GetOpenConnectionCount(string pluginId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is not { Descriptor: { State: PluginState.Active, Manifest: { } manifest } })
        {
            return 0;
        }
        return options.SurfaceSources.OfType<IPluginConnectionSource>()
            .Sum(source => source.CountOpenConnections(manifest));
    }

    /// <summary>断开插件名下的全部协议连接，并等待来源完成收尾。</summary>
    public async Task CloseOpenConnectionsAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            runtime = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (runtime is not { Descriptor: { State: PluginState.Active, Manifest: { } manifest } })
        {
            return;
        }
        foreach (IPluginConnectionSource source in options.SurfaceSources.OfType<IPluginConnectionSource>())
        {
            try
            {
                await source.CloseOpenConnectionsAsync(manifest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 一个来源收尾失败不能让其余来源的连接留着:随后的停用会把它们硬切断。
                Log($"Closing connections of plugin '{pluginId}' failed: {ex.Message}");
            }
        }
    }

    private int CountOpenSurfaces(PluginRuntime runtime, PluginManifest manifest)
    {
        int count = runtime.Process is null ? 0 : runtime.OpenSurfaces;
        if (runtime.Context?.Ui is IPluginSurfaceSource ui)
        {
            count += ui.CountOpenSurfaces(manifest);
        }
        foreach (IPluginSurfaceSource source in options.SurfaceSources)
        {
            count += source.CountOpenSurfaces(manifest);
        }
        return count;
    }

    /// <summary>隔离插件的子进程 id(测试与诊断用);非隔离/未运行返回 null。</summary>
    internal int? GetIsolatedProcessId(string pluginId)
    {
        lock (_gate)
        {
            return _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId)?.Process?.ProcessId;
        }
    }

    /// <summary>
    /// 扫描插件根目录:每个含 <c>plugin.json</c> 的一级子目录是一个候选插件。
    /// 只读清单不碰程序集,坏清单给出可读拒绝原因。internal 供单测直接驱动。
    /// </summary>
    internal void Discover()
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<PluginRuntime>();
        // 开发根排在正式根之后:同 id 先到先得,于是本机开发中的插件绝不会顶掉
        // 用户已安装的同名插件(反过来才是意外)。
        IEnumerable<(string Root, bool IsDev)> roots =
            options.PluginRoots.Select(r => (r, false)).Concat(options.DevPluginRoots.Select(r => (r, true)));
        foreach ((string root, bool isDev) in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            foreach (string dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            {
                string manifestPath = Path.Combine(dir, PluginManifestReader.FileName);
                if (!File.Exists(manifestPath))
                {
                    continue;
                }
                PluginDescriptor descriptor = Describe(dir, manifestPath, seenIds, isDev, out bool needsVerification);
                descriptor.IsDevelopment = isDev;
                found.Add(new() { Descriptor = descriptor, NeedsVerification = needsVerification });
            }
        }
        lock (_gate)
        {
            _plugins.AddRange(found);
        }
        // 协议页签在**发现期**就登记:连接配置页因此在不装载任何插件程序集的前提下
        // 也能画出 S3 之类的页签,用户点到它才触发惰性激活(启动零开销那条不能破)。
        foreach (PluginRuntime runtime in found)
        {
            DeclareProtocols(runtime);
        }
    }

    /// <summary>把某插件清单里声明的协议/工作台页签登记进注册表(仅对可用状态的插件)。</summary>
    private void DeclareProtocols(PluginRuntime runtime)
    {
        if (options.ProtocolRegistry is not { } registry || runtime.Descriptor.State != PluginState.Discovered)
        {
            return;
        }
        if (runtime.Descriptor.Manifest?.Contributes?.Protocols is { Length: > 0 } protocols)
        {
            registry.Declare(runtime.Descriptor.Id, protocols);
        }
        if (runtime.Descriptor.Manifest?.Contributes?.Workspaces is { Length: > 0 } workspaces)
        {
            registry.DeclareWorkspaces(runtime.Descriptor.Id, workspaces);
        }
    }

    /// <summary>
    /// 注册表的惰性激活回调:按协议 id 找到声明它的插件并激活。
    /// 幂等且串行(走 <see cref="EnsureActivatedAsync" /> 的激活闸),同一协议被并发请求也只装载一次。
    /// </summary>
    private async Task<bool> ActivateForProtocolAsync(string protocolId)
    {
        PluginRuntime? runtime;
        lock (_gate)
        {
            // 协议与工作台共用这一条惰性激活链路:两者在连接配置页上是同一排页签,
            // 用户点中哪个都只是"按 id 找到声明它的插件并激活"。
            runtime = _plugins.FirstOrDefault(p =>
                p.Descriptor.Manifest?.Contributes is { } contributes
                && (contributes.Protocols.Any(c => c.Id.Equals(protocolId, StringComparison.OrdinalIgnoreCase))
                    || contributes.Workspaces.Any(c => c.Id.Equals(protocolId, StringComparison.OrdinalIgnoreCase))));
        }
        return runtime is not null && await EnsureActivatedAsync(runtime).ConfigureAwait(false);
    }

    /// <summary>
    /// 读一份清单并给出描述。**不做安装凭据校验** —— 那要读遍插件目录的每个字节,
    /// 挂在发现路径上就是把启动堵在磁盘上。校验推迟到后台巡检与激活闸
    /// (见 <see cref="EnsureVerifiedAsync" />),安全边界不变:仍是"不校验不装载"。
    /// </summary>
    /// <param name="dir">插件目录。</param>
    /// <param name="manifestPath">清单文件路径。</param>
    /// <param name="seenIds">已见过的插件 id(用于查重)。</param>
    /// <param name="isDevelopment">是否来自开发期插件根。</param>
    /// <param name="needsVerification">输出:该插件是否仍待安装凭据校验。</param>
    /// <returns>插件描述。</returns>
    private PluginDescriptor Describe(string dir, string manifestPath, HashSet<string> seenIds, bool isDevelopment,
        out bool needsVerification)
    {
        needsVerification = false;
        PluginManifest manifest;
        try
        {
            manifest = PluginManifestReader.Load(manifestPath);
        }
        catch (PluginManifestException ex)
        {
            Log($"Rejected plugin at '{dir}': {ex.Message}");
            return ApplyTransition(new() { Directory = dir }, new Invalid(ex.Message));
        }
        var descriptor = new PluginDescriptor { Manifest = manifest, Directory = dir };
        needsVerification = !isDevelopment && options.TrustRepository is not null && IsUserPluginDirectory(dir);
        if (!seenIds.Add(manifest.Id))
        {
            ApplyTransition(descriptor, new Invalid($"Duplicate plugin id '{manifest.Id}' (already provided by an earlier plugin root)."));
        }
        else if (DescribeManifestVersionProblem(manifest) is { } versionProblem)
        {
            // 清单留在描述上(与重复 id 同一处置):管理页照常显示插件名、可卸载,id 也还是它自己的 ——
            // 置空清单的话,卸载清扫会按目录名认人,数据可能被当成孤儿删掉。
            Log($"Rejected plugin at '{dir}': {versionProblem}");
            ApplyTransition(descriptor, new Invalid(versionProblem));
        }
        else if (isDevelopment
                     ? _devDisabled.Contains(manifest.Id)
                     : File.Exists(Path.Combine(dir, PluginContentHash.DisabledMarkerName))
                       || (UsesHostDisabledList(dir) && _hostDisabled.Contains(manifest.Id)))
        {
            ApplyTransition(descriptor, new Disabled());
        }
        else if (manifest.ApiLevel > VelaPluginApi.Level)
        {
            ApplyTransition(descriptor, new Incompatible($"Plugin targets apiLevel {manifest.ApiLevel}, host supports up to {VelaPluginApi.Level}. Update VelaShell."));
        }
        else if (manifest.MinHostVersion is { } minHost && IsHostOlderThan(minHost))
        {
            ApplyTransition(descriptor, new Incompatible($"Plugin requires host >= {minHost}, current host is {options.HostVersion}."));
        }
        else if (manifest.MinSdkVersion is { } minSdk && IsOlder(VelaPluginApi.SdkVersion, minSdk))
        {
            // apiLevel 拦不住这一档:它只在**破坏性**变更时才动,而新增的接口方法 / DTO 字段
            // 不算破坏性。不在这里拦,插件就会装上、激活、然后在第一次调用新方法时
            // 抛一个 MissingMethodException —— 正是 apiLevel 当初要消灭的那种异常。
            ApplyTransition(descriptor, new Incompatible(
                $"Plugin requires plugin SDK >= {minSdk}, this host ships {VelaPluginApi.SdkVersion}. Update VelaShell."));
        }
        return descriptor;
    }

    internal static string PackageStagingRoot(string userRoot) =>
        Path.Combine(userRoot, ".staging", "velashell-vpx");

    private bool IsUserPluginDirectory(string directory) =>
        options.UserPluginRoot is { } root && IsUnder(directory, root);

    /// <summary>
    /// 比对插件目录内容与安装收据;没有收据的旁装目录在这里被**收养**成基线。
    /// 通过返回 <see langword="null" />,否则返回面向用户的拒绝原因。
    /// <para>
    /// 收据分两种,给出的保证也不同:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// 管理页装的(<c>LegacyAdopted == false</c>):收据是宿主亲手在解包之后立刻落下的,
    /// 它确实等于"这个目录出自那个包"。此后内容变了就是被别的程序动过,一律拒装载。
    /// </item>
    /// <item>
    /// 旁装的(命令行 <c>vela-plugin install</c>,或者直接把目录放进插件根):
    /// 宿主第一次看见它时目录已经在那儿了,没有任何东西能证明它出自哪个包 ——
    /// 此时建立的基线只是"我第一次见到它时长这样",TOFU 而已。
    /// 这类收据不作为拒装载的依据(命令行手册写明旁装换来的代价就是没有事后防篡改),
    /// 内容变了就重新记一遍并留一条日志。
    /// </item>
    /// </list>
    /// <para>
    /// 之所以要收养而不是直接拒绝:装载前的把关(签名、清单、apiLevel、容器摘要)命令行一条不少,
    /// 拒绝旁装目录并不能挡住"能往插件目录写文件的进程"—— 那种进程本来就以用户身份在跑 ——
    /// 却会把文档里写明支持的两条安装路径全部堵死。真正值钱的是第一种收据,它没有被削弱。
    /// </para>
    /// </summary>
    private async Task<string?> VerifyOrAdoptInstallReceiptAsync(string pluginId, string directory)
    {
        if (_trustLoadError is not null)
        {
            return $"Plugin trust store is unavailable; refusing to load user plugin ({_trustLoadError}).";
        }
        if (options.TrustRepository is null || _trustState is null)
        {
            return "Plugin trust store is unavailable; refusing to load user plugin.";
        }
        string actual;
        try
        {
            actual = PluginContentHash.Compute(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return $"Installed plugin files could not be verified: {ex.Message}";
        }

        // 读与写都在同一把锁里:写收据的那几条路径(装、卸、这里)会就地改同一个字典。
        await _trustStateGate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            InstalledPluginReceipt? receipt = _trustState.Receipts.GetValueOrDefault(pluginId);
            if (receipt is not null && ContentMatches(actual, receipt.ContentSha256))
            {
                if (!receipt.LegacyAdopted && options.UserPluginRoot is { } userRoot)
                    PluginArtifactMaintenance.CleanVerifiedBackups(userRoot, pluginId, receipt.ContentSha256);
                return null;
            }
            if (receipt is { LegacyAdopted: false })
            {
                return "Installed plugin files changed after installation. Reinstall the original package "
                       + "from the plugin manager.";
            }
            _trustState.Receipts[pluginId] = new(pluginId, actual, null, null,
                LegacyAdopted: true, DateTimeOffset.UtcNow);
            try
            {
                await options.TrustRepository.SaveAsync(_trustState, _shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (receipt is null)
                {
                    _trustState.Receipts.Remove(pluginId);
                }
                else
                {
                    _trustState.Receipts[pluginId] = receipt;
                }
                // 记不下基线就不放行:否则每次启动都要重新收养,等于这份保护根本不存在。
                return $"Installation baseline for this plugin could not be recorded: {ex.Message}";
            }
            Log(receipt is null
                ? $"Adopted side-loaded plugin '{pluginId}' as its own installation baseline "
                  + "(installed outside the plugin manager; no post-install tamper detection)."
                : $"Side-loaded plugin '{pluginId}' changed on disk; installation baseline re-recorded.");
            return null;
        }
        finally
        {
            _trustStateGate.Release();
        }
    }

    private static bool ContentMatches(string actual, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected));

    /// <summary>
    /// 清单的三个版本字段(<c>version</c> / <c>minHostVersion</c> / <c>minSdkVersion</c>)再按
    /// <see cref="SemanticVersion" /> 校验一遍;合格时为 <see langword="null" />,否则给出写给插件作者看的原因。
    /// </summary>
    /// <remarks>
    /// SDK 的清单校验用正则 <c>^\d+(\.\d+){1,3}(-[0-9A-Za-z.-]+)?$</c>,比宿主、<c>vela-plugin</c> 与商店共用的
    /// <see cref="SemanticVersion" /> 宽:<c>1.0.0-beta.01</c>(预发布的纯数字标识符带前导零)、<c>1.0.0-a..b</c>
    /// (空标识符)能过正则,却解析不出版本 —— 这样的插件装得上,之后「有没有新版」永远查不到、装载闸一律放行,
    /// 用户看不出任何异样。维护者 2026-10-25 定(第二轮第 28 条):宿主收紧到与 <see cref="SemanticVersion" /> 一致,
    /// 商店下一版上传时同样拒收。只收紧 SDK 正则已经放过的那部分(先过 SDK 校验才走到这里),所以 <c>v</c> 前缀与
    /// <c>+构建元数据</c> 照旧不收。
    /// </remarks>
    internal static string? DescribeManifestVersionProblem(PluginManifest manifest)
    {
        return Check("version", manifest.Version)
               ?? (manifest.MinHostVersion is { } minHost ? Check("minHostVersion", minHost) : null)
               ?? (manifest.MinSdkVersion is { } minSdk ? Check("minSdkVersion", minSdk) : null);

        static string? Check(string field, string value)
        {
            if (SemanticVersion.TryParse(value, out _))
            {
                return null;
            }
            int dash = value.IndexOf('-');
            string[] identifiers = dash >= 0 ? value[(dash + 1)..].Split('.') : [];
            if (identifiers.Any(static part => part.Length == 0))
            {
                return $"Invalid {field} '{value}': pre-release identifiers must not be empty (no \"..\", leading or trailing \".\"). "
                       + "VelaShell, vela-plugin and the plugin store compare versions by SemVer 2.0 and cannot order this one.";
            }
            if (identifiers.Any(IsZeroPadded))
            {
                string fixedUp = value[..(dash + 1)] + string.Join('.', identifiers.Select(
                    static part => IsZeroPadded(part) ? part.TrimStart('0') is { Length: > 0 } trimmed ? trimmed : "0" : part));
                return $"Invalid {field} '{value}': numeric pre-release identifiers must not have leading zeros under SemVer 2.0 "
                       + $"(\"01\" cannot be ordered against \"1\"). Write '{fixedUp}' instead.";
            }
            return $"Invalid {field} '{value}': not a version VelaShell can compare (each number must fit in 32 bits; "
                   + "expected e.g. \"1.2.0\" or \"1.2.0-beta.1\").";
        }

        static bool IsZeroPadded(string part) => part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit);
    }

    /// <summary>宿主版本是否低于要求(数字段比较,忽略预发布后缀;不可解析时不拦)。</summary>
    private bool IsHostOlderThan(string minHostVersion) => IsOlder(options.HostVersion, minHostVersion);

    /// <summary>
    /// <paramref name="actual" /> 是否比 <paramref name="required" /> 老。装载闸的口径,与 CLI、商店共用 SDK 的
    /// <see cref="SemanticVersion" />:只比数字段(<see cref="SemanticVersion.CompareCoreTo" />),预发布后缀被忽略
    /// (<c>1.1.0-beta</c> 视作 <c>1.1.0</c>)—— 把 beta 判成"不够新"会让预览版宿主装不上为它写的插件,
    /// 而那正是预览版存在的意义。第四段参与比较(<c>1.2.3.1</c> 高于 <c>1.2.3</c>,<c>1.2.3.0</c> 等于 <c>1.2.3</c>)。
    /// 任一侧解析不出版本号就放行 —— 拦下一个只是版本号写得怪的插件,损失大于收益。
    /// </summary>
    /// <param name="actual">实际版本。</param>
    /// <param name="required">要求的最低版本。</param>
    /// <returns>实际版本更老时为 true。</returns>
    private static bool IsOlder(string actual, string required) =>
        SemanticVersion.TryParse(actual, out SemanticVersion left)
        && SemanticVersion.TryParse(required, out SemanticVersion right)
        && left.CompareCoreTo(right) < 0;

    private async Task ActivateAsync(PluginRuntime runtime, CancellationToken cancellationToken)
    {
        PluginDescriptor descriptor = runtime.Descriptor;
        PluginManifest manifest = descriptor.Manifest!;
        var stopwatch = Stopwatch.StartNew();
        // 用户按下命令到插件真正就绪之间可以有好几秒(装载 + JIT,隔离模式还要拉进程),
        // 这段时间界面上必须有东西在转 —— 否则那次点击看起来就是没反应。
        using IBackgroundActivityScope? activity = options.Activity?.Begin(
            Strings.Get("Msg_PluginLoading"), DisplayNameOf(descriptor));
        try
        {
            // 开发期插件与已安装的进程内插件先落一份影子副本再装载:否则运行中的插件锁住工程 bin
            // 或安装目录里的 dll(插件漏了引用时一锁就是到宿主退出),
            // Windows 上就没法边跑边重编(见 PrepareLoadDirectory)。
            string sourceEntry = Path.GetFullPath(Path.Combine(descriptor.Directory, manifest.Entry));
            if (!File.Exists(sourceEntry))
            {
                throw new FileNotFoundException($"Entry assembly '{manifest.Entry}' not found in plugin directory.");
            }
            descriptor.EntryTimestampUtc = TryGetWriteTimeUtc(sourceEntry);
            string loadDirectory = PrepareLoadDirectory(runtime);
            descriptor.LoadDirectory = loadDirectory;
            string entryPath = Path.GetFullPath(Path.Combine(loadDirectory, manifest.Entry));
            if (!File.Exists(entryPath))
            {
                throw new FileNotFoundException($"Entry assembly '{manifest.Entry}' not found in plugin directory.");
            }
            PluginContext context = CreateContext(manifest, runtime);
            runtime.Context = context;
            if (manifest.HostMode == PluginHostMode.InProcess)
            {
                context.Workers = CreateWorkers(runtime, manifest, entryPath, context);
            }

            if (manifest.HostMode == PluginHostMode.Isolated)
            {
                await ActivateIsolatedAsync(runtime, manifest, entryPath, context, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ActivateInProcessAsync(runtime, manifest, entryPath, context, cancellationToken).ConfigureAwait(false);
            }
            ApplyTransition(descriptor, new Active());
            // 空闲回收从激活完成起计:命令触发激活后,插件往往还要再过一会儿才把面板弹出来。
            runtime.LastActivityTicks = Environment.TickCount64;
            Log($"Activated '{manifest.Id}' v{manifest.Version} ({manifest.HostMode}) in {stopwatch.ElapsedMilliseconds}ms.");
            GetOrCreateLogger(runtime).WriteHostEvent(
                $"Activated v{manifest.Version} ({manifest.HostMode}) in {stopwatch.ElapsedMilliseconds}ms.");
        }
        catch (Exception ex)
        {
            // 取消的两种来源要分开说:宿主在关(那不是插件的错,也不是超时),与激活真的超时。
            // 原先一律写成「Activation timed out after <激活超时>s」,于是任何一段
            // 被取消的等待都顶着激活超时的名字与秒数出现 —— 报告里那个数字对不上实际
            // 等过的时间,查的人先被送错方向(隔离插件的连接超时曾整整绕了一圈)。
            ApplyTransition(descriptor, new Failed(ex switch
            {
                OperationCanceledException when cancellationToken.IsCancellationRequested
                                                || _shutdown.IsCancellationRequested
                    => "Activation was cancelled (the host is shutting down).",
                OperationCanceledException => $"Activation timed out after {options.ActivationTimeout.TotalSeconds:0}s.",
                _ => ex.Message
            }));
            Log($"Failed to activate '{manifest.Id}': {descriptor.Error}");
            // 插件自己的日志里留完整异常:管理页那一行只放得下 Message,排障要的是堆栈。
            GetOrCreateLogger(runtime).WriteHostEvent($"Failed to activate: {descriptor.Error}{Environment.NewLine}{ex}");
            await CleanupRuntimeAsync(runtime).ConfigureAwait(false);
        }
        RaiseChanged();
    }

    private async Task ActivateInProcessAsync(PluginRuntime runtime, PluginManifest manifest, string entryPath,
        PluginContext context, CancellationToken cancellationToken)
    {
        var loadContext = new PluginAssemblyLoadContext(manifest.Id, entryPath);
        runtime.LoadContext = loadContext;
        Assembly assembly = loadContext.LoadFromAssemblyPath(entryPath);
        Type entryType = PluginEntryLocator.FindEntryType(assembly);
        var instance = (IVelaPlugin)Activator.CreateInstance(entryType)!;
        runtime.Instance = instance;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        // 挂着调试器时放宽激活超时:断点停住的是整个进程,而 CancelAfter 的计时按墙钟走 ——
        // 不放宽的话,在 ActivateAsync 里下个断点、看两眼变量,恢复执行时激活已经被判超时。
        cts.CancelAfter(Debugger.IsAttached ? DebugActivationTimeout : options.ActivationTimeout);
        // WaitAsync:即使插件无视取消令牌,宿主也不陪它挂着。
        await instance.ActivateAsync(context, cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 进程内插件的 worker 集合。每个 worker 有自己的一份宿主侧能力实例(独立生命周期、事件订阅与传输资源),
    /// KV、机密与日志沿用插件本体的那一份 —— 文件存储有内存缓存,两份实例会各自覆盖对方的写入。
    /// worker 进程退出时只撤它自己的能力实例,不碰插件本体的。
    /// </summary>
    private PluginWorkers CreateWorkers(PluginRuntime runtime, PluginManifest manifest, string entryPath, PluginContext owner)
    {
        HostPluginLogger log = GetOrCreateLogger(runtime);
        bool isAiPlugin = string.Equals(manifest.Id, "velashell.ai", StringComparison.OrdinalIgnoreCase);
        var workers = new PluginWorkers(async (entryType, token) =>
        {
            var workerRuntime = new PluginRuntime { Descriptor = runtime.Descriptor, Logger = log };
            PluginContext workerContext = CreateContext(manifest, workerRuntime, owner);
            void CleanupWorker()
            {
                if (isAiPlugin)
                {
                    options.McpRuntimeTracker?.Clear();
                }
                CancelLifetime(workerRuntime);
                try
                {
                    workerContext.Dispose();
                }
                catch (Exception ex)
                {
                    Log($"Cleaning up a worker of plugin '{manifest.Id}' failed: {ex.Message}");
                }
                workerRuntime.Lifetime?.Dispose();
            }
            return await PluginProcessClient.StartAsync(manifest, entryPath, workerContext,
                options.HostVersion, owner.DataDirectory, options.ActivationTimeout,
                options.IsolatedStartupTimeout, token, processOutput: log.WriteProcessOutput,
                workerType: entryType, workerCleanup: CleanupWorker).ConfigureAwait(false);
        }, options.HeartbeatInterval, owner.Shutdown);
        if (isAiPlugin && options.McpRuntimeTracker is { } tracker)
        {
            tracker.SetDisconnectHandler((mcpSessionId, ct) =>
                workers.TryInvokeOnRunningWorkersAsync(
                    "disconnect",
                    System.Text.Json.JsonSerializer.SerializeToElement(new { sessionId = mcpSessionId }),
                    ct));
        }
        return workers;
    }

    /// <summary>调试期的激活超时:够人看完一屏变量,又不至于真挂死时永远等下去。</summary>
    private static readonly TimeSpan DebugActivationTimeout = TimeSpan.FromMinutes(10);

    /// <summary>该插件是否处于调试目标集合(见 <see cref="PluginManagerOptions.DebugPluginIds" />)。</summary>
    private bool IsDebugTarget(string pluginId) =>
        options.DebugPluginIds.Count > 0
        && (options.DebugPluginIds.Contains("*")
            || options.DebugPluginIds.Contains(pluginId, StringComparer.OrdinalIgnoreCase));

    /// <summary>隔离模式:拉起 PluginHost 进程并经 RPC 激活(设计稿 02/04/05)。</summary>
    private async Task ActivateIsolatedAsync(PluginRuntime runtime, PluginManifest manifest, string entryPath,
        PluginContext context, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        bool debug = IsDebugTarget(manifest.Id);
        if (debug)
        {
            Log($"Plugin '{manifest.Id}' starts in debug mode: the host process waits for a debugger, " +
                "activation timeout is relaxed and the heartbeat is off.");
        }
        PluginProcessClient client = await PluginProcessClient.StartAsync(manifest, entryPath, context,
            options.HostVersion, context.DataDirectory,
            debug ? DebugActivationTimeout : options.ActivationTimeout,
            debug ? DebugActivationTimeout : options.IsolatedStartupTimeout, cts.Token,
            options.ThemeTokensProvider, options.EmbedHost, debug,
            processOutput: GetOrCreateLogger(runtime).WriteProcessOutput).ConfigureAwait(false);
        runtime.Process = client;
        runtime.LastActivityTicks = Environment.TickCount64;
        runtime.OpenSurfaces = 0;
        if (debug)
        {
            // pid 既进日志也落文件:IDE 的"附加到进程"要的是这个数字,
            // 而在日志里翻它是本可以省掉的一步(同时挂了两个隔离插件时按进程名还会挑错)。
            WriteDebugPidFile(manifest.Id, client.ProcessId);
            Log($"Plugin host for '{manifest.Id}' is waiting for a debugger: pid {client.ProcessId}.");
            try
            {
                DebugAttachRequested?.Invoke(manifest.Id, client.ProcessId);
            }
            catch
            {
                // 通知订阅方异常不回灌运行时。
            }
        }
        client.Crashed += () => OnIsolatedCrashed(runtime);
        client.Activity += () => runtime.LastActivityTicks = Environment.TickCount64;
        client.SurfacesChanged += count =>
        {
            runtime.OpenSurfaces = count;
            RaiseChanged();
        };
        // 调试目标不发心跳:断点会冻住插件进程的全部线程,ping 必然连续失败,
        // 而心跳失败的处置是强杀 —— 那就等于"下断点即插件被杀"。
        client.StartHeartbeat(debug ? TimeSpan.Zero : options.HeartbeatInterval);
    }

    /// <summary>
    /// 隔离插件崩溃处置(蓝图 04):窗口内按退避序列自动重启,超限判 Failed 不再自愈
    /// (管理页标红,等待用户处置)。崩溃只影响该插件自己。
    /// </summary>
    private void OnIsolatedCrashed(PluginRuntime runtime)
    {
        PluginTransition transition;
        lock (_gate)
        {
            if (_disposed || runtime.Descriptor.State != PluginState.Active)
            {
                return;
            }
            long now = Environment.TickCount64;
            runtime.CrashTimes.RemoveAll(t => now - t > options.CrashRestartWindow.TotalMilliseconds);
            runtime.CrashTimes.Add(now);
            int attempt = runtime.CrashTimes.Count;
            if (attempt > options.CrashRestartBackoff.Count)
            {
                transition = new Failed(
                    $"Plugin process crashed {attempt} times within {options.CrashRestartWindow.TotalMinutes:0} minutes; giving up.");
            }
            else
            {
                TimeSpan delay = options.CrashRestartBackoff[attempt - 1];
                transition = new Crashed(
                    $"Plugin process exited unexpectedly; restarting in {delay.TotalSeconds:0.#}s (attempt {attempt}/{options.CrashRestartBackoff.Count}).", delay);
            }
            ApplyTransition(runtime.Descriptor, transition);
        }
        Log($"Plugin '{runtime.Descriptor.Id}' crashed: {runtime.Descriptor.Error}");
        GetOrCreateLogger(runtime).WriteHostEvent($"Crashed: {runtime.Descriptor.Error}");
        CleanupRuntime(runtime);
        RaiseChanged();
        if (transition is Crashed crashed)
        {
            _ = RestartAfterAsync(runtime, crashed.RestartDelay);
        }
    }

    private async Task RestartAfterAsync(PluginRuntime runtime, TimeSpan delay)
    {
        if (await DelayObservedAsync(delay).ConfigureAwait(false) || _disposed)
        {
            return;
        }
        // 走激活闸并复核状态:退避等待的这几秒里,用户完全来得及在管理页禁用/卸载/重载它。
        // 原先直调 ActivateAsync,于是被禁用的插件会在退避到点后被拉起、状态写回 Active ——
        // 磁盘上写着已禁用,管理页却显示"运行中"。
        await runtime.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (runtime.Descriptor.State != PluginState.Crashed || _shutdown.IsCancellationRequested)
            {
                return;
            }
            Log($"Restarting crashed plugin '{runtime.Descriptor.Id}'.");
            await ActivateAsync(runtime, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            runtime.ActivationGate.Release();
        }
    }

    private HostPluginLogger GetOrCreateLogger(PluginRuntime runtime)
        => runtime.Logger ??= new(runtime.Descriptor.Id, options.LogFiles);

    /// <summary>
    /// 某个插件自己的日志尾部(插件管理页「查看日志」)。没配日志文件(headless)或插件还没写过时正文为空。
    /// </summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="maxBytes">最多取多少字节。</param>
    public PluginLogTail ReadLogTail(string pluginId, int maxBytes = PluginLogFiles.DefaultTailBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        return options.LogFiles?.ReadTail(pluginId, maxBytes) ?? new(string.Empty, null, false);
    }

    /// <summary>插件日志所在的目录;没配日志文件时为 null。</summary>
    public string? LogDirectory => options.LogFiles?.Directory;

    /// <summary>每插件命令能力(懒建、占位与真实注册共用;停用后置空重建)。</summary>
    private ICommandsApi GetOrCreateCommandsApi(PluginRuntime runtime)
    {
        HostPluginLogger log = GetOrCreateLogger(runtime);
        return runtime.CommandsApi ??= new ActivityTrackingCommands(
            options.CommandsFactory?.Invoke(runtime.Descriptor.Id, log) ?? new NullCommandsApi(log), runtime);
    }

    /// <summary>
    /// 命令能力的计数外壳:插件命令执行期间记为忙,空闲回收不在命令跑到一半时把插件卸掉 ——
    /// 例如"从 SSH 会话探测 Redis"在后台扫端口,那段时间插件名下一个标签都没开。
    /// </summary>
    private sealed class ActivityTrackingCommands(ICommandsApi inner, PluginRuntime runtime) : ICommandsApi, IDisposable
    {
        public IDisposable Register(PluginCommandDescriptor command)
        {
            ArgumentNullException.ThrowIfNull(command);
            Func<CancellationToken, Task> execute = command.ExecuteAsync;
            return inner.Register(command with
            {
                ExecuteAsync = async cancellationToken =>
                {
                    Interlocked.Increment(ref runtime.RunningCommands);
                    try
                    {
                        await execute(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref runtime.RunningCommands);
                        runtime.LastActivityTicks = Environment.TickCount64;
                    }
                }
            });
        }

        public bool TryExecute(string commandId) => inner.TryExecute(commandId);

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }

    /// <param name="manifest">插件清单。</param>
    /// <param name="runtime">上下文归属的运行时(提供日志与停机令牌)。</param>
    /// <param name="parent">非 null 时造的是该插件 worker 的上下文:停机令牌挂在插件本体之下,存储与机密共用,
    /// 没有命令、界面、协议、工作台与终端视图。</param>
    private PluginContext CreateContext(PluginManifest manifest, PluginRuntime runtime, PluginContext? parent = null)
    {
        bool worker = parent is not null;
        string dataDirectory = Path.Combine(options.DataRootDirectory, manifest.Id);
        Directory.CreateDirectory(dataDirectory);
        HostPluginLogger log = GetOrCreateLogger(runtime);
        // 每插件一份停机令牌:停用这一个插件时单独触发,宿主退出时随总令牌一起触发。
        // 原先交出去的是宿主的总令牌,按契约监听它的后台循环只有退出应用才会停 ——
        // 禁用插件后它们照跑,还攥着插件自己的委托,把可收集 ALC 钉在内存里。
        runtime.Lifetime?.Dispose();
        runtime.Lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, parent?.Shutdown ?? default);
        IPluginStorage storage = parent?.Storage ?? options.DataStore?.CreateStorage(manifest.Id) ?? new JsonFilePluginStorage(dataDirectory);
        if (parent is null
            && string.Equals(manifest.Id, "velashell.ai", StringComparison.OrdinalIgnoreCase)
            && options.McpRuntimeTracker is { } mcpTracker)
        {
            storage = mcpTracker.WrapStorage(storage);
        }
        return new()
        {
            PluginId = manifest.Id,
            PluginVersion = manifest.Version,
            DataDirectory = dataDirectory,
            Host = new HostInfoCapability(options.HostVersion, options.Theme, options.Localization),
            Log = log,
            // 数据后端优先 SonnetDB(按插件 id 命名空间隔离,卸载可整体清除);
            // 无 DB 的宿主(headless 测试)退回数据目录文件。
            Storage = storage,
            // 时序只有 SonnetDB 后端能提供(文件退化实现没有意义):无 DB 的宿主一律报不可用。
            TimeSeries = options.DataStore?.CreateTimeSeries(manifest.Id) ?? new UnavailableTimeSeries(),
            // 会话能力按插件分实例:开出来的会话记在实例里,CloseAsync 据此判"这条是不是你开的"。
            Sessions = options.Connections is { } connections
                ? new SessionsCapability(manifest.Id, connections, options.SessionProfiles, options.SessionOpener)
                : new EmptySessionsApi(),
            RemoteFs = options is { Sftp: { } sftp, Connections: { } conn }
                ? new RemoteFsCapability(sftp, conn, lifetime: runtime.Lifetime.Token, pluginId: manifest.Id,
                    uploadPermissions: options.UploadPermissions, storage: storage)
                : new UnavailableRemoteFs(),
            RemoteExec = options.Connections is { } execConnections
                ? new RemoteExecCapability(execConnections, manifest.Id, options.SudoPrompt, runtime.Lifetime.Token,
                    isWorker: worker, activity: options.ExecActivity, mcpTracker: options.McpRuntimeTracker)
                : new UnavailableRemoteExec(),
            RemoteTunnel = options.Connections is { } tunnelConnections
                ? new RemoteTunnelCapability(tunnelConnections)
                : new UnavailableRemoteTunnel(),
            // 出站 TCP 按宿主代理设置拨号;没有解析器(测试宿主)时直连。
            Network = new NetworkCapability(options.ProxyResolver),
            Commands = worker ? new NullCommandsApi(log) : GetOrCreateCommandsApi(runtime),
            Events = new PluginEventHub(log, options.Connections, options.Theme, options.Localization),
            // 主题能力挂在共享采集点上(每次换肤只采一份快照,全部插件共用)。
            // 没有主题服务的宿主(headless 测试)退化成一套固定的默认主题。
            Theme = options.Theme is null
                ? new StaticHostTheme()
                : new HostThemeCapability(log, _themeSource.Value),
            Ui = worker ? new NullUiApi(log) : CreateUi(manifest.Id, log),
            // 主密码锁着时先等交互式解锁(取消报权限被拒,绝不交回 null —— 见 MasterPasswordGatedSecrets)。
            Secrets = parent?.Secrets ?? MasterPasswordGatedSecrets.Wrap(options.DataStore is { } dataStore
                ? dataStore.CreateSecrets(manifest.Id)
                : options.SecretProtector is { } protector
                    ? new ProtectedSecretsCapability(dataDirectory, protector)
                    : new UnavailableSecrets(), options.MasterPassword),
            Clipboard = options.Clipboard ?? new UnavailableClipboard(),
            Terminal = options.TerminalFactory?.Invoke(manifest.Id, log) ?? new UnavailableTerminal(),
            TerminalView = worker ? new UnavailableTerminalView() : options.TerminalView ?? new UnavailableTerminalView(),
            Protocols = !worker && options.ProtocolRegistry is { } protocols
                ? new ProtocolsCapability(manifest.Id, protocols, log)
                : new UnavailableProtocols(),
            Workspaces = !worker && options.ProtocolRegistry is { } workspaces
                ? new WorkspacesCapability(manifest.Id, workspaces, log)
                : new UnavailableWorkspaces(),
            Shutdown = runtime.Lifetime.Token
        };
    }

    /// <summary>
    /// 造插件的界面能力。实例若能统计自己开着的面板,就把它的变化接到 <see cref="Changed" /> 上:
    /// 管理页开着时,插件的面板一开一关,"运行中 / 后台运行"随之刷新。
    /// 订阅只让界面能力实例(宿主类型)指向本管理器,不反向握住插件的任何东西。
    /// </summary>
    private PluginSdk.Ui.IUiApi CreateUi(string pluginId, HostPluginLogger log)
    {
        PluginSdk.Ui.IUiApi ui = options.UiFactory?.Invoke(pluginId, log) ?? new NullUiApi(log);
        if (ui is IPluginSurfaceSource source)
        {
            source.SurfacesChanged += RaiseChanged;
        }
        return ui;
    }

    /// <summary>停用全部活跃插件并卸载其 ALC。退出路径上有严格时限,不被慢插件拖住。</summary>
    public async ValueTask DisposeAsync()
    {
        List<PluginRuntime> active;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            active = [.. _plugins.Where(p => p.Descriptor.State == PluginState.Active)];
        }
        StopDevWatchers();
        foreach (IPluginSurfaceSource source in options.SurfaceSources)
        {
            source.SurfacesChanged -= RaiseChanged;
        }
        await _shutdown.CancelAsync().ConfigureAwait(false);
        // 并发停用:退出耗时 = 最慢一个插件(带上限),而非全体之和。
        await Task.WhenAll(active.Select(DeactivateAsync)).ConfigureAwait(false);
        // 从未激活的惰性插件也要注销其占位命令。
        List<PluginRuntime> leftovers;
        lock (_gate)
        {
            leftovers = [.. _plugins.Where(p => p.CommandsApi is not null)];
        }
        foreach (PluginRuntime runtime in leftovers)
        {
            runtime.CommandsApi?.Dispose();
            runtime.CommandsApi = null;
        }
        if (_themeSource.IsValueCreated)
        {
            _themeSource.Value.Dispose();
        }
        lock (_gate)
        {
            foreach (PluginArtifactLease lease in _shadowLeases) lease.Dispose();
            _shadowLeases.Clear();
        }
        _shutdown.Dispose();
    }

    private async Task DeactivateAsync(PluginRuntime runtime)
    {
        // 先发停机信号,再请插件停用:与宿主退出路径(先取消总令牌、再逐个停用)同一顺序。
        CancelLifetime(runtime);
        try
        {
            if (runtime.Process is { } process)
            {
                await process.DeactivateAsync(options.DeactivationTimeout).ConfigureAwait(false);
            }
            else if (runtime.Instance is { } instance)
            {
                using var cts = new CancellationTokenSource(options.DeactivationTimeout);
                await instance.DeactivateAsync(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            }
            ApplyTransition(runtime.Descriptor, new Deactivated());
        }
        catch (Exception ex)
        {
            ApplyTransition(runtime.Descriptor, new Deactivated());
            Log($"Plugin '{runtime.Descriptor.Id}' deactivation did not finish cleanly: {ex.Message}");
        }
        finally
        {
            WriteDebugPidFile(runtime.Descriptor.Id, null); // 进程没了,pid 文件不该留下误导
            await CleanupRuntimeAsync(runtime).ConfigureAwait(false);
        }
    }

    /// <summary>回收隔离插件进程(IAsyncDisposable):ValueTask 只消费一次,异常不外溢。</summary>
    private static async Task DisposeProcessAsync(PluginProcessClient process)
    {
        try
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 清理失败不阻断。
        }
    }

    /// <summary>
    /// 异步路径上的清理:进程回收与同步清理并发进行,但方法返回时进程确实已被杀掉、
    /// 管道确实已断开——退出流程据此保证不留孤儿子进程。
    /// </summary>
    private async Task CleanupRuntimeAsync(PluginRuntime runtime)
    {
        if (runtime.Context?.Workers is PluginWorkers workers)
        {
            // 先发停机信号:正在启动中的 worker 握着集合的闸,不取消就要等满启动预算。
            // 崩溃与激活失败的路径不经 DeactivateAsync,这里是第一次触发。
            CancelLifetime(runtime);
            await workers.DisposeAsync().ConfigureAwait(false);
        }
        Task disposeProcess = Task.CompletedTask;
        if (runtime.Process is { } process)
        {
            runtime.Process = null;
            disposeProcess = DisposeProcessAsync(process); // 与下面的同步清理并行
        }
        CleanupRuntime(runtime);
        await disposeProcess.ConfigureAwait(false);
    }

    /// <summary>
    /// 拆除命令/事件等宿主侧引用并卸载 ALC / 回收进程(不等待 GC 真正回收)。
    /// 同步入口只供 Process.Exited 这类无法 await 的回调使用,进程回收退化为后台尽力而为;
    /// 能 await 的地方一律走 <see cref="CleanupRuntimeAsync" />。
    /// </summary>
    private void CleanupRuntime(PluginRuntime runtime)
    {
        if (string.Equals(runtime.Descriptor.Id, "velashell.ai", StringComparison.OrdinalIgnoreCase))
        {
            options.McpRuntimeTracker?.SetDisconnectHandler(null);
            options.McpRuntimeTracker?.Clear();
        }
        // worker 收尾自己吞异常,后台尽力而为;紧接着的 CancelLifetime 会打断进行中的启动。
        if (runtime.Context?.Workers is PluginWorkers workers)
        {
            _ = workers.DisposeAsync().AsTask();
        }
        if (runtime.Process is { } process)
        {
            runtime.Process = null;
            _ = DisposeProcessAsync(process); // 杀进程 + 断管道,后台尽力而为
        }
        // 崩溃与激活失败不经 DeactivateAsync,令牌在这里补触发(已触发过的再取消是空操作)。
        // Dispose 不能省:它把联动注册从宿主总令牌上摘下来,否则插件挂在令牌上的回调一直可达。
        CancelLifetime(runtime);
        runtime.Lifetime?.Dispose();
        runtime.Lifetime = null;
        try
        {
            runtime.Context?.Dispose();
        }
        catch
        {
            // 清理失败不阻断。
        }
        runtime.Context = null;
        runtime.Instance = null;
        // 命令能力随上下文释放(占位/真实注册全部注销);置空使重启/回挂重建新实例。
        runtime.CommandsApi = null;
        // 影子副本跟着 ALC 走:ALC 还没被 GC 收走时副本里的 dll 仍被映射着,删不掉,
        // 所以交给卸载观察 —— 收走了再删;一直收不走就留到退出 / 下次启动清扫。
        PluginArtifactLease? shadow = runtime.ShadowLease;
        runtime.ShadowLease = null;
        if (runtime.LoadContext is { } loadContext)
        {
            runtime.LoadContext = null;
            ReleaseSharedState(runtime.Descriptor.Id, loadContext);
            try
            {
                loadContext.Unload();
                ObserveUnload(runtime.Descriptor.Id, new WeakReference(loadContext), shadow);
                shadow = null;
            }
            catch
            {
                // 已卸载或不可卸载:忽略。
            }
        }
        if (shadow is not null && !_shutdown.IsCancellationRequested)
        {
            // 没有 ALC(隔离模式的开发期插件、或激活在建 ALC 之前就失败了):副本没人映射,立即删。
            ReleaseShadowLease(shadow);
        }
    }

    /// <summary>
    /// 卸载 ALC 之前,请 UI 层释放 Avalonia 里按插件类型缓存的状态(见 <see cref="IPluginSharedStateReleaser" />)。
    /// 不做的话,插件控件只要被渲染过,宿主属性的元数据缓存就以插件类型为键拽住整个 ALC,停用了也回收不掉。
    /// 退出路径上跳过:进程马上就没了。失败只记一行 —— 最坏不过是这一次回收不掉,与没有这一步时一样。
    /// </summary>
    private void ReleaseSharedState(string pluginId, PluginAssemblyLoadContext loadContext)
    {
        if (options.SharedStateReleaser is not { } releaser || _shutdown.IsCancellationRequested)
        {
            return;
        }
        try
        {
            List<Type> types = [];
            foreach (Assembly assembly in loadContext.Assemblies)
            {
                try
                {
                    types.AddRange(assembly.GetTypes());
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types.AddRange(ex.Types.OfType<Type>());
                }
            }
            releaser.Release(pluginId, types);
        }
        catch (Exception ex)
        {
            Log($"Releasing shared UI state of plugin '{pluginId}' failed: {ex.Message}");
        }
    }

    /// <summary>触发插件自己的停机令牌。插件挂在令牌上的回调抛异常也不能打断停用。</summary>
    private static void CancelLifetime(PluginRuntime runtime)
    {
        try
        {
            runtime.Lifetime?.Cancel();
        }
        catch (Exception ex) when (ex is AggregateException or ObjectDisposedException)
        {
            Log($"Shutdown callbacks of plugin '{runtime.Descriptor.Id}' threw: {ex.Message}");
        }
    }

    /// <summary>卸载观察的 GC 轮数与间隔:面板关闭是排到 UI 线程上的,头几轮 GC 可能还早于它。</summary>
    private const int UnloadCollectAttempts = 10;

    private static readonly TimeSpan UnloadCollectInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>卸载观察结果(插件 id,ALC 是否已被回收);在后台线程触发。供测试与诊断。</summary>
    internal event Action<string, bool>? UnloadObserved;

    /// <summary>
    /// 催 GC 把刚 <c>Unload()</c> 的 ALC 真正收走,并如实记下收没收掉。
    /// <para>
    /// <c>Unload()</c> 只是"允许回收":没有人触发 GC 的话,插件的程序集、JIT 代码与它攥着的对象
    /// 会一直留在堆上,表现就是"插件全关了,内存纹丝不动"。收走之后再做一次激进的压缩 GC,
    /// 把空出来的段还给操作系统 —— 否则托管堆变空了,任务管理器里的数字照样不降。
    /// </para>
    /// <para>
    /// 若干轮后仍然活着,说明宿主或共享框架里还有东西引用着插件的类型(静态事件、缓存、计时器、
    /// 没摘干净的界面元素),那份内存在进程结束前都回不来 —— 这一行日志就是排查的起点。
    /// </para>
    /// </summary>
    private void ObserveUnload(string pluginId, WeakReference loadContext, PluginArtifactLease? shadow)
    {
        if (_shutdown.IsCancellationRequested)
        {
            return; // 退出路径:进程马上就没了,逼 GC 只会拖慢退出;副本由 DisposeAsync / 下次启动清扫。
        }
        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 1; attempt <= UnloadCollectAttempts; attempt++)
                {
                    if (await DelayObservedAsync(UnloadCollectInterval).ConfigureAwait(false))
                    {
                        return;
                    }
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (!loadContext.IsAlive)
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                        if (shadow is not null)
                        {
                            ReleaseShadowLease(shadow);
                        }
                        Log($"Plugin '{pluginId}' unloaded; its assemblies were collected after {attempt} GC pass(es).");
                        UnloadObserved?.Invoke(pluginId, true);
                        return;
                    }
                }
                Log($"Plugin '{pluginId}' was deactivated but its load context is still alive after "
                    + $"{UnloadCollectAttempts} GC passes: something still references the plugin's types "
                    + "(static event, cache, timer or UI element), so its memory cannot be reclaimed until restart. "
                    + (shadow is not null
                        ? "It was loaded from a shadow copy, so its installation directory stays free for updates and uninstall."
                        : "Its files stay locked until restart."));
                UnloadObserved?.Invoke(pluginId, false);
            }
            catch (ObjectDisposedException)
            {
                // 观察途中宿主停机、总令牌已释放:不再观察。
            }
            catch (Exception ex)
            {
                Log($"Observing the unload of '{pluginId}' failed: {ex.Message}");
            }
        });
    }

    // ---- 开发内环:影子拷贝 / 重新加载 / 自动重载 --------------------------------

    /// <summary>
    /// 决定从哪个目录装载(见 <see cref="ShadowRootFor" />)。开发期插件在配置了
    /// <see cref="PluginManagerOptions.DevShadowRootDirectory" /> 时、用户安装的进程内插件在配置了
    /// <see cref="PluginManagerOptions.InstalledShadowRootDirectory" /> 时,先整份复制到
    /// <c>&lt;影子根&gt;/&lt;id&gt;/gen-GUID</c> 再从副本装载;其余就地装载。
    /// <para>
    /// 用"新一代目录"而不是"覆盖同一个目录":ALC 的卸载是异步的(要等 GC 真正回收才放句柄),
    /// 刚停用的那一代很可能还锁着,覆盖必然时灵时不灵。换个代号目录则永远成功;
    /// 旧代在它的 ALC 被 GC 收走后删除(见 <see cref="ObserveUnload" />),收不走的留到退出或下次启动清扫。
    /// </para>
    /// <para>拷贝失败绝不阻断激活:退回就地装载(等于影子拷贝引入前的行为)并记一行日志。</para>
    /// </summary>
    private string PrepareLoadDirectory(PluginRuntime runtime)
    {
        PluginDescriptor descriptor = runtime.Descriptor;
        // 上一次激活的副本若还挂在运行时上(激活失败、ALC 从未建起来),先放掉 —— 一次激活只配一份副本。
        ReleaseShadowLease(runtime);
        if (ShadowRootFor(descriptor) is not { } shadowRoot)
        {
            return descriptor.Directory;
        }
        try
        {
            string pluginShadow = Path.Combine(shadowRoot, SanitizeDirectoryName(descriptor.Id));
            var lease = PluginArtifactLease.Create(pluginShadow, "gen-", "", directory: true);
            try
            {
                CopyDirectory(descriptor.Directory, lease.Path);
                lock (_gate)
                {
                    if (_disposed) throw new IOException("The plugin manager is stopping.");
                    _shadowLeases.Add(lease);
                }
                runtime.ShadowLease = lease;
                return lease.Path;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log($"Could not shadow-copy plugin '{descriptor.Id}' ({ex.Message}); loading in place.");
            return descriptor.Directory;
        }
    }

    /// <summary>
    /// 该插件该从哪个影子根装载;<see langword="null" /> 表示就地装载。
    /// 开发期插件(任何宿主模式)防的是锁住工程 <c>bin</c>;已安装的进程内插件防的是锁住安装目录 ——
    /// 隔离插件的句柄在宿主进程之外,进程一杀就放,不需要副本。应用自带插件不随商店更新,也不需要。
    /// </summary>
    private string? ShadowRootFor(PluginDescriptor descriptor)
    {
        if (descriptor.IsDevelopment)
        {
            return options.DevShadowRootDirectory;
        }
        return descriptor.Manifest?.HostMode == PluginHostMode.InProcess && IsUserPluginDirectory(descriptor.Directory)
            ? options.InstalledShadowRootDirectory
            : null;
    }

    /// <summary>立即放掉运行时挂着的影子副本(删目录;删不掉时租约文件留给下次启动清扫)。</summary>
    private void ReleaseShadowLease(PluginRuntime runtime)
    {
        if (runtime.ShadowLease is not { } lease)
        {
            return;
        }
        runtime.ShadowLease = null;
        ReleaseShadowLease(lease);
    }

    private void ReleaseShadowLease(PluginArtifactLease lease)
    {
        lock (_gate)
        {
            // 已在退出路径上:DisposeAsync 会统一处理,这里不再碰集合。
            if (!_shadowLeases.Remove(lease))
            {
                return;
            }
        }
        lease.Dispose();
    }

    /// <summary>把插件目录整份复制到目标(递归)。<c>.disabled</c> 标记不带过去。</summary>
    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (Path.GetFileName(file) is ".disabled")
            {
                continue;
            }
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }

    private void PurgeOrphanShadows() =>
        PluginArtifactMaintenance.SweepShadows(options.DevShadowRootDirectory);

    /// <summary>插件 id 里可能出现的路径非法字符一律换成 <c>_</c>(id 规则本已很窄,这是兜底)。</summary>
    private static string SanitizeDirectoryName(string id)
    {
        Span<char> buffer = stackalloc char[id.Length];
        for (int i = 0; i < id.Length; i++)
        {
            buffer[i] = Array.IndexOf(Path.GetInvalidFileNameChars(), id[i]) >= 0 ? '_' : id[i];
        }
        return new(buffer);
    }

    private static DateTime? TryGetWriteTimeUtc(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 重新加载一个插件:停用 → 卸载 ALC / 回收进程 → **重读清单** → 按激活策略重新装载。
    /// 开发内环的主入口:改完代码 <c>dotnet build</c>,点一下就跑上新代码,不必重启宿主。
    /// <para>
    /// 之所以整条描述重来而不是只换程序集:两次构建之间清单也可能变了(版本、命令、协议页签),
    /// 只换程序集会让管理页与连接页显示的还是上一版的声明。
    /// </para>
    /// <para>
    /// 禁用中的插件不在此列(先启用再说);清单已被删掉的插件重载后标记 Invalid 而非消失,
    /// 否则"我删错了文件"会表现成"插件凭空不见了"。
    /// </para>
    /// </summary>
    /// <param name="pluginId">插件 id。</param>
    /// <returns>重载后是否处于 <see cref="PluginState.Active" /> 或已挂上惰性触发器。</returns>
    public async Task<bool> ReloadAsync(string pluginId)
    {
        PluginRuntime? old;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
            old = _plugins.FirstOrDefault(p => p.Descriptor.Id == pluginId);
        }
        if (old is null || old.Descriptor.State == PluginState.Disabled)
        {
            return false;
        }
        string directory = old.Descriptor.Directory;
        bool isDevelopment = old.Descriptor.IsDevelopment;

        await old.ActivationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (old.Descriptor.State == PluginState.Active)
            {
                await DeactivateAsync(old).ConfigureAwait(false);
            }
            old.CommandsApi?.Dispose();
            old.CommandsApi = null;
            options.ProtocolRegistry?.RemovePlugin(pluginId);
            await CleanupRuntimeAsync(old).ConfigureAwait(false);
        }
        finally
        {
            old.ActivationGate.Release();
        }

        // 重新发现:id 去重要排除自己那条,否则重读出来的清单会被判成"与自己重复"。
        HashSet<string> seenIds;
        lock (_gate)
        {
            seenIds = [.. _plugins.Where(p => !ReferenceEquals(p, old)).Select(p => p.Descriptor.Id)];
        }
        string manifestPath = Path.Combine(directory, PluginManifestReader.FileName);
        bool needsVerification = false;
        PluginDescriptor descriptor = File.Exists(manifestPath)
            ? Describe(directory, manifestPath, seenIds, isDevelopment, out needsVerification)
            : ApplyTransition(new() { Directory = directory },
                new Invalid($"{PluginManifestReader.FileName} is no longer present in '{directory}'."));
        descriptor.IsDevelopment = isDevelopment;
        // 全新的运行时 = 全新的校验记忆:重载正是"目录内容可能变了"的那个场景,
        // 沿用旧的记忆化结果等于把改动过的插件放行。
        var fresh = new PluginRuntime { Descriptor = descriptor, NeedsVerification = needsVerification };
        lock (_gate)
        {
            int index = _plugins.IndexOf(old);
            if (index >= 0)
            {
                _plugins[index] = fresh;
            }
            else
            {
                _plugins.Add(fresh);
            }
        }
        DeclareProtocols(fresh);
        bool ok = false;
        if (descriptor.State == PluginState.Discovered)
        {
            if (descriptor.Manifest!.ActivatesOnStartup)
            {
                ok = await EnsureActivatedAsync(fresh).ConfigureAwait(false);
            }
            else
            {
                RegisterActivationTriggers(fresh);
                ok = true;
            }
        }
        Log($"Reloaded plugin '{pluginId}': {descriptor.State}{(descriptor.Error is { } e ? $" ({e})" : "")}.");
        RaiseChanged();
        return ok;
    }

    /// <summary>
    /// 开发期自动重载(<c>--dev-watch</c>):监视开发根,构建产物落定后重载受影响的插件。
    /// 只在显式开启时才挂 —— 文件监视器在网络盘/共享盘上会抖,不该是所有人默认承担的成本。
    /// </summary>
    private void StartDevWatchers()
    {
        if (!options.DevAutoReload)
        {
            return;
        }
        _devWatcher = new(() => _ = ReloadChangedDevPluginsAsync(), Log);
        _devWatcher.Start(options.DevPluginRoots);
    }

    /// <summary>重载那些入口程序集写入时间与装载时不同的开发期插件。</summary>
    private async Task ReloadChangedDevPluginsAsync()
    {
        List<PluginDescriptor> candidates;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            candidates = [.. _plugins.Select(p => p.Descriptor)
                                     .Where(d => d.IsDevelopment && d.Manifest is not null
                                                 && d.State is not PluginState.Disabled)];
        }
        foreach (PluginDescriptor descriptor in candidates)
        {
            string entry = Path.Combine(descriptor.Directory, descriptor.Manifest!.Entry);
            DateTime? stamp = TryGetWriteTimeUtc(entry);
            // 装载失败过的插件没有时间戳:那种情况下只要文件还在就重试一次,
            // 否则"编译错误 → 修好 → 自动重载"这条链在第二步就断了。
            if (stamp is null || (descriptor.EntryTimestampUtc is { } previous && stamp == previous))
            {
                continue;
            }
            Log($"Development plugin '{descriptor.Id}' was rebuilt; reloading.");
            try
            {
                await ReloadAsync(descriptor.Id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 自动重载是后台的尽力而为:构建到一半被抓到、文件正被写等等都可能失败,
                // 下一次变更还会再来一遍。这里不吞的话就是一条没人观察的后台异常。
                Log($"Auto-reload of '{descriptor.Id}' failed: {ex.Message}");
            }
        }
    }

    private void StopDevWatchers()
    {
        _devWatcher?.Dispose();
        _devWatcher = null;
    }

    /// <summary>
    /// 等待调试器的隔离插件把 pid 落一个文件,免得开发者去日志里翻。
    /// <paramref name="processId" /> 为 null 表示插件已停,删掉文件。
    /// </summary>
    private void WriteDebugPidFile(string pluginId, int? processId)
    {
        if (options.DiagnosticsDirectory is not { } directory)
        {
            return;
        }
        string path = Path.Combine(directory, $"plugin-host-{SanitizeDirectoryName(pluginId)}.pid");
        try
        {
            if (processId is { } pid)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(path, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not write the debug pid file for '{pluginId}': {ex.Message}");
        }
    }

    private static void Log(string message)
    {
        if (AppLogger.IsEnabled(LogLevel.Information))
        {
            AppLogger.LogInformation("{Message}", message);
        }
    }

    // ---- 能力缺席时的退化实现(headless / 单测宿主) ----

    private sealed class EmptySessionsApi : ISessionsApi
    {
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SessionInfo>>([]);

        public Task<SessionInfo?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<SessionInfo?>(null);

        public Task<IReadOnlyList<SavedSessionInfo>> ListSavedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SavedSessionInfo>>([]);

        // 没有连接服务的宿主既问不了用户、也连不了机器。报"拒绝"而不是"能力不可用":
        // 契约里拒绝是插件必须处理的一种正常结局,而 InvalidOperationException 不是。
        public Task<SessionInfo> OpenAsync(string savedSessionId, SessionOpenOptions options,
            CancellationToken cancellationToken = default)
            => Task.FromException<SessionInfo>(
                new PluginPermissionDeniedException("This host cannot open sessions."));

        public Task CloseAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromException(new PluginPermissionDeniedException(
                $"Session '{sessionId}' was not opened by this plugin."));
    }

    private sealed class UnavailableRemoteFs : IRemoteFsApi
    {
        private static InvalidOperationException Unavailable() => new("Remote file capability is unavailable in this host.");

        public Task<IReadOnlyList<RemoteFileEntry>> ListDirectoryAsync(string sessionId, string path, CancellationToken cancellationToken = default) => Task.FromException<IReadOnlyList<RemoteFileEntry>>(Unavailable());
        public Task<RemoteFileEntry?> StatAsync(string sessionId, string path, CancellationToken cancellationToken = default) => Task.FromException<RemoteFileEntry?>(Unavailable());
        public Task<bool> ExistsAsync(string sessionId, string path, CancellationToken cancellationToken = default) => Task.FromException<bool>(Unavailable());
        public Task<string> GetWorkingDirectoryAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromException<string>(Unavailable());
        public Task DownloadFileAsync(string sessionId, string remotePath, string localPath, IProgress<RemoteTransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task UploadFileAsync(string sessionId, string localPath, string remotePath, IProgress<RemoteTransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task<Stream> OpenReadAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default) => Task.FromException<Stream>(Unavailable());
        public Task<byte[]> ReadAllBytesAsync(string sessionId, string remotePath, int maxBytes = 16 * 1024 * 1024, CancellationToken cancellationToken = default) => Task.FromException<byte[]>(Unavailable());
        public Task WriteAllBytesAsync(string sessionId, string remotePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task DeleteAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task CreateDirectoryAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task EnsureDirectoryAsync(string sessionId, string remotePath, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
        public Task RenameAsync(string sessionId, string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromException(Unavailable());
    }

    private sealed class UnavailableRemoteExec : IRemoteExecApi
    {
        public Task<SudoExecResult> StreamSudoAsync(string sessionId, string command, SudoExecOptions? options,
            IProgress<SudoExecEvent> progress, CancellationToken cancellationToken = default)
            => Task.FromException<SudoExecResult>(new NotSupportedException("Sudo execution is unavailable in this host."));
        public Task<ExecResult> RunAsync(string sessionId, string command, ExecOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromException<ExecResult>(new InvalidOperationException("Remote exec capability is unavailable in this host."));
    }

    private sealed class UnavailableRemoteTunnel : IRemoteTunnelApi
    {
        private static InvalidOperationException Unavailable() => new("Remote tunnel capability is unavailable in this host.");

        public int ActiveTunnels => 0;

        public Task<Stream> OpenUnixSocketAsync(string sessionId, string socketPath, TunnelOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromException<Stream>(Unavailable());

        public Task<Stream> OpenTcpAsync(string sessionId, string host, int port, TunnelOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromException<Stream>(Unavailable());
    }

    /// <summary>没有界面层的宿主(headless 测试)上的终端视图能力:明确报不可用。</summary>
    private sealed class UnavailableTerminalView : PluginSdk.TerminalView.ITerminalViewApi
    {
        public bool IsAvailable => false;

        public PluginSdk.TerminalView.IPluginTerminalView Create(
            PluginSdk.TerminalView.TerminalViewOptions? options = null) =>
            throw new InvalidOperationException("Terminal view capability is unavailable in this host.");
    }

    /// <summary>无数据库的宿主上的时序能力:明确报不可用,绝不静默丢数据。</summary>
    private sealed class UnavailableTimeSeries : PluginSdk.TimeSeries.ITimeSeriesApi
    {
        private static InvalidOperationException Unavailable() => new("Time series capability is unavailable in this host.");

        public Task<PluginSdk.TimeSeries.ITimeSeries> OpenAsync(PluginSdk.TimeSeries.TimeSeriesDefinition definition, CancellationToken cancellationToken = default)
            => Task.FromException<PluginSdk.TimeSeries.ITimeSeries>(Unavailable());

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<bool> DropAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
