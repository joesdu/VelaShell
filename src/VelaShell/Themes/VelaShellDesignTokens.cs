using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Services;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Themes;

/// <summary>
/// VelaShell 应用级布局尺寸、圆角、间距与状态语义辅助常量
/// （替代原 <c>Themes/*.axaml</c> 中的固定度量，色彩全部来自 <see cref="VelaThemeTokens" /> 与 <c>ArcGlobalToken</c>）。
/// </summary>
public static class VelaShellDesignTokens
{
    // ─── 窗体与核心 Chrome 尺寸 ───

    /// <summary>统一标题栏高度（主窗口、工具窗口、对话框均为 28px）。</summary>
    public const float TitleBarHeight = 28f;

    /// <summary>标题栏最小化 / 最大化 / 关闭按钮边长（28px - 1px 底边 = 27px）。</summary>
    public const float CaptionButtonSize = 27f;

    /// <summary>标题栏全局动作图标按钮宽度。</summary>
    public const float TitleActionButtonWidth = 24f;

    /// <summary>标题栏全局动作图标按钮高度。</summary>
    public const float TitleActionButtonHeight = 22f;

    /// <summary>macOS 红绿灯留白占位宽度。</summary>
    public const float TrafficLightSpacerWidth = 60f;

    /// <summary>自绘窗口卡片外边距（容下 reach &lt;= 16px 的窗口阴影）。</summary>
    public const float WindowCardMargin = 16f;

    /// <summary>自绘窗口卡片外圆角。</summary>
    public const float WindowCardRadius = 8f;

    /// <summary>贴靠窗口卡片四角的子元素内圆角（8px - 1px 描边 = 7px）。</summary>
    public const float WindowCardInnerRadius = 7f;

    /// <summary>窗口边框厚度。</summary>
    public const float WindowCardBorder = 1f;

    // ─── 主框架核心区域尺寸 ───

    /// <summary>标签条含 1px 分割线的总高度（35px + 1px = 36px，与侧栏头部齐平）。</summary>
    public const float TabBarHeight = 36f;

    /// <summary>单排标签条内容高度（不含 1px 分割线）；多排模式每排同高。</summary>
    public const float TabStripRowHeight = 35f;

    /// <summary>单个停靠标签高度。</summary>
    public const float TabHeight = 32f;

    /// <summary>单排收窄时标签的最小宽度下限（约容得下图标 + 按钮 + 7~8 个字符）。</summary>
    public const float TabMinWidth = 120f;

    /// <summary>标签左右水平内边距。</summary>
    public const float TabPaddingX = 14f;

    /// <summary>标签激活强调线厚度（2px）。</summary>
    public const float TabIndicatorThickness = 2f;

    /// <summary>标签头状态圆点直径。</summary>
    public const float TabStatusDotSize = 7f;

    /// <summary>标签头连接强调色条宽度。</summary>
    public const float TabAccentBarWidth = 3f;

    /// <summary>标签头连接强调色条高度。</summary>
    public const float TabAccentBarHeight = 12f;

    /// <summary>标签条导航 / 新建按钮边长（24px）。</summary>
    public const float TabNavButtonSize = 24f;

    /// <summary>标签条新建下拉窄钮宽度。</summary>
    public const float TabNewMenuButtonWidth = 16f;

    /// <summary>标签右端关闭 / 取消固定按钮边长。</summary>
    public const float TabEndButtonSize = 14f;

    /// <summary>工具栏标准高度（36px）。</summary>
    public const float ToolbarHeight = 36f;

    /// <summary>底部状态栏高度（24px）。</summary>
    public const float StatusBarHeight = 24f;

    /// <summary>左侧会话树侧栏默认宽度（260px）。</summary>
    public const float SidebarDefaultWidth = 260f;

    /// <summary>左侧会话树侧栏最小宽度。</summary>
    public const float SidebarMinWidth = 180f;

    // ─── 分栏与窗格尺寸 ───

    /// <summary>分栏分割条抓取轨道厚度（5px，中线画 1px 主题分割线）。</summary>
    public const float SplitterThickness = 5f;

    /// <summary>分栏分割线视觉厚度。</summary>
    public const float SplitterLineThickness = 1f;

    /// <summary>分栏子窗格最小宽度。</summary>
    public const float PaneMinWidth = 100f;

    /// <summary>分栏子窗格最小高度。</summary>
    public const float PaneMinHeight = 60f;

    // ─── 控件高度与圆角 ───

    /// <summary>对话框动作按钮标准高度。</summary>
    public const float ControlHeightDefault = 28f;

    /// <summary>工具条 / 列表行紧凑按钮高度。</summary>
    public const float ControlHeightCompact = 24f;

    /// <summary>输入框与并排字段按钮高度。</summary>
    public const float ControlHeightField = 32f;

    /// <summary>标签头就地重命名输入框高度。</summary>
    public const float ControlHeightTabEditor = 22f;

    /// <summary>分段切换按钮高度。</summary>
    public const float SegmentedTabHeight = 26f;

    /// <summary>紧凑选项卡行高。</summary>
    public const float CompactTabHeight = 34f;

    /// <summary>小型浮层 / 右键菜单 / Tooltip 圆角（6px）。</summary>
    public const float SmallFlyoutRadius = 6f;

    /// <summary>输入框 / 菜单项圆角（4px）。</summary>
    public const float ControlRadius = 4f;

    /// <summary>按钮 / 工具条图标钮圆角（3px）。</summary>
    public const float ButtonRadius = 3f;

    /// <summary>色块 / 微型徽章圆角（2px）。</summary>
    public const float BadgeRadius = 2f;

    // ─── 滚动条与连接卡片尺寸 ───

    /// <summary>滚动条抓取轨道宽度（16px）。</summary>
    public const float ScrollBarSize = 16f;

    /// <summary>滚动条未展开细条厚度（2px）。</summary>
    public const float ScrollBarThumbCollapsed = 2f;

    /// <summary>滚动条展开圆条厚度（6px）。</summary>
    public const float ScrollBarThumbExpanded = 6f;

    /// <summary>连接中居中卡片最小宽度。</summary>
    public const float ConnectionCardMinWidth = 340f;

    /// <summary>连接失败居中卡片宽度。</summary>
    public const float ConnectionCardErrorWidth = 560f;

    /// <summary>获取指定 <see cref="NodeArena" /> 绑定的当前 <see cref="VelaThemeTokens" />，未绑定时回退至宿主主题状态。</summary>
    public static VelaThemeTokens ResolveTokens(NodeArena? arena = null)
    {
        if (arena is not null && VelaThemeState.TryGet(arena) is { } state)
        {
            return state.Tokens.Value;
        }
        return VelaUiHost.ThemeState.Tokens.Value;
    }

    /// <summary>按当前主题解析会话状态对应的圆点颜色。</summary>
    public static ColorRgba StatusDotColor(SessionStatus status, VelaThemeTokens? tokens = null)
    {
        VelaThemeTokens t = tokens ?? ResolveTokens();
        return status switch
        {
            SessionStatus.Connected => t.StatusConnected,
            SessionStatus.Connecting => t.StatusConnecting,
            _ => t.StatusDisconnected
        };
    }

    /// <summary>完全透明色值常量。</summary>
    public static ColorRgba Transparent => new(0, 0, 0, 0);
}
