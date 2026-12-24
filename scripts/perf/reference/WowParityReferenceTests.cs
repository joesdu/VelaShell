using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Docking.Controls;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>按需导出 Skia 参考帧或无头性能数据;不启动桌面应用、会话传输或用户数据存储。</summary>
[TestClass]
[TestCategory("UI")]
public sealed class WowParityReferenceTests
{
    private const int Width = 1280;
    private const int Height = 800;
    private const int Warmup = 16;
    private const int Frames = 120;

    // Copy only this source to the Avalonia test project's Views folder. Run this method
    // alone in a fresh process, not together with the PNG capture or other tests.
    [TestMethod]
    [TestCategory("ParityPerf")]
    [DoNotParallelize]
    public async Task MeasureHeadlessParity()
    {
        string? output = Environment.GetEnvironmentVariable("VELASHELL_PARITY_PERF");
        if (string.IsNullOrWhiteSpace(output))
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_PERF to a new JSON file.");
        }
        output = Path.GetFullPath(output);
        Assert.IsTrue(output.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !File.Exists(output));
        string root = Path.Combine(Path.GetDirectoryName(output)!, $"parity-{Guid.NewGuid():N}");
        Assert.IsFalse(root.Contains('%'));
        string? previousRoot = VelaShellStoragePaths.RootDirectoryOverride;
        Directory.CreateDirectory(root);
        try
        {
            VelaShellStoragePaths.RootDirectoryOverride = root;
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(WowParityReferenceTests).Assembly);
            await session.RunOnUiAsync(async () =>
            {
                Application app = Application.Current!;
                ThemeVariant previousTheme = app.RequestedThemeVariant;
                CultureInfo previousCulture = CultureInfo.CurrentCulture;
                CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                    LocalizedStrings.Instance.Attach(new LocalizationService());
                    await MeasureAsync(output);
                }
                finally
                {
                    app.RequestedThemeVariant = previousTheme;
                    CultureInfo.CurrentCulture = previousCulture;
                    CultureInfo.CurrentUICulture = previousUiCulture;
                    LocalizedStrings.Instance.Attach(new LocalizationService());
                }
            });
        }
        finally
        {
            VelaShellStoragePaths.RootDirectoryOverride = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task MeasureAsync(string output)
    {
        UiTheme theme = UiThemeCatalog.DefaultDark;
        var (settings, _, profile, vm) = CreateFixture(theme);
        using var process = Process.GetCurrentProcess();
        object beforeMount = Memory(process);
        MainWindow? mounted = null;
        try
        {
            object firstMount = Measure(process, 1, _ =>
            {
                mounted = new MainWindow { Width = Width, Height = Height, DataContext = vm };
                mounted.Show();
                Render(mounted);
            });
            MainWindow window = mounted ?? throw new AssertFailedException("Main window not mounted.");
            await Task.Delay(250);
            AssertFrame(window);
            Assert.HasCount(3, vm.Sidebar.SessionTree!.LoadedSessions);
            void PaintMain(int index)
            {
                window.InvalidateMeasure();
                window.InvalidateVisual();
                Render(window);
            }
            for (int i = 0; i < Warmup; i++) PaintMain(i);
            object mainFrames = Measure(process, Frames, PaintMain);

            var terminal = new VelaTerminalControl();
            TerminalSettingsApplier.Apply(terminal, settings, theme, profile: profile);
            await using var tab = new TerminalTabViewModel(terminal)
            {
                SessionId = profile.Id, Profile = profile, Title = profile.Name,
                ConnectionStatus = SessionStatus.Connected, ConnectionSummary = $"{profile.Username}@{profile.Host}:22",
            };
            vm.Open(tab);
            tab.RecordLatencyProbe(TimeSpan.FromMilliseconds(12));
            Render(window);
            await Task.Delay(250);
            AssertFrame(window);
            Assert.IsTrue(terminal.IsEffectivelyVisible && terminal.Bounds.Width > 0);
            byte[][] input = TerminalInput();
            void Update(int index)
            {
                terminal.Feed(input[index]);
                terminal.InvalidateTerminal();
                Render(window);
            }
            for (int i = 0; i < Warmup; i++) Update(i);
            object terminalFrames = Measure(process, Frames, i => Update(Warmup + i));
            Assert.Contains($"progress {input.Length - 1:D4}", terminal.GetBufferLine(terminal.CursorRow));
            WriteReport(output, "Avalonia", "Headless Skia render ticks, no desktop presentation",
                terminal, beforeMount, firstMount, mainFrames, terminalFrames);
        }
        finally
        {
            mounted?.ForceClose();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    // Validate Skia outside timing: copying a bitmap per frame would bias one side.
    private static void AssertFrame(Window window)
    {
        Render(window);
        using WriteableBitmap frame = window.CaptureRenderedFrame()
            ?? throw new AssertFailedException("No rendered frame.");
        Assert.AreEqual(new PixelSize(Width, Height), frame.PixelSize);
    }

    // Keep the workload and metric definitions identical in both independently compiled hosts.
    private static byte[][] TerminalInput() => Enumerable.Range(0, Warmup + Frames).Select(i =>
        Encoding.UTF8.GetBytes($"\r\u001b[2K\u001b[32mdemo@web-01\u001b[0m:~$ build --step {i:D4}\r\n" +
            $"\u001b[33mwarning\u001b[0m worker={i % 8} 192.0.2.1:22 https://example.test/src/{i:D4}\r\n" +
            $"\u001b[36m完成\u001b[0m {i:D4} files\r\nprogress {i:D4}")).ToArray();

    private static object Memory(Process process)
    {
        process.Refresh();
        return new
        {
            workingSetBytes = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
            managedHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
        };
    }

    private static object Measure(Process process, int count, Action<int> frame)
    {
        double[] wall = new double[count], cpu = new double[count];
        long uiBytes = 0;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        TimeSpan previous = process.TotalProcessorTime;
        for (int i = 0; i < count; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            frame(i);
            wall[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            uiBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
            process.Refresh();
            TimeSpan now = process.TotalProcessorTime;
            cpu[i] = (now - previous).TotalMilliseconds;
            previous = now;
        }
        long processBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        object after = Memory(process);
        return new
        {
            count, wallMs = Distribution(wall), processCpuMs = Distribution(cpu),
            uiAllocatedBytes = uiBytes, uiBytesPerFrame = (double)uiBytes / count,
            processAllocatedBytes = processBytes, memoryAfter = after,
        };
    }

    private static object Distribution(double[] values)
    {
        Array.Sort(values);
        double At(int percentile) => values[(values.Length * percentile + 99) / 100 - 1];
        return new { total = values.Sum(), mean = values.Average(), p50 = At(50), p95 = At(95), p99 = At(99), max = values[^1] };
    }

    private static void WriteReport(string output, string host, string rendering, VelaTerminalControl terminal,
        object beforeMount, object firstMount, object mainFrames, object terminalFrames)
    {
        var report = new
        {
            schemaVersion = 1, host, rendering, pid = Environment.ProcessId, runtime = Environment.Version.ToString(),
            width = Width, height = Height, theme = UiThemeCatalog.DefaultDark.Id, warmupFrames = Warmup,
            columns = terminal.Columns, rows = terminal.Rows, workload = "ansi-scroll-v1",
            scope = "UI mount after fixture setup; forced main layout/paint; terminal feed + repaint. Not desktop startup or FPS.",
            cpu = "Process-wide including probes; coarse CPU clock can yield zero percentiles. Prefer total/mean.",
            beforeMount, firstMount, mainFrames, terminalFrames,
        };
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
    }

    [TestMethod]
    public Task CaptureReferenceFrames()
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_PARITY_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_DIR to capture reference PNGs.");
        }
        Directory.CreateDirectory(directory);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(WowParityReferenceTests).Assembly);
        return session.RunOnUiAsync(async () =>
        {
            Application app = Application.Current!;
            ThemeVariant previousTheme = app.RequestedThemeVariant;
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                LocalizedStrings.Instance.Attach(new LocalizationService());
                await CaptureAsync(directory, UiThemeCatalog.DefaultDark);
                await CaptureAsync(directory, UiThemeCatalog.DefaultLight);
            }
            finally
            {
                app.RequestedThemeVariant = previousTheme;
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
                LocalizedStrings.Instance.Attach(new LocalizationService());
            }
        });
    }

    private static (AppSettings, ISettingsService, SessionProfile, MainWindowViewModel) CreateFixture(UiTheme theme)
    {
        Application.Current!.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        var settings = new AppSettings { Language = "en", Theme = theme.Id };
        settings.TerminalBehavior.CursorBlink = false;
        settings.TerminalBehavior.ShowLineTimestamp = false;
        var service = Substitute.For<ISettingsService>();
        service.GetSettingsAsync().Returns(settings);
        service.CurrentSnapshot.Returns(settings);
        service.GetStateAsync().Returns(new AppState());

        var group = new ServerGroup { Id = new Guid(1, 0, 0, new byte[8]), Name = "Lab" };
        SessionProfile Profile(int id, string name) => new()
        {
            Id = new Guid(id, 0, 0, new byte[8]), GroupId = group.Id,
            Name = name, Host = $"{name}.example.test", Username = "demo",
        };
        var profile = Profile(2, "web-01");
        var repository = Substitute.For<ISessionRepository>();
        repository.GetAllGroupsAsync().Returns([group]);
        repository.GetAllSessionsAsync().Returns([profile, Profile(3, "web-02"), Profile(4, "db-01")]);
        var vm = new MainWindowViewModel(settingsService: service, sessionRepository: repository);
        vm.StatusMetrics.Dispose(); // 不让轮询器探测样例主机。
        vm.PrepareForStartup(settings);
        return (settings, service, profile, vm);
    }

    private static async Task CaptureAsync(string directory, UiTheme theme)
    {
        var (settings, service, profile, vm) = CreateFixture(theme);
        var terminal = new VelaTerminalControl();
        TerminalSettingsApplier.Apply(terminal, settings, theme, profile: profile);
        await using var tab = new TerminalTabViewModel(terminal)
        {
            SessionId = profile.Id, Profile = profile, Title = profile.Name,
            ConnectionStatus = SessionStatus.Connected, ConnectionSummary = $"{profile.Username}@{profile.Host}:22",
        };
        var main = new MainWindow { Width = Width, Height = Height, DataContext = vm };
        try
        {
            // 空工作区仍走原模板,但不展示机器上恰好装了哪些 shell。
            main.GetControl<DockWorkspaceControl>("DockHost").EmptyWorkspaceContent =
                new EmptyWorkspaceViewModel([new LocalShellInfo("bash", "Bash", "bash")], () => { }, _ => { });
            main.Show();
            await SaveAsync(main, directory, $"main-{theme.Id}.png");
            Assert.HasCount(3, vm.Sidebar.SessionTree!.LoadedSessions);

            vm.Open(tab);
            Dispatcher.UIThread.RunJobs();
            main.UpdateLayout();
            Assert.IsTrue(terminal.IsEffectivelyVisible && terminal.Bounds.Width > 0);
            tab.RecordLatencyProbe(TimeSpan.FromMilliseconds(12));
            terminal.Feed(Encoding.UTF8.GetBytes(
                "\u001b[32mdemo@web-01\u001b[0m:\u001b[34m~\u001b[0m$ uname -srm\r\n" +
                "Linux 6.8.0 x86_64\r\n" +
                "\u001b[32mdemo@web-01\u001b[0m:\u001b[34m~\u001b[0m$ ls\r\n" +
                "\u001b[34mbin  logs  src\u001b[0m  README.md\r\n" +
                "\u001b[32mdemo@web-01\u001b[0m:\u001b[34m~\u001b[0m$ "));
            terminal.InvalidateTerminal();
            await SaveAsync(main, directory, $"terminal-{theme.Id}.png");
        }
        finally
        {
            main.ForceClose();
            Dispatcher.UIThread.RunJobs();
        }

        // LoadCommand 还会联网取关于页头像。常规页直接使用出厂选项和固定语言。
        var preferences = new SettingsViewModel(service, Substitute.For<IThemeService>())
        {
            Language = settings.Language, Theme = theme.Id,
        };
        var dialog = new SettingsView { Width = Width, Height = Height, DataContext = preferences };
        try
        {
            dialog.Show();
            await SaveAsync(dialog, directory, $"settings-{theme.Id}.png");
        }
        finally
        {
            dialog.Close();
        }
    }

    private static async Task SaveAsync(Window window, string directory, string name)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // 让停靠区的淡入和标签指示线过渡(最长 180ms)走到终点再取帧。
        await Task.Delay(250);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        using WriteableBitmap frame = window.CaptureRenderedFrame()
            ?? throw new AssertFailedException($"No rendered frame for {name}.");
        Assert.AreEqual(new PixelSize(Width, Height), frame.PixelSize, name);
        using FileStream output = File.Create(Path.Combine(directory, name));
        frame.Save(output, PngBitmapEncoderOptions.Default);
    }
}
