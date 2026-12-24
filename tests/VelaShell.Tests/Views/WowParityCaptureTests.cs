using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using VelaShell.Controls.Themes;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Impeller;
using WowUI.Rendering.Web;

namespace VelaShell.Tests.Views;

/// <summary>只复绘提交给 GPU 的应用绘图指令，不截屏，以免录入其他窗口内容。</summary>
[TestClass]
[DoNotParallelize]
public sealed class WowParityCaptureTests
{
    private const int Width = 1280;
    private const int Height = 800;

    [STATestMethod]
    public void CaptureNativeFrames()
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_PARITY_DIR");
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_DIR on an interactive Windows desktop with Vulkan.");
            return;
        }
        Directory.CreateDirectory(directory);
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        SynchronizationContext? context = SynchronizationContext.Current;
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "VelaShell";
        builder.Window.Width = Width;
        builder.Window.Height = Height;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.Fonts = VelaEmbeddedFonts.CreateFontRegistryOptions();
        builder.Window.EnableInputRouting = false;
        builder.Window.FileDialogs = new InMemoryFileDialogService();
        builder.Services.AddSingleton(scheduler);
        builder.UseArcDesign(o => o.Theme = VelaThemeBridge.BuildArcTheme(UiThemeCatalog.DefaultDark).ArcConfig);
        builder.Services.AddSingleton(sp => new VelaThemeState(UiThemeCatalog.DefaultDark,
            customAccentHex: null, arcProvider: sp.GetRequiredService<ArcConfigProvider>(), scheduler: scheduler));
        var oldServices = VelaUiHost.Services;
        var oldArc = VelaUiHost.ArcConfig;
        var oldTheme = VelaUiHost.ThemeState;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            LocalizedStrings.Instance.Attach(new LocalizationService());
            using var app = builder.Build();
            using var session = app.CreateSession();
            var window = (Win32NativeWindow)session.Window;
            var arc = app.Services.GetRequiredService<ArcConfigProvider>();
            var state = app.Services.GetRequiredService<VelaThemeState>();
            VelaUiHost.Attach(app.Services, app.Services.GetRequiredService<IWowUIDesktopServices>(), session, arc, state);
            VelaUiHost.SetTestOverrides(new InMemoryClipboard(), builder.Window.FileDialogs);
            window.Show();
            if (window.ScaleFactor != 1f) Assert.IsTrue(window.SimulateDpiChange(96));
            Assert.IsTrue(window.SetClientSize(Width, Height));
            using var raster = new SkiaWasmRenderBackend(builder.Window.Fonts);
            raster.OnSurfaceChanged(Width, Height, 1f);
            foreach (UiTheme theme in new[] { UiThemeCatalog.DefaultDark, UiThemeCatalog.DefaultLight })
            {
                state.ApplyTheme(theme);
                session.ApplyTheme();
                CaptureTheme(session, arc, theme, directory, raster);
            }
        }
        finally
        {
            VelaUiHost.SetTestOverrides(null, null);
            VelaUiHost.Detach();
            VelaUiHost.Attach(oldServices, null, null, oldArc, oldTheme);
            SynchronizationContext.SetSynchronizationContext(context);
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
            LocalizedStrings.Instance.Attach(new LocalizationService());
        }
    }

    // 不作配准或缩放；即使只有一个通道相差 1 也计入差异。额外报告较大色差，区分边缘抗锯齿与整块错位。
    private static void ComparePixels(string reference, string candidate)
    {
        var decoder = SimdCodecsImageDecoder.Default;
        var original = decoder.Decode(File.ReadAllBytes(reference), premultiplyAlpha: false);
        var rendered = decoder.Decode(File.ReadAllBytes(candidate), premultiplyAlpha: false);
        Assert.AreEqual((Width, Height), (original.Width, original.Height));
        Assert.AreEqual((Width, Height), (rendered.Width, rendered.Height));
        var a = original.Rgba8888Pixels;
        var b = rendered.Rgba8888Pixels;
        int changed = 0, over16 = 0;
        long total = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            int max = 0;
            for (int channel = 0; channel < 4; channel++)
            {
                int delta = Math.Abs(a[i + channel] - b[i + channel]);
                total += delta;
                max = Math.Max(max, delta);
            }
            if (max > 0) changed++;
            if (max > 16) over16++;
        }
        var metrics = new
        {
            scene = Path.GetFileName(candidate), width = Width, height = Height,
            changed, over16, changedPercent = 100d * changed / (Width * Height),
            meanAbsoluteChannelError = (double)total / a.Length,
        };
        File.WriteAllText(candidate + ".diff.json", System.Text.Json.JsonSerializer.Serialize(metrics));
    }

    private static void CaptureTheme(WowUIDesktopSession session, ArcConfigProvider arc, UiTheme theme, string directory, SkiaWasmRenderBackend raster)
    {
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
        var vm = new MainWindowViewModel(settingsService: service, sessionRepository: repository)
        {
            LocalShells = [new LocalShellInfo("bash", "Bash", "bash")],
        };
        vm.StatusMetrics.Dispose(); // Never probe the synthetic host.
        vm.PrepareForStartup(settings);
        VelaUiHost.MainViewModel = vm;
        var main = new MainWindow(vm, session);
        main.ApplyStartupAppearance(settings);
        var terminal = new VelaTerminalControl();
        TerminalSettingsApplier.Apply(terminal, settings, theme, profile: profile);
        var tab = new TerminalTabViewModel(terminal)
        {
            SessionId = profile.Id, Profile = profile, Title = profile.Name,
            ConnectionStatus = SessionStatus.Connected, ConnectionSummary = $"{profile.Username}@{profile.Host}:22",
        };
        try
        {
            WithView(main, () =>
            {
                Task ready = vm.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
                while (!ready.IsCompleted) Pump();
                ready.GetAwaiter().GetResult();
                Assert.HasCount(3, vm.Sidebar.SessionTree!.LoadedSessions);
                Save("main");
                vm.Open(tab);
                Pump();
                Assert.IsTrue(session.Arena.IsAlive(terminal.RootNode));
                tab.RecordLatencyProbe(TimeSpan.FromMilliseconds(12));
                const string prompt = "\e[32mdemo@web-01\e[0m:\e[34m~\e[0m$ ";
                terminal.Feed(Encoding.UTF8.GetBytes(prompt + "uname -srm\r\nLinux 6.8.0 x86_64\r\n" +
                    prompt + "ls\r\n\e[34mbin  logs  src\e[0m  README.md\r\n" + prompt));
                terminal.InvalidateTerminal();
                Save("terminal");
            });
        }
        finally
        {
            tab.DisposeAsync().AsTask().GetAwaiter().GetResult();
            VelaUiHost.MainViewModel = null;
        }
        var preferences = new SettingsViewModel(service, Substitute.For<IThemeService>())
        {
            Language = settings.Language, Theme = theme.Id,
        };
        WithView(new SettingsView(preferences), () => Save("settings"));

        void WithView(ArcComponentBase view, Action capture)
        {
            view.Mount(session.Arena, session.Context.Root);
            try
            {
                ((IArcThemedComponent)view).ApplyTheme(session.Arena, arc);
                capture();
            }
            finally
            {
                view.Unmount(session.Arena);
                ((UiDispatcher)session.Dispatcher).DrainPending();
            }
        }

        void Pump()
        {
            session.Window.PollEvents();
            Assert.IsFalse(session.Window.IsClosing || session.Window.IsMinimized);
            ((UiDispatcher)session.Dispatcher).DrainPending();
            session.Scheduler.FlushFrame();
            session.Arena.MarkDirty(session.Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
            session.Pipeline.RequestFrame();
            session.RenderFrame(16.0);
        }

        void Save(string scene)
        {
            var gpu = (ImpellerRenderBackend)session.Backend;
            for (int i = 0; i < 16; i++) Pump();
            gpu.Flush();
            int presented = gpu.GpuPresentedFrames;
            var commands = new DisplayList();
            gpu.RasterFrameExecuting += commands.CopyFrom;
            try
            {
                Pump();
                gpu.Flush();
            }
            finally
            {
                gpu.RasterFrameExecuting -= commands.CopyFrom;
            }
            Assert.IsTrue(gpu.IsNativeGpuActive && gpu.GpuPresentedFrames > presented);
            Assert.IsGreaterThan(0, commands.CommandCount);
            Assert.AreEqual(1f, session.Window.ScaleFactor);
            Assert.AreEqual(Width, session.Window.PhysicalWidth);
            Assert.AreEqual(Height, session.Window.PhysicalHeight);
            raster.SubmitFrame(commands, Width, Height, 1f);
            var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(raster.PixelBufferRgba);
            Assert.IsTrue(pixels.ContainsAnyExcept(pixels[0]), $"Uniform display list: {scene}");
            string name = $"{scene}-{theme.Id}.png";
            string snapshot = Path.Combine(directory, name);
            Assert.IsTrue(raster.SaveSnapshotPng(snapshot));
            if (Environment.GetEnvironmentVariable("VELASHELL_PARITY_REFERENCE") is { Length: > 0 } reference)
            {
                ComparePixels(Path.Combine(reference, name), snapshot);
            }
        }
    }
}
