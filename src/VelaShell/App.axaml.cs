using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.DependencyInjection;
using VelaShell.Core.Data;
using VelaShell.Core.Layouts;
using VelaShell.Core.Localization;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Recording;
using VelaShell.Core.Services;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.Core.Sync;
using VelaShell.Infrastructure.DependencyInjection;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Infrastructure.Startup;
using VelaShell.Localization;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Ui;
using VelaShell.Presentation.DependencyInjection;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Terminal;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell;

/// <summary>
/// 应用入口:构建 DI 容器、接线本地化/主题/强调色的热更新,并在框架初始化完成后
/// 创建主窗口、恢复启动窗口状态、挂载托盘与云同步,退出时释放服务。
/// </summary>
public class App : Application
{
    private static readonly ILogger SecretsLog = AppLog.For("Secrets");
    private static readonly ILogger SyncLog = AppLog.For("Sync");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    /// <summary>
    /// 拆除 DI 容器的时限。要装得下最慢那个插件的停用
    /// (<c>PluginManagerOptions.DeactivationTimeout</c>,2 秒)外加其余服务的收尾 ——
    /// 装不下的话,IM 桥接那条长连接的 Close 握手每次退出都会被打断,于是从 WebSocket
    /// 到 TLS 到套接字连锁抛一串「连接被中止」,平台侧看到的也不是"它下线了"。
    /// </summary>
    private static readonly TimeSpan ServiceDisposeBudget = TimeSpan.FromSeconds(3);

    /// <summary>数据库刷盘关库的时限(独立于容器,见 <see cref="DisposeServicesOnExit" />)。</summary>
    private static readonly TimeSpan DatabaseDisposeBudget = TimeSpan.FromSeconds(5);

    private ServiceProvider? _serviceProvider;
    private AppSettings? _startupSettings;
    private readonly SyncDebounceLifecycle _syncDebounce = new();

    /// <summary>自动同步的防抖:连续保存只推最后一次。生产恒为 5 秒;测试经 init 缩短,不必真等 5 秒。</summary>
    internal TimeSpan AutoSyncDebounce { get; init; } = TimeSpan.FromSeconds(5);
    private IThemeService? _themeService;
    private TrayIconService? _trayIconService;
    private Services.MasterPassword.MasterPasswordAutoLock? _autoLock;
    private SingleInstanceLaunchChannel? _launchChannel;

    /// <summary>当前应用的 DI 服务容器;在 <see cref="Initialize" /> 完成前为 <c>null</c>。</summary>
    public IServiceProvider? Services => _serviceProvider;

    /// <summary>托盘图标当前是否挂载(主窗口据此决定“关闭时最小化到托盘”是否可用)。</summary>
    public bool TrayIconActive => _trayIconService?.IsActive == true;

    /// <summary>提示主窗口已隐藏到托盘。</summary>
    public void NotifyTrayHidden() => _trayIconService?.NotifyHidden();

    /// <summary>加载 XAML、构建 DI 容器,并接线主题/本地化等应用级服务。</summary>
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // 设计期(Avalonia 预览器 / VS 设计器)到此为止,绝不往下建 DI 容器。
        // 预览器是通过 Program.BuildAvaloniaApp() 实例化本类并调用 Initialize() 的,
        // 但它**不走 Program.Main**,因此从不获取单实例互斥锁。若继续往下走,它就会以
        // 真实用户数据根打开 SonnetDB 并独占 WAL —— 此后正常启动应用时,互斥锁是空的、
        // 守卫放行,却在 Tsdb.Open 撞上「SDBWAL 被另一进程占用」的 IOException 崩溃。
        // 编辑 .axaml 时预览器常驻后台,这条路径极易踩到。
        // 预览渲染只需要上面那行加载出来的资源与样式,不需要任何运行期服务。
        if (Design.IsDesignMode)
        {
            return;
        }
        _serviceProvider = new ServiceCollection()
            .AddVelaShellPresentation()
            .AddVelaShellControls()
            .AddVelaShellInfrastructure()
            // 插件界面能力(完整 Avalonia):停靠文档进主窗口 Layout,独立窗口挂主窗口为 owner。
            // 主窗口视图模型在插件激活(主窗口显示后)前已创建,这里惰性解析即可。
            .AddSingleton<Func<string, IPluginLogger, IUiApi>>(sp =>
                (pluginId, log) => new Services.Plugins.PluginUiApi(pluginId, log,
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetService<IBackgroundActivityService>(),
                    sp.GetService<Infrastructure.Plugins.PluginNotificationService>(),
                    sp.GetService<Infrastructure.Plugins.PluginStatusService>()))
            // 进程内插件卸载前清掉 Avalonia 里按插件类型缓存的状态,否则插件的 ALC 停用后也回收不掉。
            .AddSingleton<Infrastructure.Plugins.IPluginSharedStateReleaser, Services.Plugins.AvaloniaPluginStateReleaser>()
            // 隔离插件的主题令牌快照:Vela* 资源按当前明暗变体解析后经 RPC 下发,
            // 插件的 {DynamicResource VelaXxx} 跨进程同样生效(进程内天然可用)。
            .AddSingleton<Func<Task<IReadOnlyList<PluginSdk.Rpc.ThemeTokenDto>>>>(_ =>
                VelaShell.Services.Plugins.PluginThemeTokens.CollectAsync)
            // "跟随系统"落到明还是暗,只有 Avalonia 知道(Core 与 Infrastructure 都不引用它)。
            // 插件的主题身份靠这一支把 "system" 解析掉。
            // 读的是缓存字段而不是 ActualThemeVariant 本身:调用方(插件上下文的构造、
            // 主题快照的刷新)在后台线程上,而 Avalonia 的属性读取是有线程归属的。
            .AddSingleton<SystemDarkModeProbe>(_ => () => _systemPrefersDark)
            // 插件剪贴板能力:经主窗口系统剪贴板(隔离插件经 RPC 路由到同一实现)。
            .AddSingleton<PluginSdk.Clipboard.IClipboardApi>(new Services.Plugins.HostClipboard())
            // 隔离插件的停靠请求默认回退为独立卡片窗口(跨进程 dock 嵌入与 dock reparenting
            // 有根本张力,已弃用;真·dock 标签页请用 inProcess 模式),故不注册 IPluginEmbedHost。
            // 终端回写授权闸(始终允许持久化到 SonnetDB app_config)+ 授权对话框。
            .AddSingleton<Infrastructure.Plugins.IPluginPermissionPrompt>(new Services.Plugins.DialogPermissionPrompt())
            .AddSingleton(sp => new Infrastructure.Plugins.PluginPermissionGate(
                sp.GetService<IAppDataStore>(),
                sp.GetService<Infrastructure.Plugins.IPluginPermissionPrompt>()))
            // 插件「按已保存配置开一条会话」能力:授权闸 → 宿主既有连接流程 → 一个真实的标签页。
            // 没有它,插件只能操作用户此刻已经连着的机器 —— 值班的人昨晚关了那个标签页,
            // IM 桥接就只能回一句"你先去连一台"。
            .AddSingleton<Infrastructure.Plugins.IPluginSessionOpener>(sp =>
                new Services.Plugins.HostSessionOpener(
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetRequiredService<ISshConnectionService>(),
                    sp.GetRequiredService<Infrastructure.Plugins.PluginPermissionGate>()))
            // 插件登记的终端命令块动作(侧栏右键菜单),全进程一份;主窗口视图模型按它列菜单、把点过的块交回去。
            .AddSingleton<Services.Plugins.CommandBlockActionRegistry>()
            // 插件终端能力:读取/搜索终端缓冲 + 授权回写(经主窗口视图模型解析会话仿真器)+ 命令块动作登记。
            .AddSingleton<Func<string, IPluginLogger, PluginSdk.Terminal.ITerminalApi>>(sp =>
                (pluginId, log) => new Services.Plugins.HostTerminal(pluginId, log,
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetRequiredService<Infrastructure.Plugins.PluginPermissionGate>(),
                    sp.GetRequiredService<Services.Plugins.CommandBlockActionRegistry>()))
            // 插件终端视图能力:出借宿主的终端仿真器(VT 解析 + 屏幕缓冲 + 输入编码),
            // 外观跟随宿主当前的终端设置。仅进程内插件可用 —— 交出去的是活的原生控件。
            .AddSingleton<PluginSdk.TerminalView.ITerminalViewApi>(sp =>
                new Services.Plugins.PluginTerminalViewApi(
                    () => sp.GetService<MainWindowViewModel>()))
            // 进程内插件运行时(docs/plugins/dev-guide.md)。注册零开销:
            // 发现与激活在主窗口显示后的后台线程进行,不占启动路径。
            .AddVelaShellPlugins(typeof(App).Assembly
                                            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                                 ?? "0.0.0")
            // 插件商店的只读客户端:插件管理页据此检查更新。不登录、不上传、不带任何身份信息,
            // 请求里唯一与本机有关的东西是"装了哪几个插件的 id" —— 那是问它们有没有新版绕不开的输入。
            .AddSingleton<Infrastructure.Plugins.Market.IPluginMarketClient>(
                _ => new Infrastructure.Plugins.Market.HttpPluginMarketClient())
            .AddSingleton<IThemeService>(_ => new ThemeService("system"))
            .AddSingleton<ISettingsPreviewService, SettingsPreviewService>()
            .AddSingleton<IHostKeyPrompt, HostKeyPromptDialogService>()
            // agent 转发「逐次确认」的弹窗:连接配置里勾了才会被调到,没勾的会话永远碰不到它。
            .AddSingleton<IAgentSignPrompt, AgentSignPromptDialogService>()
            // keyboard-interactive(2FA / OTP):服务端要动态码时弹框问。
            .AddSingleton<IKeyboardInteractivePrompt, KeyboardInteractivePromptDialogService>()
            .AddSingleton(sp => new SudoPromptDialogService(
                sp.GetService<ISettingsService>(),
                sp.GetService<IMasterPasswordService>()))
            .AddSingleton<ISudoPrompt>(sp => sp.GetRequiredService<SudoPromptDialogService>())
            // 主密码的交互式解锁(启动时、主动连接、手动重连、插件读机密…):交给主窗口的锁屏,等它解开;
            // 锁屏用不上时(没有主窗口、有模态框开着)才弹解锁框。「忘了主密码」之后的那句说明投成主窗口的浮层提示。
            .AddSingleton<IMasterPasswordPrompt>(sp => new Services.MasterPassword.MasterPasswordPromptDialogService(
                () => sp.GetService<IMasterPasswordService>(),
                notice => sp.GetService<MainWindowViewModel>()?.Toasts.Info(notice),
                () => sp.GetService<MainWindowViewModel>()))
            .AddSingleton(_ => new TailscaleSshCheckDialogService(() =>
                (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow))
            .AddSingleton<Func<TailscaleSshCheckNotification, Task>>(sp =>
                sp.GetRequiredService<TailscaleSshCheckDialogService>().HandleAsync)
            // 内置 X 服务端的顶层窗口画成原生窗口(设置 → X Server 的「内置」引擎)。每个服务端实例一个宿主:
            // 开了「每个 SSH 会话一个显示」时,每个会话的服务端各取一个(BuiltInLocalXServer 每次要宿主时从容器里取新的)。
            .AddTransient<Infrastructure.XServer.IEmbeddedXServerHost, Services.XServer.AvaloniaXServerHost>()
            .AddSingleton<ILocalizationService, LocalizationService>()
            .AddSingleton<IKeyboardShortcutService, KeyboardShortcutService>()
            // 生效中的键位表(设置 → 快捷键可改键、解绑):主窗口的 KeyBindings、终端内搜索与命令面板的键位提示都取它。
            .AddSingleton(sp => new ShortcutKeymapService(sp.GetService<ISettingsService>()))
            // 应用内自动更新:更新源 = 本仓库 GitHub Releases 的 latest.json 清单(无需自己架服务器),
            // 便携式原地换版,不限定安装位置。通道跟随设置页的 stable/preview 开关;
            // beta 阶段(尚无正式版)stable 通道自动放宽到最新预发布。
            .AddSingleton(_ => new Services.Update.GitHubReleaseSource(VelaShell.Services.Update.ReleasePage.RepositoryUrl))
            .AddSingleton<Services.Update.IReleaseNotesSource>(sp =>
                sp.GetRequiredService<Services.Update.GitHubReleaseSource>())
            .AddSingleton<IUpdateService>(sp => new UpdateService(
                sp.GetRequiredService<Services.Update.GitHubReleaseSource>(),
                channelProvider: async () =>
                    (await sp.GetRequiredService<ISettingsService>().GetSnapshotAsync()).General.UpdateChannel
            ))
            // 自动下载更新:启动检查在主窗口的消息中心里跑,下载交给设置页那条链路(同一个忙状态,
            // 关于页开着时看得到进度、不会并发再起一份)。委托里才去取设置视图模型 —— 不为一个默认关着的
            // 开关在启动时就把整个设置页的视图模型造出来。
            .AddSingleton<BackgroundUpdateDownload>(sp =>
                () => sp.GetRequiredService<SettingsViewModel>().DownloadUpdateInBackgroundAsync())
            .AddSingleton(sp => new WindowLayoutStore(sp.GetService<IAppDataStore>()))
            .AddSingleton(sp => new UploadPickerStateStore(sp.GetService<IAppDataStore>()))
            .AddSingleton<QuickCommandsViewModel>()
            .AddSingleton<SettingsViewModel>()
            .AddSingleton(sp =>
            {
                var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(sp);
                vm.ConnectRuntimeMonitors(
                    sp.GetService<IMcpServerRuntimeTracker>(),
                    sp.GetService<IRemoteExecActivityService>(),
                    sp.GetService<SudoPromptDialogService>());
                return vm;
            })
            .BuildServiceProvider();
        // 容器建完 ≠ 服务建完:这里注册的全是惰性单例,数据库要到第一次解析才真打开。
        // 所以这个点量的是 Avalonia 平台初始化 + XAML 加载 + 容器构造,不含 IO。
        StartupTrace.Mark("DI");
        // 本机加密密钥在后台先解析好:macOS / Linux 上要问系统密钥链(D-Bus 往返,keyring 锁着时还要等用户解锁),
        // 不能让第一个读写机密的调用方(会话树加载、插件信任库)替它在 UI 线程上干等。
        // 解析失败(数据目录写不进去)不在这里报:第一次真用到机密时会照样抛出来。
        if (_serviceProvider.GetService<IMasterKeyStatusSource>() is { } masterKey)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _ = masterKey.GetKeyStatus();
                }
                catch (Exception ex)
                {
                    SecretsLog.LogWarning("Master key warm-up failed: {Error}", ex.Message);
                }
            });
        }
        _themeService = _serviceProvider.GetRequiredService<IThemeService>();

        // 进程级默认代理:覆盖应用内全部 HttpClient(更新检查、Gist 同步、Webhook、
        // 头像、插件)的出站请求;每次请求动态取当前代理设置,保存即生效。
        // SSH / FTP 的代理走各自适配层,同样消费这一个 IProxyResolver。
        Infrastructure.Net.VelaWebProxy.Install(
            _serviceProvider.GetRequiredService<Core.Net.IProxyResolver>());

        // 本地化字符串的实时重绑定({loc:Localize})跟随 DI 服务(#4)。
        ILocalizationService localization =
            _serviceProvider.GetRequiredService<ILocalizationService>();
        LocalizedStrings.Instance.Attach(localization);

        // UI 线程的线程级文化在 Dispatcher 顶层回调里补设:异步命令(设置保存)里
        // 设置的文化随 ExecutionContext 回卷丢失,而 UI 线程启动时已显式设置过文化,
        // DefaultThreadCurrentUICulture 对它无效。这里保证 C# 侧 Strings.Get 与
        // 日期/数字格式化在换语言后于 UI 线程取到新文化(绑定取词本身不依赖它,
        // LocalizationService 自持文化)。
        localization.LanguageChanged += lang =>
            Dispatcher.UIThread.Post(() =>
            {
                var culture = new System.Globalization.CultureInfo(lang);
                System.Globalization.CultureInfo.CurrentUICulture = culture;
                System.Globalization.CultureInfo.CurrentCulture = culture;
                // 托盘菜单是建托盘图标时拼好的原生菜单,不重建就停在旧语言
                _trayIconService?.RefreshLocalizedText();
            });
        _themeService.ThemeChanged += OnThemeChanged;
        _themeService.AccentChanged += ApplyAccent;
        // 「跟随系统」下系统明暗翻转时,基底变体由 Avalonia 自己换,但令牌得我们重贴 ——
        // 不贴的话界面会停在上一套配色上,只有 Fluent 控件跟着变,看上去像半边换了主题。
        ActualThemeVariantChanged += (_, _) =>
        {
            _systemPrefersDark = ActualThemeVariant != ThemeVariant.Light;
            if (UiThemeCatalog.Find(_themeService?.CurrentTheme) is null)
            {
                ApplyThemeTokens();
                // 主题 id 没变(还是 "system"),所以 ThemeChanged 不会响 —— 但整套颜色换了。
                // 不吆喝这一声,隔离插件的令牌快照就停在上一套配色上,而插件里一次性取色的
                // 地方(转换器、语法高亮定义)在进程内也一样停着。
                _themeService?.NotifySystemVariantChanged();
            }
        };
        ApplyThemeVariant(_themeService.CurrentTheme);
        ApplyAccent(_themeService.AccentColor);
        _systemPrefersDark = ActualThemeVariant != ThemeVariant.Light;
    }

    /// <summary>
    /// 系统当前是否偏好暗色。在 UI 线程上随 <c>ActualThemeVariantChanged</c> 更新,
    /// 供后台线程(插件的主题解析)无锁读取 —— 直接去读 <c>ActualThemeVariant</c> 会踩线程归属。
    /// </summary>
    private volatile bool _systemPrefersDark = true;

    /// <summary>框架初始化完成后应用已持久化的偏好并创建主窗口。</summary>
    public override void OnFrameworkInitializationCompleted()
    {
        ApplyPersistedPreferences();
        // 这一步是启动路径上第一次真正碰数据库(打开 SonnetDB + 读 settings 文档),
        // 冷启动里最贵的一段多半在这两点之间。
        StartupTrace.Mark("Settings");
        QuickCommandLoadResult? quickCommandLoad = null;
        if (_serviceProvider?.GetService<IQuickCommandRepository>() is { } quickCommandRepository)
        {
            // 快捷命令迁移必须先于 UI 加载和启动自动同步,避免旧本地/远端结构竞态。
            quickCommandLoad = quickCommandRepository.LoadAsync().GetAwaiter().GetResult();
        }
        StartupTrace.Mark("QuickCommands");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainWindowViewModel viewModel =
                _serviceProvider?.GetRequiredService<MainWindowViewModel>()
                ?? new MainWindowViewModel();
            StartupTrace.Mark("MainWindowViewModel");
            if (_startupSettings is { } startupSettings)
            {
                // 先回填会影响布局的侧栏/标签状态，再构造首帧；否则 InitializeAsync 在窗口
                // 已显示后才把折叠和多行设置套上，会触发一次可见的布局跳变。
                viewModel.PrepareForStartup(startupSettings);
            }
            // 数据目录里有主密码的头:第一帧就盖上锁屏,等问清了锁没锁再决定收不收(问状态要解析密钥,不在这里等)。
            // 只看文件在不在,不读内容 —— 头孤立、读不出来这些情形由之后的状态说清楚。
            if (_serviceProvider?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } lockPaths
                && File.Exists(lockPaths.SecretKeyFile + Infrastructure.Persistence.MasterKeyResolver.HeaderSuffix))
            {
                viewModel.BeginProvisionalLockScreen();
            }
            var mainWindow = new MainWindow { DataContext = viewModel };
            if (_startupSettings is { } startupAppearanceSettings)
            {
                // MainWindow 会在 Opened 后继续异步加载设置。把已经读好的启动外观先套上，
                // 让第一帧就使用最终透明度、背景图、字体和侧栏位置，避免首帧后的整窗重排闪烁。
                mainWindow.ApplyStartupAppearance(startupAppearanceSettings);
            }
            StartupTrace.Mark("MainWindowView");
            desktop.MainWindow = mainWindow;
            // 主窗口真正关闭(不是缩到托盘):内置 X Server 一起停掉。X 窗口原先让进程退不出去 ——
            // 停服、.Xauthority 收尾都要等到应用退出才做,而客户端不理 WM_DELETE_WINDOW 时应用永远退不了。
            mainWindow.Closed += (_, _) => FireAndForget.Run(viewModel.XServer.StopAsync);

            // 启动时窗口状态(设置 → 外观):记住上次 / 最大化 / 默认大小。
            ApplyStartupWindowState(mainWindow, _startupSettings);

            // 开机自启动与设置保持同步(用户可能在外部改过注册表)。
            StartupRegistration.Apply(_startupSettings?.General.LaunchAtStartup == true);

            // ssh:// / sftp:// 协议关联同理:设置是唯一事实,启动时把系统状态拉回来对齐。
            _ = UrlProtocolRegistration.ApplyAsync(_startupSettings?.Security.RegisterUrlProtocols == true);

            // Xshell 兼容登录:命令行里那条请求已在 Program 里入队,这里接上处理器一并放行;
            // 之后由别的进程转发来的请求也走同一个入口。管道监听要等主窗口在手 ——
            // 提前收下请求却无处可放,只会把它丢掉。
            WireExternalLaunch(mainWindow, viewModel);

            // 设置 → X Server「在启动时自动打开」:拉起 VcXsrv 要等它开始监听(首次可能好几秒),
            // 放到后台,不占启动路径;失败由按钮视图模型发一条带「去设置」的错误提示。
            if (_startupSettings?.XServer.StartOnLaunch == true && viewModel.XServer.IsSupported)
            {
                FireAndForget.Run(viewModel.XServer.StartAsync);
            }

            // 过期会话/传输日志清理(设置 → 常规/文件传输 → 日志保留天数),后台执行。
            // 真的放到后台:目录枚举+删除是磁盘 IO,日志多时同步跑会拖慢首帧。
            int logRetentionDays = _startupSettings?.General.LogRetentionDays ?? 7;
            string? transferLogDirectory = _startupSettings?.Transfer.LogDirectory;
            int transferLogRetentionDays = _startupSettings?.Transfer.TransferLogRetentionDays ?? 7;
            _ = Task.Run(() =>
            {
                SessionLogService.CleanupExpired(logRetentionDays);
                TransferLogService.CleanupExpired(transferLogDirectory, transferLogRetentionDays);
                if (_serviceProvider?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } storagePaths)
                    Infrastructure.Plugins.PluginPackageDownloads.Sweep(storagePaths.PluginUpdateDirectory);
                StagedRelaySource.SweepStale();
                Infrastructure.XServer.SftpXServerDragDownloader.CleanupStaleDownloads();
                // 已移除的「拖到系统文件管理器」功能在 1.9.6 留下的临时目录。
                LegacyRemoteDragCache.Sweep();
                // 内置编辑器崩溃留下的临时副本(关窗才删,进程没了就没人删):7 天没碰过的清掉。
                BuiltInEditTempFiles.SweepStale(BuiltInEditTempFiles.TempBase, DateTime.UtcNow);
                // 外部编辑的副本按状态标记分:干净的同样 7 天后清;有未传改动的(含没有标记的旧副本)是草稿,
                // 永不自动删,由消息中心列出来(见 RemoteEditDrafts 与 MainWindowViewModel.PublishRemoteEditDraftsAsync)。
                RemoteEditDrafts.SweepStaleClean(RemoteEditSessionManager.TempRoot, DateTime.UtcNow,
                    [.. RemoteEditSessionManager.ActiveSessions.Select(static s => Path.GetDirectoryName(s.LocalPath)!)]);
            });

            // 过期会话录制清理(随终端会话日志的保留天数)。
            if (_serviceProvider?.GetService<ISessionRecordingStore>() is { } recordingStore)
            {
                int retentionDays = _startupSettings?.General.LogRetentionDays ?? 7;
                _ = Task.Run(() => recordingStore.CleanupExpiredAsync(retentionDays));
            }

            // 审计日志与连接历史的保留(设置 → 安全审计 → 保留天数):两张只增不减的时序表,删掉更早的记录。
            if (_serviceProvider is { } retentionServices)
            {
                int auditRetentionDays = _startupSettings?.Security.AuditLogRetentionDays
                                         ?? SecurityOptions.DefaultAuditLogRetentionDays;
                FireAndForget.Run(() => AuditRetention.PruneAsync(
                    retentionServices.GetService<IAuditLogService>(),
                    retentionServices.GetService<IRecentConnectionService>(),
                    auditRetentionDays));
            }

            // 托盘图标(关闭时最小化到托盘);设置保存后热更新挂载状态。
            _trayIconService = new(this);
            _trayIconService.ShowRequested += () =>
            {
                mainWindow.Show();
                if (mainWindow.WindowState == WindowState.Minimized)
                {
                    mainWindow.WindowState = WindowState.Normal;
                }
                mainWindow.Activate();
            };
            _trayIconService.ExitRequested += mainWindow.ForceClose;
            _trayIconService.SetEnabled(_startupSettings?.General.MinimizeToTray == true);
            if (_serviceProvider?.GetService<ISettingsService>() is { } settingsService)
            {
                settingsService.SettingsSaved += settings =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        StartupRegistration.Apply(settings.General.LaunchAtStartup);
                        _ = UrlProtocolRegistration.ApplyAsync(settings.Security.RegisterUrlProtocols);
                        _trayIconService?.SetEnabled(settings.General.MinimizeToTray);
                    });
            }

            // 云同步(设置 → 云同步):启动后台拉取一次;设置保存后标记本地改动并防抖推送。
            // 迁移标记并入 WireAutoSync 的后台链执行("先标记、后同步"的顺序不变),
            // 不再用 GetResult() 在 UI 线程上等一次磁盘写。
            if (_serviceProvider?.GetService<IGistSyncService>() is { } syncService)
            {
                WireAutoSync(
                    syncService,
                    _serviceProvider.GetService<ISettingsService>(),
                    _serviceProvider.GetService<IQuickCommandRepository>(),
                    markLocalChangedFirst: quickCommandLoad?.Migrated == true,
                    layoutTemplates: _serviceProvider.GetService<LayoutTemplateStore>()
                );
            }

            // 主密码的自动锁定(设置 → 常规 → 隐私与安全:空闲 N 分钟、系统锁屏时;默认都关)。检查在线程池上做。
            if (_serviceProvider?.GetService<IMasterPasswordService>() is { } masterPassword
                && _serviceProvider.GetService<ISettingsService>() is { } autoLockSettings)
            {
                _autoLock = new(masterPassword, () => autoLockSettings.CurrentSnapshot,
                    VelaShell.Services.MasterPassword.SystemSessionLockProbes.ForCurrentPlatform());
                _autoLock.Start();
            }

            // 宿主自我登记(~/.velashell/host.json):插件工具链据此找到本机安装、核对版本。
            // 一次文件写入,放后台线程,不占启动路径。
            if (_serviceProvider?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } storagePaths)
            {
                _ = Task.Run(() => HostRegistrationService.Register(storagePaths));
            }

            // 插件运行时:**首帧画完之后**在后台线程发现并激活插件。
            // VELASHELL_DISABLE_PLUGINS=1 为排障急停开关;停用随 DI 容器释放执行。
            //
            // 这里此前是直接 Task.Run,注释写的是"启动路径零阻塞" —— 线程上确实零阻塞,
            // 但冷启动真正的瓶颈在 Defender 的过滤驱动里,而它是排队的:随包分发的 AI 插件
            // 有 48 个未签名文件 / 33.7 MB,首次装载实测要 ~1,973 ms 的扫描(比整个 .NET
            // 运行时的 264 个文件 / 193 MB 还贵,因为运行时是微软签名的,走快速路径),
            // 而 velashell.ai 的清单声明了 onStartup,于是这 48 个文件正好和首帧要的
            // Avalonia/Skia 程序集挤在同一条队里。打点上看得很清楚:WindowOpened→FirstFrame
            // 冷启动 1,165 ms、热启动只要 391 ms。
            //
            // 挪到首帧之后,一个字节都没少读,只是不再和首帧抢那条队。IM 桥接晚一秒建连
            // 没有任何代价(飞书那头本来就是长连接重试语义)。
            //
            // 代价说清楚:插件贡献的命令、协议与工作区会晚约一帧出现。它们本来就是异步登记的
            // (StartAsync 一直是 fire-and-forget),这里只是把窗口从"几百毫秒"拉到"首帧 + 几百
            // 毫秒";真正受影响的边角是冷启动瞬间到达的插件协议链接(如 redis://),此前也已经
            // 是竞态,现在窗口更宽 —— 届时由 PluginManager 的协议激活路径兜底重试。
            if (Environment.GetEnvironmentVariable("VELASHELL_DISABLE_PLUGINS") != "1"
                && _serviceProvider?.GetService<Infrastructure.Plugins.PluginManager>() is { } pluginManager)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // 超时是保险丝:窗口没开起来(headless、设计器)时照常启动插件,
                        // 退回信号引入之前的行为。10 秒远大于实测最慢的冷启动首帧(7.6 s)。
                        await FirstFrameSignal.WaitAsync(TimeSpan.FromSeconds(10));
                        await pluginManager.StartAsync();
                        await Dispatcher.UIThread.InvokeAsync(
                            async () => await mainWindow.PromptForPluginUpgradeAsync(pluginManager));
                    }
                    catch (Exception ex)
                    {
                        VelaShellLog.LogWarning(ex, "Plugin startup failed");
                    }
                });
            }

            // 退出时释放容器,确保 SonnetDB 引擎正常关闭(WAL/段刷盘);
            // 并把远程编辑会话未落地的改动传完、清理 remote-edit 临时文件。
            desktop.Exit += (_, _) =>
            {
                ExternalLaunchInbox.Detach();
                _launchChannel?.Dispose();
                _trayIconService?.Dispose();
                _autoLock?.Dispose();
                RemoteEditSessionManager.CleanupAll();
                CloseTerminalBridgesOnExit(viewModel);
                DisposeServicesOnExit();
            };
        }
        StartupTrace.Mark("MainWindowReady");
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Xshell 兼容登录的接线:收件箱 → 协调器(确认闸门 + 连接),外加单实例转发管道的监听。
    /// </summary>
    /// <remarks>
    /// 两条来源合一个入口:冷启动那条(<c>Program</c> 解析命令行后入队)与热态那条
    /// (第二个进程经命名管道转发)。管道回调跑在后台线程,必须 Post 回 UI 线程 ——
    /// 协调器要弹窗、要开标签页,全是 UI 线程独占的活儿。
    /// </remarks>
    private void WireExternalLaunch(Window mainWindow, MainWindowViewModel viewModel)
    {
        var coordinator = new ExternalLaunchCoordinator(
            mainWindow,
            viewModel,
            _serviceProvider?.GetService<ISettingsService>(),
            _serviceProvider?.GetService<ISessionRepository>(),
            _serviceProvider?.GetService<IAuditLogService>());
        ExternalLaunchInbox.Attach(request =>
            Dispatcher.UIThread.Post(() => _ = coordinator.HandleAsync(request)));
        string storageRoot = _serviceProvider?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>()?.RootDirectory
                             ?? new Infrastructure.Persistence.VelaShellStoragePaths().RootDirectory;
        _launchChannel = SingleInstanceLaunchChannel.StartServer(storageRoot, ExternalLaunchInbox.Publish);
    }

    /// <summary>
    /// 自动同步接线(设置 → 云同步,开启“自动同步”时):
    /// 启动后台执行一次智能同步(通常表现为拉取);设置保存后标记本地改动,
    /// 防抖 5 秒再推送(应用远端数据触发的保存由服务内部的 IsApplyingRemote 过滤)。
    /// 全部静默执行,失败不打扰用户 —— 下次手动同步时会看到具体错误。
    /// </summary>
    internal void WireAutoSync(
        IGistSyncService syncService,
        ISettingsService? settingsService,
        IQuickCommandRepository? quickCommandRepository,
        bool markLocalChangedFirst = false,
        LayoutTemplateStore? layoutTemplates = null
    )
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (markLocalChangedFirst)
                {
                    // 快捷命令迁移改动了本地数据:必须先落"本地已变"标记,再做启动同步,
                    // 否则拉取可能把刚迁移的结构覆盖回旧远端。
                    await syncService.MarkLocalChangedAsync();
                }
                SyncSettings config = await syncService.GetSyncSettingsAsync();
                if (config is { Enabled: true, AutoSync: true })
                {
                    SyncResult result = await syncService.SyncNowAsync();
                    if (!result.Success)
                    {
                        // 不打扰用户(启动时弹窗很烦),但也别彻底吞掉:令牌过期、网络不通、
                        // 代理挡住这些都会落在这儿,原先连一行记录都没有,只能在调试器里看见
                        // 一个没头没尾的 HttpRequestException。
                        SyncLog.LogWarning("Startup auto-sync failed: {Message}", result.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                SyncLog.LogWarning("Startup auto-sync threw: {Error}", ex.Message);
            }
        });
        settingsService?.SettingsSaved += _ => QueueAutoSyncUnlessApplyingRemote(syncService);
        quickCommandRepository?.Changed += (_, _) =>
                QueueAutoSyncUnlessApplyingRemote(syncService);
        // 布局模板只有本机的增删改报 Changed;同步合并写进来的报的是 SyncApplied,不会又触发一次推送。
        // 只排一次同步,不给主载荷打「本机改过」:模板不在主载荷里,按 Id 逐条合并、与主载荷的「较新者胜」各管各的。
        // 打了标记,双端都改的那一轮比时间时刚存过模板的这台就成了「较新」,把自己旧的设置与连接整份推上去,
        // 盖掉别的设备刚改的。不打标记,同步照样走「两边一致 → 核对」或「云端改过 → 拉取」,模板在那两处合并并推上去。
        layoutTemplates?.Changed += (_, _) => QueueAutoSyncUnlessApplyingRemote(syncService, markLocalChanged: false);
    }

    private void QueueAutoSyncUnlessApplyingRemote(IGistSyncService syncService, bool markLocalChanged = true)
    {
        if (!syncService.IsApplyingRemote)
        {
            QueueAutoSync(syncService, markLocalChanged);
        }
    }

    /// <summary>防抖 5 秒后同步一次。</summary>
    /// <param name="syncService">同步服务。</param>
    /// <param name="markLocalChanged">先给主载荷打「本机改过」标记;只动了布局模板时为 false(见 <see cref="WireAutoSync" />)。</param>
    private void QueueAutoSync(IGistSyncService syncService, bool markLocalChanged)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (markLocalChanged)
                {
                    await syncService.MarkLocalChangedAsync();
                }
                SyncSettings config = await syncService.GetSyncSettingsAsync();
                if (config is not { Enabled: true, AutoSync: true })
                {
                    return;
                }

                // 防抖:连续保存只推送最后一次。
                if (!_syncDebounce.TrySwapNew(out CancellationToken token))
                {
                    return; // 已关闭;不要再启动新的防抖任务。
                }
                // 经 ContinueWith 观察取消而非 await 已取消任务:被取代/退出是防抖的
                // 常态路径,不该每次都在调试输出里刷一发 TaskCanceledException。
                var delay = Task.Delay(AutoSyncDebounce, token);
                await delay.ContinueWith(static _ => { }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (delay.IsCanceled)
                {
                    return; // 被更晚的保存取代或已关闭,正常。
                }
                if (!_syncDebounce.TryStartCurrent(() => syncService.SyncNowAsync(CancellationToken.None), token, out Task? syncTask))
                {
                    return; // 已在延迟期间关闭或被取代。
                }
                await syncTask!;
            }
            catch (OperationCanceledException)
            {
                // 被更晚的保存取代,正常。
            }
            catch
            {
                // 自动推送失败静默,手动同步可见错误。
            }
        });
    }

    /// <summary>
    /// 退出时先把还开着的终端标签拆掉,再去释放容器。
    /// </summary>
    /// <remarks>
    /// 关标签这条路上,<see cref="SshTerminalBridge.DisposeAsync" /> 是按顺序来的:先释放 shell 流
    /// (挂起的读取以"通道关闭"醒来,包装层吞成 EOF),再取消令牌、等读写循环收摊。退出时却
    /// 谁也没走这一步 —— 容器一释放,<c>SshConnectionService</c> 直接把底下的 <c>SshClient</c>
    /// 全 Dispose 掉,而读循环还挂在各自的通道上。于是每个开着的标签都要在退出时炸出一串
    /// <c>SshChannelClosedException</c> / <c>IOException</c>,远端看到的也不是一次干净的通道
    /// 关闭,而是连接被直接掐断。
    /// <para>
    /// 这里补上那一步:并发拆桥(各自的 <c>DisposeAsync</c> 同时起、一起等),整体压一个 2 秒的
    /// 总预算 —— 退出路径绝不为一条无响应的连接挂住。超时未拆完的部分随进程退出由系统回收,
    /// 与改动前的行为一致。
    /// </para>
    /// </remarks>
    private static void CloseTerminalBridgesOnExit(MainWindowViewModel viewModel)
    {
        SshTerminalBridge[] bridges =
        [
            .. viewModel.TerminalTabs
                .Select(tab => tab.Bridge)
                .OfType<SshTerminalBridge>()
        ];
        if (bridges.Length == 0)
        {
            return;
        }
        try
        {
            // 原先是 Task.Run(bridge.Dispose) —— 那时拆桥是同步阻塞的,要并发就只能
            // 各占一条线程池线程。现在拆桥本身是异步的:同时起这些 ValueTask 再一起等,
            // 一条线程都不额外占。整体仍压一个 2 秒预算 —— 退出路径绝不为一条无响应的连接挂住。
            Task.WhenAll([.. bridges.Select(bridge => bridge.DisposeAsync().AsTask())])
                .Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 尽力关闭:绝不阻塞或中断退出路径。
        }
    }

    /// <summary>
    /// 关闭时释放 DI 容器。拆除过程会断开所有仍在线的 SSH/SFTP 会话 —— 每次拆连接
    /// 都是一次网络往返 —— 并冲刷 SonnetDB 引擎。旧代码在 UI 线程上通过 <c>Dispose()</c>
    /// 同步执行这一步,因此一个缓慢或无响应的连接会让进程在窗口关闭后仍然存活很久。
    /// 现改为带短超时的异步释放(这也是 IAsyncDisposable 服务的正确处置路径),
    /// 使应用能及时退出;进程拆除时任何仍在关闭中的套接字由操作系统回收。
    /// <para>
    /// <b>数据库不共用这个预算。</b>容器的超时是给「可能永远回不来的网络收尾」兜底的,而刷盘不是
    /// 那类事:它只是本地 I/O,而且是唯一一件被掐断就会丢数据的事 —— 被掐断的刷盘还会在盘上留下
    /// 半截段临时文件,毒到之后每一次落到同一段号的刷盘(见
    /// <see cref="Infrastructure.Persistence.SonnetDbEngine" /> 的清理)。所以引擎单独拿一份
    /// 预算,排在容器之后:前面的插件停用、SSH 断开再慢,也吃不到刷盘头上。
    /// </para>
    /// </summary>
    private void DisposeServicesOnExit()
    {
        _syncDebounce.Shutdown();
        ServiceProvider? provider = _serviceProvider;
        _serviceProvider = null;
        if (provider is null)
        {
            return;
        }
        // 先把引擎拿在手上:容器的预算耗尽、拆除半途而废时,下面那步还能补上刷盘。
        // (此刻它必然已经建好 —— 启动读设置就是经它来的,这里不会引发一次新的开库。)
        Infrastructure.Persistence.SonnetDbEngine? engine =
            provider.GetService<Infrastructure.Persistence.SonnetDbEngine>();
        try
        {
            provider.DisposeAsync().AsTask().Wait(ServiceDisposeBudget);
        }
        catch
        {
            // 尽力关闭:绝不阻塞或中断退出路径。
        }
        FlushDatabaseOnExit(engine);
    }

    /// <summary>
    /// 确保 SonnetDB 引擎关干净(WAL 与内存表落盘)。
    /// </summary>
    /// <remarks>
    /// <c>Dispose</c> 幂等:容器已经关过了,这里立刻返回;没关成才真去刷。放后台任务上等,
    /// 是为了刷盘真卡住时仍能退出 —— 那种情况下我们不比改动前更糟,而常态下换来的是
    /// 「刷盘一定跑完」。
    /// </remarks>
    private static void FlushDatabaseOnExit(Infrastructure.Persistence.SonnetDbEngine? engine)
    {
        if (engine is null)
        {
            return;
        }
        try
        {
            Task.Run(engine.Dispose).Wait(DatabaseDisposeBudget);
        }
        catch
        {
            // 尽力关闭:绝不阻塞或中断退出路径。
        }
    }

    /// <summary>
    /// 在第一个窗口显示之前应用已持久化的语言 / 主题 / 强调色,
    /// 使应用以用户选定的外观启动,而不出现可见的重新换肤闪烁。
    /// </summary>
    private void ApplyPersistedPreferences()
    {
        if (_serviceProvider is null)
        {
            return;
        }
        try
        {
            // 不用 GetSnapshotBlocking:存着代理密码时它要等本机加密密钥(系统密钥链可能在等用户解锁),
            // 在这里等就是主窗口出不来。启动快照先不带代理密码,密钥好了在后台填上。
            AppSettings settings = _serviceProvider
                .GetRequiredService<ISettingsService>()
                .GetStartupSnapshot();
            _startupSettings = settings;
            // 启动画面读的是保存设置时写的镜像文件;从没保存过设置的老配置还没有它,
            // 这里按刚读出来的设置对齐一次(内容没变时不写盘)。放后台,不占首帧。
            _ = Task.Run(() => Infrastructure.Persistence.StartupAppearance.Mirror(
                settings, new Infrastructure.Persistence.VelaShellStoragePaths().StartupAppearanceFile));
            _serviceProvider
                .GetRequiredService<ILocalizationService>()
                .SetLanguage(settings.Language);
            // 先验再设:配置里存着一个本版本不认识的主题 Id 时(用新版选过 Tokyo Night
            // 再退回旧版就是这个情形),SetTheme 会抛,连带把后面的强调色一起跳过。
            // 认不出来就退回默认主题,启动照常。
            if (UiThemeCatalog.IsValidId(settings.Theme))
            {
                _themeService?.SetTheme(settings.Theme);
            }
            if (!string.IsNullOrWhiteSpace(settings.AccentColor))
            {
                _themeService?.SetAccent(settings.AccentColor);
            }
        }
        catch
        {
            // 损坏的设置绝不能阻断启动;将应用默认值。
        }
    }

    /// <summary>启动时窗口状态(设置 → 外观 → 启动时窗口状态),在窗口显示前应用以免闪动。</summary>
    private static void ApplyStartupWindowState(MainWindow window, AppSettings? settings)
    {
        if (settings is null)
        {
            return;
        }
        switch (settings.Appearance.StartupWindowState)
        {
            case "maximized":
                window.WindowState = WindowState.Maximized;
                break;
            case "default":
                break;
            default: // 记住上次窗口状态
                AppearanceOptions a = settings.Appearance;
                if (a is { LastWindowWidth: >= 800, LastWindowHeight: >= 500 })
                {
                    window.Width = a.LastWindowWidth;
                    window.Height = a.LastWindowHeight;
                }
                // 位置先于最大化摆好:最大化到哪块屏幕看的就是它,还原时也回到这里(#529)。
                if (a is { LastWindowX: int x, LastWindowY: int y })
                {
                    _ = MainWindowPlacement.TryRestorePosition(window, new PixelPoint(x, y));
                }
                if (a.LastWindowMaximized)
                {
                    window.WindowState = WindowState.Maximized;
                }
                break;
        }
    }

    private void OnThemeChanged(string themeName) => ApplyThemeVariant(themeName);

    /// <summary>
    /// 应用一套具名主题:先定明暗基底(Fluent 控件与 axaml 里的 ThemeDictionaries 跟着它走),
    /// 再把该主题的整套 <c>Vela*</c> 令牌写到应用级资源上遮蔽掉基底的缺省值。
    /// <para>
    /// "system" 不是一套配色,而是"按系统明暗落到 VelaDark / VelaLight":
    /// 此时基底交给 <see cref="ThemeVariant.Default" />,令牌按解析结果贴。
    /// </para>
    /// </summary>
    private void ApplyThemeVariant(string themeName)
    {
        UiTheme? selected = UiThemeCatalog.Find(themeName);
        if (selected is null)
        {
            // 「跟随系统」:先把基底交给系统,才知道该往哪一格贴令牌。
            RequestedThemeVariant = ThemeVariant.Default;
            ApplyThemeTokens();
            return;
        }
        // 具名主题:**先贴令牌再换基底**。反过来的话,切到那一格时它还装着上一套主题的调色板,
        // 整棵树要先按旧色重解析一遍、下一句再重解析一遍 —— 白白多一次全树解析,还会闪一下旧色。
        ThemeTokenApplier.Apply(this, selected);
        RequestedThemeVariant = selected.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        ApplyAccent(_themeService?.AccentColor);
    }

    /// <summary>当前实际生效的主题:“跟随系统”按应用的实际变体落到 VelaDark / VelaLight。</summary>
    private UiTheme CurrentUiTheme =>
        UiThemeCatalog.Resolve(_themeService?.CurrentTheme, ActualThemeVariant != ThemeVariant.Light);

    /// <summary>把当前主题的令牌贴到应用资源;强调色覆盖必须随后重贴,否则被主题的 accent 盖掉。</summary>
    private void ApplyThemeTokens()
    {
        ThemeTokenApplier.Apply(this, CurrentUiTheme);
        ApplyAccent(_themeService?.AccentColor);
    }

    /// <summary>
    /// 通过在应用层级遮蔽主题强调色画刷,实时应用强调色覆盖;
    /// 每个 <c>DynamicResource VelaAccent</c> 无需重启即更新(#3)。
    /// null/空值会移除覆盖,恢复主题默认的强调色。
    /// </summary>
    private void ApplyAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            // 回到当前主题自己的强调色。**不能删键** —— 删了会掉到 axaml 的编译期缺省
            // (VelaDark / VelaLight 的紫),Tokyo Night 之类的主题就会顶着一个不属于
            // 自己的强调色跑。
            ThemeTokenApplier.ResetAccent(Resources, CurrentUiTheme);
            return;
        }
        if (!Color.TryParse(hex, out Color color))
        {
            return;
        }
        Resources["VelaAccent"] = new SolidColorBrush(color);
        // 暗色变体:相同色相、约 19% 不透明度,对应设计稿中的 #RRGGBB30 令牌。
        Resources["VelaAccentDim"] = new SolidColorBrush(
            new Color(0x30, color.R, color.G, color.B)
        );

        // 自定义强调色的配对前景按亮度自动选:亮底深字、深底浅字,
        // 避免用户挑深色 accent 后按钮文字(令牌随主题固定)对比不足。
        double luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        Resources["VelaAccentForeground"] = new SolidColorBrush(
            luminance > 0.55 ? Color.Parse("#0A0E14") : Color.Parse("#FFFBEB")
        );
    }
}
