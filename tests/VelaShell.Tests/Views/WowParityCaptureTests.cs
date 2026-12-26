using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using VelaShell.Controls.Themes;
using VelaShell.Core.Data;
using VelaShell.Core.Import;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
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
using WowUI.Style;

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

    [STATestMethod]
    public void CaptureExtendedNativeFrames()
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_PARITY_EXTENDED_DIR");
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_EXTENDED_DIR on an interactive Windows desktop with Vulkan.");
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
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var locService = new LocalizationService();
            locService.SetLanguage("zh-Hans");
            LocalizedStrings.Instance.Attach(locService);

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
            state.ApplyTheme(UiThemeCatalog.DefaultDark);
            session.ApplyTheme();

            void Pump()
            {
                session.Window.PollEvents();
                ((UiDispatcher)session.Dispatcher).DrainPending();
                session.Scheduler.FlushFrame();
                session.Arena.MarkDirty(session.Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
                session.Pipeline.RequestFrame();
                session.RenderFrame(16.0);
            }

            void Save(string name)
            {
                var gpu = (ImpellerRenderBackend)session.Backend;
                for (int i = 0; i < 12; i++) Pump();
                gpu.Flush();
                var commands = new DisplayList();
                gpu.RasterFrameExecuting += commands.CopyFrom;
                try { Pump(); gpu.Flush(); }
                finally { gpu.RasterFrameExecuting -= commands.CopyFrom; }
                raster.SubmitFrame(commands, Width, Height, 1f);
                Assert.IsTrue(raster.SaveSnapshotPng(Path.Combine(directory, $"{name}.png")));
            }

            void MountAndRun(ArcComponentBase view, Action body)
            {
                view.Mount(session.Arena, session.Context.Root);
                try
                {
                    ((IArcThemedComponent)view).ApplyTheme(session.Arena, arc);
                    body();
                }
                finally
                {
                    view.Unmount(session.Arena);
                    ((UiDispatcher)session.Dispatcher).DrainPending();
                }
            }

            // 1. Settings: Appearance / Transfer / About / Donate
            var appSettings = new AppSettings { Language = "zh-Hans", Theme = UiThemeCatalog.DefaultDark.Id };
            var settingsSvc = Substitute.For<ISettingsService>();
            settingsSvc.GetSettingsAsync().Returns(appSettings);
            settingsSvc.CurrentSnapshot.Returns(appSettings);
            var settingsVm = new SettingsViewModel(settingsSvc, Substitute.For<IThemeService>(), locService)
            {
                Language = "zh-Hans",
                Theme = UiThemeCatalog.DefaultDark.Id,
            };
            var settingsView = new SettingsView(settingsVm);
            MountAndRun(settingsView, () =>
            {
                settingsView.SelectSection(SettingsSectionKey.Appearance);
                Save("01-settings-appearance");
                settingsView.SelectSection(SettingsSectionKey.Transfer);
                Save("01b-settings-transfer");
                settingsView.SelectSection(SettingsSectionKey.About);
                Save("02-settings-about");
                settingsView.SelectSection(SettingsSectionKey.Support);
                Save("03-settings-donate");
            });

            // 2. ConnectionProfileView (General segmented control + SSH Options custom algorithms)
            var cpVm = new ConnectionProfileViewModel
            {
                Name = "prod-web-01",
                Host = "10.0.12.34",
                Port = 22,
                Username = "ops",
                SelectedSection = ConnectionProfileSection.General,
            };
            var cpView = new ConnectionProfileView { ViewModel = cpVm };
            MountAndRun(cpView, () =>
            {
                Save("04-connection-profile");
                cpVm.SelectedSection = ConnectionProfileSection.SshOptions;
                cpVm.SshCustomAlgorithms = true;
                Save("04b-connection-profile-algos");
            });

            // 3. ResourceMonitorWindow (Overview + CPU with realistic 16-core telemetry)
            var monSessionId = Guid.NewGuid();
            var metricsSvc = Substitute.For<ISessionMetricsService>();
            metricsSvc.GetStaticInfoAsync(monSessionId, Arg.Any<CancellationToken>()).Returns(new SessionStaticInfo
            {
                CpuModel = "AMD EPYC 9354P 16-Core Processor",
                Sockets = 1,
                CoresPerSocket = 8,
                ThreadsPerCore = 2,
                MaxMhz = 3800,
                Disks = [new BlockDevice("nvme0n1", "Samsung PM9A3 960GB", 960L * 1024 * 1024 * 1024, false, "nvme")],
                Nics = [new NicStaticInfo("eth0", 1, "virtio_net", false, true, 10000)],
            });
            int sampleTick = 0;
            metricsSvc.GetMetricsAsync(monSessionId, Arg.Any<MetricsScope>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                int t = sampleTick++;
                SessionMetrics sample = CreateSyntheticMetrics(t);
                return Task.FromResult<SessionMetrics?>(sample);
            });
            var monVm = new ResourceMonitorWindowViewModel(metricsSvc, monSessionId, "prod-node-1");
            for (int s = 0; s < 14; s++)
            {
                monVm.RefreshAsync().GetAwaiter().GetResult();
            }
            monVm.IsPaused = true;
            var monView = new ResourceMonitorWindow(monVm);
            try
            {
                MountAndRun(monView, () =>
                {
                    Save("05-resource-monitor-overview");
                    ((System.Windows.Input.ICommand)monVm.SelectPageCommand).Execute("Cpu");
                    Save("06-resource-monitor-cpu");
                });
            }
            finally
            {
                monVm.Dispose();
            }

            // 4. ProcessManagerView (populated process tree)
            var procSessionId = Guid.NewGuid();
            var procSvc = Substitute.For<VelaShell.Core.Processes.IRemoteProcessService>();
            procSvc.GetSnapshotAsync(procSessionId, Arg.Any<CancellationToken>()).Returns(CreateSyntheticProcesses());
            var procVm = new ProcessManagerViewModel(procSvc, procSessionId, "prod-node-1");
            procVm.SetSpeedCommand.Execute("Paused");
            procVm.RefreshAsync().GetAwaiter().GetResult();
            try
            {
                MountAndRun(new ProcessManagerView(procVm), () => Save("07-process-manager"));
            }
            finally
            {
                procVm.Dispose();
            }

            // 5. RecordingPlayerView (full-width timeline slider & unclipped thumb)
            var recVm = new RecordingPlayerViewModel(Substitute.For<VelaShell.Core.Recording.ISessionRecordingStore>());
            MountAndRun(new RecordingPlayerView(recVm), () => Save("08-recording-player"));

            // 6. SshConnectionInfoWindow (populated negotiated connection details)
            var sshInfoVm = new SshConnectionInfoViewModel("prod-web-01", CreateSyntheticSshDetails);
            MountAndRun(new SshConnectionInfoWindow(sshInfoVm), () => Save("09-ssh-info"));

            // 7. Tooltip 0.1.13 visual showcase (short / medium Chinese / long wrapping)
            var tipHost = new TooltipVisualShowcase(session.Context.Overlays);
            MountAndRun(tipHost, () =>
            {
                Pump();
                tipHost.ShowAll();
                Save("10-tooltip-0113");
            });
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

    [STATestMethod]
    public void CaptureDialogsAndToolsNativeFrames()
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_PARITY_DIALOGS_DIR");
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_DIALOGS_DIR on an interactive Windows desktop with Vulkan.");
            return;
        }
        Directory.CreateDirectory(directory);
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        SynchronizationContext? context = SynchronizationContext.Current;
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "VelaShell Dialogs Parity";
        builder.Window.Width = 960;
        builder.Window.Height = 680;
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
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var locService = new LocalizationService();
            locService.SetLanguage("zh-Hans");
            LocalizedStrings.Instance.Attach(locService);

            using var app = builder.Build();
            using var session = app.CreateSession();
            var window = (Win32NativeWindow)session.Window;
            var arc = app.Services.GetRequiredService<ArcConfigProvider>();
            var state = app.Services.GetRequiredService<VelaThemeState>();
            VelaUiHost.Attach(app.Services, app.Services.GetRequiredService<IWowUIDesktopServices>(), session, arc, state);
            VelaUiHost.SetTestOverrides(new InMemoryClipboard(), builder.Window.FileDialogs);
            window.Show();
            if (window.ScaleFactor != 1f) Assert.IsTrue(window.SimulateDpiChange(96));

            using var raster = new SkiaWasmRenderBackend(builder.Window.Fonts);
            int curW = 960;
            int curH = 680;
            Assert.IsTrue(window.SetClientSize(curW, curH));
            raster.OnSurfaceChanged(curW, curH, 1f);
            state.ApplyTheme(UiThemeCatalog.DefaultDark);
            session.ApplyTheme();

            void Resize(int w, int h)
            {
                if (curW == w && curH == h) return;
                curW = w;
                curH = h;
                Assert.IsTrue(window.SetClientSize(w, h));
                raster.OnSurfaceChanged(w, h, 1f);
            }

            void Pump()
            {
                session.Window.PollEvents();
                ((UiDispatcher)session.Dispatcher).DrainPending();
                session.Scheduler.FlushFrame();
                session.Arena.MarkDirty(session.Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
                session.Pipeline.RequestFrame();
                session.RenderFrame(16.0);
            }

            void Save(string name)
            {
                var gpu = (ImpellerRenderBackend)session.Backend;
                for (int i = 0; i < 12; i++) Pump();
                gpu.Flush();
                var commands = new DisplayList();
                gpu.RasterFrameExecuting += commands.CopyFrom;
                try { Pump(); gpu.Flush(); }
                finally { gpu.RasterFrameExecuting -= commands.CopyFrom; }
                raster.SubmitFrame(commands, curW, curH, 1f);
                Assert.IsTrue(raster.SaveSnapshotPng(Path.Combine(directory, $"{name}.png")));
            }

            void Capture(string name, int w, int h, ArcComponentBase view, Action? afterMount = null)
            {
                Resize(w, h);
                view.Mount(session.Arena, session.Context.Root);
                try
                {
                    ((IArcThemedComponent)view).ApplyTheme(session.Arena, arc);
                    afterMount?.Invoke();
                    Save(name);
                }
                finally
                {
                    view.Unmount(session.Arena);
                    ((UiDispatcher)session.Dispatcher).DrainPending();
                }
            }

            var sampleProfile = new SessionProfile { Id = Guid.NewGuid(), Name = "prod-web-01", Host = "10.0.12.34", Port = 22, Username = "ops" };
            var repo = Substitute.For<ISessionRepository>();
            repo.GetAllSessionsAsync().Returns([sampleProfile]);
            repo.GetAllGroupsAsync().Returns([new ServerGroup { Id = Guid.NewGuid(), Name = "生产环境" }]);

            // 1. AuthenticationDialogView
            Capture("01-auth-dialog", 520, 430, new AuthenticationDialogView { ViewModel = new AuthenticationDialogViewModel("10.0.12.34", 22, "ops") });

            // 2. HostKeyPromptView (Changed warning + RandomArt)
            Capture("02-host-key-mismatch", 580, 560, new HostKeyPromptView
            {
                ViewModel = new HostKeyPromptViewModel(
                    "prod-web-01.corp.internal", 22, "ssh-ed25519",
                    "SHA256:9xKmP4qR8vL2nT6yW1zA3bC5dE7fG0hJ2kM4nP6qR8s",
                    VelaShell.Core.Ssh.HostKeyVerification.Changed,
                    knownFingerprint: "SHA256:oldFp1234567890abcdef1234567890abcdef123456",
                    randomArt: "+--[ED25519 256]--+\n|   .o+*+..       |\n|   ..+o*o        |\n|    o.O.=        |\n|   . = X o       |\n|    . = S .      |\n|     o + E       |\n|    . + = .      |\n|     o * +       |\n|      oo*+       |\n+----[SHA256]-----+")
            });

            // 3. AgentSignPromptView
            Capture("03-agent-sign-prompt", 520, 380, new AgentSignPromptView
            {
                ViewModel = new AgentSignPromptViewModel(new VelaShell.Core.Ssh.AgentSignRequest(
                    Target: "bastion.corp.internal", KeyType: "ssh-ed25519",
                    Fingerprint: "SHA256:9xKmP4qR8vL2nT6yW1zA3bC5dE7fG0hJ2kM4nP6qR8s",
                    Comment: "ops@workstation", Timeout: TimeSpan.FromSeconds(30)))
            });

            // 4. MasterPasswordDialogView
            var masterSvc = Substitute.For<IMasterPasswordService>();
            masterSvc.GetStatus().Returns(new MasterKeyStatus { Protection = MasterKeyProtection.UserBoundFile });
            Capture("04-master-password", 460, 340, new MasterPasswordDialogView { ViewModel = new MasterPasswordDialogViewModel(masterSvc, MasterPasswordDialogMode.Unlock) });

            // 5. SharedCredentialEditorView
            Capture("05-shared-credential", 580, 560, new SharedCredentialEditorView { ViewModel = new SharedCredentialEditorViewModel(null, [sampleProfile]) });

            // 6. CommandPaletteView
            var paletteVm = new CommandPaletteViewModel(() =>
            [
                new CommandPaletteItem("会话", "prod-web-01", static () => { }, hint: "ops@10.0.12.34:22", tag: "SSH", isSession: true),
                new CommandPaletteItem("会话", "db-master-01", static () => { }, hint: "postgres@10.0.12.50:22", tag: "SSH", isSession: true),
                new CommandPaletteItem("命令", "打开系统资源监控", static () => { }, hint: "Ctrl+Shift+M", tag: "工具"),
                new CommandPaletteItem("命令", "目录同步 (Directory Sync)", static () => { }, hint: "SFTP", tag: "工具"),
                new CommandPaletteItem("命令", "切换主题 / 外观设置", static () => { }, hint: "Ctrl+,", tag: "设置")
            ]);
            paletteVm.Open();
            Capture("06-command-palette", 640, 460, new CommandPaletteView { ViewModel = paletteVm });

            // 7. SessionBatchEditView
            Capture("07-session-batch-edit", 640, 580, new SessionBatchEditView { ViewModel = new SessionBatchEditViewModel([sampleProfile], [sampleProfile], [], repo) });

            // 8. SessionExportView
            Capture("08-session-export", 560, 520, new SessionExportView
            {
                ViewModel = new SessionExportViewModel(Substitute.For<ISessionArchiveService>(), new SessionExportRequest([sampleProfile.Id], null, ExportAll: true))
            });

            // 9. SessionImportView
            Capture("09-session-import", 720, 540, new SessionImportView { ViewModel = new SessionImportViewModel([]) });

            // 10. PluginManagerWindow
            string tempPluginDir = Path.Combine(Path.GetTempPath(), $"vela-parity-plug-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempPluginDir);
            try
            {
                var plugMgr = new VelaShell.Infrastructure.Plugins.PluginManager(new VelaShell.Infrastructure.Plugins.PluginManagerOptions
                {
                    PluginRoots = [tempPluginDir],
                    DataRootDirectory = tempPluginDir
                });
                Capture("10-plugin-manager", 980, 660, new PluginManagerWindow(new PluginManagerViewModel(plugMgr, gate: null)));
            }
            finally { try { Directory.Delete(tempPluginDir, true); } catch { } }

            // 11. DirectorySyncWindow (验证 FileMask Tooltip 修复)
            var sftp = Substitute.For<VelaShell.Core.Sftp.ISftpService>();
            sftp.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
            var remotePane = new FileBrowserViewModel(sftp, Guid.NewGuid()) { TransferOptions = new TransferOptions() };
            var syncVm = new DirectorySyncViewModel(sftp, Guid.NewGuid(), remotePane, new DirectorySyncSettings(), Path.GetTempPath(), "/srv/app", false, "prod-web-01");
            Capture("11-directory-sync", 1040, 680, new DirectorySyncWindow(syncVm));

            // 12. TunnelPanelView (验证限速输入框 Tooltip 修复与建隧道表单)
            var tunnelVm = new TunnelPanelViewModel(Substitute.For<VelaShell.Presentation.Services.ITunnelWorkflowService>(), () => Task.FromResult<IReadOnlyList<SessionProfile>>([sampleProfile]));
            Capture("12-tunnel-panel", 420, 720, new TunnelPanelView { ViewModel = tunnelVm });

            // 13. AuditLogView
            Capture("13-audit-log", 1020, 660, new AuditLogView(new AuditLogViewModel(Substitute.For<IAuditLogService>())));

            // 14. TraceRouteWindow
            Capture("14-traceroute", 960, 620, new TraceRouteWindow(new TraceRouteViewModel(Substitute.For<VelaShell.Core.Diagnostics.ITraceRouteService>())));

            // 15. RemoteFileEditorView
            string tempEditDir = Path.Combine(Path.GetTempPath(), $"vela-parity-edit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempEditDir);
            string tempConf = Path.Combine(tempEditDir, "nginx.conf");
            File.WriteAllText(tempConf, "worker_processes auto;\nevents {\n    worker_connections 4096;\n}\nhttp {\n    include mime.types;\n    server {\n        listen 80;\n        server_name prod.example.com;\n        location / {\n            proxy_pass http://127.0.0.1:5000;\n        }\n    }\n}\n");
            try
            {
                Capture("15-remote-editor", 960, 640, new RemoteFileEditorView("nginx.conf", "/etc/nginx/nginx.conf", tempConf, static () => Task.CompletedTask));
            }
            finally { try { Directory.Delete(tempEditDir, true); } catch { } }

            // 16. ConnectionDiagnosticsView
            Capture("16-diagnostics", 780, 580, new ConnectionDiagnosticsView
            {
                ViewModel = new ConnectionDiagnosticsViewModel(sampleProfile, Substitute.For<VelaShell.Presentation.Services.IConnectionDiagnosticsService>())
            });

            // 17. MessageDialog (Danger Confirm)
            Capture("17-message-dialog", 480, 250, new MessageDialog
            {
                DialogTitle = "重置全部设置？",
                Message = "这将把界面外观、终端、快捷键和传输设置全部恢复为默认值，已保存的连接档案不受影响。",
                Kind = MessageDialogKind.Warning,
                ConfirmText = "恢复默认",
                CancelText = "取消",
                Danger = true
            });

            // 18. PluginPermissionDialog
            Capture("18-plugin-permission", 540, 360, new PluginPermissionDialog
            {
                DialogTitle = "插件权限确认",
                Message = "VelaShell Copilot 请求在 prod-web-01 上执行以下命令：",
                Preview = "systemctl daemon-reload && systemctl restart polardbx.service",
                IconKey = "Icon.terminal"
            });

            // 19. SettingsTransferView
            Capture("19-settings-transfer", 580, 540, new SettingsTransferView
            {
                ViewModel = new SettingsTransferViewModel(SettingsTransferMode.Export, SettingsCategories.All)
            });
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

    private sealed class TooltipVisualShowcase(WowUI.Controls.PortalOverlayManager overlays) : ArcComponentBase
    {
        private readonly ArcTooltip _short = new() { Text = "F5", DelayMs = 0, Placement = WowUI.Controls.OverlayPlacement.Bottom, OverlayManager = overlays };
        private readonly ArcTooltip _medium = new() { Text = "保存设置并立即生效 (Ctrl+S)", DelayMs = 0, Placement = WowUI.Controls.OverlayPlacement.Bottom, OverlayManager = overlays };
        private readonly ArcTooltip _long = new() { Text = "这是一段较长的中文说明文字，用于实机检查 0.1.13 动态测量气泡在达到默认 360px 最大宽度后能否自然折行且背景贴合内容。", DelayMs = 0, Placement = WowUI.Controls.OverlayPlacement.Bottom, OverlayManager = overlays };

        public void ShowAll()
        {
            _short.Show();
            _medium.Show();
            _long.Show();
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            NodeId root = ctx.CreateElement(ElementTag.Div, "TooltipShowcase");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration
            {
                IsFlexRow = true,
                Gap = 220f,
                Padding = EdgeInsets.All(80f),
                Width = 1280f,
                Height = 800f,
            });
            MountTip(ref ctx, root, _short, "Short", ref disposables);
            MountTip(ref ctx, root, _medium, "Medium CJK", ref disposables);
            MountTip(ref ctx, root, _long, "Long CJK", ref disposables);
            return root;
        }

        private static void MountTip(ref ComponentMountContext ctx, NodeId root, ArcTooltip tip, string label, ref DisposableBag disposables)
        {
            ctx.MountChild(tip, root, ref disposables);
            NodeId trigger = tip.RootNode;
            NodeId btn = ctx.CreateElement(ElementTag.Button, label);
            StyleResolver.SetInlineStyle(ctx.Arena, btn, new StyleDeclaration
            {
                Padding = EdgeInsets.Symmetric(6f, 12f),
                BorderRadius = 4f,
                Background = VelaUiHost.ThemeState.Tokens.Value.BgSurface,
            });
            ctx.CreateText(btn, label, label + ".Text");
            ctx.AttachChild(trigger, btn);
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config) { }
    }

    private static SessionMetrics CreateSyntheticMetrics(int tick)
    {
        var sb = new StringBuilder();
        sb.AppendLine("__P__\n16");
        sb.AppendLine("__L__\n4.82 3.91 3.45 4/418 19234");
        long memTotal = 64L * 1024 * 1024 * 1024;
        long memUsed = (long)((36.4 + (tick % 5) * 0.6) * 1024 * 1024 * 1024);
        sb.AppendLine($"__M__\n{memTotal} {memUsed} {8L * 1024 * 1024 * 1024} {512L * 1024 * 1024}");
        sb.AppendLine($"__D__\n{960L * 1024 * 1024 * 1024} {418L * 1024 * 1024 * 1024}");
        sb.AppendLine("__O__\nUbuntu 24.04.2 LTS");
        sb.AppendLine("__K__\n6.8.0-51-generic");
        sb.AppendLine("__S__\ncpu  120000 1000 45000 820000 12000 0 2000 0");
        sb.AppendLine("__N__\n9823412340 4192837410");
        sb.AppendLine($"__DL__\n/dev/nvme0n1p2 ext4 {960L * 1024 * 1024 * 1024} {418L * 1024 * 1024 * 1024} /");
        sb.AppendLine("__C__");
        for (int c = 0; c < 16; c++)
        {
            sb.AppendLine($"cpu{c} 10000 100 3000 40000 500 0 100 0");
        }
        sb.AppendLine("__NI__\neth0 9823412340 4192837410");
        sb.AppendLine("__MI__\nMemAvailable: 26843545\nBuffers: 1048576\nCached: 14680064\nSReclaimable: 1572864\nShmem: 524288\nDirty: 32768");
        sb.AppendLine("__IO__\nnvme0n1|120400|98320|42100");
        sb.AppendLine("__UT__\n1248320.5");
        sb.AppendLine("__FQ__\n3420");
        sb.AppendLine("__PC__\n214");
        sb.AppendLine("__NF__\neth0|52:54:00:ab:cd:ef|1500|10000|up|1|full|0|0|0|0");
        sb.AppendLine("__IP__\neth0 10.0.12.34/24");

        SessionMetrics metrics = SessionMetrics.Parse(sb.ToString())!;
        double wave = Math.Sin(tick * 0.55) * 18.0 + Math.Cos(tick * 0.3) * 8.0;
        double cpu = Math.Clamp(42.0 + wave, 8.0, 94.0);
        metrics.CpuPercent = cpu;
        metrics.Cpu = new CpuBreakdown(User: cpu * 0.72, System: cpu * 0.21, IoWait: cpu * 0.06, Steal: 0.4);
        var corePercents = new double[16];
        for (int c = 0; c < 16; c++)
        {
            corePercents[c] = Math.Clamp(12.0 + ((c * 17 + tick * 9) % 82), 2.0, 98.0);
        }
        metrics.CorePercents = corePercents;
        metrics.HasNetRates = true;
        metrics.NetRxBytesPerSec = (18.5 + (tick % 6) * 4.2) * 1024 * 1024;
        metrics.NetTxBytesPerSec = (6.4 + (tick % 4) * 2.1) * 1024 * 1024;
        metrics.NicRates = [new NetInterfaceRate("eth0", metrics.NetRxBytesPerSec, metrics.NetTxBytesPerSec)];
        metrics.DiskIoRates = [new DiskIoRate("nvme0n1", (45.0 + tick * 3.1) * 1024 * 1024, (22.0 + (tick % 5) * 6.5) * 1024 * 1024, Math.Clamp(18.0 + tick * 3.5, 5.0, 88.0))];
        metrics.ContextSwitchesPerSec = 42800 + tick * 650;
        return metrics;
    }

    private static VelaShell.Core.Processes.RemoteProcessSnapshot CreateSyntheticProcesses() => new()
    {
        CpuCores = 16,
        CpuPercent = 38.6,
        MemTotalBytes = 64L * 1024 * 1024 * 1024,
        MemUsedBytes = 37L * 1024 * 1024 * 1024,
        UptimeSeconds = 1248320,
        Processes =
        [
            new() { Pid = 1, ParentPid = 0, User = "root", Name = "systemd", CommandLine = "/sbin/init splash", State = "Ss", Threads = 1, MemoryBytes = 16L * 1024 * 1024, MemoryPercent = 0.03, ElapsedSeconds = 1248320, CpuPercent = 0.1 },
            new() { Pid = 1042, ParentPid = 1, User = "root", Name = "sshd", CommandLine = "sshd: /usr/sbin/sshd -D [listener]", State = "Ss", Threads = 1, MemoryBytes = 12L * 1024 * 1024, MemoryPercent = 0.02, ElapsedSeconds = 1248300, CpuPercent = 0.2 },
            new() { Pid = 2210, ParentPid = 1, User = "www-data", Name = "nginx", CommandLine = "nginx: master process /usr/sbin/nginx -g daemon on;", State = "Ss", Threads = 1, MemoryBytes = 24L * 1024 * 1024, MemoryPercent = 0.04, ElapsedSeconds = 980420, CpuPercent = 0.4 },
            new() { Pid = 2214, ParentPid = 2210, User = "www-data", Name = "nginx", CommandLine = "nginx: worker process", State = "S", Threads = 4, MemoryBytes = 186L * 1024 * 1024, MemoryPercent = 0.29, ElapsedSeconds = 980418, CpuPercent = 4.6 },
            new() { Pid = 3812, ParentPid = 1, User = "postgres", Name = "postgres", CommandLine = "/usr/lib/postgresql/16/bin/postgres -D /var/lib/postgresql/16/main", State = "Ss", Threads = 12, MemoryBytes = 6840L * 1024 * 1024, MemoryPercent = 10.69, ElapsedSeconds = 612000, CpuPercent = 14.8 },
            new() { Pid = 4105, ParentPid = 1, User = "ops", Name = "dotnet", CommandLine = "dotnet /srv/velashell/api/VelaApi.dll --urls http://0.0.0.0:5000", State = "Sl", Threads = 48, MemoryBytes = 2420L * 1024 * 1024, MemoryPercent = 3.78, ElapsedSeconds = 184210, CpuPercent = 12.3 },
            new() { Pid = 4480, ParentPid = 1, User = "redis", Name = "redis-server", CommandLine = "/usr/bin/redis-server 127.0.0.1:6379", State = "Ssl", Threads = 5, MemoryBytes = 940L * 1024 * 1024, MemoryPercent = 1.47, ElapsedSeconds = 612010, CpuPercent = 3.4 },
            new() { Pid = 5920, ParentPid = 4105, User = "ops", Name = "python3", CommandLine = "python3 /srv/ml/worker.py --batch-size 64", State = "Rl", Threads = 16, MemoryBytes = 8120L * 1024 * 1024, MemoryPercent = 12.69, ElapsedSeconds = 4210, CpuPercent = 76.4 },
        ]
    };

    private static VelaShell.Core.Ssh.SshConnectionDetails CreateSyntheticSshDetails() => new()
    {
        Target = "ops@10.0.12.34:22",
        CapturedAt = DateTimeOffset.Now,
        IsAlive = true,
        PeerVersion = "SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.8",
        HostKey = new("ssh-ed25519", 256, "SHA256:9xKmP4qR8vL2nT6yW1zA3bC5dE7fG0hJ2kM4nP6qR8s", false),
        SessionId = "4a8f12c9e703b1d52f6a901c8b3e47d09c2e5a7f14b8d60e3a21c7f9b5e81d04",
        PeerSupportsPing = true,
        Algorithms = new()
        {
            KeyExchange = "mlkem768x25519-sha256",
            HostKey = "ssh-ed25519",
            EncryptionClientToServer = "chacha20-poly1305@openssh.com",
            EncryptionServerToClient = "chacha20-poly1305@openssh.com",
            CompressionClientToServer = "none",
            CompressionServerToClient = "none",
            StrictKeyExchange = true,
            ExtensionNegotiation = true,
        },
        AuthenticationMethod = "publickey",
        ServerSignatureAlgorithms = ["ssh-ed25519", "rsa-sha2-512", "rsa-sha2-256"],
        Timings = new(
            Dialing: TimeSpan.FromMilliseconds(18),
            VersionExchange: TimeSpan.FromMilliseconds(12),
            KeyExchange: TimeSpan.FromMilliseconds(34),
            Authentication: TimeSpan.FromMilliseconds(21)),
        LastRoundTrip = TimeSpan.FromMilliseconds(11.4),
        RekeyCount = 1,
        LastRekey = new(VelaShell.Core.Ssh.SshRekeyReason.Interval, 3600000, 3600000, TimeSpan.FromMilliseconds(29)),
        BytesSent = 48_291_040,
        BytesReceived = 312_849_120,
        PacketsSent = 64_120,
        PacketsReceived = 218_450,
        ObscureKeystrokeTiming = true,
        Hops =
        [
            new("jump@bastion.corp.internal:22", "SSH-2.0-OpenSSH_9.6p1", "curve25519-sha256", "ssh-ed25519", "aes256-gcm@openssh.com", "publickey", true),
        ],
        Channels =
        [
            new(0, "session", VelaShell.Core.Ssh.SshChannelPhase.Open, DateTimeOffset.Now - TimeSpan.FromMinutes(42), 1_240_320, 48_920_110),
            new(1, "direct-tcpip", VelaShell.Core.Ssh.SshChannelPhase.Open, DateTimeOffset.Now - TimeSpan.FromMinutes(15), 8_420_000, 62_110_400),
        ]
    };
}
