using System.Runtime.InteropServices;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.Tests.Views;

/// <summary>
/// 验证 Windows 主窗口首帧前隐身（Opacity=0 + DWMWA_CLOAK）及首帧后原子显影流程，
/// 防止冷启动时在启动画面后方出现巨大透明空框，同时确保不会污染后续次级窗口选项。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
public sealed class AppStartupCloakTests
{
    private const int DwmwaCloaked = 14;
    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [STATestMethod]
    public void StartupCloakAndOpacity_HidesBeforeFirstFrameAndRestoresCleanly()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Requires interactive Windows desktop with DWM.");
            return;
        }

        WowUIDesktopApplicationBuilder builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "VelaShell Cloak Check";
        builder.Window.Width = 640;
        builder.Window.Height = 400;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.EnableInputRouting = false;
        builder.Window.Opacity = 0f;
        builder.Window.ConfigureNativeWindow = static w => App.SetWindowCloaked(w.NativeWindowHandle, cloaked: true);

        using WowUIDesktopApplication app = builder.Build();
        using WowUIDesktopSession session = app.CreateSession();
        nint hwnd = session.Window.NativeWindowHandle;
        Assert.AreNotEqual(0, hwnd);

        // 1. 主窗口刚创建完成、首帧未呈帧前：必须处于 0% 透明且被 DWM Cloak 隐藏。
        Assert.IsTrue((GetWindowLongW(hwnd, GwlExStyle) & WsExLayered) != 0, "启动隐身阶段应已挂上 WS_EX_LAYERED。");
        Assert.AreEqual(0, DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloakedBefore, sizeof(int)));
        Assert.AreNotEqual(0, cloakedBefore, "启动隐身阶段 DWMWA_CLOAKED 应为非零（已 Cloak）。");

        // 2. 立即还原 Options，避免次级窗口克隆到隐身配置。
        app.Options.Opacity = 1f;
        app.Options.ConfigureNativeWindow = null;
        WowUIDesktopOptions cloned = app.Options.Clone();
        Assert.AreEqual(1f, cloned.Opacity);
        Assert.IsNull(cloned.ConfigureNativeWindow);

        // 3. 首帧渲染并 Flush 后解除隐身：WS_EX_LAYERED 与 DWMWA_CLOAKED 均应清除。
        _ = session.RenderFrame(16.0);
        session.Backend.Flush();
        Assert.IsTrue(session.Window.TrySetWindowOpacity(1f));
        App.SetWindowCloaked(hwnd, cloaked: false);

        Assert.AreEqual(0, GetWindowLongW(hwnd, GwlExStyle) & WsExLayered, "恢复 100% 不透明度后应移除 WS_EX_LAYERED。");
        Assert.AreEqual(0, DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloakedAfter, sizeof(int)));
        Assert.AreEqual(0, cloakedAfter, "首帧显影后 DWMWA_CLOAKED 应回到 0。");
    }
}
