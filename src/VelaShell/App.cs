using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using ReactiveUI.Primitives.Concurrency;
using VelaShell.Controls.DependencyInjection;
using VelaShell.Controls.Themes;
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
using VelaShell.Splash;
using VelaShell.Terminal;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Hosting;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;

namespace VelaShell;

/// <summary>
/// WowUI + ArcDesign 应用入口:构建宿主 DI 容器、接线本地化/主题/强调色热更新、
/// 挂载主窗口与窗口级键盘快捷键拦截器、驱动托盘/云同步/插件延迟激活,并在退出时按有界预算释放服务与数据库。
/// </summary>
public sealed partial class App
{
    private const int DwmwaCloak = 13;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    internal static void SetWindowCloaked(nint hwnd, bool cloaked)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
        {
            return;
        }
        int value = cloaked ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int));
    }
    private static readonly ILogger SecretsLog = AppLog.For("Secrets");
    private static readonly ILogger SyncLog = AppLog.For("Sync");
    private static readonly ILogger VelaShellLog = AppLog.For("VelaShell");

    /// <summary>拆除 DI 容器的时限(容纳最慢插件的停用与其他服务收尾)。</summary>
    private static readonly TimeSpan ServiceDisposeBudget = TimeSpan.FromSeconds(3);

    /// <summary>数据库刷盘关库的独立时限(不与网络服务争抢预算)。</summary>
    private static readonly TimeSpan DatabaseDisposeBudget = TimeSpan.FromSeconds(5);

    private readonly SyncDebounceLifecycle _syncDebounce = new();
    private IServiceProvider? _services;
    private AppSettings? _startupSettings;
    private IThemeService? _themeService;
    private TrayIconService? _trayIconService;
    private Services.MasterPassword.MasterPasswordAutoLock? _autoLock;
    private SingleInstanceLaunchChannel? _launchChannel;
    private volatile bool _systemPrefersDark = !OperatingSystem.IsWindows() || SplashScreen.SystemPrefersDark();

    /// <summary>当前运行期应用实例。</summary>
    public static App? Current { get; private set; }

    /// <summary>自动同步防抖时长(生产 5 秒;测试可经 init 缩短)。</summary>
    internal TimeSpan AutoSyncDebounce { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>当前应用的 DI 服务容器。</summary>
    public IServiceProvider? Services => _services;

    /// <summary>托盘图标当前是否已挂载。</summary>
    public bool TrayIconActive => _trayIconService?.IsActive == true;

    /// <summary>提示主窗口已隐藏到托盘。</summary>
    public void NotifyTrayHidden() => _trayIconService?.NotifyHidden();

    /// <summary>构建并运行 WowUI 桌面应用主循环。</summary>
    public static int RunDesktop(string[] args)
    {
        string[] wowUiArgs = ExtractWowUiArguments(args);
        WowUIDesktopApplicationBuilder builder = WowUIDesktopApplication.CreateSlimBuilder(wowUiArgs);

        builder.Window.Title = "VelaShell";
        builder.Window.Width = 1440;
        builder.Window.Height = 900;
        builder.Window.MinWidth = 800f;
        builder.Window.MinHeight = 500f;
        builder.Window.CenterOnScreen = true;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.Fonts = VelaEmbeddedFonts.CreateFontRegistryOptions();
        // 关闭默认直接挂接,改为在 RunSession 中经由主窗口快捷键/终端 Tab 拦截器转发至 session.Input。
        builder.Window.EnableInputRouting = false;

        // 上游 WowUIDesktopApplication.CreateSessionCore 尚未支持主窗口 DeferShow（见 joesdu/wow-ui#25），
        // 主窗口会在挂树与首帧绘制前提前 Show()，在 DirectComposition + Borderless 下呈现巨大透明空框。
        // 非无头 Windows 启动时先以 0% 不透明度创建并施加 DWMWA_CLOAK，等首帧 Flush 后再原子显影。
        bool headless = Array.Exists(wowUiArgs, static a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));
        bool hideUntilFirstFrame = !headless && OperatingSystem.IsWindows();
        if (hideUntilFirstFrame)
        {
            builder.Window.Opacity = 0f;
            builder.Window.ConfigureNativeWindow = static window => SetWindowCloaked(window.NativeWindowHandle, cloaked: true);
        }

        builder.UseArcDesign(o => o.Theme = VelaThemeBridge.BuildArcTheme(UiThemeCatalog.DefaultDark).ArcConfig);

#if DEBUG
        builder.UseDeveloperTools();
#endif

        var instance = new App();
        Current = instance;
        instance.ConfigureServices(builder.Services);

        using WowUIDesktopApplication desktopApp = builder.Build();
        try
        {
            return desktopApp.Run(session => instance.RunSession(desktopApp, session, hideUntilFirstFrame));
        }
        finally
        {
            if (ReferenceEquals(Current, instance))
            {
                Current = null;
            }
        }
    }

    private void ConfigureServices(IServiceCollection services)
    {
        // 先注册与 ArcConfigProvider 配对的 VelaThemeState,AddVelaShellControls 的 TryAddSingleton 会保留它。
        services.AddSingleton<IWowUIDesignSystem, VelaCursorDesignSystem>();
        services.AddSingleton(sp => new VelaThemeState(
            UiThemeCatalog.DefaultDark,
            customAccentHex: null,
            arcProvider: sp.GetService<ArcConfigProvider>()));

        services
            .AddVelaShellPresentation()
            .AddVelaShellControls()
            .AddVelaShellInfrastructure()
            .AddSingleton<Func<string, IPluginLogger, IUiApi>>(sp =>
                (pluginId, log) => new Services.Plugins.PluginUiApi(
                    pluginId,
                    log,
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetService<IBackgroundActivityService>(),
                    sp.GetService<Infrastructure.Plugins.PluginNotificationService>(),
                    sp.GetService<Infrastructure.Plugins.PluginStatusService>()))
            .AddSingleton<Infrastructure.Plugins.IPluginSharedStateReleaser, VelaShell.Services.Plugins.WowUIPluginStateReleaser>()
            .AddSingleton<Func<Task<IReadOnlyList<PluginSdk.Rpc.ThemeTokenDto>>>>(_ =>
                VelaShell.Services.Plugins.PluginThemeTokens.CollectAsync)
            .AddSingleton<SystemDarkModeProbe>(_ => () => _systemPrefersDark)
            .AddSingleton<PluginSdk.Clipboard.IClipboardApi>(new VelaShell.Services.Plugins.HostClipboard())
            .AddSingleton<Infrastructure.Plugins.IPluginPermissionPrompt>(new VelaShell.Services.Plugins.DialogPermissionPrompt())
            .AddSingleton(sp => new Infrastructure.Plugins.PluginPermissionGate(
                sp.GetService<IAppDataStore>(),
                sp.GetService<Infrastructure.Plugins.IPluginPermissionPrompt>()))
            .AddSingleton<Infrastructure.Plugins.IPluginSessionOpener>(sp =>
                new VelaShell.Services.Plugins.HostSessionOpener(
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetRequiredService<ISshConnectionService>(),
                    sp.GetRequiredService<Infrastructure.Plugins.PluginPermissionGate>()))
            .AddSingleton<VelaShell.Services.Plugins.CommandBlockActionRegistry>()
            .AddSingleton<Func<string, IPluginLogger, PluginSdk.Terminal.ITerminalApi>>(sp =>
                (pluginId, log) => new VelaShell.Services.Plugins.HostTerminal(
                    pluginId,
                    log,
                    () => sp.GetService<MainWindowViewModel>(),
                    sp.GetRequiredService<Infrastructure.Plugins.PluginPermissionGate>(),
                    sp.GetRequiredService<VelaShell.Services.Plugins.CommandBlockActionRegistry>()))
            .AddSingleton<PluginSdk.TerminalView.ITerminalViewApi>(sp =>
                new VelaShell.Services.Plugins.PluginTerminalViewApi(
                    () => sp.GetService<MainWindowViewModel>()))
            .AddVelaShellPlugins(
                typeof(App).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? "0.0.0")
            .AddSingleton<Infrastructure.Plugins.Market.IPluginMarketClient>(
                _ => new Infrastructure.Plugins.Market.HttpPluginMarketClient())
            .AddSingleton<IThemeService>(_ => new ThemeService("system"))
            .AddSingleton<ISettingsPreviewService, SettingsPreviewService>()
            .AddSingleton<IHostKeyPrompt, HostKeyPromptDialogService>()
            .AddSingleton<IAgentSignPrompt, AgentSignPromptDialogService>()
            .AddSingleton<IKeyboardInteractivePrompt, KeyboardInteractivePromptDialogService>()
            .AddSingleton<ISudoPrompt, SudoPromptDialogService>()
            .AddSingleton<IMasterPasswordPrompt>(sp => new VelaShell.Services.MasterPassword.MasterPasswordPromptDialogService(
                () => sp.GetService<IMasterPasswordService>(),
                notice => sp.GetService<MainWindowViewModel>()?.Toasts.Info(notice),
                () => sp.GetService<MainWindowViewModel>()))
            .AddSingleton(_ => new TailscaleSshCheckDialogService(() => VelaUiHost.MainSession))
            .AddSingleton<Func<TailscaleSshCheckNotification, Task>>(sp =>
                sp.GetRequiredService<TailscaleSshCheckDialogService>().HandleAsync)
            .AddTransient<Infrastructure.XServer.IEmbeddedXServerHost, VelaShell.Services.XServer.WowUIXServerHost>()
            .AddSingleton<ILocalizationService, LocalizationService>()
            .AddSingleton<IKeyboardShortcutService, KeyboardShortcutService>()
            .AddSingleton(sp => new ShortcutKeymapService(sp.GetService<ISettingsService>()))
            .AddSingleton(_ => new VelaShell.Services.Update.GitHubReleaseSource(VelaShell.Services.Update.ReleasePage.RepositoryUrl))
            .AddSingleton<VelaShell.Services.Update.IReleaseNotesSource>(sp =>
                sp.GetRequiredService<VelaShell.Services.Update.GitHubReleaseSource>())
            .AddSingleton<IUpdateService>(sp => new UpdateService(
                sp.GetRequiredService<VelaShell.Services.Update.GitHubReleaseSource>(),
                channelProvider: async () =>
                {
                    AppSettings snapshot = await sp.GetRequiredService<ISettingsService>().GetSnapshotAsync();
                    return snapshot.General.UpdateChannel;
                }))
            .AddSingleton<BackgroundUpdateDownload>(sp =>
                () => sp.GetRequiredService<SettingsViewModel>().DownloadUpdateInBackgroundAsync())
            .AddSingleton(sp => new WindowLayoutStore(sp.GetService<IAppDataStore>()))
            .AddSingleton(sp => new UploadPickerStateStore(sp.GetService<IAppDataStore>()))
            .AddSingleton<QuickCommandsViewModel>()
            .AddSingleton<SettingsViewModel>()
            .AddSingleton<MainWindowViewModel>();
    }

    private int RunSession(WowUIDesktopApplication desktopApp, WowUIDesktopSession session, bool hideUntilFirstFrame = false)
    {
        if (hideUntilFirstFrame)
        {
            // 仅对主窗口创建阶段生效；立即还原 Options，防止后续次级窗口/模态弹窗经 Options.Clone() 继承隐身状态。
            desktopApp.Options.Opacity = 1f;
            desktopApp.Options.ConfigureNativeWindow = null;
        }

        _services = desktopApp.Services;
        var desktopServices = _services.GetRequiredService<IWowUIDesktopServices>();
        var arcConfig = _services.GetRequiredService<ArcConfigProvider>();
        var themeState = _services.GetRequiredService<VelaThemeState>();

        VelaUiHost.Attach(_services, desktopServices, session, arcConfig, themeState);
        // ReactiveUI 28 默认 MainThreadScheduler 会回落到 TaskPoolSequencer（后台线程），
        // 必须挂接到 WowUI 的 UI 线程上下文，否则主密码解锁等回调会在线程池上直接写 Signal.Value。
        ISequencer previousMainThreadScheduler = RxSchedulers.MainThreadScheduler;
        RxSchedulers.MainThreadScheduler = new SynchronizationContextSequencer(
            SynchronizationContext.Current ?? new UiSynchronizationContext(session.Dispatcher));
        StartupTrace.Mark("DI");

        // 后台预热本机加密密钥,避免首次读写机密阻塞 UI 线程。
        if (_services.GetService<IMasterKeyStatusSource>() is { } masterKey)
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

        Infrastructure.Net.VelaWebProxy.Install(_services.GetRequiredService<Core.Net.IProxyResolver>());

        ILocalizationService localization = _services.GetRequiredService<ILocalizationService>();
        LocalizedStrings.Instance.Attach(localization);
        localization.LanguageChanged += lang =>
            VelaUiDispatcher.Post(() =>
            {
                var culture = new CultureInfo(lang);
                CultureInfo.CurrentUICulture = culture;
                CultureInfo.CurrentCulture = culture;
                _trayIconService?.RefreshLocalizedText();
            });

        _themeService = _services.GetRequiredService<IThemeService>();
        _themeService.ThemeChanged += _ => ApplyThemeAndAccent(session);
        _themeService.AccentChanged += _ => ApplyThemeAndAccent(session);

        void OnFontSettingsChanged() => VelaUiDispatcher.Post(() =>
        {
            if (session.IsClosed) return;
            VelaUiHost.InvalidateAllOpenWindowsTheme();
            _themeService?.NotifySystemVariantChanged();
        });
        themeState.FontSettingsChanged += OnFontSettingsChanged;

        ApplyPersistedPreferences(session);
        StartupTrace.Mark("Settings");

        QuickCommandLoadResult? quickCommandLoad = null;
        if (_services.GetService<IQuickCommandRepository>() is { } quickCommandRepository)
        {
            quickCommandLoad = quickCommandRepository.LoadAsync().GetAwaiter().GetResult();
        }
        StartupTrace.Mark("QuickCommands");

        MainWindowViewModel viewModel = _services.GetRequiredService<MainWindowViewModel>();
        VelaUiHost.MainViewModel = viewModel;
        StartupTrace.Mark("MainWindowViewModel");

        if (_startupSettings is { } startupSettings)
        {
            viewModel.PrepareForStartup(startupSettings);
        }
        if (_services.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } lockPaths
            && File.Exists(lockPaths.SecretKeyFile + Infrastructure.Persistence.MasterKeyResolver.HeaderSuffix))
        {
            viewModel.BeginProvisionalLockScreen();
        }

        var mainWindow = new MainWindow(viewModel, session);
        if (_startupSettings is { } startupAppearanceSettings)
        {
            mainWindow.ApplyStartupAppearance(startupAppearanceSettings);
        }
        StartupTrace.Mark("MainWindowView");

        ApplyStartupWindowState(session, _startupSettings);
        session.Mount(mainWindow, ownsComponent: true);

        using IDisposable inputHook = AttachWindowInputRouting(session, mainWindow);
        using IDisposable? systemThemeWatch = OperatingSystem.IsWindows()
            ? VelaUiDispatcher.StartPeriodic(TimeSpan.FromSeconds(2), () =>
            {
                if (session.IsClosed || _themeService.CurrentTheme != UiThemeCatalog.SystemThemeId
                    || _systemPrefersDark == SplashScreen.SystemPrefersDark())
                {
                    return;
                }
                ApplyThemeAndAccent(session);
                viewModel.NotifySystemThemeChanged();
                _themeService.NotifySystemVariantChanged();
            })
            : null;

        var firstFrameHandled = false;
        void RevealMainWindowIfHidden()
        {
            if (!hideUntilFirstFrame)
            {
                return;
            }
            hideUntilFirstFrame = false;
            session.Backend.Flush();
            float targetOpacity = Math.Clamp((_startupSettings?.Appearance.WindowOpacityPercent ?? 100) / 100f, 0.1f, 1f);
            _ = session.Window.TrySetWindowOpacity(targetOpacity);
            SetWindowCloaked(session.Window.NativeWindowHandle, cloaked: false);
            session.Pipeline.RequestFrame();
            _ = session.Window.TryActivate();
        }

        void OnFirstFrame(FrameMetrics _)
        {
            if (firstFrameHandled)
            {
                return;
            }
            firstFrameHandled = true;
            session.FrameRendered -= OnFirstFrame;
            RevealMainWindowIfHidden();
            SplashScreen.Close();
            StartupTrace.Mark("FirstFrame");
            StartupTrace.WriteSummaryOnce();
            FirstFrameSignal.Signal();
            mainWindow.NotifyOpened();
        }
        session.FrameRendered += OnFirstFrame;

        session.Closing += _ => FireAndForget.Run(viewModel.XServer.StopAsync);

        // 显式指定独立数据目录的自动化会话不能改写用户的启动项、协议注册或清理日常会话缓存。
        bool isolatedRun = VelaShellStartupArguments.Current.DataRoot is not null
            && (desktopApp.Options.Headless || desktopApp.Options.AutoExitAfterFrames > 0);
        if (!isolatedRun)
        {
            StartupRegistration.Apply(_startupSettings?.General.LaunchAtStartup == true);
            _ = UrlProtocolRegistration.ApplyAsync(_startupSettings?.Security.RegisterUrlProtocols == true);
            WireExternalLaunch(session, viewModel);
            ScheduleStartupHousekeeping(_startupSettings);
            WireTrayIcon(session, mainWindow);
        }

        if (!isolatedRun && _startupSettings?.XServer.StartOnLaunch == true && viewModel.XServer.IsSupported)
        {
            FireAndForget.Run(viewModel.XServer.StartAsync);
        }

        if (!isolatedRun && _services.GetService<IGistSyncService>() is { } syncService)
        {
            WireAutoSync(
                syncService,
                _services.GetService<ISettingsService>(),
                _services.GetService<IQuickCommandRepository>(),
                markLocalChangedFirst: quickCommandLoad?.Migrated == true,
                layoutTemplates: _services.GetService<LayoutTemplateStore>());
        }

        if (_services.GetService<IMasterPasswordService>() is { } masterPassword
            && _services.GetService<ISettingsService>() is { } autoLockSettings)
        {
            _autoLock = new(
                masterPassword,
                () => autoLockSettings.CurrentSnapshot,
                VelaShell.Services.MasterPassword.SystemSessionLockProbes.ForCurrentPlatform());
            _autoLock.Start();
        }

        if (!isolatedRun && _services.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } storagePaths)
        {
            _ = Task.Run(() => HostRegistrationService.Register(storagePaths));
        }

        if (Environment.GetEnvironmentVariable("VELASHELL_DISABLE_PLUGINS") != "1"
            && _services.GetService<Infrastructure.Plugins.PluginManager>() is { } pluginManager)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await FirstFrameSignal.WaitAsync(TimeSpan.FromSeconds(10));
                    await pluginManager.StartAsync();
                    await VelaUiDispatcher.InvokeAsync(async () =>
                    {
                        await mainWindow.PromptForPluginUpgradeAsync(pluginManager);
                        return true;
                    });
                }
                catch (Exception ex)
                {
                    VelaShellLog.LogWarning(ex, "Plugin startup failed");
                }
            });
        }

        StartupTrace.Mark("MainWindowReady");
        try
        {
            return session.Run();
        }
        finally
        {
            if (hideUntilFirstFrame)
            {
                SetWindowCloaked(session.Window.NativeWindowHandle, cloaked: false);
            }
            themeState.FontSettingsChanged -= OnFontSettingsChanged;
            session.FrameRendered -= OnFirstFrame;
            ExternalLaunchInbox.Detach();
            _launchChannel?.Dispose();
            _launchChannel = null;
            _trayIconService?.Dispose();
            _trayIconService = null;
            VelaUiHost.TrayIconActive = false;
            VelaUiHost.SetTrayHiddenNotifier(null);
            _autoLock?.Dispose();
            _autoLock = null;
            RemoteEditSessionManager.CleanupAll();
            CloseTerminalBridgesOnExit(viewModel);
            DisposeServicesOnExit();
            VelaUiHost.Detach();
            RxSchedulers.MainThreadScheduler = previousMainThreadScheduler;
        }
    }

    /// <summary>
    /// 安装窗口级输入转发与键盘快捷键拦截器:
    /// ① 通知 <see cref="Services.MasterPassword.MasterPasswordAutoLock" /> 用户活跃;
    /// ② 先经 <see cref="MainWindow.TryHandleWindowVirtualKeyDown" /> 匹配 <see cref="ShortcutScope.Window" />
    ///    绑定、分屏窗格移焦及聚焦终端的 <c>Tab</c> 透传(不让焦点循环抢走终端 Tab);
    /// ③ 未消费的事件照常转发到 <see cref="WowUIDesktopSession.Input" />。
    /// </summary>
    private ActionDisposable AttachWindowInputRouting(WowUIDesktopSession session, MainWindow mainWindow)
    {
        var window = session.Window;
        var router = session.Input;

        void OnPointerMoved(float x, float y)
        {
            _autoLock?.NotifyUserActivity();
            router.OnPointerMoved(x, y);
        }

        void OnPointerDown(float x, float y)
        {
            _autoLock?.NotifyUserActivity();
            router.OnPointerDown(x, y);
        }

        void OnPointerUp(float x, float y) => router.OnPointerUp(x, y);
        void OnPointerDoubleClick(float x, float y)
        {
            _autoLock?.NotifyUserActivity();
            router.OnPointerDoubleClick(x, y);
        }

        void OnPointerButtonDown(DesktopPointerEvent evt)
        {
            _autoLock?.NotifyUserActivity();
            router.OnPointerButtonDown(evt);
        }

        void OnPointerButtonUp(DesktopPointerEvent evt) => router.OnPointerButtonUp(evt);

        void OnPointerButtonDoubleClick(DesktopPointerEvent evt)
        {
            _autoLock?.NotifyUserActivity();
            router.OnPointerButtonDoubleClick(evt);
        }

        void OnPointerCaptureLost() => router.OnPointerCaptureLost();

        void OnMouseWheel(MouseWheelEvent wheel)
        {
            _autoLock?.NotifyUserActivity();
            router.OnMouseWheel(wheel);
        }

        void OnVirtualKeyDown(VirtualKey key, KeyModifiers modifiers)
        {
            _autoLock?.NotifyUserActivity();
            if (mainWindow.TryHandleWindowVirtualKeyDown(key, modifiers))
            {
                return;
            }
            router.OnVirtualKeyDown(key, modifiers);
        }

        void OnTextInput(string text)
        {
            _autoLock?.NotifyUserActivity();
            router.OnTextInput(text);
        }

        void OnExternalDragDrop(ExternalDragEventArgs args) => router.OnExternalDragDrop(args);

        window.PointerMoved += OnPointerMoved;
        window.PointerExited += router.OnPointerExited;
        window.VirtualKeyUp += router.OnVirtualKeyUp;
        window.PointerDown += OnPointerDown;
        window.PointerUp += OnPointerUp;
        window.PointerDoubleClick += OnPointerDoubleClick;
        window.PointerButtonDown += OnPointerButtonDown;
        window.PointerButtonUp += OnPointerButtonUp;
        window.PointerButtonDoubleClick += OnPointerButtonDoubleClick;
        window.PointerCaptureLost += OnPointerCaptureLost;
        window.MouseWheel += OnMouseWheel;
        window.VirtualKeyDown += OnVirtualKeyDown;
        window.TextInput += OnTextInput;
        window.ExternalDragDrop += OnExternalDragDrop;

        return new ActionDisposable(() =>
        {
            window.PointerMoved -= OnPointerMoved;
            window.PointerExited -= router.OnPointerExited;
            window.VirtualKeyUp -= router.OnVirtualKeyUp;
            window.PointerDown -= OnPointerDown;
            window.PointerUp -= OnPointerUp;
            window.PointerDoubleClick -= OnPointerDoubleClick;
            window.PointerButtonDown -= OnPointerButtonDown;
            window.PointerButtonUp -= OnPointerButtonUp;
            window.PointerButtonDoubleClick -= OnPointerButtonDoubleClick;
            window.PointerCaptureLost -= OnPointerCaptureLost;
            window.MouseWheel -= OnMouseWheel;
            window.VirtualKeyDown -= OnVirtualKeyDown;
            window.TextInput -= OnTextInput;
            window.ExternalDragDrop -= OnExternalDragDrop;
        });
    }

    private void WireTrayIcon(WowUIDesktopSession session, MainWindow mainWindow)
    {
        _trayIconService = new TrayIconService(session.Platform.SystemTray);
        _trayIconService.ShowRequested += () =>
            VelaUiDispatcher.Post(() =>
            {
                if (session.Window.IsMinimized)
                {
                    session.Window.Restore();
                }
            });
        _trayIconService.ExitRequested += mainWindow.ForceClose;
        _trayIconService.SetEnabled(_startupSettings?.General.MinimizeToTray == true);
        VelaUiHost.TrayIconActive = _trayIconService.IsActive;
        VelaUiHost.SetTrayHiddenNotifier(_trayIconService.NotifyHidden);

        if (_services?.GetService<ISettingsService>() is { } settingsService)
        {
            settingsService.SettingsSaved += settings =>
                VelaUiDispatcher.Post(() =>
                {
                    StartupRegistration.Apply(settings.General.LaunchAtStartup);
                    _ = UrlProtocolRegistration.ApplyAsync(settings.Security.RegisterUrlProtocols);
                    _trayIconService?.SetEnabled(settings.General.MinimizeToTray);
                    VelaUiHost.TrayIconActive = _trayIconService?.IsActive == true;
                });
        }
    }

    private void ScheduleStartupHousekeeping(AppSettings? settings)
    {
        int logRetentionDays = settings?.General.LogRetentionDays ?? 7;
        string? transferLogDirectory = settings?.Transfer.LogDirectory;
        int transferLogRetentionDays = settings?.Transfer.TransferLogRetentionDays ?? 7;
        IServiceProvider? services = _services;

        _ = Task.Run(() =>
        {
            SessionLogService.CleanupExpired(logRetentionDays);
            TransferLogService.CleanupExpired(transferLogDirectory, transferLogRetentionDays);
            if (services?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>() is { } storagePaths)
            {
                Infrastructure.Plugins.PluginPackageDownloads.Sweep(storagePaths.PluginUpdateDirectory);
            }
            StagedRelaySource.SweepStale();
            Infrastructure.XServer.SftpXServerDragDownloader.CleanupStaleDownloads();
            LegacyRemoteDragCache.Sweep();
            BuiltInEditTempFiles.SweepStale(BuiltInEditTempFiles.TempBase, DateTime.UtcNow);
            RemoteEditDrafts.SweepStaleClean(
                RemoteEditSessionManager.TempRoot,
                DateTime.UtcNow,
                [.. RemoteEditSessionManager.ActiveSessions.Select(static s => Path.GetDirectoryName(s.LocalPath)!)]);
        });

        if (services?.GetService<ISessionRecordingStore>() is { } recordingStore)
        {
            _ = Task.Run(() => recordingStore.CleanupExpiredAsync(logRetentionDays));
        }

        if (services is not null)
        {
            int auditRetentionDays = settings?.Security.AuditLogRetentionDays
                ?? SecurityOptions.DefaultAuditLogRetentionDays;
            FireAndForget.Run(() => AuditRetention.PruneAsync(
                services.GetService<IAuditLogService>(),
                services.GetService<IRecentConnectionService>(),
                auditRetentionDays));
        }
    }

    private void WireExternalLaunch(WowUIDesktopSession session, MainWindowViewModel viewModel)
    {
        var coordinator = new ExternalLaunchCoordinator(
            viewModel,
            _services?.GetService<ISettingsService>(),
            _services?.GetService<ISessionRepository>(),
            _services?.GetService<IAuditLogService>(),
            () => session);
        ExternalLaunchInbox.Attach(request =>
            VelaUiDispatcher.Post(() => _ = coordinator.HandleAsync(request)));
        string storageRoot = _services?.GetService<Infrastructure.Persistence.VelaShellStoragePaths>()?.RootDirectory
            ?? new Infrastructure.Persistence.VelaShellStoragePaths().RootDirectory;
        _launchChannel = SingleInstanceLaunchChannel.StartServer(storageRoot, ExternalLaunchInbox.Publish);
    }

    /// <summary>自动同步接线(设置 → 云同步)。</summary>
    internal void WireAutoSync(
        IGistSyncService syncService,
        ISettingsService? settingsService,
        IQuickCommandRepository? quickCommandRepository,
        bool markLocalChangedFirst = false,
        LayoutTemplateStore? layoutTemplates = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (markLocalChangedFirst)
                {
                    await syncService.MarkLocalChangedAsync();
                }
                SyncSettings config = await syncService.GetSyncSettingsAsync();
                if (config is { Enabled: true, AutoSync: true })
                {
                    SyncResult result = await syncService.SyncNowAsync();
                    if (!result.Success)
                    {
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
        quickCommandRepository?.Changed += (_, _) => QueueAutoSyncUnlessApplyingRemote(syncService);
        layoutTemplates?.Changed += (_, _) => QueueAutoSyncUnlessApplyingRemote(syncService, markLocalChanged: false);
    }

    private void QueueAutoSyncUnlessApplyingRemote(IGistSyncService syncService, bool markLocalChanged = true)
    {
        if (!syncService.IsApplyingRemote)
        {
            QueueAutoSync(syncService, markLocalChanged);
        }
    }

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
                if (!_syncDebounce.TrySwapNew(out CancellationToken token))
                {
                    return;
                }
                Task delay = Task.Delay(AutoSyncDebounce, token);
                await delay.ContinueWith(
                    static _ => { },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                if (delay.IsCanceled)
                {
                    return;
                }
                if (!_syncDebounce.TryStartCurrent(() => syncService.SyncNowAsync(CancellationToken.None), token, out Task? syncTask))
                {
                    return;
                }
                await syncTask!;
            }
            catch (OperationCanceledException)
            {
                // 被更晚的保存取代,正常。
            }
            catch
            {
                // 自动推送失败静默。
            }
        });
    }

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
            Task.WhenAll([.. bridges.Select(bridge => bridge.DisposeAsync().AsTask())])
                .Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 尽力关闭:绝不阻塞或中断退出路径。
        }
    }

    private void DisposeServicesOnExit()
    {
        _syncDebounce.Shutdown();
        IServiceProvider? provider = _services;
        _services = null;
        if (provider is null)
        {
            return;
        }
        Infrastructure.Persistence.SonnetDbEngine? engine =
            provider.GetService<Infrastructure.Persistence.SonnetDbEngine>();
        try
        {
            if (provider is IAsyncDisposable asyncDisposable)
            {
                asyncDisposable.DisposeAsync().AsTask().Wait(ServiceDisposeBudget);
            }
            else if (provider is IDisposable disposable)
            {
                Task.Run(disposable.Dispose).Wait(ServiceDisposeBudget);
            }
        }
        catch
        {
            // 尽力关闭:绝不阻塞或中断退出路径。
        }
        FlushDatabaseOnExit(engine);
    }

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
            // 尽力关闭。
        }
    }

    private void ApplyPersistedPreferences(WowUIDesktopSession session)
    {
        if (_services is null)
        {
            return;
        }
        try
        {
            AppSettings settings = _services
                .GetRequiredService<ISettingsService>()
                .GetStartupSnapshot();
            _startupSettings = settings;
            _ = Task.Run(() => Infrastructure.Persistence.StartupAppearance.Mirror(
                settings,
                new Infrastructure.Persistence.VelaShellStoragePaths().StartupAppearanceFile));
            _services
                .GetRequiredService<ILocalizationService>()
                .SetLanguage(settings.Language);
            if (UiThemeCatalog.IsValidId(settings.Theme))
            {
                _themeService?.SetTheme(settings.Theme);
            }
            if (!string.IsNullOrWhiteSpace(settings.AccentColor))
            {
                _themeService?.SetAccent(settings.AccentColor);
            }
            ApplyThemeAndAccent(session);
        }
        catch
        {
            ApplyThemeAndAccent(session);
        }
    }

    private void ApplyThemeAndAccent(WowUIDesktopSession session)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => ApplyThemeAndAccent(session));
            return;
        }
        if (session.IsClosed) return;

        // 「跟随系统」不能取前一次手选主题的明暗。先换令牌，再让终端和插件读取新配色。
        if (OperatingSystem.IsWindows() && _themeService?.CurrentTheme == UiThemeCatalog.SystemThemeId)
        {
            _systemPrefersDark = SplashScreen.SystemPrefersDark();
        }
        UiTheme resolved = UiThemeCatalog.Resolve(_themeService?.CurrentTheme, _systemPrefersDark);
        ThemeTokenApplier.Apply(resolved, _themeService?.AccentColor);
        VelaUiHost.InvalidateAllOpenWindowsTheme();
    }

    private static void ApplyStartupWindowState(WowUIDesktopSession session, AppSettings? settings)
    {
        if (settings is null)
        {
            return;
        }
        switch (settings.Appearance.StartupWindowState)
        {
            case "maximized":
                session.Window.Maximize();
                break;
            case "default":
                break;
            default:
                AppearanceOptions a = settings.Appearance;
                if (a is { LastWindowX: int x, LastWindowY: int y })
                {
                    _ = MainWindowPlacement.TryRestorePosition(session, new WindowPoint(x, y));
                }
                if (a.LastWindowMaximized)
                {
                    session.Window.Maximize();
                }
                break;
        }
    }

    /// <summary>只把 WowUI 桌面选项识别的命令行参数传给 WowUIDesktopApplicationBuilder,防止 VelaShell 自有开关触发配置解析异常。</summary>
    private static string[] ExtractWowUiArguments(string[] args)
    {
        if (args.Length == 0)
        {
            return [];
        }
        var filtered = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(arg);
                continue;
            }
            if (arg.StartsWith("--WowUI:", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--smoke-test=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--screenshot=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--fps=", StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(arg);
                continue;
            }
            if ((string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(arg, "--screenshot", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(arg, "--fps", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Length)
            {
                filtered.Add(arg);
                filtered.Add(args[++i]);
            }
        }
        return [.. filtered];
    }
}
