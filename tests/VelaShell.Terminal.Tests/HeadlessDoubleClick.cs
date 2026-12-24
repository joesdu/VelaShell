using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>无头环境下不受计时器抖动影响的确定性双击辅助。</summary>
internal static class HeadlessDoubleClick
{
    /// <summary>在窗口坐标 (<paramref name="x" />, <paramref name="y" />) 处用左键双击。</summary>
    public static void DoubleClick(TerminalTestHost host, float x, float y, KeyModifiers modifiers = KeyModifiers.None)
    {
        host.PointerDown(x, y, button: 0, modifiers: modifiers, clickCount: 1);
        host.PointerUp(x, y, button: 0, modifiers: modifiers);

        host.PointerDown(x, y, button: 0, modifiers: modifiers, clickCount: 2);
        host.PointerUp(x, y, button: 0, modifiers: modifiers);
    }

    /// <summary>元组重载。</summary>
    public static void DoubleClick(TerminalTestHost host, (float X, float Y) point, KeyModifiers modifiers = KeyModifiers.None) =>
        DoubleClick(host, point.X, point.Y, modifiers);
}
