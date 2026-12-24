using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 自绘无边框窗体缩放抓取区的尺寸规格与命中判定。
/// </summary>
internal static class ResizeGripLayout
{
    /// <summary>卡片带外边距时:抓取区铺满 16px 的投影留白。</summary>
    internal const float GutterEdge = 16f;

    /// <summary>卡片带外边距时的角落抓取区边长。</summary>
    internal const float GutterCorner = 22f;

    /// <summary>卡片贴边(主窗口/铺满态)时的边缘抓取区厚度。</summary>
    internal const float FlushEdge = 5f;

    /// <summary>卡片贴边时的角落抓取区边长。</summary>
    internal const float FlushCorner = 10f;

    /// <summary>返回当前卡片形态下的边缘厚度与角落边长。</summary>
    public static (float Edge, float Corner) ResolveMetrics(bool rounded) =>
        rounded ? (GutterEdge, GutterCorner) : (FlushEdge, FlushCorner);

    /// <summary>根据窗口客户区尺寸与指针逻辑坐标判断落在了哪条缩放边或角上。</summary>
    public static WindowResizeEdge HitTestEdge(
        float x,
        float y,
        float width,
        float height,
        bool rounded = false)
    {
        if (width <= 0f || height <= 0f)
        {
            return WindowResizeEdge.None;
        }
        (float edge, float corner) = ResolveMetrics(rounded);
        bool left = x < corner;
        bool right = x >= width - corner;
        bool top = y < corner;
        bool bottom = y >= height - corner;

        if (top && left) return WindowResizeEdge.TopLeft;
        if (top && right) return WindowResizeEdge.TopRight;
        if (bottom && left) return WindowResizeEdge.BottomLeft;
        if (bottom && right) return WindowResizeEdge.BottomRight;

        if (y < edge) return WindowResizeEdge.Top;
        if (y >= height - edge) return WindowResizeEdge.Bottom;
        if (x < edge) return WindowResizeEdge.Left;
        if (x >= width - edge) return WindowResizeEdge.Right;
        return WindowResizeEdge.None;
    }

    /// <summary>按卡片形态更新抓取区容器可见性与子节点厚度。</summary>
    public static void Apply(NodeArena arena, NodeId gripsNode, bool rounded, bool visible = true)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (gripsNode.IsNone || !arena.IsAlive(gripsNode))
        {
            return;
        }
        NodeBoundaryFlags boundaries = arena.GetBoundaries(gripsNode);
        if (visible)
        {
            arena.SetBoundaries(gripsNode, boundaries & ~NodeBoundaryFlags.IgnoreHitTest);
        }
        else
        {
            arena.SetBoundaries(gripsNode, boundaries | NodeBoundaryFlags.IgnoreHitTest);
        }
        StyleResolver.SetInlineStyle(arena, gripsNode, new StyleDeclaration
        {
            Opacity = visible ? 1f : 0f,
        });
        _ = ResolveMetrics(rounded);
    }
}
