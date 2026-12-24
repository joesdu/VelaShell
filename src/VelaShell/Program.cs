using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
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
    public static int Main(string[] args)
    {
        // 外置换版模式必须排在最前:此时跑的是暂存目录里解包出来的新版应用,它的活儿是
        // 无界面的几秒钟文件搬运,起图形宿主既没意义又会拖慢用户等待(见 UpdateRunner)。
        if (UpdateRunner.TryRun(args))
        {
            return 0;
        }

        // 插件开发与启动控制参数(--dev-root / --wait-debugger / --data-root / --newwin / --dev-watch)。
        // 必须排在任何一次存储路径解析之前:--data-root 连带切换单实例互斥键、数据库位置与全部数据文件。
        var startup = VelaShellStartupArguments.Parse(args);
        VelaShellStartupArguments.Current = startup;
        if (startup.DataRoot is { } dataRoot)
        {
            VelaShellStoragePaths.RootDirectoryOverride = dataRoot;
        }

        NormalizeWorkingDirectory();

        // 诊断日志要尽早挂上:它一挂,后面每一处日志(AppLog / ILogger → Serilog)都自动落盘。
        DiagnosticLog.Initialize(new VelaShellStoragePaths().LogsDirectory);
        try
        {
            return RunAfterLoggingInitialized(args, startup);
        }
        finally
        {
            DiagnosticLog.CloseAndFlush();
        }
    }

    private static int RunAfterLoggingInitialized(string[] args, VelaShellStartupArguments startup)
    {
        StartupTrace.Mark("Main");

        // 启用旧代码页(GBK、Big5、Shift_JIS 等)以支持终端编码选项。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        InstallGlobalExceptionGuards();

        // Xshell 兼容登录(-url / -f / ssh:// 协议关联)。
        ExternalLaunchRequest? launch = XshellLaunchParser.TryParse(args);

        bool headless = Array.Exists(args, static a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));
        bool afterUpdate = args.Contains("--after-update", StringComparer.Ordinal);
        if (!TryAcquireSingleInstanceLock(afterUpdate ? TimeSpan.FromSeconds(15) : TimeSpan.Zero))
        {
            if (startup.NewWindow)
            {
                DiagnosticLog.WriteStartupFailure("--newwin was refused because its data root is already in use.");
                ShowMessage(Strings.Get("Boot_NewWindowRequiresDataRoot"), Strings.Get("Boot_StartupErrorTitle"));
                return 0;
            }
            if (TryForwardToRunningInstance(launch))
            {
                return 0;
            }
            DiagnosticLog.WriteStartupFailure("Forwarding launch to the running instance failed.");
            ShowMessage(Strings.Get("Boot_AlreadyRunning"), "VelaShell");
            return 0;
        }
        if (launch is not null)
        {
            ExternalLaunchInbox.Publish(launch);
        }

        // 启动画面排在单实例守卫之后;无头测试模式不拉起原生启动画面。
        if (!headless)
        {
            SplashScreen.Start();
        }
        try
        {
            // 首次运行新版时,先完整迁移旧 LocalAppData 数据。失败则中止启动。
            VelaShellDataMigration.MigrateIfNeeded(new VelaShellStoragePaths());
            StartupTrace.Mark("DataMigration");
            FinalizePendingUpdate();
            StartupTrace.Mark("UpdateFinalize");

            // 数据库在后台先开起来,与 WowUI 平台初始化并行;DI 侧由 StartupWarmup.Claim 认领同一实例。
            StartupWarmup.Begin(new VelaShellStoragePaths());
            return App.RunDesktop(args);
        }
        catch (Exception ex) when (IsDatabaseLockedFailure(ex))
        {
            DiagnosticLog.WriteStartupFailure("Database locked at startup.", ex);
            SplashScreen.Close(wait: true);
            ShowMessage(Strings.Get("Boot_DatabaseLocked"), Strings.Get("Boot_StartupErrorTitle"));
            return 1;
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteStartupFailure("Fatal startup error.", ex);
            DiagnosticLog.WriteCrash("FatalStartupError", ex);
            SplashScreen.Close(wait: true);
            ShowMessage(Strings.Format("Boot_StartupFailed", ex.Message), Strings.Get("Boot_StartupErrorTitle"));
            throw;
        }
        finally
        {
            SplashScreen.Close();
            StartupWarmup.DiscardIfUnclaimed();
            ReleaseSingleInstanceLock();
        }
    }

    /// <summary>把进程的工作目录钉在应用自身目录上(避免开机自启继承 System32)。</summary>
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
            // 目录不可访问时保持原样。
        }
    }

    /// <summary>完成上一轮留下的自更新:清理换版备份或回滚中断的换版。</summary>
    private static void FinalizePendingUpdate()
    {
        if (AppPackaging.IsPackaged)
        {
            return;
        }
        string appDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        UpdateApplier applier = new(appDir);
        if (!applier.HasPendingSwap())
        {
            _ = Task.Run(applier.TryFinalizeStartup);
            return;
        }
        if (applier.TryFinalizeStartup())
        {
            return;
        }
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

    /// <summary>判断启动失败是否源于 SonnetDB WAL 被其他进程独占锁定。</summary>
    private static bool IsDatabaseLockedFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException
                && current.Message.Contains(".SDBWAL", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryAcquireSingleInstanceLock(TimeSpan waitTimeout)
    {
        try
        {
            string root = new VelaShellStoragePaths().RootDirectory;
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
                // 前持有者异常退出,现在归我们所有。
            }
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryForwardToRunningInstance(ExternalLaunchRequest? launch)
    {
        try
        {
            string root = new VelaShellStoragePaths().RootDirectory;
            ExternalLaunchRequest request = launch ?? new ExternalLaunchRequest { Kind = ExternalLaunchKind.Activate };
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
            // 尽力而为。
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static void ShowMessage(string text, string caption)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint MB_OK = 0x0, MB_ICONINFORMATION = 0x40;
            _ = MessageBoxW(IntPtr.Zero, text, caption, MB_OK | MB_ICONINFORMATION);
        }
        else if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("{Caption}: {Text}", caption, text);
        }
    }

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
}
