using System.Runtime.InteropServices;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>DWM 策略的原生入口与 BOOL 布局验证;窗口始终隐藏,不占用桌面或改变焦点。</summary>
[TestClass]
[TestCategory("WindowChrome")]
[OSCondition(OperatingSystems.Windows)]
public sealed partial class Win32WindowChromeNativeTests
{
    [TestMethod]
    public void RenderingPolicyAndFrameExtension_ToggleOnAHiddenWindow_WithoutChangingGeometryOrFocus()
    {
        nint foreground = GetForegroundWindow();
        nint window = CreateWindowExW(0x08000000, "STATIC", null, 0x80C40000, 0, 0, 160, 100, 0, 0, 0, 0);
        Assert.AreNotEqual(nint.Zero, window, $"CreateWindowExW: {Marshal.GetLastWin32Error()}");
        try
        {
            Assert.IsTrue(GetWindowRect(window, out NativeRect initial));
            Assert.IsTrue(GetClientRect(window, out NativeRect initialClient));
            foreach (bool expanded in new[] { false, true, false })
            {
                int setResult = Win32WindowChrome.SetNonClientRendering(window, expanded);
                Assert.AreEqual(0, setResult);
                int frameResult = Win32WindowChrome.SetFrameExtension(window, !expanded);
                Assert.AreEqual(0, frameResult);
                int getResult = DwmGetWindowAttribute(window, 1, out int enabled, sizeof(int));
                Assert.AreEqual(0, getResult);
                Assert.AreEqual(expanded ? 0 : 1, enabled, "DWM 的实际绘制状态必须跟随策略。");
                Assert.IsTrue(GetWindowRect(window, out NativeRect current));
                Assert.AreEqual(initial, current, "切换框架不能改变窗口或客户区尺寸。");
                Assert.IsTrue(GetClientRect(window, out NativeRect currentClient));
                Assert.AreEqual(initialClient, currentClient);
                Assert.IsFalse(IsWindowVisible(window));
            }
            Assert.AreEqual(foreground, GetForegroundWindow());
        }
        finally
        {
            _ = DestroyWindow(window);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint extendedStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out NativeRect rect);

    [LibraryImport("user32.dll", EntryPoint = "GetClientRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint window, out NativeRect rect);

    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow", SetLastError = false)]
    private static partial nint GetForegroundWindow();

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute", SetLastError = false)]
    private static partial int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
}
