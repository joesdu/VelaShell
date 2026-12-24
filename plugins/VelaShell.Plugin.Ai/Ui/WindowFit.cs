using WowUI.Core;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// 插件窗口的初始尺寸:按设计值给,并夹到合理最小边界。
/// </summary>
internal static class WindowFit
{
    private const double MinWidth = 320;
    private const double MinHeight = 240;

    /// <summary>返回夹在安全边界内的初始窗口尺寸。</summary>
    public static (double Width, double Height) Fit(double width, double height, WowComponent? anchor = null)
    {
        _ = anchor;
        return (Math.Max(MinWidth, width), Math.Max(MinHeight, height));
    }
}
