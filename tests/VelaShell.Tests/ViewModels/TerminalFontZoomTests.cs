using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Threading;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 终端字号临时缩放与重置回归测试(#926):
/// 缩放只作用于当前标签的运行期显示,不覆写 <see cref="AppSettings.TerminalFontSize" />;
/// 无论放大还是缩小、无论过多久再执行 <c>view.zoom.reset</c>(Ctrl+0 / 命令面板),都应回到设置字号。
/// </summary>
[TestClass]
[TestCategory("TerminalSettings")]
public sealed class TerminalFontZoomTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TerminalFontZoomTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    private static LocalShellInfo DeferredShell(string name = "PowerShell") =>
        new("pwsh", name, "pwsh", Elevated: true);

    [TestMethod]
    public Task ZoomCommands_DoNotOverwriteSettings_AndResetRestoresConfiguredFontSize() =>
        _session.RunOnUiAsync(async () =>
        {
            var settingsService = new MemorySettingsService(new AppSettings { TerminalFontSize = 16 });
            using var control = new VelaTerminalControl();
            var vm = new MainWindowViewModel(
                terminalEmulatorFactory: () => control,
                settingsService: settingsService);
            await vm.InitializeAsync();
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);

            Assert.AreEqual(16, control.FontSize);
            Assert.AreEqual(16, control.BaseFontSize);

            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.AreEqual(19, control.FontSize);

            // 超过原 400ms 防抖窗口,验证不会再悄悄把缩放后的字号写回设置(#926)。
            await Task.Delay(500);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, settingsService.SaveCount, "临时缩放不应写回全局设置");
            Assert.AreEqual(16, settingsService.Current.TerminalFontSize, "设置中的基准字号不应被缩放覆盖");

            Assert.IsTrue(vm.Commands.Execute("view.zoom.reset"));
            Assert.AreEqual(16, control.FontSize, "放大后重置应回到设置中的字号");

            Assert.IsTrue(vm.Commands.Execute("view.zoom.out"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.out"));
            Assert.AreEqual(14, control.FontSize);

            Assert.IsTrue(vm.Commands.Execute("view.zoom.reset"));
            Assert.AreEqual(16, control.FontSize, "缩小后重置应回到设置中的字号");
            Assert.AreEqual(0, settingsService.SaveCount, "重置字号同样不应触发设置落盘");
        });

    [TestMethod]
    public Task TemporaryZoom_SurvivesUnrelatedSettingsSave_AndUpdatesWhenSettingsFontSizeChanges() =>
        _session.RunOnUiAsync(async () =>
        {
            var settingsService = new MemorySettingsService(new AppSettings { TerminalFontSize = 15 });
            using var control = new VelaTerminalControl();
            var vm = new MainWindowViewModel(
                terminalEmulatorFactory: () => control,
                settingsService: settingsService);
            await vm.InitializeAsync();
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);

            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.AreEqual(19, control.FontSize);

            // 保存无关设置(回滚行数变化、字号未变):不应冲掉当前标签的临时缩放。
            await settingsService.SaveSettingsAsync(new AppSettings
            {
                TerminalFontSize = 15,
                ScrollbackLines = 25_000,
            });
            await WaitForUiConditionAsync(() => control.ScrollbackLines == 25_000);
            Assert.AreEqual(25_000, control.ScrollbackLines);
            Assert.AreEqual(19, control.FontSize, "保存其他设置时应保留当前标签的临时缩放");

            // 设置页显式修改字号并保存:标签立即采用新字号,此后重置回到新字号。
            await settingsService.SaveSettingsAsync(new AppSettings
            {
                TerminalFontSize = 18,
                ScrollbackLines = 25_000,
            });
            await WaitForUiConditionAsync(() => Math.Abs(control.FontSize - 18) < 0.01);
            Assert.AreEqual(18, control.BaseFontSize);
            Assert.AreEqual(18, control.FontSize);

            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.AreEqual(20, control.FontSize);

            Assert.IsTrue(vm.Commands.Execute("view.zoom.reset"));
            Assert.AreEqual(18, control.FontSize, "重置字号应回到最新保存的设置字号");
        });

    [TestMethod]
    public Task TemporaryZoom_OnlyAffectsActiveTab() =>
        _session.RunOnUiAsync(async () =>
        {
            var settingsService = new MemorySettingsService(new AppSettings { TerminalFontSize = 15 });
            using var first = new VelaTerminalControl();
            using var second = new VelaTerminalControl();
            Queue<VelaTerminalControl> controls = new([first, second]);
            var vm = new MainWindowViewModel(
                terminalEmulatorFactory: () => controls.Dequeue(),
                settingsService: settingsService);
            await vm.InitializeAsync();
            await vm.OpenLocalTerminalAsync(DeferredShell("Tab-1"), workingDirectory: null, deferElevation: true);
            await vm.OpenLocalTerminalAsync(DeferredShell("Tab-2"), workingDirectory: null, deferElevation: true);

            // 新打开的第二个标签是当前活动标签。
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));
            Assert.IsTrue(vm.Commands.Execute("view.zoom.in"));

            Assert.AreEqual(18, second.FontSize);
            Assert.AreEqual(15, first.FontSize, "临时缩放只作用于当前活动标签,不扰动其他标签");

            Assert.IsTrue(vm.Commands.Execute("view.zoom.reset"));
            Assert.AreEqual(15, second.FontSize);
            Assert.AreEqual(15, first.FontSize);
        });

    [TestMethod]
    public Task WindowKeyBindings_ZoomAndResetViaMainRowAndNumpadKeys() =>
        _session.RunOnUiAsync(async () =>
        {
            var settingsService = new MemorySettingsService(new AppSettings { TerminalFontSize = 16 });
            using var control = new VelaTerminalControl();
            var vm = new MainWindowViewModel(
                terminalEmulatorFactory: () => control,
                settingsService: settingsService);
            await vm.InitializeAsync();
            await vm.OpenLocalTerminalAsync(DeferredShell(), workingDirectory: null, deferElevation: true);

            var window = new Window { Content = control };
            ShortcutKeyBindings.Apply(window.KeyBindings, ShortcutKeymap.Default, vm.ShortcutCommand);
            window.Show();
            control.Focus();
            try
            {
                Press(window, Key.OemPlus, PhysicalKey.Equal, RawInputModifiers.Control);
                Press(window, Key.OemPlus, PhysicalKey.Equal, RawInputModifiers.Control | RawInputModifiers.Shift);
                Press(window, Key.Add, PhysicalKey.NumPadAdd, RawInputModifiers.Control);
                Assert.AreEqual(19, control.FontSize);

                Press(window, Key.NumPad0, PhysicalKey.NumPad0, RawInputModifiers.Control);
                Assert.AreEqual(16, control.FontSize, "小键盘 Ctrl+0 应重置到设置字号");

                Press(window, Key.Subtract, PhysicalKey.NumPadSubtract, RawInputModifiers.Control);
                Press(window, Key.OemMinus, PhysicalKey.Minus, RawInputModifiers.Control);
                Assert.AreEqual(14, control.FontSize);

                Press(window, Key.D0, PhysicalKey.Digit0, RawInputModifiers.Control);
                Assert.AreEqual(16, control.FontSize, "主键盘 Ctrl+0 应重置到设置字号");

                Assert.IsFalse(control.IsImeComposing);
                TextInputMethodClientRequestedEventArgs imeReq = new()
                {
                    RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
                };
                control.RaiseEvent(imeReq);
                Assert.IsNotNull(imeReq.Client);
                imeReq.Client.SetPreeditText("ni");
                Assert.IsTrue(control.IsImeComposing, "组字期间应识别为正在组字以避让 IME 兜底");
                imeReq.Client.SetPreeditText(null);
                Assert.IsFalse(control.IsImeComposing);
            }
            finally
            {
                window.Close();
            }
        });

    private static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitForUiConditionAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class MemorySettingsService(AppSettings initial) : ISettingsService
    {
        private int _saveCount;

        public event Action<AppSettings>? SettingsSaved;

        public AppSettings Current { get; private set; } = initial;

        public int SaveCount => Volatile.Read(ref _saveCount);

        public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Current);

        public Task SaveSettingsAsync(AppSettings settings)
        {
            Current = settings;
            Interlocked.Increment(ref _saveCount);
            SettingsSaved?.Invoke(settings);
            return Task.CompletedTask;
        }

        public Task<AppState> GetStateAsync() => Task.FromResult(new AppState());

        public Task SaveStateAsync(AppState state) => Task.CompletedTask;
    }
}
