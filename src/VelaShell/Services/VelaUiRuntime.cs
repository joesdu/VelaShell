using System.Diagnostics;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Logging;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Hosting;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services;

/// <summary>
/// 宿主统一的 UI 线程调度入口：封装 WowUI 的 <see cref="IUiDispatcher" />，
/// 在应用运行期指向主窗口会话调度器，在单元测试或未附着会话时安全回退为同步执行。
/// </summary>
public static class VelaUiDispatcher
{
    private static readonly ILogger Log = AppLog.For("VelaUiDispatcher");
    private static readonly Lock FallbackGate = new();
    private static volatile IUiDispatcher? _current;

    /// <summary>当前附着的 UI 调度器；未附着时为 <c>null</c>。</summary>
    public static IUiDispatcher? Current => _current;

    /// <summary>附着（或替换）当前主 UI 调度器。</summary>
    public static void Attach(IUiDispatcher? dispatcher) => _current = dispatcher;

    /// <summary>判断当前线程是否已在 UI 线程上。</summary>
    public static bool CheckAccess() => _current?.CheckAccess() ?? true;

    /// <summary>投递回调到 UI 线程异步执行。</summary>
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_current is { } dispatcher)
        {
            dispatcher.Post(action);
            return;
        }
        lock (FallbackGate)
        {
            action();
        }
    }

    /// <summary>在 UI 线程执行回调并等待完成。</summary>
    public static Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_current is not { } dispatcher || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    /// <summary>在 UI 线程执行带返回值的回调并等待结果。</summary>
    public static Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (_current is not { } dispatcher || dispatcher.CheckAccess())
        {
            return Task.FromResult(func());
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    /// <summary>在 UI 线程执行异步委托并等待其完成。</summary>
    public static async Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (_current is not { } dispatcher || dispatcher.CheckAccess())
        {
            return await func().ConfigureAwait(false);
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() => _ = RunAsync(func, tcs));
        return await tcs.Task.ConfigureAwait(false);

        static async Task RunAsync(Func<Task<T>> body, TaskCompletionSource<T> completion)
        {
            try
            {
                T result = await body();
                completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }
    }

    /// <summary>创建一个在 UI 线程触发的周期性计时器。</summary>
    public static IDisposable StartPeriodic(TimeSpan interval, Action tick, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(tick);
        TimeProvider provider = timeProvider ?? TimeProvider.System;
        var stateObj = new TimerState(tick, null);
        ITimer timer = provider.CreateTimer(
            static state =>
            {
                var box = (TimerState)state!;
                if (Volatile.Read(ref box.Disposed) != 0)
                {
                    return;
                }
                Post(() =>
                {
                    if (Volatile.Read(ref box.Disposed) != 0)
                    {
                        return;
                    }
                    try
                    {
                        box.Tick();
                    }
                    catch (Exception ex)
                    {
                        Log.LogWarning("Periodic UI timer callback failed: {Error}", ex.Message);
                    }
                });
            },
            stateObj,
            interval,
            interval);
        stateObj.Timer = timer;
        return stateObj;
    }

    /// <summary>在延迟后于 UI 线程触发一次性回调。</summary>
    public static IDisposable RunOnce(TimeSpan delay, Action action, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        TimeProvider provider = timeProvider ?? TimeProvider.System;
        var stateObj = new TimerState(action, null);
        ITimer timer = provider.CreateTimer(
            static state =>
            {
                var box = (TimerState)state!;
                if (Interlocked.Exchange(ref box.Disposed, 1) != 0)
                {
                    return;
                }
                box.Timer?.Dispose();
                Post(() =>
                {
                    try
                    {
                        box.Tick();
                    }
                    catch (Exception ex)
                    {
                        Log.LogWarning("One-shot UI timer callback failed: {Error}", ex.Message);
                    }
                });
            },
            stateObj,
            delay,
            Timeout.InfiniteTimeSpan);
        stateObj.Timer = timer;
        return stateObj;
    }

    private sealed class TimerState(Action tick, ITimer? timer) : IDisposable
    {
        public Action Tick { get; } = tick;
        public ITimer? Timer { get; set; } = timer;
        public int Disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref Disposed, 1) == 0)
            {
                Timer?.Dispose();
            }
        }
    }
}

/// <summary>
/// 运行期宿主 UI 上下文单例：集中暴露当前 WowUI 桌面会话、窗口管理器、
/// <see cref="ArcConfigProvider" />、<see cref="VelaThemeState" /> 及平台服务（剪贴板、文件对话框、托盘、通知）。
/// </summary>
public static class VelaUiHost
{
    private static readonly ILogger Log = AppLog.For("VelaUiHost");
    private static readonly InMemoryClipboard FallbackClipboard = new();
    private static readonly VelaThemeState DefaultThemeState = new();

    private static volatile IWowUIDesktopServices? _desktop;
    private static volatile WowUIDesktopSession? _mainSession;
    private static volatile IWowUIWindowManager? _windows;
    private static volatile ArcConfigProvider? _arcConfig;
    private static volatile VelaThemeState? _themeState;
    private static volatile IServiceProvider? _services;
    private static volatile IClipboard? _clipboardOverride;
    private static volatile IFileDialogService? _fileDialogsOverride;
    private static volatile ViewModels.MainWindowViewModel? _mainViewModel;
    private static volatile bool _trayIconActive;
    private static volatile Action? _notifyTrayHidden;

    /// <summary>当前桌面平台服务。</summary>
    public static IWowUIDesktopServices? Desktop => _desktop;

    /// <summary>当前主窗口会话。</summary>
    public static WowUIDesktopSession? MainSession => _mainSession;

    /// <summary>当前多窗口管理器。</summary>
    public static IWowUIWindowManager? Windows => _windows ?? (_desktop is { IsRunning: true } d ? d.Windows : null);

    /// <summary>当前主窗口渲染管线。</summary>
    public static RenderFramePipeline? MainPipeline => _mainSession?.Pipeline;

    /// <summary>当前主窗口 UI 上下文。</summary>
    public static WowUIContext? MainContext => _mainSession?.Context;

    /// <summary>应用级 Arc Design 主题配置提供者。</summary>
    public static ArcConfigProvider? ArcConfig => _arcConfig;

    /// <summary>应用级 VelaShell 语义主题状态。</summary>
    public static VelaThemeState ThemeState => _themeState ?? DefaultThemeState;

    /// <summary>应用 DI 容器。</summary>
    public static IServiceProvider? Services => _services;

    /// <summary>当前主窗口视图模型。</summary>
    public static ViewModels.MainWindowViewModel? MainViewModel
    {
        get => _mainViewModel;
        set => _mainViewModel = value;
    }

    /// <summary>当前有效剪贴板服务。</summary>
    public static IClipboard Clipboard =>
        _clipboardOverride
        ?? (_mainSession is { IsClosed: false } s ? s.Platform.Clipboard : null)
        ?? (_desktop is { IsRunning: true } d ? d.Clipboard : null)
        ?? FallbackClipboard;

    /// <summary>当前有效文件对话框服务。</summary>
    public static IFileDialogService FileDialogs =>
        _fileDialogsOverride
        ?? (_mainSession is { IsClosed: false } s ? s.FileDialogs : null)
        ?? (_desktop is { IsRunning: true } d ? d.FileDialogs : null)
        ?? UnsupportedFileDialogService.Instance;

    /// <summary>当前系统托盘服务。</summary>
    public static ISystemTrayIcon? SystemTray =>
        _mainSession is { IsClosed: false } s ? s.Platform.SystemTray : (_desktop is { IsRunning: true } d ? d.SystemTray : null);

    /// <summary>当前系统通知中心。</summary>
    public static INotificationCenter? Notifications =>
        _mainSession is { IsClosed: false } s ? s.Platform.Notifications : (_desktop is { IsRunning: true } d ? d.Notifications : null);

    /// <summary>托盘图标当前是否激活。</summary>
    public static bool TrayIconActive
    {
        get => _trayIconActive;
        set => _trayIconActive = value;
    }

    /// <summary>注册托盘隐藏提示回调。</summary>
    public static void SetTrayHiddenNotifier(Action? notifier) => _notifyTrayHidden = notifier;

    /// <summary>触发托盘隐藏提示。</summary>
    public static void NotifyTrayHidden() => _notifyTrayHidden?.Invoke();

    /// <summary>附着运行期 WowUI 宿主实例。</summary>
    public static void Attach(
        IServiceProvider? services,
        IWowUIDesktopServices? desktop,
        WowUIDesktopSession? mainSession,
        ArcConfigProvider? arcConfig,
        VelaThemeState? themeState)
    {
        _services = services;
        _desktop = desktop;
        _mainSession = mainSession;
        _windows?.WindowOpened -= VelaPopupStyles.Attach;
        _windows = desktop is { IsRunning: true } ? desktop.Windows : _windows;
        _windows?.WindowOpened += VelaPopupStyles.Attach;
        _arcConfig = arcConfig;
        _themeState = themeState ?? _themeState ?? DefaultThemeState;
        if (mainSession is not null)
        {
            VelaUiDispatcher.Attach(mainSession.Dispatcher);
            VelaThemeState.Attach(mainSession.Arena, ThemeState);
            VelaPopupStyles.Attach(mainSession);
        }
    }

    /// <summary>按 <see cref="NodeArena" /> 解析所属的窗口会话（支持次级窗口挂载期间尚未赋值 <c>WindowSession</c> 的阶段）。</summary>
    public static WowUIDesktopSession? TryGetSession(NodeArena? arena)
    {
        if (arena is null)
        {
            return null;
        }
        if (_mainSession is { IsClosed: false } main && ReferenceEquals(main.Arena, arena))
        {
            return main;
        }
        if (Windows is { } windows)
        {
            IReadOnlyList<WowUIDesktopSession> open = windows.OpenWindows;
            for (int i = 0; i < open.Count; i++)
            {
                WowUIDesktopSession session = open[i];
                if (!session.IsClosed && ReferenceEquals(session.Arena, arena))
                {
                    return session;
                }
            }
        }
        return null;
    }

    /// <summary>按 <see cref="NodeArena" /> 解析所属的窗口上下文，供跨窗口控件获取本窗口焦点管理器。</summary>
    public static WowUIContext? TryGetContext(NodeArena? arena) => TryGetSession(arena)?.Context;

    /// <summary>使主窗口与全部已打开次级窗口的主题缓存失效并请求重绘（覆盖仅 GlobalPatch/字号阶梯变化的场景）。</summary>
    public static void InvalidateAllOpenWindowsTheme()
    {
        WowUIDesktopSession? main = _mainSession;
        if (main is { IsClosed: false })
        {
            main.Context.InvalidateTheme();
        }
        if (Windows is { } windows)
        {
            IReadOnlyList<WowUIDesktopSession> open = windows.OpenWindows;
            for (int i = 0; i < open.Count; i++)
            {
                WowUIDesktopSession session = open[i];
                if (!session.IsClosed && !ReferenceEquals(session, main))
                {
                    session.Context.InvalidateTheme();
                }
            }
        }
    }

    /// <summary>配置测试用剪贴板/文件对话框替身。</summary>
    public static void SetTestOverrides(IClipboard? clipboard = null, IFileDialogService? fileDialogs = null)
    {
        _clipboardOverride = clipboard;
        _fileDialogsOverride = fileDialogs;
    }

    /// <summary>清理运行期引用（应用退出或测试收尾时调用）。</summary>
    public static void Detach()
    {
        _mainSession = null;
        _desktop = null;
        _windows?.WindowOpened -= VelaPopupStyles.Attach;
        _windows = null;
        _mainViewModel = null;
        _services = null;
        _arcConfig = null;
        _themeState = null;
        _clipboardOverride = null;
        _fileDialogsOverride = null;
        _trayIconActive = false;
        _notifyTrayHidden = null;
        VelaUiDispatcher.Attach(null);
    }

    /// <summary>用系统默认浏览器打开外部 URL（仅允许 http/https/mailto）。</summary>
    public static bool TryOpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.LogWarning("Open external URL {Url} failed: {Error}", uri.AbsoluteUri, ex.Message);
            return false;
        }
    }
}

/// <summary>
/// 模态对话框组件基类：为全部 20+ 对话框提供统一结果承诺、关闭通知与 Escape 取消语义。
/// </summary>
public abstract class VelaDialogComponent<TResult> : ArcComponentBase
{
    private readonly TaskCompletionSource<TResult?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _completed;

    /// <summary>承载此对话框的模态窗口会话（若有）。</summary>
    public WowUIDesktopSession? DialogSession { get; internal set; }

    /// <summary>所属窗口外框控制器（供自定义无边框标题栏拖动/关闭）。</summary>
    public IWindowChromeController? WindowController => DialogSession?.Window;

    /// <summary>对话框关闭后完成的结果任务。</summary>
    public Task<TResult?> ResultTask => _tcs.Task;

    /// <summary>对话框是否已结束。</summary>
    public bool IsCompleted => Volatile.Read(ref _completed) != 0;

    /// <summary>拖动无边框对话框头部以移动窗口。</summary>
    protected void BeginHeaderDrag(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || DialogSession?.Window is not { } controller)
        {
            return;
        }
        Views.WindowMoveDrag.BeginWindowMoveDrag(controller);
        evt.StopPropagation();
    }

    /// <summary>以指定结果关闭对话框。</summary>
    public void Close(TResult? result)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }
        _tcs.TrySetResult(result);
        DialogSession?.TryClose();
    }

    /// <summary>取消并关闭对话框（返回 <c>default</c>）。</summary>
    public void Cancel() => Close(default);
}

/// <summary>
/// 独立工具窗口组件基类：挂载在次级 <see cref="WowUIDesktopSession" /> 中并统一管理窗口关闭。
/// </summary>
public abstract class VelaToolWindowComponent : ArcComponentBase
{
    /// <summary>关联的次级窗口会话。</summary>
    public WowUIDesktopSession? WindowSession { get; internal set; }

    /// <summary>所属窗口外框控制器（供自定义无边框标题栏拖动、最小化、最大化与关闭）。</summary>
    public IWindowChromeController? WindowController => WindowSession?.Window;

    /// <summary>窗口已关闭时触发。</summary>
    public event Action? Closed;

    /// <summary>请求关闭当前工具窗口。</summary>
    public void RequestClose() => WindowSession?.TryClose(WindowCloseReason.User);

    /// <summary>拖动无边框窗口头部以移动窗口。</summary>
    protected void BeginHeaderDrag(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || WindowSession?.Window is not { } controller)
        {
            return;
        }
        Views.WindowMoveDrag.BeginWindowMoveDrag(controller);
        evt.StopPropagation();
    }

    /// <summary>是否显示右下角自绘缩放手柄（macOS 与最大化状态自动隐去）。</summary>
    protected bool ShowResizeGrip => !OperatingSystem.IsMacOS() && WindowSession?.Window.IsMaximized != true;

    /// <summary>拖动右下角缩放手柄进入原生窗口缩放。</summary>
    protected void BeginResizeBottomRight(RoutedEvent evt)
    {
        if (evt.PointerButton != 0 || WindowSession?.Window is not { IsMaximized: false } window)
        {
            return;
        }
        window.BeginResizeDrag(WindowResizeEdge.BottomRight);
        evt.StopPropagation();
    }

    /// <summary>最小化当前工具窗口。</summary>
    protected void MinimizeWindow() => WindowSession?.Window.Minimize();

    /// <summary>切换当前工具窗口最大化/还原。</summary>
    protected void ToggleWindowMaximize() => WindowSession?.Window.ToggleMaximize();

    internal void NotifyClosed() => Closed?.Invoke();
}

/// <summary>
/// 统一窗口宿主辅助类：在 WowUI 多窗口管理器中打开模态对话框与独立工具窗口。
/// </summary>
public static class VelaWindowHost
{
    /// <summary>将模态对话框组件以模态次级窗口呈现，并等待其返回结果。</summary>
    public static Task<TResult?> ShowModalAsync<TResult>(
        VelaDialogComponent<TResult> dialog,
        string title,
        int width = 520,
        int height = 380,
        float minWidth = 360f,
        float minHeight = 200f,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return VelaUiDispatcher.InvokeAsync(async () =>
        {
            IWowUIWindowManager? windows = VelaUiHost.Windows;
            WowUIDesktopSession? ownerSession = owner ?? VelaUiHost.MainSession;
            if (windows is null)
            {
                return await dialog.ResultTask;
            }
            var options = new WowUIWindowOpenOptions
            {
                Title = title,
                Width = width,
                Height = height,
                MinWidth = minWidth,
                MinHeight = minHeight,
                CenterOnScreen = true,
                ChromeMode = WindowChromeMode.Borderless,
                Owner = ownerSession,
                IsModal = ownerSession is not null,
                // 主窗口为了挂接快捷键拦截把 EnableInputRouting 设为 false，次级/模态窗口必须恢复为 true 才能响应点击和输入。
                ConfigureOptions = static o => o.EnableInputRouting = true
            };
            WowUIDesktopSession session = windows.OpenModal(_ => dialog, ownerSession, options);
            dialog.DialogSession = session;
            VelaThemeState.Attach(session.Arena, VelaUiHost.ThemeState);
            session.Closing += _ =>
            {
                if (!dialog.IsCompleted)
                {
                    dialog.Cancel();
                }
            };
            return await dialog.ResultTask;
        });
    }

    /// <summary>将独立工具窗口组件以次级窗口打开。</summary>
    public static WowUIDesktopSession? OpenToolWindow(
        VelaToolWindowComponent component,
        string title,
        int width = 900,
        int height = 620,
        float minWidth = 480f,
        float minHeight = 320f,
        WowUIDesktopSession? owner = null,
        WindowChromeMode chromeMode = WindowChromeMode.Borderless)
    {
        ArgumentNullException.ThrowIfNull(component);
        IWowUIWindowManager? windows = VelaUiHost.Windows;
        if (windows is null)
        {
            return null;
        }
        var options = new WowUIWindowOpenOptions
        {
            Title = title,
            Width = width,
            Height = height,
            MinWidth = minWidth,
            MinHeight = minHeight,
            CenterOnScreen = true,
            ChromeMode = chromeMode,
            Owner = owner,
            ConfigureOptions = static o => o.EnableInputRouting = true
        };
        WowUIDesktopSession session = windows.OpenWindow(_ => component, options);
        component.WindowSession = session;
        VelaThemeState.Attach(session.Arena, VelaUiHost.ThemeState);
        session.Closing += _ => component.NotifyClosed();
        return session;
    }
}
