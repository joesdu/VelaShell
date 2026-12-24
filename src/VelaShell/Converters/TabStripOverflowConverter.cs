using VelaShell.Docking.Model;

namespace VelaShell.Converters;

/// <summary>
/// 标签条溢出判定（仅在放不下时显示溢出导航控件）：
/// 横排（顶部 / 底部）比宽度，停到左 / 右侧的纵排比高度，内容比视口长（留 0.5px 容差）时为 true。
/// </summary>
public static class TabStripOverflowConverter
{
    /// <summary>浮点布局容差，避免小数像素累加导致溢出按钮闪烁。</summary>
    public const double Epsilon = 0.5;

    /// <summary>沿排列轴判断内容长度是否超出视口长度。</summary>
    public static bool IsOverflowing(double extent, double viewport) =>
        extent > viewport + Epsilon;

    /// <summary>按是否纵排选取比较轴并判断是否溢出。</summary>
    public static bool IsOverflowing(
        double extentWidth,
        double extentHeight,
        double viewportWidth,
        double viewportHeight,
        bool vertical) =>
        vertical
            ? extentHeight > viewportHeight + Epsilon
            : extentWidth > viewportWidth + Epsilon;

    /// <summary>按标签停靠位置选取比较轴并判断是否溢出。</summary>
    public static bool IsOverflowing(
        double extentWidth,
        double extentHeight,
        double viewportWidth,
        double viewportHeight,
        DockTabsPosition position) =>
        IsOverflowing(extentWidth, extentHeight, viewportWidth, viewportHeight, position.IsVertical());
}
