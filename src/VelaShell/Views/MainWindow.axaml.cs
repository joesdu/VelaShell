using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReactiveUI.Primitives;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
using VelaShell.Core.Diagnostics;
using VelaShell.Core.Import;
using VelaShell.Core.Layouts;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Processes;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Docking;
using VelaShell.Docking.Controls;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Infrastructure.Plugins;
using VelaShell.PluginSdk;
using VelaShell.Presentation.Services;
using VelaShell.Presentation.ViewModels;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.Services.ZModem;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>应用主窗口:自绘无边框标题栏、侧边栏与终端主区的宿主,统筹连接、设置、会话恢复与关闭链路。</summary>
public partial class MainWindow : Window
{
    private static readonly ILogger ConnectLog = AppLog.For("Connect");
    private static readonly ILogger CredLog = AppLog.For("Cred");
    private static readonly ILogger SecretsLog = AppLog.For("Secrets");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    /// <summary>任务管理器窗口尺寸在文档存储里的键。</summary>
    private const string ProcessManagerLayoutKey = "processManager";

    /// <summary>链路追踪窗口尺寸在文档存储里的键。</summary>
    private const string TraceRouteLayoutKey = "traceRoute";

    /// <summary>资源监视窗口尺寸在文档存储里的键。</summary>
    private const string ResourceMonitorLayoutKey = "resourceMonitor";

    /// <summary>插件管理窗口尺寸与位置在文档存储里的键。</summary>
    private const string PluginManagerLayoutKey = "pluginManager";

    /// <summary>「管理布局模板」窗口尺寸与位置在文档存储里的键。</summary>
    private const string LayoutTemplatesLayoutKey = "layoutTemplates";

    /// <summary>同步输入频道管理窗口尺寸与位置在文档存储里的键。</summary>
    private const string ChannelManagerLayoutKey = "channelManager";

    /// <summary>开着(或正在读布局、还没 Show)的「管理布局模板」窗口;读布局那一下之间连点两次也只开一扇。</summary>
    private LayoutTemplatesWindow? _layoutTemplatesWindow;

    /// <summary>命令历史窗口尺寸与位置在文档存储里的键。</summary>
    private const string CommandHistoryLayoutKey = "commandHistory";

    /// <summary>开着(或正在读布局、还没 Show)的命令历史窗口;全程至多一扇。</summary>
    private CommandHistoryWindow? _commandHistoryWindow;

    /// <summary>每个会话至多一扇任务管理器窗口,按会话标识去重。</summary>
    private readonly Dictionary<Guid, ProcessManagerView> _processManagers = [];

    /// <summary>每个会话至多一扇资源监视窗口,按会话标识去重。</summary>
    private readonly Dictionary<Guid, ResourceMonitorWindow> _resourceMonitors = [];

    /// <summary>每个追踪目标至多一扇窗口,按目标主机去重。</summary>
    private readonly Dictionary<string, TraceRouteWindow> _traceWindows = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>连接信息窗口尺寸在文档存储里的键。</summary>
    private const string ConnectionInfoLayoutKey = "connectionInfo";

    /// <summary>每个标签至多一扇连接信息窗口,按标签去重(重连之后还是同一个标签、同一扇窗)。</summary>
    private readonly Dictionary<TerminalTabViewModel, SshConnectionInfoWindow> _connectionInfoWindows = [];

    /// <summary>会话健康巡检窗口尺寸与位置在文档存储里的键。</summary>
    private const string HealthCheckLayoutKey = "healthCheck";

    /// <summary>开着的会话健康巡检窗口(全程至多一扇)。</summary>
    private SessionHealthCheckWindow? _healthCheckWindow;

    /// <summary>同步输入频道管理窗口;每个主窗口至多一扇,可从全局或频道入口复用。</summary>
    private ChannelManagerWindow? _channelManagerWindow;

    private IDisposable? _fileBrowserVisibilitySub;
    private IDisposable? _sidebarCollapsedSub;
    private bool _forceClose;
    private bool _confirmationInProgress;
    private bool _standaloneSftpShutdownInProgress;
    private bool _standaloneSftpShutdownComplete;
    private bool _openedInitialized;
    private bool _startupAppearanceApplied;

    /// <summary>
    /// 自绘缩放抓取区:普通状态按下即进入原生缩放;最大化时与 macOS 上整层隐藏(由 <see cref="WindowChrome" /> 管)。
    /// 只认左键:BeginResizeDrag 在 Win32 上是伪造一条 WM_NCLBUTTONDOWN 进系统 sizing 模态
    /// 循环,而该循环只在左键弹起时退出。用右/中键起手会让循环永远等不到那次弹起,
    /// 表现为松开按键后窗口仍一直跟着光标改尺寸(#116)。标题栏拖动同此守卫。
    /// </summary>
    private void ResizeEdge_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (WindowState == WindowState.Normal && sender is Border { Tag: string tag } && Enum.TryParse(tag, out WindowEdge edge)
        )
        {
            BeginResizeDrag(edge, e);
        }
    }

    /// <summary>响应窗口属性变化:最小化时暂停状态栏采样。</summary>
    /// <remarks>自绘缩放抓取区的显隐(最大化 / 全屏时让位)由 <see cref="WindowChrome" /> 跟着窗口状态管。</remarks>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // 最小化(含隐入托盘)时暂停状态栏的 SSH 探测与周期 ICMP,恢复时重启。
        if (change.Property == WindowStateProperty && DataContext is MainWindowViewModel vm)
        {
            vm.StatusMetrics.SetSuspended(WindowState == WindowState.Minimized);
        }
    }

    /// <summary>
    /// 窗口失焦即把状态栏采样降到 10 秒一次,重新聚焦时恢复设置值。
    /// </summary>
    /// <remarks>
    /// 与最小化时的"暂停"是两回事:最小化是完全看不到,直接停;失焦只是没在看,
    /// 慢一点就好 —— 切回来时状态栏不该是一片空白。每次采样对远端都是一次
    /// fork/exec + 一条 SSH 通道的建立与拆除,降频是实打实的省。
    /// </remarks>
    private void HookFocusThrottling()
    {
        Activated += (_, _) => (DataContext as MainWindowViewModel)?.StatusMetrics.SetReduced(false);
        Deactivated += (_, _) => (DataContext as MainWindowViewModel)?.StatusMetrics.SetReduced(true);
    }

    /// <summary>
    /// 面板重新打开时恢复的文件区高度(§6 拖拽放大)。默认 360
    /// = 侧边栏最近连接块(320) + 底栏(40),使文件区顶部分隔条
    /// 与侧边栏的树/最近连接分隔条处于同一水平线上。
    /// </summary>
    private double _lastFileRowHeight = 360;

    /// <summary>折叠态侧栏的图标细条宽度(与 SidebarView 的 CollapsedRail 一致)。</summary>
    private const double SidebarRailWidth = 40;

    /// <summary>展开态侧栏的最小宽度,与 MainWindow.axaml 的 ColumnDefinition 保持一致。</summary>
    private const double SidebarMinWidth = 180;

    /// <summary>
    /// 侧栏展开时的宽度。**必须存在字段里**:折叠后列宽是 40,此时若去设置里切换
    /// 侧栏左右位置,ApplySidebarPosition 从列上读到的就是 40,展开回来会缩成细条。
    /// </summary>
    private double _lastSidebarWidth = 260;

    private bool _sidebarCollapsed;

    /// <summary>侧栏折叠/展开的动画时长与缓动:沿用停靠区的 0:0:0.18 + CubicEaseOut(DockGroupControl)。</summary>
    private static readonly TimeSpan SidebarAnimationDuration = TimeSpan.FromMilliseconds(180);

    private static readonly Easing SidebarAnimationEasing = new CubicEaseOut();

    private DispatcherTimer? _sidebarAnimation;

    /// <summary>
    /// 侧栏动画是否已启用。启动阶段回填持久化的折叠态必须是瞬时的 ——
    /// 否则窗口刚出来就自己收一下,像是卡了一帧,而不是用户要的那个过渡。
    /// </summary>
    private bool _sidebarAnimationsEnabled;

    private AppSettings? _settings;

    private ISettingsService? _settingsService;

    /// <summary>「记住上次」的位置、尺寸与最大化,关闭时回写(#529)。</summary>
    private readonly MainWindowPlacement _placement;
    private bool _sidebarOnRight;

    // 注意:窗口的 DataContext 必须在构造之后(在 App 的对象初始化器中)再赋值:
    // 若过早设置,子视图的编译期绑定(x:DataType = 各自 VM)会在 InitializeComponent 期间
    // 短暂看到继承来的 MainWindowViewModel,从而在各自本地 DataContext 绑定接管前
    // 喷出一连串 InvalidCastException 绑定错误。
    // 代价是 Layout 仍为空时 DockControl 主题绑定($self.Layout.* 带 FallbackValue)会
    // 输出少量良性的“Value is null”消息——这点噪声尚可接受。
    /// <summary>创建主窗口,挂接侧边栏事件、文件浏览可见性联动与窗口打开回调(Windows 下额外注册贴靠布局钩子)。</summary>
    public MainWindow()
    {
        InitializeComponent();
        // 要赶在 App 套用启动时窗口状态之前挂上,才看得到那一次最大化。
        _placement = new MainWindowPlacement(this);
        // macOS 换成系统外框(红绿灯、圆角与阴影);其余平台保持自绘无边框,外观不变。
        // 抓取区交给它:最大化 / 全屏时让位,macOS 上由系统提供边缘缩放。
        WindowChrome.Apply(this, WindowChromeKind.Main, this.FindControl<Panel>("ResizeGrips"));
        if (this.FindControl<SidebarView>("SidebarHost") is { } sidebar)
        {
            sidebar.OpenConnectionProfileRequested += OnOpenConnectionProfileRequested;
            sidebar.RecentConnectRequested += OnSidebarRecentConnectRequested;
            sidebar.SettingsRequested += (_, _) => _ = OpenSettingsAsync();
            sidebar.PluginsRequested += (_, _) => OpenPluginManager();
            sidebar.ImportSessionsRequested += (_, _) => _ = OpenSessionImportDialogAsync();
            sidebar.ChannelManagerRequested += (_, _) => OpenChannelManager();
        }
        // 标签条上的「+」:停靠层只报是哪一格,在那一格里走 Ctrl+T 同一条新建逻辑。
        if (this.FindControl<DockWorkspaceControl>("DockHost") is { } dockHost)
        {
            dockHost.NewTabRequested += pane => (DataContext as MainWindowViewModel)?.OpenNewTabInPane(pane);
            // 「+」旁边的「▾」:本机有本地 shell(Windows)才接,没接时停靠层不显示它。
            if (LocalShellCatalog.DetectShells().Count > 0)
            {
                dockHost.NewTabMenuRequested += ShowNewTabMenu;
            }
        }
        DataContextChanged += (_, _) =>
        {
            HookFileBrowserVisibility();
            HookSidebarCollapsed();
            RestoreAiRegion();
            UpdateAiRegionSize();
            ApplyKeymap(_keymapService?.Current ?? ShortcutKeymap.Default);
            HookLockScreen();
            HookTabRename();
        };
        ContentAreaGrid.SizeChanged += (_, _) => UpdateAiRegionSize();
        SidebarHost.SizeChanged += (_, _) => UpdateAiRegionSize();
        // 全局键位按当前键位表登记(设置 → 快捷键可改键、解绑),设置保存后整表重建。
        _keymapService = ShortcutKeymapService.Resolve();
        if (_keymapService is { } keymapService)
        {
            void OnKeymapChanged(ShortcutKeymap keymap) => RunOnUiThread(() => ApplyKeymap(keymap));
            keymapService.Changed += OnKeymapChanged;
            Closed += (_, _) => keymapService.Changed -= OnKeymapChanged;
        }
        // 窗格移焦(Alt+方向)必须走隧道阶段的**有条件**拦截,不能进 Window.KeyBindings:
        // 后者由 KeyboardDevice 在路由事件分发之前无条件匹配,一旦登记就永远从终端手里抢走 ——
        // 而 Alt+方向在 zsh(向前/向后一个词)与 fish 里都是有人绑的。这里只在确实分屏时吃掉。
        AddHandler(KeyDownEvent, OnPaneNavigationKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnZoomImeFallbackKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        HookFocusThrottling();
        // 主题(暗/亮)切换时,按新主题色重建背景令牌覆盖画刷。否则之前设的覆盖仍持旧主题色、
        // 一直 shadow 掉换主题后的令牌值,导致终端/SFTP/侧栏等背景停在旧色,须再动一次滑杆才同步。
        ActualThemeVariantChanged += (_, _) =>
            ApplyBackgroundOpacities(_lastImageOpacity, _lastContentOpacity);
        Opened += OnWindowOpened;
        Closed += (_, _) => _channelManagerWindow?.Close();
        Opened += (_, _) =>
            Win32WindowChrome.Attach(
                this,
                () => TitleBar?.MaximizeButtonControl,
                hover => TitleBar?.SetMaximizeNcHover(hover),
                () => TitleBar?.ToggleMaximize()
            );
    }

    /// <summary>
    /// 在窗口第一次显示前应用启动外观。启动设置已经由 <see cref="App" /> 读取，
    /// 因此不应等到 <c>Opened</c> 后再异步套用；否则首帧会先用默认透明度、背景和侧栏位置
    /// 绘制，随后又整窗重排一次，表现为启动闪烁。
    /// </summary>
    internal void ApplyStartupAppearance(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        ApplyWindowAppearance(settings);
        RestoreAiRegion();
        _startupAppearanceApplied = true;
    }

    private void RestoreAiRegion()
    {
        if (DataContext is MainWindowViewModel vm && _settings is { } settings)
            vm.AiAssistant.Restore(settings.Appearance.AiPanelWidth, settings.Appearance.AiPanelPinned);
    }

    private void UpdateAiRegionSize()
    {
        if (DataContext is MainWindowViewModel vm)
        {
            double width = ContentAreaGrid.Bounds.Width;
            // 固定时保留主区 400px 和两条 5px 分隔;浮层只扣除边条与抓取区。
            vm.AiAssistant.SetAvailableWidth(width - SidebarHost.Bounds.Width - 410,
                Math.Max(0, width - AiAssistantRegionViewModel.RailWidth - 5));
        }
    }

    // ---- 原生窗口效果 ----------------------------------------------------------
    // 自绘窗体的 DWM 框架语义(阴影、Win11 圆角、最大化动画、贴靠布局面板)统一由
    // Win32WindowChrome 负责,任务管理器等其他自绘窗体共用同一套,外观才一致。

    private TitleBarView? TitleBar => this.FindControl<TitleBarView>("TitleBarHost");

    /// <summary>
    /// 随 FileBrowser.IsVisible 切换折叠/展开文件区行。WhenAnyValue
    /// 直接跟踪 FileBrowser 属性本身,因此每个标签重绑定时会自动重新订阅。
    /// </summary>
    private void HookFileBrowserVisibility()
    {
        _fileBrowserVisibilitySub?.Dispose();
        _fileBrowserVisibilitySub = null;
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }
        _fileBrowserVisibilitySub = vm.WhenAnyValue(x => x.FileBrowser.IsVisible)
            .Subscribe(visible => Dispatcher.UIThread.Post(() => SetFileRowsVisible(visible)));
    }

    private void SetFileRowsVisible(bool visible)
    {
        if (this.FindControl<Grid>("MainAreaGrid") is not { RowDefinitions.Count: >= 3 } grid)
        {
            return;
        }
        RowDefinition splitterRow = grid.RowDefinitions[1];
        RowDefinition fileRow = grid.RowDefinitions[2];
        if (visible)
        {
            splitterRow.Height = new(5);
            fileRow.MinHeight = 120;
            fileRow.Height = new(Math.Max(_lastFileRowHeight, 120));
        }
        else
        {
            // 记住用户拖出的高度,以便重新打开时恢复。
            if (fileRow.Height is { IsAbsolute: true, Value: > 0 })
            {
                _lastFileRowHeight = fileRow.Height.Value;
            }
            fileRow.MinHeight = 0;
            fileRow.Height = new(0);
            splitterRow.Height = new(0);
        }
    }

    /// <summary>
    /// 随 Sidebar.IsCollapsed 收放侧栏列宽。与 <see cref="HookFileBrowserVisibility" /> 同一套写法:
    /// WhenAnyValue 跟踪 Sidebar 属性本身,侧栏视图模型整体替换时会自动重新订阅。
    /// </summary>
    private void HookSidebarCollapsed()
    {
        _sidebarCollapsedSub?.Dispose();
        _sidebarCollapsedSub = null;
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }
        _sidebarCollapsedSub = vm.WhenAnyValue(x => x.Sidebar.IsCollapsed)
            .Subscribe(collapsed => Dispatcher.UIThread.Post(() => SetSidebarCollapsed(collapsed)));
    }

    /// <summary>
    /// 把侧栏列在「展开宽度」与「40px 图标细条」之间切换,并连带收起拖拽条 ——
    /// 细条没有可调的宽度,留着分隔条只会让人拖出一个既不是细条也不是侧栏的中间态。
    /// 侧栏里显示哪一副面孔由 SidebarView 自己按同一个状态位决定。
    /// </summary>
    private void SetSidebarCollapsed(bool collapsed)
    {
        if (
            this.FindControl<SidebarView>("SidebarHost") is not { Parent: Grid contentGrid }
            || contentGrid.ColumnDefinitions.Count < 3
        )
        {
            return;
        }
        _sidebarCollapsed = collapsed;
        ColumnDefinitions cols = contentGrid.ColumnDefinitions;
        ColumnDefinition sidebarCol = cols[_sidebarOnRight ? 2 : 0];
        if (collapsed)
        {
            // 记住用户拖出来的宽度,以便展开时恢复(与文件区 _lastFileRowHeight 同一处置)。
            if (sidebarCol.Width is { IsAbsolute: true } width && width.Value >= SidebarMinWidth)
            {
                _lastSidebarWidth = width.Value;
            }
        }

        // 动画途中列宽会一路低于 MinWidth(180),约束不摘掉就会被顶回去、动画走不动;
        // 分隔条则在整个过程中收起 —— 半途中的中间宽度不是一个能拖的状态。
        // 展开落定后由 FinishSidebarCollapse 把两者装回去。
        sidebarCol.MinWidth = 0;
        cols[1].Width = new(0);
        SidebarSplitterLine.IsVisible = false;
        SidebarSplitter.IsVisible = false;

        double target = collapsed ? SidebarRailWidth : _lastSidebarWidth;
        if (!_sidebarAnimationsEnabled)
        {
            StopSidebarAnimation();
            sidebarCol.Width = new(target);
            FinishSidebarCollapse(cols, sidebarCol, collapsed);
            return;
        }

        // 起点取当前实际宽度,连点折叠/展开时从半路接着走,不会先跳回端点再动。
        double from = sidebarCol.ActualWidth > 0
            ? sidebarCol.ActualWidth
            : (collapsed ? _lastSidebarWidth : SidebarRailWidth);
        AnimateSidebarWidth(sidebarCol, from, target,
                            () => FinishSidebarCollapse(cols, sidebarCol, collapsed));
    }

    /// <summary>动画落定后的收尾:只有展开态才重新装上宽度下限与可拖拽的分隔条。</summary>
    private void FinishSidebarCollapse(ColumnDefinitions cols, ColumnDefinition sidebarCol, bool collapsed)
    {
        if (collapsed)
        {
            return;
        }
        sidebarCol.MinWidth = SidebarMinWidth;
        cols[1].Width = new(5);
        SidebarSplitterLine.IsVisible = true;
        SidebarSplitter.IsVisible = true;
    }

    /// <summary>
    /// 把侧栏列宽从 <paramref name="from" /> 推到 <paramref name="to" />。
    /// </summary>
    /// <remarks>
    /// 自己按帧推而不是挂 Transitions:列宽是 <see cref="GridLength" />,而 ColumnDefinition
    /// 并非 Animatable,套不上过渡。但时长与缓动直接复用停靠区那套(DockGroupControl 的
    /// <c>0:0:0.18</c> + <c>CubicEaseOut</c>),整个应用的动效口径仍然只有一份。
    /// 注意这期间终端会随列宽逐帧 reflow —— 与用户拖动分隔条完全同一条路径(终端有意不对
    /// resize 做防抖,见 VelaTerminalControl.ApplyGrid 的注释),故负载与一次快速拖拽相当。
    /// </remarks>
    private void AnimateSidebarWidth(ColumnDefinition column, double from, double to, Action onCompleted)
    {
        StopSidebarAnimation();
        if (Math.Abs(to - from) < 1)
        {
            column.Width = new(to);
            onCompleted();
            return;
        }
        long startedAt = Stopwatch.GetTimestamp();
        DispatcherTimer timer = new(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        timer.Tick += (_, _) =>
        {
            double progress = Math.Clamp(
                Stopwatch.GetElapsedTime(startedAt) / SidebarAnimationDuration, 0, 1);
            column.Width = new(from + ((to - from) * SidebarAnimationEasing.Ease(progress)));
            if (progress < 1)
            {
                return;
            }
            // DispatcherTimer 被调度器强引用,不停表会一直唤醒本窗口(同 TerminalTabView 的处置)。
            timer.Stop();
            if (ReferenceEquals(_sidebarAnimation, timer))
            {
                _sidebarAnimation = null;
            }
            column.Width = new(to);
            onCompleted();
        };
        _sidebarAnimation = timer;
        timer.Start();
    }

    private void StopSidebarAnimation()
    {
        _sidebarAnimation?.Stop();
        _sidebarAnimation = null;
    }

    private void OnWindowOpened(object? sender, EventArgs e) => FireAndForget.Run(async () =>
    {
        // Avalonia 的 Window 每次 Show() 都会重发 Opened(Hide() 清 _shown,再 Show 即再触发)。
        // 开启“关闭时最小化到托盘”后,从托盘重新显示走的正是 Show(),若在此重复接线,
        // tree.ConnectRequested 等订阅会逐次累积 —— 双击连接便按重开次数成倍连接(重开 N 次连 N 个)。
        // 事件接线与会话初始化只应在窗口生命周期内做一次,故此处早退幂等。
        if (_openedInitialized)
        {
            return;
        }
        _openedInitialized = true;
        StartupTrace.Mark("WindowOpened");
        // 真·首帧:Background 优先级排在 Render 之后,所以这个回调跑到时窗口已经画过一次。
        // 打完点就把整份时间线写进诊断日志 —— 之后的会话恢复是异步的,不算冷启动。
        Dispatcher.UIThread.Post(() =>
        {
            StartupTrace.Mark("FirstFrame");
            StartupTrace.WriteSummaryOnce();
            // 让路的那几件事在这里开闸(当前是插件运行时的启动激活,见 App 里的 StartAsync 调用)。
            // 放在打点之后:信号一响等待方就会开始装载程序集,那笔开销不该算进首帧。
            FirstFrameSignal.Signal();
        }, DispatcherPriority.Background);
        // 启动期的侧栏状态回填(设置/AppState 异步读回来的折叠态)不做动画,过了这一阵才开闸。
        // 用定时器而不是接在某个初始化步骤之后:回填是视图模型那边异步完成的,这里等不到确切时机,
        // 而"启动后短暂静默"本身就是这道闸要表达的全部意思。
        DispatcherTimer.RunOnce(() => _sidebarAnimationsEnabled = true, TimeSpan.FromSeconds(1));
        if (DataContext is MainWindowViewModel vm)
        {
            vm.TerminalSearchRequested += OnTerminalSearchRequested;
            vm.SharedPasswordFillRequested += OnSharedPasswordFillRequested;
            vm.TerminalFocusRequested += (_, _) => FocusActiveTerminal(vm);
            // 关闭已连接标签前的确认对话框由视图提供 —— VM 不认识窗口。
            vm.CloseConfirmer = (title, body) => MessageDialog.ConfirmAsync(
                this, title, body, Strings.Get("Main_CloseTabConfirmAction"),
                Strings.Cancel, MessageDialogKind.Warning, danger: true);
            // 停 X Server 会断开所有会话的 X 程序:有程序连着时先确认,说清会断几个。
            vm.XServer.ConfirmStopAsync = clients => MessageDialog.ConfirmAsync(
                this, Strings.Get("XServer_StopConfirmTitle"), Strings.Format("XServer_StopConfirmMessage", clients),
                Strings.Get("XServer_Stop"), Strings.Cancel, MessageDialogKind.Warning, danger: true);
            // 新建连接整条流程(弹框 → 保存 → 连接):标签条的「+」要等它走完,所以交出去的是能等的那一个。
            vm.NewConnectionDialog = () => OpenProfileDialogAsync(null);
            vm.SettingsRequested += (_, _) => _ = OpenSettingsAsync();
            vm.SettingsSectionRequested += (_, section) => _ = OpenSettingsAsync(section);
            vm.ExternalUrlRequested += (_, url) => _ = OpenExternalUrlAsync(url);
            vm.InteractiveAuthenticator = PromptCredentialsAsync;
            // FTPS 与插件协议的 TLS 端点共用同一套「先拒绝 → 提示 → 记指纹后重连」的信任流程,
            // 因此也共用同一个对话框;两者的异常类型不同,这里各接一个薄适配。
            vm.FtpCertificateTrustPrompt = (profile, certificate) => PromptCertificateTrustAsync(
                profile.Host, certificate.Subject, certificate.Issuer,
                certificate.ExpiresOn, certificate.Thumbprint, certificate.PolicyErrors);
            vm.PluginCertificateTrustPrompt = (profile, certificate) => PromptCertificateTrustAsync(
                profile.Host, certificate.Subject, certificate.Issuer,
                certificate.ExpiresOn, certificate.Thumbprint, certificate.PolicyErrors);
            // 文档型连接(SFTP / FTP / S3 / Redis…)连不上时没有标签页可以承载失败提示,
            // 由窗口弹一扇框 —— 否则点了"连接"之后屏幕上什么都不会发生。
            vm.ConnectionFailureReporter = ReportConnectionFailureAsync;
            // 插件提议一条连接(如 Redis 插件从 SSH 会话里探到一个实例):
            // 打开宿主自己的「新建连接」对话框并预填。**插件不能自己写会话库** ——
            // 那是用户数据、凭据也在里面;它只能提议,由用户过一眼再按保存。
            if (Application.Current is App proposalApp
                && proposalApp.Services?.GetService<Infrastructure.Plugins.Protocols.PluginProtocolRegistry>()
                    is { } proposalRegistry)
            {
                proposalRegistry.ConnectionProposalHandler = ProposeConnectionAsync;
            }
            vm.MultilinePasteConfirmer = ConfirmMultilinePasteAsync;
            vm.ZModemDownloadFolderPicker = PromptForZModemDownloadFolderAsync;
            vm.ZModemUploadFilePicker = PromptForZModemUploadFilesAsync;
            vm.QuickCommandVariablePrompt = (name, template, initial) => QuickCommandVariablesPrompt.ShowAsync(this, name, template, initial);
            vm.QuickCommandMultilineConfirmer = ConfirmQuickCommandMultilineAsync;
            vm.CommandRerunConfirmer = ConfirmCommandRerunMultilineAsync;
            // 失败覆盖层上的「放开这几个算法并重连」:会降低那条连接的安全性,先点名再问一句。
            vm.AllowAlgorithmsConfirmer = (title, body) => MessageDialog.ConfirmAsync(
                this, title, body, Strings.Get("SshAlgoFix_ConfirmAction"), kind: MessageDialogKind.Warning);
            // 消息中心重传外部编辑草稿:远端在这之后被改过、不在了、说不准时先问,不静默覆盖。Esc / 关闭 = 不传。
            vm.RemoteEditDraftConfirmer = (title, body, confirmText) => MessageDialog.ConfirmAsync(
                this, title, body, confirmText, kind: MessageDialogKind.Warning);
            vm.ExportBufferRequested += (_, _) => _ = ExportTerminalBufferAsync(vm);
            // 工具菜单“连接诊断”:对当前标签的配置打开诊断中心(设计 RGXg1)。
            vm.DiagnosticsRequested += profile =>
                Dispatcher.UIThread.Post(() => _ = OpenDiagnosticsDialogAsync(profile));
            // 标题栏“任务管理器”:每个会话最多一扇窗,非模态。
            vm.ProcessManagerRequested += (sessionId, label) =>
                Dispatcher.UIThread.Post(() => _ = OpenProcessManagerAsync(sessionId, label));

            vm.ResourceMonitorRequested += (sessionId, label) =>
                Dispatcher.UIThread.Post(() => _ = OpenResourceMonitorAsync(sessionId, label));
            // 布局模板:标题栏下拉与命令面板发起的存 / 改名 / 删除以本窗口为属主弹框;
            // 管理窗口开着时它传自己的那份(见 LayoutTemplatesWindow)。
            vm.LayoutTemplates.Dialogs = new LayoutTemplateDialogs(this);
            vm.LayoutTemplates.ManagerRequested += () =>
                Dispatcher.UIThread.Post(() => FireAndForget.Run(() => ShowLayoutTemplatesWindowAsync(vm.LayoutTemplates)));
            // 命令面板「命令历史」/ Ctrl+Shift+H:非模态,全程至多一扇。
            vm.CommandHistoryRequested += () =>
                Dispatcher.UIThread.Post(() => FireAndForget.Run(() => ShowCommandHistoryWindowAsync(vm)));
            // 标题栏 / 状态栏 / 命令面板「AI / MCP 实时命令监视器」:非模态,全程至多一扇。
            vm.CommandMonitorRequested += () =>
                Dispatcher.UIThread.Post(() => FireAndForget.Run(() => ShowCommandMonitorWindowAsync(vm)));
            // 标题栏"链路追踪":每个目标最多一扇窗,非模态。
            vm.TraceRouteRequested += (host, label) =>
                Dispatcher.UIThread.Post(() => _ = OpenTraceRouteAsync(vm, host, label));
            // 标签右键 / 命令面板"连接信息":每个标签最多一扇窗,非模态。
            vm.ConnectionInfoRequested += tab =>
                Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenConnectionInfoAsync(vm, tab)));
            // 命令面板「会话健康巡检(全部连接)」;资源管理器的分组 / 多选菜单在下面接,落到同一扇窗。
            vm.HealthCheckRequested += profiles =>
                Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles)));

            // 资源管理器树:右键连接/双击连接 + 右键编辑。
            if (vm.Sidebar.SessionTree is { } tree)
            {
                tree.ConnectRequested += profile =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => vm.TryConnectProfileAsync(profile)));
                tree.EditRequested += profile =>
                    Dispatcher.UIThread.Post(() => _ = OpenProfileDialogAsync(profile));

                // 打开 SFTP:先连接(已连接则新开标签),随后展开文件浏览面板。
                tree.OpenSftpRequested += profile =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => vm.OpenSftpForProfileAsync(profile)));

                // Ctrl 双选两条连接后的「在双栏 SFTP 中打开」:两台远端并排,先选的在左。
                // 能不能进双栏由宿主判断(插件协议要问注册表,树自己问不到)。
                tree.DualSftpFilter = vm.CanOpenInDualSftp;
                tree.OpenDualSftpRequested += (left, right) =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => vm.OpenDualSftpDocumentAsync(left, right)));

                // 端口转发:打开隧道管理面板并预选该服务器(全局非模态,见 fuXS7);
                // 无需先建立终端会话,面板会在创建隧道时后台自动连接。
                tree.PortForwardRequested += profile =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => { vm.OpenTunnelPanel(profile); return Task.CompletedTask; }));

                // 连接诊断:对选中的配置打开诊断中心(设计 RGXg1)。
                tree.DiagnoseRequested += profile =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenDiagnosticsDialogAsync(profile)));
                // 分组「巡检这一组」/ 多选「巡检 N 个连接」:会话健康巡检。
                tree.HealthCheckRequested += profiles =>
                    Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles)));

                // 断开连接:断开该配置所有已连接的终端标签(保留缓冲以便重连)。
                // 必须按 Profile.Id 匹配——tab.SessionId 是 SSH 连接会话 ID,与配置 ID
                // 不是一回事,之前用它比较永远匹配不上,菜单点了没反应(#2)。
                tree.DisconnectRequested += profile =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        foreach (
                            TerminalTabViewModel tab in vm
                                .TerminalTabs
                                .Where(t =>
                                    t.Profile?.Id == profile.Id
                                    && t.ConnectionStatus == SessionStatus.Connected
                                )
                                .ToList()
                        )
                        {
                            tab.DisconnectCommand.Execute().Subscribe();
                        }
                    });

                // 删除分组会连带删掉组内全部连接,必须先确认(红色危险按钮)。
                tree.ConfirmDeleteGroup = ConfirmDeleteGroupAsync;

                // 整组 / 多选打开、批量修改、批量删除的确认、连接文件的导入导出(#571)。
                if (Application.Current is App { Services: { } treeServices })
                {
                    new SessionTreeActions(this, vm, treeServices).Attach(tree);
                }
            }
            // 主密码开着、锁着:盖上锁屏(App 里看到主密码的头时已先临时盖上),解锁之前什么都做不了;
            // 启动时恢复的会话也等它解开。不等它 —— 会话树照常在锁屏底下载入。
            _ = vm.ShowLockScreenAtStartupAsync();
            await vm.InitializeAsync();
        }

        // 外观/行为设置:启动时应用一次,设置保存后热更新。
        if (Application.Current is App { Services: { } services } && services.GetService<ISettingsService>() is { } settingsService)
        {
            _settingsService = settingsService;
            settingsService.SettingsSaved += OnSettingsSavedForWindow;
            Closed += (_, _) => settingsService.SettingsSaved -= OnSettingsSavedForWindow;

            // 外观即时预览(未持久化):同样应用窗口外观,但不覆盖 _settings(已保存状态)。
            if (services.GetService<ISettingsPreviewService>() is { } previewService)
            {
                previewService.PreviewRequested += OnSettingsPreviewedForWindow;
                Closed += (_, _) => previewService.PreviewRequested -= OnSettingsPreviewedForWindow;
                previewService.WindowOpacityPreviewRequested += OnSettingsOpacityPreviewedForWindow;
                Closed += (_, _) =>
                    previewService.WindowOpacityPreviewRequested -= OnSettingsOpacityPreviewedForWindow;
                previewService.BackgroundOpacityPreviewRequested += OnBackgroundOpacityPreviewedForWindow;
                Closed += (_, _) =>
                    previewService.BackgroundOpacityPreviewRequested -= OnBackgroundOpacityPreviewedForWindow;
            }
            try
            {
                AppSettings loadedSettings = await settingsService.GetSnapshotAsync();
                bool appearanceChanged = !_startupAppearanceApplied
                    || !HasSameWindowAppearance(_settings, loadedSettings);
                _settings = loadedSettings;
                if (appearanceChanged)
                {
                    ApplyWindowAppearance(loadedSettings);
                }
                if (!_startupAppearanceApplied)
                {
                    RestoreAiRegion();
                }
                // 键位表的服务可能早于设置载入就建好了(那时只能给出厂键位),这里补一次。
                _keymapService?.Update(_settings.Shortcuts);
            }
            catch
            {
                // 设置读取失败不影响窗口本身。
            }
            await RestoreSessionsAsync(_settings);
        }
    });

    /// <summary>
    /// 恢复会话(设置 → 常规 → 启动):重连上次退出时在线的连接。缺凭据的
    /// 配置会走既有的登录验证弹窗;单个失败不影响其余会话。
    /// </summary>
    private async Task RestoreSessionsAsync(AppSettings? settings)
    {
        if (settings?.General.RestoreSessionsOnStartup != true || DataContext is not MainWindowViewModel vm)
        {
            return;
        }
        // 「按上次的分屏恢复」(默认关):有退出时记下的布局就按它重连并排好;没有(刚打开这个开关、
        // 上次退出时什么都没连着、布局读不出来)才退回下面的逐条重连。
        if (settings.General.RestoreLayoutOnStartup && await vm.LayoutTemplates.RestoreSessionLayoutAsync())
        {
            return;
        }
        if (
            settings.General.LastOpenProfileIds.Count == 0
            || Application.Current is not App { Services: { } services }
            || services.GetService<ISessionRepository>() is not { } repository
        )
        {
            return;
        }

        // 先按记录顺序把配置取齐(本地文档库,命中缓存,很快)。顺序在这里定死,
        // 下面并发发起时标签仍按这个次序建出来:TryConnectProfileAsync 在建标签之前
        // 只 await 一次设置快照,而设置此刻已在缓存里、同步返回,不会打乱先后。
        var profiles = new List<SessionProfile>(settings.General.LastOpenProfileIds.Count);
        foreach (Guid profileId in settings.General.LastOpenProfileIds.Distinct())
        {
            try
            {
                if (await repository.GetSessionAsync(profileId) is { } profile)
                {
                    profiles.Add(profile);
                }
            }
            catch
            {
                // 配置已删除或读不出来:跳过,继续恢复其余会话。
            }
        }

        // 握手一次性全部发起,不再一个一个等(#118)。整条链路(TCP、认证、开 shell 通道)
        // 都是真异步 API,底层 SshConnectionService 本就支持并发,串行 await 只是把总耗时
        // 白白叠成各会话之和 —— N 个会话就要等 N 倍。并发后总耗时≈最慢的那一个。
        // 缺凭据的配置仍会弹登录框,但弹窗由 PromptCredentialsAsync 的闸门串行化,
        // 不会同时叠出多扇模态框。
        await Task.WhenAll(
            profiles
                .Select(async profile =>
                {
                    try
                    {
                        await vm.TryConnectProfileAsync(profile);
                    }
                    catch
                    {
                        // 连接失败已在标签页内以覆盖层提示(设计 yxjmg);
                        // 这里只保证一个会话的失败不会掀掉其余会话的恢复。
                    }
                })
                .ToList()
        );
    }

    private void OnSettingsSavedForWindow(AppSettings settings) =>
        Dispatcher.UIThread.Post(() =>
        {
            _settings = settings;
            ApplyWindowAppearance(settings);
        });

    private void OnSettingsPreviewedForWindow(AppSettings settings) =>
        RunOnUiThread(() => ApplyWindowAppearance(settings));

    private void OnSettingsOpacityPreviewedForWindow(int percent) =>
        RunOnUiThread(() => ApplyWindowOpacity(percent));

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    /// <summary>应用设置 → 外观:窗口透明度、侧边栏位置、标签栏位置、界面字体/字号。
    /// (菜单栏显隐设置已随文字菜单一并移除:自绘标题栏承载窗口控制按钮,必须常显。)</summary>
    private void ApplyWindowAppearance(AppSettings settings)
    {
        AppearanceOptions a = settings.Appearance;
        ApplyWindowOpacity(a.WindowOpacityPercent);
        ApplySidebarPosition(a.SidebarPosition == "right");
        // 与侧边栏位置一样跟着外观预览走:保存时视图模型还会再应用一次(同值,不重排)。
        (DataContext as MainWindowViewModel)?.ApplyTabBarPosition(a);
        ApplyBackgroundImage(a);
        if (Application.Current is { } app)
        {
            ApplyUiFontTokens(app, a);
        }
    }

    private static bool HasSameWindowAppearance(AppSettings? left, AppSettings right)
    {
        if (left is null)
        {
            return false;
        }

        AppearanceOptions a = left.Appearance;
        AppearanceOptions b = right.Appearance;
        return a.WindowOpacityPercent == b.WindowOpacityPercent
            && string.Equals(a.SidebarPosition, b.SidebarPosition, StringComparison.Ordinal)
            && string.Equals(a.TabBarPosition, b.TabBarPosition, StringComparison.Ordinal)
            && string.Equals(a.BackgroundImagePath, b.BackgroundImagePath, StringComparison.Ordinal)
            && a.BackgroundImageOpacity == b.BackgroundImageOpacity
            && a.ContentBackgroundOpacity == b.ContentBackgroundOpacity
            && string.Equals(a.UiFont, b.UiFont, StringComparison.Ordinal)
            && a.UiFontSize == b.UiFontSize;
    }

    /// <summary>
    /// 把设置 → 外观 → 界面字体/字号下发成应用级令牌。界面上的字体与字号【只】经由令牌
    /// 取值(axaml 里不写字面量),所以这一处覆盖就是"界面字体/字号"这两个选项的全部实现。
    /// </summary>
    internal static void ApplyUiFontTokens(Application app, AppearanceOptions a)
    {
        // 界面字体:覆盖 VelaUiFont(比例)与 VelaUiMonoFont(界面里按列对齐的等宽部分)
        // 两个令牌 —— 界面上的文字要么用前者要么用后者,一起换才谈得上"界面字体"生效。
        // 空或默认 Inter 时移除覆盖,还原令牌默认值(比例 Inter + 等宽 Cascadia Mono)。
        // App 级 :is(Window) 样式让所有窗口继承,终端画面自身不受影响(它吃终端设置)。
        string uiFont = a.UiFont.Trim();
        if (string.IsNullOrEmpty(uiFont) || string.Equals(uiFont, "Inter", StringComparison.OrdinalIgnoreCase))
        {
            app.Resources.Remove("VelaUiFont");
            app.Resources.Remove("VelaUiMonoFont");
        }
        else
        {
            var family = new FontFamily($"{uiFont}, Segoe UI, Microsoft YaHei, sans-serif");
            app.Resources["VelaUiFont"] = family;
            app.Resources["VelaUiMonoFont"] = family;
        }

        // 界面字号:覆盖 VelaUiFontSize 令牌(同上,全窗口继承);同时覆盖 Fluent 的
        // ControlContentThemeFontSize,让内置控件(按钮/输入框/下拉等)一起缩放。
        double uiFontSize = Math.Clamp(a.UiFontSize, MinUiFontSize, MaxUiFontSize);
        app.Resources["VelaUiFontSize"] = uiFontSize;
        app.Resources["ControlContentThemeFontSize"] = uiFontSize;

        // 整套字号阶梯按 基准/13 等比缩放:界面各处不再写死字号,层级关系也不会因缩放走形。
        foreach (double step in FontSizeSteps)
        {
            app.Resources[$"VelaFontSize{step:0}"] = ScaleFontSize(step, uiFontSize);
        }
        // 说明文字固定为基准字号的 85%(不参与等比阶梯,见 SettingsView 的 row-desc)。
        app.Resources["VelaFontSizeDesc"] = ScaleFontSize(BaseUiFontSize * DescFontSizeRatio, uiFontSize);
    }

    /// <summary>界面字号的取值范围(与设置页 NumericUpDown 的 Minimum/Maximum 一致)。</summary>
    private const double MinUiFontSize = 9, MaxUiFontSize = 24;

    /// <summary>设计基准字号:字号阶梯令牌名里的数字就是这个基准下的磅值。</summary>
    private const double BaseUiFontSize = 13;

    /// <summary>设置页说明文字相对基准字号的比例。</summary>
    private const double DescFontSizeRatio = 0.85;

    /// <summary>缩放后的字号下限:再小就糊了,基准取最小值时给小号字兜个底。</summary>
    private const double MinScaledFontSize = 6;

    /// <summary>VelaTokens.axaml 里定义的字号阶梯(= 基准 13 下的磅值)。</summary>
    private static readonly double[] FontSizeSteps = [8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 20];

    /// <summary>把基准 13 下的设计字号换算到用户设定的基准上,取整以免落在半像素上。</summary>
    private static double ScaleFontSize(double designSize, double uiFontSize) =>
        Math.Max(MinScaledFontSize, Math.Round(designSize * uiFontSize / BaseUiFontSize));

    private Bitmap? _backgroundBitmap;
    private string? _loadedBackgroundPath;
    // 最近一次应用的不透明度:主题切换时需按新主题色重建 scrim,故缓存以便重放。
    private int _lastImageOpacity = 100, _lastContentOpacity = 85;

    // 单一整窗 scrim 方案:背景图铺最底层,其上叠一层【半透明遮罩 scrim】(主题底色,整窗一层),
    // 再上面所有内容背景令牌全部置【透明】,于是终端/SFTP/侧栏/面板一律透出 scrim+图片。
    // 因全透明,任意嵌套容器都不会叠加(透明×N 仍透明),彻底消除"多层叠加致某区域偏暗"的问题。
    // scrim 底色 = 主题 page 色(与 VelaShellTokens 两套变体一致,改那边记得同步)。
    private static readonly Color ScrimDark = Color.Parse("#191A21");
    private static readonly Color ScrimLight = Color.Parse("#F2EDDA");

    // 有背景图时置全透明、让 scrim+图片透出的内容背景令牌(仅本窗口)。
    // VelaBgSurface(弹层/对话框/卡片)、VelaBgInput(输入框)刻意不在其列,保持不透明以保证可读性。
    private static readonly string[] ContentTokenKeys =
    [
        "VelaBgPage", "VelaBgSidebar", "VelaBgTerminal", "VelaBgSftpPanel", "VelaBgDockDocument",
    ];

    // 内容区的小块「强调底」(选项卡标题、选中项、悬停、输入框/下拉、表头):不能全透明(会丢失可辨识度),
    // 而是有背景图时压成【半透明】,既保留强调作用又与背景图融合,不再突兀。颜色须与 VelaShellTokens 两套变体一致;
    // Fraction = 保留的不透明比例(越低越透)。VelaBgSurface 不在其列(弹层/对话框/下拉浮层需不透明保证可读),
    // 内容区表头改用专门的 VelaBgContentHeader。
    private static readonly (string Key, Color Dark, Color Light, double Fraction)[] AccentTranslucentTokens =
    [
        ("VelaTabActiveBg", Color.Parse("#282A36"), Color.Parse("#FFFBEB"), 0.75),
        ("VelaTabInactiveBg", Color.Parse("#191A21"), Color.Parse("#EBE5CC"), 0.45),
        // 亮色是 #AARRGGBB:强调色 13% 淡底。写成 #644AC922 会解析成一片绿(见 VelaShellTokens)。
        ("VelaBgActive", Color.Parse("#44475A"), Color.Parse("#22644AC9"), 0.65),
        ("VelaBgHover", Color.Parse("#363948"), Color.Parse("#EDE7D0"), 0.5),
        ("VelaBgInput", Color.Parse("#282A36"), Color.Parse("#F7F2DF"), 0.7),
        ("VelaBgContentHeader", Color.Parse("#343746"), Color.Parse("#FFFBEB"), 0.6),
    ];

    /// <summary>
    /// 应用背景图片(设置 → 外观 → 背景图片):装配窗口最底层的 <c>BackgroundImageLayer</c>。
    /// 仅在【路径变化】时(重新)解码图片,避免拖动不透明度滑杆时反复读盘;不透明度由
    /// <see cref="ApplyBackgroundOpacities" /> 单独装配(可被即时预览直接调用)。
    /// </summary>
    private void ApplyBackgroundImage(AppearanceOptions a)
    {
        string path = a.BackgroundImagePath?.Trim() ?? "";
        if (!string.Equals(path, _loadedBackgroundPath, StringComparison.Ordinal))
        {
            _backgroundBitmap?.Dispose();
            _backgroundBitmap = null;
            if (path.Length > 0 && File.Exists(path))
            {
                try
                {
                    _backgroundBitmap = new Bitmap(path);
                }
                catch
                {
                    _backgroundBitmap = null; // 解码失败:当作未设置,不打断启动/预览。
                }
            }
            _loadedBackgroundPath = path;
            if (this.FindControl<Image>("BackgroundImageLayer") is { } layer)
            {
                layer.Source = _backgroundBitmap;
                layer.IsVisible = _backgroundBitmap is not null;
            }
        }
        ApplyBackgroundOpacities(a.BackgroundImageOpacity, a.ContentBackgroundOpacity);
    }

    /// <summary>
    /// 装配背景图相关的不透明度(即时预览与保存共用,不涉及图片解码,故可高频调用):图片图层不透明度、
    /// scrim 遮罩不透明度、以及把内容背景令牌整体置透明(仅本窗口,弹层/对话框/输入框不受影响)。
    /// 无背景图时隐藏 scrim、移除令牌覆盖、终端填充还原为不透明,完全恢复旧行为。
    /// </summary>
    private void ApplyBackgroundOpacities(int imageOpacity, int contentOpacity)
    {
        (_lastImageOpacity, _lastContentOpacity) = (imageOpacity, contentOpacity);
        bool active = _backgroundBitmap is not null;
        if (this.FindControl<Image>("BackgroundImageLayer") is { } layer)
        {
            layer.Opacity = Math.Clamp(imageOpacity, 0, 100) / 100.0;
        }

        if (this.FindControl<Border>("BackgroundScrim") is { } scrim)
        {
            Color baseColor = ActualThemeVariant == ThemeVariant.Light ? ScrimLight : ScrimDark;
            scrim.Background = new SolidColorBrush(baseColor);
            scrim.Opacity = Math.Clamp(contentOpacity, 0, 100) / 100.0; // 遮罩越不透明,越盖住背景图
            scrim.IsVisible = active;
        }

        foreach (string key in ContentTokenKeys)
        {
            if (active)
            {
                Resources[key] = Brushes.Transparent;
            }
            else
            {
                Resources.Remove(key);
            }
        }

        // 强调底压成半透明(而非全透明):选项卡标题、选中项、悬停、输入框、内容表头等,融入背景图不再突兀。
        bool light = ActualThemeVariant == ThemeVariant.Light;
        foreach ((string key, Color dark, Color lightColor, double fraction) in AccentTranslucentTokens)
        {
            if (active)
            {
                Color c = light ? lightColor : dark;
                Resources[key] = new SolidColorBrush(Color.FromArgb((byte)Math.Round(c.A * fraction), c.R, c.G, c.B));
            }
            else
            {
                Resources.Remove(key);
            }
        }

        // 终端控件自绘填充:有图时置全透明(不画背景),透出 scrim+背景图;无图时恒不透明(=1),行为不变。
        // 终端文字与彩色单元格底(选区/彩色输出)不受影响,照常绘制,不伤可读性。
        (DataContext as MainWindowViewModel)?.ApplyTerminalBackgroundOpacityToAllTabs(active ? 0.0 : 1.0);
    }

    /// <summary>背景图/内容背景不透明度的即时预览(拖动滑杆):只调不透明度,不重新解码图片。</summary>
    private void OnBackgroundOpacityPreviewedForWindow((int Image, int Content) v) =>
        RunOnUiThread(() => ApplyBackgroundOpacities(v.Image, v.Content));

    private void ApplyWindowOpacity(int percent) => Opacity = Math.Clamp(percent, 10, 100) / 100.0;

    /// <summary>侧边栏位置(设置 → 外观):交换侧边栏与主区所在列,分隔条留在中间。</summary>
    private void ApplySidebarPosition(bool right)
    {
        if (right == _sidebarOnRight)
        {
            return;
        }
        if (
            this.FindControl<SidebarView>("SidebarHost") is not { } sidebar
            || this.FindControl<Grid>("MainAreaGrid") is not { } main
            || sidebar.Parent is not Grid contentGrid
            || contentGrid.ColumnDefinitions.Count < 3
        )
        {
            return;
        }
        _sidebarOnRight = right;
        ColumnDefinitions cols = contentGrid.ColumnDefinitions;
        int sidebarCol = right ? 2 : 0;
        int mainCol = right ? 0 : 2;

        // 保留用户拖出来的侧边栏宽度。**只认展开态的列宽**:折叠时列宽是 40(细条),
        // 拿它当"用户宽度"记下来,展开回去侧栏就缩成一条 40px 的残条了。
        GridLength sidebarWidth = cols[right ? 0 : 2].Width;
        if (!_sidebarCollapsed && sidebarWidth is { IsAbsolute: true } dragged && dragged.Value >= SidebarMinWidth)
        {
            _lastSidebarWidth = dragged.Value;
        }
        cols[sidebarCol].Width = new(_sidebarCollapsed ? SidebarRailWidth : _lastSidebarWidth);
        cols[sidebarCol].MinWidth = _sidebarCollapsed ? 0 : SidebarMinWidth;
        cols[sidebarCol].MaxWidth = 520;
        cols[mainCol].Width = new(1, GridUnitType.Star);
        cols[mainCol].MinWidth = 400;
        cols[mainCol].MaxWidth = double.PositiveInfinity;
        Grid.SetColumn(sidebar, sidebarCol);
        Grid.SetColumn(main, mainCol);
        // 折叠态细条要贴住侧栏的外缘(左栏贴左、右栏贴右),否则折叠动画里它会站错边。
        sidebar.SetRailEdge(right);
    }

    /// <summary>托盘“退出”/关闭确认后的真正退出:跳过托盘拦截与确认弹窗。</summary>
    public void ForceClose()
    {
        _forceClose = true;
        // 推迟到当前事件出栈后再关:本方法常在对话框的关闭延续(ShowDialog 的 await 续体)、
        // 托盘菜单回调或独立 SFTP 收尾的 finally 里被同步调用。若此刻直接 Close(),会在别的
        // 窗口的 windowWillClose: 通知栈内嵌套关闭本窗口 —— macOS 上 AppKit 隐藏窗口时会回调
        // firstRectForCharacterRange: 到已拆卸的终端 IME 视图,触发 EXC_BAD_ACCESS(崩溃
        // EF96F409,0x18 空指针)。用 Post 断开嵌套,让每个窗口在各自干净的栈上关闭。
        this.PostClose();
    }

    /// <summary>
    /// 关闭链路(设置 → 常规):最小化到托盘 → 关闭前确认 → 记住窗口状态。
    /// 系统关机/应用程序退出(CloseReason ≠ 用户点关闭)不拦截。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        AppSettings? settings = _settings;
        bool userInitiated = e.CloseReason == WindowCloseReason.WindowClosing;
        if (!_forceClose && userInitiated && settings is not null)
        {
            if (settings.General.MinimizeToTray && Application.Current is App app && HasActiveTrayIcon(app))
            {
                e.Cancel = true;
                Hide();
                app.NotifyTrayHidden();
                base.OnClosing(e);
                return;
            }
            if (settings.General.ConfirmBeforeClose && HasOpenTabs())
            {
                e.Cancel = true;
                if (!_confirmationInProgress)
                {
                    _confirmationInProgress = true;
                    _ = ConfirmCloseAsync();
                }
                base.OnClosing(e);
                return;
            }
        }
        PersistWindowBounds(settings);
        if (
            !_standaloneSftpShutdownComplete
            && DataContext is MainWindowViewModel vm
            && vm.HasPendingStandaloneSftpDocuments()
        )
        {
            e.Cancel = true;
            if (!_standaloneSftpShutdownInProgress)
            {
                _standaloneSftpShutdownInProgress = true;
                _ = CloseStandaloneSftpDocumentsAndRetryAsync(vm);
            }
            base.OnClosing(e);
            return;
        }
        EndTextInputSessionBeforeClose();
        base.OnClosing(e);
    }

    /// <summary>
    /// 提交关闭前(macOS)主动清除键盘焦点,结束终端的原生输入法会话。
    /// 终端是一个 IME 文本输入客户端(<c>TextInputMethodClientRequestedEvent</c>);窗口一旦关闭并被
    /// AppKit 隐藏,系统的光标跟踪器(<c>TUINSCursorUIController</c>)会经 KVO 回调
    /// <c>-[AvnView firstRectForCharacterRange:]</c> 查询已拆卸的视图 —— libAvaloniaNative 未做空判,
    /// 触发 EXC_BAD_ACCESS(崩溃 EF96F409)。<c>Focus(null)</c> 把焦点移出终端,促使输入法管理器
    /// SetClient(null)、在原生隐藏前重置 macOS 输入上下文,系统便无客户端可查询。
    /// 仅 macOS 需要;其他平台无此原生路径,跳过以免改动焦点行为。
    /// </summary>
    private void EndTextInputSessionBeforeClose()
    {
        if (OperatingSystem.IsMacOS())
        {
            FocusManager?.Focus(null);
        }
    }

    private async Task CloseStandaloneSftpDocumentsAndRetryAsync(MainWindowViewModel vm)
    {
        try
        {
            await vm.CloseStandaloneSftpDocumentsAsync();
        }
        catch
        {
            // 逐文档清理通过 VM 报告预期失败;如有未处理的聚合异常逃逸,保持窗口关闭路径安全。
        }
        finally
        {
            _standaloneSftpShutdownComplete = true;
            _standaloneSftpShutdownInProgress = false;
            ForceClose();
        }
    }

    private static bool HasActiveTrayIcon(App app) => app.TrayIconActive;

    private bool HasOpenTabs() =>
        DataContext is MainWindowViewModel vm && vm.Layout.AllDocuments().Any();

    private async Task ConfirmCloseAsync()
    {
        try
        {
            bool confirmed = await MessageDialog.ConfirmAsync(
                this,
                Strings.Get("Main_CloseConfirmTitle"),
                Strings.Get("Main_CloseConfirmBody")
            );
            if (confirmed)
            {
                ForceClose();
            }
        }
        finally
        {
            _confirmationInProgress = false;
        }
    }

    /// <summary>
    /// 退出时的状态记忆:窗口位置/尺寸/最大化(启动时窗口状态 = 记住上次)与
    /// 已连接会话的配置 id(恢复会话),以及独立记忆的 AI 宽度与固定偏好。同步等待,本地写入很快。
    /// </summary>
    private void PersistWindowBounds(AppSettings? settings)
    {
        if (DataContext is MainWindowViewModel sidebarStateViewModel)
        {
            try
            {
                sidebarStateViewModel.PersistSidebarStateAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // 侧栏布局保存失败不阻塞窗口关闭。
            }
        }
        if (_settingsService is null || settings is null)
        {
            return;
        }
        bool rememberWindow = settings.Appearance.StartupWindowState == "remember";
        bool rememberSessions = settings.General.RestoreSessionsOnStartup;
        try
        {
            if (DataContext is MainWindowViewModel aiViewModel)
            {
                settings.Appearance.AiPanelWidth = aiViewModel.AiAssistant.PreferredWidth;
                settings.Appearance.AiPanelPinned = aiViewModel.AiAssistant.IsPinned;
            }
            if (rememberWindow)
            {
                _placement.SaveTo(settings.Appearance);
            }
            if (rememberSessions && DataContext is MainWindowViewModel vm)
            {
                settings.General.LastOpenProfileIds =
                [
                    .. vm.TerminalTabs
                        .Where(t => t is { IsConnected: true, Profile: { } p } && p.Id != Guid.Empty)
                        .Select(t => t.Profile!.Id)
                        .Concat(
                            vm.Layout
                                .AllDocuments()
                                .OfType<SftpDocument>()
                                .Select(document => document.ViewModel.Profile.Id)
                                .Where(id => id != Guid.Empty)
                        )
                        .Distinct(),
                ];
                // 按上次的分屏恢复:另记一份布局(只记在线的标签,口径同上);开关关着时清掉旧的,
                // 免得哪天重新打开它、又赶上没正常退出,启动时还原出一份很久以前的布局。
                // 单独兜住:布局没记上不该连累上面那份连接清单与窗口位置也存不进去。
                try
                {
                    LayoutTemplate? layout = settings.General.RestoreLayoutOnStartup
                                                 ? vm.LayoutTemplates.CaptureSessionLayout()
                                                 : null;
                    vm.LayoutTemplates.SaveSessionLayoutAsync(layout).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    VelaShellLog.LogWarning("Saving the session layout failed: {Error}", ex.Message);
                }
            }
            _settingsService.SaveSettingsAsync(settings).GetAwaiter().GetResult();
        }
        catch
        {
            // 记忆退出状态失败不阻塞退出。
        }
    }

    /// <summary>菜单/命令面板内的终端查找 → 打开当前可见终端视图的搜索栏。</summary>
    private void OnTerminalSearchRequested(object? sender, EventArgs e)
    {
        foreach (TerminalTabView view in this.GetVisualDescendants().OfType<TerminalTabView>())
        {
            if (view.IsEffectivelyVisible)
            {
                view.OpenSearch();
                return;
            }
        }
    }

    private void OnSharedPasswordFillRequested(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel { ActiveTerminalTab: { } tab })
        {
            this.GetVisualDescendants().OfType<TerminalTabView>()
                .FirstOrDefault(view => view.IsEffectivelyVisible && ReferenceEquals(view.DataContext, tab))
                ?.OpenSharedPasswordPicker();
        }
    }

    private void FocusActiveTerminal(MainWindowViewModel viewModel)
    {
        foreach (TerminalTabView view in this.GetVisualDescendants().OfType<TerminalTabView>())
        {
            if (view.IsEffectivelyVisible && ReferenceEquals(view.DataContext, viewModel.ActiveTerminalTab))
            {
                view.FocusTerminal();
                return;
            }
        }
    }

    // 按设计规范 §2,窗口使用操作系统原生标题栏——不做自绘标题栏。

    private void OnSidebarRecentConnectRequested(object? sender, RecentConnectionEntry entry)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        // 连接失败已在标签页内以覆盖层提示(设计 yxjmg),不再弹全局框。
        _ = vm.TryConnectRecentAsync(entry);
    }

    private void OnOpenConnectionProfileRequested(object? sender, EventArgs e) => _ = OpenProfileDialogAsync(null);

    /// <summary>
    /// 打开「导入会话」弹窗:对话框自身会自动扫描全部已注册来源(Xshell / WinSCP …)并智能勾选;
    /// 导入成功后刷新资源管理器树。
    /// </summary>
    private async Task OpenSessionImportDialogAsync()
    {
        if (DataContext is not MainWindowViewModel mainWindowViewModel)
        {
            return;
        }
        if (Application.Current is not App app || app.Services is not { } services)
        {
            return;
        }
        List<ISessionImportService> importServices = [.. services.GetServices<ISessionImportService>()];
        if (importServices.Count == 0)
        {
            return;
        }
        await SessionTreeActions.WarnIfImportingWhileLockedAsync(services, mainWindowViewModel);
        var dialog = new SessionImportView { DataContext = new SessionImportViewModel(importServices) };
        SessionImportOutcome? outcome = await dialog.ShowDialog<SessionImportOutcome?>(this);
        if (outcome is { Imported: > 0 })
        {
            await mainWindowViewModel.RefreshSessionTreeAsync();
        }
    }

    /// <summary>
    /// 插件提议的连接:把提议变成一份**尚未落盘**的配置,交给「新建连接」对话框预填。
    /// <para>
    /// 走同一扇对话框而不是另造一个"确认导入"框,是因为用户接下来大概率还要改点什么
    /// (分组、名字、环境标记),而那些控件本来就都在这扇窗里。
    /// </para>
    /// </summary>
    /// <param name="proposal">插件的提议。</param>
    /// <returns>用户是否保存了这条连接。</returns>
    private async Task<bool> ProposeConnectionAsync(
        PluginSdk.Workspaces.WorkspaceConnectionProposal proposal)
    {
        var profile = new SessionProfile
        {
            // 新 Guid = 一条新记录。对话框在"编辑"模式下预填,保存即入库。
            Id = Guid.NewGuid(),
            Name = proposal.Name,
            Host = proposal.Host,
            Port = proposal.Port,
            Username = proposal.Username,
            Password = proposal.Password,
            AuthMethod = AuthMethod.Password,
            ConnectionType = ConnectionType.Plugin,
            PluginProtocolId = proposal.WorkspaceId,
            PluginSettings = new Dictionary<string, string>(proposal.Settings, StringComparer.Ordinal),
            // 分组:提议只带名字,而分组在宿主里是有 id 的实体 —— 让用户在对话框里选,
            // 比替他新建一个可能与既有分组重名的分组更稳。
            // 探到的口令要能留住:没有这一条,用户保存后下次连接又得重填一遍。
            RememberPassword = proposal.Password.Length > 0
        };
        await OpenProfileDialogAsync(profile).ConfigureAwait(true);
        // 对话框自己会落盘并刷新树;这里用"库里有没有这条 id"作为"用户保存了没有"的判据 ——
        // 比让对话框多回一个布尔值更难出错(用户可能保存后又点了连接)。
        if (Application.Current is not App app
            || app.Services?.GetService<ISessionRepository>() is not { } repository)
        {
            return false;
        }
        IReadOnlyList<SessionProfile> saved = await repository.GetAllSessionsAsync().ConfigureAwait(true);
        return saved.Any(candidate => candidate.Id == profile.Id);
    }

    /// <summary>
    /// 从别的窗口打开一条连接配置的编辑框(审计日志的「打开配置」):编辑框以 <paramref name="owner" /> 为主人弹出,
    /// 保存、刷新会话树、按「连接」连上都与从资源管理器打开一样。
    /// </summary>
    /// <param name="profile">要编辑的配置(从库里刚读出来的)。</param>
    /// <param name="owner">编辑框的主人窗口。</param>
    internal Task EditProfileAsync(SessionProfile profile, Window owner) => OpenProfileDialogAsync(profile, owner);

    /// <summary>编辑框交回的这一份是这次填的明文(不是空的、也不是载入时原样的密文)。</summary>
    private static bool IsTypedSecret(string? value) => !string.IsNullOrEmpty(value) && !StoredSecret.IsUnreadable(value);

    /// <summary>打开“新建连接”弹窗;传入 existing 时为编辑既有配置。<paramref name="owner" /> 为空时以主窗口为主人。</summary>
    /// <returns>用户按了「保存」或「连接」(配置落了库)时为 true。</returns>
    private async Task<bool> OpenProfileDialogAsync(SessionProfile? existing, Window? owner = null)
    {
        if (DataContext is not MainWindowViewModel mainWindowViewModel)
        {
            return false;
        }
        if (Application.Current is not App app || app.Services is null)
        {
            return false;
        }

        // 主密码锁着:编辑一条存着机密的配置之前先弹解锁框,解开了就编辑库里现在解得开的那一份(锁着时载入的是密文)。
        // 取消照样能改别的字段 —— 锁着时保存不动已存的机密(仓储冻在库里那一份上),关框后说一声。
        IMasterPasswordGate? masterPassword = app.Services.GetService<IMasterPasswordGate>();
        if (existing is not null && masterPassword is not null && MasterPasswordGuard.UsesSavedSecrets(existing)
            && await masterPassword.IsLockedAsync()
            && await masterPassword.EnsureUnlockedAsync(interactive: true)
            && app.Services.GetService<ISessionRepository>() is { } sessions
            && await sessions.GetSessionAsync(existing.Id) is { } unlocked)
        {
            existing = unlocked;
        }

        // 新建连接的默认端口与默认密钥(设置 → 常规 / 密钥管理)。
        int defaultPort = _settings?.DefaultPort ?? 22;
        string? defaultKeyPath = null;
        if (_settings?.Keys.DefaultKeyName is { Length: > 0 } keyName)
        {
            string candidate = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".ssh",
                keyName
            );
            if (File.Exists(candidate))
            {
                defaultKeyPath = candidate;
            }
        }
        var connectionProfileViewModel = new ConnectionProfileViewModel(
            existing,
            app.Services.GetService<IConnectionWorkflowService>(),
            app.Services.GetService<ISessionRepository>(),
            defaultPort,
            defaultKeyPath,
            // 协议注册表:连接页据此画出插件协议页签(不装载任何插件程序集),
            // 用户点到某个页签才触发它的惰性激活。
            app.Services.GetService<Infrastructure.Plugins.Protocols.PluginProtocolRegistry>(),
            // 「只转发指定密钥」的候选:本机 agent 里的钥与 ~/.ssh 下的公钥。
            app.Services.GetService<ISshKeyService>(),
            // 「凭据来源」下拉的候选(#550)。
            app.Services.GetService<ISharedCredentialRepository>(),
            // 「系统密钥库」认证的选钥列表(Windows 的证书存储、TPM、智能卡)。
            app.Services.GetService<ISystemKeyStore>()
        )
        {
            // 协议栏底部「获取更多协议…」:插件管理器是非模态的,在那边启用的协议经注册表的
            // Changed 事件当场补进这边的协议栏,不必关掉对话框重开。
            OpenPluginManager = OpenPluginManager
        };
        var dialog = new ConnectionProfileView { DataContext = connectionProfileViewModel };
        SessionProfile? profile = await dialog.ShowDialog<SessionProfile?>(owner ?? this);
        if (profile is null)
        {
            return false;
        }

        // 保存/连接均已持久化配置 —— 资源管理器树同步刷新。
        await mainWindowViewModel.RefreshSessionTreeAsync();
        // 锁着时填了新的密码 / 口令:加不了密,这次没存(连接照样用这一份)。
        if (masterPassword is not null && await masterPassword.IsLockedAsync()
            && (IsTypedSecret(profile.Password) || IsTypedSecret(profile.PrivateKeyPassphrase)))
        {
            mainWindowViewModel.Toasts.Warning(Strings.Get("MasterPassword_SecretNotSaved"));
        }

        // 仅“连接”按钮触发实际连接;“保存”只落库。
        if (!connectionProfileViewModel.ConnectAfterClose)
        {
            return true;
        }

        // TryConnectProfileAsync 永不抛异常 —— 连接失败已在标签页内以覆盖层提示(设计 yxjmg),
        // 不再弹全局框。
        await mainWindowViewModel.TryConnectProfileAsync(profile);
        return true;
    }

    /// <summary>
    /// 打开会话健康巡检(资源管理器的分组 / 多选菜单、命令面板):全程至多一扇窗,开着时换成这一批再巡检一轮;
    /// 上一轮还没查完时不打断它,只把窗口前置并提示一句。
    /// </summary>
    /// <param name="profiles">要查的连接。</param>
    /// <param name="verifyLogin">
    /// 为 true 时这一轮一定走到登录(共享凭据页的「试连」:要看的就是哪几台把新凭据拒了),
    /// 并把「验证登录」开关一并打开,窗口上看得见;为 false 时沿用开关现在的状态。
    /// </param>
    private async Task OpenHealthCheckAsync(IReadOnlyList<SessionProfile> profiles, bool verifyLogin = false)
    {
        if (profiles.Count == 0)
        {
            return;
        }
        if (_healthCheckWindow is { DataContext: SessionHealthCheckViewModel existing } open)
        {
            if (verifyLogin && !existing.IsRunning)
            {
                existing.VerifyLogin = true;
            }
            if (!existing.TryStart(profiles))
            {
                (DataContext as MainWindowViewModel)?.Toasts.Info(Strings.Get("Health_StillRunning"));
            }
            if (open.WindowState == WindowState.Minimized)
            {
                open.WindowState = WindowState.Normal;
            }
            open.Activate();
            return;
        }
        if (Application.Current is not App { Services: { } services }
            || services.GetService<IConnectionDiagnosticsService>() is not { } diagnostics)
        {
            return;
        }
        var viewModel = new SessionHealthCheckViewModel(diagnostics, services.GetService<ISessionRepository>());
        var window = new SessionHealthCheckWindow { DataContext = viewModel };
        _healthCheckWindow = window;
        window.Closed += (_, _) => _healthCheckWindow = null;
        // 行上的两个动作:弹框以巡检窗口为属主(它是非模态的,借主窗口弹会被它挡住)。
        viewModel.DiagnoseRequested += profile =>
            Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenDiagnosticsDialogAsync(profile, window)));
        viewModel.EditRequested += profile =>
            Dispatcher.UIThread.Post(() => FireAndForget.Run(async () =>
            {
                // 改过配置就按新配置重查那一台;取消了不重查(不平白多一次外连)。
                if (await OpenProfileDialogAsync(profile, window))
                {
                    await viewModel.RecheckAsync(profile.Id);
                }
            }));
        if (services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(HealthCheckLayoutKey, window);
        }
        window.Show(this);
        if (verifyLogin)
        {
            viewModel.VerifyLogin = true;
        }
        viewModel.TryStart(profiles);
    }

    /// <summary>
    /// 打开(或前置)某个会话的任务管理器窗口。非模态 —— 用户要一边看进程一边在终端里
    /// 敲命令;同一会话重复点击只把已开的窗口激活,不再叠一扇。
    /// </summary>
    private async Task OpenProcessManagerAsync(Guid sessionId, string label)
    {
        if (_processManagers.TryGetValue(sessionId, out ProcessManagerView? existing))
        {
            existing.Activate();
            return;
        }
        if (Application.Current is not App app
            || app.Services?.GetService<IRemoteProcessService>() is not { } processService)
        {
            return;
        }
        var window = new ProcessManagerView
        {
            DataContext = new ProcessManagerViewModel(processService, sessionId, label),
        };
        _processManagers[sessionId] = window;
        window.Closed += (_, _) => _processManagers.Remove(sessionId);

        // 尺寸与位置记忆:所有会话共用一条记录 —— 用户调的是"这个面板多大、摆在哪块屏",不是"这台服务器的面板"。
        if (app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ProcessManagerLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>
    /// 打开(或前置)某个会话的资源监视窗口。与任务管理器同样按会话去重、非模态、记忆尺寸与位置 ——
    /// 用户要一边盯曲线一边在终端里敲命令。
    /// </summary>
    private async Task OpenResourceMonitorAsync(Guid sessionId, string label)
    {
        if (_resourceMonitors.TryGetValue(sessionId, out ResourceMonitorWindow? existing))
        {
            existing.Activate();
            return;
        }
        if (Application.Current is not App app
            || app.Services?.GetService<ISessionMetricsService>() is not { } metricsService)
        {
            return;
        }
        var window = new ResourceMonitorWindow
        {
            DataContext = new ResourceMonitorWindowViewModel(metricsService, sessionId, label),
        };
        _resourceMonitors[sessionId] = window;
        window.Closed += (_, _) => _resourceMonitors.Remove(sessionId);

        // 尺寸与位置记忆:所有会话共用一条记录(同任务管理器)。
        if (app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ResourceMonitorLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>
    /// 打开(或前置)「管理布局模板」窗口。非模态:用户要一边看着它,一边在主窗口里把分屏排成想存的样子。
    /// </summary>
    private async Task ShowLayoutTemplatesWindowAsync(LayoutTemplatesViewModel templates)
    {
        if (_layoutTemplatesWindow is { } open)
        {
            if (open.IsVisible)
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }
                open.Activate();
            }
            return;
        }
        var window = new LayoutTemplatesWindow { DataContext = templates };
        _layoutTemplatesWindow = window;
        window.Closed += (_, _) => _layoutTemplatesWindow = null;
        // 尺寸与位置记忆(同任务管理器、插件管理)。
        if (Application.Current is App app && app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(LayoutTemplatesLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>
    /// 打开(或前置)命令历史窗口。非模态:用户要一边看着它,一边往终端里插命令。
    /// 已经开着时前置并把焦点交回搜索框。
    /// </summary>
    private async Task ShowCommandHistoryWindowAsync(MainWindowViewModel host)
    {
        if (_commandHistoryWindow is { } open)
        {
            if (open.IsVisible)
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }
                open.Activate();
                open.SearchBox.Focus();
            }
            return;
        }
        var window = new CommandHistoryWindow
        {
            DataContext = new CommandHistoryViewModel(
                host.GlobalCommandHistory, () => host.ActiveCommandOrigin, host.InsertIntoActiveTerminal),
        };
        _commandHistoryWindow = window;
        window.Closed += (_, _) => _commandHistoryWindow = null;
        // 尺寸与位置记忆(同布局模板、插件管理)。
        if (Application.Current is App app && app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(CommandHistoryLayoutKey, window);
        }
        window.Show(this);
    }

    private const string CommandMonitorLayoutKey = "aiCommandMonitor";
    private CommandMonitorWindow? _commandMonitorWindow;

    private async Task ShowCommandMonitorWindowAsync(MainWindowViewModel host)
    {
        if (_commandMonitorWindow is { } open)
        {
            if (open.IsVisible)
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }
                open.Activate();
            }
            return;
        }
        App? app = Application.Current as App;
        IRemoteExecActivityService? execActivity = host.ExecActivityService
            ?? app?.Services?.GetService<IRemoteExecActivityService>();
        if (execActivity is null)
        {
            return;
        }
        ISessionMetricsService? metricsService = app?.Services?.GetService<ISessionMetricsService>();
        var window = new CommandMonitorWindow
        {
            DataContext = new CommandMonitorViewModel(execActivity, metricsService, host.FindOpenSessionDisplayName),
        };
        _commandMonitorWindow = window;
        window.Closed += (_, _) => _commandMonitorWindow = null;
        if (app?.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(CommandMonitorLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>打开或前置频道管理窗口，默认显示全部终端。</summary>
    internal void OpenChannelManager() => FireAndForget.Run(OpenChannelManagerAsync);

    private async Task OpenChannelManagerAsync()
    {
        if (DataContext is not MainWindowViewModel host)
        {
            return;
        }

        if (_channelManagerWindow is { } existing)
        {
            if (!existing.IsVisible)
            {
                return;
            }
            else
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }
                existing.Activate();
                if (existing.DataContext is ChannelManagerViewModel model)
                {
                    model.FilterIndex = 0;
                }
                return;
            }
        }

        ChannelManagerViewModel viewModel = new(host);
        ChannelManagerWindow window = new() { DataContext = viewModel };
        _channelManagerWindow = window;
        window.Closed += (_, _) =>
        {
            viewModel.Dispose();
            if (ReferenceEquals(_channelManagerWindow, window))
            {
                _channelManagerWindow = null;
            }
        };
        if (Application.Current is App app && app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ChannelManagerLayoutKey, window);
        }
        if (IsVisible)
        {
            window.Show(this);
        }
        else
        {
            viewModel.Dispose();
            if (ReferenceEquals(_channelManagerWindow, window))
            {
                _channelManagerWindow = null;
            }
        }
    }

    /// <summary>打开(或前置)某个目标的链路追踪窗口。非模态,尺寸与位置与任务管理器一样记忆。</summary>
    private async Task OpenTraceRouteAsync(MainWindowViewModel vm, string host, string label)
    {
        if (_traceWindows.TryGetValue(host, out TraceRouteWindow? existing))
        {
            existing.Activate();
            return;
        }
        IServiceProvider? services = (Application.Current as App)?.Services;
        IIpGeolocationService? geo = services?.GetService<IIpGeolocationService>();
        ISettingsService? settings = services?.GetService<ISettingsService>();
        var viewModel = new TraceRouteViewModel(
            vm.TraceRouteService,
            geo,
            // 用户选过一次就记住,下次开窗直接加载 —— 这一项不进设置页,入口只在追踪窗口里。
            path => _ = RememberGeoDatabaseAsync(settings, path)
        );
        viewModel.PointAt(host, label);
        var window = new TraceRouteWindow { DataContext = viewModel };
        _traceWindows[host] = window;
        window.Closed += (_, _) => _traceWindows.Remove(host);
        if (Application.Current is App app && app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(TraceRouteLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>打开(或前置并刷新)一个标签的连接信息窗口。非模态,尺寸与位置与链路追踪一样记忆。</summary>
    private async Task OpenConnectionInfoAsync(MainWindowViewModel vm, TerminalTabViewModel tab)
    {
        if (_connectionInfoWindows.TryGetValue(tab, out SshConnectionInfoWindow? existing))
        {
            // 再点一次是想看此刻的样子:前置的同时刷新。
            (existing.DataContext as SshConnectionInfoViewModel)?.Refresh();
            existing.Activate();
            return;
        }
        var window = new SshConnectionInfoWindow { DataContext = vm.CreateConnectionInfo(tab) };
        _connectionInfoWindows[tab] = window;
        // 标签关掉之后窗口留着(信息还能复制走),再刷新就如实说「没有连着」。
        window.Closed += (_, _) => _connectionInfoWindows.Remove(tab);
        if (Application.Current is App app && app.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(ConnectionInfoLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>记住用户选定的归属地数据库路径;写失败只影响下次是否要重选,不打扰用户。</summary>
    private static async Task RememberGeoDatabaseAsync(ISettingsService? settings, string path)
    {
        if (settings is null)
        {
            return;
        }
        try
        {
            AppSettings current = await settings.GetSettingsAsync();
            current.General.GeoIpDatabasePath = path;
            await settings.SaveSettingsAsync(current);
        }
        catch
        {
            // 尽力而为。
        }
    }

    /// <summary>打开连接诊断中心(设计 RGXg1):打开即自动执行一轮四步检测。</summary>
    /// <param name="profile">要诊断的配置。</param>
    /// <param name="owner">对话框的属主;为 null 时是主窗口(会话健康巡检的结果窗口打开时传它自己)。</param>
    private async Task OpenDiagnosticsDialogAsync(SessionProfile profile, Window? owner = null)
    {
        if (Application.Current is not App app || app.Services?.GetService<IConnectionDiagnosticsService>() is not { } diagnosticsService)
        {
            return;
        }
        var viewModel = new ConnectionDiagnosticsViewModel(
            profile,
            diagnosticsService,
            app.Services.GetService<ISessionRepository>(),
            app.Services.GetService<IConnectionWorkflowService>());
        var dialog = new ConnectionDiagnosticsView { DataContext = viewModel };
        await dialog.ShowDialog(owner ?? this);
        // 在诊断窗口里一键放开过算法:库里的配置改了,资源管理器缓存的那份要换新。
        if (viewModel.ChangedStoredProfiles && DataContext is MainWindowViewModel mainWindowViewModel)
        {
            await mainWindowViewModel.RefreshSessionTreeAsync();
        }
    }

    /// <summary>打开设置窗口(设计 §14):DI 单例 VM,打开时重新加载持久化设置。</summary>
    /// <summary>
    /// 在系统浏览器里打开一个网址(消息中心的外链条目)。
    /// **只放行 https** —— 网址来自远端资讯源,这是它落地前的最后一道闸。
    /// </summary>
    private async Task OpenExternalUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }
        try
        {
            if (GetTopLevel(this) is { Launcher: { } launcher })
            {
                await launcher.LaunchUriAsync(uri);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            // 没有可用浏览器/被系统拒绝:面板本身仍然可用,不该因此崩掉窗口。
        }
    }

    /// <summary>打开设置窗口;<paramref name="section" /> 非空时直接落到那一分区。</summary>
    private async Task OpenSettingsAsync(SettingsSectionKey? section = null, bool checkForUpdates = false)
    {
        if (Application.Current is not App app || app.Services?.GetService<SettingsViewModel>() is not { } settingsViewModel)
        {
            return;
        }
        await settingsViewModel.LoadCommand.Execute().FirstAsync();
        if (section is { } target)
        {
            // 在 Load 之后选:Load 会重建 Sections 并顺带复位选中项。
            settingsViewModel.SelectSection(target);
        }
        var dialog = new SettingsView { DataContext = settingsViewModel };
        // 共享凭据页的「试连」:设置窗口开着时才接,关了就摘掉(设置视图模型是单例,不摘会越挂越多)。
        void TestLogins(IReadOnlyList<SessionProfile> profiles) =>
            Dispatcher.UIThread.Post(() => FireAndForget.Run(() => OpenHealthCheckAsync(profiles, verifyLogin: true)));
        settingsViewModel.SharedCredentials.LoginTestRequested += TestLogins;
        dialog.Closed += (_, _) => settingsViewModel.SharedCredentials.LoginTestRequested -= TestLogins;
        if (checkForUpdates)
        {
            dialog.Opened += (_, _) => FireAndForget.Run(async () =>
                await settingsViewModel.CheckUpdatesCommand.Execute().FirstAsync());
        }
        await dialog.ShowDialog(this);
    }

    /// <summary>提示用户升级宿主,以恢复因版本要求不满足而未启用的插件。</summary>
    public async Task PromptForPluginUpgradeAsync(PluginManager pluginManager)
    {
        ArgumentNullException.ThrowIfNull(pluginManager);
        if (!IsVisible)
        {
            return;
        }

        (PluginDescriptor Plugin, string? Blocker)[] blockedPlugins = [.. pluginManager.Plugins
            .Where(static plugin => plugin.State == PluginState.Incompatible && plugin.Manifest is not null)
            .Select(plugin =>
            {
                PluginManifest manifest = plugin.Manifest!;
                return (Plugin: plugin, Blocker: pluginManager.DescribeUpdateBlocker(
                    manifest.ApiLevel, manifest.MinHostVersion, manifest.MinSdkVersion));
            })
            .Where(static item => item.Blocker is not null)
            .OrderBy(static item => item.Plugin.Manifest!.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
        if (blockedPlugins.Length == 0)
        {
            return;
        }

        string requirements = string.Join(Environment.NewLine,
            blockedPlugins.Select(item => Strings.Format(
                "PluginUpgrade_Requirement",
                item.Plugin.Manifest!.DisplayName,
                item.Blocker!)));
        bool checkUpdates = await MessageDialog.ConfirmAsync(
            this,
            Strings.Get("PluginUpgrade_Title"),
            Strings.Format("PluginUpgrade_Message", pluginManager.HostVersion, requirements),
            Strings.Get("PluginUpgrade_CheckUpdates"),
            Strings.Cancel,
            MessageDialogKind.Warning);
        if (checkUpdates && IsVisible)
        {
            await OpenSettingsAsync(SettingsSectionKey.About, checkForUpdates: true);
        }
    }

    private PluginManagerWindow? _pluginManagerWindow;

    /// <summary>打开(或聚焦已开的)插件管理窗口。</summary>
    private void OpenPluginManager() => FireAndForget.Run(OpenPluginManagerAsync);

    /// <summary>打开(或聚焦已开的)插件管理窗口;非模态,尺寸与位置记忆同任务管理器。</summary>
    private async Task OpenPluginManagerAsync()
    {
        if (_pluginManagerWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        if (Application.Current is not App { Services: { } services }
            || services.GetService<PluginManager>() is not { } manager)
        {
            return;
        }
        var viewModel = new PluginManagerViewModel(manager,
            services.GetService<PluginPermissionGate>(),
            services.GetService<Infrastructure.Plugins.Market.IPluginMarketClient>(),
            services.GetService<PluginNotificationService>(),
            services.GetService<PluginStatusService>());
        // 先占住槽位再去读布局:读的那一下里再点一次侧栏,只会激活这一扇,不会叠出第二扇。
        PluginManagerWindow window = new() { DataContext = viewModel };
        _pluginManagerWindow = window;
        window.Closed += (_, _) => _pluginManagerWindow = null;
        if (services.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            await layoutStore.RememberAsync(PluginManagerLayoutKey, window);
        }
        window.Show(this);
    }

    /// <summary>
    /// 连接流程弹窗的串行闸门:同一时刻只允许一扇。启动恢复会话是并发发起的
    /// (#118),资源管理器树的双击/右键连接也是即发即忘,两条路径都可能同时要凭据;
    /// 同一 owner 上叠两扇模态框会互相争抢 owner 的禁用/启用,表现为对话框点不动。
    /// <para>
    /// 凭据框与连接失败提示共用这一道闸,而不是各管各的:恢复五条会话时,一扇密码框和
    /// 三扇"连不上"若各自为政,照样会叠在同一个 owner 上。
    /// </para>
    /// </summary>
    private readonly SemaphoreSlim _connectPromptGate = new(1, 1);

    /// <summary>
    /// 文档型连接(SFTP / FTP / S3 / Redis…)首次连接失败的提示。
    /// <para>
    /// 这条路径**连不上就没有标签页**,不像 SSH 还能把失败画在标签页内的覆盖层上
    /// (设计 yxjmg)—— 没有这扇框,本机没起 Redis 时点开一条 Redis 会话是彻底静默的。
    /// </para>
    /// </summary>
    private async Task ReportConnectionFailureAsync(SessionProfile profile, string message)
    {
        // 不带 ConfigureAwait(false):后续 ShowDialog 必须回到 UI 线程。
        await _connectPromptGate.WaitAsync();
        try
        {
            await MessageDialog.ShowMessageAsync(
                this,
                Strings.Get("Msg_ConnectionFailedTitle"),
                string.IsNullOrWhiteSpace(profile.Name) ? message : $"{profile.Name}\n\n{message}",
                MessageDialogKind.Error);
        }
        finally
        {
            _connectPromptGate.Release();
        }
    }

    /// <summary>
    /// 登录验证流程(设计:身份验证 第1步/第2步):补全用户名与认证凭据。
    /// 一次只弹一扇(见 <see cref="_connectPromptGate" />),排队的连接依次拿到弹窗。
    /// </summary>
    /// <summary>
    /// 服务器证书未通过校验时的信任提示(FTPS 与插件协议的 TLS 端点共用)。
    /// 把指纹与主体摊开给用户看,确认后由 VM 记进配置并重连。
    /// <para>
    /// 这条链路刻意做成「连接失败 → 提示 → 重连」而不是在 TLS 回调里同步等用户点按钮:
    /// 后者要把异步对话框阻塞成同步,极易死锁(证书回调不保证在哪个线程上触发)。
    /// </para>
    /// </summary>
    private async Task<bool> PromptCertificateTrustAsync(
        string host,
        string subject,
        string issuer,
        DateTimeOffset expiresOn,
        string thumbprint,
        string policyErrors)
    {
        string message = string.Join(Environment.NewLine,
            Strings.Format("Cert_UntrustedFmt", host),
            string.Empty,
            $"{Strings.Get("Cert_Subject")}: {subject}",
            $"{Strings.Get("Cert_Issuer")}: {issuer}",
            $"{Strings.Get("Cert_Expires")}: {expiresOn:yyyy-MM-dd}",
            $"{Strings.Get("Cert_Fingerprint")}: {FormatThumbprint(thumbprint)}",
            $"{Strings.Get("Cert_Problem")}: {policyErrors}");
        return await MessageDialog.ConfirmAsync(this,
            Strings.Get("Cert_Title"),
            message,
            Strings.Get("Cert_Trust"),
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true);
    }

    /// <summary>
    /// 删除分组前的确认(资源管理器树右键“删除分组”)。提示语由视图模型按分组名与
    /// 组内连接数拼好,这里只负责弹窗;确认按钮走 danger 渲染,默认动作是取消。
    /// </summary>
    private Task<bool> ConfirmDeleteGroupAsync(string message) =>
        MessageDialog.ConfirmAsync(this,
            Strings.Get("Tree_DeleteGroup"),
            message,
            Strings.Delete,
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true);

    /// <summary>指纹按每两字节加冒号分组,便于与服务器端比对。</summary>
    private static string FormatThumbprint(string thumbprint) =>
        thumbprint.Length < 2
            ? thumbprint
            : string.Join(':', Enumerable.Range(0, thumbprint.Length / 2).Select(i => thumbprint.Substring(i * 2, 2)));

    private async Task<SessionProfile?> PromptCredentialsAsync(SessionProfile profile)
    {
        // 不带 ConfigureAwait(false):后续 ShowDialog 必须回到 UI 线程。
        await _connectPromptGate.WaitAsync();
        try
        {
            return await PromptCredentialsCoreAsync(profile);
        }
        finally
        {
            _connectPromptGate.Release();
        }
    }

    /// <summary>
    /// 登录验证弹窗本体:已信任主机显示其指纹;首次连接提示握手时记录(TOFU)。取消返回 null。
    /// </summary>
    /// <remarks>
    /// 返回的是副本,传入的那一份不动(会话树、命令面板缓存的就是它,就地改会让手输的密码
    /// 跟着别的保存落盘)。连接引用了共享凭据时,框上说明为什么又来问,并可把输入存回凭据(#550)。
    /// </remarks>
    private async Task<SessionProfile?> PromptCredentialsCoreAsync(SessionProfile profile)
    {
        IServiceProvider? services = (Application.Current as App)?.Services;
        string? knownFingerprint = null;
        if (services?.GetService<IHostKeyService>() is { } hostKeys)
        {
            try
            {
                List<KnownHost> hosts = await hostKeys.GetKnownHostsAsync();
                knownFingerprint = hosts
                    .FirstOrDefault(h => h.Host == profile.Host && h.Port == profile.Port)
                    ?.Fingerprint;
            }
            catch
            {
                // 指纹仅用于展示,读取失败不阻塞验证流程。
            }
        }

        SharedCredential? credential = null;
        SharedCredentialPromptContext? sharedContext = null;
        if (profile.AuthMethod != AuthMethod.Tailscale
            && SharedCredentialService.SharedCredentialIdOf(profile) is { } credentialId
            && services?.GetService<ISharedCredentialRepository>() is { } credentials
            && services.GetService<SharedCredentialService>() is { } credentialService)
        {
            try
            {
                credential = await credentials.GetAsync(credentialId);
                IReadOnlyDictionary<Guid, int> usages = await credentialService.CountUsagesAsync();
                sharedContext = SharedCredentialPrompt.BuildContext(profile, credential, usages.GetValueOrDefault(credentialId));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // 读不出凭据:照普通登录框问,只是少了那句说明与"存回凭据"的选项。
            }
        }

        // 不在库里的临时配置(外部拉起、「最近连接」重建的):框上不给「记住密码」(存不下),改给「另存为连接」。
        bool temporary = await TemporaryConnectionPrompt.IsTemporaryAsync(services?.GetService<ISessionRepository>(), profile);
        // 存着的密码在这台设备上解不开:说清为什么,原因照本机加密密钥的解析结果(启动时已在后台解析好,这里只是取结果)。
        string? unreadableNotice = null;
        if (UnreadableSecretPrompt.Applies(profile, credential))
        {
            MasterKeyStatus? keyStatus = null;
            if (services?.GetService<IMasterKeyStatusSource>() is { } keys)
            {
                try
                {
                    keyStatus = await Task.Run(keys.GetKeyStatus);
                }
                catch (Exception ex)
                {
                    // 说不出原因就按「解不开」说,不影响弹框。
                    SecretsLog.LogWarning("Master key status unavailable for the login prompt: {Error}", ex.Message);
                }
            }
            // 主密码锁着:说的是「锁着」,不是「密钥不在」。
            bool locked = services?.GetService<IMasterPasswordGate>() is { } gate && await gate.IsLockedAsync();
            unreadableNotice = UnreadableSecretPrompt.Describe(profile.CredentialSource is null ? null : credential!.Name, keyStatus, locked);
        }
        AuthenticationDialogViewModel viewModel = SharedCredentialPrompt.CreateDialog(
            profile, credential, knownFingerprint, sharedContext, temporary, unreadableNotice);
        var dialog = new AuthenticationDialogView { DataContext = viewModel };
        AuthenticationResult? result = await dialog.ShowDialog<AuthenticationResult?>(this);
        if (result is null)
        {
            return null;
        }
        string? password = null;
        if (result.AuthMethod == AuthMethod.Password)
        {
            // 交接点:SecureString → 管线所需的明文,随即释放 SecureString。
            using (result.Password)
            {
                password = SecureStringConvert.ToPlaintext(result.Password);
            }
        }
        SessionProfile copy = SharedCredentialPrompt.Apply(profile, credential, result, password, out SharedCredential? updated);
        if (updated is not null && services?.GetService<ISharedCredentialRepository>() is { } repository)
        {
            try
            {
                // 审计里记成「登录框」:改的是 N 条连接共用的凭据,事后要分得清是登录时顺手存的还是在设置页改的。
                using IDisposable source = AuditSourceScope.Enter(AuditSources.LoginPrompt);
                await repository.SaveAsync(updated);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // 没存进去不影响这一次连接:副本上带着刚输的那一份。
                CredLog.LogWarning("Updating shared credential {Id} failed: {Error}", updated.Id, ex.Message);
            }
        }
        if (result.SaveAsConnection && services?.GetService<IConnectionWorkflowService>() is { } workflow)
        {
            try
            {
                await TemporaryConnectionPrompt.SaveAsConnectionAsync(workflow, copy);
                if (DataContext is MainWindowViewModel vm)
                {
                    await vm.RefreshSessionTreeAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                // 没存成不影响这一次连接:副本上带着刚输的凭据,照常去连,只是仍是一条临时连接。
                ConnectLog.LogWarning("Saving temporary profile {Id} as a connection failed: {Error}", copy.Id, ex.Message);
                (DataContext as MainWindowViewModel)?.Toasts.Error(Strings.Format("Auth_SaveAsConnectionFailed", ex.Message));
            }
        }
        return copy;
    }

    /// <summary>导出终端输出(§12.4):有选区导出选区,否则导出整个缓冲区(scrollback+屏幕)。</summary>
    private async Task ExportTerminalBufferAsync(MainWindowViewModel vm)
    {
        (string Text, string SuggestedFileName)? export = vm.GetActiveTerminalExport();
        if (export is null)
        {
            return;
        }
        (string text, string suggestedName) = export.Value;
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(
            new()
            {
                Title = Strings.Get("Main_ExportTerminalTitle"),
                SuggestedFileName = suggestedName,
                SuggestedStartLocation = await StorageDefaults.DownloadsAsync(this),
                DefaultExtension = "txt",
                FileTypeChoices =
                [
                    new(Strings.Get("Main_FileTypeText")) { Patterns = ["*.txt"] },
                    new(Strings.Get("Main_FileTypeLog")) { Patterns = ["*.log"] },
                ],
            }
        );
        string? path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            await File.WriteAllTextAsync(path, text);
            vm.Toasts.Info(Strings.Format("Main_TerminalExported", path));
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowMessageAsync(
                this,
                Strings.Get("Main_ExportFailed"),
                ex.Message,
                MessageDialogKind.Error
            );
        }
    }

    /// <summary>
    /// ZMODEM 下载保存目录选择(视图层):后台接收线程调用时编组到 UI 线程弹出原生文件夹选择框。
    /// </summary>
    private Task<string?> PromptForZModemDownloadFolderAsync(
        ZModemFolderPromptRequest request,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            TopLevel? top = GetTopLevel(this);
            if (top?.StorageProvider is not { } storage)
            {
                return null;
            }
            IStorageFolder? start = null;
            try
            {
                if (Directory.Exists(request.SuggestedDirectory))
                {
                    start = await storage.TryGetFolderFromPathAsync(request.SuggestedDirectory);
                }
            }
            catch
            {
                // 起始目录解析失败无关紧要。
            }
            string title = string.IsNullOrEmpty(request.FirstFileName)
                ? Strings.Get("ZModem_ChooseDownloadFolder")
                : Strings.Format("ZModem_ChooseDownloadFolderFor", request.FirstFileName);
            IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new()
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = start
            });
            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        });
    }

    /// <summary>
    /// ZMODEM 上传文件选择(视图层):远端运行 <c>rz</c> 时编组到 UI 线程弹出原生多选文件框。
    /// </summary>
    private Task<IReadOnlyList<string>> PromptForZModemUploadFilesAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Dispatcher.UIThread.InvokeAsync<IReadOnlyList<string>>(async () =>
        {
            TopLevel? top = GetTopLevel(this);
            if (top?.StorageProvider is not { } storage)
            {
                return [];
            }
            IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new()
            {
                Title = Strings.Get("ZModem_ChooseUploadFiles"),
                AllowMultiple = true,
                SuggestedStartLocation = await StorageDefaults.DownloadsAsync(top)
            });
            var paths = new List<string>(files.Count);
            foreach (IStorageFile file in files)
            {
                if (file.TryGetLocalPath() is { Length: > 0 } local)
                {
                    paths.Add(local);
                }
            }
            return paths;
        });
    }

    /// <summary>
    /// 多行粘贴确认(设置 → 终端 → 粘贴时确认多行内容):预览前几行,防止把
    /// 整段脚本误粘进 shell 直接执行。
    /// </summary>
    private Task<bool> ConfirmMultilinePasteAsync(string text)
    {
        string[] lines = text.Split('\n');
        IEnumerable<string> previewLines = lines.Take(5).Select(l => l.TrimEnd('\r'));
        string preview = string.Join('\n', previewLines);
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            this,
            Strings.Get("Main_PasteMultilineTitle"),
            Strings.Format("Main_PasteMultilineBody", lines.Length, preview)
        );
    }

    /// <summary>
    /// 侧栏菜单「重跑」一条多行命令、而对端没开括号粘贴:每一行都会当场执行,预览前几行再问一句。
    /// </summary>
    private Task<bool> ConfirmCommandRerunMultilineAsync(string text)
    {
        string[] lines = text.Split('\n');
        string preview = string.Join('\n', lines.Take(5));
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            this,
            Strings.Get("Gutter_RerunMultilineTitle"),
            Strings.Format("Gutter_RerunMultilineBody", lines.Length, preview),
            Strings.Get("Gutter_RerunCommand")
        );
    }

    /// <summary>
    /// 多行快捷命令要发给没开括号粘贴的终端(#555):那边每一行都会当场执行,预览前几行再问一句。
    /// </summary>
    private Task<bool> ConfirmQuickCommandMultilineAsync(string text)
    {
        string[] lines = text.Split('\n');
        string preview = string.Join('\n', lines.Take(5).Select(l => l.TrimEnd('\r')));
        if (lines.Length > 5)
        {
            preview += "\n…";
        }
        return MessageDialog.ConfirmAsync(
            this,
            Strings.Get("QuickCmd_MultilineConfirmTitle"),
            Strings.Format("QuickCmd_MultilineConfirmBody", lines.Length, preview),
            Strings.Get("QuickCmd_VariablesSend")
        );
    }

    /// <summary>生效中的键位表;取不到(测试、设计器)时按出厂键位登记。</summary>
    private readonly ShortcutKeymapService? _keymapService;
    private Docking.Model.DockWorkspace? _tabRenameHooked;

    private void HookTabRename()
    {
        Docking.Model.DockWorkspace? next = (DataContext as MainWindowViewModel)?.Layout;
        if (ReferenceEquals(next, _tabRenameHooked))
        {
            return;
        }
        _tabRenameHooked?.IsRenamingTabChanged -= OnTabRenameEditingChanged;
        _tabRenameHooked = next;
        _tabRenameHooked?.IsRenamingTabChanged += OnTabRenameEditingChanged;
    }

    private void OnTabRenameEditingChanged(bool _) =>
        RunOnUiThread(() => ApplyKeymap(_keymapService?.Current ?? ShortcutKeymap.Default));

    internal void RestoreFocusAfterTabRename()
    {
        if (DataContext is MainWindowViewModel { IsLockScreenVisible: false } vm)
        {
            FocusActiveTerminal(vm);
        }
    }

    /// <summary>
    /// 把键位表里窗口级的绑定登记进 <c>Window.KeyBindings</c>(整表替换)。解绑的那几条不登记,
    /// 按键原样交给终端 —— 这正是 #551 要的:KeyBindings 先于终端控件吃键,登记了就再也到不了远端。
    /// </summary>
    private void ApplyKeymap(ShortcutKeymap keymap)
    {
        if (DataContext is MainWindowViewModel { IsLockScreenVisible: true }
            || DataContext is MainWindowViewModel { Layout.IsRenamingTab: true })
        {
            KeyBindings.Clear(); // 锁屏或标签就地重命名期间一条都不登记:按键全交给输入框,结束后按当前键位表重建
            return;
        }
        if (DataContext is MainWindowViewModel vm)
        {
            ShortcutKeyBindings.Apply(KeyBindings, keymap, vm.ShortcutCommand);
        }
    }

    /// <summary>
    /// Alt+方向键在分屏时移动窗格焦点;只有一个窗格时**原样放行**给终端。
    /// </summary>
    /// <remarks>
    /// 走隧道阶段(<c>RoutingStrategies.Tunnel</c>)而不是 <c>Window.KeyBindings</c>:
    /// 后者由 <c>KeyboardDevice</c> 在分发路由事件之前就无条件匹配掉,一旦登记,
    /// Alt+方向就永远到不了远端 —— 而 zsh(向前/向后一个词)与 fish 里都有人绑它。
    /// 这里判定"确实有多个窗格"之后才 <c>Handled</c>,其余情况一律让路。
    /// </remarks>
    // KeyModifiers / Key 都写全名:VelaShell.Services 里另有一套同名的键盘枚举
    // (KeyboardShortcutService 的平台无关映射),using 进来会撞车。
    private void OnPaneNavigationKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.KeyModifiers != Avalonia.Input.KeyModifiers.Alt
            || DataContext is not MainWindowViewModel vm
            || vm.IsLockScreenVisible
            || !vm.Layout.HasMultipleGroups
            || vm.RunCommand is null
            // 焦点在文件栏里时 Alt+← / Alt+→ 是那一栏的后退 / 前进(资源管理器口径),这里让路。
            || FilePaneKeys.OwnsPaneNavigationKey(e))
        {
            return;
        }
        string? commandId = e.Key switch
        {
            Avalonia.Input.Key.Left => "pane.focus.left",
            Avalonia.Input.Key.Right => "pane.focus.right",
            Avalonia.Input.Key.Up => "pane.focus.up",
            Avalonia.Input.Key.Down => "pane.focus.down",
            _ => null
        };
        if (commandId is null)
        {
            return;
        }
        vm.RunCommand.Execute(commandId).Subscribe();
        e.Handled = true;
    }

    /// <summary>
    /// 中文输入法(非组字状态)把 <c>Ctrl+0</c> / <c>Ctrl+=</c> / <c>Ctrl+-</c> 报成
    /// <see cref="Avalonia.Input.Key.ImeProcessed" /> 时,按物理键回退匹配当前生效的缩放/重置键位。
    /// 锁屏、正在组字或焦点在文本输入框内时一律让路。
    /// </summary>
    private void OnZoomImeFallbackKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.ImeProcessed
            || DataContext is not MainWindowViewModel vm
            || vm.IsLockScreenVisible
            || vm.IsActiveTerminalImeComposing
            || FilePaneKeys.IsInTextBox(e.Source))
        {
            return;
        }
        ShortcutKeymap keymap = _keymapService?.Current ?? ShortcutKeymap.Default;
        if (ShortcutKeyBindings.ResolveZoomCommandForImeFallback(keymap, e) is { } commandId
            && vm.ExecuteShortcut(commandId))
        {
            e.Handled = true;
        }
    }
}
