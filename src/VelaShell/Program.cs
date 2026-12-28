using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Microsoft.Extensions.Logging;
using ReactiveUI.Avalonia;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Infrastructure.Startup;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.Splash;

// ReSharper disable InconsistentNaming

namespace VelaShell;

internal static partial class Program
{
    private static readonly ILogger Log = AppLog.For("VelaShell");

    // 整个进程生命周期内持有,以便第二次启动能检测到我们。退出时释放。
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    public static void Main(string[] args)
    {
        // 外置换版模式必须排在最前:此时跑的是暂存目录里解包出来的新版应用,它的活儿是
        // 无界面的几秒钟文件搬运,起 Avalonia 既没意义又会拖慢用户等待(见 UpdateRunner)。
        // 它等主进程退出后换版、拉起应用,然后本进程结束——不走下面任何一行。
        if (UpdateRunner.TryRun(args))
        {
            return;
        }

        // 插件开发与启动控制参数(--dev-root / --wait-debugger / --data-root / --newwin / --dev-watch)。
        // 必须排在任何一次存储路径解析之前:--data-root 连带切换单实例互斥键、数据库位置与
        // 全部数据文件,晚一步设就会有半套路径指向旧根。
        var startup = VelaShellStartupArguments.Parse(args);
        VelaShellStartupArguments.Current = startup;
        if (startup.DataRoot is { } dataRoot)
        {
            VelaShellStoragePaths.RootDirectoryOverride = dataRoot;
        }

        NormalizeWorkingDirectory();

        // 诊断日志要尽早挂上:它一挂,后面每一处日志(AppLog / ILogger → Serilog)都自动落盘。
        // 必须排在 --data-root 解析之后(日志跟着数据根走),排在异常守卫之前
        // (守卫要往里写崩溃记录)。自己内部全 try/catch,建不出目录也不会挡启动。
        DiagnosticLog.Initialize(new VelaShellStoragePaths().LogsDirectory);
        try
        {
            RunAfterLoggingInitialized(args, startup);
        }
        finally
        {
            DiagnosticLog.CloseAndFlush();
        }
    }

    private static void RunAfterLoggingInitialized(string[] args, VelaShellStartupArguments startup)
    {
        // 启动打点的第一个点。刻意排在日志初始化之后 —— 打点本身要落进日志才有意义;
        // 基准是进程创建时刻,所以这一点的数值里已经含了运行时初始化与 JIT 的开销。
        StartupTrace.Mark("Main");

        // 启用旧代码页(GBK、Big5、Shift_JIS 等)以支持终端编码选项。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        InstallGlobalExceptionGuards();

        // Xshell 兼容登录(-url / -f / ssh:// 协议关联):第三方安全软件、堡垒机网页是按 Xshell 的
        // 调用约定拉起终端的。解析放在这里,是因为下面的单实例分支要用它决定「转发还是提示」。
        ExternalLaunchRequest? launch = XshellLaunchParser.TryParse(args);

        // 每个用户只允许运行一个实例:SonnetDB 对其根目录锁与 WAL 持有独占锁,否则第二个进程会在启动时
        // 因文件被占用而抛出 IOException 崩溃。改为在启动前检测运行中的实例,并以友好提示干净退出。
        // 自更新后重启(--after-update)时,前一个进程仍在关闭中,因此等待其释放锁,而非立即退出。
        bool afterUpdate = args.Contains("--after-update", StringComparer.Ordinal);
        // SonnetDB 的独占锁与同一数据根下的 named launch pipe 都是单实例资源。
        // --newwin 因此禁止把互斥体直接跳过:只有显式指定不同的 --data-root 才能安全开第二个窗口。
        if (!TryAcquireSingleInstanceLock(afterUpdate ? TimeSpan.FromSeconds(15) : TimeSpan.Zero))
        {
            if (startup.NewWindow)
            {
                DiagnosticLog.WriteStartupFailure("--newwin was refused because its data root is already in use.");
                ShowMessage(Strings.Get("Boot_NewWindowRequiresDataRoot"), Strings.Get("Boot_StartupErrorTitle"));
                return;
            }
            // 已经有实例在跑:把这次拉起交给它(开标签页/唤到前台),自己干净退出。
            // 只有转发确实失败了才退回提示框 —— 否则用户在网页上点了登录,这边毫无反应。
            if (TryForwardToRunningInstance(launch))
            {
                return;
            }
            DiagnosticLog.WriteStartupFailure("Forwarding launch to the running instance failed.");
            ShowMessage(Strings.Get("Boot_AlreadyRunning"), "VelaShell");
            return;
        }
        if (launch is not null)
        {
            // 主窗口还没有,先入队;App 起来后 Attach 时一并放行。
            ExternalLaunchInbox.Publish(launch);
        }

        // 启动画面排在单实例守卫之后:第二次双击只是把已有窗口唤到前台,不该闪一下启动画面。
        // 它在自己的线程上画,主窗口第一帧画完时自己淡出(见 SplashScreen)。
        SplashScreen.Start();
        try
        {
            RunGuardedStartup(
                () =>
                {
                    // 首次运行新版时，先完整迁移旧 LocalAppData 数据。失败则中止启动，绝不能在
                    // 新目录另建一个空数据库，让用户误以为原数据丢失。
                    VelaShellDataMigration.MigrateIfNeeded(new VelaShellStoragePaths());
                    StartupTrace.Mark("DataMigration");
                    FinalizePendingUpdate();
                    StartupTrace.Mark("UpdateFinalize");

                    // 数据库在后台先开起来,与 Avalonia 平台初始化和 XAML 加载并行 ——
                    // 打点量出来那两件事各占 ~600 ms 与 ~760 ms,而后者完全不碰数据库。
                    // **必须排在数据迁移之后**:迁移要在旧目录还没人打开时搬完。
                    // DI 那边由 StartupWarmup.Claim 认领同一个实例(绝不能各开一个,SonnetDB 的锁是独占的)。
                    StartupWarmup.Begin(new VelaShellStoragePaths());
                    BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
                },
                onDatabaseLocked: ex =>
                {
                    // 数据库被别的进程占着,是可预期且用户自己能处理的情况,不该以崩溃收场。
                    // 上面的单实例守卫挡不住这一类:持锁者可能压根不是一个正常实例(Avalonia 预览器 /
                    // VS 设计器曾经就会 —— 见 App.Initialize 的设计期守卫),也可能是上一个实例
                    // 尚未退干净;两种情况下互斥锁都是空的。给一句说得清的提示后干净退出,不再 rethrow。
                    DiagnosticLog.WriteStartupFailure("Database locked at startup.", ex);
                    // 先收掉启动画面再弹框,否则提示框会被画面压在底下。
                    SplashScreen.Close(wait: true);
                    ShowMessage(Strings.Get("Boot_DatabaseLocked"), Strings.Get("Boot_StartupErrorTitle"));
                },
                onFatalError: ex =>
                {
                    // 最后手段:向测试人员弹出可读对话框,而非原始的 .NET 崩溃框。
                    DiagnosticLog.WriteStartupFailure("Fatal startup error.", ex);
                    DiagnosticLog.WriteCrash("FatalStartupError", ex);
                    SplashScreen.Close(wait: true);
                    ShowMessage(Strings.Format("Boot_StartupFailed", ex.Message), Strings.Get("Boot_StartupErrorTitle"));
                    Environment.ExitCode = 1;
                });
        }
        finally
        {
            // 正常退出时它早已在第一帧后收掉了,这里是空操作;兜的是启动半途中断的情形。
            SplashScreen.Close();
            // 启动在 DI 认领之前就断了(迁移抛异常、库被占用)时,那个后台开出来的引擎
            // 还占着 WAL —— 不收回的话,用户重开一次就撞上"数据库被占用",
            // 一个为了快半秒的优化反而把应用变成打不开。已认领的话这里是空操作。
            StartupWarmup.DiscardIfUnclaimed();
            ReleaseSingleInstanceLock();
        }
    }

    /// <summary>
    /// 执行启动主路径并分流启动期异常:数据库锁冲突走友好提示干净退出,
    /// 其余致命启动异常交由 <paramref name="onFatalError" /> 记录一次崩溃报告后返回而不再向上重抛 ——
    /// 重抛冲出 <see cref="Main" /> 会跳过外层 <c>finally</c>(预热引擎回收、单实例互斥锁释放与日志刷盘),
    /// 还会在 <see cref="AppDomain.UnhandledException" /> 里把同一异常重复记出第二份崩溃日志(#954)。
    /// </summary>
    internal static void RunGuardedStartup(
        Action startupAction,
        Action<Exception> onDatabaseLocked,
        Action<Exception> onFatalError)
    {
        ArgumentNullException.ThrowIfNull(startupAction);
        ArgumentNullException.ThrowIfNull(onDatabaseLocked);
        ArgumentNullException.ThrowIfNull(onFatalError);
        try
        {
            startupAction();
        }
        catch (Exception ex) when (IsDatabaseLockedFailure(ex))
        {
            onDatabaseLocked(ex);
        }
        catch (Exception ex)
        {
            onFatalError(ex);
        }
    }

    /// <summary>
    /// 把进程的工作目录钉在应用自身目录上。
    /// </summary>
    /// <remarks>
    /// 开机自启走的是 <c>HKCU\...\Run</c>,而 Explorer 拉起 Run 键里的程序时会把子进程的工作目录
    /// 设成 <c>C:\Windows\System32</c>(继承它自己的 CWD)。应用本身从不依赖 CWD——所有持久化路径
    /// 都以 <c>~/.velashell</c> 或 <see cref="Environment.ProcessPath" /> 为根——但
    /// 系统层面仍有两处会踩到它:没指定起始目录的文件对话框会停在 CWD,设置里若填了相对路径也按
    /// CWD 解析。二者都会让 System32 莫名其妙地冒出来(#120)。这里定死一次即可根除。
    /// 外置换版进程不走这条路径(它在上面就返回了),其临时目录语义不受影响。
    /// </remarks>
    private static void NormalizeWorkingDirectory()
    {
        try
        {
            if (Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } appDirectory
                && Directory.Exists(appDirectory))
            {
                Directory.SetCurrentDirectory(appDirectory);
            }
        }
        catch
        {
            // 目录不可访问(受限环境/只读介质)时保持原样:CWD 不参与任何功能路径。
        }
    }

    /// <summary>
    /// 完成上一轮留下的自更新:清掉换版备份与解包内容,或回滚中途中断的换版,并顺带清扫
    /// 更新器临时目录与历史版本遗留的 *.old。刚退出的旧进程或更新器进程可能仍持有某些文件,
    /// 因此失败会在后台按退避节奏重试约两分钟,仍不成的留待下次启动。永不抛异常。
    /// </summary>
    /// <remarks>
    /// 没有待收拾的换版时(也就是几乎每一次启动)整件事都挪到后台:留下的活只有清扫陈旧文件,
    /// 而那要**递归枚举整个应用目录**找 <c>*.old</c> —— 上千个文件扫一遍,通常一个都找不到,
    /// 却结结实实压在首帧之前。回滚那一类仍然同步、仍然尽早,见
    /// <see cref="UpdateApplier.HasPendingSwap" />。
    /// </remarks>
    private static void FinalizePendingUpdate()
    {
        if (AppPackaging.IsPackaged)
        {
            // 商店版从不自更新,安装目录(WindowsApps)也只读:没有换版现场要收拾,
            // 更不该每次启动都去递归枚举一遍安装目录。
            return;
        }
        string appDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        UpdateApplier applier = new(appDir);
        if (!applier.HasPendingSwap())
        {
            // 纯打扫,晚几秒无所谓。失败也不必重试:下次启动照样会来扫一遍。
            _ = Task.Run(applier.TryFinalizeStartup);
            return;
        }
        if (applier.TryFinalizeStartup())
        {
            return;
        }
        // 退避而非固定 1 秒 ×10:占用方多半是正在退出的进程或杀软扫描,几秒内就放手;
        // 真拖久了(旧机械盘上的全盘扫描)也得给够时间,否则残留就要多留一整轮启动。
        _ = Task.Run(async () =>
        {
            var delay = TimeSpan.FromSeconds(1);
            TimeSpan elapsed = TimeSpan.Zero;
            while (elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(delay);
                elapsed += delay;
                if (applier.TryFinalizeStartup())
                {
                    return;
                }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 15));
            }
        });
    }

    // SonnetDB 独占锁与 WAL 文件名标记:
    // - sonnetdb.lock: Tsdb.AcquireRootDirectoryOwnership 根目录生命周期独占锁(SonnetDB 5.x 最先获取)
    // - keyspace.lock: KvKeyspace / GraphManager 子目录生命周期独占锁
    // - .SDBWAL / .SDBKVWAL: 时序与 KV 引擎 WAL 段文件独占写句柄
    private static readonly string[] DatabaseLockPathMarkers =
    [
        "sonnetdb.lock",
        "keyspace.lock",
        ".SDBWAL",
        ".SDBKVWAL",
    ];

    /// <summary>
    /// 判断启动失败是否源于「数据库文件被其他进程占用」(SonnetDB 对其根目录锁与 WAL 持独占锁)。
    /// </summary>
    /// <remarks>
    /// 按锁文件与 WAL 文件名(<c>sonnetdb.lock</c>、<c>keyspace.lock</c>、<c>.SDBWAL</c>、<c>.SDBKVWAL</c>)
    /// 匹配而不是比对异常文本:共享冲突的 <see cref="IOException" /> 消息本身会随系统语言变化,
    /// 但消息里带的那个文件路径不会 —— 用路径判断才跨语言可靠。
    /// 只认基类 <see cref="IOException" />(排除 <see cref="DirectoryNotFoundException" />、
    /// <see cref="PathTooLongException" /> 等非锁冲突的派生异常),并逐层展开
    /// <see cref="Exception.InnerException" /> 与 <see cref="AggregateException.InnerExceptions" />。
    /// </remarks>
    internal static bool IsDatabaseLockedFailure(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }
        if (exception is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                if (IsDatabaseLockedFailure(inner))
                {
                    return true;
                }
            }
            return false;
        }
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AggregateException nestedAggregate)
            {
                return IsDatabaseLockedFailure(nestedAggregate);
            }
            if (current.GetType() == typeof(IOException)
                && ContainsDatabaseLockPath(current.Message))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsDatabaseLockPath(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }
        foreach (string marker in DatabaseLockPathMarkers)
        {
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 获取一个以本地数据目录为键、作用域限于会话的命名互斥体。当已有其他实例持有时返回 false
    /// —— 常见情形是应用已打开时的双击启动。以存储路径为键,使不同的 Windows 用户
    /// (不同的用户主目录)各自独立运行。使用 Local 命名空间(无需 Global 那样的
    /// SeCreateGlobalPrivilege);罕见的同用户跨会话冲突,会在之后由 SonnetDB 的文件锁与启动错误
    /// 对话框捕获,而非静默继续直至崩溃。
    /// </summary>
    private static bool TryAcquireSingleInstanceLock(TimeSpan waitTimeout)
    {
        try
        {
            string root = new VelaShellStoragePaths().RootDirectory;
            // 互斥体与拉起管道同键(都以数据根为源),两者才能指向同一个「实例」。
            _singleInstanceMutex = new(false, $"Local\\VelaShell-{SingleInstanceLaunchChannel.KeyFor(root)}");
            try
            {
                if (!_singleInstanceMutex.WaitOne(waitTimeout))
                {
                    return false;
                }
            }
            catch (AbandonedMutexException)
            {
                // 前持有者未释放即终止(例如崩溃)。现在归我们所有 —— 继续。
            }
            return true;
        }
        catch
        {
            // 绝不让该守卫自身阻塞启动;退路为允许启动。
            return true;
        }
    }

    /// <summary>
    /// 把这次启动交给已在运行的实例:带目标的转成一次连接请求,不带的(双击图标、托盘里已隐藏)
    /// 转成一次「唤到前台」。对方确认收下才返回 true。
    /// </summary>
    private static bool TryForwardToRunningInstance(ExternalLaunchRequest? launch)
    {
        try
        {
            string root = new VelaShellStoragePaths().RootDirectory;
            ExternalLaunchRequest request = launch ?? new ExternalLaunchRequest { Kind = ExternalLaunchKind.Activate };
            // 5 秒:对方可能正忙于启动(插件激活、数据库打开),给足握手时间;
            // 真连不上时这点等待也不至于让用户觉得点了个死链接。
            return SingleInstanceLaunchChannel.TrySend(root, request, TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Forwarding to running instance failed");
            return false;
        }
    }

    private static void ReleaseSingleInstanceLock()
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch
        {
            // 尽力而为:进程卸载时无论如何都会释放句柄。
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>在 Windows 上显示原生消息框;其他平台退路为写进诊断日志与标准错误输出。</summary>
    private static void ShowMessage(string text, string caption)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint MB_OK = 0x0, MB_ICONINFORMATION = 0x40;
            MessageBoxW(IntPtr.Zero, text, caption, MB_OK | MB_ICONINFORMATION);
        }
        else
        {
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("{Caption}: {Text}", caption, text);
            }
            try
            {
                Console.Error.WriteLine($"{caption}: {text}");
            }
            catch
            {
                // 无终端或标准错误流已关闭时忽略,上面已写入诊断日志。
            }
        }
    }

    /// <summary>
    /// 最后手段的守卫:使后台/响应式失败(例如命令触发的 SSH 认证异常)被记录,
    /// 而非终止整个客户端。
    /// </summary>
    private static void InstallGlobalExceptionGuards()
    {
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.LogError(e.Exception, "Unobserved task exception");
            DiagnosticLog.WriteCrash("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.LogError("Unhandled domain exception: {ExceptionObject}", e.ExceptionObject);
            DiagnosticLog.WriteCrash("UnhandledException", e.ExceptionObject);
        };
    }

    /// <summary>
    /// 解析渲染后端(设置 → 外观 → 硬件加速)。渲染模式必须在 Avalonia 初始化之前定下来,
    /// 那时 DI 与 SonnetDB 都还没起来,因此读的是设置保存时镜像出来的单行小文件,
    /// 而不是数据库 —— 启动路径上只有一次 File.ReadAllText。
    /// </summary>
    /// <remarks>
    /// 关掉硬件加速能省下约 170MB 常驻内存:GPU 后端会把显卡驱动的一整套模块映射进本进程
    /// (Intel 核显上 igc64.dll 一个就 82MB)。代价是绘制交给 CPU。
    /// </remarks>
    private static IReadOnlyList<Win32RenderingMode> ResolveRenderingMode()
    {
        // 软件渲染兜底始终留在列表末尾:GPU 初始化失败(远程桌面、驱动异常)时不至于起不来。
        IReadOnlyList<Win32RenderingMode> gpu = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software];
        IReadOnlyList<Win32RenderingMode> software = [Win32RenderingMode.Software];
        if (Environment.GetEnvironmentVariable("VELASHELL_SOFTWARE_RENDER") == "1")
        {
            return software; // 测量与排障用的强制开关
        }
        try
        {
            string path = new VelaShellStoragePaths().RenderModeFile;
            return File.Exists(path) && File.ReadAllText(path).Trim() is "software" ? software : gpu;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return gpu;
        }
    }

    // Avalonia 配置,勿删除;可视化设计器也用到。
    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
                  .UsePlatformDetect()
                  //.UseWaylandWithFallback()
                  .With(new Win32PlatformOptions { RenderingMode = ResolveRenderingMode() })
                  // Linux 先连原生 Wayland,连不上(缺库、合成器太旧 —— WSLg 即是)就回退 X11
                  // (在 Wayland 会话下由 XWayland 承载)。走 X11 时 WM_CLASS 与 VelaShell.desktop 的
                  // StartupWMClass 保持一致。已知代价:Avalonia 12.1.x 的原生 Wayland 后端未发送
                  // xdg_toplevel.app_id,SetIcon 也是空实现,GNOME 会把窗口显示为「未知」应用。
                  // 两个后端下的窗口外框做法不同,见 Views/WindowChrome.cs
                  .With(new X11PlatformOptions { WmClass = "VelaShell.App" })
                  .WithInterFont()
                  // 内置 Cascadia Mono(fonts:VelaShell 键,四静态字重):Linux/macOS 不自带,
                  // 内置才能三平台一致的终端字形。CJK 走系统回退(YaHei/PingFang/Noto)。
                  // 刻意不内置 Cascadia Next SC/TC/JP:它目前是 pre-release 且只发布变量字体,
                  // fvar 默认字重 200(极细),而 Avalonia 只按默认轴位置渲染、不枚举命名实例——
                  // 不改字体文件就没法用;等微软发布静态字重后再内置
                  .ConfigureFonts(fontManager => fontManager.AddFontCollection(
                      new Avalonia.Media.Fonts.EmbeddedFontCollection(
                          new Uri("fonts:VelaShell"),
                          new Uri("avares://VelaShell.Controls/Assets/Fonts"))))
                  .LogToTrace()
                  .UseReactiveUI(_ => { });
}
