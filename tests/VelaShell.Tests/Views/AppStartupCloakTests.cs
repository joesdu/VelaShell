using System.Runtime.InteropServices;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Tests.Views;

/// <summary>
/// 验证 WowUI 0.1.14 原生主窗口 <see cref="WowUIDesktopOptions.DeferShow"/> 延迟显影流程（joesdu/wow-ui#25），
/// 确保 Borderless + DirectComposition 主窗口在首帧渲染并 Flush 前保持隐藏，冷启动不闪现透明空框。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
public sealed class AppStartupCloakTests
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [STATestMethod]
    public void StartupDeferShow_HidesBeforeFirstFrameAndRevealsCleanlyOnFirstFrame()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Requires interactive Windows desktop.");
            return;
        }

        WowUIDesktopApplicationBuilder builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "VelaShell DeferShow Check";
        builder.Window.Width = 640;
        builder.Window.Height = 400;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.EnableInputRouting = false;
        builder.Window.DeferShow = true;
        builder.Window.AutoExitAfterFrames = 1;

        using WowUIDesktopApplication app = builder.Build();
        bool visibleBeforeRun = true;
        bool nativeVisibleBeforeRun = true;
        bool visibleAfterShow = false;
        bool nativeVisibleAfterShow = false;

        int exitCode = app.Run(session =>
        {
            nint hwnd = session.Window.NativeWindowHandle;
            Assert.AreNotEqual(0, hwnd);
            visibleBeforeRun = session.Window.IsVisible;
            nativeVisibleBeforeRun = IsWindowVisible(hwnd);

            session.Window.Closing += _ =>
            {
                visibleAfterShow = session.Window.IsVisible;
                nativeVisibleAfterShow = IsWindowVisible(hwnd);
            };
            return session.Run();
        });

        Assert.AreEqual(0, exitCode);
        Assert.IsFalse(visibleBeforeRun, "开启 DeferShow 时，进入首帧渲染前窗口逻辑状态应为隐藏。");
        Assert.IsFalse(nativeVisibleBeforeRun, "开启 DeferShow 时，进入首帧渲染前 Win32 窗口不得提前可见。");
        Assert.IsTrue(visibleAfterShow, "首帧完成 Flush 后 WowUIDesktopSession 应自动显影主窗口。");
        Assert.IsTrue(nativeVisibleAfterShow, "首帧完成 Flush 后 Win32 窗口应已可见。");
    }
}
