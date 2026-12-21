namespace VelaShell.Docking.Model;

/// <summary>分栏方向:Horizontal = 子节点左右排列,Vertical = 上下排列。</summary>
public enum DockOrientation
{
    /// <summary>水平方向,子节点自左向右排列。</summary>
    Horizontal,

    /// <summary>垂直方向,子节点自上向下排列。</summary>
    Vertical
}

/// <summary>标签条在组内的停靠位置(设置「标签栏位置」与右键菜单「标签位置」共用)。</summary>
public enum DockTabsPosition
{
    /// <summary>标签条横排,停在组的顶部。</summary>
    Top,

    /// <summary>标签条横排,停在组的底部。</summary>
    Bottom,

    /// <summary>标签条纵排,停在组的左侧。</summary>
    Left,

    /// <summary>标签条纵排,停在组的右侧。</summary>
    Right
}

/// <summary><see cref="DockTabsPosition" /> 的方向辅助方法。</summary>
public static class DockTabsPositionExtensions
{
    /// <summary>停靠在左 / 右侧时标签条纵排,停靠在顶 / 底部时横排。</summary>
    public static bool IsVertical(this DockTabsPosition position) =>
        position is DockTabsPosition.Left or DockTabsPosition.Right;
}

/// <summary>拖放目标区:中心 = 并入该组,四边 = 在该组对应侧拆分。</summary>
public enum DockPosition
{
    /// <summary>中心区域,将拖放项并入该组。</summary>
    Center,

    /// <summary>左侧区域,在该组左侧拆分放置。</summary>
    Left,

    /// <summary>顶部区域,在该组上方拆分放置。</summary>
    Top,

    /// <summary>右侧区域,在该组右侧拆分放置。</summary>
    Right,

    /// <summary>底部区域,在该组下方拆分放置。</summary>
    Bottom
}

/// <summary>窗格移焦的方向(Alt+方向键)。</summary>
public enum DockDirection
{
    /// <summary>向左。</summary>
    Left,

    /// <summary>向右。</summary>
    Right,

    /// <summary>向上。</summary>
    Up,

    /// <summary>向下。</summary>
    Down
}
