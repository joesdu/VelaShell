using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// Run only MeasureHeadlessParity in a fresh test process per side, with VELASHELL_PARITY_PERF
/// naming a different new JSON file each time. The reference source lives outside this project.
/// Headless command generation is not GPU presentation or equivalent to Skia rasterization.
/// </summary>
[TestClass]
[TestCategory("WowUI")]
public sealed class WowParityPerfTests
{
    private const int Width = 1280;
    private const int Height = 800;
    private const int Warmup = 16;
    private const int Frames = 120;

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
            await HeadlessUi.RunOnUiAsync(async session =>
            {
                CultureInfo previousCulture = CultureInfo.CurrentCulture;
                CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                    LocalizedStrings.Instance.Attach(new LocalizationService());
                    await MeasureAsync(session, output);
                }
                finally
                {
                    CultureInfo.CurrentCulture = previousCulture;
                    CultureInfo.CurrentUICulture = previousUiCulture;
                    LocalizedStrings.Instance.Attach(new LocalizationService());
                }
            }, Width, Height, UiThemeCatalog.DefaultDark);
        }
        finally
        {
            VelaShellStoragePaths.RootDirectoryOverride = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task MeasureAsync(WowUiTestSession session, string output)
    {
        UiTheme theme = UiThemeCatalog.DefaultDark;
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
        vm.StatusMetrics.Dispose(); // Never probe the synthetic host.
        vm.PrepareForStartup(settings);

        using var process = Process.GetCurrentProcess();
        object beforeMount = Memory(process);
        MainWindow? mounted = null;
        object firstMount = Measure(process, 1, _ =>
        {
            mounted = new MainWindow(vm, session.Session);
            session.Mount(mounted); // Mount already renders the first frame.
            mounted.NotifyOpened();
        });
        MainWindow window = mounted ?? throw new AssertFailedException("Main window not mounted.");
        await Task.Delay(250); // Settle transitions outside both timing loops.
        WowUiViewTestHelpers.AssertRendered(session, "MainWindow", window.RootNode);
        Assert.HasCount(3, vm.Sidebar.SessionTree!.LoadedSessions);
        void PaintMain(int index) => WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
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
        _ = session.RenderFrame();
        await Task.Delay(250);
        WowUiViewTestHelpers.AssertRendered(session, "Terminal", window.RootNode);
        Assert.IsTrue(!terminal.RootNode.IsNone && session.Arena.IsAlive(terminal.RootNode));
        Assert.IsGreaterThan(0f, session.Arena.GetBoxModel(terminal.RootNode).BorderBox.Width);
        byte[][] input = TerminalInput();
        int drawn = 0;
        void Update(int index)
        {
            terminal.Feed(input[index]);
            terminal.InvalidateTerminal();
            if (session.RenderFrame().DrawCommands > 0) drawn++;
        }
        for (int i = 0; i < Warmup; i++) Update(i);
        object terminalFrames = Measure(process, Frames, i => Update(Warmup + i));
        Assert.AreEqual(Warmup + Frames, drawn, "Empty terminal frames.");
        Assert.Contains($"progress {input.Length - 1:D4}", terminal.GetBufferLine(terminal.CursorRow));
        WriteReport(output, "WowUI", "Headless RenderFrame: draw commands, no desktop presentation",
            terminal, beforeMount, firstMount, mainFrames, terminalFrames);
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
}
