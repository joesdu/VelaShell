using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Data;
using VelaShell.Core.Import;
using VelaShell.Core.Localization;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Core.Sync;
using VelaShell.Core.XServer;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Infrastructure.Pty;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.Terminal.Input;

namespace VelaShell.ViewModels;

/// <summary>设置左侧导航项(图标为 PathIcon 几何)。</summary>
public sealed record SettingsSection(string Name, string Icon);

/// <summary>导入设置的结果:覆盖了哪几类、有没有要重填的机密。</summary>
/// <remarks>
/// 最早这里只有一个 <c>bool</c>,而调用方把它丢掉了 —— 选错文件、文件是坏的,
/// 界面上什么都不会发生,用户只能以为"导入了但没生效"。现在「不是设置文件」在解析那一步
/// (<see cref="SettingsViewModel.ParseImport" /> 返回 null)就分出去了,这里只描述导入成了的那种。
/// </remarks>
/// <param name="Applied">实际覆盖了的分类。</param>
/// <param name="ProxyPasswordMissing">代理密码要重填。</param>
/// <param name="WebhookUrlMissing">告警 Webhook 地址要重填。</param>
public sealed record SettingsImportOutcome(
    IReadOnlyList<SettingsCategory> Applied,
    bool ProxyPasswordMissing,
    bool WebhookUrlMissing)
{
    /// <summary>有机密要重填。</summary>
    public bool NeedsSecrets => ProxyPasswordMissing || WebhookUrlMissing;

    /// <summary>给常规页回显的一句话。</summary>
    public string Describe()
    {
        string categories = SettingsCategories.JoinLabels(Applied);
        if (!NeedsSecrets)
        {
            return Strings.Format("SetGeneral_ImportDone", categories);
        }
        List<string> secrets = [];
        if (ProxyPasswordMissing)
        {
            secrets.Add(Strings.Get("SetGeneral_SecretProxyPassword"));
        }
        if (WebhookUrlMissing)
        {
            secrets.Add(Strings.Get("SetGeneral_SecretWebhookUrl"));
        }
        return Strings.Format("SetGeneral_ImportDoneNeedsSecrets", categories,
            string.Join(Strings.Get("SetTransfer_ListSeparator"), secrets));
    }
}

/// <summary>
/// 设置页左侧分区的稳定标识,供"直接跳到某一页"的入口(消息中心、命令注册表)使用。
/// <para>
/// 用它而不是下标:分区顺序是会调整的,一旦有谁记住了「关于页 = 10」,
/// 中间插一页就静默跳错地方,而且没有任何东西会报错。
/// </para>
/// </summary>
public enum SettingsSectionKey
{
    /// <summary>常规。</summary>
    General,

    /// <summary>外观。</summary>
    Appearance,

    /// <summary>终端。</summary>
    Terminal,

    /// <summary>输出规则(用户的高亮与自动应答)。</summary>
    OutputRules,

    /// <summary>密钥管理。</summary>
    Keys,

    /// <summary>共享凭据(#550)。</summary>
    Credentials,

    /// <summary>快捷键。</summary>
    Shortcuts,

    /// <summary>文件传输。</summary>
    Transfer,

    /// <summary>安全审计。</summary>
    Security,

    /// <summary>网络代理。</summary>
    Proxy,

    /// <summary>本机 X Server(VcXsrv)。</summary>
    XServer,

    /// <summary>代码片段。</summary>
    Snippets,

    /// <summary>云同步。</summary>
    Sync,

    /// <summary>关于(含检查更新)。</summary>
    About,

    /// <summary>支持与捐赠。</summary>
    Support
}

/// <summary>关于页的开源依赖条目(项目主页 + 许可证页面可点击跳转)。</summary>
public sealed record DependencyInfo(string Name, string License, string Url, string LicenseUrl);

/// <summary>设置窗口的视图模型:承载全部偏好项的绑定、分组页导航、外观即时预览与加载/保存流程。</summary>
public partial class SettingsViewModel : ReactiveObject
{
    private static readonly ILogger SettingsViewModelLog = AppLog.For("SettingsViewModel");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    private readonly IHostKeyService? _hostKeyService;
    private readonly ILocalizationService? _localizationService;
    private readonly ISettingsPreviewService? _previewService;

    private readonly IRecentConnectionService? _recentConnections;
    private readonly ISettingsService _settingsService;
    private readonly IThemeService _themeService;
    private readonly IUpdateService? _updateService;
    private readonly ILocalXServer? _localXServer;
    private readonly ISessionRepository? _sessionRepository;
    private readonly ISharedCredentialRepository? _sharedCredentialRepository;
    private readonly Infrastructure.Plugins.PluginManager? _pluginManager;

    /// <summary>主密码的状态与解锁 / 锁定(设置 → 常规 → 隐私与安全);没有时为 null。</summary>
    internal IMasterPasswordService? MasterPasswordService { get; }

    /// <summary>设置 → 常规 → 隐私与安全里的主密码那几行。</summary>
    public MasterPasswordSettingsViewModel MasterPasswordSettings { get; }
    // ———— 外观即时预览(改动立即可见,保存才落盘,取消/关窗回滚) ————
    /// <summary>打开设置时的基线快照:未保存关闭时用它恢复主题与外观。</summary>
    private AppSettings _baseline = new();

    private int _colorSchemeIndex = -1;
    private AppearanceOptions? _hookedAppearance;

    private AppSettings _loaded = new();
    private bool _previewed;
    private bool _saved;

    /// <summary>首次载入完成前(以及 ApplyToViewModel 批量回填期间)抑制预览广播。</summary>
    private bool _suppressPreview = true;

    /// <summary>注入设置/主题及各可选服务,建立命令、外观即时预览订阅与换语言重建逻辑。</summary>
    public SettingsViewModel(
        ISettingsService settingsService,
        IThemeService themeService,
        ILocalizationService? localizationService = null,
        ISshKeyService? sshKeyService = null,
        IRecentConnectionService? recentConnections = null,
        ISettingsPreviewService? previewService = null,
        IHostKeyService? hostKeyService = null,
        IGistSyncService? gistSyncService = null,
        IUpdateService? updateService = null,
        QuickCommandsViewModel? snippets = null,
        IQuickCommandRepository? quickCommandRepository = null,
        ILocalXServer? localXServer = null,
        ISharedCredentialRepository? sharedCredentials = null,
        SharedCredentialService? sharedCredentialService = null,
        ISessionRepository? sessionRepository = null,
        Infrastructure.Plugins.PluginManager? pluginManager = null,
        IMasterPasswordService? masterPassword = null
    )
    {
        MasterPasswordService = masterPassword;
        SharedCredentials = new(sharedCredentials, sharedCredentialService, sessionRepository) { MasterPassword = masterPassword };
        // 输出规则页:色块与测试预览取当前配色方案的 16 色(随外观页的方案切换现取,见 RebuildPalette 的两处调用)。
        OutputRules = new(sessionRepository, () => TerminalSchemeSwatches);
        _sessionRepository = sessionRepository;
        _sharedCredentialRepository = sharedCredentials;
        _pluginManager = pluginManager;
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _localizationService = localizationService;
        _recentConnections = recentConnections;
        _previewService = previewService;
        _hostKeyService = hostKeyService;
        _updateService = updateService;
        _localXServer = localXServer;

        // 换语言时重建构造期求值的标签列表(左侧导航、快捷键参考页):本 VM 是单例,
        // 这些数组在启动语言下冻结,不重建就停留在旧语言(例如切英文保存后
        // 重开设置,左侧菜单仍是中文)。两者均为单例,订阅无泄漏。
        localizationService?.LanguageChanged += _ =>
        {
            int selectedSection = SelectedSectionIndex;
            Sections = BuildSections();
            // 分组标题要跟着换语言,只能整表重建(折叠态随之搬过去,见 RebuildShortcutGroups)。
            RebuildShortcutGroups();
            this.RaisePropertyChanged(nameof(Sections));
            this.RaisePropertyChanged(nameof(ShortcutMacNote));
            // 主题下拉末项「跟随系统」;条目换了之后选中项要重新吆喝一次(同 RebuildXServerChoices)
            AvailableThemeNames = BuildThemeNames();
            this.RaisePropertyChanged(nameof(AvailableThemeNames));
            this.RaisePropertyChanged(nameof(ThemeIndex));
            Sync?.RefreshLocalizedText();
            RebuildXServerChoices();
            SelectedSectionIndex = selectedSection;
        };

        // 外观即时预览:主题/强调色直接走 IThemeService(应用即生效);
        // Appearance 对象被整体替换(配色方案/载入)或其单项被绑定修改时广播预览快照。
        // 主题变化后重算配色方案下拉:“(默认)”标注移到新主题的默认方案上,
        // 跟随态的选中项同步跳转(暗 Dracula / 亮 Solarized Light)。
        this.WhenAnyValue(x => x.Theme, x => x.AccentColor)
            .Subscribe(_ =>
            {
                PreviewThemeLive();
                if (!_suppressPreview)
                {
                    // 跟随态:色块跟着新主题的配套方案走(载入阶段 _suppressPreview 为真,
                    // 不会在这里改动刚读进来的设置)。
                    SyncFollowedSchemeColors();
                    RefreshColorSchemeDisplay();
                }
            });
        this.WhenAnyValue(x => x.Appearance)
            .Subscribe(appearance =>
            {
                HookAppearance(appearance);
                // 套用配色方案走的是"整体替换 Appearance"那条路:取色器的色板要换成新方案的 16 色。
                this.RaisePropertyChanged(nameof(TerminalSchemeSwatches));
                OutputRules.RebuildPalette();
                BroadcastPreview();
            });

        // 代理类型除经 ProxyTypeIndex 写入外还可能被直接改动(载入回填、测试),
        // 派生的下拉索引与可编辑标志都要跟着刷新。
        this.WhenAnyValue(x => x.Proxy)
            .Subscribe(proxy =>
            {
                _hookedProxy?.PropertyChanged -= OnProxyItemChanged;
                _hookedProxy = proxy;
                proxy?.PropertyChanged += OnProxyItemChanged;
            });
        this.WhenAnyValue(x => x.XServer).Subscribe(HookXServer);
        SshKeys = new(sshKeyService);
        Snippets =
            snippets
            ?? (
                quickCommandRepository is null
                    ? null
                    : new QuickCommandsViewModel(quickCommandRepository)
            );
        Sync = gistSyncService is null ? null : new SyncViewModel(gistSyncService, masterPassword);
        // 常规 → 隐私与安全的主密码那几行(设置审计 R-04);镜像字段 General.MasterPasswordProtection 照实际状态回写。
        MasterPasswordSettings = new(masterPassword, () => General, Services.MasterPassword.SystemSessionLockProbes.ForCurrentPlatform());
        RemoveKnownHostCommand = ReactiveCommand.CreateFromTask<KnownHost>(RemoveKnownHostAsync);
        HostTrust = new(hostKeyService, sessionRepository, RefreshKnownHostsAsync);
        ClearTrustedLaunchTargetsCommand = ReactiveCommand.Create(() =>
        {
            Security.TrustedExternalLaunchTargets.Clear();
            RefreshTrustedLaunchTargets();
        });
        LoadCommand = ReactiveCommand.CreateFromTask(LoadAsync);
        SaveCommand = ReactiveCommand.CreateFromTask(SaveAsync);
        CancelCommand = ReactiveCommand.Create(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        ResetCommand = ReactiveCommand.Create(ResetToDefaults);
        SetAccentCommand = ReactiveCommand.Create<string>(hex => AccentColor = hex);
        ClearHistoryCommand = ReactiveCommand.CreateFromTask(ClearHistoryAsync);
        IObservable<bool> canUpdate = this.WhenAnyValue(x => x.IsUpdating, busy => !busy);
        CheckUpdatesCommand = ReactiveCommand.CreateFromTask(CheckForUpdatesAsync, canUpdate);
        RestartToUpdateCommand = ReactiveCommand.CreateFromTask(RestartToUpdateAsync, canUpdate);
        RepairUpdateCommand = ReactiveCommand.CreateFromTask(RepairUpdateStateAsync, canUpdate);
        OpenLogsDirectoryCommand = ReactiveCommand.Create(() => { DiagnosticLog.OpenLogsDirectory(); });

        // 商店入口独立于便携版检查、换版和修复。
        UpdatesManagedByStore = _updateService?.IsStoreManaged ?? false;
        ShowInAppUpdateControls = !UpdatesManagedByStore;
        if (UpdatesManagedByStore)
        {
            StoreUpdateAvailable = StoreUpdateService.Current?.HasOffer == true;
            UpdateStatus = Strings.Get("SetAbout_StoreManagedUpdates");
        }
        else if (ReadyUpdate is { } ready)
        {
            ShowReadyUpdate(ready.Version);
        }
        // 上一轮换版由外置进程执行,它报的错没法当场弹给用户,只能落盘留到这时候如实展示。
        else if (_updateService?.LastUpdateError is { Length: > 0 } lastError)
        {
            UpdateStatus = Strings.Format("SetAbout_PreviousUpdateFailed", lastError);
        }
    }

    /// <summary>更新由 Microsoft Store 接管(商店版 MSIX)。</summary>
    public bool UpdatesManagedByStore { get; }

    /// <summary>是否展示应用内更新操作(检查更新 / 重启并更新 / 修复更新状态)。</summary>
    public bool ShowInAppUpdateControls { get; }

    /// <summary>只有编入商店支持且实际拥有包身份时才提供手动检查。</summary>
    public bool ShowStoreCheck => UpdatesManagedByStore && StoreUpdateService.Current is not null;

    /// <summary>用户可单独确认安装,取消后保留商店返回的包。</summary>
    public bool StoreUpdateAvailable
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    internal async Task RunStoreUpdateAsync(StoreUpdateService store, nint owner, bool install)
    {
        if (!UpdatesManagedByStore || IsUpdating || (install && !StoreUpdateAvailable))
        {
            return;
        }
        IsUpdating = true;
        try
        {
            UpdateStatus = Strings.Get(install ? "SetAbout_StoreInstalling" : "SetAbout_Checking");
            var result = await store.RunAsync(owner, install);
            UpdateStatus = result switch
            {
                StoreUpdateResult.Available => string.Empty,
                StoreUpdateResult.Current => Strings.Get("SetAbout_StoreCurrent"),
                StoreUpdateResult.Limited => Strings.Format("SetAbout_StoreLimited", store.NextCheck.ToLocalTime().ToString("G")),
                StoreUpdateResult.Completed => Strings.Get("SetAbout_StoreCompleted"),
                StoreUpdateResult.Canceled => Strings.Get("SetAbout_StoreCanceled"),
                StoreUpdateResult.Busy => Strings.Get("ReleaseNotes_UpdateConflict"),
                _ => Strings.Get("SetAbout_StoreFailed")
            };
        }
        catch (OperationCanceledException)
        {
            UpdateStatus = Strings.Get("SetAbout_StoreCanceled");
        }
        catch (Exception ex)
        {
            SettingsViewModelLog.LogWarning(ex, "Microsoft Store update failed (install: {Install})", install);
            UpdateStatus = Strings.Get("SetAbout_StoreFailed");
        }
        finally
        {
            StoreUpdateAvailable = store.HasOffer;
            IsUpdating = false;
        }
    }

    /// <summary>
    /// 强制重置更新状态:回滚没换完的换版、清掉暂存目录与遗留文件,让下一次检查更新从干净起点开始。
    /// 意外中断(断电、强杀进程、杀软拦截)后更新流程卡住时的自愈出口。
    /// </summary>
    private async Task RepairUpdateStateAsync()
    {
        if (!TryBeginUpdateOperation())
        {
            return;
        }
        try
        {
            UpdateStatus = Strings.Get("SetAbout_Repairing");
            bool clean = await Task.Run(_updateService!.RepairUpdateState);
            UpdateReady = ReadyUpdate is not null;
            UpdateStatus = Strings.Get(clean ? "SetAbout_RepairDone" : "SetAbout_RepairFailed");
        }
        catch
        {
            UpdateStatus = Strings.Get("SetAbout_RepairFailed");
        }
        finally
        {
            EndUpdateOperation();
        }
    }

    private async Task RestartToUpdateAsync()
    {
        if (!TryBeginUpdateOperation())
        {
            return;
        }
        try
        {
            if (OperatingSystem.IsLinux() || !CanSelfUpdate || ReadyUpdate is null)
            {
                return;
            }
            UpdateStatus = Strings.Get("SetAbout_Applying");
            // 解包是磁盘密集操作,放到线程池执行,UI 保持响应;
            // 成功后服务内部拉起外置换版进程并请求本进程退出。
            await Task.Run(_updateService!.ApplyUpdateAndRestart);
        }
        catch
        {
            // 服务保留了 ReadyUpdate(文件被占用之类)就还能直接重试;包已丢失或损坏时服务会清掉它,
            // 收尾时重启入口随之收起,下一次检查更新重新下载,不再「已就绪 → 重启失败」地兜圈。
            UpdateStatus = Strings.Get("SetAbout_ApplyFailed");
        }
        finally
        {
            EndUpdateOperation();
        }
    }

    private bool TryBeginUpdateOperation()
    {
        if (IsUpdating)
        {
            UpdateStatus = Strings.Get("ReleaseNotes_UpdateConflict");
            return false;
        }
        if (_updateService is null)
        {
            UpdateStatus = Strings.Get("Msg_UpdateServiceNotAvailable");
            return false;
        }
        if (UpdatesManagedByStore)
        {
            UpdateStatus = Strings.Get("SetAbout_StoreManagedUpdates");
            return false;
        }
        IsUpdating = true;
        return true;
    }

    private void EndUpdateOperation()
    {
        // 服务可能在成功或异常返回前改变就绪目标(修复、换版失败也一样)。
        // 重启入口只跟着服务的快照走:没有包就不能显示「已就绪」。
        UpdateReady = ReadyUpdate is not null;
        this.RaisePropertyChanged(nameof(ReadyUpdate));
        this.RaisePropertyChanged(nameof(UpdateReady));
        IsUpdating = false;
    }

    // ———— 顶层字段(既有行为:保存后立即生效) ————
    // 默认值一律与 AppSettings 模型保持一致(设置审计 C-05/C-06):
    // VM 仅是绑定层,载入时会被 ApplyToViewModel 覆盖,不得自行声明业务默认值。

    /// <summary>界面语言(区域代码,如 "zh-CN";空串 = 跟随系统);保存后即时切换,无需重启。</summary>
    public string Language
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = new AppSettings().Language;

    /// <summary>主题模式("dark"/"light"/"system");改动即时预览。</summary>
    public string Theme
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "dark";

    /// <summary>终端字体族名称。</summary>
    public string TerminalFont
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "Cascadia Mono";

    /// <summary>终端字号(磅)。</summary>
    public int TerminalFontSize
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = 14;

    /// <summary>终端回滚缓冲的最大行数。</summary>
    public int ScrollbackLines
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = new AppSettings().ScrollbackLines;

    /// <summary>新建 SSH 连接时的默认端口。</summary>
    public int DefaultPort
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = 22;

    /// <summary>终端类型标识(TERM 值,如 "xterm-256color")。</summary>
    public string TerminalType
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "xterm-256color";

    /// <summary>终端字符编码(如 "UTF-8")。</summary>
    public string TerminalEncoding
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "UTF-8";

    /// <summary>强调色覆盖(十六进制,例如 "#00D4AA");为空则使用主题默认值。</summary>
    public string AccentColor
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    // ———— 分组选项(设计 §14 各页;POCO 直接 TwoWay 绑定) ————

    /// <summary>常规页选项(POCO,直接 TwoWay 绑定)。</summary>
    public GeneralOptions General
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>外观页选项(POCO);整体替换或单项修改均触发即时预览。</summary>
    public AppearanceOptions Appearance
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>终端行为页选项(光标样式、响铃模式等)。</summary>
    public TerminalBehaviorOptions TerminalBehavior
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>
    /// bash 的 OSC 133 命令块集成片段(设置 → 终端 → 会话里摆出来给用户复制)。
    /// </summary>
    /// <remarks>
    /// <b>这是给用户抄的,不是我们注入的。</b>完整的 OSC 133 要动 <c>PS0</c> / <c>PS1</c>,
    /// 而那两个会被 starship / oh-my-posh / powerlevel10k 每次画提示符都重写 ——
    /// 爆炸半径远大于那几段只碰提示符钩子链的 OSC 7 上报脚本(<c>ShellIntegrationScript</c>)。理由详见
    /// <see cref="ShellIntegration" />。
    /// </remarks>
    public static string ShellIntegrationBash => ShellIntegration.Bash;

    /// <inheritdoc cref="ShellIntegrationBash" />
    public static string ShellIntegrationZsh => ShellIntegration.Zsh;

    /// <summary>文件传输页选项(冲突策略、默认下载目录等)。</summary>
    public TransferOptions Transfer
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>安全页选项。</summary>
    public SecurityOptions Security
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>密钥页选项(如默认认证密钥)。</summary>
    public KeyOptions Keys
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>代理页选项(POCO,直接 TwoWay 绑定)。</summary>
    public ProxyOptions Proxy
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>消息中心选项(资讯源、更新提醒)。</summary>
    public NotificationOptions Notifications
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>X Server 页选项(POCO,直接 TwoWay 绑定);改动在下次启动 X Server 时生效。</summary>
    public XServerOptions XServer
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>快捷键页改过的键位(暂存,保存设置后生效)。</summary>
    public ShortcutOptions Shortcuts
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = new();

    /// <summary>密钥管理页。</summary>
    public SshKeyManagerViewModel SshKeys { get; }

    /// <summary>共享凭据页(#550)。</summary>
    public SharedCredentialsViewModel SharedCredentials { get; }

    /// <summary>
    /// 安全审计页“已信任主机”列表(SonnetDB known_hosts 集合)。删除即时生效,
    /// 不随“保存设置”走:这是信任数据管理,不是偏好设置。
    /// </summary>
    public ObservableCollection<KnownHost> KnownHosts { get; } = [];

    /// <summary>是否存在已信任主机(用于控制空状态显示)。</summary>
    public bool HasKnownHosts
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// 已信任主机列表隐藏主机地址与端口(截图防泄露)。刻意不持久化:
    /// 仅会话内状态,每次打开设置都恢复为隐藏,需手动关闭才显示明文。
    /// </summary>
    public bool MaskKnownHostAddresses
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = true;

    /// <summary>删除一条已信任主机指纹;下次连接该主机将重新执行首次指纹流程。</summary>
    public ReactiveCommand<KnownHost, RxVoid> RemoveKnownHostCommand { get; }

    /// <summary>受信主机 CA 与吊销记录、known_hosts 的导入导出(与 OpenSSH 互通)。</summary>
    public HostTrustViewModel HostTrust { get; }

    /// <summary>
    /// 外部登录里被用户勾过「不再询问」的目标数量(<c>scheme://user@host:port</c>)。
    /// 只显示条数而不铺一张表:这些目标本就是一次性登录的落点,用户要的是「清掉」而不是逐条端详。
    /// </summary>
    public int TrustedLaunchTargetCount
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>是否存在已信任的外部登录目标(用于控制清空按钮的显示)。</summary>
    public bool HasTrustedLaunchTargets
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>清空已信任的外部登录目标;此后每次外部拉起都重新确认(随「保存」生效)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ClearTrustedLaunchTargetsCommand { get; }

    /// <summary>把信任目标的派生显示状态拉回与 <see cref="Security" /> 一致。</summary>
    private void RefreshTrustedLaunchTargets()
    {
        TrustedLaunchTargetCount = Security.TrustedExternalLaunchTargets.Count;
        HasTrustedLaunchTargets = TrustedLaunchTargetCount > 0;
    }

    /// <summary>代码片段页(quick_commands 集合);无存储时为 null。</summary>
    public QuickCommandsViewModel? Snippets { get; }

    /// <summary>云同步页(GitHub Gist 多端同步);无同步服务时为 null。</summary>
    public SyncViewModel? Sync { get; }

    /// <summary>输出规则页(用户的高亮与自动应答)。</summary>
    public OutputRulesViewModel OutputRules { get; }

    /// <summary>按设计 §14 构建的左侧导航分区。换语言时经 <see cref="BuildSections" /> 重建。</summary>
    public SettingsSection[] Sections { get; private set; } = BuildSections();

    private static SettingsSection[] BuildSections() =>
        [
            new(
                Strings.Get("SetVm_SectionGeneral"),
                "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 0 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 0 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 0 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 0 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"
            ),
            new(
                Strings.Get("SetVm_SectionAppearance"),
                "M12 3c-4.97 0-9 4.03-9 9s4.03 9 9 9c.83 0 1.5-.67 1.5-1.5 0-.39-.15-.74-.39-1.01-.23-.26-.38-.61-.38-.99 0-.83.67-1.5 1.5-1.5H16c2.76 0 5-2.24 5-5 0-4.42-4.03-8-9-8zm-5.5 9c-.83 0-1.5-.67-1.5-1.5S5.67 9 6.5 9 8 9.67 8 10.5 7.33 12 6.5 12zm3-4C8.67 8 8 7.33 8 6.5S8.67 5 9.5 5s1.5.67 1.5 1.5S10.33 8 9.5 8zm5 0c-.83 0-1.5-.67-1.5-1.5S13.67 5 14.5 5s1.5.67 1.5 1.5S15.33 8 14.5 8zm3 4c-.83 0-1.5-.67-1.5-1.5S16.67 9 17.5 9s1.5.67 1.5 1.5-.67 1.5-1.5 1.5z"
            ),
            new(
                Strings.Get("SetVm_SectionTerminal"),
                "M20 4H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2zm0 14H4V8h16v10zm-2-1h-6v-2h6v2zM7.5 17l-1.41-1.41L8.67 13l-2.59-2.59L7.5 9l4 4-4 4z"
            ),
            new(
                Strings.Get("SetVm_SectionOutputRules"),
                "M6 14l3 3v5h6v-5l3-3V9H6v5zm5-12h2v3h-2V2zM3.5 5.88l1.41-1.41 2.12 2.12L5.62 8 3.5 5.88zm13.46.71l2.12-2.12 1.41 1.41L18.38 8l-1.42-1.41z"
            ),
            new(
                Strings.Get("SetVm_SectionKeys"),
                "M12.65 10C11.83 7.67 9.61 6 7 6c-3.31 0-6 2.69-6 6s2.69 6 6 6c2.61 0 4.83-1.67 5.65-4H17v4h4v-4h2v-4H12.65zM7 14c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2z"
            ),
            new(
                Strings.Get("SetVm_SectionCredentials"),
                "M11 10V12H9V14H7V12H5.8C5.4 13.2 4.3 14 3 14C1.3 14 0 12.7 0 11S1.3 8 3 8C4.3 8 5.4 8.8 5.8 10H11M3 10C2.4 10 2 10.4 2 11S2.4 12 3 12 4 11.6 4 11 3.6 10 3 10M16 14C18.7 14 24 15.3 24 18V20H8V18C8 15.3 13.3 14 16 14M16 12C13.8 12 12 10.2 12 8S13.8 4 16 4 20 5.8 20 8 18.2 12 16 12Z"
            ),
            new(
                Strings.Get("SetVm_SectionShortcuts"),
                "M20 5H4c-1.1 0-1.99.9-1.99 2L2 17c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V7c0-1.1-.9-2-2-2zm-9 3h2v2h-2V8zm0 3h2v2h-2v-2zM8 8h2v2H8V8zm0 3h2v2H8v-2zm-1 2H5v-2h2v2zm0-3H5V8h2v2zm9 7H8v-2h8v2zm0-4h-2v-2h2v2zm0-3h-2V8h2v2zm3 3h-2v-2h2v2zm0-3h-2V8h2v2z"
            ),
            new(
                Strings.Get("SetVm_SectionTransfer"),
                "M16 17.01V10h-2v7.01h-3L15 21l4-3.99h-3zM9 3 5 6.99h3V14h2V6.99h3L9 3z"
            ),
            new(
                Strings.Get("SetVm_SectionSecurity"),
                "M12 1 3 5v6c0 5.55 3.84 10.74 9 12 5.16-1.26 9-6.45 9-12V5l-9-4z"
            ),
            new(
                Strings.Get("SetVm_SectionProxy"),
                "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-1 17.93c-3.95-.49-7-3.85-7-7.93 0-.62.08-1.21.21-1.79L9 15v1c0 1.1.9 2 2 2v1.93zm6.9-2.54c-.26-.81-1-1.39-1.9-1.39h-1v-3c0-.55-.45-1-1-1H8v-2h2c.55 0 1-.45 1-1V7h2c1.1 0 2-.9 2-2v-.41c2.93 1.19 5 4.06 5 7.41 0 2.08-.8 3.97-2.1 5.39z"
            ),
            new(
                Strings.Get("SetVm_SectionXServer"),
                "M21 2H3c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h7v2H8v2h8v-2h-2v-2h7c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm0 14H3V4h18v12z"
            ),
            new(
                Strings.Get("SetVm_SectionSnippets"),
                "M9.4 16.6 4.8 12l4.6-4.6L8 6l-6 6 6 6 1.4-1.4zm5.2 0 4.6-4.6-4.6-4.6L16 6l6 6-6 6-1.4-1.4z"
            ),
            new(
                Strings.Get("SetVm_SectionSync"),
                "M19.35 10.04C18.67 6.59 15.64 4 12 4 9.11 4 6.6 5.64 5.35 8.04 2.34 8.36 0 10.91 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96zM14 13v4h-4v-4H7l5-5 5 5h-3z"
            ),
            new(
                Strings.Get("SetVm_SectionAbout"),
                "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-6h2v6zm0-8h-2V7h2v2z"
            ),
            new(
                Strings.Get("SetVm_SectionSupport"),
                "M12 21.35l-1.45-1.32C5.4 15.36 2 12.28 2 8.5 2 5.42 4.42 3 7.5 3c1.74 0 3.41.81 4.5 2.09C13.09 3.81 14.76 3 16.5 3 19.58 3 22 5.42 22 8.5c0 3.78-3.4 6.86-8.55 11.54L12 21.35z"
            ),
        ];

    /// <summary>当前选中的左侧导航分页下标。</summary>
    public int SelectedSectionIndex
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SelectedSectionKey));
        }
    }

    /// <summary>
    /// 当前分区的稳定标识,由 <see cref="SelectedSectionIndex" /> 派生。
    /// </summary>
    /// <remarks>
    /// 设置窗口据它按需创建页面。原先 12 页全部常驻、靠 <c>IsVisible</c> 切换 ——
    /// 窗口一打开就把 12 棵控件树全建出来(单外观页就有 9 个 ItemsControl),
    /// 而用户多半只看其中一两页。
    /// </remarks>
    public SettingsSectionKey SelectedSectionKey =>
        Enum.IsDefined((SettingsSectionKey)SelectedSectionIndex)
            ? (SettingsSectionKey)SelectedSectionIndex
            : SettingsSectionKey.General;

    /// <summary>
    /// 跳到指定分区。<see cref="SettingsSectionKey" /> 的顺序与 <see cref="BuildSections" />
    /// 的产出一一对应,由 <c>SettingsSectionKeyTests</c> 钉住 —— 往中间插一页就会有测试失败,
    /// 而不是让"跳到关于页"悄悄跳去别处。
    /// </summary>
    public void SelectSection(SettingsSectionKey key)
    {
        int index = (int)key;
        if (index >= 0 && index < Sections.Length)
        {
            SelectedSectionIndex = index;
        }
    }

    /// <summary>支持的界面语言(顺序即语言下拉的条目顺序);首项空串 = 跟随系统(出厂值)。</summary>
    public string[] AvailableLanguages { get; } = ["", "zh-CN", "en", "zh-TW", "ja", "ko"];

    /// <summary>主题下拉可选值(具名主题的 Id,末项为“跟随系统”)。</summary>
    public string[] AvailableThemes { get; } = UiThemeCatalog.SelectableIds;

    /// <summary>
    /// 主题下拉显示的名称,与 <see cref="AvailableThemes" /> 一一对应。
    /// 主题名是品牌名(VelaDark / Tokyo Night…),不本地化;只有末项“跟随系统”跟随语言(换语言时重建)。
    /// </summary>
    public string[] AvailableThemeNames { get; private set; } = BuildThemeNames();

    private static string[] BuildThemeNames() =>
        [
            .. UiThemeCatalog.All.Select(theme => theme.Name),
            Strings.Get("SetAppear_ThemeSystem"),
        ];

    /// <summary>终端类型下拉可选值(与连接配置里的会话级覆盖共用同一张表)。</summary>
    public string[] AvailableTerminalTypes { get; } = TerminalTypes.All;

    /// <summary>终端编码下拉可选值(与状态栏的编码热切菜单共用同一张表)。</summary>
    public string[] AvailableEncodings { get; } = TerminalEncodings.All;

    /// <summary>更新通道下拉可选值。</summary>
    public string[] AvailableUpdateChannels { get; } = ["stable", "preview"];

    /// <summary>光标样式下拉可选值。</summary>
    public string[] AvailableCursorStyles { get; } = ["bar", "block", "underline"];

    /// <summary>响铃模式下拉可选值。</summary>
    public string[] AvailableBellModes { get; } = ["system", "none", "visual"];

    /// <summary>传输冲突策略下拉可选值。</summary>
    public string[] AvailableConflictPolicies { get; } = ["ask", "overwrite", "skip", "rename"];

    /// <summary>标签栏位置下拉可选值。</summary>
    public string[] AvailableTabBarPositions { get; } = ["top", "bottom", "left", "right"];

    /// <summary>侧栏位置下拉可选值。</summary>
    public string[] AvailableSidebarPositions { get; } = ["left", "right"];

    /// <summary>启动窗口状态下拉可选值。</summary>
    public string[] AvailableWindowStates { get; } = ["remember", "maximized", "default"];

    // ———— 关于页(真实构建信息) ————

    /// <summary>版本号取自程序集 InformationalVersion(由 Directory.Build.props 的
    /// Version 统一供给,含 -beta 等预发布后缀),不再手工硬编码。</summary>
    public string AppVersion { get; } =
        "v"
        + (
            Assembly
                .GetEntryAssembly()
                ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion.Split('+')[0]
            ?? "0.0.0"
        );

    /// <summary>关于页显示的 UI 框架版本(版本取自实际引用的 NuGet 包,见 <see cref="PackageVersions" />)。</summary>
    public static string AboutFramework => Describe("Avalonia UI", "Avalonia");

    /// <summary>关于页显示的 .NET 运行时版本。</summary>
    public static string AboutRuntime =>
        $".NET {Environment.Version.Major}.{Environment.Version.Minor}";

    /// <summary>
    /// 关于页显示的 SSH 库版本。
    /// </summary>
    /// <remarks>
    /// 这一条不走 <see cref="PackageVersions" />:SSH 后端现在是本仓库的工程(src/VelaShell.Ssh),
    /// 没有包版本可查。改由持有它的那一层交出来(见 <c>SshBackend</c>)。
    /// </remarks>
    public static string AboutSshLibrary =>
        SshBackend.Version is { } version ? $"{SshBackend.Name} {version}" : SshBackend.Name;

    /// <summary>
    /// 拼 "名称 版本";版本读不到时只显示名称 —— 关于页少个版本号可以接受,
    /// 显示一个可能已经过时的写死数字不行。
    /// </summary>
    private static string Describe(string displayName, string packageId) =>
        PackageVersions.Of(packageId) is { } version ? $"{displayName} {version}" : displayName;

    /// <summary>关于页显示的操作系统版本与架构。</summary>
    public static string AboutOs =>
        $"{Environment.OSVersion.VersionString} ({DescribeArchitecture(RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture)})";

    /// <summary>
    /// 架构显示文本。取真实架构名而非「是不是 64 位」——
    /// 原先的 <c>Is64BitOperatingSystem ? "x64" : "x86"</c> 会把 arm64 报成 x64、arm 报成 x86。
    /// </summary>
    /// <remarks>
    /// 进程架构与系统架构不一致时两者都显示(如 x64 版跑在 arm64 Windows / Apple Silicon 的仿真层上)。
    /// 这不是冗余信息:自更新按**进程**架构选产物(见 <see cref="UpdateManifest.CurrentRid" />),
    /// 装错架构的人会一直留在仿真轨上拿不到原生版本,关于页是最容易看出来的地方。
    /// 架构名直接取枚举名小写,与 RID 写法一致(X64→x64、Arm64→arm64),
    /// 于是将来出现的新架构(loongarch64、riscv64…)无需改这里也能正确显示。
    /// </remarks>
    internal static string DescribeArchitecture(Architecture process, Architecture os) =>
        process == os
            ? Name(os)
            : Strings.Format("SetAbout_ArchEmulated", Name(process), Name(os));

    private static string Name(Architecture architecture) =>
        architecture.ToString().ToLowerInvariant();

    /// <summary>关于页显示的配置文件所在目录。</summary>
    public static string AboutConfigPath => new VelaShellStoragePaths().RootDirectory;

    /// <summary>
    /// 关于页贡献者(设计 kGwqX;数据来自仓库真实提交者,新增贡献者在此追加,排名部分先后,按照参与贡献的时间依次添加)。
    /// 头像在 LoadAsync 时后台拉取。
    /// </summary>
    public ContributorViewModel[] Contributors { get; } =
        [
            new("joesdu"), new("tsaiggo"), new("pengqian089"), new("Cyaim"), new("Aecric"), new("LGinC"), new("smallpeanutbaby"), new("foxiexianmo")
        ];

    /// <summary>开源依赖(真实技术栈)。</summary>
    public DependencyInfo[] AboutDependencies { get; } =
    [
        new(
            "Avalonia UI",
            "MIT",
            "https://github.com/AvaloniaUI/Avalonia",
            "https://github.com/AvaloniaUI/Avalonia/blob/main/licence.md"
        ),
        new(
            SshBackend.Name,
            SshBackend.License,
            SshBackend.ProjectUrl,
            SshBackend.LicenseUrl
        ),
        new(
            "ReactiveUI",
            "MIT",
            "https://github.com/reactiveui/ReactiveUI",
            "https://github.com/reactiveui/ReactiveUI/blob/main/LICENSE"
        ),
        new(
            "SonnetDB",
            "MIT",
            "https://github.com/IoTSharp/SonnetDB",
            "https://github.com/IoTSharp/SonnetDB/blob/main/LICENSE"
        ),
        new(
            "FluentFTP",
            "MIT",
            "https://github.com/robinrodricks/FluentFTP",
            "https://github.com/robinrodricks/FluentFTP/blob/master/LICENSE.TXT"
        ),
        new(
            "MaxMind.Db",
            "Apache-2.0",
            "https://github.com/maxmind/MaxMind-DB-Reader-dotnet",
            "https://github.com/maxmind/MaxMind-DB-Reader-dotnet/blob/main/LICENSE"
        ),
    ];

    /// <summary>载入设置命令:从服务读取配置并回填视图模型。</summary>
    public ReactiveCommand<RxVoid, RxVoid> LoadCommand { get; }

    /// <summary>保存设置命令:回写并落盘,主题/语言即时生效后关闭窗口。</summary>
    public ReactiveCommand<RxVoid, RxVoid> SaveCommand { get; }

    /// <summary>取消命令:请求关闭窗口(未保存改动由关闭流程回滚)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CancelCommand { get; }

    /// <summary>恢复默认命令:将所有设置回到出厂值并即时预览。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ResetCommand { get; }

    /// <summary>设置强调色命令:以传入的十六进制色值更新 <see cref="AccentColor" />。</summary>
    public ReactiveCommand<string, RxVoid> SetAccentCommand { get; }

    /// <summary>清除历史记录命令:清空连接历史。</summary>
    public ReactiveCommand<RxVoid, RxVoid> ClearHistoryCommand { get; }

    /// <summary>检查更新命令:Linux 打开对应安装包的下载地址(认不出安装方式时打开发布页),其它平台下载后提示重启。</summary>
    public ReactiveCommand<RxVoid, RxVoid> CheckUpdatesCommand { get; }

    /// <summary>由设置窗口注入的系统浏览器入口;返回是否成功启动。</summary>
    public Func<Uri, Task<bool>>? UpdatePageOpener { get; set; }

    /// <summary>Linux 上这份程序的安装方式(决定检查更新给哪个安装包);测试可替换,默认取 <see cref="AppPackaging.LinuxInstall" />。</summary>
    internal Func<LinuxInstallKind> LinuxInstallProbe { get; set; } = static () => AppPackaging.LinuxInstall;

    /// <summary>重启并应用已下载更新命令(仅在 <see cref="UpdateReady" /> 为真时有意义)。</summary>
    public ReactiveCommand<RxVoid, RxVoid> RestartToUpdateCommand { get; }

    /// <summary>修复更新状态命令:清掉卡住的更新残留,让检查更新能重新走通。</summary>
    public ReactiveCommand<RxVoid, RxVoid> RepairUpdateCommand { get; }

    /// <summary>打开日志目录命令(关于页):发布版的诊断日志与崩溃记录都落在那里。</summary>
    public ReactiveCommand<RxVoid, RxVoid> OpenLogsDirectoryCommand { get; }

    /// <summary>关于页「导出诊断包」的结果;空串时不显示。</summary>
    public string DiagnosticsStatus
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>
    /// 导出框里可以另外勾选的几类日志(传输记录、按天的外部编辑日志、<c>vcxsrv-yyyyMMdd.log</c>、各插件的日志),只列确有文件的。
    /// 传输记录按「文件传输 → 日志目录」的设置去找,那个目录可以改到日志目录之外。
    /// </summary>
    public Task<IReadOnlyList<DiagnosticLogOption>> FindDiagnosticLogOptionsAsync() => FindDiagnosticLogOptionsAsync(DiagnosticLog.Directory);

    /// <summary>同上,日志目录由调用方给(测试用)。</summary>
    internal Task<IReadOnlyList<DiagnosticLogOption>> FindDiagnosticLogOptionsAsync(string? logs)
    {
        string transfer = TransferLogService.ResolveDirectory(Transfer.LogDirectory);
        // 只是列目录,但传输记录的目录可能在网络盘上:不在界面线程上等它
        return Task.Run(() => DiagnosticBundle.FindOptionalLogs(logs, transfer));
    }

    /// <summary>
    /// 把诊断日志、崩溃记录、版本与插件清单,连同导出框里勾上的那几类日志(<paramref name="optional" />)脱敏后打成 zip,
    /// 写到 <paramref name="path" />。只落本机,不上传。
    /// </summary>
    /// <remarks>
    /// 脱敏用的主机与用户名取自已保存的连接、最近连接与共享凭据的元数据(不解密任何机密),
    /// 再加上本机的用户名、机器名与主目录;已知来源之外的按通用规则遮(见 <see cref="DiagnosticRedactor" />)。
    /// </remarks>
    public Task<DiagnosticBundleResult> ExportDiagnosticsAsync(string path, IReadOnlyList<DiagnosticLogOption> optional,
        CancellationToken cancellationToken = default)
        => ExportDiagnosticsAsync(path, DiagnosticLog.Directory, optional, cancellationToken);

    /// <summary>同上,日志目录由调用方给(测试用:全局日志目录是进程级单例)。</summary>
    internal async Task<DiagnosticBundleResult> ExportDiagnosticsAsync(string path, string? logsDirectory,
        IReadOnlyList<DiagnosticLogOption>? optional = null, CancellationToken cancellationToken = default)
    {
        List<string> hosts = [];
        List<string> users = [];
        if (_sessionRepository is not null)
        {
            foreach (SessionProfile profile in await _sessionRepository.GetAllSessionsAsync().ConfigureAwait(false))
            {
                hosts.Add(profile.Host);
                users.Add(profile.Username);
            }
        }
        if (_recentConnections is not null)
        {
            // 服务端一次最多取 500 条历史再去重;传更大的数只会让它按这个数预分配列表
            foreach (RecentConnectionEntry entry in await _recentConnections.GetRecentAsync(500, cancellationToken).ConfigureAwait(false))
            {
                hosts.Add(entry.Host);
                users.Add(entry.Username);
            }
        }
        if (_sharedCredentialRepository is not null)
        {
            users.AddRange((await _sharedCredentialRepository.ListMetadataAsync().ConfigureAwait(false)).Select(credential => credential.Username));
        }
        var redactor = new DiagnosticRedactor(hosts, users, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.UserName, Environment.MachineName);
        DiagnosticPluginInfo[] plugins = _pluginManager is null
            ? []
            :
            [
                .. _pluginManager.Plugins.Select(plugin => new DiagnosticPluginInfo(
                    plugin.Manifest?.Id ?? Path.GetFileName(plugin.Directory), plugin.Manifest?.Version, plugin.State.ToString(),
                    plugin.Manifest?.HostMode.ToString(), plugin.IsDevelopment, plugin.Error))
            ];
        return await DiagnosticBundle.WriteAsync(path,
            new DiagnosticBundleRequest(AppVersion, logsDirectory, plugins, redactor, optional), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>检查更新的状态提示文本。</summary>
    public string UpdateStatus
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>更新已下载完毕、可重启完成安装(控制“重启并更新”按钮的显隐)。</summary>
    public bool UpdateReady
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>更新服务报告的当前应用版本。</summary>
    public string? CurrentUpdateVersion => _updateService?.CurrentVersion;

    /// <summary>当前安装是否支持应用内下载和原地换版。</summary>
    public bool CanSelfUpdate => _updateService?.CanSelfUpdate ?? false;

    /// <summary>服务中已经下载、校验完成的固定目标。</summary>
    public UpdateManifest? ReadyUpdate => _updateService?.ReadyUpdate;

    /// <summary>检查、下载、重启或修复正在进行;所有更新入口共用此状态。</summary>
    public bool IsUpdating
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private void ShowReadyUpdate(string? version)
    {
        UpdateReady = true;
        UpdateStatus = Strings.Format("SetAbout_UpdateReady", version ?? string.Empty);
    }

    /// <summary>
    /// 检查更新完整流程:Linux 发现更新时按安装方式打开对应安装包的下载地址(认不出就打开发布页);其它平台带进度下载,
    /// 完成后置 <see cref="UpdateReady" />,由关于页“重启并更新”按钮触发 <see cref="RestartToUpdateCommand" />。
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        if (!TryBeginUpdateOperation())
        {
            return;
        }
        try
        {
            // 已准备完成的包必须先安装或修复,再次检查不能覆盖它或清掉重启入口。
            if (ReadyUpdate is { } ready)
            {
                ShowReadyUpdate(ready.Version);
                return;
            }
            UpdateStatus = Strings.Get("SetAbout_Checking");
            bool hasUpdate;
            try
            {
                // 清理失败也要成为可观察的状态,不能流到命令的未观察异常通道。
                _updateService!.ClearUpdateError();
                hasUpdate = await _updateService.CheckForUpdateAsync();
            }
            catch
            {
                UpdateStatus = Strings.Get("SetAbout_UpdateCheckFailed");
                return;
            }
            if (!hasUpdate)
            {
                UpdateStatus = Strings.Get("SetAbout_UpToDate");
                return;
            }
            if (OperatingSystem.IsLinux())
            {
                // Linux 的 deb/rpm/AppImage 与便携包由用户自己安装,不探测安装目录可写性、也不原地换版。
                // 认得出当前的安装方式就直接给那一个安装包的下载地址(浏览器打开即开始下载),认不出就打开发布页。
                LinuxUpdateLink link = LinuxReleaseAsset.Resolve(
                    LinuxInstallProbe(), _updateService.AvailableUpdate, UpdateManifest.CurrentRid());
                string version = _updateService.AvailableVersion ?? string.Empty;
                UpdateStatus = link.AssetName is { } asset
                    ? Strings.Format("SetAbout_UpdateAvailableLinuxPackage", version, asset, link.Url.AbsoluteUri)
                    : Strings.Format("SetAbout_UpdateAvailableLinux", version, link.Url.AbsoluteUri);
                try
                {
                    if (UpdatePageOpener is { } open)
                    {
                        await open(link.Url);
                    }
                }
                catch (Exception ex)
                {
                    VelaShellLog.LogWarning("Could not open update release page: {Error}", ex.Message);
                }
                return;
            }
            if (!CanSelfUpdate)
            {
                UpdateStatus = Strings.Format("SetAbout_UpdateAvailableManual",
                    _updateService.AvailableVersion ?? string.Empty);
                return;
            }
            await DownloadUpdateWithProgressAsync(progress => _updateService.DownloadUpdateAsync(progress));
        }
        finally
        {
            EndUpdateOperation();
        }
    }

    /// <summary>下载日志中选定的发布清单;不重新检查、不修改更新通道,也不自动重启。</summary>
    public async Task UpdateFromReleaseAsync(UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!TryBeginUpdateOperation())
        {
            return;
        }
        try
        {
            if (ReadyUpdate is { } ready)
            {
                UpdateReady = true;
                if (IsSameUpdate(ready, manifest))
                {
                    ShowReadyUpdate(ready.Version);
                }
                else
                {
                    UpdateStatus = Strings.Get("ReleaseNotes_UpdateConflict");
                }
                return;
            }
            if (OperatingSystem.IsLinux() || !CanSelfUpdate)
            {
                UpdateStatus = Strings.Format("SetAbout_UpdateAvailableManual", manifest.Version);
                return;
            }
            await DownloadUpdateWithProgressAsync(progress => _updateService!.DownloadUpdateAsync(manifest, progress));
        }
        finally
        {
            EndUpdateOperation();
        }
    }

    /// <summary>
    /// 启动检查发现新版本之后的后台下载(设置 → 常规 → 自动下载更新)。走的就是关于页「检查更新」那条下载链路
    /// (断点续传、SHA-256 校验、停滞重连),而且占着同一个忙状态 —— 关于页开着时照样看得到进度、
    /// 「检查更新」按钮不会再起一份并发下载;下完同样出现「重启并更新」。
    /// </summary>
    /// <remarks>
    /// 不重启、不弹任何东西。失败只在关于页的状态行留一句说明,不报错、不发消息,下一次启动检查再试;
    /// 已经有就绪的包就直接认它,不再下载。别的更新操作正在进行(用户恰好在关于页点了检查)时什么也不做 ——
    /// 那一路自己会下载,这里再插一脚只会撞上「已有操作进行中」。
    /// </remarks>
    /// <returns>是否已有校验通过、可以重启换版的包。</returns>
    public async Task<bool> DownloadUpdateInBackgroundAsync()
    {
        if (IsUpdating || _updateService is null || UpdatesManagedByStore)
        {
            return ReadyUpdate is not null;
        }
        IsUpdating = true;
        try
        {
            if (ReadyUpdate is { } ready)
            {
                ShowReadyUpdate(ready.Version);
                return true;
            }
            // 启动检查选定的目标被别的检查清掉了,或者这台安装压根不能原地换版:没有可下的,安静地退出。
            if (OperatingSystem.IsLinux() || !CanSelfUpdate || _updateService.AvailableVersion is not { Length: > 0 } version)
            {
                return false;
            }
            await DownloadUpdateWithProgressAsync(
                progress => _updateService.DownloadUpdateAsync(progress),
                () => Strings.Format("SetAbout_AutoDownloadFailed", version));
            return ReadyUpdate is not null;
        }
        finally
        {
            EndUpdateOperation();
        }
    }

    private static bool IsSameUpdate(UpdateManifest left, UpdateManifest right) =>
        string.Equals(left.Version, right.Version, StringComparison.Ordinal)
        && string.Equals(left.Tag, right.Tag, StringComparison.Ordinal)
        && SameAsset(left.AssetForCurrentPlatform(), right.AssetForCurrentPlatform());

    private static bool SameAsset(UpdateAsset? left, UpdateAsset? right) =>
        left is not null
        && right is not null
        && string.Equals(left.Name, right.Name, StringComparison.Ordinal)
        && string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase)
        && left.Size == right.Size;

    private async Task DownloadUpdateWithProgressAsync(
        Func<IProgress<UpdateDownloadProgress>, Task> download, Func<string>? failureStatus = null)
    {
        failureStatus ??= static () => Strings.Get("SetAbout_DownloadFailed");
        try
        {
            UpdateDownloadTracker tracker = new();
            bool downloadEnded = false;

            // 下载期间的心跳。下载线程只在收到新字节时才汇报,网络一慢一卡就没有任何回调,
            // 界面会永远停在最后一个速度值上——分不清"慢"和"已经不动了"。定时 tick 一次,
            // 让速率归零、停滞时长长起来,停滞到超过 UpdateDownloadTracker.StallThreshold
            // 就换成带提示的文案。真断了由 UpdateService 的看门狗断开、按断点重连;重连用尽会抛出,
            // 落到下面的 catch 报下载失败,检查更新按钮随命令结束恢复可点。
            async Task HeartbeatAsync(CancellationToken cancellationToken)
            {
                using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(500));
                try
                {
                    while (await timer.WaitForNextTickAsync(cancellationToken) && !downloadEnded)
                    {
                        tracker.Tick();
                        UpdateStatus = FormatDownloadStatus(tracker);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 下载已收尾,心跳随之停止;状态文案由调用方接着写。
                }
            }

            UpdateStatus = FormatDownloadStatus(tracker);
            using CancellationTokenSource heartbeatStop = new();
            Task heartbeat = HeartbeatAsync(heartbeatStop.Token);
            // Progress 在 UI 线程创建,回调自动回到 UI 线程,可安全更新绑定属性。
            // 它是投递而非直呼:下载刚结束时还排在队列里的汇报,不能把「已就绪,可重启」
            // 那条状态又盖回「正在下载」。
            Progress<UpdateDownloadProgress> progress = new(p =>
            {
                if (!downloadEnded)
                {
                    tracker.Report(p);
                    UpdateStatus = FormatDownloadStatus(tracker);
                }
            });
            try
            {
                await download(progress);
            }
            finally
            {
                downloadEnded = true;
                await heartbeatStop.CancelAsync();
                await heartbeat;
            }
        }
        catch (Exception ex)
        {
            VelaShellLog.LogWarning("Update download failed: {Error}", ex.Message);
            UpdateStatus = failureStatus();
            return;
        }
        // 只认服务交出的就绪快照:下载正常返回却没有快照,就是什么也没下到,不能报「已就绪」。
        if (ReadyUpdate is { } ready)
        {
            ShowReadyUpdate(ready.Version);
        }
        else
        {
            UpdateStatus = failureStatus();
        }
    }

    /// <summary>
    /// 把下载进度拼成"百分比 · 已下载/总量 · 速率"的状态文本;停滞时改用停滞文案,
    /// 第一条汇报到达前显示"正在准备",总量未知时只报已下载字节。
    /// </summary>
    /// <param name="tracker">本次下载的进度快照器。</param>
    /// <returns>可直接显示的状态文本。</returns>
    internal static string FormatDownloadStatus(UpdateDownloadTracker tracker)
    {
        if (tracker.IsPreparing)
        {
            return Strings.Get("SetAbout_DownloadPreparing");
        }
        string downloaded = TransferItemViewModel.FormatBytes(tracker.BytesDownloaded);
        if (tracker.TotalBytes <= 0)
        {
            return tracker.IsStalled
                ? Strings.Format(
                    "SetAbout_DownloadStalledNoTotal",
                    downloaded,
                    TransferItemViewModel.FormatTimeRemaining(tracker.StalledFor))
                : Strings.Format(
                    "SetAbout_DownloadingSpeedNoTotal",
                    downloaded,
                    TransferItemViewModel.FormatSpeed(tracker.BytesPerSecond));
        }
        return tracker.IsStalled
            ? Strings.Format(
                "SetAbout_DownloadStalled",
                tracker.Percent,
                downloaded,
                TransferItemViewModel.FormatBytes(tracker.TotalBytes),
                TransferItemViewModel.FormatTimeRemaining(tracker.StalledFor))
            : Strings.Format(
                "SetAbout_DownloadingSpeed",
                tracker.Percent,
                downloaded,
                TransferItemViewModel.FormatBytes(tracker.TotalBytes),
                TransferItemViewModel.FormatSpeed(tracker.BytesPerSecond));
    }

    /// <summary>清除历史记录的状态提示文本。</summary>
    public string ClearHistoryStatus
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>导入/导出的结果回显(常规页“导入导出”行下方)。</summary>
    /// <remarks>
    /// 这两个动作以前全程无声:导出到哪儿了、导入成没成、文件坏没坏,一律看不见。
    /// 文本里<b>不放秘密值</b>,只说哪些设置需要重新填。
    /// </remarks>
    public string ImportExportStatus
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>外观页强调色色板(设计 ZAbb9)。</summary>
    public string[] AccentSwatches { get; } =
    ["#00D4AA", "#3498DB", "#9B59B6", "#E74C3C", "#F39C12", "#1ABC9C", "#E91E63"];

    /// <summary>
    /// 终端前景 / 背景 / 光标 / 选区四个取色器的色板:当前配色方案的 ANSI 16 色(标准 8 + 高亮 8)。
    /// 从方案自己的颜色里挑,改出来的前景、选区与这套方案是协调的。
    /// </summary>
    public IReadOnlyList<string> TerminalSchemeSwatches => [.. Appearance.AnsiNormal, .. Appearance.AnsiBright];

    // ———— 终端配色方案预设(§12.5) ————

    /// <summary>
    /// 方案下拉的条目:**首项是「跟随主题(配套方案名)」**,其后是全部内置方案,
    /// 当前主题的配套方案带“(默认)”后缀。随主题切换动态刷新。
    /// <para>
    /// 「跟随」必须是它自己的一项。老实现把它藏在带“(默认)”后缀的那个方案上 ——
    /// 于是「选中 Dracula」与「跟随主题」是同一个动作,在配套方案不是 Dracula 的主题上
    /// 选 Dracula 就毫无反应,选完还会跳回配套方案那一项。
    /// </para>
    /// </summary>
    public string[] AvailableColorSchemes
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = BuildSchemeNames(UiThemeCatalog.All[0]);

    /// <summary>下拉里「跟随主题」那一项的下标(恒为 0,其后才是内置方案)。</summary>
    private const int FollowThemeSchemeIndex = 0;

    /// <summary>程序化刷新选中项(主题切换/载入)时抑制“套用方案”写回,防止把跟随态钉死。</summary>
    private bool _suppressSchemeApply;

    /// <summary>“跟随系统”时以应用实际生效的主题变体解析,其余按选中的具名主题。</summary>
    private UiTheme ActiveUiTheme =>
        UiThemeCatalog.Resolve(
            Theme,
            Avalonia.Application.Current?.ActualThemeVariant
                != Avalonia.Styling.ThemeVariant.Light
        );

    private static string[] BuildSchemeNames(UiTheme theme) =>
        [
            Strings.Format("SetVm_FollowThemeScheme", theme.TerminalSchemeName),
            .. TerminalColorScheme.BuiltIn.Select(scheme =>
                scheme.Name == theme.TerminalSchemeName
                    ? $"{scheme.Name}{Strings.Get("SetVm_DefaultSuffix")}"
                    : scheme.Name
            ),
        ];

    /// <summary>
    /// 选择条目即写回 Appearance(保存后生效):首项 = 跟随主题(不产生任何覆盖),
    /// 其余 = 明确选定该方案(整套颜色写入,主题切换不再改变终端配色);
    /// -1 = 未选择(用户改过单色,与任何方案都不一致)。
    /// </summary>
    public int ColorSchemeIndex
    {
        get => _colorSchemeIndex;
        set
        {
            this.RaiseAndSetIfChanged(ref _colorSchemeIndex, value);
            if (_suppressSchemeApply || value < 0 || value > TerminalColorScheme.BuiltIn.Length)
            {
                return;
            }
            // 克隆后整体替换:引用变化才能保证 Appearance.X 路径绑定全部刷新。
            AppearanceOptions updated =
                JsonSerializer.Deserialize<AppearanceOptions>(JsonSerializer.Serialize(Appearance))
                ?? new AppearanceOptions();

            bool follow = value == FollowThemeSchemeIndex;
            updated.TerminalColorsFollowTheme = follow;
            // 跟随:把配套方案的色值一并写进去 —— 下面那几个色块与输入框显示的,
            // 就是屏幕上真正在用的颜色(它们不参与判定,判定只看上面那个标志)。
            (follow ? ActiveUiTheme.Terminal : TerminalColorScheme.BuiltIn[value - 1]).ApplyTo(updated);
            Appearance = updated;

            RefreshColorSchemeDisplay();
        }
    }

    /// <summary>跟随态下随主题切换重灌色块:切到 Nord,下面显示的就该是 Nord 的颜色。</summary>
    private void SyncFollowedSchemeColors()
    {
        if (!TerminalColorScheme.FollowsTheme(Appearance))
        {
            return;
        }
        AppearanceOptions updated =
            JsonSerializer.Deserialize<AppearanceOptions>(JsonSerializer.Serialize(Appearance))
            ?? new AppearanceOptions();
        updated.TerminalColorsFollowTheme = true;
        ActiveUiTheme.Terminal.ApplyTo(updated);
        Appearance = updated;
    }

    /// <summary>
    /// 重算方案下拉的条目与选中项:跟随态选中首项,显式方案按整套颜色反向匹配,
    /// 改过单色则显示“未选择”(-1)。
    /// </summary>
    private void RefreshColorSchemeDisplay()
    {
        UiTheme theme = ActiveUiTheme;
        int matched = Array.FindIndex(TerminalColorScheme.BuiltIn, s => s.Matches(Appearance));
        int desired = TerminalColorScheme.FollowsTheme(Appearance)
            ? FollowThemeSchemeIndex
            : matched < 0
                ? -1
                : matched + 1;
        _suppressSchemeApply = true;
        try
        {
            // 先换条目再定选中:ItemsSource 替换会让 ComboBox 短暂把 -1 写回来,抑制期内无害。
            AvailableColorSchemes = BuildSchemeNames(theme);
            _colorSchemeIndex = desired;
            this.RaisePropertyChanged(nameof(ColorSchemeIndex));
        }
        finally
        {
            _suppressSchemeApply = false;
        }
    }

    /// <summary>
    /// 快捷键页的完整分组,取自 <see cref="ShortcutCatalog" /> —— 该表是全应用快捷键的唯一事实来源,
    /// 与 velashell-docs 的快捷键参考同源。可自定义的那几条按暂存的改动(<see cref="Shortcuts" />)显示。
    /// 本属性保留全量,过滤后的展示用 <see cref="FilteredShortcutGroups" />。
    /// </summary>
    public ShortcutGroup[] ShortcutGroups { get; private set; } = ShortcutCatalog.Build();

    /// <summary>快捷键页当前显示的键位表:出厂表 + 暂存的改动。</summary>
    [AllowNull]
    public ShortcutKeymap StagedKeymap { get => field ??= new(Shortcuts.Overrides); private set; }

    /// <summary>是否有改过的键位(为 true 时显示「全部恢复默认」)。</summary>
    public bool HasCustomShortcuts => StagedKeymap.HasCustomizations;

    /// <summary>
    /// 按当前界面语言与暂存改动整表重建分组(换语言、载入设置时)。折叠态挂在分组对象上,按稳定 id 搬到新表,
    /// 否则切一次语言、开一次设置就把用户收起来的分组全打开了。
    /// </summary>
    private void RebuildShortcutGroups()
    {
        Dictionary<string, bool> expansion = ShortcutGroups.ToDictionary(
            group => group.Id,
            group => group.IsExpanded,
            StringComparer.Ordinal
        );
        StagedKeymap = null;
        ShortcutGroups = ShortcutCatalog.Build(StagedKeymap);
        foreach (ShortcutGroup group in ShortcutGroups)
        {
            group.IsExpanded = expansion.GetValueOrDefault(group.Id, true);
        }
        this.RaisePropertyChanged(nameof(ShortcutGroups));
        this.RaisePropertyChanged(nameof(HasCustomShortcuts));
        // 分组重建后过滤结果指向旧数组,必须跟着重算,否则快捷键页停在旧语言。
        RefreshShortcutView();
    }

    /// <summary>可自定义键位的全部行。</summary>
    private IEnumerable<ShortcutItem> EditableShortcutItems =>
        ShortcutCatalog.Flatten(ShortcutGroups).Where(item => item.IsEditable);

    /// <summary>开始给这一行录键:同一时间只有一行在录,别的行收起录键框与待确认的替换。</summary>
    public void BeginShortcutRecording(ShortcutItem item)
    {
        if (!item.IsEditable)
        {
            return;
        }
        foreach (ShortcutItem other in EditableShortcutItems)
        {
            ClearShortcutFeedback(other);
        }
        item.IsRecording = true;
    }

    /// <summary>放弃录键(Esc、录键框失焦、点「取消」)。</summary>
    [SuppressMessage("Performance", "CA1822:将成员标记为 static",
        Justification = "视图经视图模型实例调用,与同组的改键操作保持同一个入口。")]
    public void CancelShortcutRecording(ShortcutItem item) => ClearShortcutFeedback(item);

    /// <summary>
    /// 录到一个手势。带不带修饰键、是不是固定键位当场判定,不合格就留在录键状态并说明原因;
    /// 已经绑给别的动作时先问一句,确认替换才改(<see cref="ConfirmShortcutReplace" />)。
    /// </summary>
    public void ApplyRecordedShortcut(ShortcutItem item, Avalonia.Input.KeyGesture gesture)
    {
        if (item.BindingId is not { } id)
        {
            return;
        }
        ShortcutKeymap keymap = StagedKeymap;
        ShortcutCheck check = ShortcutGestures.Check(gesture, keymap.IsMacOS);
        switch (check.Rejection)
        {
            case ShortcutRejection.NeedsModifier:
                item.Message = Strings.Get("Sc_ErrNeedsModifier");
                return;
            case ShortcutRejection.Reserved:
                item.Message = Strings.Format("Sc_ErrReserved", Strings.Get(check.ReservedLabelKey!));
                return;
        }
        ClearShortcutFeedback(item);
        if (keymap.GestureFor(id) is { } current && ShortcutGestures.AreSame(current, gesture))
        {
            return;
        }
        if (keymap.Owner(gesture) is { } owner && owner.Id != id)
        {
            item.PendingGesture = ShortcutGestures.ToStorage(gesture);
            item.Message = Strings.Format(
                "Sc_Conflict", ShortcutGestures.Display(gesture, keymap.IsMacOS), owner.Label);
            return;
        }
        Dictionary<string, string> next = new(Shortcuts.Overrides, StringComparer.Ordinal);
        PutShortcut(next, id, gesture);
        CommitShortcuts(next);
    }

    /// <summary>确认替换:手势改给这一行,原来占着它的那一条变为解绑。</summary>
    public void ConfirmShortcutReplace(ShortcutItem item)
    {
        if (item.BindingId is not { } id
            || !ShortcutGestures.TryParse(item.PendingGesture, out Avalonia.Input.KeyGesture? gesture))
        {
            ClearShortcutFeedback(item);
            return;
        }
        Dictionary<string, string> next = new(Shortcuts.Overrides, StringComparer.Ordinal);
        if (StagedKeymap.Owner(gesture) is { } owner && owner.Id != id)
        {
            next[owner.Id] = string.Empty;
        }
        PutShortcut(next, id, gesture);
        ClearShortcutFeedback(item);
        CommitShortcuts(next);
    }

    /// <summary>解绑:这一按不再触发任何动作,原样交给终端。</summary>
    public void UnbindShortcut(ShortcutItem item)
    {
        if (item.BindingId is not { } id)
        {
            return;
        }
        ClearShortcutFeedback(item);
        Dictionary<string, string> next = new(Shortcuts.Overrides, StringComparer.Ordinal) { [id] = string.Empty };
        CommitShortcuts(next);
    }

    /// <summary>
    /// 恢复出厂键位。出厂键位眼下被别的改动占着时,与录键撞车一样先问一句,而不是悄悄恢复成「未绑定」。
    /// </summary>
    public void ResetShortcut(ShortcutItem item)
    {
        if (item.BindingId is not { } id || ShortcutBindings.Find(id) is not { } binding)
        {
            return;
        }
        ClearShortcutFeedback(item);
        if (StagedKeymap.Owner(binding.Default) is { } owner && owner.Id != id)
        {
            item.PendingGesture = ShortcutGestures.ToStorage(binding.Default);
            item.Message = Strings.Format(
                "Sc_Conflict", ShortcutGestures.Display(binding.Default, StagedKeymap.IsMacOS), owner.Label);
            return;
        }
        Dictionary<string, string> next = new(Shortcuts.Overrides, StringComparer.Ordinal);
        next.Remove(id);
        CommitShortcuts(next);
    }

    /// <summary>全部恢复出厂键位。</summary>
    public void ResetAllShortcuts()
    {
        foreach (ShortcutItem item in EditableShortcutItems)
        {
            ClearShortcutFeedback(item);
        }
        CommitShortcuts([with(StringComparer.Ordinal)]);
    }

    /// <summary>写入一条改动;与出厂键位相同就等于没改,不留记录。</summary>
    private static void PutShortcut(Dictionary<string, string> overrides, string id, Avalonia.Input.KeyGesture gesture)
    {
        if (ShortcutBindings.Find(id) is { } binding && ShortcutGestures.AreSame(binding.Default, gesture))
        {
            overrides.Remove(id);
        }
        else
        {
            overrides[id] = ShortcutGestures.ToStorage(gesture);
        }
    }

    /// <summary>换上新的改动表,原地刷新每一行可自定义键位(不重建分组,焦点与滚动位置不丢)。</summary>
    private void CommitShortcuts(Dictionary<string, string> overrides)
    {
        Shortcuts.Overrides = overrides;
        StagedKeymap = null;
        ShortcutKeymap keymap = StagedKeymap;
        foreach (ShortcutItem item in EditableShortcutItems)
        {
            item.Refresh(keymap);
        }
        this.RaisePropertyChanged(nameof(HasCustomShortcuts));
        if (_shortcutSearchActive)
        {
            RefreshShortcutView();
        }
    }

    private static void ClearShortcutFeedback(ShortcutItem item)
    {
        item.IsRecording = false;
        item.Message = null;
        item.PendingGesture = null;
    }

    /// <summary>
    /// 快捷键页的搜索词:同时匹配动作名、键位与生效条件备注(见 <see cref="ShortcutItem.SearchText" />)。
    /// 空串等于不过滤。
    /// </summary>
    public string ShortcutFilter
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RefreshShortcutView();
        }
    } = string.Empty;

    /// <summary>
    /// 按 <see cref="ShortcutFilter" /> 过滤后的分组;整组条目都被滤掉时该组不出现。
    /// 元素与 <see cref="ShortcutGroups" /> 是同一批分组对象(折叠态挂在对象上,
    /// 因此过滤前后不会丢),被滤掉的条目由各分组的 <see cref="ShortcutGroup.FilteredItems" /> 表达。
    /// 首次访问时尚未搜索过,直接就是全量表。
    /// </summary>
    public ShortcutGroup[] FilteredShortcutGroups
    {
        get => field ??= ShortcutGroups;
        private set;
    }

    /// <summary>过滤后是否还有条目(为 false 时页面显示「没有匹配的快捷键」)。</summary>
    public bool HasShortcutMatches => FilteredShortcutGroups.Length > 0;

    /// <summary>页脚计数文案:未过滤时是总数,过滤后是命中数。</summary>
    public string ShortcutCountText =>
        Strings.Format("Sc_Count", FilteredShortcutGroups.Sum(group => group.FilteredItems.Count));

    /// <summary>macOS 上终端内另有一组固定的 Command 键位的说明(见 KeyboardShortcutService)。</summary>
    [SuppressMessage("Performance", "CA1822:将成员标记为 static", Justification = "<挂起>")]
    public string ShortcutMacNote => Strings.Get("Sc_MacNote");

    /// <summary>搜索期间被临时强制展开的分组,其原折叠态暂存于此,搜索清空后原样还回去。</summary>
    private readonly Dictionary<string, bool> _shortcutExpansionBeforeSearch = [with(StringComparer.Ordinal)];

    private bool _shortcutSearchActive;

    /// <summary>
    /// 重算过滤结果与其派生文案;换语言与改搜索词都经这里。
    /// 折叠态的处理与快捷命令面板一致:搜索命中的分组临时强制展开(否则搜到了却看不见),
    /// 搜索清空时把用户原来的折叠态还回去 —— 搜一次不该把人手动收起来的分组全打开。
    /// </summary>
    private void RefreshShortcutView()
    {
        string query = ShortcutFilter.Trim();
        bool active = query.Length > 0;
        if (active && !_shortcutSearchActive)
        {
            _shortcutExpansionBeforeSearch.Clear();
            foreach (ShortcutGroup group in ShortcutGroups)
            {
                _shortcutExpansionBeforeSearch[group.Id] = group.IsExpanded;
            }
        }
        else if (!active && _shortcutSearchActive)
        {
            foreach (ShortcutGroup group in ShortcutGroups)
            {
                group.IsExpanded = _shortcutExpansionBeforeSearch.GetValueOrDefault(group.Id, true);
            }
            _shortcutExpansionBeforeSearch.Clear();
        }
        _shortcutSearchActive = active;

        List<ShortcutGroup> visible = [];
        foreach (ShortcutGroup group in ShortcutGroups)
        {
            group.FilteredItems.Clear();
            foreach (ShortcutItem item in group.Items)
            {
                if (!active || item.SearchText.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                {
                    group.FilteredItems.Add(item);
                }
            }
            if (group.FilteredItems.Count == 0)
            {
                continue;
            }
            if (active)
            {
                group.IsExpanded = true;
            }
            visible.Add(group);
        }
        FilteredShortcutGroups = [.. visible];
        this.RaisePropertyChanged(nameof(FilteredShortcutGroups));
        this.RaisePropertyChanged(nameof(HasShortcutMatches));
        this.RaisePropertyChanged(nameof(ShortcutCountText));
    }

    // ———— 下拉的索引映射(POCO 字符串 ↔ ComboBox SelectedIndex) ————

    /// <summary>主题下拉选中项与 <see cref="Theme" /> 字符串(主题 Id)之间的索引映射。</summary>
    public int ThemeIndex
    {
        get => Math.Max(0, Array.IndexOf(AvailableThemes, Theme));
        set
        {
            // -1 是 ComboBox 在换语言重建条目那一下清空的选中项,不是用户选了哪套主题 ——
            // 当它是「回到默认主题」的话,切一次语言主题就被换掉了
            if (value < 0)
            {
                return;
            }
            Theme = value < AvailableThemes.Length ? AvailableThemes[value] : UiThemeCatalog.All[0].Id;
            this.RaisePropertyChanged();
        }
    }

    /// <summary>语言下拉选中项与 <see cref="Language" /> 之间的索引映射。</summary>
    public int LanguageIndex
    {
        get => Math.Max(0, Array.IndexOf(AvailableLanguages, Language));
        set
        {
            if (value >= 0 && value < AvailableLanguages.Length)
            {
                Language = AvailableLanguages[value];
            }
            this.RaisePropertyChanged();
        }
    }

    /// <summary>更新通道下拉选中项与 <see cref="GeneralOptions.UpdateChannel" /> 之间的索引映射。</summary>
    public int UpdateChannelIndex
    {
        get => General.UpdateChannel == "preview" ? 1 : 0;
        set
        {
            General.UpdateChannel = value == 1 ? "preview" : "stable";
            this.RaisePropertyChanged();
        }
    }

    /// <summary>光标样式下拉选中项与 <see cref="TerminalBehaviorOptions.CursorStyle" /> 之间的索引映射。</summary>
    public int CursorStyleIndex
    {
        get =>
            TerminalBehavior.CursorStyle switch
            {
                "block" => 1,
                "underline" => 2,
                _ => 0,
            };
        set
        {
            TerminalBehavior.CursorStyle = value switch
            {
                1 => "block",
                2 => "underline",
                _ => "bar",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>响铃模式下拉选中项与 <see cref="TerminalBehaviorOptions.BellMode" /> 之间的索引映射。</summary>
    public int BellModeIndex
    {
        get =>
            TerminalBehavior.BellMode switch
            {
                "none" => 1,
                "visual" => 2,
                _ => 0,
            };
        set
        {
            TerminalBehavior.BellMode = value switch
            {
                1 => "none",
                2 => "visual",
                _ => "system",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>
    /// macOS「Option 键作 Meta 键」下拉与 <see cref="TerminalBehaviorOptions.MacOptionKey" /> 之间的索引映射,
    /// 下拉项顺序与 <see cref="MacOptionKeyMode" /> 一致。
    /// </summary>
    public int MacOptionKeyIndex
    {
        get => (int)MacOptionKey.Parse(TerminalBehavior.MacOptionKey);
        set
        {
            TerminalBehavior.MacOptionKey = MacOptionKey.ToStorage(
                Enum.IsDefined((MacOptionKeyMode)value) ? (MacOptionKeyMode)value : MacOptionKey.Default);
            this.RaisePropertyChanged();
        }
    }

    /// <summary>只在 macOS 上显示「Option 键作 Meta 键」:别的平台 Alt 一律作 Meta。</summary>
    public bool IsMacOSHost { get; } = OperatingSystem.IsMacOS();

    /// <summary>
    /// 「设置 → 终端 → 本地终端」的默认 Shell 下拉:首项「自动」(空 Id),其后是本机探测到的 shell。
    /// 一个 shell 都没探测到时只有「自动」一项,整节由 <see cref="HasLocalShells" /> 隐藏。
    /// </summary>
    public IReadOnlyList<LocalShellChoice> AvailableLocalShells { get; } =
    [
        new(string.Empty, Strings.Get("SetTerm_DefaultLocalShellAuto")),
        .. LocalShellCatalog.DetectShells().Select(s => new LocalShellChoice(s.Id, s.Name)),
    ];

    /// <summary>本机探测到至少一种本地 shell 时才显示「本地终端」分节。</summary>
    public bool HasLocalShells => AvailableLocalShells.Count > 1;

    /// <summary>
    /// 「启动目录」的说明分两句:Windows 支持 <c>%环境变量%</c>、列的是 PowerShell / CMD / Git Bash;
    /// Linux / macOS 没有 <c>%…%</c>,说的是所有本地 shell。两句各用 <c>loc:Localize</c> 绑定,切换界面语言时随之更新。
    /// </summary>
    public bool IsWindowsHost { get; } = OperatingSystem.IsWindows();

    /// <summary>本机装有 WSL 时才显示「WSL 启动目录」。</summary>
    public bool HasWsl => AvailableLocalShells.Any(c => c.Id == "wsl");

    /// <summary>
    /// 本机能以管理员身份打开本地终端时才显示那个开关(#854):商店版、策略禁用、VelaShell 本身已是管理员、
    /// 宿主缺失、或者没有可信位置里的 PowerShell / CMD 时,开关没有意义,整行不出现。
    /// </summary>
    public bool HasElevatedLocalShells { get; } =
        OperatingSystem.IsWindows()
        && LocalShellCatalog.ElevatedAvailability() == ElevatedShellAvailability.Available
        && LocalShellCatalog.ElevatedVariants(LocalShellCatalog.DetectShells()).Count > 0;

    /// <summary>默认本地 Shell 下拉选中项与 <see cref="TerminalBehaviorOptions.DefaultLocalShellId" /> 之间的映射。</summary>
    /// <remarks>配置里的 Id 本机没装(比如从别的机器同步来)时显示为「自动」,但不改写配置,换回那台机器仍然生效。</remarks>
    public LocalShellChoice? SelectedLocalShell
    {
        get =>
            AvailableLocalShells.FirstOrDefault(c =>
                string.Equals(c.Id, TerminalBehavior.DefaultLocalShellId, StringComparison.OrdinalIgnoreCase))
            ?? AvailableLocalShells[0];
        set
        {
            if (value is null || ReferenceEquals(value, SelectedLocalShell))
            {
                return;
            }
            TerminalBehavior.DefaultLocalShellId = value.Id;
            this.RaisePropertyChanged();
        }
    }

    /// <summary>标签栏「+」动作下拉(0 = 新建连接,1 = 打开默认本地终端)与 <see cref="TerminalBehaviorOptions.TabPlusAction" /> 的映射。</summary>
    public int TabPlusActionIndex
    {
        get => TerminalBehavior.TabPlusAction == TabPlusActions.LocalShell ? 1 : 0;
        set
        {
            TerminalBehavior.TabPlusAction = value == 1 ? TabPlusActions.LocalShell : TabPlusActions.Connection;
            this.RaisePropertyChanged();
        }
    }

    /// <summary>冲突策略下拉选中项与 <see cref="TransferOptions.ConflictPolicy" /> 之间的索引映射。</summary>
    public int ConflictPolicyIndex
    {
        get =>
            Transfer.ConflictPolicy switch
            {
                "overwrite" => 1,
                "skip" => 2,
                "rename" => 3,
                _ => 0,
            };
        set
        {
            Transfer.ConflictPolicy = value switch
            {
                1 => "overwrite",
                2 => "skip",
                3 => "rename",
                _ => "ask",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>“双击远端文件”下拉选中项与 <see cref="TransferOptions.DoubleClickAction" /> 之间的索引映射。</summary>
    public int DoubleClickActionIndex
    {
        get =>
            Transfer.DoubleClickAction switch
            {
                "builtin" => 1,
                "editor" => 2,
                _ => 0,
            };
        set
        {
            Transfer.DoubleClickAction = value switch
            {
                1 => "builtin",
                2 => "editor",
                _ => "system",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>代理类型下拉选中项与 <see cref="ProxyOptions.Type" /> 之间的索引映射。</summary>
    public int ProxyTypeIndex
    {
        get =>
            Proxy.Type switch
            {
                "system" => 1,
                "http" => 2,
                "socks5" => 3,
                "https" => 4,
                _ => 0,
            };
        set
        {
            Proxy.Type = value switch
            {
                1 => "system",
                2 => "http",
                3 => "socks5",
                4 => "https",
                _ => "none",
            };
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsProxyEditable));
        }
    }

    /// <summary>代理连接参数(主机/端口/凭据/DNS)是否可编辑:仅 http / https / socks5 类型开放。</summary>
    public bool IsProxyEditable => Proxy.Type is "http" or "https" or "socks5";

    /// <summary>标签栏位置下拉选中项与 <see cref="AppearanceOptions.TabBarPosition" /> 之间的索引映射。</summary>
    public int TabBarPositionIndex
    {
        get =>
            Appearance.TabBarPosition switch
            {
                "bottom" => 1,
                "left" => 2,
                "right" => 3,
                _ => 0,
            };
        set
        {
            Appearance.TabBarPosition = value switch
            {
                1 => "bottom",
                2 => "left",
                3 => "right",
                _ => "top",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>侧栏位置下拉选中项与 <see cref="AppearanceOptions.SidebarPosition" /> 之间的索引映射。</summary>
    public int SidebarPositionIndex
    {
        get => Appearance.SidebarPosition == "right" ? 1 : 0;
        set
        {
            Appearance.SidebarPosition = value == 1 ? "right" : "left";
            this.RaisePropertyChanged();
        }
    }

    /// <summary>启动窗口状态下拉选中项与 <see cref="AppearanceOptions.StartupWindowState" /> 之间的索引映射。</summary>
    public int WindowStateIndex
    {
        get =>
            Appearance.StartupWindowState switch
            {
                "maximized" => 1,
                "default" => 2,
                _ => 0,
            };
        set
        {
            Appearance.StartupWindowState = value switch
            {
                1 => "maximized",
                2 => "default",
                _ => "remember",
            };
            this.RaisePropertyChanged();
        }
    }

    /// <summary>
    /// 启动画面样式下拉选中项与 <see cref="AppearanceOptions.SplashStyle" /> 之间的索引映射
    /// (顺序即 <see cref="SplashStyles.All" />:经典在前,「不显示」置末)。
    /// </summary>
    public int SplashStyleIndex
    {
        get => Math.Max(0, SplashStyles.All.ToList().IndexOf(SplashStyles.Normalize(Appearance.SplashStyle)));
        set
        {
            // -1 是换语言重建条目时 ComboBox 清空的选中项,不是用户的选择(同 ThemeIndex)。
            if (value < 0)
            {
                return;
            }
            Appearance.SplashStyle = value < SplashStyles.All.Count ? SplashStyles.All[value] : SplashStyles.Classic;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(ShowSplashPreview));
        }
    }

    /// <summary>选了「不显示」时收起预览。</summary>
    public bool ShowSplashPreview => SplashStyles.Normalize(Appearance.SplashStyle) != SplashStyles.None;

    /// <summary>启动画面目前只在 Windows 上有(macOS / Linux 的桌面本身就有启动反馈),其余平台不出现这一项。</summary>
    public static bool IsSplashScreenSupported => OperatingSystem.IsWindows();

    /// <summary>保存/取消后由窗口关闭。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>文件夹选择器直接改写 Transfer POCO 后,通知绑定刷新。</summary>
    public void RaisePropertyChangedForTransfer() => this.RaisePropertyChanged(nameof(Transfer));

    /// <summary>文件夹选择器直接改写 TerminalBehavior POCO 后,通知绑定刷新。</summary>
    public void RaisePropertyChangedForTerminalBehavior() => this.RaisePropertyChanged(nameof(TerminalBehavior));

    /// <summary>常规页“清除历史记录”:清空 SonnetDB 连接历史。</summary>
    private async Task ClearHistoryAsync()
    {
        if (_recentConnections is null)
        {
            return;
        }
        try
        {
            await _recentConnections.ClearAsync();
            ClearHistoryStatus = Strings.Get("Msg_HistoryCleared");
        }
        catch (Exception ex)
        {
            ClearHistoryStatus = Strings.Format("Msg_ClearFailed", ex.Message);
        }
    }

    /// <summary>
    /// 设置导出为 JSON 文本(常规页「导出」):只含勾选的分类,<b>机密字段一律不出现在导出里</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 导出文件的用途是备份、换机迁移、贴给别人排查 —— 三种用途都会让它离开本机。
    /// 最早这里直接序列化整份 <see cref="AppSettings" />,代理密码就跟着走了;后来抹掉了密码,
    /// 却还是整份带着代理的地址账号、告警 Webhook 地址(本身就是令牌)与外部拉起的信任目标。
    /// 现在按分类挑(<see cref="SettingsCategories" />),哪些字段不写由 <see cref="SettingsTransfer" /> 统一定。
    /// 抹的是副本,内存里的设置不动。
    /// </para>
    /// <para>
    /// 导出的是<b>设置页上此刻的样子</b>(含没保存的改动)。以前导出的是上次载入的那份,
    /// 分组选项因为是直绑的对象而带着改动、根级字段(语言、主题、字号……)却没有 —— 一份文件两种口径。
    /// </para>
    /// </remarks>
    /// <param name="categoryIds">要导出的分类(<see cref="SettingsCategory.Id" />)。</param>
    /// <returns>JSON 文本。</returns>
    public string BuildExportJson(IEnumerable<string> categoryIds)
    {
        var current = new AppSettings();
        WriteViewModelTo(current);
        return SettingsTransfer.Export(current, categoryIds, DateTime.UtcNow);
    }

    /// <summary>解析待导入的文件内容(常规页「导入」的第一步);不是设置文件时为 null,现有设置不动。</summary>
    /// <param name="json">文件内容。</param>
    /// <returns>文件里带着哪些分类,或 null。</returns>
    public static SettingsImportFile? ParseImport(string json) => SettingsTransfer.Parse(json);

    /// <summary>
    /// 把导入文件里勾选的分类应用到设置页(常规页「导入」的第二步):只覆盖这几类,其余保持设置页上的样子;
    /// 与以前一样只进设置页,点「保存」才落盘。
    /// </summary>
    /// <param name="file"><see cref="ParseImport" /> 的结果。</param>
    /// <param name="categoryIds">要覆盖的分类。</param>
    /// <returns>覆盖了哪些、有没有机密要重填。</returns>
    public SettingsImportOutcome ApplyImport(SettingsImportFile file, IEnumerable<string> categoryIds)
    {
        ArgumentNullException.ThrowIfNull(file);
        var current = new AppSettings();
        WriteViewModelTo(current);
        SettingsImportMerge merge = SettingsTransfer.Merge(current, file, categoryIds);
        _loaded = merge.Settings;
        ApplyToViewModel(merge.Settings);
        PreviewCurrent();
        return new SettingsImportOutcome(merge.Applied, merge.ProxyPasswordMissing, merge.WebhookUrlMissing);
    }

    private async Task LoadAsync()
    {
        _loaded = await _settingsService.GetSettingsAsync();
        _ = MasterPasswordSettings.RefreshAsync();

        // 外观即时预览的基线:未保存关闭时回滚到这份快照。
        _baseline = JsonClone(_loaded);
        _saved = false;
        _previewed = false;
        // 已信任主机的地址脱敏每次打开设置都回到默认隐藏(不持久化,防截图泄露)。
        MaskKnownHostAddresses = true;

        // 关于页贡献者头像:后台拉取,失败保留首字母占位,不阻塞设置载入。
        foreach (ContributorViewModel contributor in Contributors)
        {
            _ = contributor.LoadAvatarAsync();
        }

        if (Sync is not null)
        {
            await Sync.LoadAsync();
        }

        // 必须先填充密钥名列表再回填设置:“默认认证密钥”下拉是
        // SelectedItem TwoWay 绑定,ItemsSource 为空时回填值匹配不到会被
        // ComboBox 强制清成 null 并写回模型,已保存的选择就此丢失。
        await SshKeys.RefreshAsync();
        ApplyToViewModel(_loaded);
        this.RaisePropertyChanged(nameof(Keys)); // 列表就位后重新评估选中项
        await RefreshKnownHostsAsync();
        await HostTrust.RefreshAsync();
        await SharedCredentials.RefreshAsync();
        await OutputRules.RefreshTargetsAsync();
        if (Snippets is not null)
        {
            await Snippets.LoadAsync();
        }
    }

    private async Task RefreshKnownHostsAsync()
    {
        if (_hostKeyService is null)
        {
            return;
        }
        try
        {
            List<KnownHost> hosts = await _hostKeyService.GetKnownHostsAsync();
            KnownHosts.Clear();
            // 先置可见再入列:IsVisible=false 期间灌进 ItemsControl 的行会占住布局高度却
            // 画不出来。列表限高滚动后这条尤其致命——表现为“有滚动条但内容一片空白”。
            HasKnownHosts = hosts.Count > 0;
            foreach (
                KnownHost host in hosts
                    .OrderBy(h => h.Host, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(h => h.Port)
            )
            {
                KnownHosts.Add(host);
            }
        }
        catch
        {
            // 列表加载失败不阻塞设置页其余功能。
        }
        HasKnownHosts = KnownHosts.Count > 0;
    }

    private async Task RemoveKnownHostAsync(KnownHost host)
    {
        if (_hostKeyService is null)
        {
            return;
        }
        try
        {
            // 一台主机的每种密钥类型各是一行,删的是这一行的那一种。
            await _hostKeyService.RemoveKnownHostAsync(host.Host, host.Port, host.KeyType);
            KnownHosts.Remove(host);
        }
        catch
        {
            // 删除失败保持列表现状。
        }
        HasKnownHosts = KnownHosts.Count > 0;
    }

    private void ApplyToViewModel(AppSettings settings)
    {
        // 批量回填不逐项触发预览;结束后恢复(调用方需要预览时显式 PreviewCurrent)。
        _suppressPreview = true;
        Language = settings.Language;
        Theme = settings.Theme;
        AccentColor = settings.AccentColor;
        TerminalFont = settings.TerminalFont;
        TerminalFontSize = settings.TerminalFontSize;
        ScrollbackLines = settings.ScrollbackLines;
        DefaultPort = settings.DefaultPort;
        TerminalType = settings.TerminalType;
        TerminalEncoding = settings.TerminalEncoding;
        General = settings.General;
        Appearance = settings.Appearance;
        TerminalBehavior = settings.TerminalBehavior;
        OutputRules.Load(settings.TerminalBehavior.OutputRules);
        Transfer = settings.Transfer;
        Security = settings.Security;
        Keys = settings.Keys;
        Proxy = settings.Proxy;
        Notifications = settings.Notifications;
        XServer = settings.XServer;
        Shortcuts = settings.Shortcuts;
        RebuildShortcutGroups();
        RefreshTrustedLaunchTargets();
        RefreshXServerDetection();

        // 配色方案下拉:重算“(默认)”标注与选中项(出厂值折射到当前主题默认方案;
        // 显式方案反向匹配;改过单色显示“未选择”)。
        RefreshColorSchemeDisplay();

        // 分组对象整体替换后,派生的下拉索引一并刷新。
        this.RaisePropertyChanged(nameof(ThemeIndex));
        this.RaisePropertyChanged(nameof(LanguageIndex));
        this.RaisePropertyChanged(nameof(UpdateChannelIndex));
        this.RaisePropertyChanged(nameof(CursorStyleIndex));
        this.RaisePropertyChanged(nameof(BellModeIndex));
        this.RaisePropertyChanged(nameof(MacOptionKeyIndex));
        this.RaisePropertyChanged(nameof(SelectedLocalShell));
        this.RaisePropertyChanged(nameof(TabPlusActionIndex));
        this.RaisePropertyChanged(nameof(ConflictPolicyIndex));
        this.RaisePropertyChanged(nameof(DoubleClickActionIndex));
        this.RaisePropertyChanged(nameof(TabBarPositionIndex));
        this.RaisePropertyChanged(nameof(SidebarPositionIndex));
        this.RaisePropertyChanged(nameof(WindowStateIndex));
        this.RaisePropertyChanged(nameof(SplashStyleIndex));
        this.RaisePropertyChanged(nameof(ShowSplashPreview));
        this.RaisePropertyChanged(nameof(ProxyTypeIndex));
        this.RaisePropertyChanged(nameof(IsProxyEditable));
        this.RaisePropertyChanged(nameof(XServerDisplayNumberIndex));
        this.RaisePropertyChanged(nameof(XServerWindowModeIndex));
        this.RaisePropertyChanged(nameof(XServerKeyboardLayoutIndex));
        this.RaisePropertyChanged(nameof(XServerKeyboardModelIndex));
        _suppressPreview = false;
    }

    /// <summary>恢复默认(常规页按钮):所有设置回到出厂值,外观即时预览,保存后落盘。</summary>
    private void ResetToDefaults()
    {
        _loaded = new();
        ApplyToViewModel(_loaded);
        PreviewCurrent();
    }

    // ———— 外观即时预览实现 ————

    /// <summary>主题/强调色即时生效(IThemeService 本就是应用即生效,保存前调用即预览)。</summary>
    private void PreviewThemeLive()
    {
        if (_suppressPreview)
        {
            return;
        }
        _previewed = true;
        _themeService.SetTheme(Theme);
        try
        {
            _themeService.SetAccent(AccentColor);
        }
        catch (ArgumentException)
        {
            /* 非法色值:保持现状 */
        }
    }

    private ProxyOptions? _hookedProxy;

    /// <summary>Proxy.Type 被直接改动时,同步派生的下拉索引与「参数可编辑」标志。</summary>
    private void OnProxyItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProxyOptions.Type))
        {
            this.RaisePropertyChanged(nameof(ProxyTypeIndex));
            this.RaisePropertyChanged(nameof(IsProxyEditable));
        }
    }

    /// <summary>跟踪当前 Appearance 对象的单项修改(POCO 直绑,靠其 INPC 感知)。</summary>
    private void HookAppearance(AppearanceOptions? appearance)
    {
        _hookedAppearance?.PropertyChanged -= OnAppearanceItemChanged;
        _hookedAppearance = appearance;
        appearance?.PropertyChanged += OnAppearanceItemChanged;
    }

    private Avalonia.Threading.DispatcherTimer? _previewDebounce;

    /// <summary>用户能逐色改的四项(ANSI 16 色在设置页上是只读色块)。</summary>
    private static readonly string[] TerminalColorProperties =
    [
        nameof(AppearanceOptions.TerminalForeground),
        nameof(AppearanceOptions.TerminalBackground),
        nameof(AppearanceOptions.CursorColor),
        nameof(AppearanceOptions.SelectionColor),
    ];

    private void OnAppearanceItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 在跟随态下手改某一个颜色 = 用户要自己定配色了:就此脱离跟随,否则这次修改
        // 不会产生任何覆盖,输入框里改完了终端却一动不动。
        // (套用方案走的是"克隆 → 改 → 整体替换"那条路,改的是尚未挂钩的新对象,不会走到这里。)
        // 判定不能反过来问 FollowsTheme:事件到达时新色值**已经**写进去了,
        // 而老配置(标志为 null)的跟随与否恰恰是按色值推断的 —— 一改就自己翻成了"不跟随",
        // 于是这里永远看不到"改之前在跟随"这个事实。直接置标志,幂等。
        if (!_suppressPreview
            && e.PropertyName is { } changed
            && Array.IndexOf(TerminalColorProperties, changed) >= 0)
        {
            Appearance.TerminalColorsFollowTheme = false;
            RefreshColorSchemeDisplay();
        }
        if (e.PropertyName is nameof(AppearanceOptions.AnsiNormal) or nameof(AppearanceOptions.AnsiBright))
        {
            this.RaisePropertyChanged(nameof(TerminalSchemeSwatches));
            OutputRules.RebuildPalette();
        }
        if (e.PropertyName == nameof(AppearanceOptions.WindowOpacityPercent))
        {
            if (_suppressPreview || _previewService is null)
            {
                return;
            }
            _previewed = true;
            _previewService.PreviewWindowOpacity(Appearance.WindowOpacityPercent);
            return;
        }
        // 背景图/终端背景不透明度走即时通道:与窗口不透明度同理,绕过防抖 JSON 快照,拖动线性平滑,
        // 且不触发背景图重新解码(否则每帧读盘,滑杆卡顿、数值跳变)。
        if (e.PropertyName is nameof(AppearanceOptions.BackgroundImageOpacity)
            or nameof(AppearanceOptions.ContentBackgroundOpacity))
        {
            if (_suppressPreview || _previewService is null)
            {
                return;
            }
            _previewed = true;
            _previewService.PreviewBackgroundOpacity(
                Appearance.BackgroundImageOpacity, Appearance.ContentBackgroundOpacity);
            return;
        }
        SchedulePreviewBroadcast();
    }

    /// <summary>
    /// 合并外观单项修改的预览广播到 50ms 尾沿:拖动滑杆时 INPC 每次微调都来一发,
    /// 而每次广播要做两次全量 JSON 克隆(<see cref="BroadcastPreview" />),
    /// 不合并会在 UI 线程形成序列化风暴,拖动明显掉帧。
    /// </summary>
    private void SchedulePreviewBroadcast()
    {
        if (_suppressPreview || _previewService is null)
        {
            return;
        }
        if (_previewDebounce is null)
        {
            _previewDebounce = new() { Interval = TimeSpan.FromMilliseconds(50) };
            _previewDebounce.Tick += (_, _) =>
            {
                _previewDebounce.Stop();
                BroadcastPreview();
            };
        }
        _previewDebounce.Stop();
        _previewDebounce.Start();
    }

    /// <summary>
    /// 广播外观预览快照:以基线为底、仅叠加外观相关字段,
    /// 避免把其他设置页未保存的改动一并预览出去。
    /// </summary>
    private void BroadcastPreview()
    {
        if (_suppressPreview || _previewService is null)
        {
            return;
        }
        _previewed = true;
        AppSettings snapshot = JsonClone(_baseline);
        snapshot.Theme = Theme;
        snapshot.AccentColor = AccentColor;
        snapshot.Appearance = JsonClone(Appearance);
        _previewService.Preview(snapshot);
    }

    private void PreviewCurrent()
    {
        PreviewThemeLive();
        BroadcastPreview();
    }

    /// <summary>窗口以任意方式关闭时由视图调用:未保存而预览过 → 回滚到打开时的基线。</summary>
    public void NotifyClosed()
    {
        _previewDebounce?.Stop();
        if (_saved || !_previewed)
        {
            return;
        }
        _previewed = false;
        _themeService.SetTheme(_baseline.Theme);
        try
        {
            _themeService.SetAccent(_baseline.AccentColor);
        }
        catch (ArgumentException ex)
        {
            // 基线里的强调色解析不了(手改过配置文件、或是更早版本写进去的格式)。
            // 回滚预览时不该因此炸掉:保持当前强调色即可,但要留痕 ——
            // 否则用户会看到"取消设置之后强调色没回去"而完全无从查起。
            SettingsViewModelLog.LogWarning("回滚强调色失败,保持当前值:{Error}", ex.Message);
        }
        _previewService?.Preview(_baseline);
    }

    private static T JsonClone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    /// <summary>把设置页上此刻的值写进 <paramref name="target" />(保存与导出共用这一份口径)。</summary>
    /// <remarks>分组选项是直绑的对象,写进去的是同一个实例;根级字段从视图模型回写。</remarks>
    private void WriteViewModelTo(AppSettings target)
    {
        target.Language = Language;
        target.Theme = Theme;
        target.AccentColor = AccentColor;
        target.TerminalFont = TerminalFont;
        target.TerminalFontSize = TerminalFontSize;
        target.ScrollbackLines = ScrollbackLines;
        target.DefaultPort = DefaultPort;
        target.TerminalType = TerminalType;
        target.TerminalEncoding = TerminalEncoding;
        target.General = General;
        target.Appearance = Appearance;
        target.TerminalBehavior = TerminalBehavior;
        // 规则表由输出规则页单独编辑(列表是副本),写回时整表替换。
        target.TerminalBehavior.OutputRules = OutputRules.ToModels();
        target.Transfer = Transfer;
        target.Security = Security;
        target.Keys = Keys;
        target.Proxy = Proxy;
        target.Notifications = Notifications;
        target.XServer = XServer;
        target.Shortcuts = Shortcuts;
    }

    private async Task SaveAsync()
    {
        WriteViewModelTo(_loaded);
        // 语言先于落盘切换:落盘触发的 SettingsSaved 会把设置重新下发到已打开的终端,
        // 其中行号栏右键菜单等文案是下发时现取的 —— 晚一步换语言,它们就停在旧语言。
        _localizationService?.SetLanguage(Language);
        await _settingsService.SaveSettingsAsync(_loaded);

        // 即时生效 —— 主题、强调色与语言均无需重启即可应用(#2/#3/#4)。
        _themeService.SetTheme(Theme);
        try
        {
            _themeService.SetAccent(AccentColor);
        }
        catch (ArgumentException)
        {
            /* 非法十六进制:保留原先值 */
        }

        // 已保存:外观预览转正,窗口关闭时不再回滚;基线同步到已保存状态。
        _saved = true;
        _baseline = JsonClone(_loaded);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
