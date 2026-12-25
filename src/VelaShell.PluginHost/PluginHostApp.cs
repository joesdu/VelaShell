using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.PluginHost;

/// <summary>
/// 插件进程的 WowUI + ArcDesign 运行时协调器:管理共享 <see cref="ArcConfigProvider" />、
/// UI 线程派发器与多窗口管理器,主题明暗与宿主令牌快照跟随宿主(握手快照 + theme/tokens 通知)。
/// </summary>
internal static class PluginHostApp
{
    private static readonly Lock Gate = new();

    private static WowUIDesktopSession? _coordinatorSession;
    private static IUiDispatcher? _dispatcher;
    private static IWowUIWindowManager? _windowManager;
    private static ArcConfigProvider? _themeProvider;
    private static Action? _wakeLoop;
    private static CancellationTokenSource? _runtimeCts;
    private static ILogger _logger = NullLogger.Instance;
    private static bool _hasEverAttached;

    private static bool _isDark = true;
    private static ColorRgba? _accentSeed;
    private static ArcGlobalTokenPatch _tokenPatch;

    /// <summary>当前进程共享的 ArcDesign 主题提供器(仅在非 worker 模式附着后非空)。</summary>
    internal static ArcConfigProvider? ThemeProvider
    {
        get
        {
            lock (Gate)
            {
                return _themeProvider;
            }
        }
    }

    /// <summary>当前进程的多窗口管理器(仅在非 worker 模式附着后非空)。</summary>
    internal static IWowUIWindowManager? WindowManager
    {
        get
        {
            lock (Gate)
            {
                return _windowManager;
            }
        }
    }

    /// <summary>主 UI 线程的派发器(仅在非 worker 模式附着后非空)。</summary>
    internal static IUiDispatcher? Dispatcher
    {
        get
        {
            lock (Gate)
            {
                return _dispatcher;
            }
        }
    }

    /// <summary>协调器是否处于运行态。</summary>
    internal static bool IsRunning
    {
        get
        {
            lock (Gate)
            {
                return _dispatcher is not null;
            }
        }
    }

    /// <summary>在 UI 线程附着协调会话、窗口管理器与共享主题提供器,并立刻同步已缓存的宿主主题。</summary>
    internal static void Attach(
        WowUIDesktopSession coordinatorSession,
        IWowUIWindowManager windowManager,
        ArcConfigProvider themeProvider,
        Action wakeLoop,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(coordinatorSession);
        ArgumentNullException.ThrowIfNull(windowManager);
        ArgumentNullException.ThrowIfNull(themeProvider);
        ArgumentNullException.ThrowIfNull(wakeLoop);

        CancellationTokenSource? previousCts;
        lock (Gate)
        {
            previousCts = _runtimeCts;
            _runtimeCts = new CancellationTokenSource();
            _coordinatorSession = coordinatorSession;
            _dispatcher = coordinatorSession.Dispatcher;
            _windowManager = windowManager;
            _themeProvider = themeProvider;
            _wakeLoop = wakeLoop;
            _logger = logger ?? NullLogger.Instance;
            _hasEverAttached = true;
        }
        previousCts?.Dispose();

        // 立刻在当前 UI 线程把握手前或早期收到的主题状态落到 ArcConfigProvider。
        ApplyThemeOnUiThread();
    }

    /// <summary>在协调循环退出时解除附着并取消仍在排队的 UI 调用。</summary>
    internal static void Detach(WowUIDesktopSession coordinatorSession)
    {
        CancellationTokenSource? ctsToCancel = null;
        lock (Gate)
        {
            if (!ReferenceEquals(_coordinatorSession, coordinatorSession))
            {
                return;
            }
            _coordinatorSession = null;
            _dispatcher = null;
            _windowManager = null;
            _themeProvider = null;
            _wakeLoop = null;
            ctsToCancel = _runtimeCts;
            _runtimeCts = null;
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            finally
            {
                ctsToCancel.Dispose();
            }
        }
    }

    /// <summary>
    /// 把宿主的明暗基底应用到本进程(任意线程可调)。
    /// <para>
    /// 参数是已解析的布尔而非主题名,避免具名主题("tokyo-night"、"nord" 等)无法靠关键字判断明暗。
    /// </para>
    /// </summary>
    public static void ApplyHostTheme(bool isDark) => ApplyHostTheme(isDark, accentColorHex: null);

    /// <summary>把宿主的明暗基底与可选强调色应用到本进程(任意线程可调)。</summary>
    internal static void ApplyHostTheme(bool isDark, string? accentColorHex)
    {
        ColorRgba? parsedAccent = null;
        if (!string.IsNullOrWhiteSpace(accentColorHex)
            && PluginHostThemeTokens.TryParseHostColor(accentColorHex, out ColorRgba accent))
        {
            parsedAccent = accent;
        }

        lock (Gate)
        {
            _isDark = isDark;
            if (parsedAccent.HasValue)
            {
                _accentSeed = parsedAccent.Value;
            }
        }

        PostToUi(ApplyThemeOnUiThread);
    }

    /// <summary>把宿主下发的令牌补丁与可选明暗/强调色更新到共享 <see cref="ArcConfigProvider" />。</summary>
    internal static void ApplyThemeTokens(
        ArcGlobalTokenPatch patch,
        bool? isDark = null,
        ColorRgba? accentSeed = null)
    {
        lock (Gate)
        {
            if (isDark.HasValue)
            {
                _isDark = isDark.Value;
            }
            if (accentSeed.HasValue)
            {
                _accentSeed = accentSeed.Value;
            }
            _tokenPatch = patch;
        }

        PostToUi(ApplyThemeOnUiThread);
    }

    /// <summary>向 UI 线程投递一条无返回值工作项并立刻唤醒空闲循环;未附着时静默跳过。</summary>
    internal static void PostToUi(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        IUiDispatcher? dispatcher;
        Action? wake;
        lock (Gate)
        {
            dispatcher = _dispatcher;
            wake = _wakeLoop;
        }

        if (dispatcher is null)
        {
            return;
        }

        dispatcher.Post(action);
        wake?.Invoke();
    }

    /// <summary>在 UI 线程执行 <paramref name="action" /> 并等待其完成。</summary>
    internal static async ValueTask InvokeOnUiAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        _ = await InvokeOnUiAsync(() =>
        {
            action();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>在 UI 线程执行 <paramref name="func" /> 并返回其结果;进程停机时以取消异常退出。</summary>
    internal static async ValueTask<T> InvokeOnUiAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);

        IUiDispatcher? dispatcher;
        Action? wake;
        CancellationToken runtimeToken;
        bool wasAttached;
        lock (Gate)
        {
            dispatcher = _dispatcher;
            wake = _wakeLoop;
            runtimeToken = _runtimeCts?.Token ?? CancellationToken.None;
            wasAttached = _hasEverAttached;
        }

        if (dispatcher is null)
        {
            if (wasAttached)
            {
                throw new OperationCanceledException("PluginHost UI loop has shut down.");
            }
            throw new InvalidOperationException("PluginHost WowUI runtime is not initialized.");
        }

        if (dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return func();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runtimeToken);
        linked.Token.ThrowIfCancellationRequested();

        Task<T> pending = dispatcher.InvokeAsync(func, linked.Token).AsTask();
        wake?.Invoke();
        try
        {
            return await pending.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = pending.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>唤醒主 UI 线程协调循环(以及已打开的原生子窗口)。</summary>
    internal static void WakeUiLoop()
    {
        Action? wake;
        lock (Gate)
        {
            wake = _wakeLoop;
        }
        wake?.Invoke();
    }

    private static void ApplyThemeOnUiThread()
    {
        ArcConfigProvider? provider;
        IWowUIWindowManager? windowManager;
        bool isDark;
        ColorRgba? accentSeed;
        ArcGlobalTokenPatch patch;
        ILogger logger;

        lock (Gate)
        {
            provider = _themeProvider;
            windowManager = _windowManager;
            isDark = _isDark;
            accentSeed = _accentSeed;
            patch = _tokenPatch;
            logger = _logger;
        }

        if (provider is null)
        {
            return;
        }

        try
        {
            ArcThemeConfig baseConfig = isDark ? ArcThemeConfig.DarkCompact : ArcThemeConfig.LightCompact;
            ArcThemeConfig nextConfig = baseConfig with
            {
                CustomAccentSeed = accentSeed ?? baseConfig.CustomAccentSeed,
                FontSize = patch.TypeBase.HasValue ? patch.TypeBase.Value : baseConfig.FontSize,
            };

            provider.UpdateTheme(nextConfig, patch);

            // 即使 ResolvedTheme 结构值相同(例如同为暗色但切换了不同具名主题的 Vela* 补丁),
            // 也显式使全部已打开窗口的主题失效并请求重绘。
            if (windowManager is not null)
            {
                IReadOnlyList<WowUIDesktopSession> openWindows = windowManager.OpenWindows;
                for (int i = 0; i < openWindows.Count; i++)
                {
                    WowUIDesktopSession session = openWindows[i];
                    if (!session.IsClosed)
                    {
                        session.Context.InvalidateTheme();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to apply host theme to ArcConfigProvider.");
        }
    }
}
