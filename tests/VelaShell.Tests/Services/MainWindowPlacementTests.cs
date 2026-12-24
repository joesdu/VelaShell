using NSubstitute;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.Tests.Services;

/// <summary>
/// 主窗口「记住上次」的位置与尺寸(#529):关闭时记下什么、启动时摆不摆回去。
/// </summary>
[TestClass]
[TestCategory("WindowPlacement")]
public sealed class MainWindowPlacementTests
{
    private static readonly WindowRect Primary = new(0, 0, 1920, 1040);

    [TestMethod]
    public void IsReachable_InsideTheWorkingArea() =>
        Assert.IsTrue(MainWindowPlacement.IsReachable(new(200, 100), 1440, Primary, 1));

    [TestMethod]
    public void IsReachable_OnAMonitorThatIsGone_IsRejected() =>
        // 上次开在右边的副屏上,这次副屏拔了。
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(2100, 100), 1440, Primary, 1));

    [TestMethod]
    public void IsReachable_TitleBarAboveTheTopEdge_IsRejected() =>
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(200, -1), 1440, Primary, 1));

    [TestMethod]
    public void IsReachable_TitleBarTooCloseToTheBottomEdge_IsRejected()
    {
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(200, 1020), 1440, Primary, 1));
        Assert.IsTrue(MainWindowPlacement.IsReachable(new(200, 1008), 1440, Primary, 1));
    }

    [TestMethod]
    public void IsReachable_PartlyOffTheSide_NeedsEnoughOfTheTitleBar()
    {
        // 窗口大半拖出了左边,右端还露出 200px:抓得住。
        Assert.IsTrue(MainWindowPlacement.IsReachable(new(-1240, 100), 1440, Primary, 1));
        // 只露出 100px:不够。
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(-1340, 100), 1440, Primary, 1));
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(1820, 100), 1440, Primary, 1));
    }

    [TestMethod]
    public void IsReachable_SecondaryMonitorWithNegativeCoordinates() =>
        // 副屏在主屏左上方,坐标整个是负的。
        Assert.IsTrue(MainWindowPlacement.IsReachable(new(-2400, -900), 1440, new(-2560, -1080, 2560, 1040), 1));

    [TestMethod]
    public void IsReachable_ThresholdsScaleWithTheScreen()
    {
        // 露出 200 物理像素:100% 缩放下够 120,200% 缩放下不够 240。
        Assert.IsTrue(MainWindowPlacement.IsReachable(new(1720, 100), 2880, Primary, 1));
        Assert.IsFalse(MainWindowPlacement.IsReachable(new(1720, 100), 2880, Primary, 2));
    }

    [TestMethod]
    public void TryRestorePosition_OffEveryScreen_ReturnsFalse()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            INativeDesktopWindow window = CreateFakeWindow(1000f, 700f, WindowVisualState.Normal);
            Assert.IsFalse(MainWindowPlacement.TryRestorePosition(window, new(999_999, 999_999)));
            Assert.IsFalse(MainWindowPlacement.TryRestorePosition(ui.Session, new(999_999, 999_999)));
        });
    }

    [TestMethod]
    public void SaveTo_ClosedInNormalState_WritesTheCurrentBounds()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            INativeDesktopWindow window = CreateFakeWindow(1200f, 700f, WindowVisualState.Normal);
            using var placement = new MainWindowPlacement(window, trackWhileOpen: false);

            var appearance = new AppearanceOptions { LastWindowMaximized = true };
            placement.SaveTo(appearance);

            Assert.AreEqual(1200, appearance.LastWindowWidth);
            Assert.AreEqual(700, appearance.LastWindowHeight);
            Assert.IsFalse(appearance.LastWindowMaximized);
        });
    }

    [TestMethod]
    public void SaveTo_ResizedThenMaximized_KeepsTheNormalBoundsOfThisSession()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            WindowVisualState state = WindowVisualState.Normal;
            float width = 1000f;
            float height = 700f;
            INativeDesktopWindow window = CreateFakeWindow(() => width, () => height, () => state);
            using var placement = new MainWindowPlacement(window, trackWhileOpen: true);

            // 普通态调整尺寸后排定快照
            width = 1120f;
            height = 740f;
            window.Resized += Raise.Event<Action<int, int, float>>(1120, 740, 1f);
            XTestWire.PumpUi();

            // 随后最大化:窗口扩大到整屏尺寸,状态切为 Maximized
            width = 1936f;
            height = 1056f;
            state = WindowVisualState.Maximized;
            window.WindowStateChanged += Raise.Event<Action<WindowVisualState>>(WindowVisualState.Maximized);
            XTestWire.PumpUi();

            var appearance = new AppearanceOptions { LastWindowX = 10, LastWindowY = 20 };
            placement.SaveTo(appearance);

            Assert.AreEqual(1120, appearance.LastWindowWidth, "最大化后的整屏尺寸不能覆盖普通态尺寸");
            Assert.AreEqual(740, appearance.LastWindowHeight);
            Assert.IsTrue(appearance.LastWindowMaximized);
        });
    }

    [TestMethod]
    public void SaveTo_ClosedWhileMinimized_RemembersWhatItWasBefore()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            WindowVisualState state = WindowVisualState.Normal;
            float width = 1000f;
            float height = 700f;
            INativeDesktopWindow window = CreateFakeWindow(() => width, () => height, () => state);
            using var placement = new MainWindowPlacement(window, trackWhileOpen: true);

            window.Resized += Raise.Event<Action<int, int, float>>(1000, 700, 1f);
            XTestWire.PumpUi();

            state = WindowVisualState.Maximized;
            window.WindowStateChanged += Raise.Event<Action<WindowVisualState>>(WindowVisualState.Maximized);
            XTestWire.PumpUi();

            state = WindowVisualState.Minimized;
            window.WindowStateChanged += Raise.Event<Action<WindowVisualState>>(WindowVisualState.Minimized);
            XTestWire.PumpUi();

            var appearance = new AppearanceOptions();
            placement.SaveTo(appearance);

            Assert.IsTrue(appearance.LastWindowMaximized, "最小化之前是最大化的,下次仍最大化打开");
            Assert.AreEqual(1000, appearance.LastWindowWidth);
            Assert.AreEqual(700, appearance.LastWindowHeight);
        });
    }

    [TestMethod]
    public void SaveTo_NeverInNormalStateThisSession_KeepsWhatWasSaved()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            INativeDesktopWindow window = CreateFakeWindow(1920f, 1040f, WindowVisualState.Maximized);
            using var placement = new MainWindowPlacement(window, trackWhileOpen: true);

            var appearance = new AppearanceOptions { LastWindowX = 40, LastWindowY = 50, LastWindowWidth = 900, LastWindowHeight = 600 };
            placement.SaveTo(appearance);

            Assert.AreEqual(40, appearance.LastWindowX);
            Assert.AreEqual(50, appearance.LastWindowY);
            Assert.AreEqual(900, appearance.LastWindowWidth);
            Assert.AreEqual(600, appearance.LastWindowHeight);
            Assert.IsTrue(appearance.LastWindowMaximized);
        });
    }

    [TestMethod]
    public void SaveTo_WithoutTracking_MaximizedCloseKeepsWhatWasSaved()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            WindowVisualState state = WindowVisualState.Normal;
            INativeDesktopWindow window = CreateFakeWindow(() => 1000f, () => 700f, () => state);
            using var placement = new MainWindowPlacement(window, trackWhileOpen: false);

            state = WindowVisualState.Maximized;
            window.WindowStateChanged += Raise.Event<Action<WindowVisualState>>(WindowVisualState.Maximized);
            XTestWire.PumpUi();

            var appearance = new AppearanceOptions { LastWindowX = 40, LastWindowY = 50, LastWindowWidth = 860, LastWindowHeight = 580 };
            placement.SaveTo(appearance);

            Assert.AreEqual(40, appearance.LastWindowX, "不跟踪的平台上,最大化时关闭沿用上次记下的");
            Assert.AreEqual(50, appearance.LastWindowY);
            Assert.AreEqual(860, appearance.LastWindowWidth);
            Assert.AreEqual(580, appearance.LastWindowHeight);
            Assert.IsTrue(appearance.LastWindowMaximized);
        });
    }

    private static INativeDesktopWindow CreateFakeWindow(float width, float height, WindowVisualState state) =>
        CreateFakeWindow(() => width, () => height, () => state);

    private static INativeDesktopWindow CreateFakeWindow(
        Func<float> width,
        Func<float> height,
        Func<WindowVisualState> state)
    {
        INativeDesktopWindow window = Substitute.For<INativeDesktopWindow>();
        window.LogicalWidth.Returns(_ => width());
        window.LogicalHeight.Returns(_ => height());
        window.WindowState.Returns(_ => state());
        window.ScaleFactor.Returns(1f);
        window.NativeWindowHandle.Returns(nint.Zero);
        return window;
    }
}
